namespace MyLink;

public partial class MainWindow
{
    private enum JobState { Ready, Sending, Paused, Failed, Cancelled }
    private sealed class TransferJob(TransferPick pick, Guid group)
    {
        public readonly TransferPick Pick = pick;
        public readonly Guid Group = group;
        public JobState State;
        public PasteKind Result;
        public bool Switched;
    }

    private sealed class TransferQueue(TransferPick[] picks, string? destination, bool manual)
    {
        public readonly bool Remote = destination != null;
        public readonly string? Destination = destination;
        public readonly int Total = picks.Length;
        public bool Manual = manual, Waiting, Located, Renamed;
        public int Completed, Skipped;
        public long Expires = Environment.TickCount64 + KeepTransfer;
        public readonly List<TransferJob> Jobs = CreateJobs(picks);

        private static List<TransferJob> CreateJobs(TransferPick[] picks)
        {
            var batch = Guid.NewGuid();
            return picks.Select(p => new TransferJob(p, batch)).ToList();
        }
    }

    private static string Position(Call current)
    {
        var q = current.Book.Queue!;
        return q.Total <= 1 ? "" : $"　第 {q.Completed + 1}/{q.Total} 筆";
    }

    private static void RefreshJobs(Call c)
    {
        var queue = c.Book.Queue;
        var window = c.Window;
        window.ShowQueue(queue?.Waiting == true, queue?.Jobs.Select(j => j.Pick.Id).ToArray() ?? [], queue?.Completed ?? 0);
        if (queue == null) return;
        int index = queue.Completed;
        foreach (var job in queue.Jobs)
        {
            string state = job.State switch
            {
                JobState.Sending => "傳送中",
                JobState.Paused => "已暫停",
                JobState.Failed => job.Result == PasteKind.NoSpace ? "空間不足" : "傳送失敗",
                _ => "等待中"
            };
            window.DisplayJob(job.Pick.Id, ++index, state, job.State switch
            {
                JobState.Paused => "繼續", JobState.Failed => "重試", _ => "暫停"
            });
        }
    }

    private void StartQueue(Call c, TransferPick[] picks, string? destination, bool manual)
    {
        if (c.Book.Queue != null || picks.Length == 0 || c.ViewOnly || !c.CenterReady) return;
        var queue = c.Book.Queue = new(picks, destination, manual);
        if (queue.Remote)
        {
            var hold = PasteWire.BatchRequest(picks.Select(p => p.Id).ToArray());
            hold[1] = (byte)PasteKind.CenterHold;
            _ = SendInputPacket(c, hold);
        }
        _ = PumpQueue(c, queue);
    }

    private async Task<PasteKind> ReceiveJob(Call c, TransferQueue queue, TransferJob job)
    {
        // The local disk commit may have won a race with a lost connection.
        if (c.Book.Delivered.TryGetValue((job.Group, job.Pick.Id), out var saved)) return saved;
        int id = -(++c.PasteId);
        var incoming = c.Receiving = new PasteReceiver(id, 0, PasteBoard.Sequence)
        {
            Destination = queue.Destination, Batch = job.Group, JobId = job.Pick.Id
        };
        incoming.Meter.Position = Position(c);
        incoming.Meter.JobId = job.Pick.Id;
        bool original = !queue.Manual;
        queue.Manual = true;
        await SendInputPacket(c, JobMessage(PasteKind.CenterPull, id, job.Pick.Id, job.Group, original));
        var outcome = await incoming.Outcome.Task;
        if (incoming.Started) await incoming.Closed.Task;
        return c.Book.Delivered.GetValueOrDefault((job.Group, job.Pick.Id), outcome);
    }

    private async Task PumpQueue(Call c, TransferQueue queue)
    {
        if (c.RunningQueue || call != c || queue.Waiting || c.Book.Queue != queue) return;
        c.RunningQueue = true;
        string? last = null;
        try
        {
            while (call == c && c.Book.Queue == queue && !queue.Waiting &&
                   queue.Jobs.FirstOrDefault(j => j.State == JobState.Ready) is { } job)
            {
                if (!CanUseDesktop || !c.Ready || !c.Window.HasFrame || c.ViewOnly ||
                    (queue.Remote ? !CanReceiveCopy(c) : c.Window.LocalPaste.IsChecked != true))
                { queue.Waiting = true; break; }
                if (queue.Jobs[0] != job)
                {
                    queue.Jobs.Remove(job);
                    queue.Jobs.Insert(0, job);
                }
                job.Switched = false;
                job.Result = PasteKind.Failed;
                job.State = JobState.Sending;
                c.ActiveJob = job;
                RefreshJobs(c);
                c.Window.PasteStatus("正在準備傳送" + Position(c) + "…", true);
                if (queue.Remote) job.Result = await ReceiveJob(c, queue, job);
                else await SendPaste(c, choices: [job.Pick], job: job);
                if (call != c || c.Book.Queue != queue) return;
                c.ActiveJob = null;
                bool saved = job.Result is PasteKind.Saved or PasteKind.Renamed;
                if (saved)
                {
                    queue.Completed++;
                    queue.Renamed |= job.Result == PasteKind.Renamed;
                    FinishJob(c, queue, job, false);
                    if (!queue.Remote && queue.Total == 1 && job.Pick.Source?.Sequence == PasteBoard.Sequence)
                        c.Window.UseLocalClipboard();
                    last = SavedMessage(queue.Remote, queue.Completed, queue.Renamed);
                }
                else if (job.State == JobState.Cancelled)
                {
                    FinishJob(c, queue, job, true);
                    last = "已取消傳送。";
                }
                else if (job.State == JobState.Paused)
                {
                    last = "已暫停，可從傳檔中心繼續。";
                }
                else if (job.Switched)
                {
                    job.State = JobState.Ready;
                    await Task.Delay(450);
                }
                else if (job.Result == PasteKind.NotFolder)
                {
                    c.Book.Queue = null;
                    RefreshJobs(c);
                    int[] ids = queue.Jobs.Select(j => j.Pick.Id).ToArray();
                    ChoosePicks(c, ids, true);
                    c.Window.PasteStatus("請點一下遠端桌面或檔案總管的資料夾空白處，再按 Ctrl+V。");
                    return;
                }
                else if (job.Result == PasteKind.Changed)
                {
                    FinishJob(c, queue, job, true);
                    last = "來源已變更，請重新複製該筆。";
                }
                else
                {
                    job.State = JobState.Failed;
                    last = job.Result == PasteKind.NoSpace ? "目的地空間不足，請釋出空間後重試。" :
                        "傳送失敗，請確認原檔與目的地後按「重試」。";
                }
                if (call != c || c.Book.Queue != queue) return;
                RefreshJobs(c);
            }
            if (call != c || c.Book.Queue != queue) return;
            if (queue.Jobs.Count == 0) c.Book.Queue = null;
            RefreshJobs(c);
            if (queue.Jobs.Count != 0 && queue.Completed > 0)
                last = $"已完成 {queue.Completed} 筆，另有 {queue.Jobs.Count} 筆可在傳檔中心繼續。";
            if (queue.Skipped > 0 && queue.Completed > 0)
                last = $"已完成 {queue.Completed} 筆，略過 {queue.Skipped} 筆。來源有變更時請重新複製。";
            c.Window.PasteStatus(last ?? "請在傳檔中心繼續。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (call == c && c.Book.Queue == queue)
            {
                StopAttempt(c, true);
                if (c.ActiveJob != null) c.ActiveJob.State = JobState.Failed;
                RefreshJobs(c);
                c.Window.PasteStatus("傳輸中斷，請在傳檔中心重試。");
            }
        }
        finally
        {
            c.RunningQueue = false;
            c.ActiveJob = null;
            if (call == c && c.Book.Queue is { } next && next != queue) _ = PumpQueue(c, next);
        }
    }

    private void FinishJob(Call c, TransferQueue queue, TransferJob job, bool cancel)
    {
        queue.Jobs.Remove(job);
        int id = job.Pick.Id;
        c.Book.Delivered.Remove((job.Group, id));
        if (cancel)
        {
            queue.Skipped++;
            if (queue.Remote) DropPartial(c, job.Group, id);
            else QueueCleanup(c, JobMessage(PasteKind.CenterDrop, id, id, job.Group, false));
        }
        else c.Book.Checkpoints.TryRemove((job.Group, id), out _);
        if (!queue.Remote && queue.Jobs.Count == 0)
            QueueCleanup(c, JobMessage(PasteKind.CenterDrop, id, id, job.Group, true));
        RemovePick(c, id);
    }

    // Clearing a full list must not create 32 simultaneous desktop writes.
    private void QueueCleanup(Call c, byte[] packet)
    {
        c.Cleanup.Enqueue(packet);
        if (!c.Cleaning) _ = DrainCleanup(c);
    }

    private async Task DrainCleanup(Call c)
    {
        c.Cleaning = true;
        try
        {
            while (call == c && c.Ready && CanUseDesktop && c.Cleanup.TryDequeue(out var next))
                await SendInputPacket(c, next);
        }
        finally { c.Cleaning = false; }
    }

    private static void DropPartial(Call c, Guid group, int id)
    {
        if (c.Book.Checkpoints.TryRemove((group, id), out var place)) _ = Task.Run(place.DiscardPaused);
    }

    private void StopAttempt(Call c, bool keep, bool tellPeer = true)
    {
        int id = c.Receiving?.Id ?? c.Sending?.Id ?? 0;
        if (c.Receiving is { } receiver)
        {
            receiver.Interrupted = keep;
            DiscardIncoming(c);
        }
        if (c.Sending is { } sender)
        {
            sender.Interrupted = keep;
            sender.Stop.Cancel();
            if (!c.Viewer) c.Sending = null;
        }
        if (tellPeer && id != 0 && call == c)
            _ = SendInputPacket(c, PasteWire.Message(keep ? PasteKind.Interrupted : PasteKind.Cancel, id));
    }

    private void ChangeJob(Call c, int id, string action)
    {
        if (call != c || c.Book.Queue is not { } queue) return;
        if (id == 0)
        {
            if (action == "清空") { CancelQueue(c); return; }
            queue.Waiting = false;
        }
        else if (queue.Jobs.Find(j => j.Pick.Id == id) is { } job)
        {
            if (job == c.ActiveJob && (c.Sending?.Finishing == true || c.Receiving?.Finishing == true))
            { c.Window.PasteStatus("這一筆正在核對存檔，請稍候。"); return; }
            if (action is "取消" or "暫停")
            {
                bool cancel = action == "取消";
                job.State = cancel ? JobState.Cancelled : JobState.Paused;
                if (job == c.ActiveJob) StopAttempt(c, !cancel);
                else if (cancel) FinishJob(c, queue, job, true);
            }
            else
            {
                if (job == c.ActiveJob) return;
                job.State = JobState.Ready;
            }
        }
        if (queue.Jobs.Count == 0) c.Book.Queue = null;
        RefreshJobs(c);
        if (c.Book.Queue != null) _ = PumpQueue(c, queue);
    }

    private void CancelQueue(Call c)
    {
        if (c.Book.Queue is not { } queue) return;
        if (c.ActiveJob != null) StopAttempt(c, false);
        foreach (var job in queue.Jobs.ToArray()) FinishJob(c, queue, job, true);
        c.Book.Queue = null;
        RefreshJobs(c);
        c.Window.PasteStatus("已取消傳送。");
    }

    private void ReorderJobs(Call c, int id, int target)
    {
        if (c.Book.Queue is not { } queue) return;
        int from = queue.Jobs.FindIndex(j => j.Pick.Id == id);
        int to = queue.Jobs.FindIndex(j => j.Pick.Id == target);
        if (from < 0 || to < 0 || from == to || queue.Jobs[from] == c.ActiveJob || queue.Jobs[to] == c.ActiveJob) return;
        var job = queue.Jobs[from];
        queue.Jobs.RemoveAt(from);
        queue.Jobs.Insert(to, job);
        RefreshJobs(c);
    }
}
