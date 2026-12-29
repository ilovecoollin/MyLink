# MyLink Personal v0.1.8 Windows 使用指南

## 同事協作

登入後按「同事協作」，可發出或接受邀請。若只想接受同事的邀請，從起始頁按「我收到同事邀請」即可，不需先替自己建立個人服務。請貼上包含 `#mli1=` 的完整連結，核對邀請來源和用途，詳見[協作步驟](teacher-collaboration.md)。

Windows 版讓自己的電腦共用一份裝置清單。只需在其中一台電腦完成[個人 Cloudflare 部署](personal-setup.md)。本階段不開放任何桌面、鍵盤、滑鼠或檔案權限。

## 安裝 MyLink Personal

1. 開啟 `MyLink-Setup-0.1.8-win-x64.exe`，安裝位置為目前使用者的 `%LOCALAPPDATA%\Programs\MyLink Personal`。測試版尚未加上發行者數位簽章，請依機構規定核對來源。
2. **第一台或管理服務的電腦**保留「Cloudflare 部署精靈」。完成時可直接啟動 MyLink 與精靈。請先在瀏覽器選「只做本機演練」，再按照[部署指南](personal-setup.md)操作。完整安裝已包含執行環境。
3. **已有服務網址的電腦**取消勾選「Cloudflare 部署精靈」。啟動後填入個人網址，或按「我收到同事邀請」。

安裝或升級後，可從桌面捷徑或開始功能表開啟 MyLink Personal。要變更安裝項目，先關閉 MyLink 再重跑安裝檔。要移除程式，請在 Windows「已安裝的應用程式」選 MyLink Personal。解除安裝會保留本機配對設定、Cloudflare 授權與雲端服務。若需清除配對，請先在程式登出並清除本機設定。

## 其他取得方式

- **已有 Windows x64 單檔版**。只需複製 `MyLink.exe`。請用自己的 Windows 帳戶開啟，不需系統管理員權限、Node.js、Cloudflare 密碼或 API Token。本次測試版未加上發行者數位簽章，請依機構規定核對來源，保留系統安全檢查。
- **從 GitHub 下載原始碼**。在 Windows x64 建置電腦準備 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)、[Node.js 24](https://nodejs.org/en/download) 和 [NSIS 3](https://nsis.sourceforge.io/Download)。必要時將 `MAKENSIS` 設為 `makensis.exe` 的完整路徑。在專案根目錄依序執行 `npm ci`、`npm run installer:build`、`npm run installer:check`，安裝檔位於 `artifacts`。只需免安裝用戶端時，雙擊 `Build-MyLink-Windows.cmd`，產物為 `artifacts\MyLink-win-x64\MyLink.exe`。
- **只想試用網頁版**。可沿用 `Start-MyLink.cmd` 的本機示範。這個示範沒有個人服務識別碼，無法填進正式 Windows 用戶端。

## 第一次連線

![個人網址設定](windows-start.png)

1. 在兩台自己的電腦開啟相同的 `MyLink.exe`。一次設定一台。
2. 貼上部署精靈給的完整網址，格式為 `https://服務名稱.個人子網域.workers.dev`。服務名稱和子網域使用部署時的英數字及連字號。按「檢查網址」。
3. 確認完整網址是自己建立的服務，勾選「這是我自己的 MyLink 服務網址」。程式會在背景核對服務身分。
4. 依下表選擇登入方式，填本機名稱。避免在名稱中輸入學籍、學生姓名或其他個資。

| 情境 | 選項 | 要填的資料 |
|---|---|---|
| 剛部署，還沒有管理者 | 首次啟用 | 帳號名稱、部署精靈產生的 `mlp_` 啟用碼。成功後立即保存只顯示一次的 `ml1_` 管理者金鑰 |
| 還原自己的管理者登入 | 管理者登入 | 首次啟用時儲存的 `ml1_` 金鑰。只在可信任的個人電腦使用 |
| 加入另一台自己的電腦 | Email 登入 | 自己部署時登入 Cloudflare 的信箱 |
| 無法收信或仍使用舊版服務 | 備用配對 | 管理者按「備用配對碼」或舊版「新增裝置」產生的 16 碼配對碼。限用一次，五分鐘內有效，可連同連字號貼上 |

## 在信箱確認登入

按「寄送登入連結」後讓 MyLink 保持開啟。可在手機上開信，核對個人網址與你剛填的電腦名稱，按「確認登入」。新電腦約數秒後自動加入，不會取得管理者權限。若不是本人提出的要求，請拒絕或忽略，切勿轉寄。連結限用一次，十分鐘後失效。使用中的電腦也能按「取消登入」。若看不到 Email 選項，先[更新雲端服務](personal-setup.md)。

## 狀態與更新

![裝置卡片範例](windows-devices.png)

綠燈為在線。每台支援測速的裝置連線後及每五分鐘下載 64 KiB 估算個人雲端連線速度。低於 1 Mbps 或逾時顯示黃燈。紅燈表示離線，灰燈表示暫時無法確認狀態。這項測量包括網路延遲，不代表兩台電腦間的桌面影像速度。

v0.1.4 及更早版本請先手動安裝新版。從 v0.1.5 起，啟動和每 12 小時檢查 [GitHub 最新正式版](https://github.com/ilovecoollin/MyLink/releases/latest)。右上角可手動檢查。若有新版，按「更新至」並確認後才會下載。程式會比對官方 Release 的檔名、大小及 SHA-256，通過後關閉用戶端並開啟互動式安裝。安裝後請保留原個人網址，無須重新建立服務。

## 日常管理

- 按最小化（－）後，MyLink 會離開工作列並留在通知區，繼續同步。點一下通知區的 MyLink 圖示或雙擊桌面捷徑可還原視窗。若沒看到圖示，請展開時鐘旁的隱藏圖示。
- 按右上角 × 或在通知區圖示按右鍵選「結束 MyLink」會離線。MyLink 不會隨 Windows 開機啟動。網路暫時中斷會自動重試，電腦異常斷線時，對端可能要等一段時間才會看到離線。
- 改名時，在標有「本機」的卡片按「重新命名」，輸入名稱後按「儲存」。這只修改 MyLink 內的顯示名稱。兩端都在「即時同步」且雲端已更新時，目標是在 3 秒內看到新名稱。請將各台 Windows 電腦更新至 v0.1.8。若雲端已是 v0.1.7，無須重新部署。卡片會直接更新名稱，游標停留時，提示框會跟著變更。若正在重連或網路壅塞，可能較久。
- 管理者另可重新產生或取消配對碼，也可移除其他裝置。移除會結束該裝置的登入。已知的管理者金鑰仍能再次登入。
- 登入最長七天。重新開啟程式時會先檢查已記住的服務。登出會撤銷登入並保留本機裝置識別，下次可以重新透過信箱確認。使用共用電腦時請先登出。若複製金鑰，請注意剪貼簿歷程與同步。
- 「更換個人網址」會中斷原本的即時連線。登入新服務前可按「返回設定」再按「返回原服務」。登入新服務且設定儲存成功後，程式才嘗試登出原服務。若原服務無法連線，請從原管理者清單移除舊裝置。
- 「清除此電腦的設定」只清除這台電腦的記錄。它不會撤銷伺服器的登入，也不會刪除雲端資料。若識別碼變更，應先確認原部署狀態再決定是否清除與重新配對。

## 本機資料與通訊

設定存放在 `%LOCALAPPDATA%\MyLink\Client\personal.dat`。內容為網址、服務識別碼、裝置識別與有效的登入工作階段，使用 [Windows DPAPI 的 CurrentUser 範圍](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dataprotectionscope?view=windowsdesktop-10.0)保護。請勿將此檔案複製給別人。Windows 版不在此檔案記錄管理者登入金鑰、啟用碼或配對碼。同一 Windows 帳戶內執行的其他程式仍有機會讀取這份設定。

兩台以上裝置在線時，除了 WebSocket 廣播，程式也會透過 HTTPS 等待改名通知。伺服器收到改名便立即回覆，閒置 25 秒才會結束等待並由程式續接。程式會核對清單版本，忽略遲到的舊名稱。

裝置資料透過核對過的個人服務傳送。軟體更新另會連線至 GitHub，無須提供 MyLink 帳號或裝置資料，未開放入站連接埠。第一次檢查使用不含登入資料的公開查詢。原生版不載入服務提供的網頁程式。HTTP 與 WebSocket 皆禁用自動重新導向，避免自訂 Cookie 隨請求被帶往其他目的地。實作參考 [.NET HTTP 重新導向設定](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.socketshttphandler.allowautoredirect?view=net-10.0)及 [ClientWebSocket.ConnectAsync](https://learn.microsoft.com/en-us/dotnet/api/system.net.websockets.clientwebsocket.connectasync?view=net-10.0)。

## 驗收

在 Windows 原始碼目錄執行 `npm ci` 與 `npm run windows:check`。測試程式使用兩個只在本機執行的 Wrangler 服務、模擬中斷的 WebSocket 和 Edge，並在 `artifacts` 產生本機 UI 預覽。測試涵蓋兩個 Windows 視窗雙向改名、最小化後的同步、還原與結束，以及改名確認逾時或儲存失敗。測試用 HTTP 連線由測試專案注入，正式網址欄位不接受 HTTP 或本機位址。

在有桌面的 Windows 環境中，可先在 PowerShell 設定 `$env:MYLINK_CHECK_DISPLAY = "1"` 再執行 `npm run windows:check`。測試會短暫顯示接收端視窗，比對長短名稱的實際字形，檢查開啟中的提示框和從通知區還原後的畫面。測試只擷取測試視窗內的名稱及提示框，存放於 `artifacts`。

執行 `npm run windows:publish` 時，建置腳本也會呼叫 `MyLink.exe --check-package`，離線載入打包後的 WPF 畫面並檢查初始狀態。這個步驟不會登入個人服務。

真實網路仍需另行驗收。在核准的家中與學校網路各使用一台電腦，核對登入和配對、雙端在線、拔除網路後重連、關閉程式再開啟，以及移除後無法繼續存取。使用校內設備及個人雲端服務前，請先確認符合校方規範。
