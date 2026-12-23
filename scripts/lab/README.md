# 多主機驗證工具包（lab）

在實驗環境驗證「受查主機 → HTTPS intake → 案件 repository」整條流程用的兩支腳本。
只供實驗環境：它們會建立自簽憑證、把憑證匯入受查主機的「受信任的根憑證」、修改 hosts 檔。
正式部署請改用內部 CA 憑證與 DNS，intake 參數與安全檢查見
[CaseRepositoryIntake說明.md](../../docs/CaseRepositoryIntake說明.md)。

| 腳本 | 在哪裡執行 | 做什麼 |
|------|------------|--------|
| `Setup-Intake.ps1` | 收件伺服器（系統管理員） | 建立／沿用自簽憑證、netsh 綁定 HTTPS 埠、開防火牆、產生 token、把 `intake.cer` 與 `token.txt` 放進 `target\`，然後啟動 `HostWitness.Agent.exe intake` |
| `Setup-Target.ps1` | 每台受查主機（系統管理員） | 信任 intake 憑證、寫 hosts、以 token 探測 intake、採集並發布 bundle，把結果寫到 `results\<電腦名>-<時間>.txt` |

兩支腳本都支援 `-Uninstall`，可以還原自己做過的設定。

## 組出工具包

腳本預期 `HostWitness.Agent.exe` 與腳本放在同一個資料夾，而且 `server\` 與 `target\` 是兄弟資料夾
（`Setup-Intake.ps1` 會寫入 `..\target\`）。`publish.cmd` 每次都會清空 `Release\`，
所以工具包請組在 `Release\` 以外，或是每次發佈後重新組一次。

```
LabKit\
  server\    HostWitness.Agent.exe、Setup-Intake.ps1
  target\    HostWitness.Agent.exe、Setup-Target.ps1   （intake.cer、token.txt 由 Setup-Intake.ps1 放入）
  analysis\  HostWitness.exe（選用：開啟收到的 bundle 檢查）
```

受查主機通常沒有安裝 .NET，所以請把 Agent 發佈成自帶執行環境的單一檔案：

```powershell
dotnet publish WinDFIR.Agent\WinDFIR.Agent.csproj -c Release -r win-x64 --self-contained `
  -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:DebugType=none -o <輸出資料夾>
```

`analysis\HostWitness.exe` 用 `publish.cmd` 產生（輸出在 `Release\HostWitness.exe`）。

## 執行步驟

1. **伺服器**：把整個工具包複製過去（例如 `C:\LabKit`），以系統管理員執行：
   ```powershell
   cd C:\LabKit\server
   powershell -ExecutionPolicy Bypass -File .\Setup-Intake.ps1
   ```
   畫面會印出給受查主機用的指令（含伺服器 IP）。這個視窗要保持開著，intake 在裡面執行，Ctrl+C 停止。
   預設值：DNS 名稱 `intake.lab.local`、埠 8443、repository `C:\HostWitnessLab\repo`。
2. **受查主機**：步驟 1 跑完後，把伺服器上的 `target\` 資料夾複製過去，以系統管理員執行：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Setup-Target.ps1 -ServerIp <伺服器IP>
   ```
   之後再採集可加 `-CollectOnly`，跳過憑證與 hosts 設定；也可以用 `-Seconds 300` 拉長採集時間，
   或用 `-AgentArgs "--evtx=<路徑>"` 加大採集量。用一般使用者執行 `-CollectOnly` 時，預期結束代碼是 5。
3. **檢查**：在伺服器用 HostWitness.exe → File → Open Snapshot，開啟
   `C:\HostWitnessLab\repo\<主機名>\<採集ID>\timeline.json` 看 Collection Trust。
   稽核記錄在 `C:\HostWitnessLab\repo\.intake\audit\intake-audit.jsonl`。

## 結束代碼（Setup-Target.ps1 沿用 Agent 的結束代碼）

| 代碼 | 意義 |
|------|------|
| 0 | 成功：採集、匯出、發布 |
| 1 | 匯出或一般錯誤 |
| 2 | 有 provider 無法停止，未匯出 |
| 3 | 已匯出，但發布到 intake 失敗 |
| 5 | 已發布，但證據不完整（非系統管理員執行時一定是 5） |

## 測完後還原

- 受查主機：`.\Setup-Target.ps1 -Uninstall`，移除 hosts 設定與信任的憑證。
- 伺服器：`.\Setup-Intake.ps1 -Uninstall`，移除憑證綁定、防火牆規則與憑證。
- 收到的 bundle、token 與採集輸出都會保留，需要時請手動刪除 `C:\HostWitnessLab`。
  `token.txt` 等同密碼，測完請刪除。
