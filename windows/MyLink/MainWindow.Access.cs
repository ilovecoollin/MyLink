using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Windows;

namespace MyLink;

public partial class MainWindow
{
    private readonly System.Windows.Threading.DispatcherTimer accessClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private const string AccessLocked = "連續 5 次驗證失敗，已暫停密碼連線 5 分鐘。";
    private bool EditingAccess => AccessSetup.Visibility == Visibility.Visible;

    private void CheckAccessLock(object? sender, EventArgs args)
    {
        if (QuickIdentity.Locked) return;
        accessClock.Stop();
        if (AssistInfo.Text == AccessLocked) AssistInfo.Text = "";
        RefreshAssist();
    }

    private void RefreshAccess(bool free)
    {
        bool enabled = QuickIdentity.Credential != null;
        if (enabled && assistLoop != null && QuickIdentity.Locked) accessClock.Start();
        else accessClock.Stop();
        AssistFooter.Visibility = VisibleIf(StandaloneHome && !EditingAccess);
        AccessState.Text = "無人值守　" + (!enabled ? "未開啟" : QuickIdentity.Paused ? "暫停接收" :
            !CanAssist ? "等待連線" : QuickIdentity.Locked ? "暫時鎖定" : "已開啟");
        EditAccess.Content = enabled ? "更改密碼" : "設定密碼";
        EditAccess.Visibility = VisibleIf(!EditingAccess);
        EditAccess.IsEnabled = CanAssist && free && !QuickIdentity.Paused && assist!.SupportsAccess;
        SaveAccess.Content = enabled ? "更新密碼" : "啟用無人值守";
        SaveAccess.IsEnabled = CanAssist && !QuickIdentity.Paused && assist!.SupportsAccess;
        DisableAccess.Visibility = VisibleIf(enabled && !EditingAccess);
        DisableAccess.ToolTip = "刪除無人值守密碼並中斷目前連入的密碼連線";
        AcceptAssist.Content = enabled ? "接收 ID 與密碼連線" : "接收 ID 連線請求";
        AcceptAssist.ToolTip = enabled ? "使用密碼連入時不會再次詢問。" : "每次連入都需要你同意。";
    }

    private void RefreshAccessChoice()
    {
        bool password = IpInput || UseAccess.IsChecked == true;
        AccessPassword.Clear();
        RememberAccess.IsChecked = false;
        RememberAccess.Visibility = AccessPassword.Visibility = VisibleIf(password);
        AssistHint.Text = IpInput ? "請使用對方的 IP 直連密碼。自訂連接埠時請輸入 IP:連接埠。" :
            !idEnabled ? (ipEnabled ? "輸入私有 IP 或卡片別名。IP 直連不經雲端。" : "請輸入管理裝置的名稱或別名。") :
            password ? "可輸入一次性密碼或無人值守密碼。共用電腦請勿記住密碼。" :
            "輸入 ID 需對方同意。使用別名會沿用該卡片的連線方式。";
    }

    private void UseAccessClick(object sender, RoutedEventArgs e)
    {
        RefreshAccessChoice();
        AssistInfo.Text = "";
        if (UseAccess.IsChecked == true && AssistInput.Text.Length != 0) AccessPassword.Focus();
    }

    private void ClearAccessFields()
    {
        NewAccessPassword.Clear();
        RepeatAccessPassword.Clear();
        AccessPassword.Clear();
        RememberAccess.IsChecked = false;
        AccessSetup.Visibility = Visibility.Collapsed;
    }

    private void EditAccessClick(object sender, RoutedEventArgs e)
    {
        if (!CanAssist || QuickIdentity.Paused || call != null || invitation != null || busy || InTray || EditingDevice || ipDial != null) return;
        ClearAccessFields();
        Notice();
        AssistInfo.Text = "";
        AccessSetup.Visibility = Visibility.Visible;
        RefreshAssist();
        Scroll.ScrollToTop();
        NewAccessPassword.Focus();
    }

    private void CancelAccessClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        ClearAccessFields();
        Notice();
        RefreshAssist();
    }

    private async void SaveAccessClick(object sender, RoutedEventArgs e)
    {
        if (!EditingAccess || !CanAssist || QuickIdentity.Paused || call != null || invitation != null ||
            busy || InTray || !AccessSetup.IsVisible || QuickIdentity.Number is not { } number) return;
        var password = NewAccessPassword.Password;
        if (!AssistPassword.Valid(password))
        {
            Notice("密碼至少 8 碼，需包含大寫英文字母及符號。空白不算符號。",true);
            NewAccessPassword.Focus();
            return;
        }
        if (!password.Equals(RepeatAccessPassword.Password, StringComparison.Ordinal))
        {
            Notice("兩次輸入的密碼不同，請再次確認。",true);
            RepeatAccessPassword.Clear();
            RepeatAccessPassword.Focus();
            return;
        }
        var link = assist;
        await Run(async () =>
        {
            var verifier = await Task.Run(() => AssistPassword.Create(number, password));
            if (!EditingAccess || !CanAssist || link != assist || QuickIdentity.Paused || InTray ||
                invitation != null || call != null) throw new ClientError("本次設定沒有儲存，請重新確認。");
            QuickIdentity.SetAccess(verifier);
            ClearAccessFields();
            RefreshAssist();
            AssistInfo.Text = "已開啟無人值守。在首頁即可接收 ID 連線，也可最小化到通知區。";
            Scroll.ScrollToTop();
        }, "正在保護密碼…");
    }

    private void DisableAccessClick(object sender, RoutedEventArgs e)
    {
        if (!OnHome || !idEnabled || QuickIdentity.Credential == null || busy) return;
        ClearCode();
        if (invitation is {Viewer:false, Password:true}) CancelInvitation("已取消密碼連線。");
        if (call is {Quick:true, Viewer:false, PasswordAccess:true}) EndDesktop();
        try
        {
            QuickIdentity.SetAccess(null);
            Notice();
            AssistInfo.Text = "已關閉無人值守，原密碼已移除。";
        }
        catch
        {
            // Never keep listening if revocation could not be persisted.
            StopAssistService();
            Notice("無法刪除密碼，已停止接收 ID 連線。請確認本機寫入權限並重新關閉無人值守。",true);
        }
        RefreshAssist();
    }

    private bool AccessAllowed(Invitation req) =>
        req == invitation && CanAssist && !busy && !EditingAccess && !configuringDisplay &&
        call == null && !QuickIdentity.Paused && !QuickIdentity.Locked && !QuickIdentity.Blocked(req.Peer) &&
        req.Credential != null && Policy.AcceptId(req.Peer) && (req.Once ?
            req.Approved == true || CodeValid && ReferenceEquals(oneTime, req.Credential) :
            ReferenceEquals(QuickIdentity.Credential, req.Credential)) &&
        Environment.TickCount64 - req.Created < 45000;

    private void StartHostAuth(AssistEvent msg)
    {
        bool once = CodeValid;
        if (assist?.SupportsAccess != true || (once ? oneTime : QuickIdentity.Credential) is not { } credential || QuickIdentity.Locked)
        {
            LogAttempt(AssistIdentity.Format(msg.Peer!), false, IdMethod(true, once), QuickIdentity.Locked ? "暫時鎖定" : NotAccepted);
            _ = SendAssist(new {type="end", id=msg.Id});
            return;
        }
        var req = new Invitation(msg.Id, msg.Peer!, msg.Ticket, msg.Key) {Password=true, Credential=credential, Once=once};
        BeginInvitation(req);
        try
        {
            req.HostAuth = new AssistPassword.Host(credential);
            _ = SendAssist(new {type="challenge", id=req.Id, ticket=req.Ticket,
                exchange=req.HostAuth.Exchange, salt=Convert.ToBase64String(credential.Salt)});
        }
        catch { CancelInvitation("無法建立密碼連線。"); }
    }

    private static unsafe AssistPassword.Viewer Respond(string host, SecureString password, AssistEvent msg)
    {
        var ptr = Marshal.SecureStringToGlobalAllocUnicode(password);
        try { return new(host, new ReadOnlySpan<char>(ptr.ToPointer(),password.Length),msg.Salt,msg.Exchange); }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
    }

    private async Task Authenticate(Invitation req, AssistEvent msg)
    {
        try
        {
            if (req.Viewer && msg.Type == "challenge" && req.Supplied is { } password)
            {
                req.Supplied = null; // Exactly one response per local connect action.
                using (password)
                {
                    var response = await Task.Run(() => Respond(req.Peer, password, msg));
                    if (req != invitation || !CanAssist || Environment.TickCount64 - req.Created >= 45000) return;
                    req.ViewerAuth = response;
                    await SendAssist(new {type="proof", id=req.Id, exchange=response.Exchange, proof=response.Proof});
                }
                return;
            }
            if (!req.Viewer && msg.Type == "proof" && req.HostAuth is { } server && AccessAllowed(req))
            {
                req.HostAuth = null;
                (string Proof, byte[] Key) result;
                try { result = await Task.Run(() => server.Verify(msg.Exchange,msg.Proof)); }
                catch
                {
                    // A cancelled connection must not reset the retry budget.
                    if (req.Once || ReferenceEquals(req.Credential,QuickIdentity.Credential)) QuickIdentity.FailedAccess();
                    throw;
                }
                if (!AccessAllowed(req)) { CryptographicOperations.ZeroMemory(result.Key); return; }
                req.Cipher = new DesktopCipher(AssistConnection.Protocol,req.Id,false);
                req.Cipher.ConnectPassword(req.Key!,result.Key,QuickIdentity.Number!,req.Peer);
                // Consume before sending the grant. Only this invitation may finish.
                if (req.Once) ClearCode();
                QuickIdentity.SuccessfulAccess();
                req.Approved = true;
                await SendAssist(new {type="grant", id=req.Id, ticket=req.Ticket, key=req.Cipher.PublicKey,
                    control=true, proof=result.Proof});
                return;
            }
            CancelInvitation("密碼連線已失效。");
        }
        catch
        {
            if (invitation == req) CancelInvitation(QuickIdentity.Locked ? AccessLocked : "密碼驗證失敗，未建立連線。", BadPassword);
        }
    }
}
