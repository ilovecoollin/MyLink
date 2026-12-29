using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MyLink;

internal static partial class Program
{
    private sealed class FakeSurface : IDesktopSurface
    {
        public List<DesktopInput> Inputs { get; } = [];
        public bool Available { get; set; } = true;
        public int Releases;
        public void Release() => Releases++;
        public void Apply(DesktopInput input) => Inputs.Add(input);
        public byte[] Capture()
        {
            using var sample = new System.Drawing.Bitmap(1920, 1080);
            using (var canvas = System.Drawing.Graphics.FromImage(sample))
            {
                canvas.Clear(System.Drawing.Color.SteelBlue);
                canvas.FillEllipse(System.Drawing.Brushes.Gold, 200, 200, 100, 100);
            }
            return WindowsSurface.Encode(sample);
        }
    }

    private static T? FindVisual<T>(DependencyObject item, Func<T, bool> filter) where T : DependencyObject
    {
        if (item is T typed && filter(typed)) return typed;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            if (FindVisual(VisualTreeHelper.GetChild(item, i), filter) is { } result) return result;
        return null;
    }

    private static void DoubleClick(MainWindow view, string name)
    {
        view.UpdateLayout();
        var tile = FindVisual<Border>(view.Rows, b => b.Focusable &&
            b.DataContext is MainWindow.DeviceCard card && card.Title == name) ?? throw new Exception("Tile not found: " + name);
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        typeof(MouseButtonEventArgs).GetProperty(nameof(args.ClickCount))!.SetValue(args, 2);
        tile.RaiseEvent(args);
        Expect(args.Handled, "Double click not handled");
    }

    private static async Task Desktop()
    {
        var origin = new Uri("http://127.0.0.1:8812");
        using var http = new HttpClient { BaseAddress = origin };
        http.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        var service = new PersonalService(origin);
        var instance = (await service.Inspect()).Instance;
        var admin = new Profile(service.Address, instance, Environment.GetEnvironmentVariable("FIXTURE_OWNER_BROWSER"),
            Environment.GetEnvironmentVariable("FIXTURE_OWNER_SESSION"));
        var original = await service.Me(admin);
        var (paired, _) = await service.SignIn(new Profile(service.Address, instance), Entry.Join, "Code only", "desktop",
            (await service.Pair(admin)).Code);
        // Simulate two old sessions that did not yet carry desktop permission.
        var (previous, member) = await service.SignIn(new Profile(service.Address, instance), Entry.Join,
            "測試電腦 B", "desktop", (await service.Pair(admin)).Code);
        var existing = new[] { original.Current, member.Current };
        Expect(!member.Devices.Any(d => existing.Contains(d.Id) && d.DesktopEnrolled), "Not legacy sessions");
        (await http.PostAsJsonAsync("fixture?upgrade", existing)).EnsureSuccessStatusCode();
        var stores = new List<ProfileStore>();
        var windows = new List<MainWindow>();
        MainWindow Open(FakeSurface fake)
        {
            var store = new ProfileStore(Path.GetFullPath($"artifacts/desktop-{Guid.NewGuid():N}.dat"));
            stores.Add(store);
            var view = new MainWindow(store, _ => new PersonalService(origin))
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Opacity = 0, CreateSurface = () => fake
            };
            view.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };
            windows.Add(view);
            view.Show();
            return view;
        }

        async Task Verify(MainWindow view)
        {
            (await http.PostAsync("fixture", null)).EnsureSuccessStatusCode();
            view.EmailBox.Text = "Teacher@example.com";
            var login = Click(view, view.EnterButton);
            string mail = "";
            for (int i = 0; i < 50 && mail == ""; ++i)
            {
                await Task.Delay(50);
                mail = await http.GetFromJsonAsync<string>("fixture") ?? "";
            }
            Expect(mail.Contains("操作鍵盤"), "Missing control disclosure: " + view.Message.Text);
            var token = Regex.Match(mail, "#approve=([A-Za-z0-9_-]{43})").Groups[1].Value;
            (await http.PostAsJsonAsync("api/email/approve", new { instance, token })).EnsureSuccessStatusCode();
            await login;
            await Until(() => view.Status.Text == "即時同步", "Verification failed: " + view.Message.Text);
        }

        async Task Connect(MainWindow from, MainWindow to, string name, FakeSurface fake)
        {
            DoubleClick(from, name);
            await Until(() => from.RemoteWindow?.HasFrame == true || from.RemoteWindow == null, "No image");
            var viewer = from.RemoteWindow;
            Expect(viewer?.HasFrame == true && to.RemoteWindow?.IsVisible == true,
                "No visible pair: " + from.Message.Text + " / " + to.Message.Text);
            var screen = FindVisual<Image>(viewer!, i => i.Source != null)!;
            Expect(screen.Source.Width > 0 && screen.Source.Width <= 1440, "Bad display");
            fake.Inputs.Clear();
            foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, Key.A)
                { RoutedEvent = routed });
            screen.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
            await Until(() => fake.Inputs.Any(i => i.Action == DesktopAction.Wheel && i.Value == 120), "No input");
            Expect(fake.Inputs.Take(2).SequenceEqual(new[] {
                new DesktopInput(DesktopAction.KeyDown, Value: 65),
                new DesktopInput(DesktopAction.KeyUp, Value: 65)
            }), "Key events missing or reordered");
            Expect(to.RemoteWindow!.Topmost, "No visible stop indicator");
        }

        try
        {
            var left = new FakeSurface();
            var right = new FakeSurface();
            var a = Open(left);
            var b = Open(right);
            await a.ResumeProfile(admin);
            await Until(() => a.Status.Text == "即時同步", "No original owner");
            Expect(a.AllowDesktop.IsChecked == true && !a.DesktopTip.Text.Contains("Email"), "Unexpected second authorization");
            Expect(a.PairButton.IsVisible && a.Rows.Items.Cast<MainWindow.DeviceCard>().First().Device.Id == original.Current,
                "Lost owner or duplicate device");
            await b.ResumeProfile(previous);
            await Until(() => b.Status.Text == "即時同步", "Original peer did not resume");
            Expect(b.AllowDesktop.IsChecked == true, "Original peer required opt-in");
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Count(c => c.Device.DeviceControl) == 2, "Missing verified clients");
            var third = new FakeSurface();
            var c = Open(third);
            await c.ResumeProfile(paired);
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Any(d => d.Title == "Code only" && d.Device.Online),
                "No backup client");
            Expect(!a.Rows.Items.Cast<MainWindow.DeviceCard>().Single(d => d.Title == "Code only").Device.DeviceControl,
                "Client flag granted desktop access without email");
            DoubleClick(c, "新辦公室");
            await Until(() => c.RemoteWindow == null, "Unverified connection accepted");
            Expect(a.RemoteWindow == null, "Unauthorized offer");
            Preview(a, "windows-desktop");
            await Connect(a, b, "測試電腦 B", right);
            await Click(b, b.RemoteWindow!.Disconnect);
            await Until(() => a.RemoteWindow == null && b.RemoteWindow == null, "Stop did not disconnect both");
            Expect(right.Releases == 1, "Inputs not released");
            await Connect(b, a, "新辦公室", left);
            Expect(await http.GetFromJsonAsync<string>("fixture") == "", "Connection sent a redundant login message");
            left.Available = false;
            await Until(() => a.RemoteWindow == null && b.RemoteWindow == null, "Lock did not disconnect");
            Expect(left.Releases == 1, "Inputs not released on lock");
            b.AllowDesktop.IsChecked = false;
            await Task.Delay(3100);
            DoubleClick(a, "測試電腦 B");
            await Until(() => a.RemoteWindow == null, "Pause ignored");
            Expect(b.RemoteWindow == null && right.Releases == 1, "Unexpected share while paused");
            // Once the third computer verifies the mailbox, the two non-owner
            // computers can take turns in either direction without the owner.
            await c.ResumeProfile(paired with { Session = null });
            c.DeviceBox.Text = "Code only";
            await Verify(c);
            b.AllowDesktop.IsChecked = true;
            Expect(!b.PairButton.IsVisible && !c.PairButton.IsVisible, "Unexpected change in device roles");
            await Until(() => b.Rows.Items.Cast<MainWindow.DeviceCard>().Count(r => r.Device.DeviceControl) == 3,
                "Missing third verified device");
            await Connect(c, b, "測試電腦 B", right);
            DoubleClick(a, "Code only");
            await Until(() => a.RemoteWindow == null, "Busy client accepted second call");
            Expect(c.RemoteWindow?.HasFrame == true, "Busy rejection interrupted original call");
            await Click(c, c.RemoteWindow!.Disconnect);
            await Until(() => b.RemoteWindow == null && c.RemoteWindow == null, "Viewer stop did not end session");
            await Connect(b, c, "Code only", third);
            await service.Logout(previous);
            await Until(() => c.RemoteWindow == null, "Remote client exit did not stop sharing");
            Expect(third.Releases == 1, "Held keys not released after disconnect");
            Expect(!(await service.Me(admin)).Devices.Single(d => d.Id == member.Current).DesktopEnrolled, "Logout retained grant");
            Console.WriteLine("PASS two-way desktop, old sessions without re-login or mail, logout revoked, WPF double-click, JPEG, keyboard, wheel, stop, lock, pause, disconnect, backup denial, owner preservation, non-owner pair both ways, busy rejection");
        }
        finally
        {
            foreach (var window in windows) window.Close();
            foreach (var store in stores) store.Forget();
        }
    }
}
