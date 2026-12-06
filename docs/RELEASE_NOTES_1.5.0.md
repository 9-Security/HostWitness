# HostWitness 1.5.0

This release turns detections into something to **triage**, not just rows in the timeline: a dedicated **Detections** view, a redesigned **Timeline View** built for timeline analysis, and the first built-in **correlation hunt — download-then-execute** — which ties a browser download to its later execution.

> Distribution is the signed, self-contained single-file `HostWitness.exe` (win-x64, .NET 8 bundled — no runtime install required). Self-signed (`CN=nine-security Inc.`); Windows will show an "unknown publisher" prompt.

---

## ⚠ Behavior changes

- **The scan menu is renamed** `Advanced ▸ Detection Scan (Sigma + hunts)...` (was *Sigma Detection Scan...*): one scan now runs the Sigma rules and the correlation hunts. The agent's `--sigma` also runs the hunts; their summary is in the manifest under **`correlationHunts`**.
- **Closing the UI asks whether to save the session** (Yes saves; No does not save and removes a previously saved session; Cancel keeps the window open). Previously every close saved, so every launch offered a restore. Logging off or shutting down Windows saves automatically.
- **Browser history now includes download records** (`Category=Browser`, `Action=Download`) alongside visits.
- **Timeline View's quick ranges (Today / 24h / 7 days) use the display time zone**; previously they compared local time against UTC timestamps.

---

## New: Detections view

- A tab next to Timeline View listing Sigma and hunt hits, grouped by **rule, level, ATT&CK tactic (kill-chain order), ATT&CK technique or host**, filterable by minimum level and text.
- Details show the rule (author, link, DRL 1.1 attribution) and the source event's fields; for hunts, the **evidence chain**.
- **Show in Timeline** (or double-click) opens the source event in the Timeline with ±5 minutes of context.

## New: Timeline View redesign

- **Activity over time** chart: stacked bars by activity class (colour-vision-checked palette), Sigma ▲ and anomaly ◆ markers; drag to select a range, click a bar to zoom, double-click to reset.
- Clickable legend with counts to hide/show classes; timeline-styled list with day separators, a **Δ prev** gap column (≥ 1 h quiet periods marked) and highlighted detections.
- Rarely used filters moved under **More filters**; **All time** shortcut; range CSV exports are labelled in UTC.

## New: correlation hunt — download-then-execute

- Finds files a browser downloaded that later **ran**: from the path they were saved to (`Downloaded file executed`), or programs run from inside a downloaded archive (`Program from a downloaded archive executed` — Explorer's `Temp1_<archive>` folder, or an extract folder named after the archive).
- Downloads from Chromium browsers (Chrome, Edge, …) and Firefox; execution from Prefetch run times, BAM, the live process list / ETW, Sysmon 1 and Security 4688.
- One hit per download at the first run after it; level by delay (high ≤ 1 h, medium ≤ 7 days, low after).
- Hostile evidence is bounded: only real tables are read (views ignored), row and length limits, execution records only from the artifact that produces them, linear-time matching, and a 10-minute budget in the agent.

Hits are leads, not verdicts: software installed on purpose matches too. Renamed or moved files, 7-Zip temp folders, ISO mounts and non-browser downloads are not linked — see [`LIMITATIONS.md`](LIMITATIONS.md) §27a.

## Other changes

- The Autorun list explains why it is empty (not elevated / filters) instead of looking broken.
- Agent and UI share manifest building, snapshot open, case-repository publishing and provider lifecycle; stopping providers on close is bounded (30 s total), so the UI can no longer hang on exit.
- Session files are written atomically.
- Dependency audit: `dotnet list package --vulnerable --include-transitive` reports **0 vulnerable packages** in all 5 projects.

---

## Known limitations

- Download-then-execute has been validated on synthetic cases and checked for true negatives on real data; no real positive sample was available.
- Detections already present in an opened snapshot are trusted for de-duplication (Sigma and hunts) — verify snapshot integrity first.

See [`LIMITATIONS.md`](LIMITATIONS.md) §27/§27a for details.

---

## Verifying the download

See [`VERIFY_AND_SMARTSCREEN.md`](VERIFY_AND_SMARTSCREEN.md) for the full SmartScreen and integrity-verification guide.

```powershell
Get-FileHash .\HostWitness.exe -Algorithm SHA256
```

Expected SHA256 for this release's `HostWitness.exe` (win-x64, self-contained single file, built from tag `v1.5.0`, version `1.5.0+172c7fe`):

```
E93B361B235E643C7E2FBE63F985182C057F45ED3770B51C466204C3BDE9FDDA
```
