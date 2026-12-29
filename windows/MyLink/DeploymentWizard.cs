using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyLink;

// This child is owned by the window. Its URL is never written to settings or a log.
internal sealed class DeploymentWizard(string directory) : IDisposable
{
    private Process? child;
    private Uri? local;
    private string Runtime => Path.Combine(directory, "node.exe");
    public bool Installed => File.Exists(Runtime) && File.Exists(Path.Combine(directory, "setup", "installed.mjs"));
    public event Action<string>? Verified;

    public async Task<Uri> Start()
    {
        if (child is { HasExited: false } && local != null) return local;
        Dispose();
        if (!Installed) throw new ClientError("請重新執行安裝程式並勾選「Cloudflare 部署精靈」。");
        var info = new ProcessStartInfo(Runtime)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        info.ArgumentList.Add("setup/installed.mjs");
        foreach (var key in info.Environment.Keys.ToArray())
            if (key.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("NPM_", StringComparison.OrdinalIgnoreCase))
                info.Environment.Remove(key);
        info.Environment["PATH"] = directory + Path.PathSeparator + info.Environment["PATH"];
        try
        {
            child = Process.Start(info) ?? throw new IOException();
            var output = child.StandardOutput;
            string? line = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            using var json = JsonDocument.Parse(line ?? "");
            var url = json.RootElement.GetProperty("url").GetString() ?? "";
            if (!Regex.IsMatch(url, @"\Ahttp://127\.0\.0\.1:[1-9][0-9]{0,4}/#[A-Za-z0-9_-]{43}\z"))
                throw new InvalidDataException();
            local = new Uri(url);
            _ = ReadVerified(output);
            return local;
        }
        catch
        {
            Dispose();
            throw new ClientError("無法啟動部署精靈，請重試或重新安裝完整版本。");
        }
    }

    private async Task ReadVerified(StreamReader output)
    {
        try
        {
            while (await output.ReadLineAsync() is string line)
            {
                if (child?.StandardOutput != output) return;
                using var json = JsonDocument.Parse(line);
                var address = json.RootElement.GetProperty("address").GetString() ?? "";
                Verified?.Invoke(Profile.Parse(address).GetLeftPart(UriPartial.Authority));
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException
            or KeyNotFoundException or ClientError) { /* Closed pipe or invalid response. */ }
    }

    public void Dispose()
    {
        local = null;
        if (child == null) return;
        child.StandardInput.Close();
        child.Dispose();
        child = null;
    }
}
