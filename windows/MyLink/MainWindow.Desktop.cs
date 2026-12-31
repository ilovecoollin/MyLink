using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using Microsoft.Win32;

namespace MyLink;

public partial class MainWindow
{
    private sealed record DesktopSignal(string Type, Guid Id, Guid? Peer, string? Key, int? IdleMinutes);

    private sealed class Call(Guid instance, Guid id, Device peer, bool viewer,
        DesktopCipher? assistCipher, bool viewOnly)
    {
        public Guid Id => id;
        public Device Peer => peer;
        public bool Viewer => viewer;
        public DesktopWindow? ViewerWindow { get; } = viewer ? new(peer.Name) : null;
        public DesktopWindow Window => ViewerWindow ?? throw new InvalidOperationException("Viewer window required");
        public LocalVideoWindow? Player;
        public bool Quick { get; } = assistCipher != null;
        public Action? FirstFrame;
        public bool PasswordAccess { get; init; }
        public bool ViewOnly { get; set; } = viewOnly;
        public HostPolicy Permissions { get; init; } = HostPolicy.Default;
        public bool Once { get; init; }
        public bool PolicyOffered, PeerPolicy;
        public readonly Guid VisitId = Guid.NewGuid();
        public DateTimeOffset Started = DateTimeOffset.Now;
        public long StartTick;
        // Only the locally verified session can grant audio. An ordinary
        // assistance invitation grants desktop access alone.
        public bool AllowsSound => !ViewOnly && Permissions.Audio && (!Quick || PasswordAccess);
        public Guid Instance { get; } = instance;
        public IpChannel? Ip { get; init; }
        public DesktopLan.Route Selected => Ip?.Selected ?? Lan!.Selected;
        public long LastUse = Environment.TickCount64;
        private DesktopCipher? cipher = assistCipher;
        public DesktopCipher Cipher => cipher ??= new(Instance, Id, Viewer);
        public void CloseCipher() => cipher?.Dispose();
        public IDesktopSurface? Surface;
        public readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(1) };
        public int? IdleMinutes;
        public readonly DesktopActivity Idle = new();
        public long Activity = Environment.TickCount64;
        public bool Ready, Processing, Presented;
        public bool WaitingForDisplay, HoldingFirst, DirectStartPending;
        public DesktopOutput? PresentedOutput;
        public int Writes;
        public byte[]? Previous;
        public bool Modern, Negotiating, Connected, SwitchRequested, Direct, Unchanged, Protected;
        public bool CaptureOptions, VideoOptions;
        public bool StreamOptions, Pipeline, DecodingRelay;
        public bool Diagnostics, KeyboardOptions;
        public bool PasteOffered, PasteReady, CopyOffered, CopyReady, TreeOffered, TreeReady;
        public bool PlaceOffered, PlaceReady, ListOffered, ListReady;
        public TransferBook Book = new();
        public Dictionary<int, TransferPick> Picks => Book.Picks;
        public bool CenterOffered, CenterReady, RunningQueue;
        public long InputAt;
        public TransferJob? ActiveJob;
        public readonly Queue<byte[]> Cleanup = new();
        public bool Cleaning;
        public IDisposable? LocalCopies;
        public bool BatchOffered, BatchReady;
        public int[] LocalOrder = [];
        public uint PickSequence;
        public FileOffer? Source;
        public PendingFiles? Pending;
        public int PasteId { get => Book.Counter; set => Book.Counter = value; }
        public PasteSender? Sending;
        public PasteReceiver? Receiving;
        public bool SoundOffered, SoundReady, SoundBlocked;
        public RemoteSound? Sound;
        public byte SoundId;
        public int PendingAudio;
        public InputStatus? LastInput;
        public RouteStatus? LastRoute;
        public long InputReportAt;
        public readonly Queue<byte[]> PendingRelay = new();
        public bool RelayOffered, RelayReady;
        public bool SettingsOffered, SettingsReady, SizeOffered, SizeReady, DisableHevc;
        public int DecodeLimit = 3840;
        public int DirectDepth => SizeReady ? 3 : 2;
        public VideoSettings? Settings;
        public int RelayLimit => SettingsReady ? RelayVideo.ExtendedLimit : RelayVideo.MaxRequests;
        public RelayVideo Relay = new();
        public int EncoderEpoch = -1, RelayProfile = RelayVideo.Initial;
        public VideoStatus? ReportedVideo;
        public CaptureMode Mode;
        public CaptureMode? Reported;
        public DesktopLan? Lan;
        public int LanAttempt;
        public long CongestedUntil;
        public long RetryAt = long.MaxValue;
        public readonly Queue<long> Requested = new();
        public readonly Queue<long> Credits = new();
        public long LastCapture, LastChange, LastRelay = Environment.TickCount64, LastLease;
        public TaskCompletionSource? Wake;
        public Task<byte[]>? Capture;
        public readonly DesktopVideo Codec = new();
        public Task<ImageSource?>? Decode;
        public int DecodeMs;
        public double WriteMs;
        public bool VideoRequested, DisableVideo, Streaming;
        public int RouteEpoch;
        public long NextFrame;
    }

    private Call? call;
    internal DesktopWindow? RemoteWindow => call?.ViewerWindow;
    internal LocalVideoWindow? HostPlayer => call?.Player;
    internal int PendingFrames => call?.Requested.Count ?? 0;
    internal Func<IDesktopSurface> CreateSurface { get; init; } = () => new WindowsSurface();
    internal Func<LanAddress[]> LocalNetworks { get; init; } = LanAddress.Local;
    internal void DropLocalRoute() { call?.Lan?.Dispose(); call?.Ip?.Dispose(); }
    internal event Action<DesktopWindow>? OpeningDesktop;

    private void ConfigureDesktop()
    {
        bool enrolled = directory!.Devices.Single(d => d.Id == directory.Current).DesktopEnrolled;
        IdleOptions.Visibility = Visibility.Collapsed;
        ShowIdleSetting();
        if (service.SupportsDesktop && enrolled && target is { PauseDesktop: false }) ConfigureDisplay();
        DesktopTip.Text = !service.SupportsDesktop ? "使用遠端桌面前，請先更新個人雲端服務。" :
            !enrolled ? "本機目前只同步裝置清單，尚無遠端控制權限。" :
            target?.PauseDesktop == true ? "舊版已暫停接受控制。如需恢復，請登出本機後重新驗證登入。" : "";
        DesktopTip.Visibility = VisibleIf(DesktopTip.Text.Length != 0);
    }

    // Preserve an explicit refusal from a previous version until the next sign-in.
    internal bool AcceptPersonalControl => target is { PauseDesktop: false } && service.SupportsDesktop &&
        directory != null && directory.Devices.Any(d => d.Id == directory.Current && d.DesktopEnrolled);

    internal int HostIdleMinutes => target?.IdleMinutes ?? 30;

    private void ShowIdleSetting()
    {
        int minutes = HostIdleMinutes;
        NeverIdle.IsChecked = minutes == 0;
        IdleMinutesBox.Text = (minutes == 0 ? 30 : minutes).ToString();
    }

    private void ChangeIdleMode(object sender, RoutedEventArgs e) =>
        IdleMinutesBox.IsEnabled = NeverIdle.IsChecked != true;

    private void SaveIdle(object sender, RoutedEventArgs e)
    {
        if (target == null || call is { Viewer: false }) return;
        int minutes = 0;
        if (NeverIdle.IsChecked != true &&
            (!int.TryParse(IdleMinutesBox.Text, out minutes) || minutes is < 1 or > 1440))
        {
            Notice("請輸入 1 到 1440 的整數分鐘，或勾選「永不斷線」。", true);
            return;
        }
        try
        {
            var profile = target with { DesktopIdleMinutes = minutes };
            store.Save(profile);
            target = saved = profile;
            IdleOptions.Visibility = Visibility.Collapsed;
            ShowIdleSetting();
            Notice(minutes == 0 ? "已儲存。本機被控制時不會因閒置斷線。" :
                $"已儲存。本機被控制時，連續閒置 {minutes} 分鐘才會斷線。操作鍵鼠或播放影片會重新計時。");
        }
        catch { ShowIdleSetting(); Notice("無法儲存，仍使用原本的閒置設定。", true); }
    }

    private void HideIdle(object sender, RoutedEventArgs e) => IdleOptions.Visibility = Visibility.Collapsed;

    private bool CanUseDesktop => call?.Ip != null ? IpAuthorized(call) : call?.Quick == true ? CanAssist : !StandaloneHome && target != null && service.SupportsDesktop && synced &&
        directory != null && DevicesPage.Visibility == Visibility.Visible &&
        directory.Devices.Any(d => d.Id == directory.Current && d.DeviceControl);

    private void RequestDesktop(Device peer)
    {
        if (call != null)
        {
            if (call.Viewer) call.Window.Activate();
            else RestoreWindow();
            return;
        }
        if (OtherSession || busy || MenuOpen || EditingAccess || EditingDevice || configuringDisplay) return;
        if (!service.SupportsDesktop) { Notice("請先用新版部署精靈更新原服務。", true); return; }
        if (!CanUseDesktop) { Notice("本機目前沒有遠端控制權限，請確認登入狀態。", true); return; }
        if (!peer.DeviceControl) { Notice("請確認對方電腦已更新至 v0.2.1 以上並開啟 MyLink。", true); return; }
        try
        {
            Notice();
            var current = StartDesktop(Guid.NewGuid(), peer, true);
            _ = Signal("request", current.Id, current.Peer.Id, current.Cipher.PublicKey);
        }
        catch { EndDesktop(); Notice("無法開啟遠端桌面。", true); }
    }

    private Call StartDesktop(Guid id, Device peer, bool viewer, DesktopCipher? assistCipher = null, bool viewOnly = false, bool password = false, IpChannel? ip = null, bool once = false)
    {
        var instance = ip != null ? Guid.Empty : assistCipher == null ? target!.Instance : AssistConnection.Protocol;
        var policy = viewer ? HostPolicy.Default : Policy;
        if (!viewer && (!policy.Screen || SafetyOpen)) throw new InvalidOperationException();
        var current = call = new Call(instance, id, peer, viewer, assistCipher, viewOnly || !policy.Input)
            { PasswordAccess = password, Ip = ip, Permissions = policy, Once = once };
        AccessPassword.Clear();
        RememberAccess.IsChecked = false;
        RefreshAssist();
        if (!viewer)
        {
            // Snapshot the saved policy. Never allow a remote change to extend this call.
            if (!current.Quick && ip == null) ShowIdleSetting();
            current.Surface = CreateSurface();
            if (!current.Surface.Available) throw new InvalidOperationException();
        }
        else OpenViewer(current);
        RefreshDisplay();
        SystemEvents.SessionSwitch += DesktopSessionChanged;
        SystemEvents.PowerModeChanged += DesktopPowerChanged;
        current.Timer.Tick += (_, _) =>
        {
            if (call != current) return;
            if (!viewer && current.Ready && CanShare(current))
            {
                display?.Renew();
                RefreshDisplay();
            }
            long now = Environment.TickCount64;
            if (viewer) current.Window.CheckInput(now);
            if (current.ListReady) ExpirePicks(current, now);
            if (current.Pending is { } pending && (pending.Sequence != PasteBoard.Sequence || now >= pending.Expires))
                CancelCopy(current, "檔案選取已失效，請在遠端重新複製。");
            if (current.Source is { } source && (source.Sequence != PasteBoard.Sequence || now >= source.Expires))
                current.Source = null;
            // A large directory scan or re-reading a retained prefix may
            // legitimately take longer than a packet timeout.
            if (current.Sending is { Tree: true, Finishing: false } sending && now - sending.Updated > 4000)
            {
                sending.Updated = now;
                _ = SendInputPacket(current, PasteWire.Message(PasteKind.Preparing, sending.Id));
            }
            if (current.Receiving is { Tree: true } checking && now - checking.LastReport > 4000 &&
                (checking.Finishing || now - checking.Updated > 3000))
            {
                checking.LastReport = now;
                _ = SendInputPacket(current, PasteWire.Message(PasteKind.Verifying, checking.Id));
            }
            if (current.Receiving is { Finishing: false } receiving && now - receiving.Updated > 20000)
            {
                receiving.Interrupted = true;
                if (viewer && current.ActiveJob != null) StopAttempt(current, true);
                else if (viewer) CancelCopy(current, "等待遠端複製逾時，請重新選取再按 Ctrl+C。");
                else DiscardIncoming(current);
            }
            if (now - current.Activity > 10000 || (current.Direct && now - current.LastRelay > 8000) ||
                (viewer ? !current.Window.IsVisible : !CanShare(current)))
                EndDesktop(message: "已中斷遠端桌面。", outcome: LostLink);
            else if (current.Direct && now - current.LastLease >= 1900)
            {
                current.LastLease = now;
                _ = SendPacket(current, [DesktopLan.Lease]);
            }
            else if (viewer && !current.Direct && !current.Negotiating && !current.Connected &&
                now >= current.RetryAt && CanUseDesktop)
                BeginLan(current);
            if (call == current && !viewer && current.IdleMinutes > 0)
            {
                if (current.Presented && !current.WaitingForDisplay &&
                    (current.Player?.IsPlaying == true || current.Surface!.PlayingVideo))
                    current.Idle.Playback(now);
                if (current.Idle.Report(now) is int age)
                {
                    if (ip != null) current.LastUse = now - age;
                    else if (current.Quick) _ = SendAssist(new { type="activity", id=current.Id, ageMs=age });
                    else _ = Signal("activity", current.Id, ageMs: age);
                }
                if (ip != null && now - current.LastUse >= current.IdleMinutes.Value * 60_000L)
                    EndDesktop(message: "IP 直連已閒置逾時。", outcome: IdleEnd);
            }
        };
        current.Timer.Start();
        return current;
    }

    private void OpenViewer(Call current)
    {
        var window = current.Window;
        window.ViewOnly = current.ViewOnly;
        SetupPaste(current);
        if (current.Quick)
            window.ShowSound(false, false, current.AllowsSound
                ? "無人值守的遠端聲音需要兩端都更新至 v0.2.29 以上。"
                : "一般 ID 連線不分享聲音。");
        if (current.ViewOnly) window.Title += "（僅觀看）";
        window.Icon = Icon;
        window.Closed += (_, _) => { if (call == current) EndDesktop(close: false); };
        window.Control += input =>
        {
            if (!current.ViewOnly && call == current && current.Ready && window.HasFrame)
            {
                current.InputAt = Environment.TickCount64;
                window.ExpectInput(input);
                _ = SendInputPacket(current, input.Encode());
            }
        };
        window.SelectSource += mode =>
        {
            if (call == current && current.Ready && current.CaptureOptions && CanUseDesktop)
                _ = SendPacket(current, [DesktopLan.CaptureChoice, (byte)mode]);
        };
        window.OpenPlayer.Click += (_, _) =>
        {
            if (call == current && current.Ready && current.VideoOptions && CanUseDesktop)
                _ = SendPacket(current, [DesktopLan.ShowPlayer]);
        };
        window.Speaker.Click += (_, _) => ToggleSound(current);
        OpeningDesktop?.Invoke(window);
        window.Show();
    }

    private void ShowPlayer(Call current)
    {
        if (current.Player == null)
        {
            var player = current.Player = new LocalVideoWindow { Icon = Icon };
            player.Closed += (_, _) => current.Player = null;
            player.Show();
        }
        else if (current.Player.WindowState == WindowState.Minimized) current.Player.WindowState = WindowState.Normal;
        current.Player?.Activate();
    }

    private void DesktopSessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or
            SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.RemoteConnect)
            Dispatcher.InvokeAsync(() => EndDesktop(), DispatcherPriority.Send);
    }

    private void DesktopPowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Dispatcher.InvokeAsync(() => EndDesktop(), DispatcherPriority.Send);
    }

    // Changing service or entering collaboration leaves the devices page,
    // which ends a desktop session. Keep input and sharing alive until confirmed.
    private Action? pendingNavigation;
    private void NavigateAway(string destination, Action navigate)
    {
        if (invitation != null || ipDial != null || EditingAccess) { Notice("請先完成或取消目前的連線或設定。", true); return; }
        if (call == null) { navigate(); return; }
        pendingNavigation = navigate;
        LeaveDesktopText.Text = $"{destination}會中斷目前的遠端連線。要繼續嗎？";
        LeaveDesktopPanel.Visibility = Visibility.Visible;
    }

    private void ClearNavigation()
    {
        pendingNavigation = null;
        LeaveDesktopPanel.Visibility = Visibility.Collapsed;
    }

    private void StayConnected(object sender, RoutedEventArgs e) => ClearNavigation();

    private void ConfirmLeaveDesktop(object sender, RoutedEventArgs e)
    {
        var navigate = pendingNavigation;
        ClearNavigation();
        navigate?.Invoke();
    }

    private void EndDesktop(bool notify = true, bool close = true, string? message = null, string? outcome = null)
    {
        if (call is not { } current) return;
        outcome ??= !current.Ready ? NotAccepted : message == null ? NormalEnd : "連線中斷";
        LogCall(current, outcome);
        SaveCenter(current);
        call = null;
        current.LocalCopies?.Dispose();
        current.LocalCopies = null;
        AbortPaste(current);
        current.FirstFrame = null;
        RefreshAssist();
        ClearNavigation();
        CloseSound(current);
        display?.Release();
        RefreshDisplay();
        current.Timer.Stop();
        SystemEvents.SessionSwitch -= DesktopSessionChanged;
        SystemEvents.PowerModeChanged -= DesktopPowerChanged;
        current.Lan?.Dispose();
        current.Wake?.TrySetResult();
        current.Surface?.Release();
        if (current.Surface is IDisposable resources)
        {
            if (current.Capture is { IsCompleted: false } capture)
                _ = capture.ContinueWith(_ => resources.Dispose(), TaskScheduler.Default);
            else resources.Dispose();
        }
        Task? pending = current.Viewer ? (Task?)current.Decode : current.Capture;
        if (pending is { IsCompleted: false })
            _ = pending.ContinueWith(_ => current.Codec.Dispose(), TaskScheduler.Default);
        else _ = Task.Run(current.Codec.Dispose);
        current.CloseCipher();
        if (current.Ip != null && current.PeerPolicy && notify && outcome is NormalEnd or IdleEnd)
            _ = FinishIp(current.Ip, outcome == IdleEnd);
        else current.Ip?.Dispose();
        current.PendingRelay.Clear();
        current.Previous = null;
        current.Player?.Close();
        if (close) current.ViewerWindow?.Close();
        if (current.Ip != null)
        {
            IpMessage(message ?? "IP 直連已結束。");
            if (MenuOpen) RefreshFeatures();
            RefreshAssist();
            return;
        }
        if (current.Quick)
        {
            if (notify) _ = SendAssist(new {type="end",id=current.Id});
            AssistInfo.Text = message ?? "本次協助已結束。";
            RefreshAssist();
            return;
        }
        if (notify) _ = Signal("end", current.Id);
        if (message != null) Notice(message);
    }

    private async Task Signal(string type, Guid id, Guid? peer = null, string? key = null,
        int? idleMinutes = null, int? ageMs = null)
    {
        if (target == null) return;
        try
        {
            var signal = JsonSerializer.Serialize(new { type, id, peer, key, idleMinutes, ageMs });
            await service.DesktopSend(target, Encoding.UTF8.GetBytes("desk:" + signal), false);
        }
        catch { if (call is {Quick:false, Ip:null} && call.Id == id) EndDesktop(false, message: "連線已中斷。"); }
    }

    private async Task SendPacket(Call current, byte[] payload)
    {
        if (call != current || !current.Ready || !CanUseDesktop) return;
        if (current.Ip != null) { await SendLocal(current, payload, true); return; }
        if (++current.Writes > 32) { EndDesktop(message: "網路過慢，已停止遠端控制。"); return; }
        try
        {
            var packet = current.Cipher.Seal(payload);
            if (current.Quick) await assist!.Send(packet,true);
            else await service.DesktopSend(target!,packet,true);
        }
        catch { if (call == current) EndDesktop(message: "無法傳送資料，已停止遠端控制。"); }
        finally { current.Writes--; }
    }

    private void DesktopMessage(byte[] data, bool binary)
    {
        // A Personal packet (even an offer with the same ID) must never
        // enter the independently authorized quick-assistance session.
        if (OtherSession || StandaloneHome)
        {
            if (!binary)
            {
                try
                {
                    var offer = JsonSerializer.Deserialize<DesktopSignal>(data.AsSpan(5), JsonSerializerOptions.Web);
                    if (offer is {Type:"offer"}) _ = Signal("end",offer.Id);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException) { }
            }
            return;
        }
        try
        {
            if (binary)
            {
                if (call is { Ready: true } active && CanUseDesktop)
                    ReceiveRelay(active, active.Cipher.Open(data));
                return;
            }
            var msg = JsonSerializer.Deserialize<DesktopSignal>(data.AsSpan(5), JsonSerializerOptions.Web);
            if (msg == null || msg.Id == Guid.Empty) return;
            if (msg.Type == "offer")
            {
                var peer = directory?.Devices.FirstOrDefault(d => d.Id == msg.Peer && d.DeviceControl && d.Online);
                if (call != null || busy || MenuOpen || EditingAccess || EditingDevice || configuringDisplay || !CanUseDesktop || !AcceptPersonalControl ||
                    peer == null || peer.Id == directory!.Current || msg.Key == null)
                {
                    _ = Signal("end", msg.Id);
                    return;
                }
                if (!Policy.Screen)
                {
                    LogAttempt(peer.Name, false, "管理模式", Denied);
                    _ = Signal("end", msg.Id);
                    return;
                }
                var host = StartDesktop(msg.Id, peer, false);
                host.Cipher.Connect(msg.Key);
                _ = Signal("accept", host.Id, host.Peer.Id, host.Cipher.PublicKey, HostIdleMinutes);
                return;
            }
            if (call is not { } current || current.Id != msg.Id) return;
            if (msg.Type != "ready")
            {
                EndDesktop(false, outcome: msg.Type is "idle" or "expired" ? IdleEnd : current.Ready ? NormalEnd : NotAccepted, message: msg.Type switch
                {
                    "unavailable" => "無法連線。請確認對方已驗證登入、保持在線且沒有其他控制連線。",
                    "idle" => $"遠端控制已閒置 {current.IdleMinutes} 分鐘，自動斷線。需要時可重新連線。",
                    "expired" => "本次遠端控制時間已到。需要時可重新連線。",
                    _ => "遠端控制已結束。"
                });
                return;
            }
            if (!CanUseDesktop || current.Ready || current.Peer.Id != msg.Peer) throw new InvalidDataException();
            if (current.Viewer) current.Cipher.Connect(msg.Key!);
            ReadyDesktop(current,msg.IdleMinutes);
        }
        catch { EndDesktop(message: "無法建立有效的遠端連線，已停止控制。"); }
    }

    private void ReadyDesktop(Call current, int? minutes)
    {
        current.IdleMinutes = minutes;
        if (minutes == null)
            Notice("此連線仍有 30 分鐘上限。請更新被控端與個人雲端服務至 v0.2.21 以上。");
        else if (!current.Viewer && minutes > 0)
            current.Surface!.MonitorPlayback();
        current.Ready = true;
        LogCall(current);
        if (!current.Viewer && CanShare(current)) display?.Renew();
        if (current.Ip != null)
        {
            current.Modern = true;
            current.ViewerWindow?.EnableText();
            ActivateLan(current);
            if (call == current && current.Viewer) StartViewerFrames(current);
            return;
        }
        if (current.Viewer)
        {
            current.Window.SetPath(false, checking: true);
            current.Requested.Enqueue(Environment.TickCount64);
            _ = SendPacket(current, DesktopInput.Negotiate.Encode());
        }
    }

    // Negotiation is carried by the existing, authenticated relay. Old viewers
    // request regular frames, and old hosts reply with a JPEG instead of Hello.
    private void ReceiveRelay(Call current, byte[] data)
    {
        current.LastRelay = Environment.TickCount64;
        if (data is [DesktopLan.Lease]) return;
        if (ReceivePaste(current, data, false)) return;
        if (current.Modern && ReceiveSound(current, data)) return;
        if (current.Ip != null && current.PeerPolicy && data is [IpEnd, 0 or 1])
        {
            EndDesktop(false, message: data[1] == 1 ? "IP 直連已閒置逾時。" : "對方已結束 IP 直連。",
                outcome: data[1] == 1 ? IdleEnd : NormalEnd);
            return;
        }
        if (current.Viewer && current.PolicyOffered && !current.PeerPolicy && data is [PolicyReply, var flags] && flags <= 31)
        {
            current.PeerPolicy = true;
            if ((flags & 1) == 0 && !current.ViewOnly)
            {
                current.ViewOnly = current.Window.ViewOnly = true;
                current.Window.Title += "（僅觀看）";
                current.Window.OpenPlayer.Visibility = Visibility.Collapsed;
            }
            if ((flags & 2) == 0 || current.ViewOnly)
                current.Window.ShowSound(false, false, "本次連線未授權分享聲音。");
            if (!current.ViewOnly && (flags & 28) != 28)
            {
                var limits = new List<string>();
                if ((flags & 4) == 0) limits.Add("文字複製");
                if ((flags & 8) == 0) limits.Add("傳入檔案");
                if ((flags & 16) == 0) limits.Add("取出檔案");
                current.Window.Title += "  ·  未授權" + string.Join("、", limits);
            }
            return;
        }
        if (current.Viewer && current.SettingsOffered && data is [VideoSettings.Ready])
        {
            current.SettingsReady = true;
            current.Window.EnableVideoSettings();
            return;
        }
        if (current.Viewer && current.SizeOffered && data is [VideoSettings.SizeReady])
        {
            current.SizeReady = true;
            current.Window.EnableResolution();
            return;
        }
        if (current.Viewer && current.RelayOffered && data is [RelayVideo.Ready])
        {
            current.RelayReady = true;
            current.Window.RelayVideoAvailable = true;
            return;
        }
        if (current.Viewer && current.Diagnostics)
        {
            if (current.KeyboardOptions && data is [DesktopLan.KeyboardReady])
            {
                current.Window.EnableShortcuts();
                return;
            }
            if (data is [DesktopLan.InputReport, var result] && result <= (byte)InputStatus.Failed)
            {
                current.Window.ReportInput((InputStatus)result);
                return;
            }
            if (data is [DesktopLan.RouteReport, var reason] && reason <= (byte)RouteStatus.Lost)
            {
                if (!current.Direct) current.Window.ReportRoute((RouteStatus)reason);
                return;
            }
        }
        if (current.Viewer && current.StreamOptions && data is [DesktopLan.Pipeline])
        {
            current.Pipeline = true;
            return;
        }
        if (current.Modern && current.Viewer && data is [DesktopLan.Protection, var masked])
        {
            current.Window.ShowProtection(masked == 1);
            return;
        }
        if (current.Modern && current.CaptureOptions)
        {
            if (current.VideoOptions && current.Viewer &&
                data is [DesktopLan.VideoReport, var state] && state <= (byte)VideoStatus.Black)
            {
                current.Window.ReportVideo((VideoStatus)state);
                return;
            }
            if (current.VideoOptions && !current.Viewer && data is [DesktopLan.ShowPlayer])
            {
                if (!CanShare(current)) { EndDesktop(); return; }
                // Only an empty local window. No path, URL or media is accepted from the peer.
                if (!current.ViewOnly && current.Presented && !current.Protected) ShowPlayer(current);
                return;
            }
            if (current.Viewer && data is [DesktopLan.CaptureStatus, var requested, var actual] &&
                requested <= (byte)CaptureMode.GDI && actual <= (byte)CaptureMode.GDI)
            {
                current.Window.ReportSource((CaptureMode)requested, (CaptureMode)actual);
                return;
            }
            if (!current.Viewer && data is [DesktopLan.CaptureChoice, var choice] &&
                choice <= (byte)CaptureMode.GDI)
            {
                if (!CanShare(current)) { EndDesktop(); return; }
                if (!current.Protected) current.Mode = (CaptureMode)choice;
                current.Reported = null;
                current.Wake?.TrySetResult();
                return;
            }
        }
        if (current.Ip != null) throw new InvalidDataException(); // IP sessions never negotiate a relay.
        if (current.Viewer && data is [DesktopLan.Hello] && !current.Modern && !current.Window.HasFrame)
        {
            current.Modern = true;
            current.Window.EnableText();
            BeginLan(current);
            return;
        }
        if (current.Viewer && current.Modern && data is [DesktopLan.DirectStart] &&
            !current.Window.HasFrame && !current.Direct && !current.DirectStartPending && current.Requested.Count == 1)
        {
            current.Requested.Dequeue();
            // The relay and TCP can complete in either order.
            if (current.Negotiating) current.DirectStartPending = true;
            else StartViewerFrames(current);
            return;
        }
        if (current.Modern && !current.Viewer && data[0] == DesktopLan.ReversePort)
        {
            if (current.Negotiating) current.Lan?.ReceivePort(data);
            return;
        }
        if (current.Modern && data[0] == (current.Viewer ? DesktopLan.Offer : DesktopLan.Invite))
        {
            if (!current.Direct && !current.SwitchRequested && !current.Negotiating &&
                (current.Viewer ? !current.Connected && current.Lan != null : CanShare(current)))
                _ = NegotiateLan(current, data);
            return;
        }
        if (data is [DesktopLan.Back] && current.Modern)
        {
            if (current.Direct || current.SwitchRequested) ReturnToRelay(current, !current.Viewer);
            return;
        }
        if (!current.Viewer && current.Modern && data is [DesktopLan.Switch])
        {
            if (current.SwitchRequested || current.Lan == null) { _ = SendPacket(current, [DesktopLan.Back]); return; }
            current.SwitchRequested = true;
            if (current.Connected) ActivateLan(current);
            return;
        }
        if (current.Direct || current.SwitchRequested) throw new InvalidDataException();
        if (!current.Viewer) { ProcessControl(current, data); return; }
        if (current.PendingRelay.Count >= current.Requested.Count) throw new InvalidDataException();
        if (current.RelayReady)
        {
            if (current.Relay.Assemble(data) is not { } frame) return;
            data = frame;
        }
        if (!current.DecodingRelay) _ = DisplayRelay(current, data);
        else if (current.Pipeline && current.PendingRelay.Count < (current.RelayReady ? current.RelayLimit - 1 : 1))
            current.PendingRelay.Enqueue(data);
        else throw new InvalidDataException();
    }

    // The socket must stay responsive to control and route changes while a
    // frame decodes. Never discard or reorder dependent H.264 access units.
    private async Task DisplayRelay(Call current, byte[] data)
    {
        current.DecodingRelay = true;
        while (call == current && !current.Direct)
        {
            await DisplayFrame(current, data, false);
            if (!current.PendingRelay.TryDequeue(out var next)) break;
            data = next;
        }
        current.DecodingRelay = false;
    }

    // Give a new viewer one relay round trip to send its interface list.
    // No request for pixels is lost if the other end has no LAN interface.
    private async Task WaitForInvitation(Call current)
    {
        await Task.Delay(900);
        if (call == current && current.HoldingFirst && !current.Negotiating)
            ResumeFirstFrame(current);
    }

    private void ResumeFirstFrame(Call current)
    {
        if (call != current || current.Viewer || !current.HoldingFirst) return;
        current.HoldingFirst = false;
        if (current.Connected && current.Lan?.Extended == true)
        {
            // Satisfy the initial request with a control byte, never a JPEG.
            _ = SendPacket(current, [DesktopLan.DirectStart]);
            return;
        }
        ProcessControl(current, DesktopInput.Next);
    }

    private void StartViewerFrames(Call current)
    {
        current.DirectStartPending = false;
        if (current.Connected)
        {
            current.SwitchRequested = true;
            _ = SendPacket(current, [DesktopLan.Switch]);
            if (call != current) return;
            ActivateLan(current);
        }
        RequestFrame(current);
        if (current.Direct && call == current) RequestFrame(current);
    }

    private void BeginLan(Call current)
    {
        current.Lan?.Dispose();
        current.Lan = null;
        current.RetryAt = Environment.TickCount64 + 30000;
        try
        {
            var addresses = LocalNetworks();
            if (addresses.Length == 0) { current.Window.ReportRoute(RouteStatus.NoLocal); return; }
            current.Lan = new DesktopLan(current.Instance, current.Id, true, addresses, ++current.LanAttempt);
            if (current.LanAttempt <= 4) current.RetryAt = Environment.TickCount64 + 5000;
            _ = SendPacket(current, current.Lan.Invitation());
        }
        catch { current.Lan?.Dispose(); current.Lan = null; current.Window.ReportRoute(RouteStatus.Failed); }
    }

    private async Task NegotiateLan(Call current, byte[] intro)
    {
        current.Negotiating = true;
        try
        {
            if (!current.Viewer)
            {
                current.Lan?.Dispose();
                current.Connected = false;
                current.Lan = new DesktopLan(current.Instance, current.Id, false, LocalNetworks());
            }
            if (current.Lan != null && await current.Lan.Connect(intro, packet => SendPacket(current, packet))
                && call == current)
            {
                current.Negotiating = false;
                current.Connected = true;
                if (current.SwitchRequested) ActivateLan(current);
                else if (!current.Viewer) ResumeFirstFrame(current);
                else if (current.DirectStartPending) StartViewerFrames(current);
                return;
            }
        }
        catch { /* Network isolation, firewall and timeouts leave the relay intact. */ }
        current.Negotiating = false;
        if (call == current)
        {
            current.LastRoute = current.Lan?.Status ?? RouteStatus.Failed;
            if (current.Viewer) current.Window.ReportRoute(current.LastRoute.Value);
            else if (current.Diagnostics) _ = SendPacket(current, [DesktopLan.RouteReport, (byte)current.LastRoute.Value]);
        }
        if (current.Viewer && current.Lan != null && !current.Lan.SupportsRetry)
            current.RetryAt = long.MaxValue;
        current.Lan?.Dispose();
        current.Lan = null;
        if (call != current) return;
        if (current.SwitchRequested) ReturnToRelay(current);
        else if (!current.Viewer) ResumeFirstFrame(current);
        else if (current.DirectStartPending) StartViewerFrames(current);
    }

    private void ActivateLan(Call current)
    {
        AbortPaste(current, switching: true);
        current.Direct = true;
        current.RouteEpoch++;
        current.Streaming = current.VideoRequested = false;
        current.DecodeMs = 0;
        current.NextFrame = 0;
        current.WriteMs = 0;
        // The capture loop resets its encoder after any previous GPU work completes.
        current.CongestedUntil = 0;
        current.LastRoute = null;
        current.LastCapture = 0;
        current.LastChange = Environment.TickCount64;
        current.Previous = null;
        if (current.Viewer) current.Window.SetPath(true, current.Selected, ip: current.Ip != null);
        _ = ReadLocal(current, current.Lan);
    }

    private async Task ReadLocal(Call current, DesktopLan? route)
    {
        int clipboardPackets = 0;
        Task displayFrame = Task.CompletedTask;
        try
        {
            while (call == current && current.Direct)
            {
                int limit = current.Viewer ? DesktopVideo.Limit : current.PasteReady ? PasteWire.Direct : 1025;
                var (packet, control) = current.Ip is { } ip ? await ip.Read(limit) : (await route!.Read(limit), false);
                if (call != current || route != current.Lan || !current.Direct) return;
                if (!CanUseDesktop) { EndDesktop(); return; }
                if (control) { ReceiveRelay(current, packet); continue; }
                if (ReceivePaste(current, packet, true))
                {
                    // Avoid starving UI input when buffered reads keep completing synchronously.
                    if (++clipboardPackets == PasteWire.Batch)
                    {
                        clipboardPackets = 0;
                        await Dispatcher.Yield(DispatcherPriority.Input);
                    }
                    continue;
                }
                if (current.Viewer && packet[0] == SoundData) { ReceiveSoundData(current, packet); continue; }
                if (current.Viewer)
                {
                    // While copying from the host, consume file/audio packets
                    // during decoding. Only one decoder may run at a time.
                    await displayFrame;
                    if (call != current || !current.Direct || route != current.Lan) return;
                    displayFrame = DisplayFrame(current, packet, true);
                    if (current.Receiving is not { Tree: true }) await displayFrame;
                }
                else ProcessControl(current, packet);
            }
        }
        catch { if (route == current.Lan) ReturnToRelay(current); }
    }

    private void ReturnToRelay(Call current, bool peerRequested = false)
    {
        if (call != current || !(current.Direct || current.SwitchRequested)) return;
        if (current.Ip != null)
        {
            EndDesktop(message: "IP 直連已中斷。請確認對方仍在接收，並檢查網路後重新連線。", outcome: LostLink);
            return;
        }
        AbortPaste(current, switching: true);
        current.Direct = current.SwitchRequested = current.Connected = false;
        current.RouteEpoch++;
        current.Streaming = current.VideoRequested = false;
        current.Relay = new();
        current.RelayProfile = RelayVideo.Initial;
        current.WriteMs = current.NextFrame = current.LastCapture = current.DecodeMs = 0;
        current.LastChange = Environment.TickCount64;
        current.RetryAt = current.Lan?.SupportsRetry == true ?
            Environment.TickCount64 + (current.LanAttempt < 4 ? 3000 : 30000) : long.MaxValue;
        current.Lan?.Dispose();
        current.Lan = null;
        current.Credits.Clear();
        current.Previous = null;
        current.Wake?.TrySetResult();
        current.Surface?.Release();
        if (!peerRequested) _ = SendPacket(current, [DesktopLan.Back]);
        if (current.Viewer)
        {
            current.Window.SetPath(false);
            current.Window.ReportRoute(RouteStatus.Lost);
            current.Requested.Clear();
            RequestFrame(current);
        }
    }

    private async Task SendLocal(Call current, byte[] payload, bool control = false)
    {
        if (++current.Writes > 32) { EndDesktop(message: "網路過慢，已停止遠端控制。"); return; }
        var route = current.Lan;
        try
        {
            long start = Stopwatch.GetTimestamp();
            if (current.Ip != null) await current.Ip.Write(payload, control);
            else await route!.Write(payload);
            // Drop the extra JPEG quality if transmission stalls. Keep the
            // request window bounded to avoid queuing old pixels behind TCP.
            if (!control && route == current.Lan && !current.Viewer && payload.Length > 1 &&
                payload[0] is not (SoundData or PasteWire.Marker))
            {
                current.WriteMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (current.WriteMs > 40) current.CongestedUntil = Environment.TickCount64 + 2000;
            }
        }
        catch { if (route == current.Lan) ReturnToRelay(current); }
        finally { current.Writes--; }
    }

    private Task SendInputPacket(Call current, byte[] data) =>
        current.Direct ? SendLocal(current, data) : SendPacket(current, data);

    private static readonly DesktopInput PolicyProbe = new(DesktopAction.Frame, 0x4D4C, 19);
    private const byte PolicyReply = 0xCB, IpEnd = 0xCC;

    // Send a normal/idle close only to hosts that negotiated the new capability.
    private static async Task FinishIp(IpChannel channel, bool idle)
    {
        try { await channel.Write([IpEnd, (byte)(idle ? 1 : 0)], true); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally { channel.Dispose(); }
    }

    private void RequestFrame(Call current)
    {
        current.Requested.Enqueue(Environment.TickCount64);
        // A 0.2.2 host accepts this as a normal frame request and never
        // receives new control messages it would mistake for input.
        if (current.Modern && !current.CaptureOptions)
        {
            current.CaptureOptions = true;
            _ = SendInputPacket(current, DesktopInput.CaptureOptions.Encode());
        }
        else if (!current.VideoOptions && current.Window.ActiveMode != null)
        {
            // v0.2.3 treats this as a normal frame. Only show the button after a reply.
            current.VideoOptions = true;
            _ = SendInputPacket(current, DesktopInput.VideoOptions.Encode());
        }
        else if (current.Modern && !current.StreamOptions)
        {
            current.StreamOptions = true;
            _ = SendInputPacket(current, DesktopInput.StreamOptions.Encode());
        }
        else if (current.Modern && !current.Diagnostics)
        {
            // Old peers treat this capability request as a regular frame.
            current.Diagnostics = true;
            _ = SendInputPacket(current, DesktopInput.Diagnostics.Encode());
        }
        else if (current.Modern && !current.PolicyOffered && !current.ViewOnly)
        {
            current.PolicyOffered = true;
            _ = SendInputPacket(current, PolicyProbe.Encode());
        }
        else if (current.Modern && !current.KeyboardOptions)
        {
            current.KeyboardOptions = true;
            _ = SendInputPacket(current, DesktopInput.KeyboardOptions.Encode());
        }
        else if (current.AllowsSound && current.Modern && !current.SoundOffered && current.Window.HasFrame)
        {
            current.SoundOffered = true;
            _ = SendInputPacket(current, DesktopInput.SoundOptions.Encode());
        }
        // Negotiate deferred copy before exposing either clipboard direction.
        // An older host treats the request as a normal frame; probe legacy modes next.
        else if (!current.ViewOnly && current.Modern && !current.BatchOffered && current.Window.HasFrame)
        {
            current.BatchOffered = true;
            _ = SendInputPacket(current, PasteWire.BatchProbe.Encode());
        }
        else if (!current.ViewOnly && current.Modern && !current.ListOffered && !current.ListReady && current.Window.HasFrame)
        {
            current.ListOffered = true;
            _ = SendInputPacket(current, PasteWire.ListProbe.Encode());
        }
        else if (!current.ViewOnly && current.Modern && !current.PlaceOffered && !current.PlaceReady && current.Window.HasFrame)
        {
            current.PlaceOffered = true;
            _ = SendInputPacket(current, PasteWire.PlaceProbe.Encode());
        }
        else if (!current.ViewOnly && current.Modern && !current.PasteOffered && !current.PasteReady && current.Window.HasFrame)
        {
            current.PasteOffered = true;
            _ = SendInputPacket(current, PasteWire.Probe.Encode());
        }
        else if (current.PasteReady && !current.CopyOffered && !current.CopyReady && !current.ViewOnly)
        {
            current.CopyOffered = true;
            _ = SendInputPacket(current, PasteWire.CopyProbe.Encode());
        }
        else if (current.CopyReady && !current.TreeOffered && !current.PlaceReady && !current.ViewOnly)
        {
            current.TreeOffered = true;
            _ = SendInputPacket(current, PasteWire.TreeProbe.Encode());
        }
        else if (!current.Direct && current.Pipeline && !current.RelayOffered)
        {
            // A previous host interprets this as an ordinary JPEG request.
            current.RelayOffered = true;
            _ = SendPacket(current, DesktopInput.RelayOptions.Encode());
        }
        else if (current.Modern && !current.SettingsOffered)
        {
            current.SettingsOffered = true;
            _ = SendInputPacket(current, VideoSettings.Probe.Encode());
        }
        else if (current.SettingsReady && !current.SizeOffered)
        {
            current.SizeOffered = true;
            _ = SendInputPacket(current, VideoSettings.SizeProbe.Encode());
        }
        else if (current.SettingsReady && (current.Direct || current.RelayReady))
        {
            current.VideoRequested = true;
            var settings = current.Window.Selection;
            if (current.DecodeLimit < 3840 &&
                settings.OutputWidth(3840, !current.Direct, current.Direct ? 0 : current.Relay.Level) > current.DecodeLimit)
                settings = settings with { Resolution = current.DecodeLimit == 2560 ? VideoResolution.Qhd : VideoResolution.FullHd };
            if (current.DisableVideo) settings = settings with { Codec = VideoCodec.Jpeg };
            else if (current.DisableHevc && settings.Codec is VideoCodec.Hevc or VideoCodec.Auto)
                settings = settings with { Codec = VideoCodec.Avc };
            _ = SendInputPacket(current, settings.Request(current.Direct ? 0 : current.Relay.Level, current.DecodeMs).Encode());
        }
        else if (!current.Direct && current.RelayReady)
        {
            current.VideoRequested = true;
            ushort feedback = current.DisableVideo ? ushort.MaxValue :
                (ushort)((current.Relay.Level << 8) | current.DecodeMs);
            _ = SendPacket(current, new DesktopInput(DesktopAction.Frame, RelayVideo.Feedback, feedback).Encode());
        }
        else if (current.Modern && current.Direct)
        {
            // Only an explicit, authenticated direct request enables H.264.
            current.VideoRequested = true;
            var feedback = new DesktopInput(DesktopAction.Frame, 0x4D56,
                (ushort)(current.DisableVideo ? 256 : current.DecodeMs));
            _ = SendInputPacket(current, feedback.Encode());
        }
        else _ = SendInputPacket(current, DesktopInput.Next);
    }

    private async Task DisplayFrame(Call current, byte[] data, bool direct)
    {
        try
        {
            if (current.Requested.Count == 0) throw new InvalidDataException();
            var requested = current.Requested.Dequeue();
            int epoch = current.RouteEpoch;
            var begin = Stopwatch.GetTimestamp();
            bool video = (direct || current.RelayReady) && current.VideoRequested && DesktopVideo.IsVideo(data);
            bool hevc = video && DesktopVideo.IsHevc(data);
            if (hevc && !current.SettingsReady) throw new InvalidDataException();
            ImageSource? frame = null;
            int width = video ? DesktopVideo.FrameWidth(data) : 0;
            if (video)
            {
                if (!current.DisableVideo && !(hevc && current.DisableHevc) && width > 0 &&
                    width <= current.DecodeLimit && (width == 1920 || current.SizeReady))
                {
                    current.Decode = current.Window.DecodeVideo(current.Codec, data, width);
                    frame = await current.Decode;
                    current.Decode = null;
                }
            }
            else if (!(data is [0] && current.Window.HasFrame))
                frame = await Task.Run(() => DesktopWindow.Decode(data, direct));
            if (call != current || epoch != current.RouteEpoch) return;
            current.Activity = Environment.TickCount64;
            long elapsed = current.Activity - requested;
            double decodeMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (video && frame == null)
            {
                // A machine may support HEVC but only at lower resolutions.
                // Ignore larger in-flight packets until a smaller keyframe arrives.
                if (width > 1920 && current.SizeReady)
                    current.DecodeLimit = Math.Min(current.DecodeLimit, width == 3840 ? 2560 : 1920);
                else if (hevc) current.Window.HevcDecodeFailed = current.DisableHevc = true;
                else current.Window.VideoDecodeFailed = current.DisableVideo = true;
            }
            else
            {
                current.DecodeMs = 0;
                if (frame != null)
                {
                    current.DecodeMs = Math.Clamp((int)Math.Ceiling(decodeMs), 0, 255);
                    current.Window.MeasureVideo(video ? data : null,
                        video ? Stopwatch.GetElapsedTime(begin, current.Codec.DecodeCompleted).TotalMilliseconds : decodeMs, begin);
                }
                current.Window.Display(frame, elapsed, data.Length);
                if (current.FirstFrame is { } first && current.Window.HasFrame && call == current)
                {
                    current.FirstFrame = null;
                    first();
                }
                if (video) current.Window.NotifyVideo(data, current.Codec);
            }
            // Drain any outstanding relay request before the LAN switch.
            if (!direct && current.Connected)
            {
                if (current.Requested.Count != 0) return;
                current.SwitchRequested = true;
                _ = SendPacket(current, [DesktopLan.Switch]);
                ActivateLan(current);
            }
            int depth = current.Direct ? current.DirectDepth : current.SettingsReady && video && frame != null ?
                current.Relay.ObserveStream(current.Window.Selection, elapsed, DesktopVideo.ServiceTime(data), current.DecodeMs,
                    hevc, width, data[4] == 1) :
                current.RelayReady ?
                current.Relay.Observe(elapsed, data.Length, video && !current.SettingsReady, current.DecodeMs) :
                RelayDepth(current.Pipeline, elapsed, data.Length);
            int missing = depth - current.Requested.Count;
            var route = current.Lan;
            for (int i = 0; i < missing && call == current && route == current.Lan; ++i)
                RequestFrame(current);
        }
        catch { if (call == current) EndDesktop(message: "無法顯示遠端畫面，已停止連線。"); }
    }

    // A second request hides one network round trip on a moving desktop.
    // Slow links, large images, idle desktops and previous versions stay at one.
    internal static int RelayDepth(bool enabled, long elapsed, int size) =>
        enabled && elapsed is >= 85 and <= 240 && size is > 1 and <= 180 * 1024 ? 2 : 1;

    private bool CanShare(Call current) =>
        call == current && !current.Viewer && current.Permissions.Screen && CanUseDesktop && (current.Ip != null || (current.Quick || AcceptPersonalControl) &&
        (!current.PasswordAccess || ((current.Once || QuickIdentity.Credential != null) && !QuickIdentity.Paused))) &&
        HostControlsAvailable && current.Surface is { Available: true };

    private void ProcessControl(Call current, byte[] data, int copyId = 0)
    {
        if (!CanShare(current)) { EndDesktop(); return; }
        var input = DesktopInput.Decode(data);
        if (input.Action != DesktopAction.Frame)
        {
            if (current.ViewOnly) return;
            current.InputAt = Environment.TickCount64;
            if (!current.Presented || (input.Action == DesktopAction.Text && !current.Modern)) return;
            if (input.ExtendedKey && !current.KeyboardOptions) return;
            if (current.Receiving is { } paste &&
                input.Action is DesktopAction.Down or DesktopAction.KeyDown or DesktopAction.Text)
                paste.Target = 0;
            var surface = current.Surface!;
            var copy = copyId < 0 && current.CopyReady && surface.ControlHeld && CanPaste(current) &&
                input is { Action: DesktopAction.KeyDown, Value: 67 }
                ? new CopySource(copyId, PasteBoard.Target, PasteBoard.Sequence) : null;
            bool accepted = input.Action == DesktopAction.Release ? surface.Apply(input) :
                !current.WaitingForDisplay && current.PresentedOutput == surface.CapturedOutput && surface.Apply(input);
            if (copyId < 0)
            {
                if (accepted && copy != null && current.Sending == null && current.Receiving == null)
                    _ = SendPaste(current, copy);
                else _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, copyId));
            }
            if (accepted && current.IdleMinutes > 0)
                current.Idle.Input(input, Environment.TickCount64);
            if (current.Diagnostics)
            {
                // Send only the result and device class, never a key or position.
                InputStatus? status = !accepted ? InputStatus.Failed : input == DesktopInput.Reset ? InputStatus.Reset :
                    input.Action switch
                    {
                        DesktopAction.Down or DesktopAction.Wheel => InputStatus.Mouse,
                        DesktopAction.KeyDown or DesktopAction.Text => InputStatus.Keyboard,
                        _ => null
                    };
                long now = Environment.TickCount64;
                if (status is { } result && (result != current.LastInput || now - current.InputReportAt >= 1000 ||
                    input == DesktopInput.Reset))
                {
                    current.LastInput = result;
                    current.InputReportAt = now;
                    _ = SendPacket(current, [DesktopLan.InputReport, (byte)result]);
                }
            }
            // Wake an idle source immediately. During playback an extra grab
            // before the next present would just delay the following frame.
            long stamp = Environment.TickCount64;
            if (!current.Streaming || stamp - current.LastChange >= 300)
            {
                current.LastCapture = 0;
                current.Wake?.TrySetResult();
            }
            current.LastChange = stamp;
            return;
        }
        if (input == DesktopInput.Negotiate && !current.Presented && !current.Modern)
        {
            current.Modern = true;
            current.HoldingFirst = true;
            current.Activity = Environment.TickCount64;
            _ = SendPacket(current, [DesktopLan.Hello]);
            _ = WaitForInvitation(current);
            return;
        }
        if (current.Modern && input == DesktopInput.CaptureOptions) current.CaptureOptions = true;
        if (current.CaptureOptions && input == DesktopInput.VideoOptions) current.VideoOptions = true;
        if (current.Modern && !current.Pipeline && input == DesktopInput.StreamOptions)
        {
            current.Pipeline = true;
            _ = SendPacket(current, [DesktopLan.Pipeline]);
        }
        if (current.Modern && !current.PeerPolicy && input == PolicyProbe)
        {
            current.PeerPolicy = true;
            _ = SendPacket(current, [PolicyReply, current.Permissions.Flags]);
        }
        if (current.Modern && !current.ViewOnly && input == DesktopInput.KeyboardOptions)
        {
            current.KeyboardOptions = true;
            _ = SendPacket(current, [DesktopLan.KeyboardReady]);
        }
        if (current.Modern && !current.Diagnostics && input == DesktopInput.Diagnostics)
        {
            current.Diagnostics = true;
            _ = SendPacket(current, [DesktopLan.InputReport, (byte)InputStatus.Ready]);
            if (!current.Direct && current.LastRoute is { } reason)
                _ = SendPacket(current, [DesktopLan.RouteReport, (byte)reason]);
        }
        if (current.AllowsSound && current.Modern && !current.SoundOffered && input == DesktopInput.SoundOptions)
        {
            current.SoundOffered = true;
            _ = SendPacket(current, [SoundAvailable]);
        }
        if (current.Modern && current.Permissions.Clipboard && !current.ViewOnly && !current.PasteReady && input == PasteWire.Probe)
        {
            current.PasteReady = true;
            _ = SendPacket(current, [PasteWire.Marker, (byte)PasteKind.Ready]);
        }
        if (current.PasteReady && !current.ViewOnly && !current.CopyReady && input == PasteWire.CopyProbe)
        {
            current.CopyReady = true;
            _ = SendPacket(current, [PasteWire.Marker, (byte)PasteKind.CopyReady]);
        }
        if (current.Modern && current.Permissions.Clipboard && !current.ViewOnly && (input == PasteWire.ListProbe || input == PasteWire.BatchProbe))
        {
            if (input == PasteWire.BatchProbe) current.BatchReady = true;
            current.ListReady = current.PasteReady = current.CopyReady = current.PlaceReady = current.TreeReady = true;
            _ = SendPacket(current, [PasteWire.Marker, (byte)(input == PasteWire.BatchProbe ? PasteKind.BatchReady : PasteKind.ListReady)]);
        }
        if (current.Modern && current.Permissions.Clipboard && !current.ViewOnly && input == PasteWire.PlaceProbe)
        {
            current.PasteReady = current.CopyReady = current.PlaceReady = current.TreeReady = true;
            _ = SendPacket(current, [PasteWire.Marker, (byte)PasteKind.PlaceReady]);
        }
        if (current.CopyReady && !current.ViewOnly && input == PasteWire.TreeProbe)
        {
            current.TreeReady = true;
            _ = SendPacket(current, [PasteWire.Marker, (byte)PasteKind.TreeReady]);
        }
        if (current.Modern && input == VideoSettings.Probe)
        {
            current.SettingsReady = true;
            _ = SendPacket(current, [VideoSettings.Ready]);
        }
        if (current.SettingsReady && input == VideoSettings.SizeProbe)
        {
            current.SizeReady = true;
            _ = SendPacket(current, [VideoSettings.SizeReady]);
        }
        if (current.SettingsReady && (current.Direct || current.RelayReady) &&
            ((input.X & 0xff00) == VideoSettings.Marker || (current.SizeReady && VideoSettings.Sized(input.X))))
        {
            var options = VideoSettings.Parse(input);
            current.Settings = options;
            current.VideoRequested = options.Codec != VideoCodec.Jpeg;
            current.RelayProfile = input.Y >> 8;
            current.DecodeMs = input.Y & 255;
        }
        if (!current.Direct && current.Pipeline && !current.RelayReady && input == DesktopInput.RelayOptions)
        {
            current.RelayReady = true;
            _ = SendPacket(current, [RelayVideo.Ready]);
        }
        if (!current.Direct && current.RelayReady && input.X == RelayVideo.Feedback)
        {
            current.VideoRequested = input.Y != ushort.MaxValue;
            if (current.VideoRequested)
            {
                int profile = input.Y >> 8;
                if (profile >= RelayVideo.Profiles.Length) throw new InvalidDataException();
                current.RelayProfile = profile;
            }
        }
        if (current.Modern && current.Direct && input.X == 0x4D56 && input.Y <= 256)
        {
            current.VideoRequested = input.Y < 256;
            current.DecodeMs = input.Y;
        }
        current.Activity = Environment.TickCount64;
        int limit = current.Direct ? current.DirectDepth : current.RelayReady ? current.RelayLimit : current.Pipeline ? 2 : 1;
        if (current.Credits.Count >= limit) throw new InvalidDataException();
        current.Credits.Enqueue(Environment.TickCount64);
        if (!current.Processing) _ = RenderFrames(current);
    }

    private void PauseDisplay(Call current)
    {
        if (current.WaitingForDisplay) return;
        current.WaitingForDisplay = true;
        if (current.Sound != null) SoundFailed(current);
        current.Surface!.DisplayLost();
        current.Previous = null;
    }

    private async Task<bool> WaitForDisplay(Call current)
    {
        var surface = current.Surface!;
        // A virtual output can take longer than four seconds to replace WinDisc.
        // Don't acknowledge input, capture the disconnected screen or reuse
        // a previous image while Windows is switching displays.
        bool Ready() => surface.OutputReady && (current.Presented || display == null ||
            display.Active || display.Failed || MonitorState.Read() is { Physical: true } or { PrimaryVirtual: true });
        if (Ready()) return true;
        PauseDisplay(current);
        long until = Environment.TickCount64 + 8500;
        do
        {
            await Task.Delay(100);
            if (call != current) return false;
            if (!CanShare(current)) { EndDesktop(); return false; }
            if (Ready()) return true;
        } while (Environment.TickCount64 < until);
        EndDesktop(message: "尚未偵測到可用的主螢幕，請確認虛擬顯示器狀態後再連線。");
        return false;
    }

    private async Task SendRelayFrame(Call current, byte[] frame)
    {
        long start = Stopwatch.GetTimestamp();
        if (frame.Length <= RelayVideo.Chunk) await SendPacket(current, frame);
        else
        {
            if (!current.RelayReady) throw new InvalidDataException();
            foreach (var part in RelayVideo.Split(frame))
            {
                if (call != current || current.Direct) return;
                await SendPacket(current, part);
            }
        }
        if (frame.Length > 1) current.WriteMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private async Task RenderFrames(Call current)
    {
        current.Processing = true;
        try
        {
            Task previousWrite = Task.CompletedTask;
            while (call == current && current.Credits.Count > 0)
            {
                bool direct = current.Direct;
                int epoch = current.RouteEpoch;
                var codec = current.Codec;
                if (current.EncoderEpoch != epoch)
                {
                    // A dropped TCP write can leave an unsent reference frame.
                    // Restart with a keyframe on the new route.
                    codec.Dispose();
                    current.EncoderEpoch = epoch;
                    if (direct) codec.Rate.Start(current.Selected.Mbps, current.Selected.Routed);
                }
                codec.Configure(current.Settings);
                if (!direct) codec.Rate.Relay(current.RelayProfile);
                // Pace from the start of capture, not after each round trip.
                // Wake immediately on input, even if the desktop had been idle.
                // A 24/30 fps player routinely produces no new frame between
                // refreshes. Enter idle only after sustained inactivity.
                var now = Environment.TickCount64;
                int gap = CaptureGap(direct, current.Unchanged, now - current.LastChange);
                if (!current.Streaming && current.Settings is { } jpeg)
                    gap = Math.Max(gap, 1000 / jpeg.MaxFps);
                var delay = gap - (now - current.LastCapture);
                bool paced = current.Streaming && now - current.LastChange < 300;
                if (paced)
                {
                    // Use a rolling deadline. Do not add decoder/network jitter
                    // to every frame period or accumulate a backlog when idle.
                    // WGC waits for the next present on its own. Let that wait
                    // start a little early instead of racing the desktop clock.
                    long lead = Stopwatch.Frequency / 120;
                    delay = current.LastCapture == 0 ? 0 :
                        (current.NextFrame - lead - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                }
                if (delay > 0)
                {
                    current.Wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (direct || paced) await FrameDelay.Wait((int)delay, current.Wake.Task);
                    else await Task.WhenAny(Task.Delay((int)delay), current.Wake.Task);
                    current.Wake = null;
                }
                if (call != current) return;
                if (epoch != current.RouteEpoch) continue;
                if (!CanShare(current)) { EndDesktop(); return; }
                if (!await WaitForDisplay(current)) return;
                if (epoch != current.RouteEpoch) continue;
                current.LastCapture = Environment.TickCount64;
                var stamp = Stopwatch.GetTimestamp();
                long interval = Stopwatch.Frequency / current.Codec.Rate.Fps;
                current.NextFrame = paced && current.LastChange != 0
                    ? Math.Clamp(current.NextFrame + interval, stamp, stamp + 2 * interval)
                    : stamp + interval;
                var mode = current.Mode;
                // Cover standby and hot-plug too: the helper flag can lag
                // the actual output switch. Never consult the viewer's setting.
                bool virtualDisplay = display != null;
                bool highBandwidth = direct && current.Selected.Mbps >= 1000 &&
                    current.LastCapture >= current.CongestedUntil;
                codec.Enabled = (direct || current.RelayReady) && current.VideoRequested && mode == CaptureMode.WGC;
                codec.WriteMs = current.WriteMs;
                // An unchanged frame carries no fresh decode or send timing.
                if (direct && current.Streaming && current.DecodeMs > 0)
                {
                    codec.Rate.Observe(current.DecodeMs, current.WriteMs);
                    current.DecodeMs = 0;
                }
                codec.CaptureStart = Stopwatch.GetTimestamp();
                current.Capture = Task.Run(() => current.Surface!.Capture(direct, mode, virtualDisplay, highBandwidth, codec));
                var image = await current.Capture;
                current.Capture = null;
                // Capture while the preceding frame is being sent. Only one
                // video write can be pending, leaving room for sound and input.
                await previousWrite;
                if (call != current) return;
                if (epoch != current.RouteEpoch) continue;
                if (!CanShare(current)) { EndDesktop(); return; }
                // A null output means the screen changed during capture, not
                // an unchanged frame. Keep the request for the new display.
                var output = current.Surface!.CapturedOutput;
                if (output == null || (image.Length == 0 &&
                    (current.WaitingForDisplay || output != current.PresentedOutput)))
                {
                    PauseDisplay(current);
                    continue;
                }
                if (current.PresentedOutput != output)
                {
                    if (current.Presented && !current.WaitingForDisplay) current.Surface.Release();
                    current.PresentedOutput = output;
                    current.Previous = null;
                }
                current.WaitingForDisplay = false;
                if (current.Modern && current.Protected != current.Surface!.ProtectedContent)
                {
                    current.Protected = current.Surface.ProtectedContent;
                    if (current.Protected && current.Sound != null) SoundFailed(current);
                    _ = SendPacket(current, [DesktopLan.Protection, (byte)(current.Protected ? 1 : 0)]);
                }
                if (current.Protected) current.Mode = mode;
                if (current.VideoOptions && current.ReportedVideo != current.Surface!.Video)
                {
                    current.ReportedVideo = current.Surface.Video;
                    _ = SendPacket(current, [DesktopLan.VideoReport, (byte)current.ReportedVideo.Value]);
                }
                if (current.CaptureOptions && mode == current.Mode && current.Reported != current.Surface!.ActiveMode)
                {
                    current.Reported = current.Surface.ActiveMode;
                    _ = SendPacket(current, [DesktopLan.CaptureStatus, (byte)mode, (byte)current.Reported.Value]);
                }
                // Interdependent access units must always be delivered in order.
                if (image.Length != 0) current.Streaming = DesktopVideo.IsVideo(image);
                bool unchanged = current.Presented &&
                    (image.Length == 0 || (!current.Streaming && image.AsSpan().SequenceEqual(current.Previous)));
                if (image.Length != 0) current.Previous = current.Streaming ? null : image;
                current.Presented = true;
                current.Unchanged = unchanged;
                if (!unchanged) current.LastChange = Environment.TickCount64;
                byte[] payload = unchanged ? [0] : image;
                long arrived = current.Credits.Dequeue();
                if (!direct && current.SettingsReady && current.Streaming && payload.Length >= DesktopVideo.Header)
                    DesktopVideo.SetServiceTime(payload, Environment.TickCount64 - arrived);
                previousWrite = direct ? SendLocal(current, payload) : SendRelayFrame(current, payload);
                if (current.Credits.Count == 0 || (!direct && !current.RelayReady)) await previousWrite;
            }
        }
        catch { if (call == current) EndDesktop(message: "無法分享桌面，已停止連線。"); }
        finally { current.Processing = false; }
    }

    internal static int CaptureGap(bool direct, bool unchanged, long quietMs) =>
        unchanged && quietMs >= 300 ? (direct ? 45 : 100) :
        direct ? (unchanged ? 7 : 16) : 55;
}
