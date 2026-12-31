using MyLink;
using System.IO;
using System.Windows;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task StartupTest()
    {
        var dir = Directory.CreateTempSubdirectory("MyLink-Startup-");
        try
        {
            var profile = new ProfileStore(Path.Combine(dir.FullName, "test.dat"));
            string folder = Directory.CreateDirectory(Path.Combine(dir.FullName, "啟動 捷徑")).FullName;
            var exe = Path.Combine(dir.FullName, "MyLink 測試.exe");
            File.Copy(typeof(Program).Assembly.Location, exe);
            StartupSettings Reopen() => new(folder, exe, dir.FullName);
            MainWindow Launch(bool setup = false)
            {
                var view = new MainWindow(profile, _ => throw new Exception("Unexpected network"))
                {
                    LaunchSettings = Reopen(), LocalNetworks = () => [], ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, Top = -18000
                };
                view.PrepareLaunch(setup);
                view.Loaded += First;
                void First(object sender, RoutedEventArgs e)
                {
                    view.Loaded -= First;
                    view.StartHome(null);
                }
                view.Show();
                return view;
            }
            var settings = Reopen();
            Expect(!settings.Minimize && settings.Status() == StartupSettings.Registration.None, "Unexpected default");
            Expect(!App.RestoreOnRepeat(["--startup"]) && App.RestoreOnRepeat([]), "Duplicate launch");
            var window = Launch();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Expect(window.IsVisible && !window.InTray, "Fresh window not visible");
            SafetyClick(window.FeatureButton);
            SafetyClick(window.AutoStart);
            Expect(Reopen().Status() == StartupSettings.Registration.Enabled && !Reopen().Minimize,
                "Shortcut not created: " + window.LaunchNotice.Text);
            var link = File.ReadAllBytes(settings.Link);
            SafetyClick(window.StartInTray);
            Expect(window.IsVisible && Reopen().Minimize, "Should apply on next launch");
            Preview(window, "windows-startup");
            window.Close();
            window = Launch();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Expect(window.InTray && !window.IsVisible && window.IsLoaded && window.AssistPage.Visibility == Visibility.Visible,
                $"Not ready in tray: {window.InTray}, {window.IsVisible}, {window.IsLoaded}");
            window.RestoreWindow();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Expect(!window.InTray && window.IsVisible && window.Opacity == 1 && window.WindowState == WindowState.Normal,
                "Restore from tray");
            SafetyClick(window.FeatureButton);
            Expect(window.AutoStart.IsChecked == true && window.StartInTray.IsChecked == true, "Restart lost options");
            SafetyClick(window.AutoStart);
            Expect(!File.Exists(settings.Link) && Reopen().Minimize, "Disabling automatic launch changed tray preference");
            window.Close();
            window = Launch(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Expect(window.IsVisible && !window.InTray, "Explicit setup launch was hidden");
            SafetyClick(window.FeatureButton);
            SafetyClick(window.StartInTray);
            Expect(!Reopen().Minimize, "Tray switch stuck");
            SafetyClick(window.AutoStart);
            window.Close();
            window = Launch();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Expect(window.IsVisible && !window.InTray, "Autostart alone should show dashboard");
            File.Delete(settings.Link);
            SafetyClick(window.FeatureButton);
            Expect(window.AutoStart.IsChecked == false && !File.Exists(settings.Link), "Deleted shortcut recreated");
            window.Close();
            var other = new StartupSettings(folder, typeof(Program).Assembly.Location, dir.FullName);
            other.SetEnabled(true);
            Expect(settings.Status() == StartupSettings.Registration.Conflict, "Foreign link reported as ours");
            var foreign = File.ReadAllBytes(settings.Link);
            foreach (bool enabled in new[] { true, false })
            {
                try { settings.SetEnabled(enabled); throw new Exception("Changed a foreign shortcut"); }
                catch (IOException) { }
                Expect(File.ReadAllBytes(settings.Link).SequenceEqual(foreign), "Foreign shortcut changed");
            }
            other.SetEnabled(false);
            File.WriteAllBytes(settings.Link, link);
            settings.SetEnabled(false);
            Expect(!File.Exists(settings.Link), "Shortcut not removed");
            Console.WriteLine("PASS current-user startup shortcut, tray launch, restore, setup, independent toggles, external removal and conflict");
        }
        finally { dir.Delete(true); }
    }
}
