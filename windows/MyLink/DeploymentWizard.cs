using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyLink;

// This child is owned by the window. Its URL is never written to settings or a log.
internal sealed class DeploymentWizard(string directory, string? backupRoot = null) : IDisposable
{
    private Process? child;
    private Uri? local;
    private string Runtime => Path.Combine(directory, "node.exe");
    private string Bundle => directory + ".zip";
    private string Checksum => directory + ".sha256";
    // Keep in sync with KeepWizard in installer/MyLink.nsi. An interrupted
    // extraction can leave the launcher in place without the actual UI.
    private static bool Ready(string path) => File.Exists(Path.Combine(path, "node.exe")) &&
        File.Exists(Path.Combine(path, "setup", "installed.mjs")) &&
        File.Exists(Path.Combine(path, "setup", "authorization.mjs")) &&
        File.Exists(Path.Combine(path, "setup", "service.mjs")) &&
        File.Exists(Path.Combine(path, "setup", "cloudflare.mjs")) &&
        File.Exists(Path.Combine(path, ".wrangler", "setup-ui", "index.html")) &&
        File.Exists(Path.Combine(path, ".wrangler", "personal-app", "index.html"));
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
            if (!Ready(staging)) throw new InvalidDataException();
            if (Installed)
            {
                // A second caller may have completed the install during extraction.
                if (!refresh) return;
                foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    string to = Path.Combine(directory, Path.GetRelativePath(staging, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Move(file, to, true);
                }
            }
            else Publish(staging);
        }
        catch (InvalidDataException)
        {
            throw new ClientError("部署精靈壓縮包損毀或不完整。請重新下載並執行完整安裝檔。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ClientError("無法準備部署精靈。請確認磁碟空間與寫入權限，或重新執行完整安裝檔。");
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Publish(string staging)
    {
        if (!Directory.Exists(directory))
        {
            Directory.Move(staging, directory);
            return;
        }

        // Older uninstallers can leave hashed assets in Deploy. Keep them and
        // any unrelated files out of the new runtime and the installation
        // directory, which must be empty after uninstall for a clean reinstall.
        var backups = backupRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "WizardBackups");
        Directory.CreateDirectory(backups);
        string previous = Path.Combine(backups, "Deploy-" + Guid.NewGuid().ToString("N"));
        Directory.Move(directory, previous);
        try { Directory.Move(staging, directory); }
        catch
        {
            if (!Directory.Exists(directory)) Directory.Move(previous, directory);
            throw;
        }
        // Only an empty leftover directory can be removed.
        try { Directory.Delete(previous); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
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
