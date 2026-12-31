namespace MyLink;

internal sealed class PasteMeter
{
    private long total, bytes, lastTime, sampleTime, sampleBytes;
    private bool resumed;
    private double rate;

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
        string speed = rate >= 1048576 ? $"{rate / 1048576:F1} MiB/s" :
            rate > 0 ? $"{rate / 1024:F1} KiB/s" : "正在測速";
        double seconds = (total - bytes) / rate;
        string eta = rate <= 0 ? "估算中" : seconds >= 86400 ? $"{seconds / 86400:F1} 天" :
            TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss");
        window.PasteStatus($"{action}　{Math.Floor(100d * bytes / total)}%　{Size(bytes)} / {Size(total)}\n{speed}　剩餘 {eta}", true);
    }

    private static string Size(long n) => n switch
    {
        >= 1073741824 => $"{n / 1073741824d:F2} GiB",
        >= 1048576 => $"{n / 1048576d:F1} MiB",
        >= 1024 => $"{n / 1024d:F1} KiB",
        _ => $"{n} B"
    };
}
