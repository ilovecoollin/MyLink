using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MyLink;

internal static partial class Program
{
    // Inspect the actual TextBlock produced by the card template, not the source array.
    private static bool Displayed(DependencyObject root, string name)
    {
        if (root is TextBlock { IsVisible: true } label && label.Text == name && label.ActualWidth > 0)
            return true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            if (Displayed(VisualTreeHelper.GetChild(root, i), name)) return true;
        return false;
    }

    private static MainWindow TestWindow(ProfileStore store, PersonalService service)
    {
        var window = new MainWindow(store, _ => service)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Opacity = 0
        };
        window.Show();
        return window;
    }

    private static async Task VerifyReceiver(int port)
    {
        var service = new PersonalService(new Uri($"http://127.0.0.1:{port}"));
        var profile = new Profile(service.Address, (await service.Inspect()).Instance, null, new string('s', 43));
        var store = new ProfileStore(Path.GetFullPath($"artifacts/receiver-{Guid.NewGuid():N}.dat"));
        var view = TestWindow(store, service);
        try
        {
            await view.ResumeProfile(profile);
            await Until(() => Displayed(view.Rows, "Office"), "Missing first card");
            var title = LabelAt(view, 1);
            var tip = (ToolTip)title.ToolTip;
            tip.PlacementTarget = title;
            Expect(title.Text == "Office" && tip.Content as string == title.Text, "Initial title mismatch");
            var watch = Stopwatch.StartNew();
            await Until(() => Displayed(view.Rows, "New Office"), "Missed independent notification");
            Expect(watch.ElapsedMilliseconds < 3000, "Late name on receiving computer");
            Expect(LabelAt(view, 1) == title && title.Text == "New Office" && tip.Content as string == title.Text,
                "The existing title and its tooltip must update together");
            await Task.Delay(1000);
            Expect(Displayed(view.Rows, "New Office") && !Displayed(view.Rows, "Office"),
                "Stale WebSocket broadcast overwrote the newer device card");
            Console.WriteLine("PASS receiver recovery and delayed frame rejection");
        }
        finally { view.Close(); store.Forget(); }
    }

    // Opt-in only. The disposable deployment and random instance must be supplied by the test runner.
    private static async Task RenameCloud()
    {
        var uri = Profile.Parse(Environment.GetEnvironmentVariable("MYLINK_TEST_URL") ?? "");
        var instance = Guid.Parse(Environment.GetEnvironmentVariable("MYLINK_TEST_INSTANCE") ?? "");
        Expect(Regex.IsMatch(uri.Host, @"^mylink-check-[a-f0-9]{14}\."), "Not a temporary worker");
        var a = new PersonalService(uri);
        var b = new PersonalService(uri);
        var target = new Profile(a.Address, instance);
        var info = await a.Inspect(target);
        var folder = Path.GetFullPath(Path.Combine("artifacts", instance.ToString("N")));
        var first = new ProfileStore(Path.Combine(folder, "a.dat"));
        var second = new ProfileStore(Path.Combine(folder, "b.dat"));
        var third = new ProfileStore(Path.Combine(folder, "c.dat"));
        if (info.Registration == true)
        {
            var (admin, _) = await a.SignIn(target, Entry.Create, "Office", "desktop",
                Environment.GetEnvironmentVariable("MYLINK_TEST_INVITE") ?? "", "Display test");
            first.Save(admin);
        }
        var profile = first.Read() ?? throw new InvalidOperationException("Missing fixture");
        Expect(profile.Instance == instance && profile.Address == a.Address, "Mismatched test fixture");
        foreach (var (store, label) in new[] { (second, "Home"), (third, "Classroom") })
        {
            if (store.Read() != null) continue;
            var (paired, _) = await b.SignIn(target, Entry.Join, label, "laptop", (await a.Pair(profile)).Code);
            store.Save(paired);
        }
        var owner = TestWindow(first, a);
        var peer = TestWindow(second, b);
        var observer = TestWindow(third, new PersonalService(uri));
        try
        {
            var windows = new[] { owner, peer, observer };
            await Task.WhenAll(windows.Select(w => w.Start()));
            await Until(() => windows.All(w => w.Summary.Text.StartsWith("3 台")), "All three test clients online");
            var max = 0L;
            async Task Change(MainWindow from, MainWindow to, int idle)
            {
                if (idle > 0) await Task.Delay(idle);
                var name = "PC-" + Guid.NewGuid().ToString("N")[..8];
                from.RenameForm.Visibility = Visibility.Visible;
                from.RenameBox.Text = name;
                var watch = Stopwatch.StartNew();
                var saved = Click(from, from.SaveNameButton);
                while ((!saved.IsCompleted || windows.Any(w => !Displayed(w.Rows, name))) && watch.ElapsedMilliseconds < 3000)
                    await Task.Delay(10);
                await saved;
                var shown = watch.ElapsedMilliseconds;
                Console.WriteLine($"Cloud WPF {(from == owner ? "A->B+C" : "B->A+C")}, idle {idle} ms, saved and all labels {shown} ms");
                max = Math.Max(max, shown);
                void VerifyLabels()
                {
                    Expect(Displayed(to.Rows, name), "Other device did not render name");
                    Expect(Displayed(observer.Rows, name), "Third device did not render name");
                    Expect(Displayed(from.Rows, name), "Sender did not render saved name");
                }
                VerifyLabels();
                await Task.Delay(200);
                VerifyLabels();
            }
            await Change(peer, owner, 0);
            await Change(owner, peer, 500);
            await Change(peer, owner, 23000);
            await Change(owner, peer, 30000);
            await Change(peer, owner, 0);
            await Change(owner, peer, 0);
            Expect(max < 3000, "Displayed name late");
            Console.WriteLine($"PASS remote WPF labels under 3 seconds, max {max} ms");
        }
        finally { observer.Close(); peer.Close(); owner.Close(); }
    }
}
