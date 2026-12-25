# HostWitness 1.6.0

HostWitness is now positioned as a **live endpoint analysis tool**: run it on the host under investigation while it is still running. This release adds three live features — **live cross-view checks**, a **Suspicious Now** tab and **live Sigma detection** — puts **Amcache** and **MFT staging files** into the timeline, reads **registry hives and Prefetch folders collected from any system**, and fixes two parsers that gave wrong data (Prefetch run counts, Windows 10/11 ShimCache).

> Distribution is the signed, self-contained single-file `HostWitness.exe` (win-x64, .NET 8 bundled — no runtime install required). Self-signed (`CN=nine-security Inc.`); Windows will show an "unknown publisher" prompt.

---

## ⚠ Fixes to data shown by earlier versions

- **Prefetch run counts** were read from the wrong offset for the newer version-30 layout (Windows 11 and recent Windows 10): a program run 137 times could show 3. Run times were correct, so hunt results were not affected. Validated against PECmd on 432 real files, all matching.
- **ShimCache on Windows 10/11** is now decoded from its record structure. The previous heuristic found 158 of 1,024 entries on a Windows 11 hive, with cut paths and no times. Validated against AppCompatCacheParser: all 1,024 entries match (path, last-modified time, order).
- **OriginalFileName, FileDescription, Company and Product** of live processes come from the file's language-neutral version resource. Windows programs reported `OriginalFileName` as `Cmd.Exe.MUI` and, on non-English systems, a translated description.
- **Text shown in the UI** also drops U+2028/U+2029 line and paragraph separators, so a crafted name cannot make one row look like two.

## ⚠ Behavior changes

- **Event logs stay subscribed in the UI.** After the initial read, each live channel is subscribed from a bookmark of the last record read, so records written during the session are collected and scanned. The agent is unchanged.
- **New providers** in the UI: `LiveCrossViewProvider`, `AmcacheProvider` (through VSS; needs Administrator) and `MftStagingProvider` (File menu). Agent: `--amcache=<file>`, `--mft=<file or C:>`.
- **New manifest entries:** `liveSigma`, `eventLogSubscriptions`, `hiveTransactionLogs`.
- **Code signing** no longer falls back to a default PFX password: `scripts\Sign-HostWitness.ps1` signs only when `HOSTWITNESS_PFX_PASSWORD` is set.
- The **agent, central case repository and HTTP intake** are in maintenance mode: bug and security fixes only.

---

## New: live cross-view checks

At the start of a live session, independent user-mode views of the running system are compared, and disagreements become `Anomaly` events:

- **Hidden from the process list**: a PID that opens and runs but is not listed (a rootkit technique).
- **Image missing on disk**: the executable was deleted after the process started — including self-deleted files that NTFS keeps under `$Extend\$Deleted` while the process runs.
- **Image in an alternate data stream** (`notes.txt:payload.exe`).
- **Connection owner not listed**: the connection table names a PID the process list does not show (closing TCP states excluded).

Each finding must hold in two looks 2 seconds apart. Tested with a real self-deleting process; as Administrator, 322 processes opened with no false positives. User-mode checks can all be fooled by kernel-mode malware — no finding does not mean clean.

## New: Suspicious Now tab

The first look at a host: running processes ranked by visible, weighted rules, each with its reasons — staging folder, missing or broken signature, Windows program names outside System32, Office starting a shell, an unusual svchost parent, encoded or download command lines, elevated programs from user folders, public connections, and live cross-view findings. Processes hidden from the process list get a row of their own. Leads to look at first, not verdicts. Double-click jumps to the process start in the Timeline.

## New: live Sigma detection

Sigma rules run as events arrive, with no scan to start:

- **Event-log records** with all 2,088 built-in rules.
- **Every new process** with SigmaHQ's `process_creation` rules, **without Sysmon or 4688 auditing**: the live process is presented under Sysmon field names. Only rules whose fields the live view records are run (about 1,000), so a missing field cannot disable a filter and cause false positives.
- The status bar shows detections, high/critical count and events scanned; dropped and failed events are counted.

Calibrated on a developer workstation: 63,635 events scanned with no drops; a test `powershell -NoProf` raised a high detection; one non-test process matched out of about 340.

## New: Amcache and MFT staging files in the timeline

- **Amcache** file entries (path, SHA1, PE link time, ProgramId) and installed programs become timeline events, live (through VSS) or from `File ▸ Load Amcache`.
- **MFT staging scan**: executables and scripts in staging folders (Temp, Downloads, Desktop, `Users\Public`, Recycle Bin, …), including deleted records, from a collected `$MFT` or a live volume (no 100 MB cap).
- Offline hives that were not closed cleanly have their **transaction logs (`.LOG1`/`.LOG2`) replayed** in memory.
- Neither Amcache nor MFT entries count as execution evidence for the hunts.

## New: hives and Prefetch collected from any system

`File ▸ Load Registry Hives...` and `File ▸ Load Prefetch Folder...` read files from any collection, without running on that host. Hives are recognised by name (including `NTUSER_<SID>.dat` from Evidence Workbench) or by the name recorded inside the hive; SID-named user hives are mapped to the profile through the `ProfileList` of a SOFTWARE hive loaded with them. Untrusted input is bounded (file sizes and counts, nesting depth, no reparse points).

## Other changes

- **Agent**: unrecognised options, missing values, unknown provider names and extra arguments are rejected before collecting (exit code `1`).
- **HTTP intake hardening**: `HostWitness.Agent.exe intake` subcommand; token never on the command line; refuses plaintext on non-loopback prefixes; size, count, rate and lockout limits; JSONL audit log. A multi-host collection SOP and a lab kit (`scripts\lab\`) were added.
- **Review fixes** to the live features: restored sessions no longer show old processes as running; cross-view findings match by PID and creation time (no PID reuse mix-ups); tampered, untrusted and revoked signatures score as bad signatures; long image paths (over 260 characters) are no longer reported missing; event-log subscription gaps raise a collection warning.
- **Dependency**: YamlDotNet updated to 18.1.2 for GHSA-r5w3-c3gf-w53h (stack exhaustion on a self-aliasing YAML key). HostWitness was not reachable — the rule parser rejects all anchors and aliases first — and a regression test covers it. `dotnet list package --vulnerable --include-transitive` reports **0 vulnerable packages**.

---

## Known limitations

- **The ETW provider produces nothing on Windows 11**: its Kernel-* operational channels do not exist there. Process starts come from the live process provider, polled every 5 seconds, so processes shorter than that are not seen live (Sysmon or 4688 still cover them through event logs).
- Live Sigma uses the built-in rules only; your own rule folders are used by the manual scan.
- **Multi-host collection** (agent → HTTPS publish → intake) has automated tests and lab runs but has not been verified on real deployments.
- Windows 7/8/XP ShimCache formats are not validated.

See [`LIMITATIONS.md`](LIMITATIONS.md) §10, §26a, §26b, §27c, §28–§31 for details.

---

## Verifying the download

See [`VERIFY_AND_SMARTSCREEN.md`](VERIFY_AND_SMARTSCREEN.md) for the full SmartScreen and integrity-verification guide.

```powershell
Get-FileHash .\HostWitness.exe -Algorithm SHA256
```

Expected SHA256 for this release's `HostWitness.exe` (win-x64, self-contained single file, built from tag `v1.6.0`, version `1.6.0+4c62f3e`):

```
AD41708A459C529FC1E210F14ED12BE1847E71644AF2C770C265EE19FB842503
```
