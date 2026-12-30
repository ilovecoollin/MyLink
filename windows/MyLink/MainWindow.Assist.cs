using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    private sealed class Invitation(Guid id, string peer, Guid? ticket, string? key)
    {
        internal readonly Guid Id = id;
        internal readonly string Peer = peer;
        internal readonly Guid? Ticket = ticket;
        internal readonly string? Key = key;
        internal readonly long Created = Environment.TickCount64;
        internal bool Viewer => Ticket == null;
        internal bool? Approved;
        internal DesktopCipher? Cipher;
        internal bool Password;
        internal AccessVerifier? Credential;
        internal AssistPassword.Host? HostAuth;
        internal AssistPassword.Viewer? ViewerAuth;
        internal System.Security.SecureString? Supplied;
        internal byte[]? Remember;
        internal bool FromSaved;
    }

    internal AssistIdentity QuickIdentity { get; init; }
    private readonly bool registerNumber;
    private CancellationTokenSource? registration;

    private async Task<string?> PersonalNumber(CancellationToken ct)
    {
        if (!idEnabled) return null;
        if (QuickIdentity.Number != null) return QuickIdentity.Number;
        if (!registerNumber && !AssistUri.IsLoopback) return null;
        QuickIdentity.Load();
        while (idEnabled && QuickIdentity.Number == null && !ct.IsCancellationRequested)
        {
            if (!QuickMode)
            {
                using var link = new AssistConnection();
                using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
                registration = source;
                try { await link.Register(AssistUri, QuickIdentity, source.Token); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* personal devices stay online */ }
                finally { if (registration == source) registration = null; }
            }
            if (QuickIdentity.Number == null) await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
        return QuickIdentity.Number;
    }
    internal Uri AssistUri { get; init; } = AssistConnection.Center;
    private AssistConnection? assist;
    private CancellationTokenSource? assistLoop;
    private Invitation? invitation;
    private readonly DispatcherTimer offerClock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool online;
    private bool QuickMode => assistLoop != null;
    private bool CanAssist => idEnabled && QuickMode && online && assist?.Connected == true;

    private void ToggleAssist(object sender, RoutedEventArgs e)
    {
        if (call != null || invitation != null || ipDial != null)
        {
            Notice("請先結束目前的遠端連線或請求，再切換模式。", true);
            return;
        }
        if (busy || configuringDisplay) return;
        if (QuickMode)
        {
            try { QuickIdentity.Prefer(false); }
            catch { Notice("無法儲存模式選擇，請先關閉無人值守。",true); return; }
            LeaveAssist();
            if (resumePersonal && saved != null)
            {
                resumePersonal = false;
                _ = Connect(saved.Address);
            }
        }
        else if (AssistSwitch.Visibility == Visibility.Visible) EnterAssist();
    }

    private void ShowMode()
    {
        CloseAlias();
        QuickGuide.Visibility = QuickTitle.Visibility = AssistPage.Visibility = VisibleIf(QuickMode);
        PersonalPages.Visibility = StatusPill.Visibility = SideNote.Visibility = VisibleIf(!QuickMode);
        RefreshAccountHeader();
        RefreshButtons();
        RefreshRecent();
        Scroll.ScrollToTop();
        Notice();
    }

    private void EnterAssist()
    {
        if ((!idEnabled && !ipEnabled) || QuickMode || call != null || busy || configuringDisplay || pairing != null ||
            RenameForm.Visibility == Visibility.Visible) {
            Notice("請先結束目前的操作或取消配對碼，再開啟「ID 連線」。",true);
            return;
        }
        registration?.Cancel();
        assistLoop = new();
        RefreshAccessChoice();
        ShowMode();
        ConfigureDisplay();
        offerClock.Tick += CheckOffer;
        accessClock.Tick += CheckAccessLock;
        AssistInfo.Text = "";
        if (idEnabled) _ = WatchAssist(assistLoop.Token);
        else RefreshAssist();
    }

    private void LeaveAssist()
    {
        if (assistLoop == null) return;
        ipDial?.Cancel();
        preferIpDial = false;
        pendingRecent = null;
        if (call?.Quick == true) EndDesktop(false);
        ClearInvitation();
        offerClock.Tick -= CheckOffer;
        accessClock.Stop();
        accessClock.Tick -= CheckAccessLock;
        assistLoop.Cancel();
        assistLoop.Dispose();
        assistLoop = null;
        assist?.Dispose();
        assist = null;
        online = false;
        ClearAccessFields();
        UseAccess.IsChecked = false;
        RefreshAccessChoice();
        AssistInput.Clear();
        ShowMode();
        RefreshAssist();
    }

    private async Task WatchAssist(CancellationToken ct)
    {
        int delay = 2;
        while (!ct.IsCancellationRequested)
        {
            using var link = new AssistConnection();
            assist = link;
            try
            {
                QuickIdentity.Load();
                QuickIdentity.Prefer(true);
                RefreshAssist();
                await link.Run(AssistUri, QuickIdentity, () => {
                    if (ct.IsCancellationRequested || assist != link) return;
                    online = true;
                    delay = 2;
                    if (!IpInput && ipDial == null && call?.Ip == null) AssistInfo.Text = "";
                    var selected = pendingRecent;
                    pendingRecent = null;
                    RefreshAssist();
                    if (selected != null) ConnectRecent(selected);
                }, msg => {
                    if (link == assist && !ct.IsCancellationRequested) AssistMessage(msg);
                }, packet => {
                    if (link == assist && call is { Quick:true, Ready:true } active && CanAssist)
                        ReceiveRelay(active, active.Cipher.Open(packet));
                });
            }
            catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException)
            {
                if (!ct.IsCancellationRequested && !IpInput && ipDial == null && call?.Ip == null)
                    AssistInfo.Text = "無法核對裝置 ID 或連線資料。請使用原 Windows 帳戶並確認設定可讀寫。";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!ct.IsCancellationRequested && !IpInput && ipDial == null && call?.Ip == null)
                    AssistInfo.Text = "ID 中心連線中斷，正在重新連線。原有協助已停止，須重新驗證或取得同意。";
            }
            finally
            {
                link.Dispose();
                if (assist == link)
                {
                    pendingRecent = null; // never retry a saved password on automatic reconnect
                    online = false;
                    if (call?.Quick == true) EndDesktop(false);
                    ClearInvitation();
                    assist = null;
                    RefreshAssist();
                }
            }
            if (ct.IsCancellationRequested) return;
            try { await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()), ct); }
            catch (OperationCanceledException) { return; }
            delay = Math.Min(delay * 2, 60);
        }
    }

    private void RefreshAssist()
    {
        bool free = invitation == null && call == null && ipDial == null && !EditingAccess;
        RefreshButtons();
        AssistSwitch.IsEnabled = PersonalMode.IsEnabled = free;
        if (!QuickMode) return;
        RefreshRecent();
        RefreshAccess(free);
        MyAssistId.Text = QuickIdentity.Number is { } id ? AssistIdentity.Format(id) : "--- --- ---";
        CopyAssistId.IsEnabled = QuickIdentity.Number != null;
        AcceptAssist.IsChecked = !QuickIdentity.Paused;
        AcceptAssist.IsEnabled = CanAssist && free;
        AssistDial.Visibility = VisibleIf(free);
        AssistOffer.Visibility = VisibleIf(invitation is { Viewer:false, Approved:null, Password:false });
        AssistCancel.Visibility = VisibleIf(ipDial != null || call is { Ip:not null, Viewer:true } || invitation is { Viewer:true } or { Approved:not null } or { Password:true } || call is { Quick:true, Viewer:true });
        AssistCancel.Content = call != null ? "結束協助" : "取消請求";
        ClearBlocks.Visibility = VisibleIf(idEnabled && free && QuickIdentity.BlockCount != 0);
        ClearBlocks.Content = $"解除全部封鎖（{QuickIdentity.BlockCount}）";
    }

    private void CopyAssist(object sender, RoutedEventArgs e)
    {
        if (QuickIdentity.Number is { } id) Copy(id);
    }

    private void ChangeAssistPermission(object sender, RoutedEventArgs e)
    {
        try { QuickIdentity.Pause(AcceptAssist.IsChecked != true); }
        catch { Notice("無法儲存接收設定，請切換到「管理模式」以停止接收 ID 連線。",true); }
        RefreshAssist();
    }

    private void UnblockAssist(object sender, RoutedEventArgs e)
    {
        if (!ConfirmAction("確定要解除所有裝置 ID 的封鎖？")) return;
        try { QuickIdentity.Unblock(); }
        catch { Notice("無法儲存封鎖設定。",true); }
        RefreshAssist();
    }

    private void AssistKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; RequestAssist(sender,e); }
    }

    private void RequestAssist(object sender, RoutedEventArgs e)
    {
        if (IpInput) DialIp(null);
        else if (IpTarget.LooksLikeIp(AssistInput.Text)) AssistInfo.Text = "請先按右上角齒輪，在功能表開啟 IP 直連。";
        else DialNumber(null);
    }

    private void DialNumber(RecentConnections.Entry? recent)
    {
        if (!CanAssist || call != null || invitation != null || busy || EditingAccess || ipDial != null || pendingRecent != null) return;
        Notice();
        var number = recent?.Number ?? AssistInput.Text.Replace(" ","").Replace("-","");
        if (!AssistIdentity.Valid(number) || number == QuickIdentity.Number || QuickIdentity.Blocked(number))
        {
            AssistInfo.Text = number == QuickIdentity.Number ? "請輸入另一台電腦的 ID。" :
                QuickIdentity.Blocked(number) ? "你已封鎖這個 ID。" : "請輸入 9 位數字，例如 382 615 947。";
            return;
        }
        bool password = recent?.Password ?? (UseAccess.IsChecked == true);
        System.Security.SecureString? supplied = null;
        byte[]? remember = recent?.ProtectedPassword;
        try
        {
            if (password)
            {
                supplied = recent is { Remembered:true }
                    ? RecentConnections.Open(QuickIdentity.Number!, recent) : AccessPassword.SecurePassword;
                if (recent == null && RememberAccess.IsChecked == true && supplied.Length != 0)
                    remember = RecentConnections.Protect(QuickIdentity.Number!, number, supplied);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            supplied?.Dispose();
            RefreshAccessChoice();
            AssistInfo.Text = "無法使用本機記住的密碼，請重新輸入。";
            AccessPassword.Focus();
            return;
        }
        if (supplied != null && (assist?.SupportsAccess != true || supplied.Length == 0))
        {
            supplied.Dispose();
            AccessPassword.Clear();
            AssistInfo.Text = assist?.SupportsAccess == true ? "請輸入對方的無人值守密碼。" : "ID 中心暫時無法使用密碼連線。";
            return;
        }
        var id = Guid.NewGuid();
        var pending = new Invitation(id,number,null,null) {
            Password = password,
            Supplied = supplied,
            Remember = remember,
            FromSaved = recent?.Remembered == true,
            Cipher = new DesktopCipher(AssistConnection.Protocol,id,true)
        };
        BeginInvitation(pending);
        _ = SendAssist(new { type=password ? "access" : "request", id, peer=number, key=pending.Cipher.PublicKey });
    }

    private async Task SendAssist(object message)
    {
        var link = assist;
        if (link == null) return;
        try { await link.Signal(message); }
        catch { link.Dispose(); }
    }

    private void BeginInvitation(Invitation pending)
    {
        AccessPassword.Clear();
        RememberAccess.IsChecked = false;
        invitation = pending;
        RefreshAssist();
        CheckOffer(null,EventArgs.Empty);
        offerClock.Start();
        Scroll.ScrollToTop();
    }

    private void CheckOffer(object? sender,EventArgs e)
    {
        if (invitation is not { } req) return;
        long elapsed = Environment.TickCount64 - req.Created;
        if (elapsed >= 45000) { CancelInvitation("請求已逾時，請重新連線。"); return; }
        if (!req.Viewer && !req.Password)
        {
            // Don't let a click aimed at the previous screen approve an offer.
            ViewAssist.IsEnabled = ControlAssist.IsEnabled = elapsed >= 1000;
        }
        var label = req.Password ? $"正在驗證 {AssistIdentity.Format(req.Peer)} 的密碼連線" :
            req.Viewer ? $"正在等待 {AssistIdentity.Format(req.Peer)} 同意" :
            req.Approved != null ? "正在建立連線" : "請確認對方身分";
        AssistInfo.Text = $"{label}，剩餘 {45-elapsed/1000} 秒。";
    }

    private void ClearInvitation()
    {
        invitation?.Cipher?.Dispose();
        invitation?.Supplied?.Dispose();
        invitation = null;
        offerClock.Stop();
        RefreshAssist();
    }

    private void CancelInvitation(string message)
    {
        if (invitation is not { } req) return;
        ClearInvitation();
        AssistInfo.Text = message;
        _ = SendAssist(new {type="end",id=req.Id});
    }

    private void CancelAssist(object sender, RoutedEventArgs e)
    {
        if (ipDial != null) { var pending = ipDial; ipDial = null; pending.Cancel(); }
        else if (call is {Quick:true} or {Ip:not null}) EndDesktop();
        else CancelInvitation("已取消請求。");
    }

    private void RejectRequest(object sender, RoutedEventArgs e)
    {
        if (invitation is not {Viewer:false,Approved:null,Password:false} req) return;
        bool block = sender == BlockAssist;
        if (block)
        {
            try { QuickIdentity.Block(req.Peer); }
            catch { block=false; Notice("已拒絕，但無法儲存封鎖設定。",true); }
        }
        CancelInvitation(block ? "已拒絕並封鎖這個 ID。" : "已拒絕請求。");
    }

    private void AllowRequest(object sender, RoutedEventArgs e)
    {
        if (invitation is not { Viewer:false,Approved:null,Password:false } req || !CanAssist || QuickIdentity.Paused ||
            call != null || busy || configuringDisplay || InTray || !AssistOffer.IsVisible ||
            (sender != ControlAssist && sender != ViewAssist) ||
            Environment.TickCount64 - req.Created is < 1000 or >= 45000) return;
        try
        {
            req.Cipher = new DesktopCipher(AssistConnection.Protocol,req.Id,false);
            req.Cipher.Connect(req.Key!);
            req.Approved = sender == ControlAssist;
            RefreshAssist();
            _ = SendAssist(new { type="accept",id=req.Id,ticket=req.Ticket,key=req.Cipher.PublicKey,control=req.Approved });
        }
        catch { CancelInvitation("無法核對這次請求，已停止協助。"); }
    }

    private void AssistMessage(AssistEvent msg)
    {
        if (msg.Id == Guid.Empty) throw new InvalidDataException();
        if (msg.Type is "offer" or "accessOffer")
        {
            if (busy || MenuOpen || ipDial != null || EditingAccess || configuringDisplay || invitation != null || call != null || !CanAssist || !IsEnabled ||
                QuickIdentity.Paused || !AssistIdentity.Valid(msg.Peer) || msg.Peer == QuickIdentity.Number ||
                QuickIdentity.Blocked(msg.Peer!) || msg.Key == null || msg.Ticket == null)
            {
                _ = SendAssist(new {type="end",id=msg.Id});
                return;
            }
            if (msg.Type == "accessOffer")
            {
                StartHostAuth(msg);
                return;
            }
            Notice();
            AssistCaller.Text = $"{AssistIdentity.Format(msg.Peer!)} 想協助你";
            BeginInvitation(new Invitation(msg.Id,msg.Peer!,msg.Ticket,msg.Key));
            RestoreWindow();
            RejectAssist.Focus();
            return;
        }
        if (msg.Type is "challenge" or "proof")
        {
            if (invitation is {Password:true} auth && auth.Id == msg.Id) _ = Authenticate(auth, msg);
            return;
        }
        if (msg.Type is "ended" or "expired" or "idle" or "unavailable")
        {
            bool passwordFailed = invitation is {Viewer:true, Password:true};
            var failed = invitation;
            if (invitation?.Id == msg.Id) ClearInvitation();
            else if (call is {Quick:true} active && active.Id == msg.Id) EndDesktop(false);
            else return;
            if (msg.Type == "ended" && failed is { FromSaved:true, ViewerAuth:not null })
            {
                try { QuickIdentity.Recents.Forget(failed.Peer); RefreshRecent(); }
                catch { Notice("無法清除已失效的密碼，請手動按「忘記密碼」。", true); }
                AssistInfo.Text = "記住的密碼未通過驗證。請核對 ID 並重新輸入密碼。";
                AccessPassword.Focus();
                return;
            }
            AssistInfo.Text = passwordFailed ? "密碼連線失敗。請確認 ID、密碼及對方是否開啟無人值守，稍後再試。" : msg.Type switch {
                "idle" => "閒置 30 分鐘，已結束協助。",
                "expired" => "請求已逾時，請重新連線。",
                "unavailable" => "目前無法連線。請核對 ID，確認對方已開啟「ID 連線」後再試。",
                _ => "對方已拒絕或結束本次協助。"
            };
            return;
        }
        if (msg.Type is not ("ready" or "accessReady") || invitation is not { } req || msg.Id != req.Id) return;
        if (call != null || msg.Peer != req.Peer || req.Cipher == null || msg.Control == null ||
            !CanAssist || req.Password != (msg.Type == "accessReady") ||
            (req.Password && (msg.Control != true || (!req.Viewer && !AccessAllowed(req)))) ||
            (!req.Viewer && req.Approved != msg.Control) || Environment.TickCount64 - req.Created >= 45000)
        {
            CancelInvitation("請求已失效。");
            return;
        }
        if (req.Viewer && req.Password)
        {
            try { req.Cipher.ConnectPassword(msg.Key!, req.ViewerAuth!.Verify(msg.Proof), req.Peer, QuickIdentity.Number!); }
            catch { CancelInvitation("無法驗證對方的無人值守密碼。"); return; }
        }
        else if (req.Viewer) req.Cipher.Connect(msg.Key!);
        var cipher = req.Cipher;
        req.Cipher = null;
        ClearInvitation();
        var peer = new Device(Guid.NewGuid(),AssistIdentity.Format(req.Peer),"desktop",0,true,false);
        try
        {
            var current = StartDesktop(req.Id,peer,req.Viewer,cipher,!msg.Control.Value,req.Password);
            if (req.Viewer)
            {
                var number = req.Peer;
                var secret = req.Remember;
                current.FirstFrame = () => RememberConnection(number, current.PasswordAccess, secret);
            }
            RefreshAssist();
            AssistInfo.Text = req.Password ? $"{peer.Name}  ·  無人值守連線中。" :
                $"{peer.Name}  ·  {(current.ViewOnly ? "僅觀看" : "遠端控制")}  ·  本次同意僅適用這次連線。";
            ReadyDesktop(current,30);
        }
        catch { cipher.Dispose(); EndDesktop(); throw; }
    }
}
