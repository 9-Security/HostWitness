using System.Globalization;
using Registry;
using Registry.Abstractions;
using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.IO;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers.Parsers;
using System.Linq;
using RegistryKeyAbstraction = Registry.Abstractions.RegistryKey;

namespace WinDFIR.Providers;

/// <summary>
/// Offline registry hive provider (read-only). Live mode reads this system's SYSTEM, SOFTWARE and current-user hives,
/// from a VSS snapshot when possible; <see cref="AddCollectedHive"/> instead reads hive files collected from any
/// system (a KAPE tree, an Evidence Workbench collection, a manual copy), identified by file name or by the name stored
/// in the hive. Supports an optional raw disk read (<see cref="AddRawHive"/>) when offset/size are known.
/// </summary>
public class OfflineHiveRegistryProvider : IOfflineSourceProvider, IHiveReplayReporter
{
    public string Name => "OfflineHiveRegistryProvider";
    public event EventHandler<ActivityEvent>? EventProduced;

    private const string ProfileListPath = @"Microsoft\Windows NT\CurrentVersion\ProfileList";

    private readonly List<string> _hivePaths = new();
    private readonly List<string> _collectedHives = new();
    private readonly List<string> _rawTempFiles = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<HiveReplayResult> _hiveReplays = new();
    private readonly OfflineFileResultLog _offlineResults = new();
    private VssSnapshotService? _snapshotService;
    private VssSnapshotContext? _snapshotContext;
    private Task? _processing;

    /// <summary>Where a hive came from, as written on its events.</summary>
    private sealed record HiveSource(string Label, bool UsedSnapshot, string ConsistencyScope, string? User, string? UserSid,
        string? UserSource = null);

    /// <summary>Windows refuses registry keys nested deeper than 512 levels; a hive that has them was forged.</summary>
    internal const int MaxKeyDepth = 512;

    public IReadOnlyList<string> HivePaths => _hivePaths.AsReadOnly();

    /// <inheritdoc />
    public IReadOnlyList<HiveReplayResult> HiveReplays => _hiveReplays.ToArray();

    /// <inheritdoc />
    public IReadOnlyList<string> OfflineSourcePaths => _collectedHives.AsReadOnly();

    /// <inheritdoc />
    public Task OfflineCompletion => _collectedHives.Count > 0 && _processing != null ? _processing : Task.CompletedTask;

    /// <inheritdoc />
    public IReadOnlyList<OfflineFileResult> OfflineFileResults => _offlineResults.Snapshot();

    public void AddHivePath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _hivePaths.Add(path);
        }
    }

    /// <summary>
    /// Registers a hive file collected from another system: SYSTEM, SOFTWARE, NTUSER.DAT or UsrClass.dat under any name
    /// (<c>NTUSER_&lt;SID&gt;.dat</c>, <c>SYSTEM.hiv</c>). Once any is registered, the provider reads only these, without VSS.
    /// Its <c>.LOG1</c>/<c>.LOG2</c> next to it are replayed when the hive is dirty.
    /// </summary>
    public void AddCollectedHive(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _collectedHives.Add(path);
    }

    /// <summary>
    /// Add a hive by reading a byte range from a physical drive (raw disk read).
    /// Requires Administrator. Offset/size typically from MFT or another tool.
    /// </summary>
    /// <param name="driveNumber">0-based physical drive number.</param>
    /// <param name="offsetBytes">Byte offset on the drive (sector-aligned recommended).</param>
    /// <param name="sizeBytes">Size of the hive in bytes.</param>
    /// <param name="hiveName">Name for query selection (e.g. SYSTEM, SOFTWARE).</param>
    /// <returns>True if read and temp file added; false on failure.</returns>
    public bool AddRawHive(int driveNumber, long offsetBytes, int sizeBytes, string hiveName = "SYSTEM")
    {
        var bytes = RawDiskReader.ReadBytes(driveNumber, offsetBytes, sizeBytes);
        if (bytes == null || bytes.Length == 0)
            return false;
        try
        {
            var tempPath = Path.Combine(Path.GetTempPath(), "HostWitness_" + hiveName + "_" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(tempPath, bytes);
            _rawTempFiles.Add(tempPath);
            _hivePaths.Add(tempPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void AddDefaultHivePaths()
    {
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemConfig = Path.Combine(systemRoot, "System32", "config");
        AddHivePath(Path.Combine(systemConfig, "SYSTEM"));
        AddHivePath(Path.Combine(systemConfig, "SOFTWARE"));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddHivePath(Path.Combine(userProfile, "NTUSER.DAT"));
        AddHivePath(Path.Combine(userProfile, "AppData", "Local", "Microsoft", "Windows", "USRCLASS.DAT"));
    }

    public void SetSnapshotService(VssSnapshotService snapshotService)
    {
        _snapshotService = snapshotService;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_processing is { IsCompleted: false })
            return _processing;
        _processing = _collectedHives.Count > 0
            ? Task.Run(() => ProcessCollected(cancellationToken), cancellationToken)
            : Task.Run(() => ProcessLive(cancellationToken), cancellationToken);
        return _processing;
    }

    /// <summary>Starts and waits for the read to finish (it has a definite end). For on-demand UI loads.</summary>
    public Task RunToCompletionAsync(CancellationToken cancellationToken = default) => StartAsync(cancellationToken);

    private void ProcessLive(CancellationToken cancellationToken)
    {
        _hiveReplays.Clear();
        if (_snapshotContext == null && _snapshotService != null)
        {
            _snapshotContext = _snapshotService.TryCreateContextForPaths(_hivePaths, out var warning);
            if (!string.IsNullOrWhiteSpace(warning))
                EmitSnapshotWarning(warning);
            if (_snapshotContext == null)
                EmitSnapshotWarning("VSS snapshot unavailable; using live hive paths (run as Administrator and ensure Volume Shadow Copy service is running for snapshot support).");
        }

        var distinctPaths = _hivePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var snapshotCount = distinctPaths.Count(p => _snapshotContext?.HasSnapshotForPath(p) == true);
        var consistencyScope = _snapshotContext == null
            ? "SingleLive"
            : (snapshotCount == 0 ? "SingleLive" : (snapshotCount == distinctPaths.Count ? "SingleSnapshot" : "Mixed"));
        if (consistencyScope == "Mixed")
            EmitSnapshotWarning("Mixed consistency: some hives from VSS snapshot, some from live paths; analysis may not be from a single point in time.");

        foreach (var hivePath in distinctPaths)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            try
            {
                var resolvedPath = _snapshotContext?.ResolvePath(hivePath) ?? hivePath;
                if (!File.Exists(resolvedPath))
                    continue;

                // A dirty hive's newest changes are only in its .LOG1/.LOG2: replay them (in memory).
                var (hive, replay) = HiveLoader.Load(resolvedPath);
                _hiveReplays.Enqueue(replay with { HivePath = hivePath });
                if (replay.MayBeIncomplete)
                    CollectionWarnings.Add($"OfflineHive: {Path.GetFileName(hivePath)}: {replay.Message}");
                if (hive.Root == null)
                    continue;

                // Raw-disk hives are temp files: their kind comes from the name stored in the hive.
                var hiveName = HiveFileKind.Classify(resolvedPath) ?? Path.GetFileName(hivePath);
                var usedSnapshot = _snapshotContext != null && _snapshotContext.HasSnapshotForPath(hivePath);
                var user = HiveFileKind.ProfileFolderFromPath(hivePath);
                var source = new HiveSource(usedSnapshot ? "VSS" : "Live", usedSnapshot, consistencyScope,
                    user, null, user is null ? null : "Path");
                var (_, tooDeep) = EmitHive(hive.Root, hivePath, resolvedPath, hiveName, source, cancellationToken);
                if (tooDeep > 0)
                    CollectionWarnings.Add($"OfflineHive: {Path.GetFileName(hivePath)}: {TooDeepNote(tooDeep)}");
            }
            catch (Exception ex)
            {
                // One unreadable hive must not stop the others, but it must not vanish silently either.
                CollectionWarnings.Add($"OfflineHive: {Path.GetFileName(hivePath)} could not be read: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Reads the registered collected hives. SOFTWARE goes first so its ProfileList can name the user hives that
    /// collectors save under a SID (<c>NTUSER_&lt;SID&gt;.dat</c>).
    /// </summary>
    private void ProcessCollected(CancellationToken cancellationToken)
    {
        _hiveReplays.Clear();
        _offlineResults.Clear();
        var hives = _collectedHives.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (Path: path, Kind: HiveFileKind.Classify(path)))
            .OrderBy(h => h.Kind == HiveFileKind.Software ? 0 : 1)
            .ToList();
        var profiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The ProfileList names users only when it surely belongs to the same system as the user hives.
        var useProfileList = hives.Count(h => h.Kind == HiveFileKind.Software) == 1;

        foreach (var (path, kind) in hives)
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            if (kind is null)
            {
                _offlineResults.Failed(path, 0, "not a hive this tool decodes: expected SYSTEM, SOFTWARE, NTUSER.DAT or UsrClass.dat (by file name or by the name stored in the hive)");
                continue;
            }

            try
            {
                var (hive, replay) = HiveLoader.Load(path);
                _hiveReplays.Enqueue(replay);
                if (hive.Root == null)
                {
                    _offlineResults.Failed(path, 0, "the hive has no root key");
                    continue;
                }
                if (kind == HiveFileKind.Software && useProfileList)
                    ReadProfileFolders(hive.Root, profiles);
                var (source, userNote) = CollectedSource(path, kind, useProfileList ? profiles : null);
                var (emitted, tooDeep) = EmitHive(hive.Root, path, path, kind, source, cancellationToken);
                var notes = new[] { replay.MayBeIncomplete ? replay.Message : null, userNote, tooDeep > 0 ? TooDeepNote(tooDeep) : null }
                    .Where(n => n is not null);
                _offlineResults.Parsed(path, emitted, string.Join("; ", notes) is { Length: > 0 } w ? w : null, tooDeep);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _offlineResults.Failed(path, 0, ex.Message);
            }
        }
    }

    /// <summary>
    /// A user hive's profile folder: from where it was kept, else from its SID and the ProfileList
    /// (<paramref name="profiles"/> is null when the load had no single SOFTWARE hive). The note says why no user was named.
    /// </summary>
    private static (HiveSource Source, string? Note) CollectedSource(string path, string kind, IReadOnlyDictionary<string, string>? profiles)
    {
        if (kind is not (HiveFileKind.NtUser or HiveFileKind.UsrClass))
            return (new HiveSource("Collected", false, "Collected", null, null), null);
        var sid = HiveFileKind.SidFromName(path);
        if (HiveFileKind.ProfileFolderFromPath(path) is { } kept)
            return (new HiveSource("Collected", false, "Collected", kept, sid, "Path"), null);
        if (sid is null)
            return (new HiveSource("Collected", false, "Collected", null, null), "user not known: the file is neither at its profile folder nor named with a SID");
        if (profiles is null)
            return (new HiveSource("Collected", false, "Collected", null, sid), "user not named: load exactly one SOFTWARE hive of the same system together with it");
        return profiles.TryGetValue(sid, out var folder)
            ? (new HiveSource("Collected", false, "Collected", folder, sid, "ProfileList"), null)
            : (new HiveSource("Collected", false, "Collected", null, sid), "user not named: its SID is not in the SOFTWARE hive's ProfileList");
    }

    private static string TooDeepNote(int keys) =>
        $"{keys:N0} key(s) nested deeper than {MaxKeyDepth} levels not read (Windows does not create such keys; the hive may be forged)";

    /// <summary>SID → profile folder name, from SOFTWARE's ProfileList (<c>ProfileImagePath</c> = <c>C:\Users\bob</c>).</summary>
    private static void ReadProfileFolders(RegistryKeyAbstraction root, Dictionary<string, string> profiles)
    {
        if (FindKey(root, ProfileListPath) is not { } list)
            return;
        foreach (var profile in list.SubKeys)
        {
            var image = profile.Values.FirstOrDefault(v => v.ValueName.Equals("ProfileImagePath", StringComparison.OrdinalIgnoreCase));
            if (HiveFileKind.ProfileFolderName(image?.ValueData?.ToString()) is { } folder)
                profiles[profile.KeyName] = folder;
        }
    }

    /// <summary>Emits the events of every query for <paramref name="hiveName"/>; returns how many, and how many keys were too deep to read.</summary>
    private (int Emitted, int TooDeep) EmitHive(RegistryKeyAbstraction root, string hivePath, string resolvedPath, string hiveName,
        HiveSource source, CancellationToken cancellationToken)
    {
        var emitted = 0;
        var depth = new TraversalLimit();
        foreach (var query in GetHiveQueries(hiveName))
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            foreach (var key in EnumerateKeys(root, query.Path, query.Recursive, depth))
                emitted += EmitKeyEvents(hivePath, resolvedPath, hiveName, key, query.Name, source);
        }
        return (emitted, depth.TooDeep);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        _snapshotContext?.Dispose();
        _snapshotContext = null;
        foreach (var temp in _rawTempFiles)
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch { /* ignore */ }
        }
        _rawTempFiles.Clear();
        return Task.CompletedTask;
    }

    private record OfflineRegistryQuery(string Name, string Path, bool Recursive);

    private static List<OfflineRegistryQuery> GetHiveQueries(string hiveName)
    {
        var queries = new List<OfflineRegistryQuery>();

        if (hiveName.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(new OfflineRegistryQuery("Services", @"ControlSet001\Services", true));
            queries.Add(new OfflineRegistryQuery("Services", @"ControlSet002\Services", true));
            queries.Add(new OfflineRegistryQuery("MountedDevices", @"MountedDevices", false));
            queries.Add(new OfflineRegistryQuery("AppCompatCache", @"ControlSet001\Control\Session Manager\AppCompatCache", false));
            queries.Add(new OfflineRegistryQuery("AppCompatCache", @"ControlSet002\Control\Session Manager\AppCompatCache", false));
            queries.Add(new OfflineRegistryQuery("TimeZoneInformation", @"ControlSet001\Control\TimeZoneInformation", false));
            queries.Add(new OfflineRegistryQuery("TimeZoneInformation", @"ControlSet002\Control\TimeZoneInformation", false));
            queries.Add(new OfflineRegistryQuery("ComputerName", @"ControlSet001\Control\ComputerName\ComputerName", false));
            queries.Add(new OfflineRegistryQuery("ComputerName", @"ControlSet002\Control\ComputerName\ComputerName", false));
            queries.Add(new OfflineRegistryQuery("Select", @"Select", false));
            queries.Add(new OfflineRegistryQuery("Windows", @"ControlSet001\Control\Windows", false));
            queries.Add(new OfflineRegistryQuery("Windows", @"ControlSet002\Control\Windows", false));
            queries.Add(new OfflineRegistryQuery("WmiNamespaceSecurity", @"ControlSet001\Control\WMI\Security", true));
            queries.Add(new OfflineRegistryQuery("WmiNamespaceSecurity", @"ControlSet002\Control\WMI\Security", true));
        }
        else if (hiveName.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(new OfflineRegistryQuery("Run", @"Microsoft\Windows\CurrentVersion\Run", false));
            queries.Add(new OfflineRegistryQuery("RunOnce", @"Microsoft\Windows\CurrentVersion\RunOnce", false));
            queries.Add(new OfflineRegistryQuery("RunServices", @"Microsoft\Windows\CurrentVersion\RunServices", false));
            queries.Add(new OfflineRegistryQuery("RunServicesOnce", @"Microsoft\Windows\CurrentVersion\RunServicesOnce", false));
            queries.Add(new OfflineRegistryQuery("PoliciesRun", @"Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", false));
            queries.Add(new OfflineRegistryQuery("StartupApprovedRun", @"Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", false));
            queries.Add(new OfflineRegistryQuery("Winlogon", @"Microsoft\Windows NT\CurrentVersion\Winlogon", false));
            queries.Add(new OfflineRegistryQuery("IFEO", @"Microsoft\Windows NT\CurrentVersion\Image File Execution Options", true));
            queries.Add(new OfflineRegistryQuery("Uninstall", @"Microsoft\Windows\CurrentVersion\Uninstall", true));
            queries.Add(new OfflineRegistryQuery("AppCompatLayers", @"Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", false));
            queries.Add(new OfflineRegistryQuery("ProfileList", @"Microsoft\Windows NT\CurrentVersion\ProfileList", true));
            queries.Add(new OfflineRegistryQuery("InternetSettingsConnections", @"Microsoft\Windows\CurrentVersion\Internet Settings\Connections", false));
            queries.Add(new OfflineRegistryQuery("BitsClient", @"Microsoft\Windows\CurrentVersion\BITS", true));
            queries.Add(new OfflineRegistryQuery("WmiCimom", @"Microsoft\WBEM\CIMOM", false));
            queries.Add(new OfflineRegistryQuery("SrumRegistry", @"Microsoft\Windows NT\CurrentVersion\SRUM", true));
            queries.Add(new OfflineRegistryQuery("TaskCache", @"Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks", true));
        }
        else if (hiveName.Equals("NTUSER.DAT", StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(new OfflineRegistryQuery("User Run", @"Software\Microsoft\Windows\CurrentVersion\Run", false));
            queries.Add(new OfflineRegistryQuery("User RunOnce", @"Software\Microsoft\Windows\CurrentVersion\RunOnce", false));
            queries.Add(new OfflineRegistryQuery("RunMRU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU", false));
            queries.Add(new OfflineRegistryQuery("TypedURLs", @"Software\Microsoft\Internet Explorer\TypedURLs", false));
            queries.Add(new OfflineRegistryQuery("TypedPaths", @"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths", false));
            queries.Add(new OfflineRegistryQuery("RecentDocs", @"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs", true));
            queries.Add(new OfflineRegistryQuery("UserAssist", @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist", true));
            queries.Add(new OfflineRegistryQuery("MountPoints2", @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2", true));
            queries.Add(new OfflineRegistryQuery("OpenSavePidlMRU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\OpenSavePidlMRU", true));
            queries.Add(new OfflineRegistryQuery("OpenSaveMRU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\OpenSaveMRU", true));
            queries.Add(new OfflineRegistryQuery("LastVisitedPidlMRU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\LastVisitedPidlMRU", true));
            queries.Add(new OfflineRegistryQuery("Streams", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Streams", true));
        }
        else if (hiveName.Equals("USRCLASS.DAT", StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(new OfflineRegistryQuery("MuiCache", @"Local Settings\Software\Microsoft\Windows\Shell\MuiCache", false));
            queries.Add(new OfflineRegistryQuery("BagMRU", @"Local Settings\Software\Microsoft\Windows\Shell\BagMRU", true));
            queries.Add(new OfflineRegistryQuery("Bags", @"Local Settings\Software\Microsoft\Windows\Shell\Bags", true));
        }

        return queries;
    }

    /// <summary>Enumerates keys under path without building a full list; yields one-by-one to reduce memory for large subtrees.</summary>
    /// <summary>Counts the keys a traversal left out for being nested too deep.</summary>
    internal sealed class TraversalLimit
    {
        public int TooDeep { get; set; }
    }

    private static IEnumerable<RegistryKeyAbstraction> EnumerateKeys(RegistryKeyAbstraction root, string path, bool recursive,
        TraversalLimit limit)
    {
        var startKey = FindKey(root, path);
        if (startKey == null)
            return Array.Empty<RegistryKeyAbstraction>();
        return recursive ? Traverse(startKey, k => k.SubKeys, limit) : new[] { startKey };
    }

    /// <summary>
    /// The key and everything under it, parents first and subkeys in stored order, at most <see cref="MaxKeyDepth"/>
    /// levels down. An explicit stack instead of recursion: a forged hive with very deep nesting must not overflow the
    /// thread's stack, which would end the process.
    /// </summary>
    internal static IEnumerable<T> Traverse<T>(T start, Func<T, IReadOnlyList<T>> subKeys, TraversalLimit limit)
    {
        var stack = new Stack<(T Key, int Depth)>();
        stack.Push((start, 0));
        while (stack.Count > 0)
        {
            var (key, depth) = stack.Pop();
            yield return key;
            var children = subKeys(key);
            if (children.Count == 0)
                continue;
            if (depth >= MaxKeyDepth)
            {
                limit.TooDeep += children.Count;
                continue;
            }
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push((children[i], depth + 1));
        }
    }

    private static RegistryKeyAbstraction? FindKey(RegistryKeyAbstraction root, string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        foreach (var part in parts)
        {
            var next = current.SubKeys.FirstOrDefault(k =>
                k.KeyName.Equals(part, StringComparison.OrdinalIgnoreCase));

            if (next == null)
                return null;

            current = next;
        }

        return current;
    }

    private int EmitKeyEvents(string hivePath, string resolvedPath, string hiveName, RegistryKeyAbstraction key, string queryName, HiveSource source)
    {
        var emitted = 0;
        var keyPath = $"{hiveName}\\{key.KeyPath}";
        var keyTime = key.LastWriteTime?.UtcDateTime ?? DateTime.UtcNow;

        var baseFields = new Dictionary<string, object>
        {
            ["HiveName"] = hiveName,
            ["HivePath"] = hivePath,
            ["SnapshotPath"] = resolvedPath,
            ["KeyPath"] = key.KeyPath,
            ["QueryName"] = queryName,
            ["Mode"] = "Offline",
            ["Parser"] = "Registry",
            ["OfflineHiveSource"] = source.Label,
            ["ConsistencyScope"] = source.ConsistencyScope
        };
        if (source.UsedSnapshot && _snapshotContext != null)
            baseFields["SnapshotTimeUtc"] = _snapshotContext.CreationTimeUtc;
        // Whose hive this is: several users' NTUSER.DAT give the same key paths.
        if (source.User is not null)
            baseFields["HiveUser"] = source.User;
        if (source.UserSid is not null)
            baseFields["HiveUserSid"] = source.UserSid;
        if (source.UserSource is not null)
            baseFields["HiveUserSource"] = source.UserSource;

        foreach (var value in key.Values)
        {
            var valueData = value.ValueData?.ToString() ?? string.Empty;
            // Readable form of string and number values: ValueData below is the raw bytes as hex, cut at 200
            // characters (≈33 UTF-16 characters), which loses most paths and command lines.
            var valueText = DecodedText(value.ValueType.ToString(), valueData);
            if (value.ValueDataRaw is byte[] bytes)
            {
                valueData = BitConverter.ToString(bytes).Replace("-", " ");
                if (valueData.Length > 200) valueData = valueData.Substring(0, 200) + "...";
            }

            foreach (var evt in BuildOfflineRegistryValueEvents(
                baseFields,
                keyPath,
                keyTime,
                queryName,
                key.KeyPath,
                value.ValueName,
                value.ValueType.ToString(),
                valueData,
                value.ValueDataRaw as byte[],
                resolvedPath,
                null,
                valueText))
            {
                EventProduced?.Invoke(this, evt);
                emitted++;
            }
        }
        return emitted;
    }

    /// <summary>
    /// Test seam: builds the same <see cref="ActivityEvent"/> sequence as live offline hive enumeration for one registry value.
    /// </summary>
    internal static List<ActivityEvent> BuildOfflineRegistryValueEventsForTest(
        Dictionary<string, object> baseFields,
        string registryObjectKeyPathFull,
        DateTime keyLastWriteUtc,
        string queryName,
        string keyPathRelative,
        string valueName,
        string valueType,
        string valueDataDisplay,
        byte[]? valueRaw,
        string resolvedPath,
        Func<byte[], IReadOnlyList<ShimCacheEntry>>? shimParserOverride = null,
        string? valueText = null) =>
        BuildOfflineRegistryValueEvents(
            baseFields,
            registryObjectKeyPathFull,
            keyLastWriteUtc,
            queryName,
            keyPathRelative,
            valueName,
            valueType,
            valueDataDisplay,
            valueRaw,
            resolvedPath,
            shimParserOverride,
            valueText);

    /// <summary>Longest decoded value text kept (characters).</summary>
    private const int MaxValueTextLength = 4096;

    /// <summary>
    /// The registry library's decoded value for string and number types (REG_SZ, REG_EXPAND_SZ, REG_MULTI_SZ,
    /// REG_DWORD, REG_QWORD), bounded; null for binary and other types.
    /// </summary>
    internal static string? DecodedText(string valueType, string decoded)
    {
        var isText = valueType.Equals("RegSz", StringComparison.OrdinalIgnoreCase)
            || valueType.Equals("RegExpandSz", StringComparison.OrdinalIgnoreCase)
            || valueType.Equals("RegMultiSz", StringComparison.OrdinalIgnoreCase)
            || valueType.Equals("RegDword", StringComparison.OrdinalIgnoreCase)
            || valueType.Equals("RegQword", StringComparison.OrdinalIgnoreCase);
        if (!isText)
            return null;
        decoded = decoded.TrimEnd('\0');
        return decoded.Length > MaxValueTextLength ? decoded[..MaxValueTextLength] : decoded;
    }

    private static List<ActivityEvent> BuildOfflineRegistryValueEvents(
        Dictionary<string, object> baseFields,
        string registryObjectKeyPathFull,
        DateTime keyLastWriteUtc,
        string queryName,
        string keyPathRelative,
        string valueName,
        string valueType,
        string valueDataDisplay,
        byte[]? valueRaw,
        string resolvedPath,
        Func<byte[], IReadOnlyList<ShimCacheEntry>>? shimParserOverride,
        string? valueText = null)
    {
        var events = new List<ActivityEvent>();
        var fields = new Dictionary<string, object>(baseFields)
        {
            ["ValueName"] = valueName,
            ["ValueData"] = valueDataDisplay,
            ["ValueType"] = valueType
        };

        var summary = $"{queryName}: {keyPathRelative}\\{valueName}";
        var primaryTimestamp = keyLastWriteUtc;
        if (valueText is not null)
            fields["ValueText"] = valueText;
        // Enrichment parses paths and numbers: give it the decoded value when there is one, not the hex.
        OfflineRegistryPersistenceEnrichment.Apply(queryName, keyPathRelative, valueName, valueText ?? valueDataDisplay, valueRaw, fields,
            ref summary);

        // BAM/DAM records per-user last-execution FILETIME under Services\bam|dam\...\UserSettings\<SID>.
        // These keys are reached by the recursive Services query; decode in place and anchor the event
        // at the actual execution time so it lands correctly on the timeline.
        if (BamDamParser.IsBamUserSettingsKey(keyPathRelative, out var bamComponent)
            && BamDamParser.TryDecodeLastExecution(valueName, valueRaw, out var bamLastExec))
        {
            var sid = BamDamParser.ExtractUserSid(keyPathRelative);
            fields["OfflineHiveDecoded"] = bamComponent;
            fields["BamComponent"] = bamComponent;
            fields["BamUserSid"] = sid;
            fields["BamExecutablePath"] = valueName;
            fields["BamLastExecutionUtc"] = bamLastExec.ToString("o", CultureInfo.InvariantCulture);
            primaryTimestamp = bamLastExec;
            summary = $"{bamComponent} last-exec: {valueName} @ {bamLastExec.ToString("u", CultureInfo.InvariantCulture)} (user {sid})";
        }

        // TaskCache records Scheduled Task registration metadata under ...\Schedule\TaskCache\Tasks\{GUID}.
        // The recursive TaskCache query reaches each per-task key; decode the safe fields in place — the Path
        // string and the FILETIMEs in DynamicInfo. Anchor the DynamicInfo event at last-run (else creation)
        // so it lands on the timeline at execution time, mirroring BAM/DAM.
        if (TaskCacheParser.IsTaskCacheTaskKey(keyPathRelative, out var taskGuid))
        {
            fields["TaskCache_Guid"] = taskGuid;
            if (valueName.Equals("Path", StringComparison.OrdinalIgnoreCase))
            {
                fields["OfflineHiveDecoded"] = "TaskCache";
                // Decode the full task path from the raw bytes — valueDataDisplay is hex and truncated to 200
                // chars, which would cut off long \Microsoft\Windows\... paths and break correlation.
                var taskPath = DecodeRegSz(valueRaw, valueDataDisplay);
                fields["TaskCache_Path"] = taskPath;
                summary = $"TaskCache task: {taskPath} ({taskGuid})";
            }
            else if (valueName.Equals("DynamicInfo", StringComparison.OrdinalIgnoreCase)
                && TaskCacheParser.TryDecodeDynamicInfo(valueRaw, out var tcCreated, out var tcLastRun, out var tcLastSuccess))
            {
                fields["OfflineHiveDecoded"] = "TaskCache";
                if (tcCreated.HasValue)
                    fields["TaskCache_CreatedUtc"] = tcCreated.Value.ToString("o", CultureInfo.InvariantCulture);
                if (tcLastRun.HasValue)
                    fields["TaskCache_LastRunUtc"] = tcLastRun.Value.ToString("o", CultureInfo.InvariantCulture);
                if (tcLastSuccess.HasValue)
                    fields["TaskCache_LastSuccessUtc"] = tcLastSuccess.Value.ToString("o", CultureInfo.InvariantCulture);
                primaryTimestamp = tcLastRun ?? tcCreated ?? keyLastWriteUtc;
                var crTxt = tcCreated?.ToString("u", CultureInfo.InvariantCulture) ?? "n/a";
                var lrTxt = tcLastRun?.ToString("u", CultureInfo.InvariantCulture) ?? "n/a";
                summary = $"TaskCache DynamicInfo ({taskGuid}): created={crTxt}, lastRun={lrTxt}";
            }
        }
        if (queryName.Equals("UserAssist", StringComparison.OrdinalIgnoreCase)
            && keyPathRelative.EndsWith("\\Count", StringComparison.OrdinalIgnoreCase)
            && valueRaw is byte[] uaBytes
            && UserAssistParser.TryDecode(valueName, uaBytes, out var uaDecoded))
        {
            fields["OfflineHiveDecoded"] = "UserAssist";
            fields["UserAssist_DecodedName"] = uaDecoded.DecodedName;
            fields["UserAssist_RunCount"] = uaDecoded.RunCount;
            if (uaDecoded.FocusCount.HasValue)
                fields["UserAssist_FocusCount"] = uaDecoded.FocusCount.Value;
            if (uaDecoded.LastExecutionUtc.HasValue)
                fields["UserAssist_LastExecutionUtc"] = uaDecoded.LastExecutionUtc.Value.ToString("o", CultureInfo.InvariantCulture);
            fields["UserAssist_RawValueName"] = uaDecoded.RawValueName;
            var lastTxt = uaDecoded.LastExecutionUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "n/a";
            summary = $"UserAssist: {uaDecoded.DecodedName} (runs={uaDecoded.RunCount}, last={lastTxt})";
        }

        events.Add(new ActivityEvent
        {
            Category = "Registry",
            Action = "Query",
            Timestamp = primaryTimestamp,
            Summary = TextSanitizer.ForDisplay(summary, 2048),
            ObjectRegistry = new WinDFIR.Core.Entities.RegistryKey(registryObjectKeyPathFull),
            Evidence = new List<EvidenceRef>
            {
                new EvidenceRef("RegistryHive", resolvedPath, collectedAt: DateTime.UtcNow)
            },
            Fields = fields,
            Confidence = "Medium"
        });

        if (queryName.Equals("AppCompatCache", StringComparison.OrdinalIgnoreCase)
            && valueName.Equals("AppCompatCache", StringComparison.OrdinalIgnoreCase)
            && valueRaw is byte[] shimBytes)
        {
            try
            {
                var stoppedEarly = false;
                var rows = shimParserOverride is not null
                    ? shimParserOverride(shimBytes)
                    : AppCompatCacheParser.Parse(shimBytes, out stoppedEarly);
                if (stoppedEarly)
                    fields["ShimCache_Truncated"] = "Decoding stopped before the end of the value (an entry that does not fit, or more entries than a real cache holds); the rows before that point are kept.";
                var controlSet = ExtractControlSetFromKeyPath(keyPathRelative);
                foreach (var row in rows)
                {
                    var rowTime = row.LastModifiedUtc ?? row.LastUpdateUtc ?? keyLastWriteUtc;
                    var rowFields = new Dictionary<string, object>(baseFields)
                    {
                        ["ValueName"] = "AppCompatCache",
                        ["ValueType"] = valueType,
                        ["ValueData"] = row.FilePath,
                        ["OfflineHiveDecoded"] = "ShimCache",
                        ["ShimCache_FilePath"] = row.FilePath,
                        ["ShimCache_ParseFormat"] = row.ParseFormat,
                        ["ShimCache_ControlSet"] = controlSet
                    };
                    if (row.LastModifiedUtc.HasValue)
                        rowFields["ShimCache_LastModifiedUtc"] = row.LastModifiedUtc.Value.ToString("o", CultureInfo.InvariantCulture);
                    if (row.LastUpdateUtc.HasValue)
                        rowFields["ShimCache_LastUpdateUtc"] = row.LastUpdateUtc.Value.ToString("o", CultureInfo.InvariantCulture);

                    events.Add(new ActivityEvent
                    {
                        Category = "Registry",
                        Action = "Query",
                        Timestamp = rowTime,
                        // The path comes from the evidence: shown without control or bidi characters (packaged-app
                        // entries are tab-separated); ShimCache_FilePath keeps it as stored.
                        Summary = TextSanitizer.ForDisplay($"ShimCache ({row.ParseFormat}): {row.FilePath}", 2048),
                        ObjectRegistry = new WinDFIR.Core.Entities.RegistryKey(registryObjectKeyPathFull),
                        Evidence = new List<EvidenceRef>
                        {
                            new EvidenceRef("RegistryHive", resolvedPath, collectedAt: DateTime.UtcNow)
                        },
                        Fields = rowFields,
                        Confidence = "Medium"
                    });
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The raw event is already in the list; say on it why the rows after the failure are missing.
                fields["ShimCache_DecodeError"] = TextSanitizer.ForDisplay(ex.Message, 512);
            }
        }

        return events;
    }

    /// <summary>Decodes a REG_SZ/REG_EXPAND_SZ value from its raw UTF-16LE bytes (full, untruncated). Falls back to the display string.</summary>
    private static string DecodeRegSz(byte[]? raw, string fallback)
    {
        if (raw == null || raw.Length < 2)
            return fallback;
        try
        {
            var len = raw.Length - (raw.Length % 2);
            return System.Text.Encoding.Unicode.GetString(raw, 0, len).TrimEnd('\0');
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>
    /// The <c>ControlSetNNN</c> a key is under. Key paths from a hive start with the root key's name
    /// (<c>ROOT\ControlSet001\…</c>), so the first two segments are looked at.
    /// </summary>
    internal static string ExtractControlSetFromKeyPath(string relativeKeyPath)
    {
        if (string.IsNullOrEmpty(relativeKeyPath))
            return string.Empty;
        return relativeKeyPath.Split('\\', 3).Take(2)
            .FirstOrDefault(s => s.StartsWith("ControlSet", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
    }

    private void EmitSnapshotWarning(string warning)
    {
        if (EventProduced is null)
            return;

        var timestamp = DateTime.UtcNow;
        var activityEvent = new ActivityEvent
        {
            Category = "System",
            Action = "Query",
            Timestamp = timestamp,
            Evidence = new List<EvidenceRef>
            {
                new EvidenceRef("VSS", "snapshot", null, timestamp)
            },
            Summary = warning,
            Fields = new Dictionary<string, object>
            {
                ["Warning"] = warning,
                ["Mode"] = "Offline",
                ["Component"] = "OfflineHiveRegistryProvider"
            },
            Confidence = "Low"
        };

        EventProduced?.Invoke(this, activityEvent);
    }
}
