using System.Buffers.Binary;
using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    internal IDesktopClipboard PasteBoard { get; init; } = new WindowsClipboard();

    private sealed record CopySource(int Id, nint Target, uint Sequence);

    private sealed class PasteSender(int id)
    {
        public int Id => id;
        public readonly CancellationTokenSource Stop = new();
        public readonly Channel<PasteKind> Replies = Channel.CreateBounded<PasteKind>(2);
        public bool Finishing;
    }

    private sealed class PasteReceiver(int id, nint target, uint sequence)
    {
        public int Id => id;
        public nint Target = target;
        public uint Sequence => sequence;
        public long Updated = Environment.TickCount64;
        public bool Started, Finishing;
        public long Total, Bytes;
        public int Percent = -1;
        public readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(PasteWire.Batch + 1);
        public readonly CancellationTokenSource Stop = new();
    }

    private void SetupPaste(Call current)
    {
        var window = current.Window;
        if (current.ViewOnly) return;
        window.ClipboardVersion = () => PasteBoard.Sequence;
        window.PasteRequested = () =>
        {
            CancelCopy(current);
            _ = SendPaste(current);
        };
        window.CopyRequested = () =>
        {
            if (!CanReceiveCopy(current) || current.Sending != null) return false;
            CancelCopy(current);
            // Only A can start a transfer. Negative IDs are reserved for B → A.
            int id = -(++current.PasteId);
            current.Receiving = new PasteReceiver(id, 0, PasteBoard.Sequence);
            window.PasteStatus("正在複製遠端內容…", true);
            window.ExpectInput(new(DesktopAction.KeyDown, Value: 67));
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.CopyKey, id));
            return true;
        };
        window.RemoteCopy.Unchecked += (_, _) => CancelCopy(current, "已取消從遠端複製。");
        window.StopPaste = () =>
        {
            if (current.Sending is { Finishing: false } sending) sending.Stop.Cancel();
            else CancelCopy(current, "已取消從遠端複製。");
        };
    }

    private bool CanReceiveCopy(Call current) => call == current && current.Viewer && current.CopyReady &&
        current.Ready && !current.ViewOnly && CanUseDesktop && current.Window.HasFrame &&
        current.Window.RemoteCopy.IsChecked == true;

    private static void DiscardIncoming(Call current)
    {
        if (current.Receiving is not { } receiver) return;
        current.Receiving = null;
        receiver.Stop.Cancel();
        // Once Begin has arrived, ReceiveContents owns disposal.
        if (!receiver.Started) receiver.Stop.Dispose();
    }

    private void CancelCopy(Call current, string? message = null)
    {
        if (!current.Viewer || current.Receiving is not { } receiver) return;
        DiscardIncoming(current);
        if (call != current) return;
        if (message != null) current.Window.PasteStatus(message);
        if (current.Ready && CanUseDesktop)
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, receiver.Id));
    }

    private static void AbortPaste(Call current)
    {
        current.Sending?.Stop.Cancel();
        if (current.Viewer && current.Receiving != null)
            current.Window.PasteStatus("遠端複製已中止，請重新選取再按 Ctrl+C。");
        DiscardIncoming(current);
    }

    // Windows processes the injected Ctrl+C asynchronously. Never return the
    // previous clipboard, or data copied by an unrelated background app.
    private async Task<uint?> WaitForCopy(Call current, CopySource copy, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + 2000;
        while (copy.Target != 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20, token);
            if (!CanPaste(current) || PasteBoard.Target != copy.Target || Environment.TickCount64 >= deadline)
                break;
            uint sequence = PasteBoard.Sequence;
            if (sequence != 0 && sequence != copy.Sequence && PasteBoard.OwnedBy(copy.Target)) return sequence;
        }
        return null;
    }

    private async Task SendPaste(Call current, CopySource? copy = null)
    {
        if (call != current || !current.Ready || current.ViewOnly || !current.PasteReady ||
            current.Sending != null || !CanUseDesktop || current.Viewer != (copy == null) ||
            (current.Viewer ? !current.Window.HasFrame : !current.CopyReady || !CanPaste(current))) return;
        var sending = current.Sending = new PasteSender(copy?.Id ?? ++current.PasteId);
        var token = sending.Stop.Token;
        int limit = (current.Direct ? PasteWire.Direct : PasteWire.Relay) - PasteWire.Header;
        int sent = 0, lastPercent = -1;
        long bytes = 0, total = 0;
        bool started = false, completed = false;
        var window = current.ViewerWindow;
        var failure = PasteKind.Failed;

        async Task<PasteKind> Reply()
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(20));
            return await sending.Replies.Reader.ReadAsync(wait.Token);
        }

        async Task Send(byte[] packet)
        {
            token.ThrowIfCancellationRequested();
            if (call != current || !CanUseDesktop || (copy != null && !CanPaste(current)))
                throw new OperationCanceledException();
            await SendInputPacket(current, packet);
        }

        async Task Part(byte[] packet)
        {
            await Send(packet);
            if (packet[1] == (byte)PasteKind.Data) bytes += packet.Length - PasteWire.Header;
            if (++sent % PasteWire.Batch == 0)
            {
                if (await Reply() != PasteKind.Ack) throw new IOException();
                if (copy != null && current.IdleMinutes > 0) current.Idle.Transfer(Environment.TickCount64);
            }
            if (sent % 8 == 0)
            {
                int percent = (int)(bytes * 100 / Math.Max(1, total));
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    window?.PasteStatus($"正在傳送剪貼簿內容　{percent}%", true);
                }
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
        }

        async Task Transfer(Stream stream, long size)
        {
            while (size > 0)
            {
                int amount = (int)Math.Min(limit, size);
                var packet = PasteWire.Message(PasteKind.Data, sending.Id, amount);
                await stream.ReadExactlyAsync(packet.AsMemory(PasteWire.Header), token);
                await Part(packet);
                size -= amount;
            }
        }

        try
        {
            window?.PasteStatus("正在準備貼上…", true);
            uint version;
            if (copy == null) version = PasteBoard.Sequence;
            else if (await WaitForCopy(current, copy, token) is uint changed) version = changed;
            else { failure = PasteKind.NoSelection; return; }
            token.ThrowIfCancellationRequested();
            var source = PasteBoard.Read();
            if (version != PasteBoard.Sequence || (copy != null &&
                (copy.Target != PasteBoard.Target || !PasteBoard.OwnedBy(copy.Target))))
                throw new PasteError("本機剪貼簿已變更，請再按一次 Ctrl+V。");
            if (source.Text is { } value)
            {
                if (value.Length == 0 || value.Contains('\0')) throw new PasteError("請先在本機複製文字。");
                if (value.Length > PasteWire.MaxText || PasteWire.Utf8.GetByteCount(value) > PasteWire.MaxText)
                    throw new PasteError("一次最多可貼上 4 MiB 文字。");
                using var text = new MemoryStream(PasteWire.Utf8.GetBytes(value));
                total = text.Length;
                started = true;
                await Send(PasteWire.Begin(sending.Id, 0, total));
                await Transfer(text, total);
            }
            else
            {
                var files = await Task.Run(() => InspectFiles(source.Files), token);
                total = files.Sum(f => f.Length);
                started = true;
                await Send(PasteWire.Begin(sending.Id, files.Length, total));
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = await Task.Run(() => new FileStream(file.FullName, FileMode.Open,
                        FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan), token);
                    if (stream.Length != file.Length || File.GetLastWriteTimeUtc(file.FullName) != file.LastWriteTimeUtc)
                        throw new PasteError("來源檔案已變更，請重新複製。");
                    await Part(PasteWire.FileInfo(sending.Id, file.Name, file.Length));
                    await Transfer(stream, file.Length);
                }
            }
            token.ThrowIfCancellationRequested();
            sending.Finishing = true;
            window?.PasteStatus("等待遠端貼上…");
            await Send(PasteWire.Message(PasteKind.Finish, sending.Id));
            var result = await Reply();
            if (result is not (PasteKind.Pasted or PasteKind.Copied)) throw new IOException();
            completed = true;
            if (result == PasteKind.Copied) window?.UseRemoteClipboard(version);
            window?.PasteStatus(result == PasteKind.Pasted ? "已送出貼上指令" :
                "已放入遠端剪貼簿，請選好位置再按 Ctrl+V。");
        }
        catch (Exception e)
        {
            if (call == current && window != null)
            {
                window.PasteStatus(e is PasteError ? e.Message :
                    token.IsCancellationRequested ? "已中止傳輸，請視需要重新貼上。" :
                    e is OperationCanceledException ? "等待遠端逾時，請確認貼上結果。" :
                    "無法貼上，請檢查檔案、剪貼簿或遠端磁碟空間。");
            }
        }
        finally
        {
            if (!completed && call == current && current.Ready && CanUseDesktop)
            {
                if (copy != null && !token.IsCancellationRequested)
                    _ = SendInputPacket(current, PasteWire.Message(failure, sending.Id));
                else if (copy == null && started)
                    _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, sending.Id));
            }
            if (current.Sending == sending) current.Sending = null;
            sending.Stop.Dispose();
        }
    }

    private static FileInfo[] InspectFiles(string[] paths)
    {
        if (paths.Length is 0 or > PasteWire.MaxFiles) throw new PasteError("一次可貼上 1 至 128 個檔案。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = PasteWire.MaxBytes;
        var files = paths.Select(p => new FileInfo(p)).ToArray();
        foreach (var file in files)
        {
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new PasteError("請複製可讀取的檔案，目前不支援資料夾或連結。");
            if (!PasteWire.SafeName(file.Name) || !names.Add(file.Name))
                throw new PasteError("檔名無效或重複，請分次複製。");
            if (file.Length > remaining) throw new PasteError("每次傳送的檔案合計不可超過 2 GiB。");
            remaining -= file.Length;
        }
        return files;
    }

    private bool CanPaste(Call current) => current.PasteReady && !current.ViewOnly && current.Ready &&
        current.Presented && !current.WaitingForDisplay && CanShare(current) &&
        current.PresentedOutput == current.Surface!.CapturedOutput;

    private bool CanReceivePaste(Call current) => current.Viewer ? CanReceiveCopy(current) : CanPaste(current);

    private bool ReceivePaste(Call current, byte[] packet, bool direct)
    {
        if (packet.Length == 0 || packet[0] != PasteWire.Marker) return false;
        if (!current.Modern || current.ViewOnly || !current.Ready || call != current) return true;
        // As with video, the capability reply is always on the signaling channel.
        if (current.Viewer && current.PasteOffered && !direct && packet is [PasteWire.Marker, (byte)PasteKind.Ready])
        {
            current.PasteReady = true;
            current.Window.EnablePaste();
            return true;
        }
        if (current.Viewer && current.CopyOffered && !direct && packet is [PasteWire.Marker, (byte)PasteKind.CopyReady])
        {
            current.CopyReady = true;
            current.Window.EnableCopy();
            return true;
        }
        if (!current.PasteReady || direct != current.Direct || packet.Length < PasteWire.Header ||
            packet.Length > (direct ? PasteWire.Direct : PasteWire.Relay)) return true;
        int id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(2));
        var kind = (PasteKind)packet[1];
        if (id == 0 || (id < 0 && !current.CopyReady)) return true;
        if (current.Viewer == (id > 0))
        {
            // A tagged key-down, never a query for existing clipboard data.
            if (!current.Viewer && kind == PasteKind.CopyKey && packet.Length == PasteWire.Header)
            {
                if (CanPaste(current) && current.Surface!.ControlHeld)
                    ProcessControl(current, new DesktopInput(DesktopAction.KeyDown, Value: 67).Encode(), id);
                else _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, id));
                return true;
            }
            if (current.Sending is { } sending && id == sending.Id && packet.Length == PasteWire.Header)
            {
                if (kind == PasteKind.Cancel && !current.Viewer)
                {
                    current.Sending = null;
                    sending.Stop.Cancel();
                }
                else if (kind == PasteKind.Failed) sending.Replies.Writer.TryComplete(new IOException());
                else if (kind == PasteKind.Ack || (sending.Finishing && kind is PasteKind.Pasted or PasteKind.Copied))
                    sending.Replies.Writer.TryWrite(kind);
            }
            return true;
        }
        // B cannot push unsolicited clipboard data, even with copy negotiated.
        if (current.Viewer)
        {
            if (current.Receiving is not { } pending || pending.Id != id || !CanReceiveCopy(current)) return true;
            if (kind is PasteKind.Failed or PasteKind.NoSelection)
            {
                DiscardIncoming(current);
                current.Window.PasteStatus(kind == PasteKind.NoSelection ?
                    "沒有複製到新內容，請在遠端選取後再按 Ctrl+C。" :
                    "無法複製遠端內容，請選取純文字或一般檔案後重試。");
                return true;
            }
        }
        if (kind == PasteKind.Begin)
        {
            if (packet.Length == PasteWire.Header + 12 && CanReceivePaste(current) &&
                (current.Viewer ? current.Receiving is { Started: false } : current.Receiving == null))
            {
                var receiver = current.Receiving ??= new PasteReceiver(id, PasteBoard.Target, PasteBoard.Sequence);
                receiver.Started = true;
                receiver.Total = BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(PasteWire.Header + 4));
                _ = ReceiveContents(current, receiver, packet);
            }
            else if (current.Receiving == null) _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, id));
            return true;
        }
        if (current.Receiving is not { Started: true } active || active.Id != id || active.Finishing) return true;
        active.Updated = Environment.TickCount64;
        if (kind == PasteKind.Cancel) { DiscardIncoming(current); return true; }
        if (current.Viewer && active.Sequence != PasteBoard.Sequence)
        {
            CancelCopy(current, "已保留本機新複製的內容，遠端複製已取消。");
            return true;
        }
        if (kind == PasteKind.Finish && packet.Length == PasteWire.Header)
        {
            active.Finishing = true;
            active.Queue.Writer.TryComplete();
        }
        else if (kind is not (PasteKind.File or PasteKind.Data) || !active.Queue.Writer.TryWrite(packet))
            active.Stop.Cancel();
        else if (current.Viewer && kind == PasteKind.Data && active.Total > 0)
        {
            active.Bytes += packet.Length - PasteWire.Header;
            int percent = (int)Math.Min(100, active.Bytes * 100 / active.Total);
            if (percent != active.Percent)
            {
                active.Percent = percent;
                current.Window.PasteStatus($"正在複製到本機　{percent}%", true);
            }
        }
        return true;
    }

    private async Task ReceiveContents(Call current, PasteReceiver receiver, byte[] begin)
    {
        var token = receiver.Stop.Token;
        var result = PasteKind.Failed;
        try
        {
            string root = PasteBoard.Cache;
            // Disk I/O stays off the dispatcher. At most one batch is in flight.
            using var stage = await Task.Run(() => new PasteStaging(root, begin.AsSpan(PasteWire.Header)), token);
            var content = await Task.Run(async () =>
            {
                int parts = 0;
                await foreach (var packet in receiver.Queue.Reader.ReadAllAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    stage.Append((PasteKind)packet[1], packet.AsSpan(PasteWire.Header));
                    if (++parts % PasteWire.Batch == 0)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (current.Receiving == receiver && CanReceivePaste(current))
                            {
                                if (!current.Viewer && current.IdleMinutes > 0) current.Idle.Transfer(Environment.TickCount64);
                                _ = SendInputPacket(current, PasteWire.Message(PasteKind.Ack, receiver.Id));
                            }
                            else receiver.Stop.Cancel();
                        }, DispatcherPriority.Background, token);
                    }
                }
                return stage.Complete();
            }, token);
            token.ThrowIfCancellationRequested();
            if (current.Receiving != receiver || !CanReceivePaste(current) || PasteBoard.Sequence != receiver.Sequence) return;
            PasteBoard.Write(content);
            stage.Published();
            result = PasteKind.Copied;
            if (current.Viewer)
            {
                // Only publish on A. Never inject a shortcut into a local app.
                current.Window.UseRemoteClipboard(PasteBoard.Sequence);
                return;
            }
            if (receiver.Target != 0 && PasteBoard.Target == receiver.Target && current.Receiving == receiver &&
                CanPaste(current) && PasteKeys(current.Surface!))
            {
                result = PasteKind.Pasted;
                current.Wake?.TrySetResult();
            }
        }
        catch (Exception) { /* No clipboard contents or local paths in diagnostics. */ }
        finally
        {
            if (current.Receiving == receiver)
            {
                current.Receiving = null;
                if (current.Viewer)
                {
                    current.Window.PasteStatus(result == PasteKind.Copied ?
                        "已複製到本機，可切回本機按 Ctrl+V。" :
                        "未取代本機剪貼簿，請檢查磁碟空間或重新複製。");
                }
                if (call == current && current.Ready && CanUseDesktop)
                    _ = SendInputPacket(current, PasteWire.Message(result, receiver.Id));
            }
            receiver.Stop.Dispose();
        }
    }

    private static bool PasteKeys(IDesktopSurface surface)
    {
        bool control = surface.ControlHeld;
        try
        {
            return (control || surface.Apply(new(DesktopAction.KeyDown, Value: 162))) &&
                surface.Apply(new(DesktopAction.KeyDown, Value: 86));
        }
        finally
        {
            try { surface.Apply(new(DesktopAction.KeyUp, Value: 86)); }
            finally { if (!control) surface.Apply(new(DesktopAction.KeyUp, Value: 162)); }
        }
    }
}
