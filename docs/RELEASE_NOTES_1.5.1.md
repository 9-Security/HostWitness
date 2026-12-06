# HostWitness 1.5.1

A second built-in correlation hunt — **persistence-then-execute** — and more download evidence for **download-then-execute**: Mark of the Web (`Zone.Identifier`) and Sysmon event 15, on top of browser history. Also a fix to offline registry values that were cut short, and a faster live Timeline.

> Distribution is the signed, self-contained single-file `HostWitness.exe` (win-x64, .NET 8 bundled — no runtime install required). Self-signed (`CN=nine-security Inc.`); Windows will show an "unknown publisher" prompt.

---

## ⚠ Behavior changes

- **A new provider, Mark of the Web (`MotwProvider`)**, runs by default in the UI (agent: `--providers=Motw`). It reads the `Zone.Identifier` stream of files in each profile's Downloads, Desktop, Documents, Temp and Outlook attachment cache — plus the live user's Downloads/Desktop/Documents when redirected out of the profile (OneDrive, a data drive) — and emits one `File` / `Motw` event per marked file. Snapshots copy each stream to `raw/motw/`.
- **Offline registry values carry a new `ValueText` field** with the decoded string or number (up to 4,096 characters). Previously only the first 200 characters of the hex rendering were kept — about 33 characters of text — so long service image paths and Run commands were cut, and service start-type labels never appeared. IFEO `GlobalFlag` / `MitigationOptions` / `VerifierFlags` are shown in hex (`0x00000200`).
- **Scheduled task events carry `TaskFileWrittenUtc`**, the task definition file's own write time.
- The manifest's **`correlationHunts`** lists both hunts and adds `persistenceEntriesExamined`; `downloadsExamined` now counts merged downloads from all sources.

---

## New: correlation hunt — persistence-then-execute

- **`Persisted program executed`**: a program started by a **Run/RunOnce key, service, scheduled task or Startup folder** entry that **ran** at or after the entry was set up.
- Persistence from offline hives (NTUSER/SOFTWARE/SYSTEM), the live registry, task XML, Startup folders, and event logs **7045, 4697, 4698, Sysmon 13**; execution from Prefetch, BAM and process starts.
- Only programs **outside the Windows and Program Files folders** are hunted (`Windows\Temp`, `Tasks` and `Debug` are included). Entries that run `rundll32`, `powershell` and other system programs are deliberately not reported — those run for too many reasons to prove anything.
- The evidence chain says **how trustworthy the set-up time is**: exact for event logs and the TaskCache creation time; marked "the entry may be older" for a registry key's last write, a Startup file's time, or a task date set by its author (a future-dated task cannot hide its runs).
- Level high for staging folders (Temp, Downloads, Desktop, Public, Recycle Bin, …), else medium. ATT&CK T1547.001 / T1543.003 / T1053.005.

On a real KAPE extract: 458 persistence entries resolved, 4 hits — all legitimate software that persists and runs, as expected for this hunt.

## Improved: download-then-execute

- Downloads now also come from **Mark of the Web** (zone 3 Internet / 4 Restricted) and **Sysmon 15** (the program that wrote the mark is named). This covers mail and chat attachments, other browsers and cleared history.
- Records of the same file close in time are **merged into one download**; the chain adds **Download seen by** and **Referrer**. A download known only from MOTW is timed by the file's creation time (approximate, and said so).
- A program extracted from a downloaded archive carries the archive's mark; each run is reported once, as the archive hit.

## Other changes

- **Live Timeline updates incrementally**: each tick handles only new and evicted events, and the scroll position stays put.
- Dependency audit: `dotnet list package --vulnerable --include-transitive` reports **0 vulnerable packages** in all 5 projects.

---

## Known limitations

- MOTW is not written by curl, PowerShell or BITS, is lost on copies to file systems without streams, and can be removed; other users' redirected folders are not followed. Offline, it is only available when the copy kept alternate data streams.
- Sysmon 15 handling has been validated on synthetic events only (no real Sysmon log was available).
- Persistence via WMI subscriptions, Winlogon/IFEO/AppInit, COM hijacks and service DLLs is not covered by the hunt.

See [`LIMITATIONS.md`](LIMITATIONS.md) §20a, §27a and §27b for details.

---

## Verifying the download

See [`VERIFY_AND_SMARTSCREEN.md`](VERIFY_AND_SMARTSCREEN.md) for the full SmartScreen and integrity-verification guide.

```powershell
Get-FileHash .\HostWitness.exe -Algorithm SHA256
```

Expected SHA256 for this release's `HostWitness.exe` (win-x64, self-contained single file, built from tag `v1.5.1`, version `1.5.1+91d7a32`):

```
5993EB8124A2BB45D254C06463F93BF5DEA31D5998FAA225B4A9EE9C6AC0E3F4
```
