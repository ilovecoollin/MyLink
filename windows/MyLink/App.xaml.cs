using System.Threading;
using System.Windows;

namespace MyLink;

public partial class App : Application
{
    private Mutex? single;
    internal static bool OpenSetup { get; private set; }
    protected override void OnStartup(StartupEventArgs e)
    {
        OpenSetup = e.Args is ["--setup"];
        if (e.Args is ["--check-package"])
        {
            // Exercise the packaged WPF resources without loading any saved profile.
            var window = new MainWindow();
            ((FrameworkElement)window.Content).Measure(new Size(944, 672));
            Shutdown(window.InspectButton.IsEnabled && window.AddressBox.Text.Length == 0 ? 0 : 1);
            return;
        }
        single = new Mutex(true, @"Local\MyLink.Personal.Client", out bool first);
        if (!first)
        {
            MessageBox.Show("MyLink 已經開啟，請從工作列切換到原來的視窗。", "MyLink Personal");
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        single?.Dispose();
        base.OnExit(e);
    }
}
