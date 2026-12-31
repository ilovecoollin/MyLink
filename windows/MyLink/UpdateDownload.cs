using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace MyLink;

internal readonly record struct UpdateProgress(long Bytes, long Total, double BytesPerSecond, bool Resuming,
    bool Single, bool Verifying)
{
    internal int Percent => (int)(Bytes * 100 / Total);
}

// No fixed deadline on a whole installer. Apply independent timeouts to the
// response headers and idle reads, not to time spent making forward progress.
internal sealed class UpdateDownload(SoftwareUpdate release, HttpClient client, string root,
    IProgress<UpdateProgress> progress, TimeSpan? readTimeout = null)
{
    internal const int Workers = 8;
    private const int Attempts = 4;
    private readonly SemaphoreSlim refresh = new(1, 1);
    private readonly TimeSpan idle = readTimeout ?? TimeSpan.FromSeconds(25);
    private readonly object meter = new();
    private readonly Stopwatch clock = new();
    private Uri? asset;
    private long total, initial, last;
    private bool single;

    private void Report(int count = 0, bool verify = false)
    {
        lock (meter)
        {
            total += count;
            if (count > 0 && clock.ElapsedMilliseconds - last < 250) return;
            last = clock.ElapsedMilliseconds;
            double speed = (total - initial) / Math.Max(.25, clock.Elapsed.TotalSeconds);
            progress.Report(new(total, release.Size, speed, initial != 0, single, verify));
        }
    }

    private async Task<Uri> Resolve(Uri? rejected, CancellationToken ct)
    {
        await refresh.WaitAsync(ct);
        try
        {
            // Parallel requests that saw the same expired redirect share a refresh.
            if (asset != null && !ReferenceEquals(asset, rejected)) return asset;
            using var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            var target = response.Headers.Location;
            if ((int)response.StatusCode is not (302 or 303 or 307) ||
                target is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "" } ||
                target.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            {
                response.EnsureSuccessStatusCode();
                throw new InvalidDataException();
            }
            return asset = target;
        }
        finally { refresh.Release(); }
    }

    private async Task<HttpResponseMessage> Request(long? from, long? to, CancellationToken ct)
    {
        Uri? expired = null;
        for (int i = 0; ; i++)
        {
            var url = await Resolve(expired, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (from != null) request.Headers.Range = new RangeHeaderValue(from, to);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (i == 0 && (int)response.StatusCode is 401 or 403 or 404 or 410)
            {
                expired = url;
                response.Dispose();
                continue;
            }
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent ||
                from != null && (int)response.StatusCode == 416) return response;
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable &&
                    response.Headers.RetryAfter is { } retry)
                {
                    var delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.FromMinutes(1))
                        throw new ClientError("下載服務目前忙碌，請稍後再按「繼續更新」。");
                    if (delay > TimeSpan.Zero) await Task.Delay(delay.Value, ct);
                }
                response.EnsureSuccessStatusCode();
                throw new InvalidDataException();
            }
        }
    }

    private static bool Retryable(Exception error, CancellationToken ct) => !ct.IsCancellationRequested && error switch
    {
        HttpRequestException e => e.StatusCode == null || (int)e.StatusCode is 408 or 429 or >= 500,
        IOException or OperationCanceledException => true,
        _ => false
    };

    private static void Validate(HttpResponseMessage response, long size, long? start = null, long? end = null)
    {
        var headers = response.Content.Headers;
        long length = start.HasValue ? end!.Value - start.Value + 1 : size;
        if (headers.ContentLength is long n && n != length ||
            headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        if (start == null)
        {
            if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null)
                throw new InvalidDataException();
            return;
        }
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            headers.ContentRange is not { } range || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
            range.From != start || range.To != end || range.Length != size)
            throw new InvalidDataException("下載分段與預期範圍不符。");
    }

    private async Task ReadBlock(UpdateCache cache, int index, Stream source, byte[] buffer,
        CancellationTokenSource timeout, bool lastBlock)
    {
        int position = cache.Saved(index);
        int end = cache.Length(index);
        try
        {
            while (position < end)
            {
                timeout.CancelAfter(idle);
                int n = await source.ReadAsync(buffer.AsMemory(position, Math.Min(65536, end - position)), timeout.Token);
                if (n == 0) throw new EndOfStreamException();
                position += n;
                Report(n);
            }
            if (lastBlock)
            {
                timeout.CancelAfter(idle);
                if (await source.ReadAsync(buffer.AsMemory(end, 1), timeout.Token) != 0)
                    throw new InvalidDataException("超出預期的下載長度。");
            }
        }
        catch (InvalidDataException)
        {
            // Never checkpoint a response with trailing, out-of-range data.
            position = cache.Saved(index);
            throw;
        }
        finally
        {
            try { cache.Save(index, buffer.AsSpan(0, position)); }
            catch (IOException) { throw new ClientError("無法寫入更新檔，請檢查磁碟空間後再按「繼續更新」。"); }
        }
    }

    private sealed class NoRanges : Exception;

    private async Task Fetch(UpdateCache cache, int index, byte[] buffer, HttpResponseMessage? first, CancellationToken ct)
    {
        cache.ReadPrefix(index, buffer);
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            long baseOffset = UpdateCache.Start(index);
            long from = baseOffset + cache.Saved(index);
            long to = baseOffset + cache.Length(index) - 1;
            if (from > to) return;
            try
            {
                using var response = attempt == 0 && first != null ? first : await Request(from, to, ct);
                if (response.StatusCode != HttpStatusCode.PartialContent) throw new NoRanges();
                Validate(response, release.Size, from, to);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
                await ReadBlock(cache, index, source, buffer, timeout, true);
                return;
            }
            catch (Exception e) when (attempt + 1 < Attempts && Retryable(e, ct))
            {
                await Task.Delay(300 << attempt, ct);
            }
        }
    }

    private async Task ParallelBlocks(UpdateCache cache, int[] pending, HttpResponseMessage first, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int count = Math.Min(Workers, pending.Length);
        int next = count - 1;
        Exception? failure = null;
        async Task Worker(int slot)
        {
            var buffer = new byte[UpdateCache.BlockSize + 1];
            try
            {
                while (slot < pending.Length)
                {
                    await Fetch(cache, pending[slot], buffer, slot == 0 ? first : null, stop.Token);
                    slot = Interlocked.Increment(ref next);
                }
            }
            catch (Exception error)
            {
                if (Interlocked.CompareExchange(ref failure, error, null) == null) stop.Cancel();
            }
        }
        // Reserve the initial slots before any synchronously completing request
        // can claim a second one. The probe's body is itself the first range.
        await Task.WhenAll(Enumerable.Range(0, count).Select(Worker));
        ct.ThrowIfCancellationRequested();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task Sequential(UpdateCache cache, HttpResponseMessage? first, CancellationToken ct)
    {
        var buffer = new byte[UpdateCache.BlockSize + 1];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var response = attempt == 0 && first != null ? first : await Request(null, null, ct);
                Validate(response, release.Size);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
                cache.Reset();
                initial = total = last = 0;
                single = true;
                clock.Restart();
                Report();
                for (int i = 0; i < cache.Count; i++)
                    await ReadBlock(cache, i, source, buffer, timeout, i == cache.Count - 1);
                return;
            }
            catch (Exception e) when (attempt + 1 < Attempts && Retryable(e, ct))
            {
                await Task.Delay(300 << attempt, ct);
            }
        }
    }

    private async Task<HttpResponseMessage> Probe(UpdateCache cache, int index, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                long start = UpdateCache.Start(index);
                return await Request(start + cache.Saved(index), start + cache.Length(index) - 1, ct);
            }
            catch (Exception e) when (attempt + 1 < Attempts && Retryable(e, ct))
            {
                await Task.Delay(300 << attempt, ct);
            }
        }
    }

    internal async Task<string> Run(CancellationToken ct)
    {
        using var cache = new UpdateCache(release, root);
        initial = total = cache.Load(ct);
        clock.Restart();
        Report();
        var pending = Enumerable.Range(0, cache.Count).Where(i => cache.Saved(i) < cache.Length(i)).ToArray();
        if (pending.Length != 0)
        {
            using var first = await Probe(cache, pending[0], ct);
            if (first.StatusCode == HttpStatusCode.OK) await Sequential(cache, first, ct);
            else if ((int)first.StatusCode == 416) await Sequential(cache, null, ct);
            else
            {
                try { await ParallelBlocks(cache, pending, first, ct); }
                catch (NoRanges) { await Sequential(cache, null, ct); }
            }
        }
        Report(verify: true);
        return await cache.Publish(ct);
    }
}
