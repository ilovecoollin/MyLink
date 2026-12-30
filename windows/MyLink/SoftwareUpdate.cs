using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

namespace MyLink;

internal sealed record SoftwareUpdate(Version Version, Uri Url, string Sha256, long Size)
{
    private const string Repo = "ilovecoollin/MyLink";
    internal static readonly Version Current = new(typeof(SoftwareUpdate).Assembly.GetName().Version!.ToString(3));
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        DefaultRequestHeaders = { { "User-Agent", "MyLink-Personal/" + Current }, { "Accept", "*/*" } },
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 512 * 1024
    };

    internal static SoftwareUpdate? Read(JsonElement release, Version installed)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            !Version.TryParse(tag[1..], out var v) || tag != "v" + v) throw new InvalidDataException();
        if (v <= installed) return null;
        var name = $"MyLink-Setup-{v}-win-x64.exe";
        var url = $"https://github.com/{Repo}/releases/download/{tag}/{name}";
        var asset = release.GetProperty("assets").EnumerateArray()
            .Single(a => a.GetProperty("name").GetString() == name);
        var digest = asset.GetProperty("digest").GetString() ?? "";
        long size = asset.GetProperty("size").GetInt64();
        if (asset.GetProperty("browser_download_url").GetString() != url ||
            asset.GetProperty("state").GetString() != "uploaded" ||
            size is <= 0 or > 536870912 || !Regex.IsMatch(digest, @"\Asha256:[a-f0-9]{64}\z"))
            throw new InvalidDataException();
        return new(v, new Uri(url), digest[7..], size);
    }

    internal static async Task<SoftwareUpdate?> Check(Version? installed = null)
    {
        using var release = JsonDocument.Parse(await Client.GetByteArrayAsync(
            $"https://api.github.com/repos/{Repo}/releases/latest"));
        return Read(release.RootElement, installed ?? Current);
    }

    internal async Task CopyVerified(Stream source, Stream output, IProgress<int> progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int lastPercent = -1;
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) != 0)
        {
            total += count;
            if (total > Size) throw new InvalidDataException();
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
            int percent = (int)(total * 100 / Size);
            if (percent != lastPercent) progress.Report(lastPercent = percent);
        }
        if (total != Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安裝檔驗證失敗。");
    }

    internal static ProcessStartInfo InstallClient(string path) => new(path)
    {
        UseShellExecute = true,
        WorkingDirectory = Path.GetDirectoryName(path)!,
        Arguments = "/UPDATE",
    };

    internal async Task<string> Download(IProgress<int> progress, CancellationToken ct)
    {
        using var first = await Client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, ct);
        var target = first.Headers.Location;
        if ((int)first.StatusCode is not (302 or 303 or 307) || target is not { IsAbsoluteUri:true, Scheme:"https", IsDefaultPort:true, UserInfo:"" } ||
            target.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            throw new InvalidDataException();
        using var download = await Client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct);
        if ((int)download.StatusCode != 200 || download.Content.Headers.ContentLength is long size && size != Size)
            throw new InvalidDataException();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyLink","Updates",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Path.GetFileName(Url.AbsolutePath));
        string partial = file + ".partial";
        try
        {
            using var source = await download.Content.ReadAsStreamAsync(ct);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await CopyVerified(source, output, progress, ct);
            File.Move(partial, file);
            return file;
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
}

public partial class MainWindow
{
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(12) };
    private SoftwareUpdate? available;
    private bool checkingUpdate;
    private void BeginUpdates()
    {
        updateTimer.Tick += async (_,_) => await CheckUpdates(false);
        updateTimer.Start();
        _ = CheckUpdates(false);
    }

    private async Task CheckUpdates(bool manual)
    {
        if (checkingUpdate || (!manual && ipEnabled && !idEnabled)) return;
        checkingUpdate = true;
        UpdateButton.IsEnabled = false;
        if (manual) UpdateButton.Content = "檢查中…";
        try
        {
            available = await SoftwareUpdate.Check();
            if (manual && available == null) MessageBox.Show(this, "目前已是最新版本 v" + SoftwareUpdate.Current, "MyLink 軟體更新");
        }
        catch
        {
            if (manual) MessageBox.Show(this, "無法確認最新版本。請檢查網路後重試，或前往 GitHub Releases 查看。", "MyLink 軟體更新");
        }
        finally
        {
            checkingUpdate = false;
            UpdateButton.IsEnabled = true;
            UpdateButton.Content = available == null ? "檢查更新" : "更新至 v" + available.Version;
        }
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (busy || KeyPage.IsVisible || CollabPage.IsVisible || MenuOpen || ipDial != null || call?.Ip != null || QuickMode && (call != null || invitation != null))
        {
            MessageBox.Show(this, "請先完成目前操作、保存金鑰或結束協作，再進行更新。", "MyLink 軟體更新");
            return;
        }
        if (available == null) await CheckUpdates(true);
        if (available is not { } release || busy || KeyPage.IsVisible || CollabPage.IsVisible ||
            MenuOpen || ipDial != null || call?.Ip != null || QuickMode && (call != null || invitation != null)) return;
        if (!ConfirmAction($"從 GitHub 下載 MyLink v{release.Version}（約 {release.Size/1000000} MB）？\n驗證 SHA-256 後會自動更新並重新開啟 MyLink，現有遠端連線會結束。\n只更新 Windows 用戶端，保留原有的部署精靈與設定。")) return;
        updateTimer.Stop();
        UpdateButton.IsEnabled = false;
        await Run(async () =>
        {
            try
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                var path = await release.Download(new Progress<int>(n => UpdateButton.Content = $"下載 {n}%"), ct.Token);
                using var installer = Process.Start(SoftwareUpdate.InstallClient(path));
                if (installer == null) throw new IOException();
                busy = false;
                Close();
            }
            catch { Notice("下載、驗證或啟動更新失敗。請檢查網路與磁碟空間後重試。", true); }
        }, "正在下載新版並驗證安裝檔…");
        if (IsLoaded)
        {
            UpdateButton.Content = "更新至 v" + release.Version;
            UpdateButton.IsEnabled = true;
            updateTimer.Start();
        }
    }
}
