using Registry;

namespace WinDFIR.Providers.Parsers;

/// <summary>What happened to a hive's transaction logs when it was opened.</summary>
public enum HiveReplayStatus
{
    /// <summary>The hive was cleanly closed (primary and secondary sequence numbers match); no replay needed.</summary>
    Clean,
    /// <summary>The hive was dirty and its .LOG1/.LOG2 changes were applied in memory.</summary>
    Replayed,
    /// <summary>The hive was dirty but no transaction log was found next to it: recent changes may be missing.</summary>
    DirtyNoLogs,
    /// <summary>The hive was dirty and replaying its logs failed: the primary file was read as is.</summary>
    ReplayFailed
}

/// <summary>Outcome of opening one hive, as recorded in the manifest (<c>hiveTransactionLogs</c>).</summary>
public sealed record HiveReplayResult(string HivePath, HiveReplayStatus Status, IReadOnlyList<string> LogFiles, string? Message)
{
    /// <summary>True when recent changes may be missing from what was read.</summary>
    public bool MayBeIncomplete => Status is HiveReplayStatus.DirtyNoLogs or HiveReplayStatus.ReplayFailed;

    public Dictionary<string, object?> ToManifestEntry() => new()
    {
        ["hive"] = HivePath,
        ["status"] = Status.ToString(),
        ["logFiles"] = LogFiles.Select(Path.GetFileName).ToList(),
        ["message"] = Message
    };
}

/// <summary>A provider that opens registry hives and records what happened to their transaction logs.</summary>
public interface IHiveReplayReporter
{
    /// <summary>One result per hive opened in this run.</summary>
    IReadOnlyList<HiveReplayResult> HiveReplays { get; }
}

/// <summary>
/// Opens a registry hive and, when it was not cleanly closed, applies its transaction logs (<c>&lt;hive&gt;.LOG1</c>,
/// <c>.LOG2</c>; the pre-Windows 8.1 single <c>.LOG</c> format is not replayed) first. A dirty hive's newest changes live only in those logs, so reading the primary
/// file alone can miss recent entries (Amcache, NTUSER Run keys). The replay happens on an in-memory copy: neither
/// the hive nor its logs are ever written to.
/// </summary>
public static class HiveLoader
{
    /// <summary>Logs larger than this are not replayed (a real log is a few MB; the library reads it into memory).</summary>
    public const long MaxLogBytes = 512L * 1024 * 1024;

    /// <summary>Hives larger than this are refused (the largest real hives are a few hundred MB; the library reads the whole file into memory).</summary>
    public const long MaxHiveBytes = 1024L * 1024 * 1024;

    private static readonly string[] LogSuffixes = { ".LOG1", ".LOG2" };
    private static int _encodingRegistered;

    /// <summary>
    /// Opens and parses <paramref name="hivePath"/>, replaying its logs when it is dirty. Throws when the hive itself
    /// cannot be read; a failed replay falls back to the primary file and is reported in the result.
    /// </summary>
    public static (RegistryHive Hive, HiveReplayResult Replay) Load(string hivePath)
    {
        if (Interlocked.Exchange(ref _encodingRegistered, 1) == 0)
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        var size = new FileInfo(hivePath).Length;
        if (size > MaxHiveBytes)
            throw new InvalidDataException($"hive is {size:N0} bytes, larger than the {MaxHiveBytes / (1024 * 1024):N0} MB limit; not read");

        var hive = new RegistryHive(hivePath);
        var header = hive.Header;
        if (header is null || header.PrimarySequenceNumber == header.SecondarySequenceNumber)
        {
            hive.ParseHive();
            return (hive, new HiveReplayResult(hivePath, HiveReplayStatus.Clean, Array.Empty<string>(), null));
        }

        var logs = FindLogs(hivePath, out var skippedLogs);
        if (logs.Count == 0)
        {
            hive.ParseHive();
            var message = "dirty hive (not cleanly closed) and no transaction log next to it: recent changes may be missing"
                + (skippedLogs.Count > 0 ? $" ({string.Join(", ", skippedLogs)})" : "");
            return (hive, new HiveReplayResult(hivePath, HiveReplayStatus.DirtyNoLogs, Array.Empty<string>(), message));
        }

        try
        {
            var replayed = hive.ProcessTransactionLogs(logs.ToList(), true);
            var updated = new RegistryHive(replayed, hivePath);
            updated.ParseHive();
            return (updated, new HiveReplayResult(hivePath, HiveReplayStatus.Replayed, logs, null));
        }
        catch (Exception ex)
        {
            // The library may have changed its in-memory copy before failing: start again from the file.
            hive = null!; // let the half-replayed copy go before reading the file again
            var fallback = new RegistryHive(hivePath);
            fallback.ParseHive();
            return (fallback, new HiveReplayResult(hivePath, HiveReplayStatus.ReplayFailed, logs,
                $"dirty hive; replaying its transaction logs failed ({ex.Message}): recent changes may be missing"));
        }
    }

    private static List<string> FindLogs(string hivePath, out List<string> skipped)
    {
        var logs = new List<string>();
        skipped = new List<string>();
        foreach (var suffix in LogSuffixes)
        {
            var log = hivePath + suffix;
            var info = new FileInfo(log);
            if (!info.Exists || info.Length == 0)
                continue;
            if (info.Length > MaxLogBytes)
            {
                skipped.Add($"{info.Name} skipped: larger than {MaxLogBytes / (1024 * 1024)} MB");
                continue;
            }
            logs.Add(log);
        }
        return logs;
    }
}
