using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyLink;

// With the normal Windows timer granularity, a remaining 2 ms can take a
// whole refresh period. Use a one-shot timer for short waits during motion.
// Do not spin or change the machine's timer resolution.
internal sealed class FrameDelay : WaitHandle
{
    private FrameDelay() => SafeWaitHandle = CreateWaitableTimerExW(0, null, 2, 0x100002);

    internal static async Task Wait(int milliseconds, Task wake)
    {
        using var timer = new FrameDelay();
        long due = -milliseconds * TimeSpan.TicksPerMillisecond;
        if (timer.SafeWaitHandle.IsInvalid ||
            !SetWaitableTimer(timer.SafeWaitHandle, ref due, 0, 0, 0, false))
        {
            await Task.WhenAny(Task.Delay(milliseconds), wake);
            return;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(timer,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), done, milliseconds + 50, true);
        try { await Task.WhenAny(done.Task, wake); }
        finally { registration.Unregister(null); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
        nint callback, nint data, bool resume);
}
