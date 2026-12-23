// Downloads, verifies, and extracts official llama.cpp Windows release archives.
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Runtime;

public enum RuntimeDownloadStage { Checking, Downloading, Verifying, Extracting, Complete }

public sealed record RuntimeDownloadProgress(
    RuntimeDownloadStage Stage,
    string StatusText,
    string Tag = null,
    string Filename = null,
    string Digest = null,
    string Destination = null,
    long DownloadedBytes = 0,
    long TotalBytes = 0,
    double BytesPerSecond = 0,
    TimeSpan? Eta = null,
    bool IsIndeterminate = true)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp(DownloadedBytes * 100d / TotalBytes, 0, 100) : 0;
}

public static class RuntimeInstaller
{
    private static readonly Regex TagRx = new(@"^b\d+$", RegexOptions.Compiled);
    private static readonly Regex DigestRx = new(@"^sha256:[a-f0-9]{64}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static Task<string> InstallAsync(string root, string pkg, IProgress<string> status, CancellationToken ct) =>
        InstallAsync(root, pkg, status == null ? null : new Progress<RuntimeDownloadProgress>(p => status.Report(p.StatusText)), ct);

    public static async Task<string> InstallAsync(string root, string pkg, IProgress<RuntimeDownloadProgress> progress, CancellationToken ct)
    {
        var arch = string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase)
            ? "arm64" : "x64";

        var isTurbo = pkg.StartsWith("turboquant-", StringComparison.OrdinalIgnoreCase);
        var isCuda = string.Equals(pkg, "cuda", StringComparison.OrdinalIgnoreCase);
        var basePkg = isTurbo ? pkg["turboquant-".Length..] : pkg;
        var repo = isTurbo ? "AtomicBot-ai/atomic-llama-cpp-turboquant" : "ggml-org/llama.cpp";
        var apiUrl = $"https://api.github.com/repos/{repo}/releases?per_page=12";
        var label = isTurbo ? "TurboQuant" : isCuda ? "llama.cpp CUDA" : "llama.cpp";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalAgenticHydra/1.0");
        progress?.Report(new(RuntimeDownloadStage.Checking, $"Finding the latest matching {label} build..."));

        string tag = null, url = null, digest = null, filename = null;
        string rtUrl = null, rtDigest = null, rtFilename = null;
        long size = 0, rtSize = 0;

        using (var res = await http.GetAsync(apiUrl, ct))
        {
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var want = isTurbo ? $"llama-turboquant-windows-{arch}-{basePkg}.zip" : null;
            var suffix = $"bin-win-{basePkg}-{arch}.zip";
            var cudaRx = new Regex($@"^llama-(b\d+)-bin-win-cuda-(\d+\.\d+)-{Regex.Escape(arch)}\.zip$", RegexOptions.IgnoreCase);
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                var name = rel.GetProperty("tag_name").GetString() ?? "";
                if (isTurbo)
                {
                    if (!Regex.IsMatch(name, @"^b\d+")) continue;
                }
                else
                {
                    if (!TagRx.IsMatch(name)) continue;
                    want = $"llama-{name}-{suffix}";
                }

                if (isCuda)
                {
                    var best = rel.GetProperty("assets").EnumerateArray()
                        .Select(a => new { Asset = a, Name = a.GetProperty("name").GetString() ?? "" })
                        .Select(x => new { x.Asset, x.Name, Match = cudaRx.Match(x.Name) })
                        .Where(x => x.Match.Success && string.Equals(x.Match.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(x => Version.TryParse(x.Match.Groups[2].Value, out var v) ? v : new Version(0, 0))
                        .FirstOrDefault();
                    if (best == null) continue;
                    var cudaVer = best.Match.Groups[2].Value;
                    var wantRt = $"cudart-llama-bin-win-cuda-{cudaVer}-{arch}.zip";
                    var rtAsset = rel.GetProperty("assets").EnumerateArray()
                        .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), wantRt, StringComparison.OrdinalIgnoreCase));
                    tag = name;
                    filename = best.Name;
                    url = best.Asset.GetProperty("browser_download_url").GetString();
                    digest = best.Asset.TryGetProperty("digest", out var dg) ? dg.GetString() : "";
                    size = best.Asset.GetProperty("size").GetInt64();
                    if (rtAsset.ValueKind != JsonValueKind.Undefined)
                    {
                        rtFilename = wantRt;
                        rtUrl = rtAsset.GetProperty("browser_download_url").GetString();
                        rtDigest = rtAsset.TryGetProperty("digest", out var rdg) ? rdg.GetString() : "";
                        rtSize = rtAsset.GetProperty("size").GetInt64();
                    }
                    break;
                }

                var asset = rel.GetProperty("assets").EnumerateArray()
                    .FirstOrDefault(a => a.GetProperty("name").GetString() == want);
                if (asset.ValueKind == JsonValueKind.Undefined) continue;
                tag = name;
                filename = want;
                url = asset.GetProperty("browser_download_url").GetString();
                digest = asset.TryGetProperty("digest", out var dg2) ? dg2.GetString() : "";
                size = asset.GetProperty("size").GetInt64();
                break;
            }
        }

        if (tag == null) throw new InvalidOperationException($"No matching Windows archive was found in recent {label} releases.");
        var expectedUrl = $"https://github.com/{repo}/releases/download/{tag}/{filename}";
        if (url != expectedUrl || !DigestRx.IsMatch(digest ?? ""))
            throw new InvalidOperationException("The release did not provide the expected URL and SHA-256 digest.");
        if (rtUrl != null)
        {
            var expectedRtUrl = $"https://github.com/{repo}/releases/download/{tag}/{rtFilename}";
            if (rtUrl != expectedRtUrl || !DigestRx.IsMatch(rtDigest ?? ""))
                throw new InvalidOperationException("The CUDA runtime release did not provide the expected URL and SHA-256 digest.");
        }

        var buildTag = isTurbo ? tag.Split('-')[0] : tag;
        var dst = Path.Combine(root, $"{buildTag}-{pkg}-{arch}");
        if (Directory.Exists(dst))
        {
            if (Directory.EnumerateFiles(dst, "llama-server.exe", SearchOption.AllDirectories).Any())
            {
                progress?.Report(new(RuntimeDownloadStage.Complete, $"{label} {tag} is already installed.", tag, filename, digest, dst, size, size, 0, TimeSpan.Zero, false));
                return tag;
            }
            throw new InvalidOperationException("An incomplete runtime folder is already present at the installation path.");
        }

        Directory.CreateDirectory(root);
        var stage = Path.Combine(root, $".install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var zip = Path.Combine(stage, "runtime.zip");
            var expanded = Path.Combine(stage, "package");
            await DownloadAndVerifyAsync(http, url, zip, size, digest, tag, filename, dst, label, progress, ct);
            progress?.Report(new(RuntimeDownloadStage.Extracting, $"Extracting {label} {tag}...", tag, filename, digest, dst, size, size, 0, null, true));
            ZipFile.ExtractToDirectory(zip, expanded);
            if (rtUrl != null)
            {
                var rtZip = Path.Combine(stage, "cudart.zip");
                await DownloadAndVerifyAsync(http, rtUrl, rtZip, rtSize, rtDigest, tag, rtFilename, dst, "CUDA runtime DLLs", progress, ct);
                progress?.Report(new(RuntimeDownloadStage.Extracting, "Extracting CUDA runtime DLLs...", tag, rtFilename, rtDigest, dst, rtSize, rtSize, 0, null, true));
                ZipFile.ExtractToDirectory(rtZip, expanded, overwriteFiles: true);
            }
            if (!Directory.EnumerateFiles(expanded, "llama-server.exe", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("The archive did not contain llama-server.exe.");

            ct.ThrowIfCancellationRequested();
            Directory.Move(expanded, dst);
            progress?.Report(new(RuntimeDownloadStage.Complete, $"Installed {label} {tag}.", tag, filename, digest, dst, size, size, 0, TimeSpan.Zero, false));
            return tag;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try { Directory.Delete(stage, true); } catch { /* Best effort cleanup. */ }
            }
        }
    }

    private static async Task DownloadAndVerifyAsync(
        HttpClient http, string url, string zip, long size, string digest,
        string tag, string filename, string dst, string label,
        IProgress<RuntimeDownloadProgress> progress, CancellationToken ct)
    {
        progress?.Report(new(RuntimeDownloadStage.Downloading, $"Downloading {label} {tag} ({size / 1048576d:N1} MiB)...", tag, filename, digest, dst, 0, size, 0, null, false));
        using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            using var resReg = ct.Register(res.Dispose);
            res.EnsureSuccessStatusCode();
            await using var input = await res.Content.ReadAsStreamAsync(ct);
            using var inputReg = ct.Register(input.Dispose);
            await using var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            var buf = new byte[512 * 1024];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long got = 0;
            long lastReportMs = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n;
                try { n = await input.ReadAsync(buf, ct); }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                if (n == 0) break;
                got += n;
                if (got > size) throw new InvalidDataException("The archive exceeded the official download size.");
                await output.WriteAsync(buf.AsMemory(0, n), ct);
                if (sw.ElapsedMilliseconds - lastReportMs >= 80 || got == size)
                {
                    lastReportMs = sw.ElapsedMilliseconds;
                    var bps = sw.Elapsed.TotalSeconds > 0.1 ? got / sw.Elapsed.TotalSeconds : 0;
                    TimeSpan? eta = bps > 0 && size > got ? TimeSpan.FromSeconds((size - got) / bps) : null;
                    progress?.Report(new(
                        RuntimeDownloadStage.Downloading,
                        $"Downloading {label} {tag} ({got / 1048576d:N1} of {size / 1048576d:N1} MiB)...",
                        tag, filename, digest, dst, got, size, bps, eta, false));
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        progress?.Report(new(RuntimeDownloadStage.Verifying, $"Verifying SHA-256 checksum for {label} {tag}...", tag, filename, digest, dst, size, size, 0, null, true));
        var fi = new FileInfo(zip);
        using var sha = SHA256.Create();
        await using (var fs = File.OpenRead(zip))
        {
            var hash = "sha256:" + Convert.ToHexString(await sha.ComputeHashAsync(fs, ct));
            if (fi.Length != size || !string.Equals(hash, digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded archive did not match the official size and checksum.");
        }
    }
}
