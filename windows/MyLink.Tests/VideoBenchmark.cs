using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;
using Image = System.Windows.Controls.Image;

internal static partial class Program
{
    // Opt-in, reproducible load test through the actual viewer, loopback TCP,
    // encoder and decoder. No physical desktop pixels or OS input are used.
    private static async Task MeasureVideo(DesktopWindow viewer, FakeSurface host)
    {
        var image = FindVisual<Image>(viewer, i => i.Source != null)!;
        var source = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        foreach (var (width, fps) in new[] { (1920, 30), (3840, 60) })
        {
            using var scene = new Bitmap(width, width * 9 / 16, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, width, scene.Height), Color.SlateBlue, Color.Gold, 51))
            using (var g = Graphics.FromImage(scene))
            {
                g.FillRectangle(brush, 0, 0, width, scene.Height);
                var random = new Random(42);
                for (int i = 0; i < 5000; ++i)
                    g.FillEllipse(i % 2 == 0 ? Brushes.Navy : Brushes.Olive, random.Next(width), random.Next(scene.Height), 30, 30);
                for (int y = 10; y < scene.Height; y += 61)
                    g.DrawString("MyLink Desktop 1080p    0123456789", SystemFonts.DefaultFont, Brushes.White, y, y);
            }
            int last = -1;
            long bytes = 0;
            var clock = Stopwatch.StartNew();
            var intervals = new List<double>();
            double previous = 0;
            void Displayed(object? sender, EventArgs e)
            {
                var now = clock.Elapsed.TotalMilliseconds;
                if (previous > 0) intervals.Add(now - previous);
                previous = now;
            }
            var moves = new List<double>();
            host.Pattern = () =>
            {
                int index = (int)(clock.Elapsed.TotalSeconds * fps);
                if (index == last) return [];
                last = index;
                using (var g = Graphics.FromImage(scene))
                {
                    g.FillRectangle(Brushes.SteelBlue, 0, 0, width, 160);
                    g.FillRectangle(Brushes.Gold, index * 19 % (width - 120), 20, 120, 120);
                }
                var frame = WindowsSurface.Encode(scene, true, highBandwidth: host.HighBandwidth);
                Interlocked.Add(ref bytes, frame.Length);
                return frame;
            };
            await Task.Delay(450);
            var start = clock.Elapsed.TotalSeconds;
            Interlocked.Exchange(ref bytes, 0);
            source.AddValueChanged(image, Displayed);
            try
            {
                while (clock.Elapsed.TotalSeconds - start < 2.5)
                {
                    await Task.Delay(85);
                    host.Inputs.Clear();
                    var sent = Stopwatch.GetTimestamp();
                    image.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
                        { RoutedEvent = System.Windows.UIElement.MouseMoveEvent });
                    while (host.Inputs.Count == 0 && Stopwatch.GetElapsedTime(sent).TotalSeconds < 1)
                        await Task.Delay(1);
                    Expect(host.Inputs.Any(i => i.Action == DesktopAction.Move), "Move lost during video");
                    moves.Add(Stopwatch.GetElapsedTime(sent, host.LastMove).TotalMilliseconds);
                }
            }
            finally
            {
                host.Pattern = null;
                source.RemoveValueChanged(image, Displayed);
            }
            var seconds = clock.Elapsed.TotalSeconds - start;
            await Task.Delay(150);
            Expect(viewer.Direct && intervals.Count > 5, "No live video");
            intervals.Sort();
            moves.Sort();
            Console.WriteLine($"Video {width}px/{fps} -> {intervals.Count / intervals.Sum() * 1000:F1} FPS, " +
                $"gap p95={intervals[(int)(intervals.Count * .95)]:F1} ms, {bytes * 8 / seconds / 1e6:F1} Mbps, " +
                $"move median={moves[moves.Count / 2]:F1} ms");
        }
    }
}
