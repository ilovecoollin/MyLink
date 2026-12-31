using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Runtime.InteropServices;
using MyLink;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool CloseTestBrowser(nint window, uint message, nint w, nint l);

    // Explicit, interactive smoke test only. No clipboard access or key injection.
    private static async Task ShellPaste()
    {
        var dir = Directory.CreateTempSubdirectory("MyLink-Shell-");
        var tab = dir.CreateSubdirectory("作業 2");
        var shellBoard = new WindowsClipboard();
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        var before = new HashSet<nint>();
        foreach (dynamic item in shell.Windows()) before.Add((nint)(int)item.HWND);
        nint target = 0;
        try
        {
            Process.Start(new ProcessStartInfo(dir.FullName) { UseShellExecute = true });
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(125);
                nint foreground = shellBoard.Target;
                if (before.Contains(foreground) || foreground == 0) continue;
                foreach (dynamic item in shell.Windows())
                    if ((nint)(int)item.HWND == foreground && (string)item.Document.Folder.Self.Path == dir.FullName)
                        target = foreground;
                if (target != 0) break;
            }
            Expect(target != 0, "Test Explorer not foreground");
            await Task.Delay(500);
            var focused = PasteFolder.FocusedView(target);
            Expect(shellBoard.Destination(target) == dir.FullName, $"Wrong first folder, shell view {focused}");
            Console.WriteLine("PASS foreground Explorer folder");
            Expect(shellBoard.Destination(0) == null, "Accepted an unknown destination");
            if (shellBoard.Target != target) throw new Exception("Focus changed");
            var tabs = new List<object>();
            foreach (dynamic item in shell.Windows())
                if ((nint)(int)item.HWND == target) tabs.Add(item);
            await Task.Run(() =>
            {
                var buttons = AutomationElement.FromHandle(target).FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement button in buttons)
                {
                    var id = button.Current.AutomationId;
                    if (id is "AddButton" or "AddTabButton" or "NewTabButton" ||
                        button.Current.Name.Contains("新增索引標籤") || button.Current.Name.StartsWith("New tab"))
                    {
                        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                        return;
                    }
                }
                throw new Exception("Add tab button missing");
            });
            await Task.Delay(800);
            foreach (dynamic item in shell.Windows())
                if ((nint)(int)item.HWND == target && !tabs.Contains((object)item))
                    item.Navigate2(tab.FullName);
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(150);
                if (shellBoard.Target == target && shellBoard.Destination(target) == tab.FullName)
                {
                    Expect(PasteFolder.FocusedView(target) != focused, "Tab focus did not change");
                    Console.WriteLine("PASS second tab under same Explorer HWND");
                    return;
                }
            }
            throw new Exception($"Second tab unconfirmed, shell view {PasteFolder.FocusedView(target)}");
        }
        finally
        {
            var own = new HashSet<nint>();
            var other = new HashSet<nint>();
            foreach (dynamic item in shell.Windows())
            {
                nint hwnd = (nint)(int)item.HWND;
                if (before.Contains(hwnd)) continue;
                string path = (string)item.Document.Folder.Self.Path;
                if (path == dir.FullName || path == tab.FullName) own.Add(hwnd);
                else other.Add(hwnd);
            }
            foreach (var hwnd in own.Except(other)) CloseTestBrowser(hwnd, 0x10, 0, 0);
            await Task.Delay(400);
            tab.Delete();
            dir.Delete();
        }
    }
}
