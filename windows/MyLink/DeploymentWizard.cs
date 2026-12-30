using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyLink;

// This child is owned by the window. Its URL is never written to settings or a log.
internal sealed class DeploymentWizard(string directory) : IDisposable
{
    private Process? child;
    private Uri? local;
    private string Runtime => Path.Combine(directory, "node.exe");
    private string Bundle => directory + ".zip";
    private string Checksum => directory + ".sha256";
    private static bool Ready(string path) => File.Exists(Path.Combine(path, "node.exe")) &&
        File.Exists(Path.Combine(path, "setup", "installed.mjs"));
    public bool Installed => Ready(directory);
    public bool Available => Installed || (File.Exists(Bundle) && File.Exists(Checksum));
    public event Action<string>? Verified;

    // The installer ships the tools compressed. Merely opening MyLink, signing
    // in or checking an invitation never extracts or starts the Node runtime.
    internal void Prepare(bool refresh = false)
    {
        if (!refresh && Installed) return;
        if (!File.Exists(Bundle) || !File.Exists(Checksum))
            throw new ClientError("找不到部署精靈。請先關閉 MyLink，再執行完整安裝檔。");
        string staging = directory + "-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var input = File.OpenRead(Bundle))
            {
                if (new FileInfo(Checksum).Length != 64 ||
                    !Convert.ToHexString(SHA256.HashData(input)).Equals(File.ReadAllText(Checksum), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                input.Position = 0;
                ZipFile.ExtractToDirectory(input, staging);
            }
            if (!Ready(staging) || !File.Exists(Path.Combine(staging, ".wrangler", "setup-ui", "index.html")))
                throw new InvalidDataException();
            // Publish a complete first install in one rename. Only the explicit
            // administrative refresh may replace files in an existing wizard.
            if (refresh && Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    string to = Path.Combine(directory, Path.GetRelativePath(staging, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Move(file, to, true);
                }
            }
            else Directory.Move(staging, directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ClientError("無法準備部署精靈。請確認磁碟空間與寫入權限，或重新執行完整安裝檔。");
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<Uri> Start()
    {
        if (child is { HasExited: false } && local != null) return local;
        Dispose();
        if (!Installed) await Task.Run(() => Prepare());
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
