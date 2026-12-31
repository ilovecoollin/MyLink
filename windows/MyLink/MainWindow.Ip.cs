using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using Recent = MyLink.RecentConnections.Entry;

namespace MyLink;

public partial class MainWindow
{
    private CancellationTokenSource? ipDial, ipListen;
    private readonly List<TcpListener> listeners = [];
    private X509Certificate2? ipCertificate;
    private bool ipChecking, ipFailed;
    private LanAddress[] bound = [];
    private string listenerIssue = "";

    private void StopIpReceiver(bool failed = false)
    {
        ipFailed = failed;
        ipRefresh.Stop();
        ipListen?.Cancel();
        ipListen?.Dispose();
        ipListen = null;
        foreach (var listener in listeners) listener.Stop();
        listeners.Clear();
        ipCertificate?.Dispose();
        ipCertificate = null;
        bound = [];
        listenerIssue = "";
        if (call is { Ip:not null, Viewer:false }) EndDesktop(message: "已停止接收 IP 直連。");
    }

    private void CloseIp()
    {
        ipDial?.Cancel();
        StopIpReceiver();
    }

    private void RefreshListeners()
    {
        if (!featuresReady) return;
        var receiver = Features.Value.Receiver;
        if (ipEnabled && receiver != null && !ipFailed)
        {
            try
            {
                var addresses = LocalNetworks();
                // Do not drop a session just because Wi-Fi renegotiated its speed.
                if (!bound.Select(n => n.Address).ToHashSet().SetEquals(addresses.Select(n => n.Address)) ||
                    listeners.Count == 0 ||
                    (listeners.Count < addresses.Length && call?.Ip == null && !ipChecking))
                {
                    StopIpReceiver();
                    if (addresses.Length > 0)
                    {
                        ipCertificate = IpReceiver.Open(receiver.Certificate);
                        ipListen = new();
                        foreach (var local in addresses)
                        {
                            var listener = new TcpListener(local.Address, receiver.Port) { ExclusiveAddressUse = true };
                            try
                            {
                                listener.Start(4);
                                listeners.Add(listener);
                                _ = ListenIp(listener, local, ipCertificate, receiver, ipListen.Token);
                            }
                            catch (SocketException)
                            {
                                listener.Stop();
                                listenerIssue = $"部分位址無法接收。請確認 TCP {receiver.Port} 未被占用。";
                            }
                        }
                        bound = addresses;
                    }
                    else listenerIssue = "找不到私有 IPv4 網卡，恢復網路後會自動重試。";
                }
            }
            catch
            {
                StopIpReceiver();
                listenerIssue = "無法啟動接收，請檢查網卡或重新設定密碼。";
            }
            ipRefresh.Start();
        }
        if (ipEnabled && receiver != null && !ipFailed && !busy && IsLoaded && !configuringDisplay &&
            (OnHome || ConnectionPage)) ConfigureDisplay();
        string[] addressesNow = listeners.Select(l => (IPEndPoint)l.LocalEndpoint)
            .Select(ep => new IpTarget(ep.Address, ep.Port).ToString()).ToArray();
        if (IpList.ItemsSource is not string[] old || !old.SequenceEqual(addressesNow))
        {
            IpList.ItemsSource = addressesNow;
            if (addressesNow.Length > 0) IpList.SelectedIndex = 0;
        }
        IpAddresses.Visibility = VisibleIf(addressesNow.Length != 0);
        string status = ipFailed ? "無法儲存驗證狀態，已停止接收。請檢查檔案權限後重設密碼。" :
            receiver == null ? "只連出，不接受連入。開啟接收時需先設定專用密碼。" :
            Features.Value.Locked ? AccessLocked : addressesNow.Length == 0 ? listenerIssue :
            $"正在接收 · TCP {receiver.Port}　{listenerIssue}".TrimEnd();
        IpHostButton.Content = receiver == null ? "設定 IP 接收" : addressesNow.Length > 0 && !Features.Value.Locked ? "IP 接收設定" : "檢查 IP 接收";
        IpHostButton.ToolTip = status;
        ListenerInfo.Text = status;
        string[] homeAddresses = addressesNow;
        if (ipEnabled && receiver == null)
        {
            try { homeAddresses = LocalNetworks().Where(n => n.Host).Select(n => n.Address.ToString()).Distinct().ToArray(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { homeAddresses = []; }
            ipRefresh.Start();
        }
        if (HomeIp.ItemsSource is not string[] before || !before.SequenceEqual(homeAddresses))
        {
            var selected = HomeIp.SelectedItem as string;
            HomeIp.ItemsSource = homeAddresses;
            HomeIp.SelectedItem = homeAddresses.Contains(selected) ? selected : homeAddresses.FirstOrDefault();
        }
        CopyHomeIp.IsEnabled = homeAddresses.Length > 0;
        HomeIp.Visibility = VisibleIf(homeAddresses.Length > 1);
        SingleIp.Visibility = VisibleIf(homeAddresses.Length == 1);
        bool receiving = addressesNow.Length > 0 && !Features.Value.Locked;
        IpSummary.Text = receiver == null ? "●  IP 直連 · 僅連出" : receiving ? "●  IP 直連 · 接收中" : status;
        IpSummary.Foreground = receiving ? System.Windows.Media.Brushes.SeaGreen : System.Windows.Media.Brushes.SlateGray;
        RefreshFeatures();
    }

    private bool IpAvailable(IpReceiver receiver) => !SafetyOpen && Policy.Screen && ipEnabled && !ipFailed && !savingIp && IpSetup.Visibility != Visibility.Visible && !busy &&
        IsLoaded && IsEnabled && (OnHome || ConnectionPage) && !EditingAccess && !configuringDisplay &&
        ipDial == null && call == null && invitation == null && !EditingDevice &&
        ReferenceEquals(receiver, Features.Value.Receiver);

    private bool IpAuthorized(Call active) => ipEnabled && (active.Viewer ||
        (!ipFailed && ipListen != null && Features.Value.Receiver != null));

    private async Task ListenIp(TcpListener listener, LanAddress local, X509Certificate2 cert,
        IpReceiver receiver, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!token.IsCancellationRequested)
                {
                    listeners.Remove(listener);
                    listener.Stop();
                }
                return;
            }
            if (ipChecking || client.Client.RemoteEndPoint is not IPEndPoint peer ||
                !IpTarget.Allowed(local, peer.Address) || token.IsCancellationRequested)
            {
                client.Dispose();
                continue;
            }

            ipChecking = true;
            IpChannel? channel = null;
            bool transferred = false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                channel = new(client, local);
                if (!await channel.Accept(cert, receiver, Features,
                    () => !deadline.IsCancellationRequested && IpAvailable(receiver), deadline.Token))
                {
                    if (channel.Refusal != null)
                        LogAttempt(peer.Address.ToString(), false, "IP 直連", channel.Refusal);
                    continue;
                }
                if (deadline.IsCancellationRequested || !IpAvailable(receiver)) continue;
                if (MenuOpen) CloseFeatures(this, new RoutedEventArgs());
                BeginIp(channel, peer.Address.ToString(), false, null);
                transferred = true; // the call now owns both streams and the socket
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A broken peer must not take down other listeners. Storage
                // failures, on the other hand, must stop password attempts.
                if (ex is IpStorageError) { StopIpReceiver(failed: true); RefreshListeners(); }
            }
            finally
            {
                ipChecking = false;
                if (!transferred)
                {
                    channel?.Dispose();
                    client.Dispose();
                }
            }
        }
    }

    private void IpMessage(string message)
    {
        if (OnHome) AssistInfo.Text = message;
        else Notice(message);
    }

    private void BeginIp(IpChannel channel, string address, bool viewer, byte[]? remember)
    {
        var peer = new Device(Guid.NewGuid(), address, "desktop", 0, true, false);
        try
        {
            var active = StartDesktop(Guid.NewGuid(), peer, viewer, password: true, ip: channel);
            if (viewer)
                active.FirstFrame = () => RememberConnection(address, true, remember, channel.Fingerprint);
            RefreshAssist();
            IpMessage($"IP 直連 · {address}　已驗證並加密。");
            ReadyDesktop(active, 30);
        }
        catch
        {
            if (call?.Ip == channel) EndDesktop(false);
            throw;
        }
    }

    private async void DialIp(Recent? recent)
    {
        if (!OnHome || !ipEnabled || ipDial != null || busy || MenuOpen || call != null ||
            invitation != null || EditingAccess || EditingDevice) return;
        if (!IpTarget.TryParse(AssistInput.Text, out var destination))
        {
            IpMessage("請輸入私有 IPv4，例如 192.168.1.100。自訂連接埠請使用 IP:連接埠（1024–65535）。");
            return;
        }
        var address = destination.ToString();
        var remember = recent?.Remembered == true || RememberAccess.IsChecked == true;
        if (recent != null && (address != recent.Number || !recent.IsIp)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        ipDial = timeout;
        IpChannel? channel = null;
        TcpClient? client = null;
        try
        {
            var local = destination.Source(LocalNetworks());
            var history = QuickIdentity.Recents.Items.FirstOrDefault(e => e.Number == address);
            if (recent != null && recent != history) throw new ClientError("連線紀錄已變更，請重新選取。");
            using var password = recent is { Remembered:true }
                ? RecentConnections.Open("IP/" + recent.Pin, recent) : AccessPassword.SecurePassword;
            if (password.Length == 0) throw new ClientError("請輸入對方的 IP 直連密碼。");
            AccessPassword.Clear();
            RememberAccess.IsChecked = false;
            RefreshAssist();
            IpMessage($"正在連線至 {address}…");
            client = new TcpClient(new IPEndPoint(local.Address, 0));
            await client.ConnectAsync(destination.Address, destination.Port, timeout.Token);
            channel = new(client, local);
            IpMessage($"正在核對 {address} 的裝置與密碼…");
            await channel.Authenticate(password, history?.Pin, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (!OnHome || !ipEnabled || !IsLoaded || ipDial != timeout || call != null || invitation != null) return;
            var secret = remember ? RecentConnections.Protect("IP/" + channel.Fingerprint, address, password) : null;
            BeginIp(channel, address, true, secret);
            channel = null;
            client = null;
        }
        catch (IpPasswordRejected)
        {
            LogAttempt(address, true, "IP 直連", BadPassword);
            if (recent?.Remembered == true)
            {
                try { QuickIdentity.Recents.Forget(address); }
                catch { Notice("無法清除原密碼，請手動忘記密碼。", true); }
            }
            IpMessage("IP 直連密碼不正確，請重新輸入。連續錯誤 5 次將暫停 5 分鐘。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (client != null) LogAttempt(address, true, "IP 直連",
                ex is OperationCanceledException ? ipDial != timeout ? "已取消" : "連線逾時" : NotAccepted);
            IpMessage(ex switch
            {
                ClientError => ex.Message,
                OperationCanceledException => ipDial != timeout ? "已取消 IP 直連。" :
                    $"IP 直連逾時。請確認跨網段路由與防火牆允許 TCP {destination.Port}。",
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                    $"對方拒絕連線。請確認已開啟接收 IP 直連且連接埠為 {destination.Port}。",
                SocketException => "無法到達對方。請檢查 IP、私有網路路由與防火牆。",
                AuthenticationException or CryptographicException => "無法驗證裝置或讀取已儲存的密碼，已停止連線。",
                _ => "無法建立 IP 直連。請確認對方已更新 MyLink、未忙碌且允許接收。"
            });
        }
        finally
        {
            channel?.Dispose();
            client?.Dispose();
            if (ipDial == timeout) ipDial = null;
            if (IsLoaded) RefreshAssist();
        }
    }
}
