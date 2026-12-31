using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace MyLink;

public partial class MainWindow
{
    private const int MaxPicks = 32;
    private sealed record PickStamp(bool Folder, long Size, long Modified);
    // Only the source machine holds the actual paths. A request identifies
    // a single copy gesture in the current call, never a path supplied by a peer.
    private sealed record TransferPick(int Id, string Name, int Count, long Expires,
        FileOffer? Source = null, PickStamp[]? Stamps = null)
    {
        internal static TransferPick Snapshot(FileOffer source)
        {
            var paths = source.Files.Files;
            if (paths.Length is < 1 or > PasteEntry.MaxEntries) throw new PasteChanged();
            var stamps = new PickStamp[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                var file = new FileInfo(Path.TrimEndingDirectorySeparator(paths[i]));
                if (!Path.IsPathFullyQualified(paths[i]) || !PasteWire.SafeName(file.Name) ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0) throw new PasteChanged();
                bool folder = (file.Attributes & FileAttributes.Directory) != 0;
                stamps[i] = new(folder, folder ? -1 : file.Length, file.LastWriteTimeUtc.Ticks);
            }
            return new(source.Id, Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0])),
                paths.Length, source.Expires, source, stamps);
        }

        internal static void Check(TransferPick[] choices, PasteSelection selection)
        {
            using var stamps = choices.SelectMany(p => p.Stamps!).GetEnumerator();
            foreach (var (entry, _) in selection.Items)
            {
                if (entry.Parent != -1) continue;
                if (!stamps.MoveNext() || stamps.Current != new PickStamp(entry.Directory, entry.Length, entry.Stamp))
                    throw new PasteChanged();
            }
            if (stamps.MoveNext()) throw new PasteChanged();
        }

        internal byte[] Describe()
        {
            var packet = PasteWire.Message(PasteKind.ListOffer, Id, 4 + PasteWire.Utf8.GetByteCount(Name));
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(PasteWire.Header), Count);
            PasteWire.Utf8.GetBytes(Name, packet.AsSpan(PasteWire.Header + 4));
            return packet;
        }

        internal static TransferPick? Parse(int id, ReadOnlySpan<byte> body)
        {
            if (body.Length is <= 4 or > 1024) return null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(body);
            if (count is < 1 or > PasteEntry.MaxEntries) return null;
            try
            {
                string name = PasteWire.Utf8.GetString(body[4..]);
                return PasteWire.SafeName(name) ? new(id, name, count, Environment.TickCount64 + OfferLifetime) : null;
            }
            catch (DecoderFallbackException) { return null; }
        }
    }

    private void SetupList(Call current)
    {
        var window = current.Window;
        window.ChooseTransfer = order => ChoosePicks(current, order, true);
        window.RemoveTransfer = id => RemovePick(current, id);
        window.JobAction = (id, action) => ChangeJob(current, id, action);
        window.ReorderJobs = (id, target) => ReorderJobs(current, id, target);
        window.LocalPaste.Checked += (_, _) => WatchLocal(current);
        window.LocalPaste.Unchecked += (_, _) =>
        {
            current.LocalCopies?.Dispose();
            current.LocalCopies = null;
            ClearPicks(current, false);
        };
        window.RemoteCopy.Unchecked += (_, _) => ClearPicks(current, true);
    }

    private void WatchLocal(Call current)
    {
        if (current.LocalCopies != null || !current.ListReady || !current.Viewer || current.ViewOnly ||
            call != current || current.Window.LocalPaste.IsChecked != true) return;
        try
        {
            current.LocalCopies = PasteBoard.WatchCopies((sequence, paths) =>
                _ = AddLocalPick(current, sequence, paths));
        }
        catch { current.Window.PasteStatus("無法加入本機傳送清單，仍可直接複製並貼上。"); }
    }

    private async Task AddLocalPick(Call current, uint sequence, string[] paths)
    {
        if (call != current || !current.Ready || !CanUseDesktop || !current.Window.HasFrame ||
            current.LocalCopies == null || sequence != PasteBoard.Sequence || current.ViewOnly) return;
        var watch = current.LocalCopies;
        int generation = current.RouteEpoch;
        int id = ++current.PasteId;
        var source = new FileOffer(id, 0, sequence, new(null, paths), Environment.TickCount64 + OfferLifetime);
        TransferPick pick;
        try { pick = await Task.Run(() => TransferPick.Snapshot(source)); }
        catch
        {
            if (call == current && watch == current.LocalCopies)
                current.Window.PasteStatus("無法加入清單，請確認檔案仍在原處且可讀取。");
            return;
        }
        if (call != current || watch != current.LocalCopies || !current.CenterReady && generation != current.RouteEpoch ||
            !current.Ready || current.ViewOnly || !CanUseDesktop || !current.Window.HasFrame) return;
        AddPick(current, pick);
        if (PasteBoard.Sequence == sequence && current.Sending == null && current.Receiving == null)
            ChoosePicks(current, [id], false);
    }

    private void AddPick(Call current, TransferPick pick)
    {
        if (current.Picks.Count >= MaxPicks)
        {
            var oldest = current.Picks.Values.Where(p => !current.Book.Reserved(p.Id))
                .MinBy(item => item.Expires);
            if (oldest == null) { current.ViewerWindow?.PasteStatus("傳檔中心已滿，請等候目前傳輸完成。"); return; }
            RemovePick(current, oldest.Id);
        }
        current.Picks.Add(pick.Id, pick);
        current.ViewerWindow?.AddTransfer(pick.Id, pick.Name, pick.Count);
    }

    private void RemovePick(Call current, int id)
    {
        if (!current.Picks.Remove(id)) return;
        current.Book.Held.Remove(id);
        if (current.LocalOrder.Contains(id))
        {
            current.LocalOrder = [];
            if (current.PickSequence == PasteBoard.Sequence)
                current.Window.UseRemoteClipboard(current.PickSequence);
        }
        if (current.Pending is { } pending && (pending.Id == id || pending.Order?.Contains(id) == true))
        {
            pending.Watch.Dispose();
            current.Pending = null;
        }
        current.ViewerWindow?.RemoveTransferRow(id);
        if (current.Viewer && id < 0 && call == current && current.Ready && CanUseDesktop)
            QueueCleanup(current, PasteWire.Message(PasteKind.Cancel, id));
    }

    private void ClearPicks(Call current, bool remote)
    {
        if (current.Book.Queue is { } batch && batch.Remote == remote) CancelQueue(current);
        foreach (int id in current.Picks.Keys.Where(id => (id < 0) == remote).ToArray()) RemovePick(current, id);
    }

    private void ExpirePicks(Call current, long now)
    {
        if (current.LocalOrder.Length != 0 && current.PickSequence != PasteBoard.Sequence)
        {
            current.LocalOrder = [];
            current.Window.MarkTransfer([]);
        }
        if (current.Picks.Count == 0) return;
        if (current.Book.Queue is { } batch && batch.Expires <= now && !current.RunningQueue)
            CancelQueue(current);
        foreach (var pick in current.Picks.Values)
            if (pick.Expires <= now && !current.Book.Reserved(pick.Id)) RemovePick(current, pick.Id);
    }

    private static string SavedMessage(bool local, int count, bool renamed)
    {
        string prefix = count > 1 ? $"已依序傳送 {count} 筆，" : "";
        return prefix + (local ? "已存到本機資料夾" : "已存到遠端資料夾") +
            (renamed ? "，同名項目已自動編號。" : "。");
    }

    // Resolve the entire order before consuming any one-use offer. Peers can
    // reference negative IDs from this session only, never arbitrary paths.
    private static TransferPick[]? ResolveOrder(Call current, int[] order, bool remote)
    {
        if (order.Length is < 1 or > MaxPicks || order.Length > 1 && !current.BatchReady ||
            order.Distinct().Count() != order.Length) return null;
        var picks = new TransferPick[order.Length];
        int roots = 0;
        long now = Environment.TickCount64;
        for (int i = 0; i < order.Length; i++)
        {
            int id = order[i];
            if (id == 0 || (id < 0) != remote || !current.Picks.TryGetValue(id, out var pick) ||
                now >= pick.Expires || ((!remote || !current.Viewer) && pick.Source == null)) return null;
            roots += pick.Count;
            if (roots > PasteEntry.MaxEntries) return null;
            picks[i] = pick;
        }
        return picks;
    }

    private void ChoosePicks(Call current, int[] order, bool manual)
    {
        var window = current.Window;
        if (call != current || !current.Ready || current.ViewOnly || !CanUseDesktop || !window.HasFrame) return;
        if (current.Book.Queue != null || current.Sending != null || current.Receiving != null)
        {
            window.PasteStatus("請先完成或取消目前的傳送工作。", current.ActiveJob != null);
            return;
        }
        CancelCopy(current);
        if (current.LocalOrder.Length != 0 && current.PickSequence == PasteBoard.Sequence)
            window.UseRemoteClipboard(current.PickSequence);
        current.LocalOrder = [];
        window.MarkTransfer([]);
        if (order.Length == 0) return;
        int id = order[0];
        if (ResolveOrder(current, order, id < 0) is not { } picks)
        {
            ExpirePicks(current, Environment.TickCount64);
            window.PasteStatus("請重新選取有效的同方向項目，每批最多 100,000 個項目。");
            return;
        }
        if (id > 0)
        {
            if (window.LocalPaste.IsChecked != true) return;
            current.LocalOrder = order;
            current.PickSequence = PasteBoard.Sequence;
            window.UseLocalClipboard();
        }
        else
        {
            if (!CanReceiveCopy(current)) return;
            try
            {
                var watch = PasteBoard.Arm(target => PullFiles(current, id, target));
                if (!CanReceiveCopy(current) || current.Pending != null || current.Receiving != null ||
                    order.Any(key => !current.Picks.ContainsKey(key))) { watch.Dispose(); return; }
                current.Pending = new(id, PasteBoard.Sequence, watch, picks.Min(p => p.Expires), manual, order);
                window.UseRemoteClipboard(PasteBoard.Sequence);
            }
            catch
            {
                window.PasteStatus("無法準備貼上，請從傳送清單重新選取。");
                return;
            }
        }
        window.MarkTransfer(order);
        string selected = order.Length > 1 ? $"已選取 {order.Length} 筆" : id < 0 ? "已選取遠端檔案" : "已選取本機檔案";
        window.PasteStatus($"{selected}。請在{(id < 0 ? "本機" : "遠端")}目的地按 Ctrl+V。");
    }

    private bool HandleList(Call current, int id, PasteKind kind, byte[] packet)
    {
        if (id >= 0) return false;
        if (current.Viewer && kind == PasteKind.ListOffer)
        {
            if (current.Receiving is not { Started: false, Destination: null } request ||
                request.Id != id || !CanReceiveCopy(current)) return true;
            var pick = TransferPick.Parse(id, packet.AsSpan(PasteWire.Header));
            if (pick == null || current.Picks.ContainsKey(id) || request.Sequence != PasteBoard.Sequence)
            {
                CancelCopy(current, "無法加入清單，請重新複製。");
                return true;
            }
            DiscardIncoming(current);
            AddPick(current, pick);
            ChoosePicks(current, [id], false);
            return true;
        }
        if (current.Viewer) return false;
        int[]? order;
        if (kind == PasteKind.BatchPull && current.BatchReady)
            order = PasteWire.BatchIds(packet, MaxPicks);
        else
        {
            if (packet.Length != PasteWire.Header) return false;
            if (kind == PasteKind.Cancel && current.Picks.ContainsKey(id))
            {
                RemovePick(current, id);
                return true;
            }
            if (kind is not (PasteKind.Pull or PasteKind.ListPull)) return false;
            order = [id];
        }
        if (order == null || ResolveOrder(current, order, true) is not { } picks ||
            picks[0].Source is not { } source || !CanPaste(current) || current.Sending != null ||
            current.Receiving != null || kind == PasteKind.Pull &&
            (source.Sequence != PasteBoard.Sequence || !PasteBoard.OwnedBy(source.Target)))
        {
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.Changed, id));
            return true;
        }
        foreach (int key in order) current.Picks.Remove(key);
        _ = SendPaste(current, pull: source, choices: picks);
        return true;
    }
}
