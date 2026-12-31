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

        internal void Check(PasteSelection selection)
        {
            int index = 0;
            foreach (var (entry, _) in selection.Items)
            {
                if (entry.Parent != -1) continue;
                if (index >= Count || Stamps![index++] != new PickStamp(entry.Directory, entry.Length, entry.Stamp))
                    throw new PasteChanged();
            }
            if (index != Count) throw new PasteChanged();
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
        window.ChooseTransfer = id => ChoosePick(current, id, true);
        window.RemoveTransfer = id => RemovePick(current, id);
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
        if (call != current || watch != current.LocalCopies || generation != current.RouteEpoch ||
            !current.Ready || current.ViewOnly || !CanUseDesktop || !current.Window.HasFrame) return;
        AddPick(current, pick);
        if (PasteBoard.Sequence == sequence && current.Sending == null && current.Receiving == null)
            ChoosePick(current, id, false);
    }

    private void AddPick(Call current, TransferPick pick)
    {
        if (current.Picks.Count >= MaxPicks)
            RemovePick(current, current.Picks.Values.MinBy(item => item.Expires)!.Id);
        current.Picks.Add(pick.Id, pick);
        current.ViewerWindow?.AddTransfer(pick.Id, pick.Name, pick.Count);
    }

    private void RemovePick(Call current, int id)
    {
        if (!current.Picks.Remove(id)) return;
        if (current.LocalPick == id)
        {
            current.LocalPick = 0;
            if (current.PickSequence == PasteBoard.Sequence)
                current.Window.UseRemoteClipboard(current.PickSequence);
        }
        if (current.Pending is { } pending && pending.Id == id)
        {
            pending.Watch.Dispose();
            current.Pending = null;
        }
        current.ViewerWindow?.RemoveTransferRow(id);
        if (current.Viewer && id < 0 && call == current && current.Ready && CanUseDesktop)
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.Cancel, id));
    }

    private void ClearPicks(Call current, bool remote)
    {
        foreach (int id in current.Picks.Keys.Where(id => (id < 0) == remote).ToArray()) RemovePick(current, id);
    }

    private void ExpirePicks(Call current, long now)
    {
        if (current.LocalPick != 0 && current.PickSequence != PasteBoard.Sequence)
        {
            current.LocalPick = 0;
            current.Window.MarkTransfer(0);
        }
        if (current.Picks.Count == 0) return;
        foreach (var pick in current.Picks.Values)
            if (pick.Expires <= now) RemovePick(current, pick.Id);
    }

    private void ChoosePick(Call current, int id, bool manual)
    {
        var window = current.Window;
        if (call != current || !current.Ready || current.ViewOnly || !CanUseDesktop || !window.HasFrame ||
            !current.Picks.TryGetValue(id, out var pick)) return;
        if (current.Sending != null || current.Receiving != null)
        {
            window.PasteStatus("請等目前的傳輸完成，再選擇下一筆。", true);
            return;
        }
        if (Environment.TickCount64 >= pick.Expires)
        {
            RemovePick(current, id);
            window.PasteStatus("選取已過期，請重新複製。");
            return;
        }
        CancelCopy(current);
        current.LocalPick = 0;
        if (id > 0)
        {
            if (window.LocalPaste.IsChecked != true) return;
            current.LocalPick = id;
            current.PickSequence = PasteBoard.Sequence;
            window.UseLocalClipboard();
            window.PasteStatus("已選取本機檔案。請在遠端目的地按 Ctrl+V。");
        }
        else
        {
            if (!CanReceiveCopy(current)) return;
            try
            {
                var watch = PasteBoard.Arm(target => PullFiles(current, id, target));
                if (!CanReceiveCopy(current) || current.Pending != null || current.Receiving != null ||
                    !current.Picks.ContainsKey(id)) { watch.Dispose(); return; }
                current.Pending = new(id, PasteBoard.Sequence, watch, pick.Expires, manual);
                window.UseRemoteClipboard(PasteBoard.Sequence);
                window.PasteStatus("已選取遠端檔案。請在本機目的地按 Ctrl+V。");
            }
            catch
            {
                window.PasteStatus("無法準備貼上，請從傳送清單重新選取。");
                return;
            }
        }
        window.MarkTransfer(id);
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
            ChoosePick(current, id, false);
            return true;
        }
        if (current.Viewer || packet.Length != PasteWire.Header) return false;
        if (kind == PasteKind.Cancel && current.Picks.Remove(id)) return true;
        if (kind is not (PasteKind.Pull or PasteKind.ListPull)) return false;
        if (!current.Picks.Remove(id, out var selected) || selected.Source is not { } source ||
            !CanPaste(current) || current.Sending != null || current.Receiving != null ||
            Environment.TickCount64 >= source.Expires || kind == PasteKind.Pull &&
            (source.Sequence != PasteBoard.Sequence || !PasteBoard.OwnedBy(source.Target)))
            _ = SendInputPacket(current, PasteWire.Message(PasteKind.Changed, id));
        else _ = SendPaste(current, pull: source, choice: selected);
        return true;
    }
}
