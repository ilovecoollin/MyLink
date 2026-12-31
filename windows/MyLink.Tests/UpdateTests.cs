using System.Diagnostics;
using System.IO;
using System.Net.Http;
using MyLink;

internal static partial class Program
{
    private sealed class ObserveUpdate(Action<UpdateProgress> progress) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => progress(value);
    }

    // Explicit integration test, never install or use the user's update cache.
    private static async Task LiveUpdate(bool published)
    {
        var version = new Version(0, 2, 46);
        var release = await SoftwareUpdate.Check(published ? version : new Version(0, 2, 45))
            ?? throw new Exception("Missing latest update");
        Expect(release.Version == (published ? SoftwareUpdate.Current : version), "Wrong latest version");
        Expect(await SoftwareUpdate.Check() == null, "Update loop");
        var artifact = Path.Combine("artifacts", Path.GetFileName(release.Url.AbsolutePath));
        using (var original = File.OpenRead(artifact)) await release.Verify(original, default);
        Console.WriteLine($"PASS GitHub latest v{release.Version}, upgrade detection, no loop, matches local build");
        var dir = Directory.CreateTempSubdirectory("MyLink-Check-");
        try
        {
            var clock = Stopwatch.StartNew();
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            var trigger = new ObserveUpdate(p =>
            {
                if (p.Bytes >= 512 * 1024 && !p.Verifying) pause.Cancel();
            });
            try
            {
                await release.Download(trigger, pause.Token, dir.FullName);
                throw new Exception("Did not pause");
            }
            catch (OperationCanceledException) when (pause.IsCancellationRequested && !limit.IsCancellationRequested) { }
            Expect(!Directory.EnumerateFiles(dir.FullName, "*.exe", SearchOption.AllDirectories).Any(), "Published while paused");
            Expect(release.ActionLabel(dir.FullName) == "繼續更新", "Missing resume action after restart");
            int last = -1;
            long resumed = 0;
            var progress = new ObserveUpdate(p =>
            {
                if (last < 0) resumed = p.Bytes;
                if (last < 0 || p.Percent >= last + 5 || p.Verifying)
                {
                    Console.WriteLine($"{clock.Elapsed.TotalSeconds:F1}s: {p.Percent}% {p.Bytes}/{p.Total} " +
                        $"{p.BytesPerSecond / 1048576:F2} MiB/s, single={p.Single}, resumed={p.Resuming}");
                    last = p.Percent;
                }
            });
            var installer = await release.Download(progress, limit.Token, dir.FullName);
            Expect(resumed > 0 && last == 100 && File.Exists(installer), "Did not resume the partial file");
            using (var output = File.OpenRead(installer)) await release.Verify(output, limit.Token);
            Console.WriteLine($"PASS GitHub segmented download, resumed {resumed} bytes, SHA-256, {clock.Elapsed.TotalSeconds:F1}s");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            var checksum = await http.GetStringAsync(release.Url.AbsoluteUri + ".sha256");
            Expect(checksum.Trim() == release.Sha256 + "  " + Path.GetFileName(installer), "Checksum file differs");
            Console.WriteLine("PASS published checksum file");
        }
        finally { dir.Delete(true); }
    }
}
