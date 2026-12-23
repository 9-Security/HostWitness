# Case Repository 與證據彙整 (Intake) 部署說明

P5 多機化：把多台受查主機的 snapshot bundle 集中到一個 case repository。共有兩種傳輸，都實作同一個 `IArtifactSink` 契約（完整性把關、冪等、可續傳）：

- **FileSystem sink** — 共享資料夾 / UNC / 掛載 bucket。零基礎設施。
- **HTTP intake** — 受查主機無法觸及共享路徑、但能連到彙整伺服器時使用。

repository 版面：`<repo>/<hostname>/<collectionId>/`。`collectionId` 是每次採集的 GUID（寫在 `manifest.json`），是冪等鍵——重複發佈同一採集為 no-op。

---

## 1. FileSystem repository（最簡單）

Agent 採集後直接發佈到共享路徑：

```
HostWitness.Agent.exe C:\Temp\out 60 --repo=\\fileserver\cases\IR-2026-0616
```

或在桌面 UI：**File → Publish to Case Repository…**，repository target 填共享資料夾路徑。

只要受查主機對該路徑有寫入權限即可。不同主機的 bundle 因 hostname + collectionId 分流，不會互相覆蓋。

---

## 2. HTTP intake 伺服器

在彙整主機上以 Agent 的 `intake` 子命令執行（同一支 `HostWitness.Agent.exe`，不需另外寫程式）：

```
:: 1. 產生 token（256-bit 隨機值），存成只有 intake 服務帳號與 IR 人員能讀的檔案
HostWitness.Agent.exe intake --new-token > D:\intake\token.txt

:: 2. 啟動（https 需先完成 §4 的憑證綁定）
HostWitness.Agent.exe intake --repo=D:\cases\IR-2026-0616 --prefix=https://+:8443/ --token-file=D:\intake\token.txt
```

啟動後會列出監聽位址、repository、認證與傳輸方式、各項上限與稽核記錄位置；Ctrl+C 停止。主控台只顯示被拒絕的請求與完成的發佈，所有請求都寫進稽核記錄（§6）。

受查主機端（token 用檔案或環境變數傳入，**不要**放在命令列——命令列參數其他使用者可在程序清單看到）：

```
HostWitness.Agent.exe C:\Temp\out 60 --repo=https://intake.example.local:8443/ --repo-token-file=C:\Temp\token.txt
```

或設環境變數 `HOSTWITNESS_INTAKE_TOKEN`（`--repo` 為 http(s) 且未指定 token 時使用）。`--repo-token=<值>` 仍可用，但會出現在程序清單。UI 端：repository target 填 `https://…`，token 填到「Intake token」欄。

**client 不會以明文把 token 送到其他主機**：`--repo=http://…` 指向本機以外的位址又帶了 token 時，發佈直接失敗並說明原因；在可信網路上確定要明文傳送，Agent 加 `--repo-allow-plaintext`，UI 會跳出確認視窗。指向 `127.0.0.1`／`localhost` 不受此限。

### `intake` 參數

| 參數 | 說明 | 預設 |
|---|---|---|
| `--repo=<資料夾>` | case repository 根目錄（必填） | — |
| `--prefix=<URL>` | 監聽位址，例如 `https://+:8443/`（必填） | — |
| `--token-file=<檔案>` | token 檔；或設 `HOSTWITNESS_INTAKE_TOKEN` | — |
| `--new-token` | 印出新的隨機 token 後結束 | — |
| `--no-auth` | 不要求 token（僅限完全隔離的網路） | 關 |
| `--allow-plaintext` | 允許其他主機可連到的 `http://` 位址 | 關 |
| `--audit-log=<檔案>` | 稽核記錄位置 | `<repo>\.intake\audit\intake-audit.jsonl` |
| `--max-file-mb=<n>` | 單檔上限 | 8192（8 GiB） |
| `--max-bundle-gb=<n>` | 單一採集總量上限 | 64 |
| `--max-files=<n>` | 單一採集檔案數上限 | 20000 |
| `--max-open=<n>` | 同時進行中（已上傳未完成）的採集數上限 | 100 |
| `--max-open-per-client=<n>` | 每個來源位址同時進行中的採集數上限 | 25 |
| `--min-rate-kb=<n>` | 上傳最低平均速率（KiB/s，前 5 分鐘不計） | 16 |
| `--min-free-gb=<n>` | 暫存磁碟至少保留的可用空間 | 2 |
| `--staging-days=<n>` | 未完成的採集閒置幾天後清除 | 7 |
| `--rate=<n>` | 每個來源位址每分鐘請求數 | 1200 |
| `--max-concurrent=<n>` | 同時處理的請求數 | 16 |

結束代碼：`0` 正常停止（或 `--new-token`／`--help`），`1` 設定或啟動錯誤。

### 啟動安全檢查（設定不安全時拒絕啟動）

- 未設定 token → 拒絕，除非明確加 `--no-auth`。
- 其他主機可連到的 `http://` 位址 → 拒絕，除非明確加 `--allow-plaintext`。只有監聽 `127.0.0.1` 或 `[::1]` 時不受此限（以上兩項皆同）。
- **`localhost` 不算只限本機**：HTTP.sys 以請求的 Host 標頭比對主機名，而不是看連線從哪張網卡進來；以 `localhost` 監聽時，其他主機只要送 `Host: localhost` 就能連上。因此 `localhost`、`+`、`*`、主機名與一般 IP 都視為可從外部連線。
- token 少於 32 字元或過於重複（不同字元少於 10 個）→ 拒絕（`--new-token` 產生 43 字元的隨機值）。
- 命令列 `--token=` → 拒絕，請改用 `--token-file` 或環境變數。

### 端點（`HttpIntakeContract`）

| 方法 | 路徑 | 用途 |
|---|---|---|
| GET | `bundles/{collectionId}/status` | 是否已完成？哪些檔案已暫存（續傳用） |
| PUT | `bundles/{collectionId}/files?path=<rel>` | 上傳單檔（標頭 `X-Content-Sha256`，必須帶 `Content-Length`） |
| POST | `bundles/{collectionId}/complete` | 完整性把關後 finalize 進 repository |

`collectionId` 必須是 GUID。錯誤回應的 body 為 `{"error": "<原因>"}`，client 會把原因帶進發佈失敗訊息。回應中的 `destinationPath` 是相對於 repository 的路徑（`<hostname>/<collectionId>`），不透露伺服器的絕對路徑。

---

## 3. URL ACL（非系統管理員執行時必要）

`HttpListener` 綁定非 localhost 的 prefix 需要 URL 保留。以系統管理員執行一次：

```
netsh http add urlacl url=https://+:8443/ user="DOMAIN\intakeSvc"
```

（測試用 localhost prefix 在多數環境不需此步；本專案的 socket 測試若遇 `HttpListenerException` 會自動略過。）

---

## 4. TLS（強烈建議：token 是憑證，明文傳輸會外洩）

`HttpListener` 的 https 是把憑證綁到「IP:port」，不在程式碼裡設定。以系統管理員：

```
:: 用憑證的指紋與一個固定 appid（任意 GUID）綁定
netsh http add sslcert ipport=0.0.0.0:8443 certhash=<憑證指紋40字元> appid={00112233-4455-6677-8899-aabbccddeeff}
```

- 憑證可用內部 CA 簽發，或自簽後讓受查主機信任。
- 實驗環境可用 [`scripts/lab/`](../scripts/lab/README.md) 的兩支腳本一次完成自簽憑證、綁定、防火牆、token 與受查主機端的信任設定。
- 綁定完成後，伺服器用 `https://…:8443/` prefix 即可（client 也自動走 TLS）。
- 若在反向代理（nginx／IIS ARR）上終結 TLS、再以 http 轉發到本機的 intake，intake 用 `http://127.0.0.1:…/` 監聽即可，不需 `--allow-plaintext`（不要用 `localhost`，原因見 §2）。

### 認證行為

- 每個請求都檢查 `Authorization: Bearer <token>`，常數時間比對；不符回 `401`。
- 同一來源位址 5 分鐘內失敗 10 次 → 該位址封鎖 15 分鐘（期間即使 token 正確也回 `429`），讓 token 無法線上猜測。
- client 收到 `401` 會回 `Failed`（不是丟例外），訊息提示檢查 token。

---

## 5. 上限與保護

| 保護 | 行為 | 回應 |
|---|---|---|
| 單檔大小 | 先看 `Content-Length`，超過上限不讀 body；讀取時也邊收邊計，超過宣告長度立即停止 | `413` |
| 未宣告長度 | chunked 等沒有 `Content-Length` 的上傳一律拒絕 | `411` |
| 單一採集總量／檔案數 | 以已暫存＋上傳中的量計算；覆寫同一路徑不重複計算 | `413` |
| 進行中的採集數 | 新的 collectionId 超過總上限，或超過該來源位址的上限時拒絕（避免單一 client 佔滿所有名額） | `503` + `Retry-After` |
| 上傳速率 | 前 5 分鐘之後，平均速率低於下限即中止，不寫入暫存（避免以極慢的上傳長期佔住請求名額） | `408` |
| 完成（finalize） | manifest 的 `collectionId` 必須與上傳時的 id 相同（否則可用假 bundle 冒充另一筆採集「已完成」）；複製進 repository 前再檢查一次磁碟保留量；同時最多 2 個 finalize（每次都會重新驗證整個 bundle 的雜湊） | 失敗結果／`503` |
| 磁碟可用空間 | 上傳後會低於保留量時拒絕（UNC repository 無法量測，此項不套用） | `507` |
| 檔案路徑 | 只接受一般相對路徑：拒絕 `..`、絕對路徑、`:`（ADS）、萬用字元、控制字元、裝置名（CON、NUL、COM1…）、結尾為點或空白、過長（240 字元）或過深（16 層） | `400` |
| 雜湊／長度不符 | 收到的內容與宣告的 SHA-256 或長度不符，不寫入暫存 | `400` |
| 速率 | 每個來源位址每分鐘請求數 | `429` + `Retry-After` |
| 同時處理數 | 超過時立即拒絕 | `503` + `Retry-After` |
| 慢速連線 | HTTP.sys 逾時：標頭 30 秒、body 閒置 120 秒（實測：每次收到資料就重新計時，所以大檔慢速上傳不會被切斷）、閒置連線 120 秒 | 連線關閉 |
| 已發布 bundle 的狀態查詢 | 驗證結果依資料夾的檔案數、總大小、最新寫入時間快取，重複查詢不會每次重新計算整個 bundle 的雜湊 | — |
| 未完成的暫存 | 閒置超過 `--staging-days` 的採集每小時清除一次（寫進稽核記錄）；重新啟動時會重新載入既有暫存，上限與續傳照常運作 | — |

client（`HttpArtifactSink`）遇到 `429`／`503` 會依 `Retry-After`（最多 60 秒）重試，最多 5 次；上傳逾時依檔案大小計算（不再受 HttpClient 預設 100 秒限制），重新執行會從中斷處續傳。

**來源位址**是 TCP 連線的對端。放在反向代理後面時，所有 client 都是代理的位址；`X-Forwarded-For` 可被偽造，因此刻意不採信。此時速率與封鎖會作用在整個代理上，請在代理層設定每個 client 的限制。

---

## 6. 稽核記錄

預設 `<repo>\.intake\audit\intake-audit.jsonl`，每個請求一行 JSON：時間（UTC）、來源位址、方法、動作（status／files／complete／expire）、collectionId、檔案路徑、狀態碼、宣告位元組數、拒絕原因或完成結果。

- **不記錄** token 或任何標頭；未通過認證的請求不記錄路徑（`action` 為 `-`）。
- 認證前就被拒絕的請求（速率限制、忙碌）每個來源位址每分鐘只記一筆，並註明期間未記錄的次數，未認證的大量請求無法讓記錄無限成長。
- 記錄所在磁碟的可用空間低於 256 MiB 時暫停寫入並在主控台警告一次，記錄不會把證據所在的磁碟寫滿。
- 控制字元會被跳脫，惡意路徑無法偽造記錄行；過長欄位截斷為 512 字元。
- 檔案達 64 MiB 時改名加上時間戳後另開新檔，**不會刪除**舊檔（屬監管鏈紀錄）。
- 寫入失敗不影響請求，會在主控台顯示 WARNING。

---

## 7. 並發與限制

- 不同 `collectionId`（不同採集）永遠安全並行——GUID 不撞。
- 同一 `collectionId` 在**同一行程內**的重疊發佈，由 process-wide keyed lock 序列化（`KeyedAsyncLock`），不會破壞 `.partial` 暫存或 finalize。
- 一個 repository 只能由**一個** intake 行程負責：上限與暫存的計量在記憶體中，兩個 intake 行程共用同一 repository 時看不到彼此的上傳。
- 持有 token 的 client 可以宣稱任何 hostname（manifest 內容由 client 產生）；token 是整個 intake 共用的，不綁定主機。需要區分主機時，請以 repository 的稽核記錄（來源位址）對照採集紀錄。
- repository 本身沒有總容量上限：已發布的 bundle 不計入任何限額，請監控磁碟空間。
- 封鎖與速率限制以來源位址計算：同一 NAT／代理後方的主機共用額度，其中一台失敗次數過多會讓同一位址的其他主機一起被封鎖 15 分鐘。
- 同一 `collectionId` 由**兩個不同行程**同時寫到共享檔案系統，目前不互鎖（實務上幾乎不會發生，因 collectionId 是每次採集唯一）。若有此需求，需在 finalize 加跨行程鎖檔。
