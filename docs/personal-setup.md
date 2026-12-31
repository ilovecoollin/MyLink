# MyLink Personal 部署指南

若只要用九位數 ID 請同事幫忙，請直接開啟[ID 連線](windows-client.md#id-連線)。以下步驟供需要管理自己裝置的使用者建立個人服務。

在一台自己管理的 Windows 電腦上完成設定後，其他電腦只需使用相同的服務網址。每位使用者只為自己部署一次。可選擇[Windows 版](windows-client.md)或網頁版來註冊、配對和查看上線狀態。

## 1. 啟動

1. 在自己管理的電腦執行 `MyLink-Setup-0.2.47-win-x64.exe`，按「安裝」，完成後開啟 MyLink。
2. 按「管理模式」，再按「尚未部署」。MyLink 會在本機解壓精靈並在預設瀏覽器開啟。日後可從個人網址頁的「開啟 Cloudflare 部署精靈」或裝置清單側欄的「Cloudflare 部署精靈」再次開啟。
3. 保持 MyLink 開啟直到部署完成。精靈使用本機的臨時網址，請勿轉傳。安裝本身不會登入、部署或變更既有的 Cloudflare 專案。

![部署精靈首頁](personal-setup.png)

選「只做本機演練」可在不登入及不上傳的情況下檢查內建網站和執行 Wrangler 模擬部署。演練無法確認遠端帳號權限、網域、網路及帳單。

## 2. 連結 Cloudflare

1. 選「登入 Cloudflare」並在官方頁面授權。沒有帳號時先由本人[免費註冊](https://dash.cloudflare.com/sign-up)。精靈不會替你開帳號或選購服務。
   若關閉授權分頁或中途返回，請按「取消登入」再重新登入，也可直接按右上角「關閉精靈」。等待超過 2 分鐘會自動停止。取消只會停止這次等待，既有登入會保留。
2. 授權範圍包含查看使用者與帳號及管理 Workers 腳本。Wrangler 另使用離線授權維持登入。精靈使用獨立的 Wrangler 設定，Windows 位置在 `%LOCALAPPDATA%\MyLink\Personal`，不會沿用一般命令列的登入。下次可選「使用 MyLink 已儲存的登入」。
3. 選擇帳號，按「讀取帳號子網域」。已建立的 workers.dev 子網域會沿用。若沒有，請填入想使用的新子網域，確認部署後才會向 Cloudflare 申請。這是帳號層級的設定，會影響同帳號之後建立的服務。
4. 輸入 Worker 名稱，預設為 `mylink-personal`。精靈會顯示完整網址，如 `https://mylink-personal.teacher-example.workers.dev`。新建時遇到同名 Worker 會停止。原服務要升級請改用下方的更新流程。

5. 要使用 Email 登入，請在 Cloudflare 的「運算 → 電子郵件服務 → Email Routing → Destination Addresses」新增部署時登入的 Email，點信中連結完成驗證。已驗證者可略過。免費方案僅能寄給[已驗證的收件地址](https://developers.cloudflare.com/email-service/configuration/destination-addresses/)，可從 [workers.dev 子網域寄送](https://developers.cloudflare.com/email-service/get-started/send-emails/)。

## 更新已啟用的舊版服務

1. 從 Windows 版開啟「Cloudflare 部署精靈」，登入原 Cloudflare 帳號並讀取子網域。輸入原 Worker 名稱，選「檢查既有服務更新」。
2. 對照原服務網址及部署者信箱。精靈會從帳號的 [Worker 設定](https://developers.cloudflare.com/api/workers/legacy/scripts/script-and-version-settings/methods/get/)核對變數、Registry 資料庫綁定及原網站回報。未啟用、缺少可核對的資料庫識別碼、有其他自訂綁定或識別碼不符時會停止。請勿為了解除錯誤刪除舊服務。
3. 確認後才勾選並按「確認更新」。這會替換既有網站和 Worker 程式。精靈會在上傳前再次核對服務與資料庫，使用 Wrangler 的 [`--keep-vars`](https://developers.cloudflare.com/workers/wrangler/commands/workers/#deploy) 沿用原變數，不發新啟用碼。更新期間不要在其他地方同時部署。
4. 驗證成功後重新開啟網站，確認原裝置清單和「同事協作」入口。若 Windows 版仍為舊版，請更新為 v0.1.7 或以後的版本，讓所有在線電腦都能接收兩種改名通知。更新軟體和更新個人雲端是分開的操作。

## 3. 確認部署及啟用

確認帳號與網址，將一次性啟用碼存進密碼管理器。確認後才會上傳登入頁、Worker 及靜態檔案，並建立 Durable Object 的 SQLite 儲存空間。精靈只把隨機啟用碼的 SHA-256 驗證值放入 Worker 設定，不將明文啟用碼寫入專案、網址或命令列。網站可由網際網路存取，裝置清單需經授權。

精靈會檢查 HTTPS 網站、服務識別碼、協定版本與資料庫查詢。確認成功後，記下服務網址。回到 Windows 版，空白的網址欄會自動填入服務網址。若欄位已有其他內容，請手動確認或貼上正確網址。按「檢查網址」核對完整網址，選「首次啟用」，或按精靈的「開啟我的 MyLink」進入網頁版。使用啟用碼建立唯一的管理者帳號。請立即保存畫面提供的另一組管理者登入金鑰。啟用碼在首次註冊後即失效，無法再拿來登入。遺失啟用碼或管理者金鑰時，這一版沒有自動復原機制。

看到「即時同步」後，在第二台電腦開啟相同服務網址，選「Email 登入」。部署精靈以 Wrangler 回報的登入信箱和服務識別碼建立雜湊值，服務只接受符合此值的信箱。按「寄送登入連結」，在十分鐘內開信核對裝置並按「確認登入」。新電腦會自動登入。請勿轉寄登入連結或備用配對碼。校內同事請改用[同事協作邀請](teacher-collaboration.md)。

## 4. 故障排除

| 畫面狀態 | 處理方式 |
|---|---|
| 無法收到登入信 | 檢查部署時登入的信箱、Cloudflare 收件地址驗證與垃圾郵件匣。每分鐘最多一封，每小時最多八封。可使用管理者的「備用配對碼」 |
| 授權未完成 | 確認在同一台電腦的瀏覽器完成登入，授權後回到精靈。若是公司或學校管理的帳號，需有 Workers 管理權限 |
| 子網域不可用 | 若尚未有子網域，改用其他名稱，或先在 Cloudflare 控制台完成 workers.dev 設定 |
| 已有同名 Worker | 不要刪除舊服務。檢查是否選錯帳號或已經部署過。確定要另建時才換名稱 |
| 尚未確認服務狀態 | 保留本次網址與啟用碼，稍候按「重新驗證服務」。重驗只讀取網站，不重複上傳。若仍失敗，先到控制台核對 Workers、子網域與部署狀態 |
| 網站可開啟但無法即時同步 | 確認兩台電腦使用相同網址，並與管理員確認該服務的 HTTPS 和 WSS 連線可用 |
| 找不到本機精靈 | 關閉 MyLink 或閒置 30 分鐘後，請從 MyLink 重新開啟精靈。若使用免安裝單檔版，請關閉程式後執行完整安裝檔。既有雲端服務會保留 |

精靈不做破壞性回復。若部署中途中斷，已成功建立的子網域或 Worker 可能保留。請勿將個人服務的啟用碼、登入金鑰、OAuth 權杖貼進錯誤報告。關閉精靈只會結束本機程序，保留 MyLink 專用的 Cloudflare 授權。

## 5. 開發與驗收

- 原始碼版可使用含 npm 的 [Node.js 24](https://nodejs.org/en/download)，在完整專案目錄雙擊 `Setup-MyLink.cmd`，保留命令視窗至操作完成。
- `npm run setup` 啟動精靈。`npm run deploy` 也指向有確認步驟的個人版精靈。舊的 `deploy:legacy` 僅保留給早期 M1 測試專案，不用於更新 Personal。
- `npm run check` 驗證 M1、精靈、個人版首次註冊競爭與部署演練。精靈測試以模擬 Cloudflare 回應驗證外部寫入流程，使用實際 Wrangler 執行 dry run。部署精靈前端和要上傳的 MyLink 網站分開建置。
- 要驗收實際雲端服務，應由帳號持有人完成授權及部署，核對首頁顯示 Personal，使用非敏感裝置名稱，再從第二個核准網路測試配對、離線和撤銷。
- 本版不啟用 TURN、R2 或其他加購服務。計費仍依帳號方案和實際用量而定，參閱 [Workers 計價](https://developers.cloudflare.com/workers/platform/pricing/)、[Durable Objects 計價](https://developers.cloudflare.com/durable-objects/platform/pricing/)及 [workers.dev 適用範圍](https://developers.cloudflare.com/workers/configuration/routing/workers-dev/)。
