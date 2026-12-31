using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MyLink;

internal static partial class Program
{
    private sealed class TestAssets : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(long Start, long End)> Requests = new();
        public int Peak, Redirects;
        private int active;
        public Func<int, string> Target = n => $"https://release-assets.githubusercontent.com/objects/file?t={n}";
        public Func<long, long, HttpResponseMessage> Reply = null!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "github.com")
                return new(HttpStatusCode.Found) { Headers = { Location = new Uri(Target(Interlocked.Increment(ref Redirects))) } };
            Expect(request.RequestUri.Host == "release-assets.githubusercontent.com", "Followed unsafe redirect");
            Expect(request.Headers.AcceptEncoding.Single().Value == "identity", "Compressed ranges");
            var range = request.Headers.Range?.Ranges.Single();
            long start = range?.From ?? -1, end = range?.To ?? -1;
            Requests.Enqueue((start, end));
            lock (Requests) Peak = Math.Max(Peak, ++active);
            try
            {
                await Task.Delay(5, ct);
                return Reply(start, end);
            }
            finally { lock (Requests) active--; }
        }
    }

    private sealed class TestBody(byte[] data, Action? partial = null, bool hang = false) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position > 0 && hang) await Task.Delay(Timeout.Infinite, ct);
            if (Position == 0 && (partial != null || hang))
            {
                int n = Read(buffer.Span[..Math.Min(1024, buffer.Length)]);
                partial?.Invoke();
                return n;
            }
            return await base.ReadAsync(buffer, ct);
        }
    }

    private static async Task TestDownloads()
    {
        const int block = UpdateCache.BlockSize;
        const string url = "https://github.com/ilovecoollin/MyLink/releases/download/v0.2.40/MyLink-Setup-0.2.40-win-x64.exe";
        var dir = Directory.CreateTempSubdirectory("MyLinkRanges-");
        var data = new byte[9 * block + 8471];
        new Random(40).NextBytes(data);
        var release = new SoftwareUpdate(new Version(0,2,40), new Uri(url), Convert.ToHexString(SHA256.HashData(data)), data.Length);
        HttpResponseMessage Part(long start, long end, Stream? stream = null)
        {
            var content = new StreamContent(stream ?? new MemoryStream(data, (int)start, (int)(end - start + 1), false));
            content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
            return new(HttpStatusCode.PartialContent) { Content = content };
        }
        HttpResponseMessage Whole() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        var cdn = new TestAssets();
        using var client = new HttpClient(cdn);
        var log = new ConcurrentQueue<UpdateProgress>();
        async Task Download(CancellationToken ct = default)
        {
            log.Clear();
            cdn.Requests.Clear();
            cdn.Redirects = cdn.Peak = 0;
            string path = await new UpdateDownload(release, client, dir.FullName,
                new ObserveUpdate(log.Enqueue), TimeSpan.FromMilliseconds(120)).Run(ct);
            Expect(Path.GetFileName(path) == Path.GetFileName(release.Url.AbsolutePath) &&
                File.ReadAllBytes(path).AsSpan().SequenceEqual(data) && log.Last().Verifying &&
                log.Last().Bytes == data.Length, "Bad verified installation file");
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
        async Task Rejected<T>(CancellationToken ct = default) where T : Exception
        {
            try { await Download(ct); }
            catch (T)
            {
                Expect(!dir.EnumerateFiles("*.exe", SearchOption.AllDirectories).Any(), "Unverified executable");
                return;
            }
            throw new Exception($"Missing {typeof(T).Name}");
        }

        try
        {
            cdn.Reply = (a,b) => Part(a,b);
            await Download();
            var requested = cdn.Requests.OrderBy(r => r.Start).ToArray();
            Expect(cdn.Peak is >= 2 and <= UpdateDownload.Workers && requested.Length == 10 &&
                requested.Select((r,i) => r.Start == i*block && r.End == Math.Min(data.Length,(i+1)*block)-1).All(x => x) &&
                !dir.EnumerateFileSystemInfos().Any(), "Overlapping/missing ranges or stale files");
            Console.WriteLine($"PASS {cdn.Peak} parallel downloads, exact bounds including final short range, single payload");

            using var pause = new CancellationTokenSource();
            cdn.Reply = (a,b) => a != 0 ? Part(a,b) :
                Part(a, b, new TestBody(data[..block], () => pause.Cancel()));
            await Rejected<OperationCanceledException>(pause.Token);
            Expect(release.ActionLabel(dir.FullName) == "繼續更新" &&
                (release with { Sha256 = new string('0', 64) }).ActionLabel(dir.FullName).StartsWith("更新至") &&
                (release with { Size = release.Size + 1 }).ActionLabel(dir.FullName).StartsWith("更新至") &&
                (release with { Version = new Version(0,2,99) }).ActionLabel(dir.FullName).StartsWith("更新至"),
                "Wrong update resume label or unrelated asset reused");
            cdn.Reply = (a,b) => Part(a,b);
            await Download();
            Expect(release.ActionLabel(dir.FullName).StartsWith("更新至") && log.First().Resuming && cdn.Requests.First().Start == 1024, "Did not resume at interruption");
            Console.WriteLine("PASS pause and recreate downloader, resume at byte 1024");

            using (var seed = new UpdateCache(release, dir.FullName))
            {
                seed.Save(0, data.AsSpan(0, block));
                seed.Save(2, data.AsSpan(2*block, block));
                seed.Save(7, data.AsSpan(7*block, 100));
            }
            using (var file = File.OpenWrite(dir.EnumerateFiles("*.partial", SearchOption.AllDirectories).Single().FullName))
                file.WriteByte((byte)(data[0] ^ 1));
            await Download();
            Expect(cdn.Requests.Any(r => r.Start == 0) && !cdn.Requests.Any(r => r.Start == 2*block) &&
                cdn.Requests.Any(r => r.Start == 7*block+100) && log.First().Bytes == block + 100, "Partial corruption");
            Console.WriteLine("PASS corrupt block refetched, valid non-contiguous checkpoints preserved");

            cdn.Reply = (a,b) => a == 0 ? Part(a,b,new TestBody(data[..block],hang:true)) :
                a == block && cdn.Requests.Count(r => r.Start == block) == 1 ? new(HttpStatusCode.ServiceUnavailable) :
                Part(a,b);
            await Download();
            Expect(cdn.Requests.Any(r => r.Start == 1024) && cdn.Requests.Count(r => r.Start == block) == 2 &&
                cdn.Requests.Count == 12, "Retried healthy segments or failed idle resume");
            Console.WriteLine("PASS idle body and HTTP 503 retry only affected ranges");

            cdn.Reply = (a,b) => cdn.Redirects == 1 ? new(HttpStatusCode.Forbidden) : Part(a,b);
            await Download();
            Expect(cdn.Redirects == 2, "Expired redirect not renewed");
            cdn.Target = _ => "https://example.com/other";
            await Rejected<HttpRequestException>();
            Expect(cdn.Requests.IsEmpty, "Unexpected redirect");
            cdn.Target = n => $"https://release-assets.githubusercontent.com/objects/file?t={n}";
            Console.WriteLine("PASS signed address refresh and redirect restrictions");

            cdn.Reply = (a,b) => Whole();
            await Download();
            Expect(cdn.Requests.Count == 1 && log.Last().Single, "Duplicated non-range download");
            cdn.Reply = (a,b) => a >= 0 ? new(HttpStatusCode.RequestedRangeNotSatisfiable) : Whole();
            await Download();
            Expect(cdn.Requests.Count == 2 && log.Last().Single, "No single-stream fallback");
            cdn.Reply = (a,b) => a == block ? Whole() : a == -1 ? Whole() : Part(a,b);
            await Download();
            Expect(log.Last().Single && cdn.Requests.Count(r => r.Start == -1) == 1, "Mid-flight switch to single stream");
            Console.WriteLine("PASS HTTP 200, 416 and mid-download fallback");

            cdn.Reply = (a,b) => Part(a+1,b+1);
            await Rejected<InvalidDataException>();
            cdn.Reply = (a,b) => Part(a,b,new MemoryStream([1,2]));
            await Rejected<InvalidDataException>();
            cdn.Reply = (a,b) => Part(a,b);
            data[11] ^= 1;
            await Rejected<InvalidDataException>();
            data[11] ^= 1;
            await Download();
            Expect(log.First().Bytes == 0, "Digest rejection left corrupt cache");
            Console.WriteLine("PASS wrong byte range, length and whole-file digest refused before publication");
        }
        finally { dir.Delete(true); }
    }
}
