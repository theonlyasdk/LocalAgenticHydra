// Parallel ranged HTTP downloader with retry, resume, and SHA-256 verification.
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace LocalAgenticHydra.Hub;

public static class HubTransfer
{
    private const int BufferSize = 512 * 1024;
    private const int MaxStreams = 6;
    private const long ParallelThreshold = 64L * 1024 * 1024;
    private const long SegmentMin = 16L * 1024 * 1024;
    private const int TimeoutMs = 30000;

    private sealed class RangeUnavailableException : Exception { }

    public static async Task DownloadAsync(HttpClient client, string uri, string path,
        long size, string sha256, TransferProgress prog, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var before = prog.Bytes;
        var streams = size >= ParallelThreshold ? (int)Math.Min(MaxStreams, size / SegmentMin) : 1;
        prog.Verifying = false;
        prog.Streams = streams;

        using (var fs = new FileStream(path, FileMode.CreateNew))
        {
            if (streams > 1) fs.SetLength(size);
        }

        if (streams > 1)
        {
            var ok = await DownloadRangesAsync(client, uri, path, size, streams, prog, ct).ConfigureAwait(false);
            if (!ok)
            {
                prog.Bytes = before;
                prog.Streams = 1;
                streams = 1;
            }
        }

        if (streams == 1)
            await CopyAsync(client, uri, path, size, 0, size, false, sha256, prog, ct).ConfigureAwait(false);

        prog.Verifying = true;
        await VerifyAsync(path, size, streams > 1 ? sha256 : null, ct).ConfigureAwait(false);
    }

    private static async Task<bool> DownloadRangesAsync(HttpClient client, string uri, string path,
        long size, int streams, TransferProgress prog, CancellationToken ct)
    {
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = new Task[streams];
        for (var i = 0; i < streams; i++)
            tasks[i] = CopyRangeAsync(client, uri, path, size, size * i / streams, size * (i + 1) / streams, prog, group);

        var all = Task.WhenAll(tasks);
        try { await all.ConfigureAwait(false); }
        catch
        {
            ct.ThrowIfCancellationRequested();
            if (all.Exception != null && all.Exception.InnerExceptions.Any(e => e is RangeUnavailableException))
                return false;
            throw;
        }
        return true;
    }

    private static async Task CopyRangeAsync(HttpClient client, string uri, string path, long size,
        long start, long end, TransferProgress prog, CancellationTokenSource group)
    {
        try { await CopyAsync(client, uri, path, size, start, end, true, null, prog, group.Token).ConfigureAwait(false); }
        catch { group.Cancel(); throw; }
    }

    private static async Task CopyAsync(HttpClient client, string uri, string path, long size,
        long start, long end, bool ranged, string sha256, TransferProgress prog, CancellationToken ct)
    {
        var buf = new byte[BufferSize];
        var offset = start;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var sha = string.IsNullOrEmpty(sha256) ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (ranged) req.Headers.Range = new RangeHeaderValue(offset, end - 1);

            try
            {
                timeout.CancelAfter(TimeoutMs);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                using var reg = timeout.Token.Register(res.Dispose);
                var status = (int)res.StatusCode;
                if (ranged && (res.StatusCode == HttpStatusCode.OK || status == 416)) throw new RangeUnavailableException();
                if (status == 408 || status == 429 || status >= 500) throw new IOException($"Download server returned HTTP {status}.");
                if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Download server returned HTTP {status}.");

                var range = res.Content.Headers.ContentRange;
                if (ranged && (status != 206 || range == null || range.Unit != "bytes" ||
                    range.From != offset || range.To != end - 1 || range.Length != size))
                    throw new RangeUnavailableException();

                if (res.Content.Headers.ContentLength.HasValue && res.Content.Headers.ContentLength.Value != end - offset)
                    throw new InvalidDataException("Download server returned an unexpected file size.");

                using var input = await res.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var inputReg = timeout.Token.Register(input.Dispose);
                using var output = new FileStream(path, ranged ? FileMode.Open : FileMode.Truncate,
                    FileAccess.Write, FileShare.Write, 65536, true);
                using var outputReg = ct.Register(output.Dispose);
                output.Position = offset;
                while (offset < end)
                {
                    ct.ThrowIfCancellationRequested();
                    timeout.CancelAfter(TimeoutMs);
                    var n = await input.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, end - offset)), timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(-1);
                    if (n == 0) throw new EndOfStreamException("The download ended before all expected bytes arrived.");
                    await output.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    sha?.AppendData(buf, 0, n);
                    offset += n;
                    prog.AddBytes(n);
                }
                if (!res.Content.Headers.ContentLength.HasValue)
                {
                    timeout.CancelAfter(TimeoutMs);
                    if (await input.ReadAsync(buf.AsMemory(0, 1), timeout.Token).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("Download server sent more bytes than expected.");
                }
                if (sha != null) ValidateChecksum(sha, sha256, path);
                return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                var retry = ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException || timeout.IsCancellationRequested;
                if (!retry || attempt == 2 || offset == end)
                {
                    if (timeout.IsCancellationRequested) throw new IOException("The download connection timed out.", ex);
                    throw;
                }
                if (!ranged) { prog.AddBytes(-offset); offset = 0; }
            }
            await Task.Delay(400 * (1 << attempt), ct).ConfigureAwait(false);
        }
    }

    private static async Task VerifyAsync(string path, long size, string sha256, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buf = new byte[BufferSize];
        var headerRead = await fs.ReadAsync(buf.AsMemory(0, 4), ct).ConfigureAwait(false);
        if (fs.Length != size || headerRead != 4 || buf[0] != 'G' || buf[1] != 'G' || buf[2] != 'U' || buf[3] != 'F')
            throw new InvalidDataException("The downloaded file has an invalid size or GGUF header.");
        if (string.IsNullOrEmpty(sha256)) return;

        fs.Position = 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int n;
        while ((n = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) != 0)
            sha.AppendData(buf, 0, n);
        ValidateChecksum(sha, sha256, path);
    }

    private static void ValidateChecksum(IncrementalHash sha, string expected, string path)
    {
        var digest = Convert.ToHexString(sha.GetHashAndReset());
        if (!string.Equals(digest, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Checksum verification failed for {Path.GetFileName(path)}.");
    }
}
