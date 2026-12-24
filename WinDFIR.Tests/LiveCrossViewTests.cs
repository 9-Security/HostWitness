using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinDFIR.Core.Analysis;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

public class LiveCrossViewTests
{
    private static LiveViewSnapshot View(int[] listed, ProbedProcess[]? probed = null, ProcessImage[]? images = null,
        OwnedConnection[]? connections = null) => new()
    {
        ListedPids = listed.ToHashSet(),
        RunningByPid = probed ?? Array.Empty<ProbedProcess>(),
        Images = images ?? Array.Empty<ProcessImage>(),
        Connections = connections ?? Array.Empty<OwnedConnection>()
    };

    [Fact]
    public void ProcessThatOpensByPidButIsNotListed_IsHidden()
    {
        var view = View(new[] { 100 }, probed: new[] { new ProbedProcess(2468, 111, @"C:\Users\Public\x.exe") });

        var finding = Assert.Single(LiveCrossView.Findings(view));

        Assert.Equal(LiveCrossView.HiddenFromProcessList, finding.Kind);
        Assert.Equal(2468, finding.Pid);
        Assert.Contains(@"C:\Users\Public\x.exe", finding.Display);
    }

    [Fact]
    public void RunningImageGoneFromDisk_IsReported_AndOneStillThere_IsNot()
    {
        var view = View(new[] { 100, 200 }, images: new[]
        {
            new ProcessImage(100, 1, @"C:\Users\bob\AppData\Local\Temp\a.exe", MissingOnDisk: true),
            new ProcessImage(200, 2, @"C:\Windows\System32\svchost.exe", MissingOnDisk: false)
        });

        var finding = Assert.Single(LiveCrossView.Findings(view));

        Assert.Equal(LiveCrossView.ImageMissingOnDisk, finding.Kind);
        Assert.Equal(100, finding.Pid);
    }

    [Fact]
    public void ConnectionOwnedByAnUnlistedPid_IsReported_ButNotKernelOrTimeWaitOwners()
    {
        var view = View(new[] { 100 }, connections: new[]
        {
            new OwnedConnection("TCP", "10.0.0.5:49812-203.0.113.9:443", 3000, TcpState: 5), // ESTABLISHED
            new OwnedConnection("TCP", "10.0.0.5:49813-203.0.113.9:443", 0, TcpState: 11),   // TIME_WAIT rows have no owner
            new OwnedConnection("TCP", "0.0.0.0:445-0.0.0.0:0", 4, TcpState: 2),             // System
            new OwnedConnection("UDP", "0.0.0.0:53-*:*", 100)                  // listed
        });

        var finding = Assert.Single(LiveCrossView.Findings(view));

        Assert.Equal(LiveCrossView.ConnectionOwnerNotListed, finding.Kind);
        Assert.Equal(3000, finding.Pid);
    }

    [Theory]
    [InlineData(5, true)]   // ESTABLISHED
    [InlineData(2, true)]   // LISTEN
    [InlineData(8, true)]   // CLOSE_WAIT: the owner has not closed its socket yet
    [InlineData(7, false)]  // FIN_WAIT_2: seen on a real host, kept the PID of an owner that had exited
    [InlineData(10, false)] // LAST_ACK
    [InlineData(11, false)] // TIME_WAIT
    public void ClosingTcpRowsKeepTheOldOwner_AndAreNotReported(int state, bool reported)
    {
        var view = View(new[] { 100 }, connections: new[] { new OwnedConnection("TCP", "10.0.0.5:56885-20.0.0.1:443", 10048, state) });

        Assert.Equal(reported, LiveCrossView.Findings(view).Count == 1);
    }

    [Fact]
    public void ImageDeletedWhileRunning_IsFoundByItsPendingDeletePath()
    {
        // What QueryFullProcessImageName reports after a POSIX delete; the path itself exists.
        var view = View(new[] { 100 }, images: new[]
        {
            new ProcessImage(100, 1, @"C:\$Extend\$Deleted\00110000002614B02C0DD9A2:gone", MissingOnDisk: false)
        });

        var finding = Assert.Single(LiveCrossView.Findings(view));

        Assert.Equal(LiveCrossView.ImageMissingOnDisk, finding.Kind);
        Assert.Contains("$Deleted", finding.Detail);
    }

    [Fact]
    public void ImageRunningFromAnAlternateStream_IsReported()
    {
        var view = View(new[] { 100 }, images: new[]
        {
            new ProcessImage(100, 1, @"C:\Users\Public\notes.txt:payload.exe", MissingOnDisk: false)
        });

        Assert.Equal(LiveCrossView.ImageInAlternateStream, Assert.Single(LiveCrossView.Findings(view)).Kind);
    }

    [Fact]
    public void Confirmed_KeepsOnlyWhatBothLooksShowForTheSameProcess()
    {
        var first = View(new[] { 100 }, probed: new[]
        {
            new ProbedProcess(2468, 111, "x.exe"),   // still hidden later
            new ProbedProcess(3000, 222, "new.exe"), // was only starting: listed in the second look
            new ProbedProcess(4000, 333, "old.exe")  // its PID was reused by another process
        });
        var second = View(new[] { 100, 3000 }, probed: new[]
        {
            new ProbedProcess(2468, 111, "x.exe"),
            new ProbedProcess(4000, 999, "other.exe")
        });

        var finding = Assert.Single(LiveCrossView.Confirmed(first, second));

        Assert.Equal(2468, finding.Pid);
    }

    [Fact]
    public void Event_IsAnAnomalyWithACleanedSummary()
    {
        var finding = new LiveCrossViewFinding(LiveCrossView.HiddenFromProcessList, 2468, "111", "C:\\x\u202Eexe.gpj (PID 2468)", "detail");

        var e = LiveCrossView.ToEvent(finding, new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal("Anomaly", e.Category);
        Assert.Equal("Process", e.Fields["AnomalyCategory"]);
        Assert.Equal(LiveCrossView.AnalyzerName, e.Fields["Analyzer"]);
        Assert.DoesNotContain('\u202E', e.Summary);
        Assert.Equal("Medium", e.Confidence);
    }

    [Theory]
    [InlineData(@"C:\Windows\explorer.exe", true)]
    [InlineData(@"\\server\share\tool.exe", false)]
    [InlineData("Registry", false)]
    [InlineData("", false)]
    public void OnlyLocalDrivePathsAreChecked(string path, bool expected) =>
        Assert.Equal(expected, LiveCrossViewProvider.IsCheckablePath(path));

    [Fact]
    public void IsMissing_OnlyForAFileThatIsNotThere()
    {
        using var dir = new TempDir();
        var present = Path.Combine(dir.Path, "present.exe");
        File.WriteAllBytes(present, new byte[] { 0x4D, 0x5A });

        Assert.False(LiveCrossViewProvider.IsMissing(present));
        Assert.True(LiveCrossViewProvider.IsMissing(Path.Combine(dir.Path, "gone.exe")));
        Assert.True(LiveCrossViewProvider.IsMissing(Path.Combine(dir.Path, "no-folder", "gone.exe")));
    }

    [Fact]
    public void Look_OnThisMachine_SeesThisProcessListedWithItsImageOnDisk()
    {
        var view = LiveCrossViewProvider.Look(out _);
        var self = Environment.ProcessId;

        Assert.Contains(self, view.ListedPids);
        var image = Assert.Single(view.Images, i => i.Pid == self);
        Assert.False(image.MissingOnDisk);
        Assert.Equal(Process.GetCurrentProcess().MainModule!.FileName, image.ImagePath, ignoreCase: true);
        Assert.DoesNotContain(view.RunningByPid, p => p.Pid == self);
    }

    /// <summary>
    /// Positive check on a real process: a copy of PING.EXE deletes its own running image the way self-deleting
    /// malware does (rename the default stream to an alternate stream, then a POSIX-semantics delete).
    /// </summary>
    [Fact]
    public async Task SelfDeletedRunningImage_IsFoundInBothLooks()
    {
        using var dir = new TempDir();
        var exe = Path.Combine(dir.Path, "probe-ping.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        using var process = Process.Start(new ProcessStartInfo(exe, "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            await Task.Delay(500);
            SelfDelete.Run(exe);
            Assert.False(File.Exists(exe));

            var first = LiveCrossViewProvider.Look(out _);
            await Task.Delay(LiveCrossViewProvider.ConfirmDelay);
            var second = LiveCrossViewProvider.Look(out _);

            Assert.Contains(LiveCrossView.Confirmed(first, second), f => f.Kind == LiveCrossView.ImageMissingOnDisk && f.Pid == process.Id);
        }
        finally
        {
            process.Kill();
            process.WaitForExit(5000);
        }
    }

    [Fact]
    public void ImageOverMaxPath_ThatExists_IsNotMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "hw-longpath-" + Guid.NewGuid().ToString("N"));
        var folder = root;
        while (folder.Length < 300)
            folder = Path.Combine(folder, new string('d', 40));
        var file = Path.Combine(folder, "tool.exe");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(file, new byte[] { 0x4D, 0x5A });

            Assert.True(file.Length > 260);
            Assert.False(LiveCrossViewProvider.IsMissing(file));
            Assert.True(LiveCrossViewProvider.IsMissing(Path.Combine(folder, "gone.exe")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\Tools\a.exe", @"\\?\C:\Tools\a.exe")]
    [InlineData(@"\\?\C:\Tools\a.exe", @"\\?\C:\Tools\a.exe")]
    public void ExtendedLengthPath_AddsThePrefixOnce(string path, string expected) =>
        Assert.Equal(expected, LiveCrossViewProvider.ExtendedLengthPath(path));

    [Fact]
    public void FindingEvent_CarriesTheProcessCreateTime_WhenKnown()
    {
        var created = new DateTime(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);
        var withTime = LiveCrossView.ToEvent(new LiveCrossViewFinding(LiveCrossView.ImageMissingOnDisk, 2000, "x", "a", "d",
            created.ToFileTimeUtc()), created.AddMinutes(1));
        var without = LiveCrossView.ToEvent(new LiveCrossViewFinding(LiveCrossView.ConnectionOwnerNotListed, 2000, "x", "a", "d"),
            created.AddMinutes(1));

        Assert.Equal("2026-12-24T09:00:00.0000000Z", withTime.Fields[LiveCrossView.FieldProcessCreateTime]);
        Assert.False(without.Fields.ContainsKey(LiveCrossView.FieldProcessCreateTime));
    }

    private static class SelfDelete
    {
        private const int FileRenameInfo = 3;
        private const int FileDispositionInfoEx = 21;
        private const int DispositionDeletePosix = 0x1 | 0x2;

        public static void Run(string path)
        {
            var stream = Encoding.Unicode.GetBytes(":gone");
            // FILE_RENAME_INFO: flags (4) + padding (4) + root handle (8) + name length (4) + name.
            var rename = new byte[20 + stream.Length + 2];
            BitConverter.GetBytes(stream.Length).CopyTo(rename, 16);
            stream.CopyTo(rename, 20);
            Set(path, FileRenameInfo, rename);
            Set(path, FileDispositionInfoEx, BitConverter.GetBytes(DispositionDeletePosix));
        }

        private static void Set(string path, int infoClass, byte[] info)
        {
            using var handle = CreateFileW(path, 0x00010000 /* DELETE */, 7 /* share all */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
            if (handle.IsInvalid)
                throw new IOException($"open failed: {Marshal.GetLastWin32Error()}");
            if (!SetFileInformationByHandle(handle, infoClass, info, (uint)info.Length))
                throw new IOException($"SetFileInformationByHandle({infoClass}) failed: {Marshal.GetLastWin32Error()}");
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, byte[] info, uint size);
    }
}
