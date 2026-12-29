using System.IO;

namespace MyLink;

internal enum VideoCodec { Auto, Hevc, Avc, Jpeg }
internal enum VideoQuality { Auto, Smooth, Clear }
internal enum FrameTarget { Auto, Fps30, Fps45, Fps60 }

// The capability probe is a regular frame request for pre-0.2.16 clients.
// Only after an authenticated acknowledgement use the new feedback format.
internal readonly record struct VideoSettings(VideoCodec Codec, VideoQuality Quality, FrameTarget Target)
{
    internal const byte Ready = 0xF8;
    internal const ushort Marker = 0x5A00;
    internal static readonly DesktopInput Probe = new(DesktopAction.Frame, 0x4D4C, 11);
    internal int MaxFps => Target switch { FrameTarget.Fps30 => 30, FrameTarget.Fps45 => 45, _ => 60 };

    internal DesktopInput Request(int level, int decodeMs) => new(DesktopAction.Frame,
        (ushort)(Marker | (int)Codec | ((int)Quality << 2) | ((int)Target << 4)), (ushort)((level << 8) | decodeMs));

    internal static VideoSettings Parse(DesktopInput request)
    {
        int flags = request.X & 255;
        if (flags >= 64 || (flags & 12) == 12 || (request.Y >> 8) >= RelayVideo.Levels)
            throw new InvalidDataException();
        return new((VideoCodec)(flags & 3), (VideoQuality)((flags >> 2) & 3), (FrameTarget)(flags >> 4));
    }

    internal (int Fps, int Mbps) RelayTarget(int level, bool hevc)
    {
        // Reduce bitrate before frames. Quality mode preserves detail longer,
        // while smooth mode protects frame cadence when the link tightens.
        var (fps, mbps) = level switch
        {
            0 => (60, hevc ? 6 : 8),
            1 => (60, hevc ? 4 : 6),
            2 => (45, hevc ? 3 : 4),
            3 => (45, 2),
            4 => (30, 2),
            _ => (20, 1)
        };
        if (Quality == VideoQuality.Smooth)
        {
            if (level == 2) fps = 60;
            mbps = Math.Max(1, mbps - (level < 2 ? 1 : 0));
        }
        if (Quality == VideoQuality.Clear)
        {
            if (level == 1) fps = 45;
            if (level == 3) fps = 30;
            if (level <= 2) mbps += (mbps + 1) / 2;
        }
        return (Math.Min(MaxFps, fps), mbps);
    }
}
