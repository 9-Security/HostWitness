# 多主機採集標準作業程序（SOP）

給事件處理人員用的操作流程：以 HostWitness.Agent 在多台受查主機採集，並把 snapshot bundle 集中到同一個 case repository。
參數與行為的完整說明在各專題文件，本文只說明**照什麼順序做、每一步要確認什麼、要記錄什麼**：

- Agent 參數、結束代碼、採集來源：[遠端採集Agent說明.md](遠端採集Agent說明.md)
- Case repository 與 HTTP intake：[CaseRepositoryIntake說明.md](CaseRepositoryIntake說明.md)
- 取證限制：[LIMITATIONS.md](LIMITATIONS.md)
- 實驗環境演練用的腳本：[scripts/lab/README.md](../scripts/lab/README.md)

> HostWitness **不含遠端派送機制**。把 Agent 送到受查主機、在主機上執行，要用你們既有的管理工具（EDR 的 live response、GPO、SCCM／Intune、PsExec、WinRM、遠端桌面或人員到場）。本 SOP 不限定用哪一種。

---

## 0. 流程總覽

| 階段 | 做什麼 | 產出 |
|------|--------|------|
| 1. 準備 | 開案、選傳輸方式、準備並驗證 Agent | 案件編號、Agent 雜湊值、採集計畫 |
| 2. 收件端 | 建 repository；用 HTTP 時啟動 intake | repository 路徑或 intake URL、token |
| 3. 受查主機 | 派送 Agent、以系統管理員採集並發布 | 每台主機的結束代碼與主控台輸出 |
| 4. 收件檢查 | 驗雜湊、看 Collection Trust、對照稽核記錄 | 每個 bundle 的驗收結果 |
| 5. 收尾 | 停止 intake、作廢 token、清除派送檔案 | 收尾紀錄 |

每一階段的紀錄都寫進同一份監管鏈紀錄（§6）。

---

## 1. 準備

### 1.1 開案與採集計畫

- 決定**案件編號**，例如 `IR-2026-0616`，repository 資料夾以它命名。
- 列出受查主機清單：主機名、IP、作業系統、負責人、能用的派送方式。
- 決定**採集參數**。所有主機用同一組，結果才能互相比較：

| 參數 | 建議 | 說明 |
|------|------|------|
| 採集秒數 | 60–120 | 只影響 live 採集至少跑多久；事件記錄、離線檔都會讀完才停止 |
| `--etw` | 視情況 | 會記錄採集期間的即時活動，但會增加負載；懷疑攻擊仍在進行時才開 |
| `--sigma` | 一般不在受查主機上跑 | 比對會耗用受查主機的 CPU。收回後在分析機用 UI 的 Sigma 掃描，效果相同 |
| `--providers=` | 不指定 | 預設會啟用 ETW 以外的全部採集器 |

### 1.2 選傳輸方式

| 情況 | 用哪一種 |
|------|----------|
| 受查主機可以寫入共用資料夾（同網域、SMB 可達） | **FileSystem**：`--repo=\\fileserver\cases\<案件編號>`，不用架伺服器 |
| 受查主機到不了共用資料夾，但能連到一台彙整主機 | **HTTP intake**：`--repo=https://<彙整主機>:8443/` 搭配 token |
| 完全離線或隔離的主機 | 不用 `--repo`，採集到本機或外接媒體，再以人工帶回（§3.4） |

### 1.3 準備 Agent

1. 從原始碼建置，或使用正式發行版。用正式發行版時，先依 [VERIFY_AND_SMARTSCREEN.md](VERIFY_AND_SMARTSCREEN.md) 核對 SHA256。
2. 受查主機通常沒有安裝 .NET，建議發佈成**自帶執行環境的單一檔案**：
   ```powershell
   dotnet publish WinDFIR.Agent\WinDFIR.Agent.csproj -c Release -r win-x64 --self-contained `
     -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:DebugType=none -o <輸出資料夾>
   ```
   （`publish-agent.ps1` 產生的是需要預先安裝 .NET 8 執行環境的版本。）
3. 記錄這次要派送的 `HostWitness.Agent.exe` 的 SHA256：
   ```powershell
   Get-FileHash .\HostWitness.Agent.exe -Algorithm SHA256
   ```
   每台主機執行前都要比對這個值，確認派送過程沒有被替換。
4. 防毒或 EDR 可能攔截讀取原始磁碟、讀取其他程序等動作。必要時先為 Agent 的路徑或雜湊值建立排除規則，並記錄排除了什麼。

---

## 2. 收件端

### 2.1 FileSystem repository

- 建立 `\\fileserver\cases\<案件編號>`。
- 權限：受查主機執行 Agent 的帳號只需要**寫入**權限；分析人員需要讀取權限。不要給受查主機刪除或修改權限。
- 不需要啟動任何服務。

### 2.2 HTTP intake

在彙整主機上以系統管理員操作。細節見 [CaseRepositoryIntake說明.md](CaseRepositoryIntake說明.md) 的 §2–§4。

1. **憑證**：正式環境使用內部 CA 簽發、主旨為彙整主機 DNS 名稱的憑證；只有實驗環境才使用自簽憑證。用 `netsh http add sslcert` 綁定到連接埠（§4）。
2. **URL ACL**：intake 不以系統管理員執行時，先執行 `netsh http add urlacl`（§3）。
3. **防火牆**：只對受查主機所在的網段開放該連接埠。
4. **token**：
   ```
   HostWitness.Agent.exe intake --new-token > D:\intake\token.txt
   ```
   token 檔只給 intake 服務帳號和 IR 人員讀取。**token 等同密碼**，而且整個 intake 共用一個，不綁定主機。
5. **啟動**：
   ```
   HostWitness.Agent.exe intake --repo=D:\cases\<案件編號> --prefix=https://+:8443/ --token-file=D:\intake\token.txt
   ```
   確認啟動訊息中的監聽位址、repository 路徑、認證方式（token）和傳輸方式（https）都正確。設定不安全時 intake 會拒絕啟動，請依訊息修正，**不要**為了能啟動就加上 `--no-auth` 或 `--allow-plaintext`。
6. 一個 repository 只能有**一個** intake 行程負責。
7. 確認 repository 所在磁碟有足夠空間：已發布的 bundle 沒有總容量上限，每台主機的 bundle 可能從數百 MB 到數 GB。

### 2.3 連線測試

先挑一台受查主機或測試機，從那台主機確認三件事：DNS 名稱解析到彙整主機、憑證被信任、token 被接受。最簡單的方法是做一次短時間採集並發布（例如 `30` 秒），確認結束代碼是 `0`。

---

## 3. 受查主機採集

### 3.1 執行前

- 以**系統管理員**執行。不是系統管理員時讀不到 Security 事件記錄和其他使用者的 artifact，結束代碼一定是 `5`。
- 比對 Agent 的 SHA256（§1.3）。
- 記錄執行時間：分析人員手邊的參考時鐘，和受查主機自己的時鐘各記一次。manifest 的時間來自受查主機的時鐘，時鐘有偏差時要靠這筆紀錄校正。
- **先做 live 採集，再做其他重度操作**（例如 KAPE 映像、重新開機、隔離網路），因為程序和網路連線等揮發性資料會先消失。
- token 只用 `--repo-token-file` 或環境變數 `HOSTWITNESS_INTAKE_TOKEN` 傳入，不要寫在命令列：命令列參數其他使用者可以在程序清單看到。

### 3.2 採集指令

```powershell
# FileSystem repository
.\HostWitness.Agent.exe C:\HWCollect 90 --repo=\\fileserver\cases\IR-2026-0616

# HTTP intake
.\HostWitness.Agent.exe C:\HWCollect 90 --repo=https://intake.corp.local:8443/ --repo-token-file=C:\HWCollect\token.txt
```

指令打錯（不認得的選項、少了值、`--providers=` 名稱錯誤、無效的秒數）時，Agent 會在採集前拒絕並以結束代碼 `1` 結束，修正後重新執行即可。不確定參數時可以先執行 `HostWitness.Agent.exe --help`。

Agent 會先把 bundle 匯出到輸出資料夾（上例為 `C:\HWCollect\snapshot_*`），驗證完成後再發布。發布失敗時，本機的 bundle 仍然完整，可以重新發布，也可以改用人工帶回。

### 3.3 離線資料庫（SRUM、BITS、WMI、.evtx）

- 系統正在使用的檔案（live `SRUDB.dat`、`qmgr.db`、`OBJECTS.DATA`、`winevt\Logs`）不能直接讀取，請先用 VSS、KAPE 或 `wevtutil epl` 複製出來，再用 `--srum=`、`--bits=`、`--wmi=`、`--evtx=` 指定複製出來的檔案。
- 同一次執行不能同時開啟 page size 不同的 SRUM 和 BITS，**請分成兩次執行**。
- 檔案很多或很大時，加 `--offline-timeout=0`，並調高 `settings.json` 的 `Index.MaxEvents`；也可以把檔案帶回分析機再解析。

### 3.4 依結束代碼處理

| 代碼 | 意義 | 要做什麼 |
|------|------|----------|
| `0` | 採集、匯出、發布都成功 | 記錄結果，繼續下一台 |
| `5` | 已匯出（並已發布），但**證據不完整** | bundle 照常保留。把 stderr 最後列出的 `Evidence is INCOMPLETE` 原因記下來，判斷要不要修正後重採（例如改用系統管理員執行） |
| `3` | 已匯出，但**發布失敗** | 依訊息修正（token、憑證、網路、intake 的上限）後，重新發布**本機這份 bundle**：在 HostWitness UI 用 **File → Publish to Case Repository…** 選這個 `snapshot_*` 資料夾，同一份採集會從中斷處續傳。**不要**直接再跑一次 Agent：那會重新採集，產生另一份 `collectionId` 不同的 bundle。修不好就改用人工帶回 |
| `1` | 未產生有效 bundle（離線檔檢查失敗、採集器啟動失敗或匯出失敗） | 依 stderr 修正後重新採集 |
| `2` | 停止採集器時失敗，未匯出 | 重新採集；重複發生時，把完整輸出交給維護者 |

不要只看主控台有沒有出現「Done」，一律以結束代碼為準。把每台主機的完整主控台輸出存檔，附在監管鏈紀錄裡。

**人工帶回**：把整個 `snapshot_*` 資料夾複製到外接媒體或分析機，**不要**只複製部分檔案。到了分析機上，用 UI 的 **File → Publish to Case Repository…** 發布到 repository，或直接以 §4 的方式驗收。

### 3.5 執行後

- 從受查主機刪除 token 檔。
- Agent 執行檔與輸出資料夾要保留到收件端驗收完成（§4）再刪除，萬一需要重新發布還用得到。
- 記錄 Agent 在受查主機上留下的痕跡，分析時才不會誤判：執行檔、輸出資料夾，以及執行本身產生的 Prefetch 和事件記錄。

---

## 4. 收件檢查

repository 的結構是 `<repository>\<主機名>\<collectionId>\`。`collectionId` 是每次採集的 GUID，寫在 `manifest.json`。

逐一檢查每個 bundle：

1. **雜湊**：
   ```powershell
   .\scripts\VerifySnapshotIntegrity.ps1 -SnapshotPath "D:\cases\IR-2026-0616\HOST-A\<collectionId>"
   ```
   這支腳本的批次模式（`-SnapshotRoot`）只會找 `snapshot_*` 資料夾，repository 裡的 bundle 不叫這個名字，所以請逐一用 `-SnapshotPath` 驗證，或用迴圈：
   ```powershell
   Get-ChildItem D:\cases\IR-2026-0616 -Directory | Where-Object Name -ne '.intake' |
     Get-ChildItem -Directory | ForEach-Object { .\scripts\VerifySnapshotIntegrity.ps1 -SnapshotPath $_.FullName }
   ```
2. **記錄 `hashes.txt` 本身的 SHA256**：`hashes.txt` 和它列出的檔案放在同一個資料夾，能改檔案的人也能改它。驗收時把它的雜湊值記進監管鏈紀錄，之後才能證明 bundle 在驗收後沒有被改過。
3. **Collection Trust**：在分析機用 HostWitness 的 **File → Open Snapshot…** 開啟 bundle 的 `timeline.json`，再開 **File → Collection Trust…**：紅燈代表證據不完整或有問題，黃燈代表有截斷或警告。每個紅燈、黃燈都要記錄原因。
4. **主機身分**：持有 token 的人可以宣稱任何主機名，所以要拿 manifest 的 `host.hostname`、`host.machineSid`，對照 intake 稽核記錄（`<repository>\.intake\audit\intake-audit.jsonl`）的來源位址和你的主機清單。三者對不上時，要先查清楚，才能採用這份 bundle。
5. 確認主機清單裡每一台都有 bundle，而且只有一份預期的採集；多出來的 bundle 要查明來源。

---

## 5. 收尾

1. 所有主機都驗收完成後，在 intake 視窗按 Ctrl+C 停止。
2. **作廢 token**：刪除 token 檔。下次案件重新產生，不要沿用。
3. 依需要移除憑證綁定、URL ACL 和防火牆規則。實驗環境的腳本可以用 `-Uninstall` 還原。
4. 保存稽核記錄（`.intake\audit\`）。它屬於監管鏈紀錄，intake 也不會自動刪除舊檔。
5. 從受查主機刪除 Agent 和輸出資料夾，並記錄刪除時間。
6. repository 依你們的證據保存政策設定唯讀或封存。

---

## 6. 監管鏈紀錄

每台主機至少記錄下列欄位：

| 欄位 | 範例或來源 |
|------|-----------|
| 案件編號 | `IR-2026-0616` |
| 主機名、IP | 主機清單 |
| 操作人員、派送方式 | 例如 EDR live response |
| Agent SHA256 | §1.3 |
| 指令（token 以「檔案」代替，不寫出內容） | §3.2 |
| 開始與結束時間（參考時鐘和受查主機時鐘） | §3.1 |
| 結束代碼、`INCOMPLETE` 原因 | §3.4 |
| `collectionId` | `manifest.json` |
| `hashes.txt` 的 SHA256、雜湊驗證結果 | §4 |
| Collection Trust 紅燈與黃燈 | §4 |
| 稽核記錄的來源位址 | §4 |
| 收尾動作與時間 | §5 |

---

## 7. 已知限制

- token 是整個 intake 共用的，不綁定主機；repository 也沒有總容量上限（見 [CaseRepositoryIntake說明.md](CaseRepositoryIntake說明.md) §7）。
- 同一個 NAT 或代理後方的主機共用速率和封鎖額度，其中一台失敗次數過多，會讓同一位址的其他主機一起被封鎖 15 分鐘。
- live 採集會在受查主機上留下痕跡，事件記錄也只讀每個頻道最新的 20,000 筆（見 [LIMITATIONS.md](LIMITATIONS.md) §22a）。
- 遠端部署目前只在實驗環境演練過，尚未完成 Win10、Win11、Server 的實機驗證。Agent、中央案件儲存庫和 HTTP intake 伺服器自 2026-12-24 起為**維護模式**：只修錯誤和安全問題，不再增加功能。實機驗證已暫停。

---

**文件更新**：2026-12-24（Agent 進入維護模式，實機驗證暫停）；2026-12-23（初版）。
