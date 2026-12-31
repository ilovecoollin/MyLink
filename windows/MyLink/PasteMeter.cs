namespace MyLink;

internal sealed class PasteMeter
{
    internal string? Position;
    internal int JobId;
    private long total, bytes, lastTime, sampleTime, sampleBytes;
    private bool resumed;
    private double rate;
    private int[]? roots;
    private long[]? ends;
    private int row = -1, rootCount;
    private long scanned;

    // The manifest is in wire order. A folder and all its children belong
    // to the same copy gesture. Group boundaries are for display only.
    internal void Groups(int[] counts)
    {
        roots = counts;
        ends = new long[counts.Length];
    }

    internal void Entry(int parent, long length)
    {
        if (roots == null || ends == null) return;
        if (parent == -1 && (row < 0 || rootCount == roots[row]))
        {
            if (++row >= roots.Length) { roots = null; ends = null; return; }
            rootCount = 0;
        }
        if (row < 0) return;
        if (parent == -1) rootCount++;
        if (length > 0 && length <= long.MaxValue - scanned) scanned += length;
        ends[row] = scanned;
    }

    internal void Start(long length, long offset)
    {
        total = length;
        Resume(offset);
    }

    internal void Resume(long offset)
    {
        bytes = sampleBytes = offset;
        resumed = offset > 0;
        sampleTime = lastTime = 0;
        rate = 0;
    }

    internal void Advance(DesktopWindow? window, bool incoming, int size)
    {
        if (window == null || total <= 0 || size <= 0 || size > total - bytes) return;
        bytes += size;
        long now = Environment.TickCount64;
        if (lastTime == 0) sampleTime = now; // Exclude folder scanning and prefix verification.
        if (lastTime != 0 && now - lastTime < 200 && bytes != total) return;
        lastTime = now;
        if (now - sampleTime >= 200 || bytes == total && now > sampleTime)
        {
            double sample = (bytes - sampleBytes) * 1000d / Math.Max(1, now - sampleTime);
            rate = rate == 0 ? sample : rate * .7 + sample * .3;
            sampleTime = now;
            sampleBytes = bytes;
        }
        var action = resumed ? "續傳" : incoming ? "複製到本機" : "傳送";
        if (Position != null) action += Position;
        if (ends != null)
        {
            int current = Array.FindIndex(ends, end => end >= bytes);
            if (current >= 0) action += $"　第 {current + 1}/{ends.Length} 筆";
        }
        string speed = rate >= 1048576 ? $"{rate / 1048576:F1} MiB/s" :
            rate > 0 ? $"{rate / 1024:F1} KiB/s" : "正在測速";
        double seconds = (total - bytes) / rate;
        string eta = rate <= 0 ? "估算中" : seconds >= 86400 ? $"{seconds / 86400:F1} 天" :
            TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss");
        int percent = (int)Math.Floor(100d * bytes / total);
        window.JobProgress(JobId, percent);
        window.PasteStatus($"{action}　{percent}%　{Size(bytes)} / {Size(total)}\n{speed}　剩餘 {eta}", true);
    }

    private static string Size(long n) => n switch
    {
        >= 1073741824 => $"{n / 1073741824d:F2} GiB",
        >= 1048576 => $"{n / 1048576d:F1} MiB",
        >= 1024 => $"{n / 1024d:F1} KiB",
        _ => $"{n} B"
    };
}
