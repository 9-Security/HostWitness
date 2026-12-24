# Validation Playbook

The biggest gap to "real-world trustworthy" is **validation breadth**: parsers are currently proven against a single host / OS build. This playbook is how to widen that — the part that needs human-collected samples. Pairs with the automated tests in `WinDFIR.Tests/Validation/`.

## A. Differential corpus (parser correctness across diverse systems)

**Goal:** prove each parser matches an authoritative reference tool, on many Windows versions and locales.

**Per sample set, collect (KAPE or manual):**
- Artifacts: `SRUDB.dat`, `qmgr.db`, `OBJECTS.DATA`, `\System32\Tasks\` + SOFTWARE/SYSTEM hives, `AutomaticDestinations\*`, `.evtx`, `$MFT`, Amcache, Prefetch.
- Reference ground truth for the same artifacts: SrumECmd, JLECmd, PECmd, AmcacheParser, MFTECmd, `Get-WinEvent` (run the EZ tools yourself).

**Coverage target (diversity is the point):**
- Windows 10 21H2 / 22H2; Windows 11 22H2 / 23H2 / 24H2; one Server SKU.
- At least one **non-English locale** (zh-TW already surfaced WMI/service-type quirks) and one EN-US.
- A busy/real machine (many tasks/services) and a fresh install.

**Wire it in:** the existing differential tests (`SrumDifferentialTests`, `JumpListDifferentialTests`, `MftStagingDifferentialTests`, `PrefetchDifferentialTests`, `ShimCacheDifferentialTests`; list below) are corpus-pattern — they take an artifact + its reference CSV and assert agreement at scale (count + per-row multiset). For each new sample set, add a case pointing at its paths (or refactor to enumerate a `samples/<id>/` folder convention). A divergence = a parser bug to fix before trusting that artifact on that OS.

## B. Positive-detection samples (prove detectors fire on real malice)

**Goal:** the synthetic positive tests (`PositiveDetectionTests`) prove the *logic* fires; this proves it on *real* artifacts. Use a disposable test VM, never production.

Generate known-bad, then collect the artifacts and confirm HostWitness flags them:

| Technique | How to create (test VM, admin) | Should appear as |
|---|---|---|
| WMI subscription persistence | `__EventFilter` + `CommandLineEventConsumer`/`ActiveScriptEventConsumer` + `__FilterToConsumerBinding` (PowerShell `Set-WmiInstance`) | WMI Filter/Consumer/Binding events |
| Malicious scheduled task | `schtasks /create` running `powershell -enc …` | ScheduledTask event with the encoded command |
| Run-key persistence | add HKCU/HKLM `…\Run` value → exe | Run-key event (offline hive) |
| BITS download | `Start-BitsTransfer` from a known URL | BITS event with the URL + dest path |
| Hidden process | run a tool that hides a PID from one API | **Cross-source Process anomaly** |
| Hidden service / orphaned TaskCache | create a service then delete its SCM entry but leave the hive key; delete a task's XML but leave TaskCache | **Cross-source Service / Task anomaly** |

For each: record the ground truth (what you planted), run HostWitness (`--srum/--bits/--wmi/--evtx`, or live), and confirm the artifact/anomaly is surfaced. Capture the sample so it can become a regression test.

## C. Robustness / fuzz (never fabricate evidence)

For every parser, feed: truncated files, zeroed files, wrong-size records, corrupt headers, dirty ESE DBs, non-UTF16 where UTF16 is expected. Assert: **no crash, no fabricated rows, graceful "couldn't parse"**. This codifies the project's core promise. Start from the existing parser tests and add malformed-input cases.

## What the automated suite already does
- `Validation/SrumDifferentialTests` — Network Data Usage vs SrumECmd at scale (count + ≥98% row multiset).
- `Validation/JumpListDifferentialTests` — DestList vs JLECmd across all files (≥95% entry coverage, ≥80% path agreement).
- `Validation/PositiveDetectionTests` — planted-bad fires for PowerShell/ScheduledTask/WMI/BITS/cross-source.
- `Validation/MftStagingDifferentialTests`: the MFT staging scan against MFTECmd on a whole real `$MFT`, keyed by entry and sequence number. The same staged files with the same paths, deleted ones included (exact on a 2.4 GB sample).
  - The live read is not covered by the suite, because it needs Administrator. Check it by hand after changing `RawDiskReader.OpenMftStream` or `MftRunStream`. In an elevated prompt, run `HostWitness.Agent.exe <scratch dir> 1 --providers=Amcache --mft=C:`. In the manifest, `offlineSources` should show the `C:` source with no error and no warning, and `notBundledEvidenceReferenceCount` should equal its record count. `hiveTransactionLogs` should show Amcache as `Clean` or `Replayed`. Last checked 2026-12-23: 34,151 files in about 21 s, Amcache `Replayed`, 8,703 events. Use a scratch folder outside the repository: the snapshot holds the machine's own browser history and hives.
- `Validation/PrefetchDifferentialTests`: every `.pf` file of the sample against PECmd. Name, run count, up to 8 run times, program path and the loaded-file list (order included) must all match; on 432 Windows 11 files they do. PECmd is not in the KAPE module set used for the sample, so generate its CSV once: `PECmd.exe -d <sample>\KAPE_Extracted\C\Windows\prefetch --csv <sample>\KAPE_Analysis\ProgramExecution`. Use a PECmd build that knows version 31 (Windows 11 24H2); older builds report "Unknown version 0000001F". Without the CSV the test says so and checks nothing. This test found that the run count of the newer version-30+ layout was read from the wrong offset.
- `Validation/ShimCacheDifferentialTests`: the `AppCompatCache` value of the sample's SYSTEM hive (read with its transaction logs) against AppCompatCacheParser's CSV in `KAPE_Analysis\ProgramExecution` (KAPE writes it; AppCompatCacheParser gives the same 1,024 rows with or without log replay on this sample). Entries are compared in cache order by path and last-modified time; all 1,024 match. This test found that Windows 10/11 caches were decoded by a heuristic scan (158 garbled entries).
- `AmcacheProviderTests` (real sample): Amcache with its transaction logs replayed, against AmcacheParser. Every SHA1 it reports is found, except those it recovered from deleted keys. Extra entries must be orphans (a `ProgramId` naming no program). Without the logs, the newest entries are missing.
- `HiveLoaderTests`: the replay is in memory (the evidence hashes do not change). A dirty hive without logs is reported, and a garbage log falls back to the primary file.
- `CrossSourceRealHiveTests`, `SrumParserGroundTruthTests`, `BitsParserTests` (real-sample, gated on presence).
- `SigmaRegressionTests` — SigmaHQ's own regression corpus: each real `.evtx` goes through the offline `EventLogProvider` and the Sigma engine and must trigger its rule with the expected match count (187/187 at r2026-07-01; four samples whose official count undercounts are listed as lower bounds after manual verification). Gated on `HOSTWITNESS_SIGMAHQ_DIR` pointing at a SigmaHQ checkout (use a Windows path). `HostWitness.Agent --sigma-check=<rules dir>` checks that a rule tree loads (2,395 / 2,403 SigmaHQ Windows rules; the rest are EDR-only categories).

All sample-dependent tests are **gated on file presence**, so the suite stays green on machines without the corpus. To activate them, set `HOSTWITNESS_KAPE_DIR` to a KAPE output folder (with `KAPE_Extracted\C\...` and the EZ-tools CSVs under `KAPE_Analysis\...`), and `HOSTWITNESS_SIGMAHQ_DIR` for the Sigma corpus.
