# MyLink 個人 Cloudflare 部署可行性評估

本文只適用管理模式。v0.2.27 新增的[ID 連線](windows-client.md#id-連線)另行使用共用的九位數 ID 中心。

**這是個人版原始評估。** 一位使用者自行開立一個 Cloudflare 帳號，在裡面部署一套 MyLink。使用者的家中、學校與筆電都指向這套服務。MyLink 開發者提供安裝程式與版本更新，日常連線不依賴開發者維運的共用伺服器。M1.1 已完成本機部署精靈與單一管理者啟用流程，實際操作以[部署指南](personal-setup.md)為準。

## 歸屬與分工

| 項目 | 執行位置 | 界線 |
|---|---|---|
| 安裝、畫面擷取、編解碼、鍵鼠操作 | 各台電腦上的 Client | v0.2.26 支援 Windows 主螢幕、鍵鼠與被控端輸入法，另可點選本機選字欄 |
| 登入、裝置註冊、配對與連線協調 | 使用者的 Worker | 服務網址只負責定位，權限由登入與配對決定 |
| 裝置資料、工作階段與即時狀態 | 同一帳號的 SQLite 型 Durable Object 與 WebSocket | 一人一份清單。M1 允許建立多份，個人版建議首次建立後即關閉註冊 |
| 畫面、選用的系統聲音與控制資料 | v0.2.26 優先在同一子網或可互通的私有 IPv4 子網間加密直連，無法直連時由個人 Worker 中繼 | 個人服務負責身分、授權和連線存續檢查，直連期間也須保持上線 |

## 初次部署與安裝

1. 使用者自行註冊 Cloudflare。在自己的電腦上透過瀏覽器完成官方部署工具授權，看到目標帳號與資源名稱後再同意部署。只有部署或更新時需要雲端管理權限。程式不替別人註冊帳號，日常 Client 不要求 Cloudflare 密碼或管理用 API Token。
2. 部署工具建置前端，部署 Worker、靜態檔案及 SQLite 型 Durable Object，設定隨機的首次啟用密鑰，回傳完整 HTTPS 服務網址。例為 `https://mylink.<個人子網域>.workers.dev`。有公開 GitHub 或 GitLab 範本時，可另提供 [Deploy to Cloudflare](https://developers.cloudflare.com/workers/platform/deploy-buttons/) 按鈕。此專案的限流設定與首次啟用流程仍須實測。
3. 第一台 Client 填服務網址，先測試相容性，核對部署完成時顯示的服務識別資訊，再使用一次性啟用憑證建立管理者。建議在同一筆資料庫交易中完成初始化並鎖定後續註冊。現有 M1 可由管理者建立帳號後移除 `REGISTRATION_KEY`。
4. 第二台 Client 填同一網址和五分鐘配對碼，或匯入包含兩者及服務識別資訊的短效邀請。使用者確認服務名稱與裝置後才綁定。不同帳號的服務互不搜尋。
5. 更換服務網址時，先中斷舊連線。新服務要重新配對，不把舊 Cookie、金鑰或憑證帶過去。保留舊設定直至使用者確認切換成功。若只是更新原服務，應保留原 Durable Object 綁定，驗證資料遷移及版本相容性。

## 現有 M1 需要調整的部分

| 位置 | 現況 | 個人版建議 |
|---|---|---|
| `src/client.ts` | 依照網頁所在的網址連到 API 和 WebSocket | 網頁版直接開使用者自己的服務網址。原生版把同一個已驗證的 HTTPS 網址作為 API 和 WSS 的來源 |
| `worker/index.ts` | 同源 Cookie、來源檢查與可重複註冊的服務密鑰 | 保留網頁保護。另設供原生裝置使用的配對和可撤銷登入流程。啟用完成後只允許配對 |
| `wrangler.jsonc` | 單一試點 Worker 與 Registry | 發布版本化的部署套件，不帶開發者帳號或憑證。確認部署目標，防止覆蓋同名應用 |
| 版本檢查 | 現有 `/api/config` 提供登入與註冊狀態 | 新增只讀服務資訊，包含產品名稱、協定版本、部署識別碼和功能。相容性檢查不能單獨證明服務可信 |

原生 Client 的畫面與敏感操作應由本機安裝包提供。不可讓任意服務網址的網頁直接取得系統鍵鼠或畫面擷取能力。只允許 HTTPS，拒絕內嵌帳密、可疑重新導向及非預期目的地。開發環境的本機測試另行處理。

## M2 的決策與例外

雙方須使用同一使用者後端發出的短效 TURN 憑證，並限定只走中繼，才能符合所有資料都由該帳號服務負責的要求。禁止回退至開發者的共用中繼。TURN 長期金鑰放在 [Worker Secrets](https://developers.cloudflare.com/workers/configuration/secrets/)，授權連線時才產生[短期憑證](https://developers.cloudflare.com/realtime/turn/generate-credentials/)。在雲端未啟用 TURN 時，仍可使用 M1 的清單。

若將來要讓甲協助乙，建議由乙在自己的服務中發出一次性邀請。甲只取得該次協助的權限，乙的服務提供雙方的中繼憑證。乙須先知道自己的帳號將負擔用量。若堅持每人只接自己部署的服務，第一版就不支援這種跨帳號連線。

Cloudflare 的 [Realtime 計價](https://developers.cloudflare.com/realtime/sfu/platform/pricing/)對 TURN 與 SFU 共同計算每月前 1,000 GB 免費出口流量，超額每 GB 0.05 美元。免費額度不等於超額自動斷線。上線前要核對各帳號開通條件、用量警示及可用的停用機制。[服務專用條款](https://www.cloudflare.com/service-specific-terms-developer-platform/)對 Realtime 的描述著重視訊通話，正式推出遠端桌面前需確認使用情境適用。每人獨立使用自己的資源，不將多個帳號集中輪用來規避[服務配額](https://www.cloudflare.com/terms/)。

## 驗證結果與待驗收項目

本機測試以兩個獨立的 Wrangler 行程、資料目錄及註冊密鑰模擬甲、乙。甲的註冊密鑰、管理者登入金鑰、工作階段 Cookie 與配對碼均遭乙拒絕。甲的配對碼仍可在甲使用，加入後甲有兩台裝置，乙仍只有一台。

在專案根目錄執行下列命令可重跑測試。測試使用本機 8795、8796 連接埠，不會上傳程式。

```powershell
npm run build
npx playwright test --config playwright.isolation.config.ts
```

尚待驗收的項目包含兩個真實 Cloudflare 帳號的獨立部署、校園與家中跨網路測試、首次啟用競爭、版本更新、撤銷與還原。M2 還須驗證兩端實際走中繼、用量只出現在預期帳號，以及中繼不可用時停止連線。校務設備另需確認是否允許個人持有的外部服務以及帳號移交方式。
