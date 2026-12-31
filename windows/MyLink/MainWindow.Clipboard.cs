using System.Buffers.Binary;
using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    internal IDesktopClipboard PasteBoard { get; init; } = new WindowsClipboard();

    private sealed record CopySource(int Id, nint Target, uint Sequence);

    private const int OfferLifetime = 10 * 60 * 1000;
    private sealed record FileOffer(int Id, nint Target, uint Sequence, PasteContent Files, long Expires);
    private sealed record PendingFiles(int Id, uint Sequence, IDisposable Watch, long Expires, bool Manual = false, int[]? Order = null);

    private readonly record struct PasteReply(PasteKind Kind, long Offset = 0);
    private sealed class PasteSender(int id)
    {
        public int Id => id;
        public readonly CancellationTokenSource Stop = new();
        public readonly Channel<PasteReply> Replies = Channel.CreateBounded<PasteReply>(PasteWire.MaxBatches + 4);
        public bool Interrupted, Tree;
        public long Updated = Environment.TickCount64;
        public bool Finishing;
    }

    private sealed class PasteReceiver(int id, nint target, uint sequence)
    {
        public int Id => id;
        public nint Target = target;
        public string? Destination;
        public int BatchSize, JobId;
        public Guid Batch;
        public FolderGrant? Grant;
        public readonly TaskCompletionSource<PasteKind> Outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public uint Sequence => sequence;
        public long Updated = Environment.TickCount64;
        public long LastReport = Environment.TickCount64;
        public bool Started, Finishing, Tree;
        public volatile bool Interrupted;
        public byte[]? Digest;
        public readonly PasteMeter Meter = new();
        public readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(PasteWire.Batch * PasteWire.MaxBatches + 1);
        public readonly CancellationTokenSource Stop = new();
    }

    private void SetupPaste(Call current)
    {
        var window = current.Window;
        if (current.ViewOnly) return;
        SetupList(current);
        window.ClipboardVersion = () => PasteBoard.Sequence;
        window.PasteRequested = () =>
        {
            if (current.Book.Queue != null) { window.PasteStatus("請先完成或取消傳檔中心的工作。", current.ActiveJob != null); return; }
            if (current.Sending != null || current.Receiving is { Destination: not null }) return;
            CancelCopy(current);
            if (current.LocalOrder.Length > 0 && current.PickSequence == PasteBoard.Sequence)
            {
                if (ResolveOrder(current, current.LocalOrder, false) is not { } picks)
                {
                    ExpirePicks(current, Environment.TickCount64);
                    window.PasteStatus("選取已過期，請重新複製。");
                    return;
                }
                if (current.CenterReady) StartQueue(current, picks, null, true);
                else _ = SendPaste(current, choices: picks);
            }
            else _ = SendPaste(current);
        };
        window.CopyRequested = () =>
        {
            if (current.Book.Queue != null || !CanReceiveCopy(current) || current.Sending != null || current.Receiving is { Destination: not null })
                return false;
            current.LocalOrder = [];
            window.MarkTransfer([]);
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
            if (current.ActiveJob is { } active) ChangeJob(current, active.Pick.Id, "取消");
            else if (current.Sending is { Finishing: false } sending) sending.Stop.Cancel();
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
        receiver.Outcome.TrySetResult(PasteKind.Failed);
        if (!receiver.Started) { receiver.Stop.Dispose(); receiver.Closed.TrySetResult(); }
    }

    private void CancelCopy(Call current, string? message = null)
    {
        if (!current.Viewer) return;
        if (current.Pending is { } pending)
        {
            current.Pending = null;
            pending.Watch.Dispose();
            if (message != null) current.Window.PasteStatus(message);
            current.Window.MarkTransfer([]);
            if (!current.Picks.ContainsKey(pending.Id) && current.Ready && CanUseDesktop && call == current)
                _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, pending.Id));
        }
        if (current.Receiving is not { } receiver) return;
        DiscardIncoming(current);
        if (call != current) return;
        if (message != null) current.Window.PasteStatus(message);
        if (current.Ready && CanUseDesktop)
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, receiver.Id));
    }

    private static void AbortPaste(Call current, bool switching = false)
    {
        current.Source = null;
        if (current.CenterReady && switching)
        {
            if (current.ActiveJob is { } job) job.Switched = true;
            if (current.Sending is { } outgoing)
            {
                outgoing.Interrupted = true;
                outgoing.Stop.Cancel();
                current.Sending = null;
            }
            if (current.Receiving is { } incoming) incoming.Interrupted = true;
            DiscardIncoming(current);
            if (current.ActiveJob != null) current.Window.PasteStatus("正在切換連線，將自動續傳…");
            return;
        }
        if (!current.CenterReady) current.Picks.Clear();
        current.LocalOrder = [];
        current.ViewerWindow?.ClearTransferRows();
        current.Pending?.Watch.Dispose();
        current.Pending = null;
        if (current.Sending is { } sender)
        {
            sender.Interrupted = true;
            sender.Stop.Cancel();
        }
        if (current.Receiving is { } receiver)
        {
            receiver.Interrupted = true;
            current.ViewerWindow?.PasteStatus("複製已中斷，請重新複製同一批內容並貼到原位置續傳。");
        }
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

    private async Task SendPaste(Call current, CopySource? copy = null, FileOffer? pull = null, TransferPick[]? choices = null, TransferJob? job = null)
    {
        if (call != current || !current.Ready || current.ViewOnly || !current.PasteReady ||
            current.Sending != null || !CanUseDesktop || current.Viewer != (copy == null && pull == null) ||
            (current.Viewer ? !current.Window.HasFrame : !current.CopyReady || !CanPaste(current))) return;
        var sending = current.Sending = new PasteSender(copy?.Id ?? pull?.Id ?? ++current.PasteId);
        int epoch = current.RouteEpoch;
        var token = sending.Stop.Token;
        int limit = (current.Direct ? PasteWire.Direct : PasteWire.Relay) - PasteWire.Header;
        int sent = 0, outstanding = 0;
        long total = 0;
        var meter = new PasteMeter { Position = job == null ? null : Position(current), JobId = job?.Pick.Id ?? 0 };
        byte[]? digest = null;
        bool tree = false;
        bool started = false, completed = false, selectionRenamed = false;
        var window = current.ViewerWindow;
        var failure = PasteKind.Failed;

        async Task<PasteReply> Reply()
        {
            while (true)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(20));
                var reply = await sending.Replies.Reader.ReadAsync(wait.Token);
                if (reply.Kind == PasteKind.Verifying) continue;
                if (reply.Kind == PasteKind.NoSpace) throw new PasteSpace();
                if (reply.Kind == PasteKind.Changed) throw new PasteChanged();
                if (reply.Kind == PasteKind.Failed) throw new IOException();
                return reply;
            }
        }

        async Task Send(byte[] packet)
        {
            token.ThrowIfCancellationRequested();
            if (call != current || !CanUseDesktop || (!current.Viewer && !CanPaste(current)))
                throw new OperationCanceledException();
            await SendInputPacket(current, packet);
            sending.Updated = Environment.TickCount64;
            token.ThrowIfCancellationRequested();
        }

        // Keep several acknowledged batches in flight on direct links. Writes
        // remain ordered and small so input, video and sound can interleave.
        var pacing = new PastePacing(current.Direct, current.Direct ? current.Selected.Mbps : 0);
        long yieldAt = Environment.TickCount64 + 8;
        async Task Ack()
        {
            if ((await Reply()).Kind != PasteKind.Ack) throw new IOException();
            outstanding--;
            pacing.Acknowledged();
            if (!current.Viewer && current.IdleMinutes > 0) current.Idle.Transfer(Environment.TickCount64);
        }

        async Task WritePart(byte[] packet)
        {
            long before = Environment.TickCount64;
            await Send(packet);
            long now = Environment.TickCount64;
            if (tree) pacing.Sample(now, current.InputAt, current.CongestedUntil, now - before);
            if (packet[1] == (byte)PasteKind.Data)
                meter.Advance(window, false, packet.Length - PasteWire.Header);
            if (++sent == PasteWire.Batch)
            {
                sent = 0;
                outstanding++;
                int windowSize = tree ? pacing.Window : 1;
                while (outstanding >= windowSize) await Ack();
            }
            if (tree && pacing.GiveWay(packet.Length)) await Task.Delay(2, token);
            if (Environment.TickCount64 >= yieldAt)
            {
                await Dispatcher.Yield(DispatcherPriority.Input);
                yieldAt = Environment.TickCount64 + (pacing.Interactive ? 2 : 8);
            }
        }

        async Task Part(byte[] packet)
        {
            const int slice = 16 * 1024;
            if (!tree || !pacing.Interactive || packet.Length <= slice + PasteWire.Header ||
                packet[1] != (byte)PasteKind.Data)
            {
                await WritePart(packet);
                return;
            }
            for (int i = PasteWire.Header; i < packet.Length; i += slice)
            {
                int size = Math.Min(slice, packet.Length - i);
                var piece = PasteWire.Message(PasteKind.Data, sending.Id, size);
                Buffer.BlockCopy(packet, i, piece, PasteWire.Header, size);
                await WritePart(piece);
            }
        }

        async Task<byte[]> TransferTree(PasteSelection selection)
        {
            var start = PasteWire.Begin(sending.Id, selection.Items.Count, total);
            start[1] = (byte)PasteKind.Tree;
            await Send(start);
            foreach (var item in selection.Items)
            {
                meter.Entry(item.Entry.Parent, item.Entry.Length);
                await Part(item.Entry.Encode(sending.Id));
            }
            while (outstanding > 0) await Ack();
            var resume = await Reply();
            if (resume.Kind != PasteKind.Resume || resume.Offset < 0 || resume.Offset > total)
                throw new InvalidDataException();
            meter.Start(total, resume.Offset);
            if (resume.Offset > 0) window?.PasteStatus("正在核對續傳檔案…", true);
            var packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(PasteWire.Batch)
                { SingleReader = true, SingleWriter = true });
            using var work = CancellationTokenSource.CreateLinkedTokenSource(token);
            var producer = Task.Run(() => selection.Produce(resume.Offset, sending.Id, limit, packets.Writer, work.Token));
            try
            {
                while (await packets.Reader.WaitToReadAsync(token))
                {
                    while (packets.Reader.TryRead(out var packet)) await Part(packet);
                }
                return await producer;
            }
            finally
            {
                work.Cancel();
                if (!producer.IsCompletedSuccessfully)
                    try { await producer; } catch { /* The original transfer error takes precedence. */ }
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
            if (pull != null) version = pull.Sequence;
            else if (copy == null) version = PasteBoard.Sequence;
            else if (await WaitForCopy(current, copy, token) is uint changed) version = changed;
            else { failure = PasteKind.NoSelection; return; }
            token.ThrowIfCancellationRequested();
            var source = choices != null
                ? new PasteContent(null, choices.SelectMany(p => p.Source!.Files.Files).ToArray())
                : pull?.Files ?? PasteBoard.Read();
            if ((choices == null && version != PasteBoard.Sequence) || (copy != null &&
                (copy.Target != PasteBoard.Target || !PasteBoard.OwnedBy(copy.Target))))
                throw new PasteError("本機剪貼簿已變更，請再按一次 Ctrl+V。");
            // Do not send a name, offer, directory manifest or bytes until the host authorizes this type.
            if (!current.Viewer && !(source.Text != null ? current.Permissions.Text : current.Permissions.Export))
                return;
            if (source.Text is { } value)
            {
                if (value.Length == 0 || value.Contains('\0')) throw new PasteError("請先在本機複製文字。");
                if (value.Length > PasteWire.MaxText || PasteWire.Utf8.GetByteCount(value) > PasteWire.MaxText)
                    throw new PasteError("一次最多可貼上 4 MiB 文字。");
                using var text = new MemoryStream(PasteWire.Utf8.GetBytes(value));
                total = text.Length;
                meter.Start(total, 0);
                started = true;
                await Send(PasteWire.Begin(sending.Id, 0, total));
                await Transfer(text, total);
            }
            else if (copy != null && current.PlaceReady)
            {
                if (source.Files.Length == 0) { failure = PasteKind.NoSelection; return; }
                var offer = new FileOffer(copy.Id, copy.Target, version, source, Environment.TickCount64 + OfferLifetime);
                if (current.ListReady)
                {
                    var pick = await Task.Run(() => TransferPick.Snapshot(offer), token);
                    token.ThrowIfCancellationRequested();
                    if (!CanPaste(current) || version != PasteBoard.Sequence || !PasteBoard.OwnedBy(copy.Target) ||
                        current.Picks.ContainsKey(copy.Id)) throw new PasteChanged();
                    AddPick(current, pick);
                    // The next paste or copy can arrive before Send resumes on the dispatcher.
                    current.Sending = null;
                    await Send(pick.Describe());
                }
                else
                {
                    current.Source = offer;
                    current.Sending = null;
                    await Send(PasteWire.Message(PasteKind.Offer, sending.Id));
                }
                completed = true;
                return;
            }
            else if (current.TreeReady)
            {
                if (current.PlaceReady && current.Viewer)
                {
                    // Pin the receiving folder at the key press, before a potentially slow directory walk.
                    started = true;
                    await Send(job == null ? PasteWire.Message(PasteKind.Locate, sending.Id) :
                        JobMessage(PasteKind.CenterLocate, sending.Id, job.Pick.Id, job.Group, !current.Book.Queue!.Located));
                    var reply = await Reply();
                    if (reply.Kind == PasteKind.NotFolder)
                    {
                        if (job != null) job.Result = PasteKind.NotFolder;
                        throw new PasteError("請點一下遠端桌面或檔案總管的資料夾空白處，再按 Ctrl+V。");
                    }
                    if (job != null && reply.Kind is PasteKind.Saved or PasteKind.Renamed)
                    {
                        job.Result = reply.Kind;
                        completed = true;
                        return;
                    }
                    if (reply.Kind != PasteKind.Located) throw new IOException();
                    if (job != null) current.Book.Queue!.Located = true;
                }
                tree = true;
                sending.Tree = true;
                var selection = await Task.Run(() =>
                {
                    var items = PasteSelection.Read(source.Files, token, numberRoots: choices?.Length > 1);
                    if (choices != null) TransferPick.Check(choices, items);
                    return items;
                }, token);
                selectionRenamed = selection.Renamed;
                if (choices is { Length: > 1 }) meter.Groups(choices.Select(p => p.Count).ToArray());
                total = selection.Total;
                started = true;
                digest = await TransferTree(selection);
                while (outstanding > 0) await Ack();
            }
            else
            {
                var files = await Task.Run(() => InspectFiles(source.Files), token);
                total = files.Sum(f => f.Length);
                meter.Start(total, 0);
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
            window?.PasteStatus(tree && current.PlaceReady ? "等待遠端核對檔案…" : "等待遠端貼上…");
            var finish = PasteWire.Message(PasteKind.Finish, sending.Id, digest?.Length ?? 0);
            digest?.CopyTo(finish, PasteWire.Header);
            await Send(finish);
            var result = (await Reply()).Kind;
            if (result is PasteKind.Saved or PasteKind.Renamed && tree && current.PlaceReady)
            {
                completed = true;
                if (job != null) { job.Result = result; return; }
                if (current.Viewer && choices != null)
                {
                    bool original = choices.Length == 1 && choices[0].Source!.Sequence == PasteBoard.Sequence;
                    foreach (var item in choices) RemovePick(current, item.Id);
                    if (original) window!.UseLocalClipboard();
                }
                window?.PasteStatus(SavedMessage(false, choices?.Length ?? 0, result == PasteKind.Renamed || selectionRenamed));
                return;
            }
            if (result is not (PasteKind.Pasted or PasteKind.Copied)) throw new IOException();
            completed = true;
            if (result == PasteKind.Copied) window?.UseRemoteClipboard(version);
            window?.PasteStatus(result == PasteKind.Pasted ? "已送出貼上指令" :
                "已放入遠端剪貼簿，請選好位置再按 Ctrl+V。");
        }
        catch (Exception e)
        {
            if (e is PasteChanged) failure = PasteKind.Changed;
            if (job != null && job.Result != PasteKind.NotFolder)
                job.Result = e is PasteSpace ? PasteKind.NoSpace : failure;
            if (tree && e is OperationCanceledException && !token.IsCancellationRequested) sending.Interrupted = true;
            if (call == current && window != null && job == null)
            {
                window.PasteStatus(e is PasteError ? e.Message :
                    e is PasteChanged ? "來源或續傳內容已變更，請重新複製。" :
                    e is PasteSpace ? "遠端磁碟空間不足，請釋出空間再試。" :
                    sending.Interrupted && tree ? "傳輸已中斷，請重新貼上同一批內容以續傳。" :
                    token.IsCancellationRequested ? "已中止傳輸，請視需要重新貼上。" :
                    e is OperationCanceledException ? "等待遠端逾時，請確認貼上結果。" :
                    "無法貼上，請檢查檔案、剪貼簿或遠端磁碟空間。");
            }
        }
        finally
        {
            if (!completed && call == current && current.Ready && CanUseDesktop && epoch == current.RouteEpoch)
            {
                if (sending.Interrupted && started)
                    _ = SendInputPacket(current, PasteWire.Message(PasteKind.Interrupted, sending.Id));
                else if (!current.Viewer && !token.IsCancellationRequested)
                    _ = SendInputPacket(current, PasteWire.Message(failure, sending.Id));
                else if (current.Viewer && started)
                    _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, sending.Id));
            }
            if (current.Sending == sending) current.Sending = null;
            sending.Stop.Dispose();
        }
    }

    private static FileInfo[] InspectFiles(string[] paths)
    {
        if (paths.Length is 0 or > PasteWire.LegacyFiles) throw new PasteError("舊版每批限 128 個檔案。請將兩端更新至 v0.2.38。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = PasteWire.LegacyBytes;
        var files = paths.Select(p => new FileInfo(p)).ToArray();
        foreach (var file in files)
        {
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new PasteError("請複製一般檔案。傳送資料夾需要兩端更新至 v0.2.38。");
            if (!PasteWire.SafeName(file.Name) || !names.Add(file.Name))
                throw new PasteError("檔名無效或重複，請分次複製。");
            if (file.Length > remaining) throw new PasteError("舊版每批上限 2 GiB，請將兩端更新至 v0.2.38。");
            remaining -= file.Length;
        }
        return files;
    }

    private bool CanPaste(Call current) => current.PasteReady && !current.ViewOnly && current.Ready &&
        current.Presented && !current.WaitingForDisplay && CanShare(current) &&
        current.PresentedOutput == current.Surface!.CapturedOutput;

    private bool CanReceivePaste(Call current) => current.Viewer ? CanReceiveCopy(current) : CanPaste(current);

    private static bool DeniedPaste(HostPolicy policy, PasteKind kind, byte[] packet, int id) => kind switch
    {
        PasteKind.Begin or PasteKind.Tree => packet.Length != PasteWire.Header + 12 ||
            !policy.AllowsStart(kind, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(PasteWire.Header))),
        PasteKind.CenterLocate or PasteKind.Locate => !policy.Import,
        PasteKind.CenterHold or PasteKind.CenterPull or PasteKind.Pull or PasteKind.BatchPull or PasteKind.ListPull => !policy.Export,
        PasteKind.CenterDrop => id > 0 ? !policy.Import : !policy.Export,
        _ => false
    };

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
        if (current.Viewer && !direct &&
            (current.BatchOffered && !current.BatchReady && packet is [PasteWire.Marker, (byte)PasteKind.BatchReady] ||
             current.ListOffered && !current.ListReady && packet is [PasteWire.Marker, (byte)PasteKind.ListReady]))
        {
            if (packet[1] == (byte)PasteKind.BatchReady) current.BatchReady = true;
            current.ListReady = current.PasteReady = current.CopyReady = current.PlaceReady = current.TreeReady = true;
            current.Window.EnablePaste();
            current.Window.EnableCopy();
            current.Window.EnablePlace();
            current.Window.EnableTransferList(current.BatchReady);
            OfferCenter(current);
            WatchLocal(current);
            return true;
        }
        if (current.Viewer && current.PlaceOffered && !direct && packet is [PasteWire.Marker, (byte)PasteKind.PlaceReady])
        {
            current.PasteReady = current.CopyReady = current.PlaceReady = current.TreeReady = true;
            current.Window.EnablePaste();
            current.Window.EnableCopy();
            current.Window.EnablePlace();
            return true;
        }
        if (current.Viewer && current.TreeOffered && !direct && packet is [PasteWire.Marker, (byte)PasteKind.TreeReady])
        {
            current.TreeReady = true;
            if (!current.PlaceReady) current.Window.EnableTree();
            return true;
        }
        if (!direct && current.BatchReady && !current.CenterReady && packet.Length == PasteWire.Header + 16 &&
            packet[1] == (byte)(current.Viewer ? PasteKind.CenterReady : PasteKind.CenterHello) &&
            (!current.Viewer || current.CenterOffered))
        {
            BindCenter(current, new Guid(packet.AsSpan(PasteWire.Header)));
            return true;
        }
        if (!current.PasteReady || direct != current.Direct || packet.Length < PasteWire.Header ||
            packet.Length > (direct ? PasteWire.Direct : PasteWire.Relay)) return true;
        int id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(2));
        var kind = (PasteKind)packet[1];
        if (id == 0 || (id < 0 && !current.CopyReady)) return true;
        if (!current.Viewer && DeniedPaste(current.Permissions, kind, packet, id))
        {
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, id));
            return true;
        }
        if (current.CenterReady && ReceiveCenter(current, kind, id, packet)) return true;
        if (current.ListReady && HandleList(current, id, kind, packet)) return true;
        if (current.PlaceReady && packet.Length == PasteWire.Header && HandlePlace(current, id, kind)) return true;
        if (current.Viewer == (id > 0))
        {
            // A tagged key-down, never a query for existing clipboard data.
            if (!current.Viewer && kind == PasteKind.CopyKey && packet.Length == PasteWire.Header)
            {
                current.Source = null;
                if (CanPaste(current) && current.Surface!.ControlHeld)
                    ProcessControl(current, new DesktopInput(DesktopAction.KeyDown, Value: 67).Encode(), id);
                else _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, id));
                return true;
            }
            if (current.Sending is { Tree: true } transfer && id == transfer.Id &&
                kind == PasteKind.Resume && packet.Length == PasteWire.Header + 8)
            {
                transfer.Replies.Writer.TryWrite(new(kind, BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(PasteWire.Header))));
                return true;
            }
            if (current.Sending is { } sending && id == sending.Id && packet.Length == PasteWire.Header)
            {
                if (kind == PasteKind.Cancel && !current.Viewer)
                {
                    current.Sending = null;
                    sending.Stop.Cancel();
                }
                else if (kind is PasteKind.Failed or PasteKind.Ack or PasteKind.Changed or PasteKind.NoSpace or PasteKind.Verifying ||
                    (current.PlaceReady && kind is PasteKind.Located or PasteKind.NotFolder) ||
                    (current.CenterReady && current.Viewer && current.ActiveJob != null && !sending.Tree && kind is PasteKind.Saved or PasteKind.Renamed) ||
                    (sending.Finishing && kind is PasteKind.Pasted or PasteKind.Copied or PasteKind.Saved or PasteKind.Renamed))
                {
                    // A final receipt and the next Ctrl+C can be drained together.
                    // Release the host slot here, before the reader's async continuation.
                    if (sending.Replies.Writer.TryWrite(new(kind)) && !current.Viewer && sending.Finishing &&
                        kind is PasteKind.Pasted or PasteKind.Copied or PasteKind.Saved or PasteKind.Renamed)
                        current.Sending = null;
                }
            }
            return true;
        }
        // B cannot push unsolicited clipboard data, even with copy negotiated.
        if (current.Viewer)
        {
            if (current.Receiving is not { } pending || pending.Id != id || !CanReceiveCopy(current)) return true;
            if (kind is PasteKind.Failed or PasteKind.NoSelection or PasteKind.Changed)
            {
                pending.Outcome.TrySetResult(kind);
                DiscardIncoming(current);
                if (pending.JobId != 0) return true;
                current.Window.PasteStatus(kind == PasteKind.NoSelection ?
                    "沒有複製到新內容，請在遠端選取後再按 Ctrl+C。" :
                    kind == PasteKind.Changed ? "來源已變更，請重新複製。" :
                    "無法複製遠端內容，請檢查選取內容與讀取權限。");
                return true;
            }
        }
        if (kind == PasteKind.Preparing && current.TreeReady && current.Receiving is { } waiting && waiting.Id == id)
        {
            waiting.Updated = Environment.TickCount64;
            return true;
        }
        if (kind == PasteKind.Begin || kind == PasteKind.Tree && current.TreeReady)
        {
            bool placed = current.PlaceReady && kind == PasteKind.Tree;
            if (packet.Length == PasteWire.Header + 12 && CanReceivePaste(current) &&
                (placed ? current.Receiving is { Started: false, Destination: not null } placedReceiver && placedReceiver.Id == id :
                    (!current.PlaceReady || BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(PasteWire.Header)) == 0) &&
                    (current.Viewer ? current.Receiving is { Started: false, Destination: null } : current.Receiving == null)))
            {
                var receiver = current.Receiving ??= new PasteReceiver(id, PasteBoard.Target, PasteBoard.Sequence);
                receiver.Started = true;
                receiver.Tree = kind == PasteKind.Tree;
                receiver.Meter.Start(BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(PasteWire.Header + 4)), 0);
                _ = ReceiveContents(current, receiver, packet);
            }
            else if (current.Receiving == null) _ = SendInputPacket(current, PasteWire.Message(PasteKind.Failed, id));
            return true;
        }
        if (current.Receiving is not { Started: true } active || active.Id != id || active.Finishing) return true;
        active.Updated = Environment.TickCount64;
        if (kind == PasteKind.Cancel || kind == PasteKind.Interrupted && active.Tree)
        {
            active.Interrupted = kind == PasteKind.Interrupted;
            DiscardIncoming(current);
            current.ViewerWindow?.PasteStatus("傳輸已中斷，請重新複製同一批內容以續傳。");
            return true;
        }
        if (current.Viewer && active.Destination == null && active.Sequence != PasteBoard.Sequence)
        {
            CancelCopy(current, "已保留本機新複製的內容，遠端複製已取消。");
            return true;
        }
        if (kind == PasteKind.Finish && packet.Length == PasteWire.Header + (active.Tree ? 32 : 0))
        {
            active.Finishing = true;
            if (active.Tree) active.Digest = packet[PasteWire.Header..];
            active.Queue.Writer.TryComplete();
        }
        else if (kind != PasteKind.Data && kind != (active.Tree ? PasteKind.Entry : PasteKind.File) ||
            !active.Queue.Writer.TryWrite(packet))
            active.Stop.Cancel();
        else if (current.Viewer && kind == PasteKind.Entry && active.BatchSize > 1 && packet.Length >= PasteWire.Header + 20)
            active.Meter.Entry(BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(PasteWire.Header)),
                BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(PasteWire.Header + 4)));
        else if (current.Viewer && kind == PasteKind.Data)
            active.Meter.Advance(current.Window, true, packet.Length - PasteWire.Header);
        return true;
    }

    private async Task ReceiveContents(Call current, PasteReceiver receiver, byte[] begin)
    {
        var token = receiver.Stop.Token;
        var result = PasteKind.Failed;
        void Notify()
        {
            if (current.Receiving == receiver)
            {
                current.Receiving = null;
                if (current.Viewer && receiver.JobId == 0)
                {
                    current.Window.PasteStatus(result is PasteKind.Saved or PasteKind.Renamed ?
                        SavedMessage(true, receiver.BatchSize, result == PasteKind.Renamed) :
                        result == PasteKind.Copied ?
                        "已複製到本機，可切回本機按 Ctrl+V。" :
                        result == PasteKind.Changed ? "續傳內容已變更，請重新複製。" :
                        result == PasteKind.NoSpace ? "本機磁碟空間不足，請釋出空間再試。" :
                        receiver.Destination != null ? "無法儲存，請檢查目的地與寫入權限，再重新複製。" :
                        "未取代本機剪貼簿，請檢查磁碟空間或重新複製。");
                }
                if (call == current && current.Ready && CanUseDesktop)
                    _ = SendInputPacket(current, PasteWire.Message(result, receiver.Id));
            }
        }

        try
        {
            string root = PasteBoard.Cache;
            string scope = current.Ip is { } ip ? $"ip/{ip.Fingerprint}/{current.Peer.Name}" :
                current.Quick ? $"id/{current.Peer.Name}" : $"personal/{current.Instance}/{current.Peer.Id}";
            scope += current.Viewer ? "/copy" : "/paste";
            await Task.Run(async () =>
            {
                using var stage = receiver.Tree ? null : new PasteStaging(root, begin.AsSpan(PasteWire.Header));
                using var tree = receiver.Tree ? new PasteTree(root, scope, begin.AsSpan(PasteWire.Header), receiver.Destination) : null;
                try
                {
                    int parts = 0;
                    await foreach (var packet in receiver.Queue.Reader.ReadAllAsync(token))
                    {
                        token.ThrowIfCancellationRequested();
                        var kind = (PasteKind)packet[1];
                        bool ready = false;
                        if (tree == null) stage!.Append(kind, packet.AsSpan(PasteWire.Header));
                        else if (kind == PasteKind.Entry) ready = tree.Add(packet.AsSpan(PasteWire.Header));
                        else tree.Write(packet.AsSpan(PasteWire.Header));
                        if (++parts == PasteWire.Batch)
                        {
                            parts = 0;
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (current.Receiving == receiver && CanReceivePaste(current))
                                {
                                    if (!current.Viewer && current.IdleMinutes > 0) current.Idle.Transfer(Environment.TickCount64);
                                    _ = SendInputPacket(current, PasteWire.Message(PasteKind.Ack, receiver.Id));
                                }
                                else receiver.Stop.Cancel();
                            }, DispatcherPriority.Input, token);
                        }
                        if (ready)
                        {
                            long offset = tree!.Open(token);
                            if (receiver.JobId != 0 && tree.Checkpoint != null)
                                current.Book.Checkpoints[(receiver.Batch, receiver.JobId)] = tree.Checkpoint;
                            var reply = PasteWire.Message(PasteKind.Resume, receiver.Id, 8);
                            BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(PasteWire.Header), offset);
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (current.Receiving != receiver || !CanReceivePaste(current))
                                    throw new OperationCanceledException();
                                receiver.Meter.Resume(offset);
                                if (offset > 0) current.ViewerWindow?.PasteStatus("正在核對續傳檔案…", true);
                                _ = SendInputPacket(current, reply);
                            }, DispatcherPriority.Normal, token);
                            tree.Restore(offset, token);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    var content = tree != null ? tree.Complete(receiver.Digest, token) : stage!.Complete();
                    if (receiver.Destination != null)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (current.Receiving != receiver || !CanReceivePaste(current)) throw new OperationCanceledException();
                        }, DispatcherPriority.Normal, token);
                        token.ThrowIfCancellationRequested();
                        result = tree!.Save(content) ? PasteKind.Renamed : PasteKind.Saved;
                        return;
                    }
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (current.Receiving != receiver || !CanReceivePaste(current) ||
                            PasteBoard.Sequence != receiver.Sequence) return;
                        PasteBoard.Write(content);
                        tree?.Published();
                        stage?.Published();
                        result = PasteKind.Copied;
                        if (current.Viewer)
                        {
                            current.Window.UseRemoteClipboard(PasteBoard.Sequence);
                            // Publish the completion state in the same UI turn as the clipboard.
                            Notify();
                            return;
                        }
                        if (receiver.Target != 0 && PasteBoard.Target == receiver.Target && current.Receiving == receiver &&
                            CanPaste(current) && PasteKeys(current.Surface!))
                        {
                            result = PasteKind.Pasted;
                            current.Wake?.TrySetResult();
                        }
                        Notify();
                    }, DispatcherPriority.Normal, token);
                }
                finally
                {
                    if (receiver.Interrupted) tree?.Interrupt();
                }
            }, token);
        }
        catch (PasteChanged) { result = PasteKind.Changed; }
        catch (PasteSpace) { result = PasteKind.NoSpace; }
        catch (Exception) { /* No clipboard contents or local paths in diagnostics. */ }
        finally
        {
            if (result is PasteKind.Saved or PasteKind.Renamed && receiver.Grant is { } grant)
                grant.Saved[receiver.JobId] = result;
            if (receiver.JobId != 0 && result is PasteKind.Saved or PasteKind.Renamed)
            {
                if (current.Viewer && current.Book.Queue?.Jobs.Any(j => j.Group == receiver.Batch && j.Pick.Id == receiver.JobId) == true)
                    current.Book.Delivered[(receiver.Batch, receiver.JobId)] = result;
                current.Book.Checkpoints.TryRemove((receiver.Batch, receiver.JobId), out _);
            }
            receiver.Outcome.TrySetResult(result);
            Notify();
            receiver.Stop.Dispose();
            receiver.Closed.TrySetResult();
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
