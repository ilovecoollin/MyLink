using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MyLink;

public partial class MainWindow
{
    private sealed record DesktopSignal(string Type, Guid Id, Guid? Peer, string? Key);

    private sealed class Call(Guid instance, Guid id, Device peer, bool viewer)
    {
        public Guid Id => id;
        public Device Peer => peer;
        public bool Viewer => viewer;
        public DesktopWindow Window { get; } = new(peer.Name, viewer);
        public DesktopCipher Cipher { get; } = new(instance, id, viewer);
        public IDesktopSurface? Surface;
        public readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(1) };
        public long Activity = Environment.TickCount64;
        public bool Ready, Processing, Presented;
        public int Writes;
        public byte[]? Previous;
    }

    private Call? call;
    internal DesktopWindow? RemoteWindow => call?.Window;
    internal Func<IDesktopSurface> CreateSurface { get; init; } = () => new WindowsSurface();
    internal event Action<DesktopWindow>? OpeningDesktop;

    private void ConfigureDesktop()
    {
        bool enrolled = directory!.Devices.Single(d => d.Id == directory.Current).DesktopEnrolled;
        AllowDesktop.Visibility = VisibleIf(service.SupportsDesktop && enrolled);
        AllowDesktop.IsChecked = enrolled && !target!.PauseDesktop;
        DesktopTip.Text = !service.SupportsDesktop ? "使用遠端桌面前，請先更新個人雲端服務。" :
            enrolled ? "雙擊另一台電腦的圖示，即可開啟遠端桌面。" :
            "本機目前只同步裝置清單，尚無遠端控制權限。";
    }

    private void ToggleDesktop(object sender, RoutedEventArgs e)
    {
        if (target == null) return;
        bool pause = AllowDesktop.IsChecked != true;
        if (pause && call is { Viewer: false }) EndDesktop();
        try
        {
            var profile = target with { PauseDesktop = pause };
            store.Save(profile);
            saved = profile;
            Notice(pause ? "已停止接受遠端控制。你仍可控制其他已授權的電腦。" : "已授權的電腦可以操作本機。");
        }
        catch { Notice("無法儲存設定。此變更只在本次執行有效。", true); }
    }

    private bool CanUseDesktop => target != null && service.SupportsDesktop && synced &&
        directory != null && DevicesPage.Visibility == Visibility.Visible &&
        directory.Devices.Any(d => d.Id == directory.Current && d.DeviceControl);

    private void RequestDesktop(Device peer)
    {
        if (call != null) { call.Window.Activate(); return; }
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

    private Call StartDesktop(Guid id, Device peer, bool viewer)
    {
        var current = call = new Call(target!.Instance, id, peer, viewer);
        if (!viewer)
        {
            current.Surface = CreateSurface();
            if (!current.Surface.Available) throw new InvalidOperationException();
        }
        var window = current.Window;
        window.Icon = Icon;
        window.Closed += (_, _) => { if (call == current) EndDesktop(close: false); };
        window.Control += input =>
        {
            if (call == current && current.Viewer && current.Ready && window.HasFrame)
                _ = SendPacket(current, input.Encode());
        };
        OpeningDesktop?.Invoke(window);
        window.Show();
        SystemEvents.SessionSwitch += DesktopSessionChanged;
        SystemEvents.PowerModeChanged += DesktopPowerChanged;
        current.Timer.Tick += (_, _) =>
        {
            if (call != current) return;
            if (Environment.TickCount64 - current.Activity > 10000 ||
                !window.IsVisible || (!viewer && window.WindowState == WindowState.Minimized) ||
                current.Surface?.Available == false)
                EndDesktop(message: "已中斷遠端桌面。");
        };
        current.Timer.Start();
        return current;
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

    private void EndDesktop(bool notify = true, bool close = true, string? message = null)
    {
        if (call is not { } current) return;
        call = null;
        current.Timer.Stop();
        SystemEvents.SessionSwitch -= DesktopSessionChanged;
        SystemEvents.PowerModeChanged -= DesktopPowerChanged;
        current.Surface?.Release();
        current.Cipher.Dispose();
        current.Previous = null;
        if (close) current.Window.Close();
        if (notify) _ = Signal("end", current.Id);
        if (message != null) Notice(message);
    }

    private async Task Signal(string type, Guid id, Guid? peer = null, string? key = null)
    {
        if (target == null) return;
        try
        {
            var signal = JsonSerializer.Serialize(new { type, id, peer, key });
            await service.DesktopSend(target, Encoding.UTF8.GetBytes("desk:" + signal), false);
        }
        catch { if (call?.Id == id) EndDesktop(false, message: "連線已中斷。"); }
    }

    private async Task SendPacket(Call current, byte[] payload)
    {
        if (call != current || !current.Ready || target == null) return;
        if (++current.Writes > 32) { EndDesktop(message: "網路過慢，已停止遠端控制。"); return; }
        try { await service.DesktopSend(target, current.Cipher.Seal(payload), true); }
        catch { if (call == current) EndDesktop(message: "無法傳送資料，已停止遠端控制。"); }
        finally { current.Writes--; }
    }

    private void DesktopMessage(byte[] data, bool binary)
    {
        try
        {
            if (binary)
            {
                if (call is { Ready: true } active && CanUseDesktop)
                    ReceivePacket(active, active.Cipher.Open(data));
                return;
            }
            var msg = JsonSerializer.Deserialize<DesktopSignal>(data.AsSpan(5), JsonSerializerOptions.Web);
            if (msg == null || msg.Id == Guid.Empty) return;
            if (msg.Type == "offer")
            {
                var peer = directory?.Devices.FirstOrDefault(d => d.Id == msg.Peer && d.DeviceControl && d.Online);
                if (call != null || busy || !CanUseDesktop || AllowDesktop.IsChecked != true ||
                    peer == null || peer.Id == directory!.Current || msg.Key == null)
                {
                    _ = Signal("end", msg.Id);
                    return;
                }
                var host = StartDesktop(msg.Id, peer, false);
                host.Cipher.Connect(msg.Key);
                _ = Signal("accept", host.Id, host.Peer.Id, host.Cipher.PublicKey);
                return;
            }
            if (call is not { } current || current.Id != msg.Id) return;
            if (msg.Type != "ready")
            {
                EndDesktop(false, message: msg.Type switch
                {
                    "unavailable" => "無法連線。請確認對方已驗證登入、保持在線且沒有其他控制連線。",
                    "expired" => "本次遠端控制時間已到。需要時可重新連線。",
                    _ => "遠端控制已結束。"
                });
                return;
            }
            if (!CanUseDesktop || current.Ready || current.Peer.Id != msg.Peer) throw new InvalidDataException();
            if (current.Viewer) current.Cipher.Connect(msg.Key!);
            current.Ready = true;
            if (current.Viewer) _ = SendPacket(current, new DesktopInput(DesktopAction.Frame).Encode());
        }
        catch { EndDesktop(message: "無法建立有效的遠端連線，已停止控制。"); }
    }

    // One outstanding frame at a time. Idle screens return a tiny authenticated
    // unchanged marker. A slow link cannot build up a queue of old screenshots.
    private async void ReceivePacket(Call current, byte[] data)
    {
        try
        {
            if (current.Viewer)
            {
                if (current.Processing) throw new InvalidDataException();
                current.Processing = true;
                if (data.Length == 1 && data[0] == 0 && current.Window.HasFrame)
                    await Task.Delay(230);
                else
                {
                    var frame = await Task.Run(() => DesktopWindow.Decode(data));
                    if (call != current) return;
                    current.Window.Display(frame, current.Peer.Name);
                }
                if (call != current) return;
                current.Activity = Environment.TickCount64;
                current.Processing = false;
                await SendPacket(current, new DesktopInput(DesktopAction.Frame).Encode());
                return;
            }

            var surface = current.Surface!;
            var input = DesktopInput.Decode(data);
            if (!current.Window.IsVisible || current.Window.WindowState == WindowState.Minimized ||
                !current.Window.Topmost || AllowDesktop.IsChecked != true || !surface.Available)
                throw new InvalidOperationException();
            if (input.Action != DesktopAction.Frame)
            {
                if (current.Presented) surface.Apply(input);
                return;
            }
            if (current.Processing) throw new InvalidDataException();
            current.Processing = true;
            current.Activity = Environment.TickCount64;
            await Task.Delay(current.Presented ? 135 : 60);
            if (call != current) return;
            if (!current.Window.IsVisible || current.Window.WindowState == WindowState.Minimized ||
                !current.Window.Topmost || AllowDesktop.IsChecked != true) throw new InvalidOperationException();
            var image = await Task.Run(surface.Capture);
            if (call != current) return;
            bool unchanged = current.Previous != null && image.AsSpan().SequenceEqual(current.Previous);
            current.Previous = image;
            current.Presented = true;
            current.Processing = false;
            await SendPacket(current, unchanged ? [0] : image);
        }
        catch { if (call == current) EndDesktop(message: "無法顯示或操作桌面，已安全中斷。"); }
    }
}
