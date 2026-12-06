# HostWitness 1.4.0

This release adds **Sigma rule detection** and makes collection **honest about what it did not capture**: the agent now reads offline evidence completely, reads the newest live event log records instead of the oldest, and reports every kind of missing evidence through its exit code, the manifest, and the Collection Trust dashboard.

> Distribution is the signed, self-contained single-file `HostWitness.exe` (win-x64, .NET 8 bundled — no runtime install required). Self-signed (`CN=nine-security Inc.`); Windows will show an "unknown publisher" prompt.

Builds on everything in 1.3.1 (SQLite security fix) and 1.3.0 (multi-host collection and central case repository).

---

## ⚠ Behavior changes — check your automation

- **Agent exit code `5` now means "snapshot exported, but evidence is incomplete"**, for any of these reasons (each is listed on stderr under `Evidence is INCOMPLETE`):
  - an offline file (`--evtx/--srum/--bits/--wmi`) failed, was not reached, hit `--offline-timeout`, or had records that could not be decoded;
  - the live event log read was stopped before it finished;
  - **Security, System or Application could not be read or does not exist — a non-elevated run cannot read Security, so it now exits `5`**;
  - the in-memory index evicted events, or the 500,000-event export cap was hit;
  - a provider did not stop within 60 s and was abandoned.

  The bundle is still exported (and published with `--repo`); partial evidence is still evidence, but it must not be treated as a complete collection. A publish failure (`3`) takes priority.
- **`scripts/RunCollectAndCopy.ps1` status file**: the `offlineIncomplete` field is renamed **`evidenceIncomplete`**, and the stage `done_offline_incomplete` is now **`done_evidence_incomplete`**.
- **Offline input is checked before collection starts**: a missing, empty, locked or unreadable `--evtx/--srum/--bits/--wmi` file (or an ESE page-size conflict) now stops the agent with exit code `1` before anything is collected.

---

## New: Sigma rule detection

- Native C# Sigma engine with **2,088 built-in SigmaHQ Windows rules** (r2026-07-01, DRL 1.1, authorship preserved), plus your own rule folders.
- **UI**: scan the current timeline; matches appear in the Timeline as `Category=Detection`, linked to the source event.
- **Agent**: `--sigma` scans after collection and writes matches into the snapshot; `--sigma=<folder>` adds custom rules; `--sigma-check=<folder>` only validates rules (exit `4` if any cannot be loaded).
- Validated against SigmaHQ's own `.evtx` regression samples. Regex and wildcard matching is bounded (linear-time engine where possible, per-value timeouts for backtracking patterns), so hostile rule files cannot hang a scan.

Sigma matches are leads, not verdicts: review each against the source event and the rule's known false positives.

## Event log collection fixes

- **Named fields are extracted**: `EventData`/`UserData` fields (`Image`, `CommandLine`, `TargetUserName`, …) were previously only available as positional `Property_N`. This is also what makes Sigma rules match.
- **Offline records from providers not installed on the analysis machine** (e.g. Sysmon) are no longer dropped.
- **Live channels now read the newest 20,000 records** (previously the oldest, so a busy host lost its most recent activity). Records are still read oldest-to-newest within that window, so process linking is unaffected.
- **Per-channel coverage** is recorded in the manifest (`eventLogChannels`: records read, records in log, truncated, completed, error, skipped, not installed) and shown in Collection Trust as **Event log coverage**. Channels that do not exist are recorded too: a missing core channel is an error, a missing optional channel (Sysmon, etc.) is listed as *not installed*.

## Complete offline evidence (agent)

- `--evtx/--srum/--bits/--wmi` files are **parsed to the end**: they are no longer cut off by the collection timer or the live 20,000-records-per-log cap. On a 10-file test case the agent now reads 131,902 events, matching `Get-WinEvent` (previously 91,594).
- **`--offline-timeout=<seconds>`** (default 1800, `0` = no limit, maximum 4,000,000) bounds the wait; it also bounds the live event log read.
- **Per-file results** (records, skipped records, error, warning) are printed and written to the manifest (`offlineSources`).
- **A read blocked in I/O can no longer hang the agent**: each provider gets at most 60 s to stop; one that does not is abandoned, its later events are cut off before export, and the manifest lists it in `providersAbandoned`.
- **UI**: File ▸ Load (.evtx / SRUM / BITS / WMI) shows per-file results, and exports include `offlineSources` and `indexEvictedEvents`.

## Collection Trust

New or stricter signals: **Offline sources**, **Event log coverage**, **Index eviction**, **Collection warnings**, **Provider shutdown**. Missing or wrongly typed manifest fields are treated as unknown or incomplete, never as complete.

## Security hardening

- SQLite exports are opened **read-only**, and files with a newer `schema_version` are refused; `snapshotFormat` is enforced on import; snapshot and SQLite evidence reads are hardened.
- Control and bidirectional-text characters are stripped from agent console output, collection warnings, and every value Collection Trust displays, so host file names or manifest strings cannot forge output lines.
- Collection warnings are capped (500 messages, 500 characters each).
- Dependency audit: `dotnet list package --vulnerable --include-transitive` reports **0 vulnerable packages** in all 5 projects.

---

## Known limitations

- An abandoned provider's blocked read keeps its thread and file handle until the agent exits; evidence it had not yet produced is missing (reported, not recovered).
- The UI still waits without a limit when stopping providers.
- Sigma matches appear only in the Timeline; a dedicated Detections view is planned.

See [`LIMITATIONS.md`](LIMITATIONS.md) §22/§22a for details.

---

## Verifying the download

See [`VERIFY_AND_SMARTSCREEN.md`](VERIFY_AND_SMARTSCREEN.md) for the full SmartScreen and integrity-verification guide.

```powershell
Get-FileHash .\HostWitness.exe -Algorithm SHA256
```

The expected SHA256 for this release's `HostWitness.exe` (win-x64, self-contained single file) is published on the [GitHub release page for v1.4.0](https://github.com/9-Security/HostWitness/releases/tag/v1.4.0); the binary embeds the tagged commit, so its hash is only known after it is built from that tag.
