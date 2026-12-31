using System.Threading;
using System.Windows;

namespace MyLink;

internal static class Launcher
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Do not initialize WPF or load the user's profile in the display helper.
        if (args is ["--display-helper", ..]) return DisplayLink.Run(args);
        if (args is ["--prepare-wizard"])
        {
            // Compatibility with /S /WITHWIZARD. No profile, browser or cloud access.
            // Match the installer's per-user data directory, including isolated /TEST runs.
            var data = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            using var wizard = new DeploymentWizard(System.IO.Path.Combine(AppContext.BaseDirectory, "Deploy"),
                string.IsNullOrEmpty(data) ? null : System.IO.Path.Combine(data, "MyLink", "WizardBackups"));
            try { wizard.Prepare(refresh: true); return 0; }
            catch (ClientError) { return 1; }
        }
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

public partial class App : Application
{
    private Mutex? single;
    private const string RestoreEvent = @"Local\MyLink.Personal.ShowWindow";
    private EventWaitHandle? signal;
    private RegisteredWaitHandle? listener;
    internal static bool OpenSetup { get; private set; }
    internal static bool ShowDashboard { get; private set; }
    internal static bool RestoreOnRepeat(string[] args) => args is not [StartupSettings.Arguments];

    protected override void OnStartup(StartupEventArgs e)
    {
        OpenSetup = e.Args is ["--setup"];
        ShowDashboard = OpenSetup || e.Args is ["--show"] or ["--check-package"];
        if (e.Args is ["--check-package"])
        {
            // Load both codecs from the package without opening any audio devices.
            using var encoder = new RemoteSound(false, new WindowsAudio());
            using var decoder = new RemoteSound(true, new WindowsAudio());
            // Exercise the packaged WPF resources without loading any saved profile.
            var window = new MainWindow();
            ((FrameworkElement)window.Content).Measure(new Size(944, 672));
            Shutdown(window.InspectButton.IsEnabled && window.AddressBox.Text.Length == 0 &&
                VirtualMonitor.DisplayBridgeVersion() == 1 && VideoHandle.VideoBridgeVersion() == 3 ? 0 : 1);
            return;
        }
        single = new Mutex(true, @"Local\MyLink.Personal.Client", out bool first);
        if (!first)
        {
            if (!RestoreOnRepeat(e.Args)) { Shutdown(); return; }
            if (EventWaitHandle.TryOpenExisting(RestoreEvent, out var existing))
            {
                using (existing) existing.Set();
            }
            else MessageBox.Show("MyLink 正在開啟，請稍候。", "MyLink Personal");
            Shutdown();
            return;
        }
        signal = new EventWaitHandle(false, EventResetMode.AutoReset, RestoreEvent);
        _ = Task.Run(() =>
        {
            try { PasteStaging.Sweep(new WindowsClipboard().Cache); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        });
        listener = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) =>
            Dispatcher.InvokeAsync(() => (MainWindow as MyLink.MainWindow)?.RestoreWindow()),
            null, Timeout.Infinite, false);
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        signal?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }
}
