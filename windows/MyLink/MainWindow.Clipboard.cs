using System.Buffers.Binary;
using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    internal IDesktopClipboard PasteBoard { get; init; } = new WindowsClipboard();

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
        public bool Finishing;
        public readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(PasteWire.Batch + 1);
        public readonly CancellationTokenSource Stop = new();
    }

    private void SetupPaste(Call current)
    {
        var window = current.Window;
        if (current.ViewOnly) return;
        window.ClipboardVersion = () => PasteBoard.Sequence;
        window.PasteRequested = () => _ = SendPaste(current);
        window.StopPaste = () =>
        {
            if (current.Sending is { Finishing: false } sending) sending.Stop.Cancel();
        };
    }

    private static void AbortPaste(Call current)
    {
        current.Sending?.Stop.Cancel();
        current.Receiving?.Stop.Cancel();
        current.Receiving = null;
    }

    private async Task SendPaste(Call current)
    {
        if (call != current || !current.Ready || current.ViewOnly || !current.Viewer || !current.PasteReady ||
            !current.Window.HasFrame || current.Sending != null || !CanUseDesktop) return;
        var sending = current.Sending = new PasteSender(++current.PasteId);
        var token = sending.Stop.Token;
        int limit = (current.Direct ? PasteWire.Direct : PasteWire.Relay) - PasteWire.Header;
        int sent = 0, lastPercent = -1;
        long bytes = 0, total = 0;
        bool started = false, completed = false;
        var window = current.Window;

        async Task<PasteKind> Reply()
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(20));
            return await sending.Replies.Reader.ReadAsync(wait.Token);
        }

        async Task Send(byte[] packet)
        {
            token.ThrowIfCancellationRequested();
            if (call != current || !CanUseDesktop) throw new OperationCanceledException();
            await SendInputPacket(current, packet);
        }

        async Task Part(byte[] packet)
        {
            await Send(packet);
            if (packet[1] == (byte)PasteKind.Data) bytes += packet.Length - PasteWire.Header;
            if (++sent % PasteWire.Batch == 0 && await Reply() != PasteKind.Ack) throw new IOException();
            if (sent % 8 == 0)
            {
                int percent = (int)(bytes * 100 / Math.Max(1, total));
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    window.PasteStatus($"正在傳送剪貼簿內容　{percent}%", true);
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
            window.PasteStatus("正在準備貼上…", true);
            uint version = PasteBoard.Sequence;
            var source = PasteBoard.Read();
            if (version != PasteBoard.Sequence) throw new PasteError("本機剪貼簿已變更，請再按一次 Ctrl+V。");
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
            window.PasteStatus("等待遠端貼上…");
            await Send(PasteWire.Message(PasteKind.Finish, sending.Id));
            var result = await Reply();
            if (result is not (PasteKind.Pasted or PasteKind.Copied)) throw new IOException();
            completed = true;
            if (result == PasteKind.Copied) window.UseRemoteClipboard(version);
            window.PasteStatus(result == PasteKind.Pasted ? "已送出貼上指令" :
                "已放入遠端剪貼簿，請選好位置再按 Ctrl+V。");
        }
        catch (Exception e)
        {
            if (call == current)
            {
                window.PasteStatus(e is PasteError ? e.Message :
                    token.IsCancellationRequested ? "已中止傳輸，請視需要重新貼上。" :
                    e is OperationCanceledException ? "等待遠端逾時，請確認貼上結果。" :
                    "無法貼上，請檢查檔案、剪貼簿或遠端磁碟空間。");
            }
        }
        finally
        {
            if (started && !completed && call == current && current.Ready && CanUseDesktop)
                _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, sending.Id));
            current.Sending = null;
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
        if (!current.PasteReady || direct != current.Direct || packet.Length < PasteWire.Header ||
            packet.Length > (direct ? PasteWire.Direct : PasteWire.Relay)) return true;
        int id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(2));
        var kind = (PasteKind)packet[1];
        if (current.Viewer)
        {
            if (current.Sending is { } sending && id == sending.Id && packet.Length == PasteWire.Header)
            {
                if (kind == PasteKind.Failed) sending.Replies.Writer.TryComplete(new IOException());
                else if (kind == PasteKind.Ack || (sending.Finishing && kind is PasteKind.Pasted or PasteKind.Copied))
                    sending.Replies.Writer.TryWrite(kind);
            }
            return true;
        }
        if (kind == PasteKind.Begin)
        {
            if (packet.Length == PasteWire.Header + 12 && current.Receiving == null && CanPaste(current))
            {
                var receiver = current.Receiving = new PasteReceiver(id, PasteBoard.Target, PasteBoard.Sequence);
                _ = ReceiveContents(current, receiver, packet);
            }
            else if (current.Receiving == null) _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, id));
            return true;
        }
        if (current.Receiving is not { } active || active.Id != id || active.Finishing) return true;
        active.Updated = Environment.TickCount64;
        if (kind == PasteKind.Cancel) { active.Stop.Cancel(); current.Receiving = null; return true; }
        if (kind == PasteKind.Finish && packet.Length == PasteWire.Header)
        {
            active.Finishing = true;
            active.Queue.Writer.TryComplete();
        }
        else if (kind is not (PasteKind.File or PasteKind.Data) || !active.Queue.Writer.TryWrite(packet))
            active.Stop.Cancel();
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
                            if (current.Receiving == receiver && CanPaste(current))
                            {
                                if (current.IdleMinutes > 0) current.Idle.Transfer(Environment.TickCount64);
                                _ = SendInputPacket(current, PasteWire.Message(PasteKind.Ack, receiver.Id));
                            }
                            else receiver.Stop.Cancel();
                        }, DispatcherPriority.Background, token);
                    }
                }
                return stage.Complete();
            }, token);
            token.ThrowIfCancellationRequested();
            if (current.Receiving != receiver || !CanPaste(current) || PasteBoard.Sequence != receiver.Sequence) return;
            PasteBoard.Write(content);
            stage.Published();
            result = PasteKind.Copied;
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
