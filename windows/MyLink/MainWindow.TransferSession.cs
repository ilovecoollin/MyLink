using System.Buffers.Binary;

namespace MyLink;

public partial class MainWindow
{
    // No paths on the wire. A book is private to this pair of running clients,
    // direction, access mode and already-authorized desktop. Never dial a peer
    // or resume on login. The controller must explicitly continue a stopped job.
    private const long KeepTransfer = 24 * 60 * 60 * 1000L;
    private sealed class TransferBook
    {
        public Guid Ticket = Guid.NewGuid();
        public long Expires;
        public int Counter;
        public readonly Dictionary<int, TransferPick> Picks = [];
        public readonly Dictionary<int, long> Held = [];
        public readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid, int), PastePlace> Checkpoints = new();
        public readonly Dictionary<Guid, FolderGrant> Folders = [];
        public readonly Dictionary<(Guid, int), PasteKind> Delivered = [];
        public TransferQueue? Queue;
        public bool Reserved(int id) => Held.GetValueOrDefault(id) > Environment.TickCount64 ||
            Queue?.Jobs.Any(j => j.Pick.Id == id) == true;
        public void Sweep(long now)
        {
            foreach (var pair in Folders)
                if (now >= pair.Value.Expires) Folders.Remove(pair.Key);
            foreach (var pair in Held)
                if (pair.Value <= now) Held.Remove(pair.Key);
        }
    }

    private sealed class FolderGrant(string path)
    {
        public readonly string Path = path;
        public long Expires = Environment.TickCount64 + KeepTransfer;
        public readonly Dictionary<int, PasteKind> Saved = [];
    }

    private readonly Dictionary<string, TransferBook> books = [];
    private static string PeerScope(Call c) =>
        $"{c.Viewer}/{c.PasswordAccess}/{c.Once}/{c.Permissions.Flags}/" + (c.Ip is { } ip ? $"ip/{ip.Fingerprint}/{c.Peer.Name}" :
            c.Quick ? $"id/{c.Peer.Name}" : $"personal/{c.Instance}/{c.Peer.Id}");

    private TransferBook? LastBook(Call current)
    {
        long now = Environment.TickCount64;
        foreach (var pair in books)
            if (now >= pair.Value.Expires) books.Remove(pair.Key);
        return books.GetValueOrDefault(PeerScope(current));
    }

    private void SaveCenter(Call current)
    {
        if (!current.CenterReady) return;
        var book = current.Book;
        if (book.Queue is { } queue)
        {
            queue.Waiting = true;
            foreach (var job in queue.Jobs.ToArray())
            {
                if (job.State == JobState.Sending) job.State = JobState.Ready;
                if (job.State != JobState.Cancelled) continue;
                queue.Jobs.Remove(job);
                book.Picks.Remove(job.Pick.Id);
            }
            if (queue.Jobs.Count == 0) book.Queue = null;
        }
        book.Expires = Environment.TickCount64 + KeepTransfer;
        books[PeerScope(current)] = book;
        if (books.Count > 30) books.Remove(books.MinBy(e => e.Value.Expires).Key);
    }

    private static byte[] TicketMessage(PasteKind kind, Guid ticket)
    {
        var data = PasteWire.Message(kind, 0, 16);
        ticket.TryWriteBytes(data.AsSpan(PasteWire.Header));
        return data;
    }

    private void OfferCenter(Call current)
    {
        if (current.CenterOffered || !current.BatchReady) return;
        current.CenterOffered = true;
        _ = SendPacket(current, TicketMessage(PasteKind.CenterHello, LastBook(current)?.Ticket ?? Guid.Empty));
    }

    private void BindCenter(Call current, Guid ticket)
    {
        if (current.CenterReady || !current.BatchReady || current.ViewOnly || !CanUseDesktop) return;
        var previous = LastBook(current);
        bool restore = previous != null && previous.Ticket == ticket &&
            current.Picks.Count == 0 && current.Sending == null && current.Receiving == null;
        if (restore) current.Book = previous!;
        books.Remove(PeerScope(current));
        current.CenterReady = true;
        var book = current.Book;
        book.Sweep(Environment.TickCount64);
        if (!current.Viewer)
        {
            _ = SendPacket(current, TicketMessage(PasteKind.CenterReady, book.Ticket));
            return;
        }
        book.Ticket = ticket;
        current.Window.EnableCenter();
        if (!restore) return;
        ExpirePicks(current, Environment.TickCount64);
        foreach (var pick in book.Picks.Values)
            current.Window.AddTransfer(pick.Id, pick.Name, pick.Count);
        if (book.Queue is { } queue)
        {
            foreach (var job in queue.Jobs) job.State = JobState.Ready;
            queue.Waiting = true;
            RefreshJobs(current);
            current.Window.PasteStatus("已恢復未完成的清單。確認原目的地後按「繼續傳送」。");
        }
    }

    // A new wire ID per attempt prevents a late packet completing a retry.
    private static byte[] JobMessage(PasteKind kind, int attempt, int pick, Guid batch, bool first)
    {
        var data = PasteWire.Message(kind, attempt, 21);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(PasteWire.Header), pick);
        batch.TryWriteBytes(data.AsSpan(PasteWire.Header + 4));
        data[^1] = first ? (byte)1 : (byte)0;
        return data;
    }

    private bool ReceiveCenter(Call c, PasteKind kind, int id, byte[] packet)
    {
        if (kind == PasteKind.Interrupted && !c.Viewer && packet.Length == PasteWire.Header)
        {
            if (c.Sending?.Id == id || c.Receiving?.Id == id) StopAttempt(c, true, false);
            return true;
        }
        if (c.Viewer || kind is not (PasteKind.CenterPull or PasteKind.CenterLocate or PasteKind.CenterHold or PasteKind.CenterDrop))
            return false;
        void Reply(PasteKind result) => _ = SendInputPacket(c, PasteWire.Message(result, id));
        if (kind == PasteKind.CenterHold)
        {
            var keys = packet.Length == PasteWire.Header ? [id] : PasteWire.BatchIds(packet, MaxPicks);
            if (keys != null && CanPaste(c) && ResolveOrder(c, keys, true) != null)
                foreach (var key in keys) c.Book.Held[key] = Environment.TickCount64 + KeepTransfer;
            return true;
        }
        if (packet.Length != PasteWire.Header + 21 || packet[^1] > 1) return true;
        var body = packet.AsSpan(PasteWire.Header);
        int keyId = BinaryPrimitives.ReadInt32LittleEndian(body);
        Guid batch = new(body.Slice(4, 16));
        bool first = packet[^1] != 0;
        if (batch == Guid.Empty || keyId == 0 || (id < 0) != (keyId < 0)) return true;
        if (kind == PasteKind.CenterDrop)
        {
            if (first) c.Book.Folders.Remove(batch);
            else DropPartial(c, batch, keyId);
            return true;
        }
        if (!CanPaste(c) || c.Sending != null || c.Receiving != null)
        {
            Reply(PasteKind.Failed);
            return true;
        }
        if (kind == PasteKind.CenterPull && id < 0)
        {
            if (!c.Picks.TryGetValue(keyId, out var pick) || pick.Source is not { } source ||
                pick.Expires <= Environment.TickCount64 && !c.Book.Reserved(keyId) ||
                first && (source.Sequence != PasteBoard.Sequence || !PasteBoard.OwnedBy(source.Target)))
            {
                Reply(PasteKind.Changed);
                return true;
            }
            c.Book.Held[keyId] = Environment.TickCount64 + KeepTransfer;
            _ = SendPaste(c, pull: source with { Id = id }, choices: [pick]);
        }
        else if (kind == PasteKind.CenterLocate && id > 0)
        {
            c.Book.Sweep(Environment.TickCount64);
            if (!c.Book.Folders.TryGetValue(batch, out var grant))
            {
                if (!first || c.Book.Folders.Count >= 256) { Reply(PasteKind.NotFolder); return true; }
                var target = PasteBoard.Target;
                var path = PasteBoard.Destination(target);
                if (path == null || target == 0 || PasteBoard.Target != target || !CanPaste(c) || c.Receiving != null)
                { Reply(PasteKind.NotFolder); return true; }
                c.Book.Folders.Add(batch, grant = new(path));
            }
            if (grant.Saved.TryGetValue(keyId, out var saved)) { Reply(saved); return true; }
            if (grant.Saved.Count >= MaxPicks) { Reply(PasteKind.Failed); return true; }
            grant.Expires = Environment.TickCount64 + KeepTransfer;
            c.Receiving = new PasteReceiver(id, 0, PasteBoard.Sequence)
                { Destination = grant.Path, Grant = grant, JobId = keyId, Batch = batch };
            Reply(PasteKind.Located);
        }
        return true;
    }
}
