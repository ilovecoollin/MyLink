# MyLink Personal ｜ Email 登入與遠端桌面

**v0.2.0 雙向遠端桌面**　兩台 Windows 電腦使用相同個人服務並以同一個 Email 驗證登入後，雙擊另一台電腦的圖示即可操作主螢幕。兩端都能主動連線，連線時不會再次詢問。請只在自己的電腦啟用。[啟用條件與測試步驟](docs/windows-client.md#雙向遠端桌面)

## 已發佈的版本

**[下載 Windows x64 安裝程式 v0.2.0](https://github.com/ilovecoollin/MyLink/releases/download/v0.2.0/MyLink-Setup-0.2.0-win-x64.exe)** · [版本說明與 SHA-256 校驗值](https://github.com/ilovecoollin/MyLink/releases/tag/v0.2.0)

第一次使用請執行 `MyLink-Setup-0.2.0-win-x64.exe`，保留「Cloudflare 部署精靈」。完成安裝時可直接開啟精靈，不必另外安裝 Node.js 或執行批次檔。每位使用者只需部署一次，Windows 版與網頁版共用同一份裝置清單。

若已安裝 v0.1.5 至 v0.1.8，可在每台電腦按「檢查更新」。部署者需先[更新原 Worker](docs/personal-setup.md#更新已啟用的舊版服務)至 v0.2.0，已更新的服務無須重複操作。重開 MyLink 後，在每台電腦按「用 Email 啟用遠端桌面」並到信箱確認登入，無須刪除原裝置。兩次寄信請間隔至少 60 秒。

安裝或升級後，桌面會出現 MyLink Personal 捷徑。最小化後仍會同步，按一下通知區圖示或雙擊桌面捷徑就能回到原視窗。按右上角 × 或在通知區按右鍵選「結束 MyLink」才會離線。

## 在自己的第二台電腦登入

1. 已有個人雲端服務時，請沿用原網址。舊版服務需先由部署者[更新原 Worker 並驗證收件信箱](docs/personal-setup.md)。已更新的服務無須重建。
2. 在第二台電腦安裝 Windows 用戶端，填入相同服務網址，按「檢查網址」。選「Email 登入」，填入本機名稱和部署者登入 Cloudflare 的 Email。
3. 按「寄送登入連結」。在手機或電腦開啟登入信，核對服務網址與電腦名稱，按「確認登入」。原電腦會自動加入，不用輸入配對碼。請勿轉寄連結。

![Windows 個人裝置清單](docs/windows-devices.png)

綠燈表示在線，黃燈表示雲端下載估速低於 1 Mbps 或逾時，紅燈表示離線。灰燈表示等待同步。裝置狀態只反映個人服務的連線情形。Windows 版啟動時及每 12 小時檢查一次 GitHub 正式版本，也能按「檢查更新」。下載和安裝前會先詢問。

## 邀請一位同事

1. 在 Windows 版選「同事協作」，或從個人網站的裝置清單下方選「建立協作邀請」。
2. 選「只傳檔案」或「請求協助」，填本次稱呼與裝置別名，再私下傳送完整邀請連結。
3. 同事用 Windows 版貼上連結，或直接以瀏覽器開啟。接受後，雙方用校內電話或當面核對用途、別名和六位數字，各自按「核對相符，我同意」。

![Windows 用戶端核對同事協作邀請](docs/windows-collaboration.png)

**同事協作只建立一次性邀請與雙方同意紀錄。** 兩種用途都不會開放檔案、畫面、鍵鼠或剪貼簿。邀請由發出者的服務負責，五分鐘內限一位訪客使用。任一方可隨時結束。請勿把私人配對碼或管理者金鑰傳給同事。詳見[同事協作使用指南](docs/teacher-collaboration.md)。

## 準備個人服務

![Windows 用戶端設定個人網址](docs/windows-start.png)

| 你目前的狀態 | 接下來的操作 |
|---|---|
| 還沒有個人服務 | 在第一台電腦安裝完整版本，先選「只做本機演練」。通過後再登入 Cloudflare。[部署與驗收指南](docs/personal-setup.md) |
| 已有網址或只想接受邀請 | 安裝時取消勾選「Cloudflare 部署精靈」，填入網址或按「我收到同事邀請」 |
| 已使用舊版個人服務 | 原裝置管理仍可使用。開啟 Email 登入前先用 [部署精靈更新既有服務](docs/personal-setup.md)，沿用原帳號與網址 |
| 從 GitHub 下載原始碼 | 依 [Windows 使用指南](docs/windows-client.md) 建置完整安裝檔或免安裝版 |
| 已有 Windows x64 單檔版 | 複製 `MyLink.exe` 到另一台自己的電腦，使用 Email 登入，無須安裝開發工具 |

Windows v0.2.0 和網頁版配合新版個人雲端，一台電腦改名時會同時通知其他在線裝置。即使漏收 WebSocket 廣播，也可從另一條 HTTPS 連線取得最新名稱。Windows 版與網頁版支援即時上線、重新命名、私人配對、移除裝置及斷線重連。關閉程式即停止回報。同一台電腦的 Windows 程式和瀏覽器各算一台裝置。下一階段是 M1.4 雙向傳檔。

## 第一次部署

![MyLink Personal 部署精靈](docs/personal-setup.png)

第一次部署請保存網址和一次性啟用碼。驗證成功後，若 Windows 版的網址欄是空的，精靈會自動填入網址。請按「檢查網址」並核對網址，再選「首次啟用」。

## 在 Windows 本機試用網頁版

使用 Node.js 22.19 以上版本，本專案開發環境為 Node.js 24。可雙擊 [Start-MyLink.cmd](Start-MyLink.cmd) 啟動，首次開啟會自動安裝缺少的專案依賴。也可在專案目錄的 PowerShell 執行以下指令。若已安裝依賴，只需執行第二行。

```powershell
npm ci
npm run dev
```

1. 用一般視窗開啟 [MyLink 本機版](http://127.0.0.1:8787/)。填帳號名稱及本機名稱，例如「測試帳號」和「辦公室」，按「建立帳號並註冊本機」。
2. 將只顯示一次的管理者登入金鑰保存在密碼管理器。這組金鑰可登入整個帳號，請勿交給其他使用者。M1 尚無找回或輪替金鑰的功能。
3. 看到「即時同步」後，按「新增裝置」。在同一台電腦的另一個瀏覽器或無痕視窗開啟相同網址，選「配對裝置」，填入配對碼與另一個名稱。例如「家中筆電」。
4. 兩個視窗都應顯示兩台在線。試著重新命名、關閉第二個視窗、重新上線或移除。無痕視窗全部關閉會清除該設定檔的 Cookie，再次配對時會視為新裝置。
5. 在啟動服務的終端機按 Ctrl+C 停止。本機資料存放於 `.wrangler/state`，不會隨部署傳到雲端。

本機服務只綁定 127.0.0.1，方便單機驗證且不需註冊密鑰。其他電腦輸入這個網址會指向它們自己。要讓家中與學校互相看見，需共用已部署的 HTTPS 網址。本機建立的帳號、配對碼和登入金鑰不能用於雲端版。

![兩個測試瀏覽器完成配對後的裝置清單](docs/devices.png)

## 使用自己的 Cloudflare

1. 在個人管理的電腦啟動部署精靈，也可在安裝依賴後執行 `npm run setup`。選「只做本機演練」可先檢查建置流程，不上傳資料。
2. 按「登入 Cloudflare」，完成官方授權，選擇帳號並讀取子網域。精靈會檢查是否有同名 Worker。
3. 核對網址，保存一次性啟用碼，勾選確認後再部署。部署會上傳網站、Worker 並提供可從網際網路開啟的登入頁。精靈不會代為升級付費方案。
4. 在 Windows 版選「首次啟用」，或按精靈的「開啟我的 MyLink」進入網頁版。用啟用碼建立唯一的個人帳號，保存另一組管理者登入金鑰。註冊入口會自動關閉。
5. 在其他電腦開啟同一個 HTTPS 網址，選「Email 登入」並到信箱確認。第二台不需重新部署、安裝 Node.js 或登入 Cloudflare。使用校內設備前請確認服務及資料範圍符合校方規定。

## 登入與授權

| 憑證 | 用途 | 有效期 |
|---|---|---|
| 個人版一次性啟用碼 | 建立此服務的第一個帳號，僅初次啟用使用 | 直到首次成功註冊，自動作廢 |
| 管理者登入金鑰 | 恢復管理者身分，用於建立配對碼及移除裝置 | 長期有效，只在建立帳號時顯示 |
| Email 登入連結 | 核准發出請求的那台電腦加入清單。新裝置沒有管理權 | 10 分鐘內限確認一次 |
| 備用配對碼 | 將另一台裝置加入相同清單，沒有管理權 | 5 分鐘內限用一次，重發會使舊碼失效 |
| 同事協作連結 | 單次協作核對，僅傳給預期的同事 | 從建立起最多五分鐘，接受後原連結即作廢 |
| 登入工作階段 | 網頁版使用 HttpOnly Cookie，Windows 版由目前使用者的 DPAPI 保護本機設定 | 最長 7 天，登出或移除後失效 |

配對後可看見同一清單內全部裝置名稱和上線狀態。移除持有登入金鑰的管理者裝置只能終止其工作階段，無法作廢已知的管理者金鑰。

## 技術與預算

- `src/` 為 Vue 3、TypeScript 與 Vite 介面，`worker/index.ts` 為 Cloudflare Worker 及 SQLite 型 Durable Object，`shared/model.ts` 為共用型別。
- 試點使用單一 Durable Object。每次更新只對同帳號廣播。裝置以 WebSocket 上線，Windows 用戶端約每 2 秒、瀏覽器約每 25 秒傳送心跳，由平台自動回應，不逐次寫入 SQLite。每分鐘檢查超過 100 秒未回應的連線。非正常斷線通常要約 100 至 160 秒才會清除，背景分頁可能受瀏覽器節流影響。
- 兩台瀏覽器整天在線約有 6,912 則傳入心跳。按 20 比 1 折算，約 346 個 Durable Objects 請求單位，另有最多約 1,440 次例行檢查及實際的登入、註冊、重連等操作。這是估算，尚未進行全校壓力測試。免費額度按帳號合計，超限可能暫停服務。
- [Workers 方案](https://developers.cloudflare.com/workers/platform/pricing/)及 [Durable Objects 方案](https://developers.cloudflare.com/durable-objects/platform/pricing/)各含每日 100,000 個請求的免費額度。另有 CPU、運行時間及儲存讀寫限制。v0.2.0 的桌面資料會經過個人 Worker 及 Durable Object，請留意流量和請求額度。未來 M2 可另評估 [Cloudflare Realtime 計價](https://developers.cloudflare.com/realtime/sfu/platform/pricing/)。
- 此版沒有多因素驗證、機構單一登入、密鑰復原或完整稽核。僅有配對碼無法使用遠端桌面。在學校使用前請確認服務商的資料保存、位置和資安規範。

## 驗證

在 Windows 執行 `npm run email:check`，以隔離的本機測試信箱驗證網頁和 Windows 登入、拒絕、撤銷、一次性使用和錯誤地址。測試不寄送外部郵件。

`npm run collab:check` 使用兩個本機 Personal Worker、兩個瀏覽器環境和 SQLite 測試邀請。涵蓋一次性搶用、同意流程、取消、斷線、固定期限及訪客不傳登入 Cookie。需使用 8799 和 8800 連接埠。

在 Windows 上執行 `npm ci`，再分別執行 `npm run check`、`npm run windows:check` 和 `npx playwright test --config playwright.isolation.config.ts`。Windows 整合測試需要 .NET 10 SDK、Edge 與本機連接埠 8797、8798，涵蓋原生 UI、服務切換、識別碼變更、連線恢復與瀏覽器配對。執行 `npm run windows:publish` 可產生並離線檢查 Windows 單檔版。

發行前另執行 `npm run installer:build` 與 `npm run installer:check`。安裝測試會在獨立暫存目錄驗證只裝用戶端、加裝部署精靈、離線演練、關閉精靈及解除安裝。

`npm run check` 依序執行型別檢查、建置、Playwright 測試、部署精靈測試及 Wrangler 部署演練。測試使用本機 8791、8794 及隔離的測試資料。Windows 預設用 Edge，也可在 PowerShell 設 `$env:MYLINK_BROWSER = "chrome"`。測試會重建 `dist`，若同時開著本機版，開發伺服器可能重新載入。

測試涵蓋雙裝置同步、離線和重新登入、配對碼競爭與失效、跨帳號隔離、格式和來源檢查、移除裝置、同一使用者多分頁及 WebSocket 中斷後重連。這些本機測試無法替代實際校園與家中網路的雙端驗收。
