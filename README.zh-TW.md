# HostWitness（中文說明）

[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6.svg)

**開源的 Windows 端點即時分析工具：在可疑主機上執行，看它正在執行什麼、發生過什麼、哪些活動可疑。** 由 **nine-security Inc.**（作者：Shar）維護。

> 🌏 **English: [README.md](README.md)**

HostWitness 在被調查的 Windows 主機上執行並即時分析：執行中的程序（父程序、簽章、token、記憶體傾印）、網路連線、ETW 活動與事件記錄，以及以 raw 或 VSS 讀取的磁碟證據——登錄檔 hive、MFT、Prefetch、Jump List、Amcache、SRUM、瀏覽器歷史與各種持久化位置。全部彙整成一條可篩選的時間軸，並以 Sigma 規則和關聯 hunt 檢查。也可以載入從別台主機收集來的檔案做對照。完成的調查可匯出為可攜、帶 SHA-256 完整性雜湊的 snapshot，利於可辯護的事件回應。

## 功能摘要

- **統一時間軸**：關聯即時與離線證據，支援篩選、依時間範圍匯出（CSV/JSON）、時區顯示（Local/UTC）。
- **即時程序與 TCP 檢視**（Procmon / TCPView 風格）：豐富欄位（父程序、Owner SID、Integrity、映像雜湊、Authenticode），可**鑽取**該程序相關的檔案／登錄／網路事件。
- **即時交叉比對**（在 `main`，尚未發布）：即時採集開始時，逐一用 PID 打開程序並和程序清單比對（隱藏程序）、檢查執行中程序的執行檔是否已從磁碟消失、比對網路連線的擁有者是否在程序清單裡。每項都要隔 2 秒看兩次都成立才回報。
- **即時 Sigma**（在 `main`，尚未發布）：事件一進來就比對規則，不用按掃描。每個新程序都會套用 SigmaHQ 的 process-creation 規則，不需要 Sysmon 或程序建立稽核；事件記錄讀完後持續訂閱新記錄。
- **Suspicious Now**（在 `main`，尚未發布）：把執行中的程序依可見的規則排序（暫存區、沒有簽章或簽章失敗、冒用 Windows 程式名稱、Office 啟動 shell、svchost 父程序異常、編碼或下載命令列、公網連線、即時交叉比對發現），每列寫出理由。是先看的線索，不是判定。
- **離線登錄檔解析**（SYSTEM / SOFTWARE / NTUSER / USRCLASS）：含 UserAssist、ShimCache/AppCompatCache、BAM/DAM 最後執行時間與持久化鍵值。hive 未正常關閉時，會在記憶體中重播交易記錄（`.LOG1`／`.LOG2`）。
- **持久化與執行痕跡**：排程工作（磁碟上的 XML 與 TaskCache 登錄）、Startup 資料夾、PowerShell（PSReadLine）歷史、網路標記（`Zone.Identifier`），以及直接解析檔案的 **SRUM**、**BITS**（`qmgr.db`）與 **WMI** 訂閱（`OBJECTS.DATA`）。
- **MFT**：可從即時磁區（raw volume → Backup privilege → VSS 後備）或匯出的 `$MFT` 載入；**Prefetch**（版本 10–31，含 Windows 11）；**Jump List / DestList**；**Recent LNK**；**Amcache**。
- **Amcache 與 MFT 暫存區檔案進時間軸**（已在 `main`，尚未正式發布）：Amcache 的檔案與程式紀錄（含 SHA1），以及 MFT 掃描在暫存區（Temp、Downloads、Desktop、`Users\Public`、資源回收筒等）找到的執行檔與腳本，來源可以是收集來的 `$MFT` 或 live 磁區。
- **事件記錄採集**：除 Security/System/Application 外，於可用時嘗試常見 IR Operational channel（PowerShell、WMI-Activity、Task Scheduler、Defender、Sysmon）。
- **Sigma 規則偵測**（自建 C# 引擎）：內建 2,088 條 SigmaHQ Windows 規則，並可加入自訂規則資料夾；命中以 `Detection` 事件寫入時間軸，附規則、作者與來源連結。已以 SigmaHQ 的真實 `.evtx` 回歸樣本驗證。
- **關聯 hunt**：下載後執行的檔案（瀏覽器下載、網路標記、Sysmon 15），以及由 Run 機碼、服務、排程工作或 Startup 啟動的程式，都會連到執行證據（Prefetch、BAM、程序啟動）。Sigma 與 hunt 的命中集中在 **Detections** 分頁，可跳回時間軸。
- **程序記憶體 dump**（minidump / full dump）。
- **Snapshot 匯出**：證據改寫為 bundle-local `raw/` 路徑，附 `hashes.txt` 完整性清單，bundle 可攜且可獨立驗證。開啟 snapshot 時，**Collection Trust** 會先評估它是否完整（截斷、複製失敗、警告），再讓你依賴它。
- **鑑識優先預設**（離線 hive、Forensic Strict profile）；Live Registry 為實驗性、需手動開啟。
- **選用的遠端採集 Agent**（`HostWitness.Agent`）：無介面採集，以結束代碼供自動化判斷；可發布到中央案件儲存庫（共用資料夾或需驗證的 HTTP intake 伺服器），用於多主機採集。自 2026-12-24 起為維護模式：只修錯誤和安全問題，不再增加功能——見文件。

## HostWitness 與 Evidence Workbench

nine-security 維護兩個搭配使用的工具：[9SEC Evidence Workbench](https://github.com/9-Security/Evidence-Workbench) 回答**事件影響範圍有多大**，HostWitness 在那台主機上執行，回答**一台 Windows 主機現在正在發生什麼、之前發生過什麼**。

| | Evidence Workbench | HostWitness |
|---|---|---|
| 回答的問題 | 哪些主機受影響、攻擊者怎麼橫向移動、哪些證據沒收到 | 這台主機現在正在執行什麼、發生過什麼、哪些活動可疑 |
| 結論 | 只陳述事實；Guided Hunt 規則是界定範圍的提示，不是判定 | 偵測命中：Sigma 規則與關聯 hunt，集中在 Detections 分頁 |
| 執行位置 | 在現場收集（單一可攜 exe，.NET Framework 4.5，Windows 7 以上）；分析可以在任何機器上做 | 在被調查的主機上、趁它還在執行時：即時讀取程序、網路連線、ETW 和事件記錄，磁碟上的證據以 raw 或 VSS 讀取。遠端採集 Agent 為維護模式 |
| 範圍 | 多台主機：Windows，以及透過 UAC 收集的 Linux、macOS | 單一 Windows 10／11 主機 |

- **用 Evidence Workbench**：現場收集、多台主機或 Linux／macOS、主機之間的關聯、案件交接。
- **用 HostWitness**：趁可疑主機還在執行時使用，查看它的程序（簽章、token、記憶體傾印）、網路連線和 ETW 活動，找出執行中的系統和磁碟記錄不一致的地方，跑 Sigma 規則和關聯 hunt，深入分析它的時間軸。

常見流程：先用 Evidence Workbench 收集並界定範圍，再趁重點主機還在執行時，在上面執行 HostWitness。主機已經關機或碰不到時，HostWitness 仍可從 File 選單讀它的收集檔案，用來對照或替代：事件記錄（`EventLogs\*.evtx`）、登錄檔 hive（SYSTEM、SOFTWARE 和使用者 hive，`NTUSER_<SID>.dat` 這類名稱也可以）、Prefetch 資料夾、`MFT_Dump.bin`、`Amcache.hve` 和 `SRUDB.dat`。檔案由你挑選；HostWitness 不辨識收集包的目錄結構，那是 Evidence Workbench 的工作。

## 下載與驗證（SmartScreen 警告處理）

發行版**尚未採用 EV 簽章**，Windows SmartScreen 會顯示「未知發行者」警告——**這是預期行為，不代表檔案有問題**。取證工具會讀取原始磁碟、dump 記憶體、操作特權，比一般程式更容易被 SmartScreen 或防毒標記。

**執行前請務必先用 SHA-256 驗證檔案：**

```powershell
Get-FileHash .\HostWitness.exe -Algorithm SHA256
```

把輸出的 `Hash` 與對應版本 `docs\RELEASE_NOTES_<版本>.md`、GitHub Release 頁公布的雜湊比對。一行自動比對（把 `<EXPECTED_SHA256>` 換成公布值）：

```powershell
if ((Get-FileHash .\HostWitness.exe -Algorithm SHA256).Hash -eq '<EXPECTED_SHA256>') { 'OK：雜湊相符' } else { '警告：雜湊不符，請勿執行' }
```

驗證通過後，於 SmartScreen 畫面點「其他資訊」→「仍要執行」，或在檔案上按右鍵 → 內容 → 勾選「解除封鎖」。完整說明見 **[docs/VERIFY_AND_SMARTSCREEN.md](docs/VERIFY_AND_SMARTSCREEN.md)**（英文）。

## 自行建置

需 **.NET 8 SDK**（簽章另需 Windows SDK 的 `signtool`，可選）。不信任預編譯檔時，最可靠的做法是自行建置——程式碼可稽核、建置可重現。

```bat
git clone https://github.com/9-Security/HostWitness
cd HostWitness
cmd.exe /d /c .\publish.cmd
```

產出 `Release\HostWitness.exe`（self-contained 單檔，win-x64）。其他變體（ARM64、framework-dependent、僅建置測試）與發布細節見 **[docs/建置與發布.md](docs/建置與發布.md)**。

## 系統需求

- Windows 10 / 11，x64（或 ARM64）。
- **raw-disk / MFT、VSS 快照、記憶體 dump、Live Registry** 等功能需**系統管理員權限**；多數唯讀檢視可在一般權限下使用。

## 文件

| 主題 | 文件 |
| --- | --- |
| 使用說明 | [docs/使用說明.md](docs/使用說明.md) |
| 下載驗證與 SmartScreen | [docs/VERIFY_AND_SMARTSCREEN.md](docs/VERIFY_AND_SMARTSCREEN.md) |
| 取證限制與假設 | [docs/LIMITATIONS.md](docs/LIMITATIONS.md) · [docs/FORENSIC_ASSUMPTIONS.md](docs/FORENSIC_ASSUMPTIONS.md) |
| 架構 | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) |
| 開發者說明 | [docs/開發者說明.md](docs/開發者說明.md) |
| 建置與發布 | [docs/建置與發布.md](docs/建置與發布.md) |
| 功能與變更記錄 | [docs/變更摘要.md](docs/變更摘要.md) |
| 遠端採集 Agent | [docs/遠端採集Agent說明.md](docs/遠端採集Agent說明.md) |

## 授權

採用 **Apache License 2.0**——見 [LICENSE](LICENSE)。© 2026 nine-security Inc.

`WinDFIR.Core/Detection/Sigma/Rules/` 內建的 Sigma 規則來自 [SigmaHQ](https://github.com/SigmaHQ/sigma)，採 **Detection Rule License (DRL) 1.1**（非 Apache-2.0）——見[規則 README](WinDFIR.Core/Detection/Sigma/Rules/README.md)。

## 免責聲明

HostWitness 為使用者模式（user-mode）即時取證工具，僅可用於你有權調查的系統。執行任何即時工具都會擾動系統狀態，且足夠特權的核心／韌體植入可欺騙使用者模式採集——請將異常視為需佐證的線索，而非證據。見 [docs/LIMITATIONS.md](docs/LIMITATIONS.md)。
