# HostWitness Architecture

This document describes how HostWitness is put together as of **v1.6.0**: the projects, the data model, the collection pipeline, the snapshot bundle, and the case repository. Behavioural bounds of each artifact (what is and is not decoded) are in [LIMITATIONS.md](LIMITATIONS.md); forensic assumptions are in [FORENSIC_ASSUMPTIONS.md](FORENSIC_ASSUMPTIONS.md).

---

## 1. Design principles

- **Portable, single-run tool.** One self-contained executable; no installer, service, scheduled task or other persistence on the investigated host. The tool writes only to an output directory the analyst chooses (and its own `%AppData%\HostWitness` settings/session folder).
- **Read-only collection.** Providers read live APIs and files. Locked files are read through VSS or a private temp copy; evidence files are never opened for write.
- **Degrade, don't fail silently.** Missing privileges, a stopped VSS service, ETW drops, index eviction and partial copies are recorded as warnings and carried into the snapshot manifest, so "not seen" is never presented as "not present".
- **Recover only what is reliable.** Parsers for undocumented or version-dependent formats (BITS blobs, the WMI repository, `TaskCache` `DynamicInfo`) extract what they can verify and leave fields empty rather than guess.
- **Fact vs. inference.** Collected events describe what a source reported. Analysis (cross-source anomalies, trust assessment) produces separate, explicitly advisory output with its own confidence.
- **Forensic-first defaults.** Offline hive parsing and the strict profile are the default; the live registry inspector and process dumps are opt-in and flagged as non-forensic.

---

## 2. Solution layout

| Project | Output | Responsibility |
|---|---|---|
| `WinDFIR.Core` | library | Data model, normalization, activity index, MFT parser and raw disk access, VSS, snapshot export/import/verification, collection metadata and trust assessment, cross-source analysis, Sigma detection engine and built-in rules, case repository (sinks and intake) |
| `WinDFIR.Providers` | library | Collectors (`IProvider` implementations) and artifact parsers (`Parsers/`) |
| `WinDFIR.UI` | `HostWitness.exe` | WPF desktop app: live views, timeline, MFT, snapshot open/export, publishing |
| `WinDFIR.Agent` | `HostWitness.Agent.exe` | Headless console collector: runs providers for a fixed time, exports a snapshot, optionally publishes it |
| `WinDFIR.Tests` | — | xUnit tests (references Core, Providers and UI) |

Dependency direction is one-way: `UI` and `Agent` → `Providers` → `Core`. Core has no dependency on Providers or UI. Versions are set once in `Directory.Build.props`; `publish.cmd` is the build/test/publish entry point.

Main third-party packages: `Registry` (offline hive parsing), `OpenMcdf` (Jump List compound files), `ManagedEsent` (ESE databases via the OS `esent.dll`), `Microsoft.Data.Sqlite` / `SQLitePCLRaw` (browser history, SQLite export), `System.Management` (WMI), `System.Diagnostics.EventLog`, `YamlDotNet` (Sigma rules).

---

## 3. Data flow

```
              ┌────────────────────────── WinDFIR.Providers ──────────────────────────┐
 live APIs ──►│ LiveProcess, NetConnection, LiveService, ETWMonitor, EventLog, ...    │
 files     ──►│ OfflineHive, Prefetch, JumpList, RecentLnk, BrowserHistory, Tasks,... │
 offline   ──►│ .evtx, SRUDB.dat, qmgr.db, OBJECTS.DATA  (Parsers/ do the decoding)   │
              └──────────────┬─────────────────────────────────────────────────────────┘
                             │ IProvider.EventProduced (ActivityEvent)
                             ▼
               ActivityEventNormalizer.Normalize
                             ▼
               IActivityIndex  (InMemoryActivityIndex; capped, evicting)
                 │        │                  │
                 │        │                  └──► UI views (timeline, process, TCP, ...) via a bounded UI queue
                 │        └──► Cross-source analyzers ──► Anomaly events added back to the index
                 ▼
          SnapshotExporter ──► snapshot bundle (timeline/entities/manifest/raw/hashes.txt)
                                   │
                                   ├──► SnapshotImporter + SnapshotIntegrityVerifier ──► SnapshotActivityIndex (read-only review)
                                   ├──► CollectionTrustReport (red/amber/green)
                                   └──► IArtifactSink ──► central case repository
```

The MFT view is a separate path: `RawDiskReader` reads `$MFT` bytes and `MftParser` produces `MftEntry` records that the MFT view displays directly, without making `ActivityEvent`s. Only the opt-in `MftStagingProvider` turns MFT records into events. It streams a whole `$MFT` (a collected file, or a live volume through `RawDiskReader.OpenMftStream`) through `MftStagingScanner` and emits only executables and scripts in staging folders (§10).

---

## 4. Data model (`Core/Entities`, `Core/Normalization`)

Every collected fact is an **`ActivityEvent`**:

| Field | Meaning |
|---|---|
| `Timestamp` | UTC time of the activity |
| `Category` / `Action` | What happened, e.g. `Process`/`Start`, `Network`/`Connect`, `Persistence`, `Anomaly` |
| `SubjectUser`, `SubjectProcess` | Who did it (`UserKey`, `ProcessKey`) |
| `ObjectFile`, `ObjectRegistry`, `ObjectNetworkFlow`, `ObjectUrl` | What it was done to |
| `Evidence` | List of `EvidenceRef` pointing at the source (log record, file, registry path); exported bundles rewrite these to files under `raw/` |
| `Fields` | Source-specific key/value data (e.g. `OfflineHiveDecoded=BAM`, `TaskCache_LastRunUtc`) |
| `Confidence` | `High` / `Medium` / `Low` |
| `Summary` | Human-readable one-liner |

Older members (`EventType`, `LegacyEvidence`, `ProcessKey`, `NetworkKey`) are `[Obsolete]` and kept only for compatibility.

**Entity keys** make events correlatable across sources. `KeyGenerator` builds them:

- `ProcessKey` from boot ID + PID + create time, so PID reuse across reboots or within a session does not merge unrelated processes (`BootIdProvider` supplies the boot ID).
- `UserKey` from SID; `FileKey` from volume serial + file ID / path / hash; `RegistryKey` from a normalized path; `NetworkFlowKey` from the connection tuple; `HostKey` from machine SID + hostname.

`ActivityEventNormalizer` maps provider action names onto the canonical set (`Start`, `Stop`, `Open`, ...), keeping the original in `Fields["OriginalAction"]` when it changes; `TimeNormalizer` converts FILETIME / Unix times to UTC.

---

## 5. Collection layer (`WinDFIR.Providers`)

### 5.1 Provider contract

```csharp
public interface IProvider
{
    string Name { get; }
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    event EventHandler<ActivityEvent>? EventProduced;
}
```

Live providers keep producing events until stopped; static providers enumerate their source once after start. `ProviderLifecycleHelper` starts a provider set as a unit: if one fails to start, those already started are stopped and a `ProviderStartException` carries both the start error and any rollback errors. Stop errors are collected and returned rather than thrown.

### 5.2 Providers

| Group | Providers |
|---|---|
| Live system state | `LiveProcessProvider` (with token and Authenticode helpers; version strings from the language-neutral resource via `NeutralVersionInfo`), `NetConnectionProvider`, `LiveServiceProvider`, `ProcessApiCrossCheckProvider`, `LiveCrossViewProvider` (live cross-view checks, §7), `BootIdProvider` |
| Live activity | `ETWMonitorProvider` (process, file, registry, network subsets; its Kernel-* operational channels are absent on Windows 11, see LIMITATIONS §10), `EventLogProvider` (live channels or offline `.evtx`; with `SubscribeToNewRecords`, the UI stays subscribed to each live channel from a bookmark of the last record read) |
| Registry | `OfflineHiveRegistryProvider` (default; SYSTEM/SOFTWARE/NTUSER/USRCLASS, via VSS or raw disk), `RegistrySearchProvider` (live, opt-in) |
| File-system artifacts | `PrefetchProvider`, `JumpListProvider`, `RecentLnkProvider`, `BrowserHistoryProvider`, `ScheduledTaskProvider`, `StartupFolderProvider`, `PowerShellHistoryProvider`, `MotwProvider` (Mark of the Web) |
| Offline databases (opt-in) | `SrumProvider` (`SRUDB.dat`), `BitsProvider` (`qmgr.db`), `WmiProvider` (`OBJECTS.DATA`) |
| Inventory and MFT | `AmcacheProvider` (file and program entries into the index), `MftStagingProvider` (executables and scripts in staging folders, from a collected `$MFT` or a live volume) |
| Other | `ProcessMemoryDumper` (on-demand minidump/full dump, not a provider), `StubProvider` (test pipeline) |

Format decoding lives in `Providers/Parsers/`. `HiveLoader` opens every offline registry hive. A dirty hive (primary and secondary sequence numbers differ) has its `.LOG1`/`.LOG2` replayed in memory. Providers that load hives implement `IHiveReplayReporter`, and the manifest builder writes the outcomes as `hiveTransactionLogs`. The parsers cover Amcache, AppCompatCache, BAM/DAM, BITS, DestList, LNK, Prefetch, RecentDocs, PSReadLine, Scheduled Task XML, SRUM, TaskCache, UserAssist, WMI). `OfflineRegistryPersistenceEnrichment` adds decoded fields to offline-hive persistence events. `EseDatabaseReader` is the shared ESE reader: it copies the database to a private temp file and attaches it read-only with recovery off, so dirty-shutdown copies can be read without modifying evidence.

### 5.3 Back-pressure and drop accounting

- **ETW:** kernel callbacks enqueue lightweight captures into a bounded queue drained by a worker. High-frequency categories are throttled; queue overflow is counted as `BurstQueue`. Totals are exposed through `GetEtwThrottleStats` (`EtwThrottleStats`) and reported in the status bar, system events and the manifest.
- **Index:** `InMemoryActivityIndex` has a configurable cap (`Index.MaxEvents`, default 200,000; 0 = unbounded) and evicts the oldest events in batches; evicted counts are reported.
- **UI:** events for display go through a bounded UI queue. When rendering falls behind, excess display events are dropped (`uiBackpressureDroppedTotal`). The index still contains them.

`LiveCollectionAssessor` turns index eviction (permanent loss) and UI drops (display only) into a red/amber/green live-session status.

---

## 6. Index layer (`Core/Index`)

`IActivityIndex` is the query surface for every view and for analysis: lookups by process, user, file, network flow, time range, category/action and field value, plus `AddEvent` and `Clear`.

| Implementation | Use |
|---|---|
| `InMemoryActivityIndex` | Live collection. Thread-safe concurrent collections with secondary indexes per key type; capped with batch eviction; `TrimAllQueues` periodically reclaims memory from secondary indexes. Implements `IActivityIndexChangeFeed` (events after an id, eviction count, generation on `Clear`), which the live Timeline follows incrementally instead of re-reading the index every second. |
| `SnapshotActivityIndex` | Read-only index over a loaded snapshot or SQLite page. `AddEvent` is a no-op. |

`NetworkStatsAggregator` aggregates per-connection byte/packet counts from ETW network events for the Live TCP view.

---

## 7. Analysis layer (`Core/Analysis`)

Cross-source anomaly detection compares a live API view with a raw/offline view of the same objects and emits `Category="Anomaly"` events at advisory confidence:

| Analyzer | Live / first view | Raw / second view |
|---|---|---|
| `CrossSourceServiceAnalyzer` | WMI `Win32_Service` (`LiveServiceProvider`) | SYSTEM hive `Services` (Win32 services only) |
| `CrossSourceTaskAnalyzer` | On-disk Task XML | Registry `TaskCache` |
| `CrossSourceRunKeyAnalyzer` | Live registry `Run` keys (only when live registry is enabled) | Offline hive `Run` keys |
| `ProcessApiCrossCheckProvider` | Native process list | WMI `Win32_Process` (re-confirmed to filter process churn) |

**Live cross-view** (`LiveCrossView`, run by `LiveCrossViewProvider` at the start of a live session) compares independent user-mode views of the running system: PIDs that open but are not in the process list, running images missing on disk or in `$Extend\$Deleted`, images in an alternate data stream, and connection owners not in the list. A finding must hold in two looks 2 seconds apart; its event carries the process creation time so later consumers match it by PID and creation time.

**Triage** (`Core/Triage`): `SuspicionRules` scores a running process by visible, weighted rules (location, signature state, name, parent, command line, public connections, cross-view findings); `SuspiciousProcesses` builds the running set from the live process provider's Start/Stop events (in a live session, only events collected since it started) and backs the Suspicious Now tab.

`CrossSourceAnomalyDetector` holds the shared comparison logic (`MissingFromLive` / `MissingFromOffline`). `OfflineValueDecoder` converts the offline hive provider's hex-rendered values back into strings and integers for comparison. The three index-based analyzers run automatically in the Agent before export and on demand in the UI (`Advanced ▸ Cross-Source Anomalies...`); the process check runs during collection because it needs both live APIs.

### 7.1 Sigma detection (`Core/Detection/Sigma`)

A native Sigma engine matches event-log events against rules and emits `Category="Detection"` events (field `Detector=Sigma`).

- **`SigmaRuleParser`** compiles one YAML rule (YamlDotNet representation model). Rule files may be untrusted, so it refuses YAML anchors/aliases, documents over 100,000 nodes or nested deeper than 64 levels, and conditions nested deeper than 64 levels or over 10,000 tokens (and/or chains are n-ary nodes, so evaluation never recurses deeply), and rejects every unsupported construct (correlation rules, aggregations, `expand`, unknown modifiers or log sources) with a reason instead of approximating it.
- **`SigmaFieldMatcher` / `SigmaWildcard`** implement value matching: `*`/`?` wildcards with Sigma escaping, case-insensitive by default, and the modifiers `contains`, `startswith`, `endswith`, `all`, `cased`, `re` (with `i`/`m`/`s`; linear-time `NonBacktracking` engine, falling back to the backtracking engine with a 250 ms timeout only for backreferences/lookarounds), `windash`, `base64`, `base64offset`, `wide`/`utf16*`, `cidr`, `exists`, `gt`/`gte`/`lt`/`lte` and `fieldref`; keyword (field-less) lists search every field value.
- **`SigmaConditionParser`** parses conditions (`and`/`or`/`not`, parentheses, `1 of`/`all of` over a pattern or `them`) into an evaluation tree.
- **`SigmaLogSource`** maps `logsource` to channels, EventIDs and field renames, following SigmaHQ's reference mapping (`tests/thor.yml`): Sysmon EventIDs per category, `process_creation` also on Security 4688 (`Image`→`NewProcessName`, `ParentImage`→`ParentProcessName`), and a channel list per service. `SigmaEventView` exposes an event under Sigma's System field names (`EventID`, `Channel`, `Provider_Name`, `Computer`).
- **`SigmaRuleSet`** loads the built-in rules (embedded resources under `sigma/`, provenance in `ruleset.json`) and user folders; **`SigmaScanner`** buckets rules by channel, evaluates, and deduplicates on rule + computer + channel + record ID so a re-scan adds nothing twice; **`SigmaDetectionService`** is the entry point for both hosts (scan an index, format the summary, build the `sigmaScan` manifest entry).

**Live Sigma**: `LiveSigmaMonitor` scans events as the UI receives them, on one worker behind a bounded queue (drops counted). Event-log records use every rule; live process starts are presented by `LiveProcessSigma` under Sysmon field names, and only `process_creation` rules whose referenced fields (recorded by the parser, including the hash algorithms of `Hashes`) the live view provides are run.

The built-in set (`Detection/Sigma/Rules/`, DRL 1.1) is regenerated by `scripts/update-sigma-rules.py` from a SigmaHQ checkout, which keeps only rules this engine loads (checked with the Agent's `--sigma-check`). `SigmaRegressionTests` runs SigmaHQ's regression `.evtx` samples through the offline event log provider and the engine when `HOSTWITNESS_SIGMAHQ_DIR` points at a checkout.

### 7.2 Correlation hunts (`Core/Detection/Hunts`)

Built-in hunts correlate events from different artifacts and emit the same `Category="Detection"` events with `Detector=Correlation` (`DetectionEvents.IsDetection` covers both detectors). **`HuntRunner`** is the single entry point for UI and Agent: it runs every hunt over the index, skips hits already present, and builds the manifest entry `correlationHunts`. **`DownloadExecutionHunt`** joins browser downloads (written by the provider-side `BrowserDownloadReader`, fields in `BrowserDownload`) with execution observations from **`ExecutionEvidence`** (Prefetch, BAM, process starts; volume-independent path normalisation), in time linear in the number of events. A hit carries its evidence chain in `Hunt*` fields and its anchor event in `Source*` fields, which `DetectionSourceLocator` uses to jump back. The index normalises `Action`, so hunts match on fields, never on `Action`. Since v1.5.1, downloads are gathered by **`DownloadEvidence`**, which merges browser downloads with Mark of the Web (`MarkOfTheWeb`; `MotwProvider` reads `Zone.Identifier` streams) and Sysmon 15 records of the same file. **`PersistenceExecutionHunt`** joins persistence entries from **`PersistenceEvidence`** (Run keys, services, scheduled tasks with the TaskCache creation time, Startup folders, events 7045/4697/4698/Sysmon 13; **`CommandTarget`** resolves the program of a command line) with the same execution observations. `HuntRunner` de-duplicates download hits on the download and the run, and persistence hits on the run alone.

---

## 8. Snapshot layer (`Core/Snapshot`)

### 8.1 Bundle format

`SnapshotExporter` writes a `snapshot_*` folder:

```
snapshot_<timestamp>/
├── timeline.json     # events (written incrementally to limit peak memory)
├── entities.json     # entity keys referenced by the events
├── manifest.json     # collection metadata (below)
├── raw/              # copied evidence files (hives, .evtx, srum/, bits/, wmi/, amcache/ (hive + logs), browser DBs, ...; never a whole $MFT)
└── hashes.txt        # SHA-256 of every file above
```

Export and session save are capped at 500,000 events per run. Export **fails** rather than writing an incomplete `hashes.txt` if any copied raw file cannot be hashed. Locked artifacts are copied through VSS when `UseVssSnapshots` is on.

`manifest.json` is assembled by `CollectionMetadataBuilder`; the host-specific fields both the Agent and the UI write (trust inputs such as `offlineSources`, `eventLogChannels`, `indexEvictedEvents`, `providersAbandoned`, `collectionWarnings`, plus ETW/UI drop totals and `knownLimitations`) come from one shared `CollectionManifestBuilder` (Providers), so the two hosts cannot drift apart. Publishing goes through `CaseRepositoryPublisher` in both hosts (same wording, sanitized issues). Likewise both hosts run their providers through `ProviderSession` (per-provider event gates, start with rollback, bounded stop: 60 s per provider in the Agent; when the UI closes, 15 s per provider and 30 s in total plus a 2 s grace for the rest; abandoned providers are not disposed, and disposal of the others is bounded too, 10 s in total by default). The manifest includes the bundle format version `snapshotFormat`, a stable `collectionId` (GUID), `modeProfile`, the `preflight` report (`PreflightReport`: admin, VSS state, output directory writability, free space, enabled providers), `collectionSummary` (event counts and caps, artifact copy completeness, ETW and UI drop totals), registry mode, tool version (`ToolVersionProvider`) and `knownLimitations`.

**Format versioning.** `snapshotFormat` is `major.minor` (currently `1.0`, defined in `SnapshotFormat`). Bump the minor for additive changes older readers can ignore (new optional fields or files); bump the major when an older reader would misread the bundle (renamed or removed fields, changed meaning or layout). The exporter writes the value after applying caller-supplied manifest extras, so it cannot be overridden.

### 8.2 Opening and reviewing

`SnapshotBundleLocator` decides which directory a selected folder refers to (the folder itself if it holds `timeline.json`, otherwise the first `snapshot_*` child that does). `SnapshotOpenService` (used by the UI) resolves it once and passes that directory to the verifier, importer and trust assessor, and each of them also uses the same rule internally, so a parent folder's manifest can never be assessed for a child bundle's timeline. Manifest text is always read through `SnapshotBundleLocator.ReadManifestText`, so the format check and the trust report decode it identically.

- `SnapshotIntegrityVerifier` checks `hashes.txt` in both directions (every listed file matches, and no undeclared files exist). The UI warns before loading an unverified or failed bundle.
- `SnapshotImporter` loads `timeline.json` into a `SnapshotActivityIndex` and confines evidence references to the bundle's own `raw/` directory. It first checks `snapshotFormat` through `SnapshotFormat` and refuses a different major version or a value that is not a `major.minor` version; a newer minor of the same major and an unversioned (older) bundle still load.
- `CollectionTrustReport` reads only the manifest and produces a red/amber/green assessment per dimension (integrity, completeness, snapshot format, truncation, ETW drops, UI drops, artifact copies, VSS source, preflight, privilege, registry mode, and, when recorded, live event log channel coverage, per-file offline-source completeness and index eviction); missing fields are `UNKNOWN` and treated as caution. The UI shows it in the Collection Trust window.
- `SnapshotMerger` merges the live index into an export index and computes baseline-vs-snapshot diffs.

### 8.3 Other persistence

- `SqliteIndexPersistence` exports an index to SQLite (batched inserts in one transaction) and loads it back for offline query. Reads go through `SqliteExportSource`, which treats the file as untrusted evidence: unpooled read-only connections; a WAL-mode database (or one with a `-wal` beside it) is read from a private temp copy so no sidecar files appear next to the evidence; the `events` table must be an ordinary table with the expected columns and no generated columns; every string/blob is capped at 16 MB; newer or unrecognized `schema_version` values are refused; NULL, non-text and unparseable rows are skipped.
- `SessionPersistence` saves and restores the live index to `%AppData%\HostWitness\last_session` (`meta.json` + `timeline.json`); restore is still bounded by `Index.MaxEvents`.
- `VssSnapshotService` creates shadow copies through WMI, with admin/service pre-checks, mapped error codes, per-volume partial success and `HasSnapshotForPath` to tell VSS paths from live ones.

---

## 9. Case repository (`Core/Repository`)

Bundles from many hosts can be gathered into one repository laid out as `<repo>/<hostname>/<collectionId>/`.

| Type | Role |
|---|---|
| `IArtifactSink` | `PublishBundleAsync(bundleDir)` → `BundlePublishResult` (`Published`, `AlreadyPresent`, `Failed`); failures are results, not exceptions |
| `FileSystemArtifactSink` | Local, UNC or mounted-bucket target. Verifies the source bundle, stages into `.partial`, copies only missing or changed files, verifies the copy, then renames atomically |
| `HttpArtifactSink` | Uploads to an intake server (contract in `HttpIntakeContract`) with an optional bearer token; retries 429/503 after `Retry-After`, gives each request a size-based time limit, and reports the intake's reason for a refusal |
| `BundleIntakeService` | Transport-agnostic server side: stages received files per collection (GUID ids, plain relative paths only), enforces `IntakeLimits` (file, collection and file-count size, open collections, free disk), expires idle staging, then finalizes through `FileSystemArtifactSink` so HTTP and file publishes share one integrity gate |
| `IntakeRequestRouter` | The intake's request pipeline, shared by the HTTP front and in-process tests: concurrency limit, `IntakeRateLimiter` (per-address rate and authentication lockout), `IntakeAuth` (constant-time token comparison), routing, and one `IntakeAuditLog` JSON line per request |
| `HttpListenerBundleIntakeServer` | HTTP.sys front: refuses unsafe `IntakeServerOptions` (no token, or plaintext on a reachable prefix), sets HTTP.sys timeouts, runs the staging sweep. Hosted by `HostWitness.Agent.exe intake` |
| `ArtifactSinkFactory` | Picks the sink from the target (`http(s)://` → HTTP, anything else → filesystem) |
| `BundleLayout`, `KeyedAsyncLock` | Bundle discovery (newest `snapshot_*`), path sanitizing (reserved device names), and reference-counted per-collection locking |

Publishing is integrity-gated, idempotent on `collectionId`, and resumable. TLS is a certificate bound to the port with `netsh http add sslcert`; deployment, limits and the audit log are described in `docs/CaseRepositoryIntake說明.md`.

---

## 10. Low-level I/O and MFT (`Core/IO`, `Core/Mft`)

- `RawDiskReader` reads sectors from `\\.\PhysicalDriveN` and loads `$MFT` from a volume with an ordered fallback: raw volume → backup-privilege direct read (`BackupPrivilege`) → VSS. Each read is capped at 100 MB (`MftReadLimitBytes`, `RawReadLimitBytes`), and partial sources are labeled.
- `MftParser` detects the record size (1024/4096). It parses records into `MftEntry`: standard-information and file-name timestamps, in-use/deleted, directory flag, record and parent sequence numbers, time-stomp suspicion. It rebuilds full paths per source.
- `RawDiskReader.OpenMftStream` opens a live volume's whole `$MFT` as a forward-only `MftRunStream` over its data runs, with no 100 MB cap. `MftStagingScanner` makes one pass over the records. It keeps a folder map and the files with an executable or script extension, then resolves each path through the parent chain. A parent counts only when its sequence number matches, or is one higher for a freed folder. Only files under a staging folder are kept, the newest 50,000 at most.

---

## 11. Hosts

### 11.1 Agent (`WinDFIR.Agent/Program.cs`)

A linear run: parse arguments (output directory, collection seconds, `--providers=`, `--evtx/--srum/--bits/--wmi`, `--repo`, `--repo-token`, `--sigma[=<dirs>]`) → load Sigma rules if requested → check offline files (`OfflineSourcePreflight`: readable, not locked, one ESE page size; exit 1 before collecting otherwise) → build the provider set → subscribe each provider's events through the normalizer into an `InMemoryActivityIndex` → start providers → wait for the collection seconds, for the live event log provider's one-shot read (newest 20,000 records per channel, read forward from `newest − cap` so process creates precede later events), and for every offline file (`--evtx/--srum/--bits/--wmi`) to be parsed to the end, bounded by `--offline-timeout` (default 1800 s; providers implement `IOfflineSourceProvider`, waited on by `ProviderLifecycleHelper.WaitForOfflineSourcesAsync`) → stop providers → run the cross-source analyzers → run the Sigma scan → export a snapshot (with `sigmaScan`, `offlineSources` including per-file `OfflineFileResult`s, `collectionWarnings` and `indexEvictedEvents` in the manifest) → optionally publish it. `--sigma-check=<dir>` only validates a rule folder. Exit codes: 0 success, 1 export/general failure, 2 provider stop failure (export is skipped), 3 publish failure (the local bundle is intact), 4 `--sigma-check` found unloadable rules, 5 the snapshot was exported (and published) but evidence is incomplete: an offline file failed, was not reached, hit `--offline-timeout` or had undecodable records; the live event log read was stopped, a core channel (Security/System/Application) was unreadable or missing, or records could not be decoded; the index evicted events; the export cap was hit; or a provider did not stop within 60 s and was abandoned (its events are gated off before export; `providersAbandoned` in the manifest). The offline preflight failing is exit 1, before collection starts.

### 11.2 Desktop UI (`WinDFIR.UI`)

- **`MainWindow`** owns the live index, provider lifecycle, the UI event queue and refresh timers, snapshot open/export, SQLite export/load, session save/restore, publishing and the status bar diagnostics.
- **ViewModels** (`ViewModels/`) back each view: timeline, detections, Suspicious Now, live stream, process (live and static), live TCP, network, event log, autorun, Amcache, Prefetch, recent files, browsing history, system info, MFT (`MftViewModel` with one `MftTabViewModel` per source plus the merged "All sources" tab), and settings. `MainViewModel` holds tab selection and exposes `CurrentContentKey`, which drives the shared content area and toolbar.
- **`ViewRegistryService`** holds view instances and detached-window state, so detaching and restoring tabs does not live in `MainWindow` and a docking implementation could replace it later.

### 11.3 Settings and policy (`Core/Settings`)

`HostWitnessSettings` is loaded from `%AppData%\HostWitness\settings.json`: `Index` (event cap), `ProcessCache` (event-log/ETW process cache policy and the ETW throttle rate) and `Ui` (display options, raw hive sources, live-registry opt-in). `RegistryLivePolicy` is the single gate for the live registry inspector (dual opt-in in UI settings); the UI, Agent and manifest (`CollectionMetadataBuilder.IsLiveRegistryEnabled`) all consult it. `LayoutPersistence` stores window layout.

---

## 12. Testing

`WinDFIR.Tests` covers the parsers (with ground-truth comparisons against JLECmd / SrumECmd output and malformed-input robustness tests), offline hive decoding, event log mapping, snapshot export/import/security, collection metadata and trust, cross-source analyzers, the Sigma engine (modifiers, conditions, log-source mapping, rule loading, scanning; plus the opt-in SigmaHQ regression harness), the case repository sinks and HTTP intake, index and ETW pressure, and pure UI helpers such as the merged MFT builder. Run it through `publish.cmd -SkipPublish` or `dotnet test`. Validation procedures against real artifacts are in [VALIDATION_PLAYBOOK.md](VALIDATION_PLAYBOOK.md).

---

## 13. Known structural debt

- **`MainWindow` code-behind is large (about 3,000 lines, split by feature into partial files: `MainWindow.Lifecycle/DetachedTabs/Collection/Snapshot/OfflineLoads/Tools/Sigma.cs`).** Provider orchestration, snapshot/session handling and publishing still live in the window's code-behind rather than in services or view models, so they cannot be unit-tested. New features should go into Core services or view models, not the window (the Sigma scan follows this: logic in `Core/Detection/Sigma`, UI glue in the `MainWindow.Sigma.cs` partial).
- **Live registry** (`RegistrySearchProvider`) mixes the .NET registry API with P/Invoke and is kept only as an opt-in, non-forensic inspector; whether to remove it in a major version is open.
- **Obsolete `ActivityEvent` / `IActivityIndex` members** remain for compatibility and can be removed once no caller uses them.

Details and priorities: [TECH_DEBT.md](TECH_DEBT.md).

---

*Document last updated: 2026-12-06 (§8 total stop budget and bounded disposal in `ProviderSession`); 2026-12-06 (§8 `CollectionManifestBuilder`, `ProviderSession`, `SnapshotOpenService` shared by the hosts); 2026-12-06 (§13 MainWindow split into feature partials); 2026-12-05 (§11.1 exit 5 broadened after security review; `TextSanitizer`; fail-closed trust parsing); 2026-12-05 (§11.1 live event log newest-record window and completion wait; trust coverage signal); 2026-12-05 (§11.1 offline preflight, per-file results, warnings and eviction in the manifest); 2026-12-05 (§11.1 Agent waits for offline sources, `--offline-timeout`, `offlineSources` trust signal; §13 truncation item resolved); 2026-12-05 (§7.1 Sigma detection; §11.1 `--sigma`/`--sigma-check`; §13 Agent offline-source truncation); 2026-12-05 (§8.2 `SnapshotBundleLocator`; §8.3 `SqliteExportSource` hardening after security review); 2026-12-05 (§8 `snapshotFormat` versioning rule and import check); 2026-12-05 (full rewrite to match v1.3.1 code: data model, providers, analysis, snapshot bundle, case repository, Agent/UI hosts).*
