# HostWitness

[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6.svg)
![.NET](https://img.shields.io/badge/.NET-8.0-512BD4.svg)

**Open-source live endpoint analysis tool for Windows: run it on the suspect host to see what is running, what happened and what looks suspicious.** Maintained by **nine-security Inc.** (author: Shar).

> 🌏 **中文說明：[README.zh-TW.md](README.zh-TW.md)**

HostWitness runs on the Windows host under investigation and analyses it live: running processes (parent, signature, token, memory dump), network connections, ETW activity and event logs, plus the host's on-disk artifacts read raw or through VSS — registry hives, MFT, Prefetch, Jump Lists, Amcache, SRUM, browser history and persistence locations. Everything goes into one filterable timeline, checked with Sigma rules and correlation hunts. Files collected from another host can be loaded too, for comparison. Finished investigations export as a portable, SHA-256 integrity-hashed snapshot for defensible incident response.

## Features

- **Unified timeline** correlating live and offline artifacts, with filtering, time-range export (CSV/JSON), and time-zone display (Local/UTC).
- **Live process & TCP views** (Procmon / TCPView style) with rich columns (parent, owner SID, integrity, image hash, Authenticode) and **drill-down** to a process's related file/registry/network events.
- **Live cross-view tripwires** (on `main`, not yet in a release): at the start of a live session, processes are opened PID by PID and compared with the process list (hidden processes), running images are checked on disk (deleted after start), and connection owners are compared with the process list. Each finding must show in two looks 2 seconds apart.
- **Live Sigma** (on `main`, not yet in a release): rules run as events arrive, with no scan to start. Each new process is matched against SigmaHQ's process-creation rules without Sysmon or process-creation auditing, and event logs stay subscribed after the initial read.
- **Suspicious Now** (on `main`, not yet in a release): running processes ranked by visible rules (staging folder, missing or failed signature, Windows program names outside System32, Office starting a shell, odd svchost parent, encoded or download command lines, public connections, live cross-view findings), each with its reasons. Leads to look at first, not verdicts.
- **Offline registry hive parsing** (SYSTEM / SOFTWARE / NTUSER / USRCLASS) including UserAssist, ShimCache/AppCompatCache, BAM/DAM last execution, and persistence keys. A hive that was not closed cleanly has its transaction logs (`.LOG1`/`.LOG2`) replayed in memory.
- **Persistence and execution artifacts**: scheduled tasks (on-disk XML and the TaskCache registry), Startup folders, PowerShell (PSReadLine) history, Mark of the Web (`Zone.Identifier`), and file-based **SRUM**, **BITS** (`qmgr.db`) and **WMI** subscription (`OBJECTS.DATA`) parsers.
- **MFT** from live volumes (raw volume → backup privilege → VSS fallback) or an exported `$MFT`; **Prefetch** (versions 10–31, incl. Windows 11); **Jump List / DestList**; **Recent LNK**; **Amcache**.
- **Amcache and MFT staging files in the timeline** (on `main`, not yet in a release): Amcache file and program entries with SHA1, and executables or scripts that an MFT scan finds in staging folders (Temp, Downloads, Desktop, `Users\Public`, Recycle Bin, …), from a collected `$MFT` or a live volume.
- **Event log collection** including common IR operational channels (PowerShell, WMI-Activity, Task Scheduler, Defender, Sysmon) when available.
- **Sigma rule detection** with a native engine: 2,088 built-in SigmaHQ Windows rules plus your own rule folders; matches land in the timeline as `Detection` events with rule, author and source link. Validated against SigmaHQ's real `.evtx` regression samples.
- **Correlation hunts**: a downloaded file that later ran (browser downloads, Mark of the Web, Sysmon 15), and a program started by a Run key, service, scheduled task or Startup entry, each linked to the execution evidence (Prefetch, BAM, process starts). Sigma and hunt hits are grouped in a **Detections** view that jumps back to the timeline.
- **Process memory dump** (minidump / full dump).
- **Snapshot export** with bundle-local evidence (`raw/`) and a `hashes.txt` integrity manifest, so bundles are portable and independently verifiable. **Collection Trust** rates each opened snapshot (complete, truncated, copy failures, warnings) before you rely on it.
- **Forensic-first defaults** (offline hive, strict profile); live registry is experimental and opt-in.
- **Optional remote collection agent** (`HostWitness.Agent`): headless collection with exit codes for automation, publishing to a central case repository (shared folder or an authenticated HTTP intake server) for multi-host collection. In maintenance mode since 2026-12-24: bug and security fixes only, no new features — see the docs.

## HostWitness and Evidence Workbench

nine-security maintains two tools meant to be used together. [9SEC Evidence Workbench](https://github.com/9-Security/Evidence-Workbench) answers **how far an incident reaches**; HostWitness answers **what is happening on one Windows host, and what happened there**, by running on that host.

| | Evidence Workbench | HostWitness |
|---|---|---|
| Question it answers | Which hosts are in scope, how the attacker moved, what was not collected | What is running on this host right now, what happened on it, and which activity looks suspicious |
| Conclusions | Facts only; its Guided Hunt rules are hints for scoping, not verdicts | Detections: Sigma rules and correlation hunts, gathered in the Detections tab |
| Where it runs | Collects on scene (one portable EXE, .NET Framework 4.5, Windows 7 and later); the analysis runs on any machine | On the host under investigation, while it runs: processes, network connections, ETW and event logs live, on-disk artifacts read raw or through VSS. Its remote collection agent is in maintenance mode |
| Scope | Many hosts: Windows, plus Linux and macOS through UAC | One Windows 10/11 host |

- **Use Evidence Workbench** to collect on scene, to work across many hosts or with Linux and macOS, to correlate hosts with each other, and to hand a case over.
- **Use HostWitness** on a suspect host while it is still running: to see its processes (signature, token, memory dump), connections and ETW activity, to spot where the running system and its disk disagree, to run Sigma rules and correlation hunts, and to go through its timeline in depth.

A typical case: collect with Evidence Workbench and scope the incident there, then run HostWitness on the hosts that matter while they are still running. When a host is already shut down or out of reach, HostWitness can still read its collected files from the File menu, for comparison or instead: the event logs (`EventLogs\*.evtx`), the registry hives (SYSTEM, SOFTWARE and the user hives, also under names like `NTUSER_<SID>.dat`), the Prefetch folder, `MFT_Dump.bin`, `Amcache.hve` and `SRUDB.dat`. You choose the files; HostWitness does not recognise collection layouts, which is Evidence Workbench's job.

## Download & verify

Released binaries are **not EV-signed yet**, so Windows SmartScreen will show an "unknown publisher" warning — this is expected and does not mean the file is unsafe. **Always verify the SHA-256 before running:**

```powershell
Get-FileHash .\HostWitness.exe -Algorithm SHA256
```

Compare the result against the hash published in the matching `docs/RELEASE_NOTES_<version>.md` and on the GitHub Release page. Full guide: **[docs/VERIFY_AND_SMARTSCREEN.md](docs/VERIFY_AND_SMARTSCREEN.md)**.

## Build from source

Requires the **.NET 8 SDK** and the **Windows SDK** (for `signtool`, optional). The most reliable trust path is to build it yourself — the code is auditable and the build is reproducible.

```bat
git clone https://github.com/9-Security/HostWitness
cd HostWitness
cmd.exe /d /c .\publish.cmd
```

This produces `Release\HostWitness.exe` (self-contained, single-file, win-x64). Common variants:

```bat
cmd.exe /d /c .\publish.cmd -Runtime win-arm64     :: Windows on ARM64
cmd.exe /d /c .\publish.cmd -FrameworkDependent     :: smaller; needs .NET 8 Desktop Runtime on target
cmd.exe /d /c .\publish.cmd -SkipPublish            :: build + test only
```

Build, publish, signing and release-checklist details: **[docs/建置與發布.md](docs/建置與發布.md)**.

## Requirements

- Windows 10 / 11, x64 (or ARM64).
- **Administrator privileges** are required for raw-disk / MFT, VSS snapshots, memory dumps, and live registry features. Many read-only views work without elevation.

## Documentation

| Topic | Document |
| --- | --- |
| Usage guide (中文) | [docs/使用說明.md](docs/使用說明.md) |
| Download verification & SmartScreen | [docs/VERIFY_AND_SMARTSCREEN.md](docs/VERIFY_AND_SMARTSCREEN.md) |
| Limitations & forensic assumptions | [docs/LIMITATIONS.md](docs/LIMITATIONS.md) · [docs/FORENSIC_ASSUMPTIONS.md](docs/FORENSIC_ASSUMPTIONS.md) |
| Architecture | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) |
| Developer guide (中文) | [docs/開發者說明.md](docs/開發者說明.md) |
| Build & release | [docs/建置與發布.md](docs/建置與發布.md) |
| Feature history / changelog (中文) | [docs/變更摘要.md](docs/變更摘要.md) |
| Remote collection agent (中文) | [docs/遠端採集Agent說明.md](docs/遠端採集Agent說明.md) |

## Project layout

```
HostWitness/
├── WinDFIR.Core/        # Core contracts: entity keys, normalization, index, snapshot
├── WinDFIR.Providers/   # Artifact providers (event log, registry, MFT, browser, ...)
├── WinDFIR.UI/          # WPF application
├── WinDFIR.Agent/       # Optional remote collection agent
├── WinDFIR.Tests/       # Unit tests
├── publish.cmd          # Official build / test / publish entrypoint
└── docs/                # Documentation
```

## License

Licensed under the **Apache License 2.0** — see [LICENSE](LICENSE). © 2026 nine-security Inc.

The built-in Sigma rules in `WinDFIR.Core/Detection/Sigma/Rules/` come from [SigmaHQ](https://github.com/SigmaHQ/sigma) and are licensed under the **Detection Rule License (DRL) 1.1**, not Apache-2.0 — see [the rules README](WinDFIR.Core/Detection/Sigma/Rules/README.md).

## Disclaimer

HostWitness is a user-mode live-forensics tool. Use it only on systems you are authorized to investigate. Running any live tool perturbs system state, and a sufficiently privileged kernel/firmware implant can deceive user-mode collection — treat anomalies as leads to corroborate, not as proof. See [docs/LIMITATIONS.md](docs/LIMITATIONS.md).
