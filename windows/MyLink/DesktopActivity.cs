using Windows.Media;
using Windows.Media.Control;

namespace MyLink;

// Only the host observes these events. The relay sees a session id and an age,
// never the key, cursor position, application name or media information.
internal sealed class DesktopActivity
{
    private long? pending, lastReport;
    private (ushort X, ushort Y)? lastPointer;

    internal void Input(DesktopInput input, long now)
    {
        if (input.Action is DesktopAction.Frame or DesktopAction.Release) return;
        if (input.Action == DesktopAction.Wheel && input.Value == 0) return;
        if (input.Action == DesktopAction.Move && lastPointer == (input.X, input.Y)) return;
        if (input.Action is DesktopAction.Move or DesktopAction.Down or DesktopAction.Up or DesktopAction.Wheel)
            lastPointer = (input.X, input.Y);
        pending = now;
    }

    internal void Playback(long now) => pending = now;
    internal void Transfer(long now) => pending = now;

    // Coalesce sustained activity without adding the batching delay to idle time.
    internal int? Report(long now)
    {
        if (pending is not long stamp || lastReport is long last && now - last < 10_000) return null;
        pending = null;
        if (now - stamp is < 0 or > 30_000) return null;
        lastReport = now;
        return (int)(now - stamp);
    }
}

// Some Windows players can report playback even during a long still shot.
// No audio capture is required. Unavailable media controls fall back to motion.
internal sealed class PlaybackMonitor
{
    internal readonly VideoMotion Motion = new();
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private Task<bool>? query;
    private long pollAfter;

    internal bool Poll(long now)
    {
        bool playing = Motion.TakeActivity();
        if (query is { IsCompleted: true })
        {
            playing |= query.IsCompletedSuccessfully && query.Result;
            query = null;
        }
        if (query == null && now >= pollAfter)
        {
            pollAfter = now + 3000;
            query = Task.Run(CheckVideo);
        }
        return playing;
    }

    private async Task<bool> CheckVideo()
    {
        try
        {
            manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var info = manager?.GetCurrentSession()?.GetPlaybackInfo();
            return info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing &&
                info.PlaybackType == MediaPlaybackType.Video;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
}
