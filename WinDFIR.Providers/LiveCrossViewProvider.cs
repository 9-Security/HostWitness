using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WinDFIR.Core;
using WinDFIR.Core.Analysis;
using ActivityEvent = WinDFIR.Core.Entities.ActivityEvent;

namespace WinDFIR.Providers;

/// <summary>
/// Live cross-view tripwire (one-shot): looks at the running system through independent paths and reports where
/// they disagree (<see cref="LiveCrossView"/>). Processes are opened PID by PID and compared with the process list;
/// each listed process's image path is checked on disk; the TCP/UDP owner tables are compared with the process list.
/// Two looks are taken <see cref="ConfirmDelay"/> apart and only findings in both are reported.
/// </summary>
/// <remarks>
/// Read-only: processes are opened for limited query only. A process this tool cannot open (Access denied, more
/// often without Administrator) is not probed, and its image is not checked; the count is a collection warning.
/// </remarks>
public class LiveCrossViewProvider : IProvider
{
    public string Name => "LiveCrossViewProvider";

    /// <summary>Time between the two looks; longer than a process start or exit takes to settle in every table.</summary>
    internal static readonly TimeSpan ConfirmDelay = TimeSpan.FromSeconds(2);

    /// <summary>PIDs above the highest listed one that are still probed (PIDs are reused from the bottom).</summary>
    private const int PidProbeMargin = 65_536;

    /// <summary>Highest PID probed, whatever the list says (one million PIDs take about a second).</summary>
    private const int MaxProbedPid = 4 * 1024 * 1024;

    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _processingTask;

    public event EventHandler<ActivityEvent>? EventProduced;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processingTask != null && !_processingTask.IsCompleted)
            return Task.CompletedTask;

        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellationTokenSource.Token;
        _processingTask = Task.Run(() => RunAsync(token), token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cancellationTokenSource?.Cancel();
        if (_processingTask != null)
        {
            try { await _processingTask; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var first = Look(out var unopened);
            await Task.Delay(ConfirmDelay, cancellationToken);
            var second = Look(out _);

            foreach (var finding in LiveCrossView.Confirmed(first, second))
                EventProduced?.Invoke(this, LiveCrossView.ToEvent(finding, DateTime.UtcNow));

            if (unopened > 0)
                CollectionWarnings.Add($"LiveCrossView: {unopened:N0} listed process(es) could not be opened (run as Administrator for full coverage); their image files were not checked, and a hidden process that cannot be opened is not found.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CollectionWarnings.Add($"LiveCrossView: the check failed: {TextSanitizer.ForDisplay(ex.Message, 300)}");
        }
    }

    /// <summary>One look: the process list first, then everything compared with it.</summary>
    internal static LiveViewSnapshot Look(out int unopened)
    {
        var listed = ListedPids();
        var images = ListedImages(listed, out unopened);
        return new LiveViewSnapshot
        {
            ListedPids = listed,
            RunningByPid = ProbeAllPids(listed),
            Images = images,
            Connections = Connections()
        };
    }

    private static HashSet<int> ListedPids()
    {
        var pids = new HashSet<int>();
        foreach (var p in Process.GetProcesses())
        {
            pids.Add(p.Id);
            p.Dispose();
        }
        return pids;
    }

    /// <summary>Opens every PID (multiples of 4) up to past the highest listed one; returns those still running.</summary>
    private static List<ProbedProcess> ProbeAllPids(IReadOnlySet<int> listed)
    {
        var top = (int)Math.Min(MaxProbedPid, (long)(listed.Count == 0 ? 0 : listed.Max()) + PidProbeMargin);
        var running = new List<ProbedProcess>();
        for (var pid = 8; pid <= top; pid += 4)
        {
            if (listed.Contains(pid))
                continue;
            if (TryQuery(pid, out var createTime, out var image, out var active) && active)
                running.Add(new ProbedProcess(pid, createTime, image));
        }
        return running;
    }

    private static List<ProcessImage> ListedImages(IReadOnlySet<int> listed, out int unopened)
    {
        unopened = 0;
        var images = new List<ProcessImage>();
        foreach (var pid in listed.Where(p => p >= 8))
        {
            if (!TryQuery(pid, out var createTime, out var image, out var active))
            {
                unopened++;
                continue;
            }
            if (active && IsCheckablePath(image))
                images.Add(new ProcessImage(pid, createTime, image, IsMissing(image)));
        }
        return images;
    }

    /// <summary>A local drive path. Network paths are not checked: an unreachable share would stall the check.</summary>
    internal static bool IsCheckablePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    /// <summary>True only when the file system says the file or its folder does not exist (not for Access denied).</summary>
    /// <remarks>
    /// Asked with the <c>\\?\</c> prefix: without it, a path over 260 characters fails with "path not found" (the
    /// process is not long-path aware), and Win32 would strip trailing dots and spaces from the name. Either would
    /// report a file that is there as missing.
    /// </remarks>
    internal static bool IsMissing(string path)
    {
        if (GetFileAttributesW(ExtendedLengthPath(path)) != InvalidFileAttributes)
            return false;
        var error = Marshal.GetLastWin32Error();
        return error is ErrorFileNotFound or ErrorPathNotFound;
    }

    /// <summary>A drive path (see <see cref="IsCheckablePath"/>) as an extended-length path.</summary>
    internal static string ExtendedLengthPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private static List<OwnedConnection> Connections()
    {
        var connections = new List<OwnedConnection>();
        foreach (var (endpoints, pid, state) in NetConnectionProvider.GetTcpOwnerRows())
            connections.Add(new OwnedConnection("TCP", endpoints, (int)pid, (int)state));
        foreach (var (endpoints, pid) in NetConnectionProvider.GetUdpPidMap())
            connections.Add(new OwnedConnection("UDP", endpoints, (int)pid));
        return connections;
    }

    /// <summary>Opens a PID for limited query; false when it does not exist or cannot be opened.</summary>
    private static bool TryQuery(int pid, out long createTime, out string imagePath, out bool active)
    {
        createTime = 0;
        imagePath = string.Empty;
        active = false;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero)
            return false;
        try
        {
            // An exited process stays openable while something holds a handle to it; it is not listed and not hidden.
            active = GetExitCodeProcess(handle, out var exitCode) && exitCode == StillActive;
            if (GetProcessTimes(handle, out var created, out _, out _, out _))
                createTime = created;
            var buffer = new StringBuilder(32_768);
            var size = buffer.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                imagePath = buffer.ToString(0, size);
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFileAttributesW(string fileName);
}
