using System.IO;

namespace MyLink;

// Only peers which acknowledged RelayOptions use these limits. The viewer
// controls both the number of requests in flight and the target bitrate.
internal sealed class RelayVideo
{
    internal const byte Ready = 0xF5, More = 0xF6, Last = 0xF7;
    internal const ushort Feedback = 0x4D57;
    internal const int MaxRequests = 8, ExtendedLimit = 16, Levels = 6, Chunk = 255 * 1024;
    internal static readonly (int Fps, int Mbps)[] Profiles = [(60, 8), (45, 6), (30, 4), (30, 2), (20, 1)];
    internal const int Initial = 2;
    internal int Level { get; private set; } = Initial;
    private int good, pressure;
    private long baseline = long.MaxValue, lastMotion;
    private int depth = 2;
    private MemoryStream? parts;

    // Include propagation and decode time but not an ever growing send queue.
    // Several frames can be on the wire without holding an unbounded history.
    internal int Observe(long elapsed, int size, bool encoded, int decodeMs)
    {
        var now = Environment.TickCount64;
        if (size <= 1)
        {
            if (now - lastMotion >= 300) depth = 1;
            return depth;
        }
        lastMotion = now;
        // Independent JPEG frames do not measure the paced video path.
        // Do not let a fast response before playback pin it to two requests.
        if (!encoded) return depth = size > 180 * 1024 || elapsed > 300 ? 1 : 2;
        if (baseline == long.MaxValue || elapsed < baseline) baseline = elapsed;
        else if (depth <= 2 && elapsed > baseline + 30)
            baseline += (elapsed - baseline) / 3;
        var fps = Profiles[Level].Fps;
        int budget = 1000 / fps;
        bool slow = elapsed > Math.Max(baseline + 90, depth * 1000 / fps + 75) ||
                    decodeMs > budget + 2;
        if (slow)
        {
            good = 0;
            if (++pressure >= 4)
            {
                Level = Math.Min(Level + 1, Profiles.Length - 1);
                pressure = 0;
                return depth = Math.Max(1, depth - 2);
            }
        }
        else
        {
            pressure = Math.Max(0, pressure - 1);
            if (Level > 0 && ++good >= 3 * fps)
            {
                if (baseline * Profiles[Level - 1].Fps < (MaxRequests - 1) * 1000 &&
                    decodeMs < 850 / Profiles[Level - 1].Fps) --Level;
                good = 0;
            }
        }
        int target = (int)Math.Clamp((baseline * Profiles[Level].Fps + 999) / 1000 + 1, 2, MaxRequests);
        if (slow && depth > 1) return depth;
        return depth = Math.Min(depth + 1, target);
    }

    private VideoSettings? selection;
    private int settling;

    // With protocol 0.2.16, the host reports time spent waiting for a
    // credit to be served. Subtract it before estimating transport delay.
    // A long, steady network round trip needs more in-flight requests, not
    // a lower bitrate. A growing delay indicates queuing on the network.
    internal int ObserveStream(VideoSettings settings, long elapsed, int serviceMs, int decodeMs, bool hevc,
        int width = 1920, bool first = false)
    {
        if (selection != settings)
        {
            selection = settings;
            Level = pressure = good = 0;
            settling = 12;
            baseline = long.MaxValue;
        }
        // Creating a new hardware transform can take several round trips.
        // Let queued frames drain before measuring the new steady-state path.
        if (first)
        {
            pressure = good = 0;
            settling = depth * 2 + 6;
        }
        lastMotion = Environment.TickCount64;
        int fps = settings.RelayTarget(Level, hevc).Fps;
        long transit = Math.Clamp(elapsed - serviceMs, 1, 2000);
        if (!first || baseline == long.MaxValue) baseline = Math.Min(transit, baseline);
        double interval = 1000d / fps;
        // A UHD intra frame can span several relay messages. A short
        // burst must not trigger a resolution change and a second keyframe.
        bool large = width > 1920;
        bool slow = transit > baseline + Math.Max(large ? 80 : 55, interval * 2.5) || decodeMs > interval + 2;
        if (settling > 0) --settling;
        else if (slow)
        {
            good = 0;
            int sustain = large && transit < baseline + 160 ? 12 : 4;
            if (++pressure >= sustain)
            {
                Level = Math.Min(Level + 1, Levels - 1);
                pressure = 0;
                settling = depth + 3;
                depth = Math.Max(2, depth - 2);
                return depth;
            }
        }
        else
        {
            pressure = Math.Max(pressure - 1, 0);
            if (Level > 0 && ++good >= 3 * fps)
            {
                --Level;
                good = 0;
                settling = depth;
            }
        }
        int target = Math.Clamp((int)Math.Ceiling(baseline / interval) + 2, 2, ExtendedLimit);
        if (slow && depth > 2) return depth;
        return depth = Math.Min(depth + 2, target);
    }

    // The existing Worker accepts 256 KiB including the authenticated envelope.
    // Only oversized video access units need multiple independently sealed
    // messages. Audio/control packets may arrive between the fragments.
    internal static IEnumerable<byte[]> Split(byte[] frame)
    {
        if (frame.Length > DesktopVideo.Limit || !DesktopVideo.IsVideo(frame))
            throw new InvalidDataException();
        for (int offset = 0; offset < frame.Length; offset += Chunk)
        {
            int count = Math.Min(Chunk, frame.Length - offset);
            var packet = new byte[count + 1];
            packet[0] = offset + count < frame.Length ? More : Last;
            Buffer.BlockCopy(frame, offset, packet, 1, count);
            yield return packet;
        }
    }

    internal byte[]? Assemble(byte[] packet)
    {
        if (packet[0] is not (More or Last))
        {
            if (parts != null) throw new InvalidDataException();
            return packet;
        }
        bool last = packet[0] == Last;
        if (packet.Length <= 1 || packet.Length > Chunk + 1 || (!last && packet.Length != Chunk + 1) ||
            (parts == null && (last || !DesktopVideo.IsVideo(packet.AsSpan(1)))) ||
            (parts?.Length ?? 0) + packet.Length - 1 > DesktopVideo.Limit)
            throw new InvalidDataException();
        parts ??= new MemoryStream();
        parts.Write(packet, 1, packet.Length - 1);
        if (!last) return null;
        var frame = parts.ToArray();
        parts.Dispose();
        parts = null;
        return frame;
    }
}
