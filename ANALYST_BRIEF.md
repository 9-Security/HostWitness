# HostWitness — Analyst Brief & Positioning

This document summarizes how HostWitness fits into Windows incident response workflows, its practical strengths and limits, and **enhancement goals** for upcoming releases. It reflects **v1.3.1** and is based on the project's documentation and source code, both of which are in this repository.

---

## Positioning

HostWitness is best placed on the **front line of Windows incident response**—between **EDR-style live observation** and **full disk or memory forensics**. It is not intended to deliver a final, standalone legal conclusion by itself; it is meant to **quickly answer the questions that matter most on-scene**: what is this host running right now, what happened recently, what persistence is present, which evidence should be preserved immediately, and whether the situation should be escalated to full forensic acquisition.

---

## Practical value

- **Initial intrusion assessment and scoping.** Live Process, Live TCP, ETW, and Event Log help surface active processes, connections, and traces of PowerShell, WMI, Task Scheduler, Sysmon, and related activity. Exported `.evtx` files from another host or a VSS copy can be loaded offline.
- **Reconstructing execution chains.** Browser History, Recent LNK, Jump List (including DestList), Prefetch, Amcache, BAM/DAM last-execution, PowerShell (PSReadLine) history, and Timeline together can link download, open, execution, and user interaction.
- **Persistence hunting.** Offline Hive coverage includes Run/RunOnce, Services, Winlogon, IFEO, StartupApproved, UserAssist, ShimCache, and similar keys. Startup folders, on-disk Scheduled Task XML, the registry `TaskCache`, and WMI event subscriptions (`OBJECTS.DATA`) are covered too.
- **Known-bad pattern matching.** A native Sigma engine scans event-log events with 2,088 built-in SigmaHQ Windows rules plus the analyst's own rule folders (UI or `Agent --sigma`); matches become `Detection` events in the timeline with rule, author and source link.
- **Spotting hiding and tampering.** Cross-source anomaly detection compares live API views with raw/offline sources (services, scheduled tasks, Run keys, processes) and flags discrepancies as advisory leads.
- **Dropped files and anti-forensics.** MFT views support in-use vs deleted paths, full paths, timestamp deltas, and time-stomp suspects, per volume or in a merged "All sources" view.
- **Usage and transfer evidence.** SRUM (`SRUDB.dat`) gives per-app network and resource usage; BITS (`qmgr.db`) recovers queued download URLs and destinations.
- **Handoff and downstream analysis.** Snapshot / SQLite export is not a raw file dump alone: it carries `modeProfile`, preflight output, `collectionSummary`, drop counts, and known limitations, which supports **defensibility** in reporting. Bundles can be published to a central case repository for multi-host engagements.

---

## Strengths

- **Single-pane Windows DFIR workstation:** live triage, offline hive, MFT, offline ESE/CIM artifacts, snapshot packaging, and portable SQLite fit in one workflow.
- **Clear separation of Forensic Strict vs Triage Fast**, with Live Registry and Create Dump called out as non-forensic / high-risk. This tells analysts what can serve as an evidence baseline and what is a triage-only aid.
- **Snapshot integrity:** hashes are verified before opening a snapshot, and raw / evidence references are constrained to the bundle, which reduces contamination during offline review.
- **Collection trust is visible, not buried:** a red/amber/green **Collection Trust** window summarizes manifest caveats (event-cap truncation, ETW drops, UI backpressure, artifact-copy completeness, VSS source, preflight issues, privilege). A live-session status warning flags truncation while collecting.
- **Conservative parsers:** where a format is undocumented or version-dependent (BITS blobs, WMI repository, TaskCache `DynamicInfo`), parsers extract only what they can recover reliably and leave a field empty rather than fabricate it. Parsers are validated against EZ-tools / SrumECmd output and fuzzed.
- **Sensible MFT acquisition order:** raw volume → Backup privilege → VSS fallback aligns with common DFIR field practice.
- **Analyst-friendly drill-down:** pivoting from a process into the Timeline matches how responders often work, centering on a PID or process chain for correlation.
- **Multi-host evidence gathering:** the Agent and the UI can publish finished bundles to a shared folder or an HTTP intake server. Publishing is integrity-gated, idempotent (keyed by `collectionId`), and resumable.

---

## Limitations

- **Still fundamentally live response.** There is no point-in-time consistency; **kernel rootkits, firmware persistence, hypervisor-level attacks, and fully hidden processes** are not reliably detected. Cross-source anomaly checks raise the adversary's cost, but they compare user-mode views and are a tripwire, not a guarantee. Against advanced adversaries HostWitness must not be the only evidence source.
- **ETW throttling, bounded ingest queues, UI backpressure, and snapshot/export caps (about 500k events)** mean that on very noisy hosts **"not seen" does not mean "not present."** The Collection Trust view makes these caveats visible but does not remove them.
- **Live Registry and Create Dump** add value but increase **disturbance and dispute risk**. Without a strict SOP, triage features can be misused as if they were a forensic baseline.
- **MFT:** each raw read is still capped at 100 MB (partial sources are clearly labeled), and unusual record layouts may need external tools. Treat it as a **rapid verifier**, not a full NTFS deep dive.
- **Sigma coverage follows collection.** Only event-log events are scanned, live collection reads a fixed channel set (the newest 20,000 records per log), and most rules need Sysmon; correlation/aggregation rules are not supported. Matches are leads with documented false positives, not verdicts.
- **Triage-depth decoding for some artifacts.** BITS and WMI parsing use conservative string extraction: they recover URLs, paths, names, filters and bindings, but not BITS transfer state/byte counts/per-transfer times or the WMI consumer's command payload. SRUM timestamps are hourly buckets. SRUM, BITS and WMI parsing are opt-in, and one session cannot open ESE databases with different page sizes (restart the app to switch).
- **Remote collection is a building block, not an orchestration product.** The Agent and case repository ship, but there is no built-in remote deployment. The HTTP intake has no built-in TLS or upload size/rate limits (run it on a trusted LAN or behind a TLS-terminating reverse proxy). The Agent documentation still treats remote-deployment validation and a collection SOP as future work.
- **Release binaries are self-signed.** Windows SmartScreen shows an "unknown publisher" prompt, so verify SHA-256 hashes before running (see `docs/VERIFY_AND_SMARTSCREEN.md`).

---

## Delivered since the previous brief

These items were enhancement goals in the earlier version of this brief and have shipped (v1.1.0–v1.5.1):

- **Collection trust dashboard** (red/amber/green manifest caveats) and a live-session truncation warning.
- **Attack-chain artifact gaps closed:** WMI subscriptions (`OBJECTS.DATA`), BITS (`qmgr.db`), SRUM (`SRUDB.dat`), Scheduled Task XML, `TaskCache`, Startup folders, PowerShell history, BAM/DAM, offline `.evtx`, and a fixed Jump List DestList parser.
- **Cross-volume merged MFT view.**
- **Cross-source anomaly detection** for services, scheduled tasks, Run keys, and processes.
- **Central case repository** (filesystem and HTTP intake) with integrity-gated, idempotent, resumable publishing.
- **Supply-chain hardening:** the SQLite CVE-2025-6965 fix, and all projects report zero vulnerable packages.

New in v1.4.0:

- **Sigma rule detection** (built-in SigmaHQ rules, user rule folders, UI scan, `Agent --sigma` / `--sigma-check`), validated against SigmaHQ's real `.evtx` regression samples.
- **Event log field extraction fixed:** named `EventData`/`UserData` fields are now extracted (previously only positional `Property_N`), and offline records from providers not installed on the analysis machine (e.g. Sysmon) are no longer dropped.
- **Export format governance and security fixes:** SQLite exports open read-only and reject newer schema versions; `snapshotFormat` is enforced on import; hardened snapshot and SQLite evidence reads.
- **Complete, self-reporting collection:** the agent parses offline evidence to the end, reads the newest live event log records, records per-file and per-channel coverage, and exits with code `5` whenever the exported snapshot is missing evidence (including a non-elevated run that cannot read Security).

New in v1.5.0:

- **Detections view:** Sigma and hunt hits triaged by rule, level, ATT&CK tactic/technique or host, with the source event one click away.
- **Timeline View redesign:** activity-over-time chart with detection and anomaly markers, range selection, class legend, gap column.
- **Correlation hunt — download-then-execute:** browser downloads (Chromium, Firefox) linked to later execution (Prefetch, BAM, process starts), including programs run from a downloaded archive; evidence chain in the Detections view.

New in v1.5.1:

- **More download evidence:** Mark of the Web (`Zone.Identifier` streams, new provider) and Sysmon 15 feed download-then-execute alongside browser history — covering mail/chat attachments, other browsers and cleared history.
- **Offline registry values decoded in full** (`ValueText`): long service paths and Run commands were previously cut to ~33 characters.
- **Live Timeline updates incrementally.**
- **Correlation hunt — persistence-then-execute:** programs started by Run keys, services, scheduled tasks or Startup folders (outside the Windows/Program Files folders) that ran after the entry was set up, with how trustworthy the set-up time is (event log/TaskCache exact, key last-write approximate).

---

## Enhancement goals for upcoming releases

The items below are **planned strengthening targets** for future versions—not a commitment order or fixed roadmap.

### P1 — High priority

- **Analyst-first pivots / detection:** Sigma matching, a dedicated Detections view (triage by rule/level/ATT&CK tactic and technique/host, jump to the source event) and the first built-in correlation hunt, **download-then-execute** (browser download → execution, including programs run from a downloaded archive), and **persistence-then-execute** (persistence entry → its program ran) now ship; next is **new dropped executables**.
- **Trusted distribution:** code signing from a recognized CA (open-source signing is planned) so released binaries no longer trigger the "unknown publisher" warning.

### P2 — Medium priority

- **Remote collection hardening:** remote-deployment validation, a collection SOP, and intake upload limits, built on the existing Agent and case repository.
- **Deeper artifact decoding:** WMI consumer payloads (a full CIM repository parse), BITS transfer state and timestamps, and image-path value comparison in the cross-source services check.

### P3 — Longer term

- **Lower-layer anti-evasion:** direct EVTX / VSS copy paths, more raw-artifact parsers, removal of the single-read MFT cap, and richer process/module/thread/handle views. These reduce over-reliance on live APIs against userland hooking or high-evasion samples.

---

## One-line summary

HostWitness is a strong **first stop** and **evidence handoff point** for Windows host IR. It excels at **integrated, defensible snapshot workflows** and now covers the common attack-chain artifacts and multi-host evidence gathering. It still inherits **live-tool blind spots** and decodes some artifacts only at triage depth, so **high-adversary** incidents still need **lower-level acquisition**.

---

## References

Paths are relative to the repository root.

| Area | Reference |
|------|-----------|
| Limits & artifact bounds | `docs/LIMITATIONS.md` |
| Forensic assumptions | `docs/FORENSIC_ASSUMPTIONS.md` |
| Release history | `docs/RELEASE_NOTES_1.1.0.md` – `docs/RELEASE_NOTES_1.5.0.md` |
| UI / modes | `WinDFIR.UI/MainWindow.xaml.cs` and its `MainWindow.*.cs` partials |
| Event log | `WinDFIR.Providers/EventLogProvider.cs` |
| Offline hive | `WinDFIR.Providers/OfflineHiveRegistryProvider.cs` |
| Artifact parsers | `WinDFIR.Providers/Parsers/` |
| Cross-source anomalies | `WinDFIR.Core/Analysis/CrossSourceAnomalyDetector.cs` |
| Sigma detection | `WinDFIR.Core/Detection/Sigma/` (rules: `Detection/Sigma/Rules/`, DRL 1.1) |
| Snapshot export | `WinDFIR.Core/Snapshot/SnapshotExporter.cs` |
| Collection metadata | `WinDFIR.Core/Snapshot/CollectionMetadataBuilder.cs` |
| Collection trust | `WinDFIR.Core/Snapshot/CollectionTrustReport.cs` |
| Raw disk / MFT path | `WinDFIR.Core/IO/RawDiskReader.cs` |
| Case repository | `WinDFIR.Core/Repository/`, `docs/CaseRepositoryIntake說明.md` |
| Remote Agent | `WinDFIR.Agent/Program.cs`, `docs/遠端採集Agent說明.md` |
