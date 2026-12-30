using System.IO;

namespace MyLink;

internal enum VideoCodec { Auto, Hevc, Avc, Jpeg }
internal enum VideoQuality { Auto, Smooth, Clear, Ultra }
internal enum VideoResolution { Legacy, Auto, Original, Uhd, Qhd, FullHd, Hd }
internal enum FrameTarget { Auto, Fps30, Fps45, Fps60 }

// The capability probe is a regular frame request for pre-0.2.16 clients.
// Only after an authenticated acknowledgement use the new feedback format.
internal readonly record struct VideoSettings(VideoCodec Codec, VideoQuality Quality, FrameTarget Target,
    VideoResolution Resolution = VideoResolution.Legacy)
{
    internal const byte Ready = 0xF8;
    internal const ushort Marker = 0x5A00;
    internal static readonly DesktopInput Probe = new(DesktopAction.Frame, 0x4D4C, 11);
    internal const byte SizeReady = 0xF9;
    private const ushort SizeMarker = 0x6000;
    internal static readonly DesktopInput SizeProbe = new(DesktopAction.Frame, 0x4D4C, 12);
    internal static bool Sized(ushort x) => (x & 0xfe00) == SizeMarker;
    internal int EncoderQuality => Quality switch
    {
        VideoQuality.Smooth => 20, VideoQuality.Clear => 75, VideoQuality.Ultra => 90, _ => 50
    };
    internal int MaxFps => Target switch { FrameTarget.Fps30 => 30, FrameTarget.Fps45 => 45, _ => 60 };

    internal DesktopInput Request(int level, int decodeMs) => new(DesktopAction.Frame,
        (ushort)((Resolution == VideoResolution.Legacy ? Marker : SizeMarker | ((int)Resolution << 6)) |
            (int)Codec | ((int)Quality << 2) | ((int)Target << 4)), (ushort)((level << 8) | decodeMs));

    internal static VideoSettings Parse(DesktopInput request)
    {
        bool sized = Sized(request.X);
        var resolution = sized ? (VideoResolution)((request.X >> 6) & 7) : VideoResolution.Legacy;
        if ((request.Y >> 8) >= RelayVideo.Levels ||
            (sized ? resolution is <= VideoResolution.Legacy or > VideoResolution.Hd :
             (request.X & 0xffc0) != Marker || (request.X & 12) == 12))
            throw new InvalidDataException();
        return new((VideoCodec)(request.X & 3), (VideoQuality)((request.X >> 2) & 3),
            (FrameTarget)((request.X >> 4) & 3), resolution);
    }

    // A manual choice is a ceiling. Auto also reduces pixel count when
    // congestion persists. Never manufacture detail by upscaling the source.
    internal int OutputWidth(int source, bool relay, int level)
    {
        int cap = Resolution switch
        {
            VideoResolution.Hd => 1280,
            VideoResolution.FullHd or VideoResolution.Legacy => 1920,
            VideoResolution.Qhd => 2560,
            VideoResolution.Auto when relay => level switch
            {
                0 when Quality != VideoQuality.Smooth => 3840,
                <= 1 => 2560, <= 3 => 1920, _ => 1280
            },
            VideoResolution.Auto => level switch { <= 1 => 3840, 2 => 2560, <= 4 => 1920, _ => 1280 },
            _ => 3840
        };
        return Math.Min(source, cap) switch { >= 3840 => 3840, >= 2560 => 2560, >= 1920 => 1920, _ => 1280 };
    }

    internal (int Fps, int Mbps) RelayTarget(int level, bool hevc, int width = 1920)
    {
        var (fps, rate) = BaseRelay(level, hevc);
        if (Resolution == VideoResolution.Legacy) return (fps, rate);
        // Limit the cloud budget independently from the LAN encoder.
        if (width > 1920)
        {
            rate = width == 3840 ? level switch { 0 => 32, 1 => 22, 2 => 14, 3 => 8, 4 => 4, _ => 2 }
                : level switch { 0 => 18, 1 => 12, 2 => 8, 3 => 5, 4 => 3, _ => 1 };
            rate = Quality switch
            {
                VideoQuality.Smooth => rate * 3 / 4,
                VideoQuality.Clear => rate * 9 / 8,
                VideoQuality.Ultra => rate * 5 / 4,
                _ => rate
            };
        }
        else if (Quality == VideoQuality.Ultra) rate = Math.Min(14, rate * 2);
        else if (Quality == VideoQuality.Auto && level < 2) rate += 2;
        if (width == 1280) rate = rate * 2 / 3;
        return (fps, Math.Max(1, rate));
    }

    private (int Fps, int Mbps) BaseRelay(int level, bool hevc)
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
