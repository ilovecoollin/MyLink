using System.Text;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    // Controls always travel over the authenticated coordination channel.
    // Opus packets share the current encrypted video route, but never consume
    // video credits. The id prevents late audio after a rapid off/on or failover.
    private const byte SoundAvailable = 0xF1, SoundRequest = 0xF2, SoundReply = 0xF3, SoundData = 0xF4;
    private const byte Started = 1, Unavailable = 2, Blocked = 3;
    private const string Off = "遠端聲音已關閉。開啟後會播放對方預設輸出的所有聲音，包含通知音。";
    internal Func<IDesktopAudio> CreateAudio { get; init; } = () => new WindowsAudio();

    private void CloseSound(Call current)
    {
        var stream = current.Sound;
        current.Sound = null;
        if (stream == null) return;
        if (!current.Viewer) RefreshSharing();
        try { stream.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* lost audio endpoint */ }
    }

    private void ToggleSound(Call current)
    {
        if (call != current || !current.Viewer || !current.AllowsSound || !current.SoundReady || current.SoundBlocked ||
            !current.Ready || !CanUseDesktop || !current.Window.HasFrame) return;
        if (current.Sound != null)
        {
            CloseSound(current);
            current.Window.ShowSound(true, false, Off);
            _ = SendPacket(current, [SoundRequest, 0]);
            return;
        }
        StartSound(current);
    }

    private void StartSound(Call current)
    {
        try
        {
            current.SoundId = (byte)(current.SoundId % 255 + 1);
            var stream = current.Sound = new RemoteSound(true, CreateAudio());
            stream.Play(() => DeviceStopped(current, stream));
            current.Window.ShowSound(true, true, "正在連接遠端播放裝置…");
            _ = SendPacket(current, [SoundRequest, current.SoundId]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { SoundFailed(current); }
    }

    private void DeviceStopped(Call current, RemoteSound stream) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (call == current && current.Sound == stream) SoundFailed(current);
        });

    private void SoundFailed(Call current)
    {
        CloseSound(current);
        if (current.Viewer)
        {
            current.Window.ShowSound(true, false, "本機播放失敗。請檢查音效輸出，再重新開啟聲音。");
            _ = SendPacket(current, [SoundRequest, 0]);
        }
        else _ = SendPacket(current, [SoundReply, current.SoundId, Unavailable]);
    }

    private void BlockSound(Call current)
    {
        if (call != current || current.Viewer || current.Sound == null) return;
        current.SoundBlocked = true;
        CloseSound(current);
        _ = SendPacket(current, [SoundReply, current.SoundId, Blocked]);
    }

    private void ShareSound(Call current, byte id)
    {
        if (id == 0) { CloseSound(current); return; }
        if (current.SoundBlocked)
        {
            _ = SendPacket(current, [SoundReply, id, Blocked]);
            return;
        }
        if (current.Sound != null) return;
        current.SoundId = id;
        if (!current.Presented || !CanShare(current) || current.WaitingForDisplay || current.Protected)
        {
            SoundFailed(current);
            return;
        }
        try
        {
            var stream = current.Sound = new RemoteSound(false, CreateAudio());
            RefreshSharing();
            string name = stream.Capture(data => QueueAudio(current, stream, data),
                () => DeviceStopped(current, stream));
            if (name.Length > 100) name = name[..100];
            StopSound.ToolTip = $"正在分享 {name}。停止後，本次連線無法再次分享聲音。";
            _ = SendPacket(current, [SoundReply, id, Started, .. Encoding.UTF8.GetBytes(name)]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { SoundFailed(current); }
    }

    // Never block the WASAPI thread on a busy UI, network write or disconnect.
    private void QueueAudio(Call current, RemoteSound stream, byte[] data)
    {
        if (Interlocked.Increment(ref current.PendingAudio) > 4)
        {
            Interlocked.Decrement(ref current.PendingAudio);
            return;
        }
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (call != current || current.Sound != stream || current.WaitingForDisplay ||
                    current.Protected || !CanShare(current) || current.Writes >= 8) return;
                await SendInputPacket(current, [SoundData, current.SoundId, .. data]);
            }
            finally { Interlocked.Decrement(ref current.PendingAudio); }
        }, DispatcherPriority.Input);
    }

    private static void ReceiveSoundData(Call current, byte[] packet)
    {
        if (current.Viewer && current.SoundReady && packet.Length is >= 3 and <= RemoteSound.MaxPacket + 2
            && packet[1] == current.SoundId)
            current.Sound?.Enqueue(packet.AsSpan(2));
    }

    private bool ReceiveSound(Call current, byte[] data)
    {
        if (!current.AllowsSound || !current.SoundOffered) return false;
        if (!current.Viewer && data is [SoundRequest, var id])
        {
            ShareSound(current, id);
            return true;
        }
        if (!current.Viewer) return false;
        if (data is [SoundAvailable])
        {
            // SoundOptions is sent only after a frame has been presented.
            // Keep this decision on the call, not the route: a delayed or
            // repeated capability reply can never undo a mute or host stop.
            if (!current.SoundReady)
            {
                current.SoundReady = true;
                if (call == current && current.Ready && !current.SoundBlocked && CanUseDesktop && current.Window.HasFrame)
                    StartSound(current);
            }
            return true;
        }
        if (data[0] == SoundData) { ReceiveSoundData(current, data); return true; }
        if (data[0] != SoundReply) return false;
        if (current.SoundReady && data.Length is >= 3 and <= 403)
        {
            if (data[2] == Blocked)
            {
                current.SoundBlocked = true;
                CloseSound(current);
                current.Window.ShowSound(false, false, "對方已停止分享聲音，本次連線無法再次開啟。");
            }
            else if (data[1] == current.SoundId && current.Sound != null)
            {
                if (data[2] == Started)
                {
                    var name = new string(Encoding.UTF8.GetString(data, 3, data.Length - 3)
                        .Where(c => !char.IsControl(c)).Take(100).ToArray());
                    current.Window.ShowSound(true, true, "遠端聲音已開啟 · " + name);
                }
                else
                {
                    CloseSound(current);
                    current.Window.ShowSound(true, false, "遠端聲音無法使用。請確認對方有可用的預設播放裝置，並重新開啟聲音。");
                }
            }
        }
        return true;
    }
}
