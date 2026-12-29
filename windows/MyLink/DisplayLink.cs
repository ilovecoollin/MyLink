using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace MyLink;

internal interface IDisplayLink : IDisposable
{
    bool Active { get; }
    bool Failed { get; }
    void Renew();
    void Release();
}

// An elevated, short-lived copy of the client manages only a software display.
// Its input consists of local signals. It never receives paths, network packets,
// user input, profile data or pixels. There is no service or scheduled task.
internal sealed class DisplayLink : IDisplayLink
{
    private readonly EventWaitHandle stop, ready, share, pulse, active, failed;
    private Process? helper;
    private readonly string key;

    private DisplayLink(string key, bool create)
    {
        this.key = key;
        EventWaitHandle Signal(string name, EventResetMode mode = EventResetMode.ManualReset)
        {
            var path = @"Local\MyLink.Display." + key + "." + name;
            if (!create) return EventWaitHandle.OpenExisting(path);
            var handle = new EventWaitHandle(false, mode, path, out var fresh);
            if (!fresh) { handle.Dispose(); throw new InvalidOperationException(); }
            return handle;
        }
        stop = Signal("Stop");
        ready = Signal("Ready");
        share = Signal("Share");
        pulse = Signal("Pulse", EventResetMode.AutoReset);
        active = Signal("Active");
        failed = Signal("Failed");
    }

    public bool Active => active.WaitOne(0);
    public bool Failed => failed.WaitOne(0) || helper?.HasExited == true;
    public void Renew() { pulse.Set(); share.Set(); }
    public void Release() => share.Reset();

    internal static bool Elevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static async Task<DisplayLink> Start(bool setup)
    {
        var link = new DisplayLink(Guid.NewGuid().ToString("N"), true);
        try
        {
            if (!setup && !Elevated) throw new ClientError("請在本機勾選虛擬顯示器並允許 Windows 提示。");
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = true,
                Verb = Elevated ? "" : "runas",
                ArgumentList = { "--display-helper", Environment.ProcessId.ToString(), link.key, setup ? "setup" : "resume" }
            };
            link.helper = Process.Start(start)!;
            var deadline = Environment.TickCount64 + 120000;
            while (!link.ready.WaitOne(0))
            {
                if (link.helper.HasExited)
                    throw new ClientError(link.helper.ExitCode switch
                    {
                        2 => "驅動版本不符或套件驗證失敗。MyLink 不會替換其他版本的虛擬顯示驅動。",
                        3 => "無法下載虛擬顯示驅動。請檢查 GitHub 連線後再試。",
                        _ => "虛擬顯示器未啟用。請確認 Windows 允許安裝驅動程式，再重新勾選。"
                    });
                if (Environment.TickCount64 >= deadline) throw new ClientError("等候虛擬顯示器逾時，請重新勾選。");
                await Task.Delay(100);
            }
            return link;
        }
        catch { link.Dispose(); throw; }
    }

    public void Dispose()
    {
        stop.Set();
        helper?.Dispose();
        foreach (var signal in new[] { stop, ready, share, pulse, active, failed }) signal.Dispose();
    }

    internal static int Run(string[] args)
    {
        try
        {
            if (args is not ["--display-helper", var pid, var key, "setup" or "resume"] ||
                !int.TryParse(pid, out int id) || !Guid.TryParseExact(key, "N", out _) || !Elevated) return 1;
            using var parent = Process.GetProcessById(id);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || parent.Id == self.Id ||
                !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return 1;
            using var link = new DisplayLink(key, false);
            if (link.stop.WaitOne(0) || parent.HasExited || VirtualMonitor.DisplayBridgeVersion() != 1) return 1;
            if (!DisplayDriver.Staged())
            {
                if (args[3] != "setup") return 1;
                using var cancel = new CancellationTokenSource();
                var staging = DisplayDriver.Stage(cancel.Token);
                while (!staging.IsCompleted)
                    if (link.stop.WaitOne(200) || parent.HasExited) { cancel.Cancel(); break; }
                staging.GetAwaiter().GetResult();
            }
            link.Watch(parent);
            return 0;
        }
        catch (InvalidDataException) { return 2; }
        catch (System.Net.Http.HttpRequestException) { return 3; }
        catch { return 1; }
    }

    private void Watch(Process parent)
    {
        using var monitor = new DisplayLease(VirtualMonitor.Connect, VirtualMonitor.PreferFullHD);
        ready.Set();
        long lastPulse = 0;
        while (!stop.WaitOne(250) && !parent.HasExited)
        {
            long now = Environment.TickCount64;
            if (pulse.WaitOne(0)) lastPulse = now;
            bool sharing = share.WaitOne(0) && lastPulse != 0 && now - lastPulse < 5000;
            var state = monitor.Update(sharing, sharing ? MonitorState.Read() : default, now);
            if (state == DisplayStatus.Active) active.Set(); else active.Reset();
            if (state == DisplayStatus.Failed) failed.Set(); else failed.Reset();
        }
    }
}

internal enum DisplayStatus { Standby, Starting, Active, Failed }

internal sealed class DisplayLease(Func<IDisposable> connect, Action preferFullHD) : IDisposable
{
    private IDisposable? owned;
    private long? absentSince;
    private long deadline;
    private DisplayStatus status;

    internal DisplayStatus Update(bool sharing, MonitorState screen, long now)
    {
        if (!sharing || screen.Physical)
        {
            Dispose();
            return status = DisplayStatus.Standby;
        }
        if (status == DisplayStatus.Failed) return status;
        if (owned == null)
        {
            // Leave other apps' virtual screens and brief hot-plug gaps alone.
            if (screen.Virtual) { absentSince = null; return DisplayStatus.Standby; }
            absentSince ??= now;
            if (now - absentSince < 500) return DisplayStatus.Starting;
            try { owned = connect(); }
            catch { return status = DisplayStatus.Failed; }
            deadline = now + 8000;
            status = DisplayStatus.Starting;
        }
        if (screen.PrimaryVirtual)
        {
            if (status == DisplayStatus.Starting) preferFullHD();
            return status = DisplayStatus.Active;
        }
        if (now < deadline && status == DisplayStatus.Starting) return status;
        Dispose();
        return status = DisplayStatus.Failed;
    }

    public void Dispose()
    {
        owned?.Dispose();
        owned = null;
        absentSince = null;
    }
}
