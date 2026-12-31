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

    internal async Task Verify(Stream source, CancellationToken ct)
    {
        if (source.Length != Size ||
            !Convert.ToHexString(await SHA256.HashDataAsync(source, ct)).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安裝檔驗證失敗。");
    }

    internal static ProcessStartInfo InstallClient(string path) => new(path)
    {
        UseShellExecute = true,
        WorkingDirectory = Path.GetDirectoryName(path)!,
        Arguments = "/UPDATE",
    };

    private static readonly HttpClient Assets = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = UpdateDownload.Workers,
        PooledConnectionLifetime = TimeSpan.FromSeconds(15), MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    })
    {
        DefaultRequestHeaders = { { "User-Agent", "MyLink-Personal/" + Current } },
        Timeout = TimeSpan.FromSeconds(25) // SendAsync completes on headers. Each body read has its own idle timer.
    };

    private static string UpdatesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "Updates");

    internal string ActionLabel(string? root = null) =>
        UpdateCache.HasProgress(this, root ?? UpdatesRoot) ? "繼續更新" : "更新至 v" + Version;

    internal Task<string> Download(IProgress<UpdateProgress> progress, CancellationToken ct, string? root = null)
    {
        root ??= UpdatesRoot;
        return Task.Run(() => new UpdateDownload(this, Assets, root, progress).Run(ct), ct);
    }
}

public partial class MainWindow
{
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(12) };
    private SoftwareUpdate? available;
    private bool checkingUpdate, closeAfterPause;
    private CancellationTokenSource? updateStop;
    private void PauseUpdate()
    {
        updateStop?.Cancel();
        UpdateButton.IsEnabled = false;
        UpdateButton.Content = "正在暫停…";
    }
    private void BeginUpdates()
    {
        updateTimer.Tick += async (_,_) => await CheckUpdates(false);
        updateTimer.Start();
        _ = CheckUpdates(false);
    }

    private async Task CheckUpdates(bool manual)
    {
        if (checkingUpdate || updateStop != null || (!manual && ipEnabled && !idEnabled)) return;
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
            UpdateButton.Content = available?.ActionLabel() ?? "檢查更新";
        }
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (updateStop != null) { PauseUpdate(); return; }
        if (busy || KeyPage.IsVisible || CollabPage.IsVisible || MenuOpen || ipDial != null || call?.Ip != null || QuickMode && (call != null || invitation != null))
        {
            MessageBox.Show(this, "請先完成目前操作、保存金鑰或結束協作，再進行更新。", "MyLink 軟體更新");
            return;
        }
        if (available == null) await CheckUpdates(true);
        if (available is not { } release || busy || KeyPage.IsVisible || CollabPage.IsVisible ||
            MenuOpen || ipDial != null || call?.Ip != null || QuickMode && (call != null || invitation != null)) return;
        if (!ConfirmAction($"從 GitHub 下載 MyLink v{release.Version}（約 {release.Size/1000000} MB）？\n下載期間可按右上角暫停。驗證 SHA-256 後會自動更新並重新開啟 MyLink，現有遠端連線會結束。\n只更新 Windows 用戶端，保留原有的部署精靈與設定。")) return;
        if (busy || updateStop != null) return;
        updateTimer.Stop();
        using var stop = new CancellationTokenSource();
        updateStop = stop;
        UpdateButton.Content = "暫停下載";
        UpdateButton.ToolTip = "按一下暫停，保留下載進度";
        bool paused = false;
        await Run(async () =>
        {
            try
            {
                var path = await release.Download(new Progress<UpdateProgress>(p =>
                {
                    if (updateStop != stop || stop.IsCancellationRequested) return;
                    UpdateButton.Content = p.Verifying ? "驗證中…" : $"暫停 {p.Percent}%";
                    if (p.Verifying) Notice("正在核對安裝檔大小與 SHA-256…");
                    else
                    {
                        string state = p.Single ? "單線下載" : p.Resuming ? "分段續傳" : "分段下載";
                        string speed = p.BytesPerSecond >= 1048576 ? $"{p.BytesPerSecond / 1048576:F1} MiB/s" :
                            p.BytesPerSecond > 0 ? $"{p.BytesPerSecond / 1024:F0} KiB/s" : "連線中…";
                        Notice($"{state}　{p.Bytes / 1048576d:F1} / {p.Total / 1048576d:F1} MiB　{speed}");
                    }
                }), stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                updateStop = null;
                using var installer = Process.Start(SoftwareUpdate.InstallClient(path));
                if (installer == null) throw new IOException();
                busy = false;
                Close();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                paused = true;
                Notice("已暫停下載。按「繼續更新」即可接續下載，關閉後也會保留進度。");
            }
            catch (ClientError error)
            {
                paused = true;
                Notice(error.Message, true);
            }
            catch (InvalidDataException)
            {
                Notice("更新檔或分段資料不符，已停止安裝。請重新檢查更新。", true);
                available = null;
            }
            catch
            {
                paused = true;
                Notice("更新未完成。請檢查網路及磁碟空間，再按「繼續更新」重試。", true);
            }
            finally { updateStop = null; }
        }, "正在連線並核對已下載的資料…");
        if (closeAfterPause) { closeAfterPause = false; Close(); return; }
        if (IsLoaded)
        {
            UpdateButton.ToolTip = null;
            UpdateButton.Content = paused ? "繼續更新" : available == null ? "檢查更新" : "更新至 v" + release.Version;
            UpdateButton.IsEnabled = true;
            updateTimer.Start();
        }
    }
}
