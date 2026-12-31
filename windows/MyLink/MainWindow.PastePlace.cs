namespace MyLink;

public partial class MainWindow
{
    private bool HandlePlace(Call current, int id, PasteKind kind)
    {
        void Send(PasteKind message) => _ = SendInputPacket(current, PasteWire.Message(message, id));

        if (current.Viewer)
        {
            if (id >= 0 || kind != PasteKind.Offer) return false;
            if (current.Receiving is not { Started: false, Destination: null } request ||
                request.Id != id || !CanReceiveCopy(current)) return true;
            if (request.Sequence != PasteBoard.Sequence)
            {
                CancelCopy(current, "已保留本機新複製的內容，遠端複製已取消。");
                return true;
            }
            DiscardIncoming(current);
            try
            {
                var watch = PasteBoard.Arm(target => PullFiles(current, id, target));
                if (!CanReceiveCopy(current) || current.Receiving != null || current.Pending != null)
                {
                    watch.Dispose();
                    return true;
                }
                current.Pending = new(id, PasteBoard.Sequence, watch, Environment.TickCount64 + OfferLifetime);
                current.Window.UseRemoteClipboard(PasteBoard.Sequence);
                current.Window.PasteStatus("已選取遠端檔案。請在本機桌面或資料夾按 Ctrl+V 開始接收。");
            }
            catch
            {
                Send(PasteKind.Cancel);
                current.Window.PasteStatus("無法準備貼上，請重新複製。");
            }
            return true;
        }

        if (id < 0 && kind == PasteKind.Pull)
        {
            // Only redeem the exact clipboard selection produced by this session's
            // earlier tagged Ctrl+C. Never accept a path or a clipboard query.
            if (current.Source is not { } source || source.Id != id)
            {
                Send(PasteKind.Changed);
                return true;
            }
            current.Source = null;
            if (!CanPaste(current) || current.Sending != null || current.Receiving != null ||
                Environment.TickCount64 >= source.Expires || PasteBoard.Sequence != source.Sequence ||
                !PasteBoard.OwnedBy(source.Target)) Send(PasteKind.Changed);
            else _ = SendPaste(current, pull: source);
            return true;
        }
        if (kind == PasteKind.Cancel)
        {
            if (current.Source?.Id == id) { current.Source = null; return true; }
            if (current.Receiving is { Started: false } waiting && waiting.Id == id)
            {
                DiscardIncoming(current);
                return true;
            }
        }
        if (id <= 0 || kind != PasteKind.Locate) return false;
        if (!CanPaste(current) || current.Receiving != null || current.Sending != null)
        {
            Send(PasteKind.Failed);
            return true;
        }

        var receiver = current.Receiving = new PasteReceiver(id, PasteBoard.Target, PasteBoard.Sequence);
        var destination = PasteBoard.Destination(receiver.Target);
        if (current.Receiving != receiver) return true;
        if (destination == null || receiver.Target == 0 || PasteBoard.Target != receiver.Target || !CanPaste(current))
        {
            DiscardIncoming(current);
            Send(PasteKind.NotFolder);
            return true;
        }
        receiver.Destination = destination;
        Send(PasteKind.Located);
        return true;
    }

    private void PullFiles(Call current, int id, nint target)
    {
        if (current.Pending is not { } pending || pending.Id != id || !CanReceiveCopy(current) ||
            current.Sending != null || current.Receiving != null) return;
        var destination = PasteBoard.Destination(target);
        if (current.Pending != pending || !CanReceiveCopy(current)) return;
        if (pending.Sequence != PasteBoard.Sequence || Environment.TickCount64 >= pending.Expires)
        {
            CancelCopy(current, "檔案選取已失效，請在遠端重新複製。");
            return;
        }
        if (destination == null || target == 0 || PasteBoard.Target != target)
        {
            current.Window.PasteStatus("請點一下本機桌面或檔案總管的資料夾空白處，再按 Ctrl+V。");
            return;
        }
        var order = pending.Order ?? [id];
        var picks = pending.Order == null ? null : ResolveOrder(current, order, true);
        if (pending.Order != null && picks == null)
        {
            CancelCopy(current, "清單已變更，請重新選取。");
            return;
        }
        current.Pending = null;
        pending.Watch.Dispose();
        if (current.CenterReady && picks != null)
        {
            StartQueue(current, picks, destination, pending.Manual);
            return;
        }
        foreach (int key in order)
            if (current.Picks.Remove(key)) current.Window.RemoveTransferRow(key);
        var receiver = current.Receiving = new PasteReceiver(id, target, pending.Sequence)
            { Destination = destination, BatchSize = order.Length };
        if (order.Length > 1) receiver.Meter.Groups(picks!.Select(p => p.Count).ToArray());
        current.Window.PasteStatus("準備接收遠端檔案…", true);
        _ = SendInputPacket(current, order.Length > 1 ? PasteWire.BatchRequest(order) :
            PasteWire.Message(pending.Manual ? PasteKind.ListPull : PasteKind.Pull, id));
    }
}
