// Downloads, verifies, and extracts official llama.cpp Windows release archives.
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalModelChat.Runtime;

public static class RuntimeInstaller
{
    private static readonly Regex TagRx = new(@"^b\d+$", RegexOptions.Compiled);
    private static readonly Regex DigestRx = new(@"^sha256:[a-f0-9]{64}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<string> InstallAsync(string root, string pkg, IProgress<string> status, CancellationToken ct)
    {
        var arch = string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase)
            ? "arm64" : "x64";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalModelChat/1.0");
        status?.Report("Finding the latest matching llama.cpp build...");

        string tag = null, url = null, digest = null, filename = null;
        long size = 0;

        using (var res = await http.GetAsync("https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=12", ct))
        {
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var suffix = $"bin-win-{pkg}-{arch}.zip";
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                var name = rel.GetProperty("tag_name").GetString() ?? "";
                if (!TagRx.IsMatch(name)) continue;
                var want = $"llama-{name}-{suffix}";
                var asset = rel.GetProperty("assets").EnumerateArray()
                    .FirstOrDefault(a => a.GetProperty("name").GetString() == want);
                if (asset.ValueKind == JsonValueKind.Undefined) continue;
                tag = name;
                filename = want;
                url = asset.GetProperty("browser_download_url").GetString();
                digest = asset.TryGetProperty("digest", out var dg) ? dg.GetString() : "";
                size = asset.GetProperty("size").GetInt64();
                break;
            }
        }

        if (tag == null) throw new InvalidOperationException("No matching Windows archive was found in recent llama.cpp releases.");
        var expectedUrl = $"https://github.com/ggml-org/llama.cpp/releases/download/{tag}/{filename}";
        if (url != expectedUrl || !DigestRx.IsMatch(digest ?? ""))
            throw new InvalidOperationException("The release did not provide the expected URL and SHA-256 digest.");

        var dst = Path.Combine(root, $"{tag}-{pkg}-{arch}");
        if (Directory.Exists(dst))
        {
            if (Directory.EnumerateFiles(dst, "llama-server.exe", SearchOption.AllDirectories).Any()) return tag;
            throw new InvalidOperationException("An incomplete runtime folder is already present at the installation path.");
        }

        Directory.CreateDirectory(root);
        var stage = Path.Combine(root, $".install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var zip = Path.Combine(stage, "runtime.zip");
            status?.Report($"Downloading llama.cpp {tag} ({Math.Round(size / 1048576d)} MiB)...");
            using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                await using var input = await res.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                var buf = new byte[512 * 1024];
                long got = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var n = await input.ReadAsync(buf, ct);
                    if (n == 0) break;
                    got += n;
                    if (got > size) throw new InvalidDataException("The archive exceeded the official download size.");
                    await output.WriteAsync(buf.AsMemory(0, n), ct);
                    status?.Report($"Downloading llama.cpp {tag} ({got / 1048576d:N1} of {size / 1048576d:N1} MiB)...");
                }
            }

            ct.ThrowIfCancellationRequested();
            status?.Report($"Verifying llama.cpp {tag}...");
            var fi = new FileInfo(zip);
            using var sha = SHA256.Create();
            await using (var fs = File.OpenRead(zip))
            {
                var hash = "sha256:" + Convert.ToHexString(await sha.ComputeHashAsync(fs, ct));
                if (fi.Length != size || !string.Equals(hash, digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded archive did not match the official size and checksum.");
            }

            var expanded = Path.Combine(stage, "package");
            ZipFile.ExtractToDirectory(zip, expanded);
            if (!Directory.EnumerateFiles(expanded, "llama-server.exe", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("The archive did not contain llama-server.exe.");

            ct.ThrowIfCancellationRequested();
            Directory.Move(expanded, dst);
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
}
