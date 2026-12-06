1. Live Response Limitations

Due to the nature of live response:

Collected data cannot represent a perfectly consistent system state

Volatile artifacts may change during acquisition

Some evidence may be overwritten before collection

2. Visibility Limitations

The tool cannot reliably detect:

Kernel-level rootkits

Firmware-level persistence

Hypervisor-based attacks

Fully hidden processes using advanced anti-forensics

3. Privilege-Related Limitations

Without elevated privileges, the tool may be unable to:

Access certain registry hives

Export protected event logs

Enumerate all system handles or drivers

These limitations must be explicitly reported in output.

Note on ETW throttling:

For stability, high-frequency ETW events (File/Registry/Network) may be throttled, which can cause some events to be dropped.

Separately, captures accepted from ETW into an internal bounded ingest queue are drained on normal shutdown; if the queue is saturated under burst load, additional captures are dropped and counted under a **BurstQueue** category. Those drops are included in ETW drop totals and surfaced to operators through the same mechanisms as per-category throttle reporting (including periodic system/query events and last-reported drop stats), not only as silent totals.

4. Integrity Limitations

Execution of the tool inherently alters system memory

Some artifacts may be affected by the act of observation

Perfect forensic isolation is not achievable on live systems

Snapshot open now verifies `hashes.txt` when present and warns before loading unverified or failed bundles. Imported `raw/` evidence references are also contained to the snapshot `raw/` directory and are no longer resolved outside the bundle.

Snapshot export **fails** (rather than emitting an incomplete `hashes.txt`) if any file under `raw/` cannot be read for SHA-256 hashing after copy, so integrity listing stays consistent with bundle contents.

5. Scope Limitations

The tool is not designed to:

Perform remediation or containment

Remove malware

Kill processes or services

Modify system configuration

6. Legal and Operational Limitations

Output must be interpreted by trained personnel

The tool does not replace full disk or memory imaging

Results must be corroborated with additional forensic methods

7. Live TCP View Data Limits

Sent/Recv Packets and Sent/Recv Bytes are populated from ETW Kernel-Network events when TransferSize/Size and Send/Recv opcode are present; otherwise they remain 0. NetworkStatsAggregator aggregates per-connection stats; Live TCP View merges them on refresh. DNS resolve results depend on network availability and system resolver configuration.

8. VSS Snapshot Limits

VSS requires Administrator elevation and the Volume Shadow Copy service (VSS) to be running. The tool performs pre-checks (IsRunningAsAdmin, IsVssServiceRunning) and reports clear warnings. WMI Create return codes (1â€“12) are mapped to readable messages (e.g. Access denied, Volume not found, Maximum shadow copies reached). When snapshot creation fails for a volume, the tool falls back to live paths for that volume; partial success is supported (some volumes from snapshot, others live). Multiple volumes are snapshotted separately (not a single point-in-time set); a consistency warning is shown. Use HasSnapshotForPath to determine whether a path is from VSS or live.

9. InMemory Index Limits

The in-memory index uses a configurable cap (Index.MaxEvents in settings.json and Settings UI; 0 = unbounded). Older events are evicted in batches; TrimAllQueues periodically reclaims memory from secondary indexes. Evicted-event counts are reported in the UI and in system events.

9a. Export and Session Save Caps

Snapshot export and session save load events with an upper bound (500,000 events per run) to avoid excessive memory use. Very large timelines may be truncated in a single export/save. Session restore back into the live in-memory index is still bounded by `Index.MaxEvents`; if that cap is lower than the saved session, the newest events are retained and the UI warns before restoring. Raw disk read (RawDiskReader.ReadSectors / ReadBytes) and PhysicalDrive-based MFT load by drive letter are capped at 100 MB per call to prevent OOM; when an MFT source hits that cap, the MFT tab status now explicitly warns that only the first segment was loaded and results may be incomplete. Snapshot export writes `timeline.json` incrementally (same JSON shape) to lower peak memory during large exports; SQLite index export batches row inserts within a single transaction to improve stability on large event sets without changing schema or file semantics.

10. ETW Throttling Visibility

ETW drop counts are reported in the status bar and via system events; high-frequency events can still be lost when throttled. Ingest-queue saturation (**BurstQueue**) uses the same class of visibility (totals, last-reported drops, and system events) as throttle-path drops.

10a. UI Queue Backpressure

When event producer throughput exceeds UI render throughput, the UI queue uses backpressure and may drop excess queued render events to keep the interface responsive. This does not remove events already persisted in the activity index, but it can reduce live visual completeness during bursts.

11. Process Tree Completeness

Process tree rendering depends on captured process start events. If capture starts late, parent/ancestor processes may be missing.

12. Process Memory Dump (Create Dump)

Live Process right-click **Create Dump > Create minidump / Create full dump** uses MiniDumpWriteDump (DbgHelp). Dumping other processes requires Administrator; same-user processes may work without elevation. Minidump = stack/modules (smaller file); full dump = full process virtual memory (large file). Output is a single process dump, not host physical memory.

13. Raw Disk / Offline Consistency

Raw disk read is available via RawDiskReader (ReadSectors/ReadBytes from \\.\PhysicalDriveN; requires Administrator; single read capped at 100 MB) and OfflineHiveRegistryProvider.AddRawHive(driveNumber, offsetBytes, sizeBytes, hiveName) when offset/size are known. MFT can be loaded by selecting one or more drive letters in Load from Volumes...; each selected volume opens in its own tab and uses raw volume first, then Backup privilege direct `$MFT`, and finally VSS snapshot, while keeping the per-read cap at 100 MB. `Load MFT file...` now auto-detects common exported MFT record sizes (1024 / 4096 bytes), but very unusual record layouts may still need external validation. For cross-volume comparison, **Merge all sources** builds a synthetic **All sources** tab that concatenates the entries already loaded in every per-source tab (no re-parse); each entry keeps its `Source` and drive-qualified full path. The merged tab is grouped by source (not time-sorted), is capped at the same display entry cap (with a truncation note), inherits the **PARTIAL / CAPPED MFT SOURCE** prefix if any source was partial, and is not refreshed automatically: after loading another source, merge again. CSV/JSON export applies to the selected tab (the merged tab included). If the source exceeds the 100 MB read cap, parsing still proceeds on the partial bytes and the UI surfaces an explicit **PARTIAL / CAPPED MFT SOURCE** status prefix plus a note with loaded bytes, logical `$MFT` size when known (and approximate percent), or that the total size could not be determined; this is separate from the MFT tab display entry cap (large parses may still be list-truncated for responsiveness). Offline hive analysis otherwise uses VSS snapshot or live paths. Usage details: `docs\RawDisk使用說明.md`.

14. Risk Mitigations (Summary)

| Risk | Mitigation |
|------|------------|
| File locking | VSS snapshot for locked hives; fallback to live path; Admin + VSS service required. |
| Rootkit / API hooking | Documented limitation; raw registry/MFT parsing is the only reliable mitigation (future). |
| Memory (OOM) | Configurable Index.MaxEvents; eviction; Evicted count in UI. |
| ETW high-frequency loss | Throttling and bounded ingest queue with visible drop counts (including BurstQueue); configurable throttle in settings. |

15. Export and Diagnostic Visibility of Risks

**Snapshot export (manifest.json):** When exporting from the UI or Agent, the manifest includes collection metadata such as `modeProfile`, `preflight` (`executionContext`, `isAdministrator`, `vssServiceRunning`, `useVssSnapshots`, `timeZoneDisplay`, `enabledProviders`, `outputDirectory`, `outputDirectoryWritable`, `availableFreeSpaceBytes`, `minimumRecommendedFreeSpaceBytes`, `warnings`, `errors`, and `collectSeconds` when available), `collectionSummary` (`sourceEventCount`, `exportedEventCount`, `eventCap`, `wasEventCountCapped`, `evidenceReferenceCount`, `rewrittenEvidenceReferenceCount`, `copiedArtifactFileCount`, `skippedEvidenceReferenceCount`, `failedEvidenceReferenceCount`, `wasArtifactCopyIncomplete`, `usedVssSnapshotForArtifactCopy`, `artifactCopyWarningCount`, `preflightWarningCount`, `preflightErrorCount`, `etwDroppedEventTotal`, `uiBackpressureDroppedTotal`), `registryMode` / `registryLiveEnabled`, and `knownLimitations` (short text for file locking/VSS, rootkit/API hooking, ETW throttling, UI backpressure). UI exports now run a preflight check for output-directory writability, free space, and VSS/admin state before export begins. This allows consumers of the snapshot to see collection-time risks, pre-export operational warnings, event-cap truncation state, artifact-copy completeness, and the execution context used to produce the bundle.

**Collection trust dashboard (read side):** When opening a snapshot, the UI now parses `manifest.json` and shows a red/amber/green **Collection Trust** window summarizing these caveats so they are not missed: integrity status, bundle completeness, event-cap truncation (`wasEventCountCapped`), ETW drops (`etwDroppedEventTotal`), UI backpressure (`uiBackpressureDroppedTotal`, flagged as live-view-only — it does not affect the persisted timeline per Â§10a), raw artifact copy completeness (`failed`/`skipped`), VSS artifact source, preflight warnings/errors, privilege, and registry mode. Missing fields are shown as `UNKNOWN` (treated as caution). It is re-openable via **File â†’ Collection Trust...**. Assessment logic lives in `WinDFIR.Core/Snapshot/CollectionTrustReport.cs` (unit-tested); display only, no data mutation.

**Diagnostic export (Help â†’ Export diagnostic info):** The generated text file includes ETW throttle total drops (if any) and a "Known limitations" section pointing to this document (file locking, rootkit/API hooking, ETW throttling, UI backpressure).

16. Offline registry: BITS, WMI indicators, SRUM (bounded)

Offline hive enumeration may emit structured fields for registry-only slices under `SOFTWARE\Microsoft\Windows\CurrentVersion\BITS` (BITS client area), `SOFTWARE\Microsoft\WBEM\CIMOM` (CIMOM configuration values), `SYSTEM\ControlSet00x\Control\WMI\Security` (per-namespace security storage), and `SOFTWARE\Microsoft\Windows NT\CurrentVersion\SRUM` (registry subtree when present). These are **indicators of configuration or presence from an offline hive**, not proof of transfers, execution, or malicious WMI event subscriptions. **BITS:** the registry slice does not decode the BITS job database; for queued transfers, load `qmgr.db` with the BITS provider (§24). **WMI persistence:** the registry slice does not enumerate `__EventFilter` / `__EventConsumer` / `__FilterToConsumerBinding` objects; CIMOM and namespace-security keys are supplementary context only. For subscriptions, load `OBJECTS.DATA` with the WMI provider (§25). **SRUM:** the registry slice does not read `SRUDB.dat`; for usage tables, load it with the SRUM provider (§23). The three file-based providers are opt-in and have their own bounds, described in those sections.

17. Scheduled Tasks (on-disk XML)

`ScheduledTaskProvider` parses Task Scheduler **XML definitions** under `%WinDir%\System32\Tasks` (recursively) and emits one `Persistence` / `ScheduledTask` event per task with triggers, actions (Exec command/args, ComHandler ClassId), principal (UserId/RunLevel/LogonType), and registration metadata. Files are read as UTF-16 (the real on-disk encoding). **Bounds:** this provider parses the **on-disk XML only**. The registry `TaskCache` store is decoded separately by the offline hive provider (§21: task path and `DynamicInfo` timestamps, not the binary `Actions`/`Triggers`/`SD` values). XML and TaskCache are reconciled by the cross-source scheduled-task check (§26), which flags a task present in only one of the two as a possible hiding indicator. Access to `System32\Tasks` may require Administrator; otherwise some tasks are skipped (reported via collection warnings). Timestamps prefer RegistrationInfo `Date`, then the earliest trigger `StartBoundary`, then file last-write time.

18. PowerShell history (PSReadLine)

`PowerShellHistoryProvider` reads each user profile's `AppData\Roaming\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt` and emits one `PowerShell` / `ConsoleHostHistory` event per command line, with the user, command text, and any matched well-known offensive-PowerShell keywords (`SuspiciousKeywords` — a heuristic triage aid, **not** proof). **Bounds:** PSReadLine history has **no per-line timestamps**, so every event from a file shares that file's last-write time. The format does not record success/failure — a line means the command was *accepted into history*, not that it ran successfully (events are emitted at Confidence=Medium). **Multi-line commands** are stored as multiple physical lines with no escaping and cannot be reliably reassembled, so each non-empty physical line is treated as one entry. Only PSReadLine console history is covered — this is not transcript logging, Script Block Logging (Event ID 4104), or Module Logging; corroborate with those when available. Reading other users' profiles may require Administrator.

19. BAM / DAM last-execution

Offline SYSTEM-hive enumeration now decodes Background/Desktop Activity Moderator entries under `...\Services\bam` (and `dam`) `...\UserSettings\<SID>`. Each executable value's first 8 bytes are an 8-byte FILETIME of **last execution**; the decoded event carries `OfflineHiveDecoded=BAM`/`DAM`, `BamExecutablePath`, `BamUserSid`, `BamLastExecutionUtc`, and is timestamped at the execution time. **Bounds:** BAM records only the **most recent** execution per executable per user (not a run count or full history), the path is the raw NT device path (e.g. `\Device\HarddiskVolumeN\...`, not drive-letter-normalized), and BAM presence/behavior varies by Windows build. Corroborate with Prefetch, Amcache, UserAssist, and event logs. Decoding rides the existing recursive `Services` query (no extra hive read).

20. Startup folders

`StartupFolderProvider` enumerates the All-Users (`ProgramData\...\Start Menu\Programs\StartUp`) and per-user Startup folders and emits a `Persistence` / `StartupFolder` event per entry, resolving `.lnk` shortcut targets via the LNK parser. **Bounds:** only the file-system Startup folders are covered (registry Run/RunOnce/Winlogon persistence is handled separately by the offline hive provider); `desktop.ini` is ignored; the entry timestamp is the file's last-write time (when the item was placed), not an execution time. Reading other users' Startup folders may require Administrator.

20a. Mark of the Web (Zone.Identifier)

`MotwProvider` reads the `Zone.Identifier` alternate data stream of files in each profile's `Downloads` (4 levels deep), `Desktop`, `Documents` (2), `AppData\Local\Temp` (3 — where Explorer puts files opened from an archive, which inherit the archive's mark) and Outlook's attachment cache `INetCache\Content.Outlook` (2), plus the live user's Downloads/Desktop/Documents when they are redirected out of the profile (OneDrive, a data drive). One `File` / `Motw` event per marked file: zone (`MotwZoneId`, `MotwZone`), `MotwHostUrl`, `MotwReferrerUrl`, the writing app's package (`MotwLastWriterPackageFamilyName`), size, creation/modification times; the event time is the file's **creation** time. Snapshot export copies the stream into `raw/motw/<file>_Zone.Identifier`.

**Bounds:** other users' redirected folders are not followed (their folder settings live in their own hive); junctions/links are skipped; at most 50,000 files are checked per profile, folders being read lazily (a collection warning is recorded when a file is left unchecked) and 64 KiB read per stream. The mark is written by browsers, mail/chat clients, Explorer and some archive tools — **not** by curl, PowerShell `Invoke-WebRequest`, BITS or most command-line downloads, and it is lost when a file is copied to FAT/exFAT or a network share without stream support, and can be deleted by the user ("Unblock") or an attacker. The creation time is only an approximate download time: a file downloaded again to the same name usually keeps the first creation time. Offline (a KAPE folder copy, an image mounted as a folder) works only if the copy kept alternate data streams; the MFT reader does not parse named streams.

21. Scheduled Task registration (TaskCache)

Offline SOFTWARE-hive enumeration decodes the Scheduled Task registration cache under `Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks\{GUID}`. Each per-task key's `Path` value (the task tree path) and the FILETIMEs embedded in its `DynamicInfo` value are surfaced as `OfflineHiveDecoded=TaskCache` events carrying `TaskCache_Guid`, `TaskCache_Path`, `TaskCache_CreatedUtc`, `TaskCache_LastRunUtc`, and (on newer builds) `TaskCache_LastSuccessUtc`; the DynamicInfo event is timestamped at last-run (else creation). **Bounds:** this decodes only the registration metadata, **not** the task's command line — the binary `Actions`/`Triggers` blobs are deliberately left unparsed (the on-disk Task XML provider, §17, already provides the command; a mis-parsed action blob would inject false evidence). `DynamicInfo` byte offsets vary by Windows build, so every FILETIME read is range-checked (year 2000–2100): a wrong offset on an unexpected layout yields a missing field, never a fabricated timestamp. Correlate the GUID with the on-disk Task XML and the `Schedule\TaskCache\Tree` registry path to confirm a task. Decoding rides the existing recursive TaskCache query (no extra hive read).

22. Offline event log (.evtx) loading

The event log provider can parse exported `.evtx` files (from a dead box, VSS copy, or another tool) instead of the live host's channels — `File ▸ Load Event Log (.evtx)...` in the UI, or `--evtx=<file1,file2,...>` for the agent. When any `.evtx` is supplied the provider runs in **offline-only mode** (it does not also read the live host). Each record's channel is resolved from the record itself, so a `Security.evtx` still maps event ID 4688 to Process/Start; events are tagged `Mode=Offline` and `OfflineSource=<path>`, and the source `.evtx` is bundled into the snapshot's `raw/evtx/` on export so the evidence travels with the bundle. **Bounds:** reading uses the Windows Eventing API (`EventLogReader` with `PathType.FilePath`), so it requires the OS to be able to open the file — a corrupt/dirty `.evtx` (not cleanly closed) may need `wevtutil` recovery first, and channels with custom message DLLs render generic text without the provider installed (the record itself is still kept: before 2026-12 a record whose provider was not installed on the analysis machine — e.g. a Sysmon `.evtx` read on a workstation without Sysmon — was silently dropped because its level name could not be resolved; the level now falls back to the standard names); offline files are read to the end (the 20,000-record per-log cap applies only to live channels; until 2026-12-05 it also applied per offline file and silently dropped the newest records); offset/format edge cases are the OS parser's, not ours. The agent checks every supplied file before collecting (missing, empty, folder, access denied, locked by Windows, SRUM/BITS ESE page-size conflict) and exits with code 1 without collecting if one fails. It then parses every file to the end regardless of its collection seconds (bounded by `--offline-timeout`, default 1800 s). The result for each file (events read, error, warning such as skipped records or a SRUM table cap) is recorded under `offlineSources` in the manifest: any failed or unreached file is red in Collection Trust and makes the agent exit with code 5 (the bundle is still exported), warnings are amber. Events evicted from the full in-memory index (`Index.MaxEvents`, default 200,000; the oldest-inserted, i.e. the live evidence collected first, go first) are recorded as `indexEvictedEvents`, shown red, and make the agent exit with code 5, as does exceeding the 500,000-event export cap. Records an offline file could not decode are counted (`recordsSkipped`) and make it incomplete. `--offline-timeout` cannot interrupt a read blocked in I/O (e.g. a stalled network share); instead each provider gets at most 60 s to stop, and one that does not is abandoned: its thread may keep running, but its events are cut off before export, the agent still exports and exits 5, and the manifest lists it in `providersAbandoned` (Collection Trust "Provider shutdown", red). Evidence that provider had not yet produced is missing. Collection Trust treats missing or wrongly typed fields in these entries as unknown or incomplete, never as complete, and strips control/bidi characters from every value it displays. The same applies to `--srum`, `--bits` and `--wmi`. A corrupt `.evtx` that the Windows reader cannot open yields no events; only the records read before a mid-file error are kept.

22a. Live event log channels

Live collection reads a **one-time snapshot** of Security, System, Application and the PowerShell, WMI-Activity, Task Scheduler, Defender and Sysmon operational channels; it does not subscribe to events written afterwards. Each channel yields its **newest** 20,000 records, oldest of those first (the newest record ID is looked up and the channel is read forward from `newest − 20,000`, so process-key linking still sees creates before later events). Until 2026-12-05 the oldest 20,000 were read instead, so recent activity on a busy host was missed. Older records beyond the cap are not collected. The manifest lists every channel under `eventLogChannels` (records read, records in the log, truncated, completed, error) and `eventLogReadComplete`. Channels that do not exist are recorded too: a missing Security/System/Application is an error, a missing optional channel (e.g. Sysmon) is listed as not installed, since unregistering a channel is also an anti-forensics move. Collection Trust shows a capped channel or an unreadable optional channel as amber; an unreadable or missing core channel (e.g. Security without elevation), records that could not be decoded, and a read stopped before it finished as red. The agent waits for this read like it waits for offline files (bounded by `--offline-timeout`; a full read can take tens of seconds, longer than the default 30 s collection) and exits with code 5 if it was stopped, a core channel could not be read (so a non-elevated run exits 5) or records could not be decoded; a UI export taken before the read finished is marked incomplete. Record IDs are assumed contiguous within a channel; a gap would only make the window hold fewer than 20,000 records.

23. SRUM (System Resource Usage Monitor)

The SRUM provider parses `SRUDB.dat` (an ESE database) — `File ▸ Load SRUM (SRUDB.dat)...` in the UI, or `--srum=<file>` for the agent — and emits one event per provider-table row: per-app/per-user **network data usage** (bytes sent/received), network connectivity, and application resource/energy usage, each timestamped. `AppId`/`UserId` integers are resolved through `SruDbIdMapTable` to application strings and user SIDs. Reading uses ManagedEsent (the OS `esent.dll` engine), and the database is copied to a temp file and attached **read-only with recovery off**, so a dirty-shutdown forensic copy can be read without its transaction logs and without ever modifying the evidence. The source `SRUDB.dat` is bundled into `raw/srum/` on export. **Bounds:** SRUM aggregates usage into ~hourly buckets, so timestamps are bucket boundaries, not exact event times; values are cumulative counters maintained by Windows; only the well-known provider tables are decoded (other GUID tables are skipped); each table is capped at 100,000 rows (with a truncation warning) because SRUM is high-volume; reading requires the OS ESE engine to open the page size/format (validated against SrumECmd output on a real database). SRUM is **opt-in** (not part of default live collection).

24. BITS (Background Intelligent Transfer Service)

The BITS provider recovers queued transfer entries from `qmgr.db` (an ESE database) — `File ▸ Load BITS (qmgr.db)...` in the UI, or `--bits=<file>` for the agent — and emits one event per `Files`/`Jobs` record (download events carry the source URL and local destination path; jobs carry the job name and owner SID). The source `qmgr.db` is bundled into `raw/bits/` on export. **Bounds:** in the modern `qmgr.db` format each row stores its data in a single undocumented, version-dependent binary blob, so rather than guess struct offsets (which would risk fabricating fields) the parser performs **conservative UTF-16 string extraction** — it pulls the readable strings (URLs, local/UNC paths, job names, SIDs) out of each blob and classifies them, but does **not** decode byte counts, transfer state, or per-file ordering, and does not recover the per-transfer timestamps (events are anchored at the `qmgr.db` file's last-write time, not the transfer time). The ESE page size is a per-process global, so a session that already opened a different-page-size ESE database (e.g. SRUM's `SRUDB.dat`) cannot also open `qmgr.db` until the app is restarted; this surfaces as a clear warning rather than wrong data. Validated against a real `qmgr.db` (recovers Firefox/Chrome updater download URLs and destinations).

25. WMI persistence (OBJECTS.DATA)

The WMI provider recovers event-subscription persistence from the CIM repository `OBJECTS.DATA` — `File ▸ Load WMI (OBJECTS.DATA)...` in the UI, or `--wmi=<file>` for the agent — and emits one `Persistence` event per `__EventFilter` (with its WQL query), event consumer, and `__FilterToConsumerBinding` (the consumer↔filter tie). The source `OBJECTS.DATA` is bundled into `raw/wmi/` on export. **Bounds:** fully parsing the CIM repository (classes/instances via INDEX.BTR/MAPPING) is large and version-sensitive, so — like PyWMIPersistenceFinder — this is a **triage-level string extraction**: it matches the readable instance patterns (`<Class>EventConsumer.Name="…"`, `__EventFilter` + WQL query, binding references) and deliberately ignores class definitions / provider registrations (which carry property declarations but no instance values), so it reports the subscription picture, not schema noise. It does **not** decode the consumer's command-line/script **payload** (that requires a real CIM parse such as python-cim) — a recovered consumer name/binding is a pivot, not the full action. Validated against a real `OBJECTS.DATA` (recovers the default `SCM Event Log` subscription without emitting the dozen class-definition hits as findings). WMI is **opt-in** (not part of default live collection).

26. Cross-source anomaly detection (live vs offline)

A live tool cannot guarantee it sees an object a kernel/firmware implant hides, but a discrepancy between what a **live API** reports and what the **raw/offline** source shows is a high-value tampering/hiding indicator. `CrossSourceAnomalyDetector` compares the two views and emits `Category="Anomaly"` events. Four applications ship:
- **Services** — live `LiveServiceProvider` (WMI `Win32_Service`) vs the raw SYSTEM-hive Services.
- **Scheduled tasks** — on-disk Task XML (`%WinDir%\System32\Tasks`) vs the registry `TaskCache`.
- **Run keys** — the live registry API vs the raw hive (HKLM/HKCU `Run`). **No-op unless live registry collection is enabled** (off by default under the forensic policy).
- **Processes** — the native process list (`Process.GetProcesses`, an NtQuerySystemInformation path) vs WMI `Win32_Process`, captured live at collection time. Every discrepancy is **re-confirmed** by directly re-querying the API it appeared to be missing from, to filter out processes that start/exit between the two point-in-time snapshots.

An item in the raw/second source but missing from the live/first view (`MissingFromLive`) is a possible hiding indicator (e.g. a task whose XML was deleted while TaskCache still runs it, or a process hidden from one API); the reverse (`MissingFromOffline`) is a possible memory-only/injected or just-created item. The services/tasks/run-key checks run automatically in the agent (after collection, before export) and on demand in the UI (`Advanced ▸ Cross-Source Anomalies...`); the process check runs as a collection-time provider (it needs the two live APIs, so it cannot be re-run from a loaded snapshot). **Bounds:** findings are advisory **Amber/Low confidence** ("investigate"), never "confirmed rootkit" — benign causes exist (disabled or recently-removed services, collection timing). The offline set is filtered to user-mode (Win32) services because WMI does not enumerate kernel drivers (comparing them would be coverage noise). It is a no-op unless BOTH sources are present (the offline SYSTEM hive needs Administrator/VSS on a live host). Crucially, **WMI is itself a user-mode API**: a sufficiently privileged ring-0/firmware implant can lie to both WMI and the raw read, so this raises the adversary's cost and catches common hiding, but is a tripwire and corroboration aid — not a guarantee. (Presence is compared; image-path value comparison is deferred pending path normalization.)

27. Sigma rule detection

`Advanced ▸ Detection Scan (Sigma + hunts)...` in the UI, or `--sigma[=<dir>[,<dir>]]` for the agent, matches event-log events against Sigma rules with HostWitness's own C# engine (no external tools). It ships **2,088 built-in rules** from SigmaHQ (release r2026-07-01: `rules/windows`, status stable/test, level medium/high/critical; licensed under the Detection Rule License 1.1, not Apache-2.0 — see `WinDFIR.Core/Detection/Sigma/Rules/README.md`) and accepts the analyst's own rule folders; a user rule with the same `id` replaces the built-in one. Each match becomes a `Category=Detection` event in the Timeline and is listed in the **Detections** tab (grouped by rule, level, ATT&CK tactic/technique or host, with a jump back to the source event; with `RuleId`, `RuleTitle`, `RuleLevel`, `RuleAuthor`, `RuleUrl`, the matched record's `LogName`/`EventId`/`RecordId`, and the matched event's evidence and subject), is exported with the snapshot, and the agent records scan metadata under `sigmaScan` in the manifest. A re-scan does not repeat detections already present. Validated end-to-end against all 187 SigmaHQ Windows regression samples (real `.evtx` → offline event log provider → engine), plus `--sigma-check=<dir>` to validate a rule folder (2,395 of 2,403 SigmaHQ Windows rules load).

**Bounds:**
- **Leads, not verdicts.** Rules have false positives (listed in `RuleFalsePositives`); a match says an event fits a pattern, not that it is malicious. Rule quality is SigmaHQ's / the rule author's.
- **Only event-log events are scanned.** Rules match on the fields the event log provider extracts: named `EventData` values and `UserData` leaf values, plus `EventID`/`Channel`/`Provider_Name`/`Computer`. Rules for other telemetry (`file_access`, `file_rename` — EDR-only categories) are rejected as unsupported rather than silently never matching.
- **Coverage follows collection.** The live collector reads Security/System/Application and the PowerShell, WMI-Activity, Task Scheduler, Defender and Sysmon operational channels, the newest 20,000 records per log (§22a); rules for other channels only fire on offline `.evtx` files that contain them. Most rules (process_creation, registry, file, network …) need **Sysmon**; without it, `process_creation` rules fall back to Security 4688 (`Image`→`NewProcessName`, `ParentImage`→`ParentProcessName`), which lacks fields such as `OriginalFileName`, `Hashes`, `ParentCommandLine`, and needs command-line auditing enabled for `CommandLine`.
- **Not supported:** correlation rules and aggregation conditions (`| count()`), `expand` placeholders, rule collections (multi-document YAML), YAML anchors/aliases. Unsupported rules are skipped with a stated reason (shown after a scan and by `--sigma-check`). Keyword (field-less) rules search every extracted field value, not the rendered message text.
- **Untrusted rule folders are bounded:** files over 1 MB, more than 20,000 files per folder (reparse points, hidden and system files skipped), more than 100,000 YAML nodes, YAML nested deeper than 64 levels, conditions nested deeper than 64 levels or longer than 10,000 tokens, and identifier names over 256 characters are refused. Wildcards and `|re` use the linear-time `NonBacktracking` regex engine (with only a 5 s per-value backstop, since its first match on a long value can take a few hundred ms on a loaded CPU); a `|re` pattern that needs backtracking (backreferences, lookarounds) falls back to the backtracking engine with a 250 ms per-value timeout, and a timed-out value counts as no match (the count is reported). A user rule with the same `id` as a built-in rule replaces it — every replacement is listed in the scan summary and counted in the manifest (`builtInRulesOverridden`), because a replacement can weaken a built-in detection.
- **Field integrity:** an `EventData` value whose name collides with a field the provider derives from the record's System section (`LogName`, `EventId`, `RecordId`, `MachineName`, `Source`, `Level`, …) is stored as `EventData_<name>` so evidence cannot re-route its own channel or EventID. Detections already present in an opened snapshot are trusted for de-duplication, so a tampered snapshot could suppress re-scan results — verify snapshot integrity first.
- **Index capacity:** detections are ordinary events, so the in-memory index cap (§9) applies to them too.

27a. Correlation hunt: download-then-execute

The same scan (UI menu above, agent `--sigma`) runs a built-in correlation hunt with no rules to load: a file a browser downloaded that later **ran** — from the path it was saved to (`Downloaded file executed`), or for a downloaded archive (`.zip`, `.7z`, `.rar`, `.tar`, `.tgz`, `.gz`, `.cab`) from inside it (`Program from a downloaded archive executed`): Explorer's `%TEMP%\Temp1_<archive>\` folder or the folder named after the archive next to it (Extract All, 7-Zip "extract to folder"). Downloads come from Chromium `History` (`downloads` + redirect chain), Firefox `places.sqlite` (`downloads/*` annotations), Mark of the Web (`Zone.Identifier` streams, §20a; zone 3 Internet or 4 Restricted only) and Sysmon event 15 (a `Zone.Identifier` stream created, with its `Contents`; the writing program is named) — records of the same file within 10 minutes of a browser download (start − 10 min … end + 10 min) are merged into that download, so the chain lists every artifact that saw it (`Download seen by`), with the referrer when known; executions from Prefetch run times (up to 8 per file), BAM last-execution, and process-start events (live process list, ETW, Sysmon 1, Security 4688). One detection per download at the first run after it (a re-downloaded file starts a new window); level by delay: high ≤ 1 h, medium ≤ 7 days, low after. Hits are `Category=Detection` events with `Detector=Correlation`, listed in the Detections tab with the evidence chain (URL → saved to → executed path, delay, which artifacts saw the run) and a jump to the execution event; the manifest records `correlationHunts`.

**Bounds:**
- **Needs both halves.** No download records (history cleared or private browsing, and no MOTW — downloads by curl/PowerShell/BITS, a mark removed or lost on copy — and no Sysmon 15) or no execution evidence (Prefetch off — the default on some servers —, BAM absent, process not seen live and no Sysmon/4688) means no hit. A real KAPE extract with 38 download records (documents and archives) and 432 Prefetch files gave none, correctly: nothing ran from a download.
- **Path-based.** A file renamed or moved before running, or a program from an archive extracted elsewhere, opened by 7-Zip (random `7zO…` temp folder) or mounted from an ISO/VHD (new drive letter), is not linked. Drive letters are ignored when comparing (paths are compared from the volume root), so the same path on two volumes would match; network paths (`\\server\share`, `\Device\Mup`) are kept apart from local ones, so a program run through an admin share (`\\host\c$\…`) or by its 8.3 short name is not linked to its local download path.
- **Times are as recorded.** Browser, Sysmon and Prefetch times are UTC from the artifacts; a download seen only through MOTW is timed by the file's creation time, which can be older than the download (a re-download to the same name keeps it), and the chain says so; clock changes or skew between sources shift the delay and can drop a run that appears to precede its download.
- **Leads, not verdicts.** Installers and updates the user ran on purpose match too. A program extracted from a downloaded archive carries the archive's MOTW, so it could match both rules: each execution is reported once, preferring the archive hit.
- **Hostile evidence is bounded:** only real tables of a browser database are read (a view is ignored), with row limits (50,000 downloads per database) and values cut at 8,192 characters; execution and download records are only taken from the artifact that produces them (an event-log payload with a `PrefetchFileName` or `MotwFilePath` field is not Prefetch or MOTW evidence), at most 1,000 MOTW/Sysmon records are kept per file, Prefetch run times are capped at 8; matching is linear in the number of events and the agent stops the hunts after 10 minutes and exports without them. Like Sigma, correlation detections already present in an opened snapshot are trusted for de-duplication, so a tampered snapshot could suppress a hunt result or carry a fake one — verify snapshot integrity first.

27b. Correlation hunt: persistence-then-execute

The same scan runs a second built-in hunt, `Persisted program executed`: a program that a persistence entry starts and that **ran** at or after the entry was set up. Persistence entries come from Run/RunOnce keys (offline `NTUSER.DAT`/`SOFTWARE`, live registry, Sysmon 13), services (offline `SYSTEM` `ImagePath`, System 7045, Security 4697), scheduled tasks (task XML `<Exec>` with the TaskCache creation time when the `SOFTWARE` hive is loaded, Security 4698 `TaskContent`) and Startup folders (`.lnk` target or the file itself); executions are the same as §27a (Prefetch, BAM, process starts). The program is taken from the command (quoted or not, `%SystemRoot%`/`%ProgramData%` and similar expanded; `%APPDATA%`/`%LOCALAPPDATA%`/`%TEMP%`/`%USERPROFILE%` resolve to the hive's profile for an `NTUSER.DAT` Run key, otherwise match that folder in any profile; service `\SystemRoot\…` and `system32\…` resolved). Entries for the same program are merged (set-up = earliest; an entry whose user is unknown, such as `%APPDATA%` from Sysmon 13, joins the matching profile's entries); one detection per program at its first recorded run at or after set-up, with any earlier run listed. Level: high when the program lives in a staging folder (`Temp`, `Downloads`, `Desktop`, `Users\Public`, `$Recycle.Bin`, `PerfLogs`, `Windows\Temp`/`Tasks`/`Debug`), else medium. ATT&CK tags: T1547.001 (Run key/Startup), T1543.003 (service), T1053.005 (task). Running the hunts again does not repeat a hit for the same run of the same program, even when the Run/service key was rewritten in between. The evidence chain shows the mechanism(s) and names, command, set-up time and where it comes from, executed time/path, which artifacts saw it, the delay. The manifest `correlationHunts` lists both hunts and `persistenceEntriesExamined`.

**Bounds:**
- **Only programs outside the Windows and Program Files folders** (and Defender's `ProgramData\Microsoft\Windows Defender\`) are hunted; `Windows\Temp`, `Windows\Tasks` and `Windows\Debug` are not excluded. An entry that runs a system program (`rundll32`, `powershell`, `mshta`, `wscript`, `cmd`) with a malicious argument is **not** reported — those programs run for many reasons, so their run proves nothing about the entry; review such entries in the Persistence/registry views or with Sigma. Scripts (`.ps1`, `.vbs`, `.bat`) are not matched (the recorded process is the interpreter). Only `.exe`, `.com` and `.scr` targets are matched.
- **Set-up times are often bounds, not facts.** Exact: event logs (7045, 4697, 4698, Sysmon 13) and the TaskCache creation time. Approximate (marked "the entry may be older" in the chain): a registry key's last write (any change to the Run key or service key moves it — so a program that ran before an unrelated later change is reported against the later time or not at all), a Startup file's write time, and a task XML `RegistrationDate` or trigger date, which the task's author writes: without a TaskCache entry the earlier of that date and the task file's own write time is used, and an author date in the future with no file time makes the set-up time **unknown** (every recorded run counts) — so a forward-dated task cannot hide its runs.
- **"First recorded run", not first run.** Prefetch keeps the last 8 run times and BAM only the last one; a program that has been running for months shows its oldest kept run.
- **Leads, not verdicts.** Per-user software that installs into the profile and starts at logon (sync clients, chat apps, updaters) matches by design: on a real KAPE extract (25,617 events, 458 resolvable entries) the hunt gave 4 hits, all legitimate (a Python scheduled task, an EDR watchdog service, a meeting-app updater task and a Run-key app).
- **Not covered:** WMI event subscriptions (consumer command not parsed), Winlogon/IFEO/AppInit/COM hijacks, DLL search-order and service DLLs (`ServiceDll`), browser extensions, drivers (`.sys`).
- **Path-based**, like §27a: a program replaced, renamed or run through another path is not linked; drive letters are ignored.
- **Hostile evidence is bounded:** persistence evidence is only taken from the artifact that produces it (an event-log payload with a `QueryName` or `TaskCache_*` field is not registry evidence), command lines are read up to 4,096 characters and task XML up to 64 KiB; unknown environment variables leave the entry unresolved rather than guessed. Offline registry string and number values are now also kept decoded in `ValueText` (up to 4,096 characters; IFEO `GlobalFlag`/`MitigationOptions`/`VerifierFlags` are shown in hex, e.g. `0x00000200`) — previously only the first 200 characters of the hex rendering were kept, so long service paths and Run commands were cut and service start types were not labelled.

---

*Document last updated: 2026-12-07 (§20a Mark of the Web provider; §27a downloads from MOTW and Sysmon 15); 2026-12-07 (§27b persistence-then-execute correlation hunt; offline registry values decoded in `ValueText`); 2026-12-06 (§27a download-then-execute correlation hunt); 2026-12-05 (§22 bounded provider stop, abandoned providers); 2026-12-05 (§22/§22a security review: exit 5 for eviction/export cap/core channel/undecodable records, not-installed channels recorded, fail-closed trust parsing, cooperative timeout); 2026-12-05 (§22a live channels read their newest records, coverage and completion recorded, agent waits for the read); 2026-12-05 (§22 offline files no longer capped at 20,000 records; per-file results, pre-collection file check, index eviction recorded); 2026-12-05 (§22 agent parses offline files to the end, `--offline-timeout`, `offlineSources`); 2026-12-05 (§27 Sigma rule detection; §22 offline records from providers not installed locally are no longer dropped; §13 merged "All sources" MFT view; §16/§17 point to the file-based BITS/WMI/SRUM providers and to TaskCache decoding/reconciliation, replacing stale "not parsed" statements); 2026-04-14 (§4 snapshot export fails if raw files cannot be hashed for `hashes.txt`); 2026-04-13 (§16 offline BITS/WMI/SRUM registry bounds; sections 9a / 10 / 13: BurstQueue ingest visibility; large export/SQLite stability; MFT partial-source UI clarity); 2026-03-19 (Â§9a / Â§13 note the explicit 100 MB truncation warning and `Load MFT file...` record-size auto-detection); 2026-03-18 (Â§13 MFT now uses per-source tabs, `Load from Volumes...`, and no refresh re-run); 2026-03-17 (Â§13 MFT now uses raw volume â†’ Backup privilege â†’ VSS ordered fallback); 2026-03-16 (Â§9a export/session caps); 2026-03-05 (Â§10a UI queue backpressure, Â§15 export visibility); 2026-02-02 (Â§13 Raw Disk, Â§14 risk mitigations).*


