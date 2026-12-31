namespace MyLink;

// Shared by both directions. Never exceed the transport's existing credit limit.
// Keep the wire ACK cadence compatible with clients that predate the center.
internal sealed class PastePacing(bool direct, int mbps)
{
    private readonly int ceiling = direct ? Math.Clamp(mbps / 200 + 2, 2, PasteWire.MaxBatches) : 1;
    private int credits = 1, burst;
    private long backoff;
    internal int Window { get; private set; } = 1;
    internal bool Interactive { get; private set; }

    internal void Sample(long now, long inputAt, long congestedUntil, long writeMs)
    {
        if (writeMs >= 40) backoff = now + 750;
        Interactive = inputAt > 0 && now - inputAt < 450 || now < congestedUntil || now < backoff;
        if (Interactive) credits = 1;
        else burst = 0;
        Window = credits;
    }

    internal void Acknowledged()
    {
        if (!Interactive && credits < ceiling) Window = ++credits;
    }

    internal bool GiveWay(int bytes)
    {
        if (!Interactive || (burst += bytes) < (direct ? 128 * 1024 : 32 * 1024)) return false;
        burst = 0;
        return true;
    }
}
