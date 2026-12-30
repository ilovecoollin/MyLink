using MyLink;
using System.Drawing;

internal static partial class Program
{
    private static void TestDesktopActivity()
    {
        var idle = new DesktopActivity();
        idle.Input(DesktopInput.Negotiate, 0);
        idle.Input(DesktopInput.Reset, 0);
        idle.Input(new(DesktopAction.Wheel), 0);
        Expect(idle.Report(1000) == null, "Protocol traffic counted as input");
        idle.Input(new(DesktopAction.Move, 250, 125), 1700);
        Expect(idle.Report(2000) == 300, "Mouse motion missing");
        idle.Input(new(DesktopAction.Move, 250, 125), 2400);
        Expect(idle.Report(12000) == null, "Stationary pointer counted as motion");
        idle.Input(new(DesktopAction.KeyDown, Value: 65), 13100);
        Expect(idle.Report(14000) == 900, "Keyboard input missing");
        idle.Input(new(DesktopAction.Text, Text: "測試"), 15300);
        Expect(idle.Report(16000) == null && idle.Report(24000) == 8700, "Input batching extended deadline");
        idle.Playback(26000);
        idle.Playback(33400);
        Expect(idle.Report(34000) == 600 && idle.Report(45000) == null, "Pause renewed session");
        idle.Playback(46000);
        Expect(idle.Report(78000) == null, "Forwarded stale activity");

        using var motion = new VideoMotion();
        using var canvas = new Bitmap(1280, 720);
        for (int i = 0; i < 120; i++)
        {
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(i < 60 ? Color.Black : Color.Gray);
                g.FillRectangle(i % 2 == 0 ? Brushes.White : Brushes.Blue, 12, 14, 14, 24);
            }
            motion.Observe(canvas, i * 1000);
            Expect(!motion.TakeActivity(), "Blinking caret, static frame or one scene change counted as video");
        }
        for (int i = 0; i < 6; i++)
        {
            using (var g = Graphics.FromImage(canvas))
                g.FillRectangle(i % 2 == 0 ? Brushes.White : Brushes.Blue, 12, 14, 320, 180);
            motion.Observe(canvas, (120 + i) * 1000);
            Expect(motion.TakeActivity() == (i > 0), "Silent windowed playback not detected");
        }
        Console.WriteLine("PASS input, coalescing, paused and playing frames, static UI and caret");
        if (Environment.GetEnvironmentVariable("MYLINK_H264_CHECK") != "1") return;
        using var gpu = new TestTexture(true);
        using var probe = new VideoMotion();
        for (int i = 0; i < 10; ++i)
        {
            gpu.SampleMotion(probe, Math.Min(i, 5) * 13, 1000 * i);
            Expect(probe.TakeActivity() == (i is >= 2 and <= 5), "4K GPU playback or pause detection failed");
        }
        Console.WriteLine("PASS 4K GPU silent playback and pause on sparse samples");
    }
}
