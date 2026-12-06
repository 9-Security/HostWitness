using System.Runtime.InteropServices;
using System.Text;
using WinDFIR.Core;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Normalization;

namespace WinDFIR.Providers;

/// <summary>
/// Mark of the Web provider: reads the <c>Zone.Identifier</c> stream of files in each user profile's download
/// spots (Downloads, Desktop, Documents, Temp — where Explorer extracts archive contents — and Outlook's attachment
/// cache) and emits one <c>File</c> event per marked file, with its zone and source URLs. The event time is the
/// file's creation time. One-shot static provider (scans on Start, then completes); bounded in depth and files.
/// </summary>
public class MotwProvider : IProvider
{
    public string Name => "MotwProvider";

    /// <summary>Profile-relative folders scanned and how deep below each.</summary>
    private static readonly (string Relative, int Depth)[] Folders =
    {
        ("Downloads", 4),
        ("Desktop", 2),
        ("Documents", 2),
        (@"AppData\Local\Temp", 3),
        (@"AppData\Local\Microsoft\Windows\INetCache\Content.Outlook", 2)
    };

    /// <summary>Files examined per profile (each costs one stream probe).</summary>
    public const int MaxFilesPerProfile = 50_000;

    private readonly string? _usersRoot;
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _processingTask;

    public event EventHandler<ActivityEvent>? EventProduced;

    /// <summary>The running scan (tests wait on it).</summary>
    internal Task Completion => _processingTask ?? Task.CompletedTask;

    /// <param name="usersRootOverride">Folder holding the profiles (tests, mounted images); default: the live <c>C:\Users</c>.</param>
    /// <param name="maxFilesPerProfile">Files checked per profile (tests); default <see cref="MaxFilesPerProfile"/>.</param>
    public MotwProvider(string? usersRootOverride = null, int maxFilesPerProfile = MaxFilesPerProfile)
    {
        _usersRoot = usersRootOverride;
        _maxFiles = Math.Max(1, maxFilesPerProfile);
    }

    private readonly int _maxFiles;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processingTask != null && !_processingTask.IsCompleted)
            return Task.CompletedTask;
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellationTokenSource.Token;
        _processingTask = Task.Run(() => ScanProfiles(token), token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cancellationTokenSource?.Cancel();
        if (_processingTask != null)
        {
            try { await _processingTask; }
            catch (OperationCanceledException) { /* expected when stopping */ }
        }
    }

    private string? ResolveUsersRoot()
    {
        if (_usersRoot is not null)
            return _usersRoot;
        try
        {
            return Directory.GetParent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            CollectionWarnings.Add($"MOTW: cannot find the profiles folder — {ex.Message}");
            return null;
        }
    }

    private void ScanProfiles(CancellationToken cancellationToken)
    {
        var usersRoot = ResolveUsersRoot();
        if (usersRoot is null || !Directory.Exists(usersRoot))
            return;
        IEnumerable<string> profiles;
        try
        {
            profiles = Directory.EnumerateDirectories(usersRoot).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CollectionWarnings.Add($"MOTW: cannot list {usersRoot} — {ex.Message}");
            return;
        }

        foreach (var profile in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var user = Path.GetFileName(profile);
            var budget = _maxFiles;
            foreach (var (relative, depth) in Folders)
            {
                var folder = Path.Combine(profile, relative);
                if (Directory.Exists(folder) && ScanFolder(folder, depth, user, ref budget, cancellationToken))
                {
                    CollectionWarnings.Add($"MOTW: {user} has more than {_maxFiles:N0} files in the scanned folders; the rest were not checked");
                    break;
                }
            }
        }

        if (_usersRoot is null)
            ScanRedirectedFolders(usersRoot, cancellationToken);
    }

    /// <summary>
    /// The live user's Downloads, Desktop and Documents when redirected out of the profile (OneDrive, a data
    /// drive). Other users' redirections are not followed: their folder settings live in their own hive.
    /// </summary>
    private void ScanRedirectedFolders(string usersRoot, CancellationToken cancellationToken)
    {
        var folders = new (string? Path, int Depth)[]
        {
            (KnownFolderPath(DownloadsFolderId), 4),
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 2),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), 2)
        };
        var root = usersRoot.TrimEnd('\\') + "\\";
        var budget = _maxFiles;
        var truncated = false;
        foreach (var (path, depth) in folders)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(path))
                continue; // inside the profiles folder: already scanned
            if (ScanFolder(path, depth, Environment.UserName, ref budget, cancellationToken))
            {
                truncated = true;
                break;
            }
        }
        if (truncated)
            CollectionWarnings.Add($"MOTW: the redirected folders hold more than {_maxFiles:N0} files; the rest were not checked");
    }

    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    private static string? KnownFolderPath(Guid id)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var pointer) != 0)
            return null;
        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    /// <summary>
    /// Checks files under <paramref name="root"/> until <paramref name="budget"/> is spent. Folders are read lazily
    /// (a folder with millions of entries is not loaded at once). True when a file was left unchecked.
    /// </summary>
    private bool ScanFolder(string root, int maxDepth, string user, ref int budget, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Folder, int Depth)>();
        pending.Push((root, 0));
        var seen = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (folder, depth) = pending.Pop();
            IEnumerator<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(folder).EnumerateFileSystemInfos().GetEnumerator();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CollectionWarnings.Add($"MOTW: cannot list {folder} — {ex.Message}");
                continue;
            }
            using (entries)
            {
                while (true)
                {
                    FileSystemInfo entry;
                    try
                    {
                        if (!entries.MoveNext())
                            break;
                        entry = entries.Current;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        CollectionWarnings.Add($"MOTW: listing {folder} stopped — {ex.Message}");
                        break;
                    }
                    if ((++seen & 0xFFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    // Junctions and links (e.g. "My Music" in Documents) can loop or leave the profile.
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (entry is DirectoryInfo directory)
                    {
                        if (depth < maxDepth)
                            pending.Push((directory.FullName, depth + 1));
                        continue;
                    }
                    if (budget <= 0)
                        return true; // a file that will not be checked
                    budget--;
                    if (entry is FileInfo file)
                        TryEmit(file, user);
                }
            }
        }
        return false;
    }

    private void TryEmit(FileInfo file, string user)
    {
        string? text;
        try
        {
            text = ReadStream(file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return; // no stream, or not readable: nothing to report for this file
        }
        if (MarkOfTheWeb.Parse(text) is not { } zone)
            return;
        EventProduced?.Invoke(this, BuildEvent(file.FullName, user, zone, file.CreationTimeUtc, file.LastWriteTimeUtc, file.Length));
    }

    /// <summary>The <c>Zone.Identifier</c> stream text, or null when the file has none. Read up to <see cref="MarkOfTheWeb.MaxStreamBytes"/>.</summary>
    internal static string? ReadStream(string filePath)
    {
        var streamPath = filePath + ":" + MarkOfTheWeb.StreamName;
        if (!File.Exists(streamPath))
            return null;
        using var stream = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[MarkOfTheWeb.MaxStreamBytes];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0)
            read += n;
        using var reader = new StreamReader(new MemoryStream(buffer, 0, read), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal static ActivityEvent BuildEvent(string filePath, string user, ZoneIdentifier zone, DateTime createdUtc, DateTime modifiedUtc, long size)
    {
        var fields = new Dictionary<string, object>
        {
            [MarkOfTheWeb.FieldFilePath] = filePath,
            [MarkOfTheWeb.FieldZoneId] = zone.ZoneId,
            ["MotwZone"] = ZoneName(zone.ZoneId),
            ["User"] = user,
            ["FileCreatedUtc"] = createdUtc.ToString("O"),
            ["FileModifiedUtc"] = modifiedUtc.ToString("O"),
            ["FileSize"] = size
        };
        if (zone.HostUrl.Length > 0)
            fields[MarkOfTheWeb.FieldHostUrl] = zone.HostUrl;
        if (zone.ReferrerUrl.Length > 0)
            fields[MarkOfTheWeb.FieldReferrerUrl] = zone.ReferrerUrl;
        if (zone.LastWriterPackageFamilyName.Length > 0)
            fields[MarkOfTheWeb.FieldWriter] = zone.LastWriterPackageFamilyName;

        var from = zone.HostUrl.Length > 0 ? zone.HostUrl : zone.ReferrerUrl;
        return new ActivityEvent
        {
            Category = "File",
            Action = "Motw",
            Timestamp = DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc),
            Evidence = new List<EvidenceRef> { new(MarkOfTheWeb.EvidenceSource, filePath + ":" + MarkOfTheWeb.StreamName, null, null) },
            ObjectFile = KeyGenerator.GenerateFileKey(null, null, filePath, null),
            ObjectUrl = from.Length > 0 ? from : null,
            Summary = $"MOTW ({user}): {Path.GetFileName(filePath)} — {ZoneName(zone.ZoneId)}" + (from.Length > 0 ? $" from {(from.Length > 200 ? from[..200] + "…" : from)}" : ""),
            Fields = fields,
            Confidence = "High"
        };
    }

    private static string ZoneName(int zone) => zone switch
    {
        0 => "Local machine",
        1 => "Local intranet",
        2 => "Trusted sites",
        3 => "Internet",
        4 => "Restricted sites",
        _ => zone.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}
