# 技術債與架構備忘 (Technical Debt)

本文件集中記錄已知技術債、過渡方案與後續重構方向，反映 `main` 的程式現況（v1.6.0 之後，尚未發布的變更見 `變更摘要.md`）。與 `ARCHITECTURE.md` §13（Known structural debt）互補；各 artifact 的行為邊界見 `docs\LIMITATIONS.md`。

**處理狀態摘要**

| 項目 | 狀態 |
|------|------|
| §1 Registry Live 路徑 | ✅ 已收斂：Live 僅為 explicit opt-in 的 non-forensic inspector，啟用條件集中於 `RegistryLivePolicy`；是否移除延後至下一個 major 版本 |
| §2 UI 耦合（分頁／工具列／Detach） | ✅ 已抽出 `MainViewModel`、`ViewRegistryService` |
| §3 Index 持久化 | ✅ Session 還原（含 schema 版本檢查）與 SQLite 匯出／分頁載入已實作；**完整 canonical store 未實作**，仍依決策框架 |
| §4 Docking | ⏸ 以 Detach／Restore 滿足需求，未開工 |
| §5 P/Invoke | ✅ `SafeRegistryHandle`、無 `DangerousGetHandle`，註解與文件連結已補 |
| §6 `MainWindow.xaml.cs` 過大 | ✅ **主要部分已完成**：依功能拆成 partial 檔；provider 生命週期、manifest、匯出 preflight、snapshot 開啟、publish 已抽成有測試的共用服務（剩餘顯示邏輯見 §6） |
| §7 匯出格式版本治理 | ✅ SQLite 唯讀開啟並拒絕較新版本；snapshot `snapshotFormat` 已強制檢查（2026-12-05） |
| §8 Case repository intake | ✅ **已強化**（2026-12-07）：上傳與儲存上限、速率限制與認證封鎖、啟動安全檢查、稽核記錄、`Agent intake` 子命令；剩餘：無 repository 總容量上限、token 不綁定主機、單一行程計量 |
| §9 ESE page size 行程全域限制 | ❌ **新增**：同一行程無法開啟不同 page size 的 ESE 資料庫 |
| §10 Obsolete API | ⏸ 保留相容，待移除 |
| §11 Agent 離線 `--evtx` 受採集計時器截斷 | ✅ 已修正（2026-12-05）：離線檔解析到底、不受 20,000 筆上限、採集前檢查、逐檔結果記入 manifest 與 trust |
| §12 Live 事件記錄讀取最舊的 20,000 筆 | ✅ 已修正（2026-12-05）：改讀最新 20,000 筆，涵蓋範圍記入 manifest 與 trust |
| §13 Agent 遠端部署實機驗證 | ⏳ 採集 SOP（`多主機採集SOP.md`）與實驗環境腳本（`scripts/lab/`）已備妥；尚未在 Win10／Win11／Server 實機跑過 |
| §14 Amcache／MFT 進索引的已知缺口 | ⏸ 刻意未做：Amcache 刪除機碼、`$ATTRIBUTE_LIST` 檔名、即時 Amcache 多一次 VSS |
| `ShellExecute`／`Process.Start` hardening | ✅ 全部集中於 `ShellLaunchHelper`（UI 內已無其他 `Process.Start` 呼叫處） |

---

## 中長期排程（優先順序 + 建議處理方式）

排序原則：**風險**、**對 stable 邊界定義之影響**、**投資報酬**。先前的 Registry Live 產品決策、ShellExecute hardening 與匯出格式版本治理（§7）已完成，見 §1、§7 與文末「已完成項目」。

### 優先 1 — 拆分 `MainWindow.xaml.cs`（§6）

- **狀態（2026-12-06）**：✅ 主要部分已完成（見 §6）；下一個優先項目改為優先 2。

- **理由**：所有新功能（snapshot、publish、trust、cross-source、session）都持續堆進 code-behind，變更風險與測試難度隨之上升；`WinDFIR.Tests` 只能測 pure helper，無法測 MainWindow 的流程。
- **建議處理方式**：**漸進抽出**，不全面重寫。依功能邊界逐一抽成 Core 服務或 ViewModel（例如 provider 生命週期／事件匯流、snapshot 開啟與匯出、publish、session），每抽一塊補上對應測試。**新功能一律不要再加進 MainWindow**。

### 優先 2 — Intake 伺服器 hardening（§8）

- **狀態（2026-12-07）**：✅ 已完成並經 security review（見 §8）；剩餘項目見 §8「仍未處理」。

### 優先 3 — Index 完整持久化（§3）

- **理由**：產品能力升級，非 release 風險；需先回答 §3 決策框架。
- **建議處理方式**：**先定目標再寫 code**；在未定案前不實作 canonical store 或大量 migration 邏輯。

### 優先 4 — 完整 Docking UI（§4）

- **理由**：偏 UX／架構整潔；Detach／Restore 已滿足多視窗檢視。
- **建議處理方式**：**僅在**現有多視窗模式被證明不足時再開工；維持 `ViewRegistryService` 邊界，先做小型 prototype，且應排在 §6 拆分之後。

---

## 1. Registry 提供者（過渡方案）

**現狀**

- **RegistrySearchProvider**：使用 Live Registry API + P/Invoke `RegQueryInfoKey`（`SafeRegistryHandle`）取得 LastWriteTime；程式內已標註為過渡方案。
- **正式決策（2026-03-20，現行有效）**：保留 Live Registry，定位為 **explicit opt-in** 的 **non-forensic inspector**；**不屬於**預設 stable / forensic workflow；鑑識主路徑以 **Offline Hive**（`OfflineHiveRegistryProvider`，含 VSS 與 raw disk）為準。是否移除延後至**下一個 major 版本**再評估。
- **Live 啟用條件**：僅 `RegistryLivePolicy.IsLiveRegistryEnabled`（`UiSettings`：須關閉「僅離線登錄檔」且開啟「實驗性 Live Registry」）。UI、Agent 只透過此閘道決定是否建立 `RegistrySearchProvider`；manifest／preflight 使用 `CollectionMetadataBuilder.IsLiveRegistryEnabled`（轉送同一閘道）。請勿在他處複製該布林式。
- **Registry Search 自訂查詢**：重用啟動時的同一 provider 實例（`RunQueriesAsync`），不另行 `new`。
- **UI 標示**：Live 模式時選單 ToolTip 與 Registry Search 對話框標示「Live (non-forensic)」。
- **Cross-source 依賴**：`CrossSourceRunKeyAnalyzer`（Run key live vs offline 比對）需要 Live Registry 事件，因此在預設鑑識設定下為 no-op。若未來移除 Live 路徑，需改以其他方式取得 live 視角（或接受此檢查移除）。
- **文件與實作同步**：變更 `RegQueryInfoKey` 的 DllImport 宣告、參數型別或 handle 傳遞方式時，須於**同一變更**更新 `RegistrySearchProvider.cs` 註解、`docs\LIMITATIONS.md` §2、`docs\RegistrySearch說明.md` 及本節與 §5。

**參考**：`ARCHITECTURE.md` §11.3、§13；`docs\RegistrySearch說明.md`；`docs\LIMITATIONS.md` §2、§26。

---

## 2. UI 與 MainWindow 耦合（分頁／工具列／Detach）

**已做**

- **MainViewModel**：集中管理 `SelectedDynamicTabIndex`、`SelectedStaticTabIndex`（TwoWay 綁定至 TabControl）；`CurrentContentKey`、`ToolbarViewType` 由選中分頁導出。
- **工具列**：按鈕顯示由 `ToolbarViewType` + `ToolbarViewTypeToVisibilityConverter` 驅動（已無 code-behind 的 `UpdateToolbarVisibility`）。
- **Detach 按鈕**：圖示與 ToolTip 由 `MainViewModel.IsDetachRestoreMode`、`DetachButtonToolTip`、`UpdateDetachState(bool)` 驅動。
- **ViewRegistryService**：視圖實例與 Detach 視窗／視圖字典由 `WinDFIR.UI.Services.ViewRegistryService` 持有，MainWindow 只透過服務存取。

**未做**：分頁與 Detach 以外的流程（provider、snapshot、publish 等）仍在 MainWindow code-behind，見 §6。

**參考**：`ARCHITECTURE.md` §11.2。

---

## 3. Index 持久化

**現狀**

| 機制 | 用途 | 版本處理 |
|------|------|----------|
| `SessionPersistence`（`%AppData%\HostWitness\last_session`：`timeline.json` + `meta.json`） | 工作階段還原；關閉時自動儲存，另有 **File → Save session now** | `sessionSchemaVersion`（目前 1）；遇較新版本**拒絕載入**並提示，舊 meta 缺欄仍相容 |
| `SqliteIndexPersistence` | 匯出 SQLite 供離線查詢；可分頁載回 UI（`LoadEventsPage` → `SnapshotActivityIndex`） | `schema_version`（目前 2）；讀取一律唯讀、不做 migration；遇較新或無法辨識的版本**拒絕載入**；舊 v1（無 `category` 欄位）照原樣讀取，見 §7 |
| Snapshot bundle（`SnapshotExporter`／`SnapshotImporter`） | 證據交付與跨主機交換（case repository） | `manifest.json` 的 `snapshotFormat`（目前 `1.0`）；同 major 可載入，其他 major 或非版本值**拒絕載入**，見 §7 |

三者都**不是**長期 canonical store。

### 完整持久化：決策框架（開工前必答，先文件後 code）

**觸發條件**：有明確產品需求（例如：必須離線查詢百萬級事件、必須跨機交換「調查專案」、或必須與第三方工具鏈對接）再啟動；否則維持既有 Session 還原、SQLite 匯出與 snapshot 路徑。

**1 — 產品定位（主類型須定一個為主，可宣告次要目標）**

| 類型 | 涵義 | 對設計的含意（摘要） |
|------|------|----------------------|
| **Session cache** | 延續上次工作狀態、快速還原 | 可接受與記憶體模型相近的簡化 schema、壽命短、版本可較鬆；**不**必承諾與 snapshot／manifest 長期相容。 |
| **分析資料庫** | 本機為主的查詢與關聯 | 強調索引、查詢計畫、容量與**單一 canonical store**；schema 與 migration 是核心成本。 |
| **可交換格式** | 給他機或他工具匯入／匯出 | 強調**穩定欄位語意**、版本號、向後相容策略與 **golden sample**。目前 snapshot bundle 已實質扮演此角色（§7）。 |

**2 — 單一 canonical store**：決定執行期與儲存後的**唯一權威**在哪（僅 SQLite、僅某匯出包、或記憶體 + 明確 replay 規則），避免 UI、Core、匯出器各自延伸欄位或路徑慣例。

**3 — Schema version**：訂出版本欄位位置與**相容範圍**（例如同一 major 內向上相容、跨 major 需遷移工具）。

**4 — Migration policy**：載入舊版時**拒絕並提示**、**自動升級**、或**唯讀舊檔 + 另存新檔**，須明文選擇並界定由誰負責遷移。

**5 — 實作與驗證順序**：Importer／Exporter 與 UI 流程；**golden sample**（含邊界欄位）納入測試，版本 bump 時必跑。

**參考**：`ARCHITECTURE.md` §8。

---

## 4. Docking / 獨立視窗

**現狀**：動態與靜態分頁皆支援「Detach to Window」與「Restore to Main Window」，分離後浮動視窗有獨立工具列。視圖與 Detach 狀態由 `ViewRegistryService` 持有，未來可替換為 Docking 實作。

**可選方向**：完整 Docking（拖曳、停靠、儲存版面）需較大 UI 重構；目前以 Detach／Restore 滿足多視窗檢視。版面位置與分頁索引已由 `LayoutPersistence` 儲存／還原。規劃順序見「中長期排程」優先 4。

---

## 5. P/Invoke 與安全

**現狀**：`RegistrySearchProvider` 使用 `RegQueryInfoKey(SafeRegistryHandle)`，未使用 `DangerousGetHandle`；程式內註解標明過渡方案並連結本文件與 `docs\LIMITATIONS.md` §2。鑑識優先使用 Offline Hive。維護規則同 §1「文件與實作同步」。

**參考**：`docs\RegistrySearch說明.md`。

---

## 6. `MainWindow.xaml.cs` 過大（新增）

**現狀（2026-12-06 第一階段後）**：原本統計的「約 4,600 行」有約 1,900 行是早期換行轉換造成的多餘空行（實際 2,728 行）；已移除，並把 `MainWindow` 依功能拆成 partial 檔，**未改任何邏輯**：

| 檔案 | 內容 | 行數 |
|------|------|------|
| `MainWindow.xaml.cs` | 欄位、建構函式、快捷鍵、分頁切換、小型按鈕處理 | 471 |
| `MainWindow.Lifecycle.cs` | 啟動／關閉、上次 session 還原與儲存、版面儲存與還原 | 455 |
| `MainWindow.DetachedTabs.cs` | 分頁 Detach／Restore（動態與靜態分頁）與其工具列 | 569 |
| `MainWindow.Collection.cs` | provider 啟動、事件進 index 與 UI 佇列、index 修剪、狀態列 | 471 |
| `MainWindow.Snapshot.cs` | snapshot 開啟／關閉、SQLite、Collection Trust、匯出（選項、preflight）、case repository 發布；第二階段後判斷邏輯已移到共用服務 | 475 |
| `MainWindow.OfflineLoads.cs` | File ▸ Load 六種離線來源（.evtx、SRUM、BITS、WMI、Amcache、MFT）與 Scan Live MFT；檔案對話框之後共用 `RunOfflineSourceAsync` | 284 |
| `MainWindow.Tools.cs` | 結束、設定、Registry 搜尋、診斷匯出、About | 160 |
| `MainWindow.Sigma.cs` | Sigma 掃描、Detections 分頁跳回 Timeline | 134 |

行數於 2026-12-23 更新（合計約 3,000 行）。

**仍待處理**：上述仍是 code-behind，無法單元測試。內容包含：live index 與 provider 生命週期、UI 事件佇列與刷新計時器、snapshot 開啟（完整性驗證、匯入、trust window）與匯出、SQLite 匯出／載入、session 儲存／還原、case repository 發布、cross-source 觸發、狀態列診斷（ETW drop、UI backpressure、`LiveCollectionAssessor`）。

**影響**：這些流程無法單元測試（目前 UI 相關測試只涵蓋 pure helper，例如 merged MFT 的 `BuildMergedEntries`）；功能交錯，修改一處容易影響他處。

**第二階段進度（2026-12-06）**：
- ✅ `CollectionManifestBuilder`（Providers）：Agent 與 UI 共用的 manifest 欄位建構，取代兩邊各自的程式。順帶修正已出現的差異：Agent manifest 補上 `knownLimitations`、`etwTotalDrops`（啟用 ETW 時）與 `collectionSummary.etwDroppedEventTotal`；UI 匯出補上 `collectionWarnings`（`SessionWarningLog` 保留整個 session 的警告，狀態列仍只顯示最新）。
- ✅ `SnapshotPreflightGate`（Core）：匯出前檢查的判斷與訊息文字，UI 只負責顯示 MessageBox。
- ✅ `ProviderSession`（Providers）：Agent 與 UI 共用的 provider 生命週期（事件經各自的 gate 正規化後轉送、啟動與 rollback、限時停止、卸離與釋放；被放棄的 provider 不呼叫 Dispose，以免卡住）。UI 關閉時每個 provider 最多等 15 秒、全部合計 30 秒（時間用完後剩下的一起再給 2 秒），逾時者記入 app log 並提示；釋放 provider 也有時間上限（預設合計 10 秒，Agent 同樣適用），逾時者不再等待並回報。（2026-12-06 code review 後續）
- ✅ `SnapshotOpenService`（Core）：snapshot 開啟流程（解析 bundle 一次 → 驗證完整性 → 匯入 → 評估 trust，全部針對同一資料夾），分成 `VerifyAsync`／`LoadAsync` 兩步，讓 UI 在中間詢問；完整性警告文字為純函式（並過濾 issue 中的控制字元）。
- ✅ `CaseRepositoryPublisher`（Core）：發布到 case repository（建立 sink、管理 `HttpClient`、例外轉為失敗結果、結果文字），Agent 與 UI 共用相同措辭；issue 文字（可能來自遠端 intake 伺服器）一律過濾並限長。
- ✅ 關閉時是否儲存 session 改為詢問（`DecideSessionCloseAction`），不再每次啟動都提示還原。

**第二階段已完成**：原列的四個邊界（provider 生命週期、匯出選項與 preflight、snapshot 開啟、publish）都已抽成有測試的服務。

**剩餘（低優先，依需要再做）**：UI 事件佇列與刷新、SQLite 匯出／載入、session 還原、狀態列診斷、分頁 Detach 仍在 code-behind；多為 WPF 顯示邏輯，抽出的收益較低，建議在要修改該處時順手抽出純函式並補測試，不另開大型重構。

**參考**：`ARCHITECTURE.md` §11.2、§13。

---

## 7. 匯出格式版本治理（新增）

**現狀**

- **SQLite**（`SqliteIndexPersistence`）：✅ **已修正（2026-12-05）**。原本讀取路徑會先呼叫 `EnsureSchema`，把任何不等於 2 的 `schema_version`（包含較新版本）改寫為 2，並在開啟時建立 meta 表／索引、補欄位，等於開啟即修改檔案。現在所有讀取路徑以 `Mode=ReadOnly` 開啟、不做任何 migration：較新或無法辨識的 `schema_version` 丟出 `NotSupportedException`（UI 顯示「Load failed」與原因）；舊 v1 檔（無 `category` 欄位）照原樣讀取，category 篩選與分頁改在記憶體中進行；沒有 `events` 表的非 HostWitness 資料庫回傳空結果且不建立任何表。測試：`SqliteIndexPersistenceSchemaTests`（以 SHA-256 驗證讀取前後檔案不變）。
- **Snapshot bundle**：✅ **已修正（2026-12-05）**。`manifest.json` 其實早已寫入 `"snapshotFormat": "1.0"`（先前版本的本文件誤記為「沒有格式版本」），但沒有任何程式讀取或檢查它，且 `ManifestExtras` 可覆寫該值。現在由 `WinDFIR.Core.Snapshot.SnapshotFormat` 統一定義與檢查：
  - **版本規則**：`major.minor`。向後相容、可忽略的新增（新的選填欄位或檔案）只升 **minor**；舊版讀取器會誤讀的變更（改名、移除、語意或版面改變）升 **major**。
  - **匯出**：`SnapshotExporter` 在套用 `ManifestExtras` 之後才寫入 `snapshotFormat`，呼叫端無法覆寫。
  - **匯入**：`SnapshotImporter.LoadFromFolder(Async)` 遇到不同 major、非 `major.minor` 字串或非字串值時丟出 `NotSupportedException`（UI 顯示「Failed to open snapshot」與原因）；同 major 的較新 minor 照常載入；沒有 `snapshotFormat`（或沒有 manifest）的舊 bundle 照常載入。
  - **Collection Trust**：新增「Snapshot format」訊號 — 相同版本為綠；較新 minor 為黃（新欄位不會顯示或評估）；缺欄位為 UNKNOWN（黃）；不支援為紅。
  - 測試：`SnapshotFormatTests`、`CollectionTrustAssessorTests`、`SnapshotExporterTests`。

**尚存限制**：`SnapshotIntegrityVerifier` 與 case repository（`FileSystemArtifactSink`、intake）不檢查格式版本 — 它們只驗證雜湊與搬移檔案，不解讀內容，因此不需要；`SessionPersistence` 的 `last_session` 另有 `sessionSchemaVersion`。

**建議**：
1. ~~SQLite 遇到較新 `schema_version` 時拒絕並提示；檢視時以唯讀開啟~~ ✅ 已完成。
2. ~~`manifest.json` 格式版本由匯入與 trust 檢查~~ ✅ 已完成（沿用既有的 `snapshotFormat` 欄位，不另加新欄位）。
3. 加入 golden sample 測試，版本 bump 時必跑。
4. 異動 `manifest`、snapshot 或 SQLite schema 前，先做高風險 review，並同步相容性說明與文件（原列於已移除的 `待修復問題記錄.md`）。

---

## 8. Case repository intake 伺服器（新增）

**現狀（2026-12-07 強化後）**：`HostWitness.Agent.exe intake` 執行 intake 伺服器。`IntakeServerOptions` 在不安全設定時拒絕啟動（沒有 token、可從外部連線的 `http://`；`localhost` 視為可從外部連線，因 HTTP.sys 以 Host 標頭比對）。`IntakeRequestRouter` 負責並行上限、`IntakeRateLimiter`（每位址速率與認證失敗封鎖）、finalize 並行上限與 `IntakeAuditLog`。`BundleIntakeService` 執行 `IntakeLimits`（單檔、單一採集總量與檔案數、進行中採集數含每位址上限、磁碟保留量、最低上傳速率、路徑規則、暫存過期），finalize 前檢查 manifest 的 `collectionId` 與磁碟空間。client 拒絕以明文把 token 送到其他主機、遇 429／503 依 `Retry-After` 重試、逾時依大小計算。TLS 仍以 `netsh http add sslcert` 綁定（無程式內憑證管理）。

**仍未處理**：
- repository 總容量沒有上限（已發布的 bundle 不計入任何限額），需監控磁碟。
- token 為整個 intake 共用，不綁定 hostname；持有 token 者可宣稱任何主機名。
- 計量在記憶體中：一個 repository 只能由一個 intake 行程負責。
- 兩個**不同行程**同時發布**同一** `collectionId` 到共享檔案系統時沒有跨行程鎖（`KeyedAsyncLock` 僅限行程內；因 `collectionId` 為 GUID，實務上幾乎不會發生）。
- 速率限制與封鎖以 TCP 對端位址計算，NAT／代理後方的主機共用額度。

**參考**：`ARCHITECTURE.md` §9；`docs\RELEASE_NOTES_1.3.0.md`「Honest bounds」。

---

## 9. ESE page size 為行程全域設定（新增）

**現狀**：ManagedEsent／`esent.dll` 的 database page size 是行程全域參數。`EseDatabaseReader` 開啟過某個 page size 的資料庫（例如 SRUM 的 `SRUDB.dat`）後，同一行程無法再開啟不同 page size 的資料庫（例如 BITS 的 `qmgr.db`），目前以明確警告呈現，使用者需重啟程式。

**可選方向**：將 ESE 讀取移到獨立子行程（每個 page size 一個），或在 Agent 中依序以子行程處理。成本中等，待有實際需求（同一次分析需同時載入 SRUM 與 BITS）再做。

**參考**：`docs\LIMITATIONS.md` §24。

---

## 10. Obsolete API（新增）

**現狀**：`ActivityEvent`（`EventType`、`LegacyEvidence`、`ProcessKey`、`NetworkKey`）、`IActivityIndex`（`GetEventsByNetwork`、`GetEventsByType`、`GetEventsByProperty`）與 `KeyGenerator.GenerateNetworkKey` 仍以 `[Obsolete]` 保留。正式程式碼已不再呼叫，僅 `SnapshotActivityIndex` 為實作介面而保留（`#pragma warning disable CS0618`），以及 `KeyGeneratorTests` 中的相容性測試。

**建議**：確認舊 snapshot（`timeline.json`）反序列化不依賴這些欄位後，於下一個 major 版本移除。

---

## 11. Agent 離線 `--evtx` 受採集計時器截斷（✅ 已修正 2026-12-05）

**原問題**：Agent 一律「啟動採集器 → 等待採集秒數 → 停止」，離線 `.evtx` 解析在計時器到期時被 `StopAsync` 取消，未讀完的記錄靜默遺失（實測 10 個 evtx：1 秒只得 1,515 筆，60 秒得 91,594 筆），manifest 未標示。

**修正**：EventLog／SRUM／BITS／WMI provider 實作 `IOfflineSourceProvider`（`OfflineSourcePaths`、`OfflineCompletion`）；Agent 以 `ProviderLifecycleHelper.WaitForOfflineSourcesAsync` 等待採集秒數**與**離線解析兩者都結束才停止，上限 `--offline-timeout`（預設 1800 秒，0 = 不限）。每個離線 provider 的結果寫入 manifest `offlineSources`；未完成者在 Collection Trust 為紅燈並於 stderr 警告。實測：`--offline-timeout=2` 得 2,825 筆並正確標為未完成。

**同日補強**：
- 追查時發現離線 evtx **每檔被 live 的 20,000 筆上限截斷**，且由舊到新讀取，等於丟掉最新的記錄（CASE004：Security 35,595 筆只留 20,000）。離線檔改為讀到檔尾：CASE004 由 91,594 筆變為 131,902 筆，與 `Get-WinEvent` 一致。
- 各 provider 原本吞掉單檔錯誤（evtx 完全無聲；SRUM/BITS/WMI 只寫 `CollectionWarnings`，Agent 從未讀取）。現在每檔回報 `OfflineFileResult`（筆數／錯誤／警告），寫入 manifest 並進 Collection Trust。
- Agent 採集前以 `OfflineSourcePreflight` 檢查離線檔（不存在、空檔、資料夾、權限、被鎖、ESE page size 衝突），失敗即以結束代碼 1 結束。
- 離線證據不完整時 Agent 以結束代碼 `5` 結束（snapshot 仍匯出／發布）；`RunCollectAndCopy.ps1` 照樣複製回傳並以 `5` 結束、狀態檔 `success=false`。
- Agent 將 `CollectionWarnings` 與 index 淘汰筆數（`indexEvictedEvents`）寫入 manifest 與 stderr。
- live 頻道同樣由舊到新讀取最多 20,000 筆的問題見 §12（已修正）。

---

## 12. Live 事件記錄讀取最舊的 20,000 筆（✅ 已修正 2026-12-05）

**原問題**：`EventLogProvider` 讀 live 頻道時由舊到新讀取，每頻道達 `MaxEventsPerLog`（20,000）即停止，超過 2 萬筆的頻道讀到的是**最舊**記錄，最近的事件反而缺漏，manifest 未標示。修正時另發現兩點：live 讀取是一次性快照（約 9 個頻道 × 2 萬筆，實測約 20 秒），同樣會被 Agent 採集計時器截斷（預設 30 秒也可能不夠）；權限不足的頻道（無管理員時的 Security）靜默略過。

**修正**：
- 先以 `ReverseDirection` 取得最新 RecordId，再以 XPath `EventRecordID > 最新 − 上限` 正向讀取：保留最新 2 萬筆，且仍由舊到新送出。不直接反向讀取，是因為程序連結需要先看到 4688 建立事件再看到同 PID 的後續事件。
- 每個頻道記錄 `LiveChannelRead`（讀取筆數、日誌總筆數、是否截斷／完成、錯誤），寫入 manifest `eventLogChannels` 與 `eventLogReadComplete`（UI 與 Agent 匯出皆有）；Collection Trust「Event log coverage」：截斷或無法讀取為黃燈，讀取被中止為紅燈。
- Agent 等待 live 讀取完成（上限同 `--offline-timeout`），被中止時結束代碼 `5`。
- 實測（未提權）：System 讀到 RecordId 199,819–219,818（最新 2 萬筆，先前為 179,091 起的最舊 2 萬筆），Application 同樣為最新 2 萬筆；Security 記為 access denied。
- 假設同一頻道 RecordId 連續；若有缺號，視窗內只會少於 2 萬筆，不會讀到舊記錄。

**Security review（Fable，2026-12-05，範圍 `81fff7b..` 工作目錄）後續修正**：
- H1：拿掉離線 evtx 上限後，大量事件會讓 index 淘汰**最早放入的 live 證據**，但結束代碼仍為 0 → 淘汰或超過匯出上限時結束代碼 `5`。
- M1：頻道讀到一半失敗時保留實際讀取筆數；Security／System／Application 無法讀取、任何頻道或離線檔有無法解碼的記錄 → 不完整（結束代碼 `5`、紅燈）。
- M2：頻道不存在也記錄（核心頻道為錯誤，選用頻道標 not installed）；空的頻道清單不再是綠燈。
- M3：Collection Trust 對這些欄位改為 fail-closed：缺少、型別錯誤、非物件項目一律視為 Unknown／不完整；Agent 產生的 manifest 缺 `indexEvictedEvents` 為 Unknown。
- M4／M5：新增 `TextSanitizer`（控制字元與雙向文字字元），用於 Agent 主控台輸出、`CollectionWarnings` 與 Collection Trust 顯示的所有值。
- M6：`CollectionWarnings` 上限 500 則、每則 500 字；Collection Trust 新增「Collection warnings」黃燈；匯出後的警告也會印出。
- L2：`--offline-timeout` 限 0–4,000,000。L3：取不到頻道總筆數時以是否套用視窗判斷截斷。L4：UI 載入離線檔顯示逐檔結果，並寫入匯出的 `offlineSources` 與 `indexEvictedEvents`。L5：腳本訊息與狀態欄位改為 `evidenceIncomplete`／`done_evidence_incomplete`。
- L1（已修正）：`StopProvidersAsync(providers, stopTimeout)` 每個 provider 最多等 60 秒，停止在自己的 task 上執行（同步卡住也不影響）；逾時者列入 `ProviderStopResult.TimedOut`。Agent 以 `ProviderEventGate` 轉送每個 provider 的事件，停止步驟後關閉，被放棄的執行緒之後產生的事件不會進入 index；結束代碼 `5`、manifest `providersAbandoned`、Collection Trust「Provider shutdown」。被放棄的讀取執行緒與檔案 handle 留到程序結束（provider 都在背景 thread-pool 上，不會讓程序無法結束）。UI 關閉時原本使用無上限的停止，已於 2026-12-06 改為每個 provider 最多 15 秒、合計 30 秒（`ProviderSession`，見 §6）。
- **未處理**：L6 採集前檢查與解析之間的時間差（影響無害）。

---

## 13. Agent 遠端部署實機驗證（⏸ 暫停：Agent 凍結，2026-12-24）

**狀態（2026-12-24）**：Agent、中央案件儲存庫和 HTTP intake 伺服器自 2026-12-24 起為**維護模式**：只修錯誤和安全問題，不再增加功能。這一輪實機驗證因此不再是發布新版本的前提；發布時在文件寫明「多主機採集未經實機驗證」。若日後恢復開發 Agent，再照下面的待做清單執行。

**現狀**：Agent 的採集、匯出、發布與 intake 都有自動化測試，但「派送到其他主機 → 以 HTTPS 發布 → 彙整主機收件」整條流程只在單機與實驗環境演練過。操作流程寫在 `docs\多主機採集SOP.md`，實驗環境的建置與還原腳本在 `scripts\lab\`。

**待做**：
- 在 Windows 10、Windows 11 和一個 Server 版本各跑一輪：系統管理員與一般使用者各一次（一般使用者預期結束代碼 `5`）、發布中斷後續傳、intake 上限與封鎖行為。
- 把實測結果（結束代碼、Collection Trust、稽核記錄）回寫到 SOP 的「已知限制」，並修正過程中發現的問題。
- v1.6.0 已發布 intake 強化與工具包，release notes 寫明多主機採集未經實機驗證。

---

## 14. Amcache／MFT 進事件索引的已知缺口（⏸ 刻意未做，2026-12-23）

- **Amcache 刪除機碼**：AmcacheParser 會從 free cell 救回已刪除的機碼（例如更新前舊版程式的紀錄），我們只讀現存機碼；真實樣本上是 2,324 個 SHA1 中的 2 個。要做的話，用 `RegistryHive.RecoverDeleted` 另外產生低信心事件，並且要和重播後的 hive 一起驗證。
- **MFT `$ATTRIBUTE_LIST`**：檔名只存在 extension record 的檔案，`MftParser` 讀不到（也就沒有 `MftEntry`）。在真實樣本上和 MFTECmd 比對沒有差異，但檔案極多的資料夾或高度碎片化的檔案可能遇到。
- **即時 Amcache 多一次 VSS**：`AmcacheProvider` 與 `OfflineHiveRegistryProvider` 各自建立 VSS snapshot，每次即時採集會多花幾秒。之後可以改成兩者共用同一個 snapshot context。
- **live 讀取的 `$MFT` 本身碎片化**：如果 `$MFT` 自己的 run list 有一部分記在 `$ATTRIBUTE_LIST` 裡，`OpenMftStream` 只會讀到 record 0 列出的部分。目前會發警告，並標示缺少的位元組數，但不會補讀。
- **UI 沒有取消鈕**：MFT 掃描已經可以用 token 中止，Agent 也受 `--offline-timeout` 限制，但 UI 的 File ▸ Load／Scan Live MFT 還沒有取消鈕，掃描期間只能等它跑完。
- **其他磁碟的暫存區**：Desktop／Downloads 被重新導向到別的磁碟時，必須另外指定該磁碟（`--mft=D:`）；目前不會自動依使用者 shell folder 設定找出來。
- **安裝程式雜訊沒有排除**：2026-12-23 在開發機上 live 掃描，34,151 筆裡有 96% 來自 33 個相同的 Visual Studio Installer 解壓資料夾。這類複本都是最新的檔案，量大時會吃掉 50,000 的上限，把較舊的檔案擠出去。可以考慮：同一組檔案重複出現在多個隨機資料夾時只保留一份並計數，或者對有簽章的已知安裝程式資料夾降低優先度。比較好的做法是讓「新落地執行檔」hunt 用下載與執行紀錄交叉比對，不在掃描層硬排除，以免攻擊者把檔案藏進看起來像安裝程式的資料夾。

---

## 已完成項目（保留紀錄）

- **ShellExecute／`Process.Start` hardening**：`WinDFIR.UI.Services.ShellLaunchHelper` 為唯一入口 — Settings 說明連結走 `TryOpenRegistryHelpLink`（僅應用程式目錄內既有檔案或 `http`／`https`），Process 檢視「開啟目錄」走 `TryRevealPathInExplorer`（僅已存在的本機檔案或資料夾）；失敗時 `Debug.WriteLine` + `MessageBox`。新增呼叫處請改走此 helper。
- **Registry Live 收斂**：見 §1。
- **匯出格式版本治理**：SQLite 唯讀開啟並拒絕較新 `schema_version`；snapshot `snapshotFormat` 由 `SnapshotFormat` 強制檢查，見 §7。
- **Security review（2026-12-05，範圍 `4fa4a23..ae382f5`）後續修正**：
  1. `snapshotFormat` 只接受 ASCII 數字（`\d` 會匹配阿拉伯數字等 Unicode 數字並讓 `int.Parse` 丟例外）；格式檢查與 trust report 統一經 `SnapshotBundleLocator.ReadManifestText` 讀取 manifest（原本 UTF-16 manifest 只有其中一邊讀得懂）；UI 先完成 trust 評估再寫入狀態。
  2. SQLite 讀取改由 `SqliteExportSource` 負責：連線不進 pool（不再長期鎖住證據檔）；WAL 模式或旁邊有 `-wal` 的資料庫改從私有暫存複本讀取，不會在證據旁建立 `-shm`／`-wal`。
  3. 新增 `SnapshotBundleLocator`，importer／verifier／trust 共用同一個 bundle 解析規則，UI 只解析一次並傳給三者。
  4. Open from SQLite 改為單一連線讀取全部（原本依回傳筆數推進 offset，遇到壞列會重複或漏讀）；`LoadEventsPage` 文件註明 offset 以儲存列計算。
  5. 錯誤訊息中的不可信值截斷至 40 字元；拒絕含 generated column、缺必要欄位或 virtual table 的 `events`；單一字串／blob 上限 16 MB；NULL 與非文字列略過而非中斷載入。
  - 已知但未變更：case repository 發布（`BundleLayout.ResolveBundleDirectory`）在父資料夾有多個 bundle 時選**最新**，開啟流程選**最舊**；UI 現在把已解析的 bundle 目錄傳給發布對話框，兩者在 UI 中一致，但直接對父資料夾呼叫時規則仍不同。
- **Sigma 規則偵測（2026-12-05）**：新功能放在 Core（`Detection/Sigma`）與 `MainWindow.Sigma.cs` partial，**未**加進 `MainWindow.xaml.cs` 主體（§6 方針）。上線前 security review 發現並修正：YAML／條件深度造成無法攔截的 stack overflow、`N of` 模式 regex 卡死、萬用字元 regex 逾時未回報、事件 payload 可覆寫系統欄位、自訂規則靜默取代內建規則、主控台輸出注入；皆有對應測試。已知未變更：已開啟 Snapshot 中既有的 Detection 事件會被信任用於去重。
- **EventLogProvider 既有缺陷（2026-12-05）**：XML 查詢未帶事件 namespace，具名欄位從未抽出、`ProcessId` 連結從未生效；離線記錄的 provider 未安裝時 `LevelDisplayName` 丟例外，記錄整筆被略過。
- **`KeyGenerator` 舊 API 測試**：已降級為相容性測試，並補上主路徑與 Registry 回歸測試。

---

**文件更新**：2026-12-24（§13 暫停：Agent 凍結為維護模式；文件改為反映 `main`）；2026-12-23（新增 §14 Amcache／MFT 進索引的已知缺口）；2026-12-23（新增 §13 遠端部署實機驗證；§7 建議 4 由已移除的 `待修復問題記錄.md` 移入）；2026-12-06（§6 第一階段：移除多餘空行、依功能拆成 partial 檔、合併四個離線載入處理）；2026-12-05（§12 security review 後續修正）；2026-12-05（§12 已修正：live 讀最新記錄、涵蓋範圍與完成狀態、Agent 等待）；2026-12-05（§11 補強：逐檔結果、採集前檢查、離線 evtx 20,000 筆截斷；新增 §12 live 讀取最舊記錄）；2026-12-05（§11 已修正）；2026-12-05（Sigma 偵測與 EventLogProvider 修正列入已完成；新增 §11 Agent 離線 evtx 截斷）；2026-12-05（已完成項目：security review 後續修正）；2026-12-05（§7 snapshot `snapshotFormat` 強制檢查並更正先前「無格式版本」的誤記；移除已完成的優先 2 並重新編號）；2026-12-05（§7 SQLite 唯讀開啟與較新版本拒絕已修正）；2026-12-05（對齊 v1.3.1：重排中長期排程；新增 §6 MainWindow 過大、§7 匯出格式版本治理、§8 intake hardening、§9 ESE page size、§10 Obsolete API；§3 補 SQLite 匯出現況；更新 ARCHITECTURE 章節參照）；2026-03-20（寫入 Registry Live 正式決策；§3 Index 決策框架；`ShellLaunchHelper`；`RegistryLivePolicy`）；2026-03-19（專案狀態同步）；2026-03-05（§1 Live 非鑑識標示；§2 ViewRegistryService 抽出；§3 Session 還原；§4 Docking 預留；§5 P/Invoke 註解）
