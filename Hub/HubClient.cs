// Hugging Face Hub search, repository inspection, variant grouping, and atomic install.
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;

namespace LocalAgenticHydra.Hub;

public static class HubClient
{
    private const string Origin = "https://huggingface.co";
    private static readonly Regex RepoRx = new(@"^(?:[a-zA-Z0-9_.-]+/)?[a-zA-Z0-9_.-]+$", RegexOptions.Compiled);
    private static readonly Regex DotSegRx = new(@"(^|/)\.{1,2}(/|$)", RegexOptions.Compiled);
    private static readonly Regex SizeTagRx = new(@"(?<![a-z0-9.])(\d+(?:\.\d+)?)B(?=$|[^a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReservedNameRx = new(@"^(CON|PRN|AUX|NUL|COM[0-9\u00b9\u00b2\u00b3]|LPT[0-9\u00b9\u00b2\u00b3])\.", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FirstShardRx = new(@"^(.*)-00001-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShaRx = new(@"^[0-9a-f]{40}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static string GetDownloadPath(string modelRoot, string repo, string filePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{repo}/{filePath}"));
        var suffix = Convert.ToHexString(hash)[..16].ToLowerInvariant();
        var slug = Regex.Replace(repo.Split('/')[^1], @"[^a-zA-Z0-9_-]", "-");
        if (slug.Length > 24) slug = slug[..24];
        return Path.Combine(modelRoot, "HuggingFace", $"{slug}-{suffix}");
    }

    public static List<HubVariant> GetVariants(HubRepo model, string modelRoot, MemoryBudget budget)
    {
        var res = new List<HubVariant>();
        var files = new Dictionary<string, HubFile>(StringComparer.Ordinal);
        foreach (var f in model.Siblings ?? []) files[f.Rfilename] = f;
        var invalid = Path.GetInvalidFileNameChars();

        foreach (var f in model.Siblings ?? [])
        {
            var rel = f.Rfilename ?? "";
            var name = rel.Split('/')[^1];
            if (!name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || GgufValidator.AuxiliaryPattern.IsMatch(name)) continue;
            if (name.IndexOfAny(invalid) >= 0 || ReservedNameRx.IsMatch(name) || name.Length > 255) continue;

            var parts = new List<HubFile> { f };
            var sm = FirstShardRx.Match(rel);
            if (sm.Success)
            {
                var prefix = sm.Groups[1].Value;
                var count = int.Parse(sm.Groups[2].Value);
                if (count < 1 || count > files.Count) continue;
                parts.Clear();
                for (var i = 1; i <= count; i++)
                {
                    if (files.TryGetValue($"{prefix}-{i:00000}-of-{count:00000}.gguf", out var p))
                        parts.Add(p);
                }
                if (parts.Count != count) continue;
                name = Regex.Replace(name, @"-00001-of-\d{5}(?=\.gguf$)", "", RegexOptions.IgnoreCase);
            }
            if (parts.Any(p => p.Size < 24)) continue;

            var bytes = parts.Sum(p => p.Size);
            var sizeLbl = $"{AppPaths.FormatSize(bytes)} download" + (parts.Count > 1 ? $" ({parts.Count} files)" : "");
            var est = bytes + (long)Math.Max(1L << 30, bytes * 0.15);
            var fit = "Unknown";
            if (budget?.Ram != null)
            {
                if (est <= budget.Ram.Value) fit = "Fits";
                else if (budget.Gpu == null) fit = "Unknown";
                else if (est <= budget.Ram.Value + budget.Gpu.Value) fit = "Offload";
                else fit = "Unlikely";
            }

            var dst = GetDownloadPath(modelRoot, model.Id, rel);
            var entryPath = Path.Combine(dst, rel.Split('/')[^1]);
            res.Add(new HubVariant
            {
                Name = name,
                SourcePath = rel,
                SizeLabel = sizeLbl,
                MemoryLabel = $"~{AppPaths.FormatSize(est)} memory",
                Fit = fit,
                Downloaded = File.Exists(entryPath),
                Bytes = bytes,
                Files = parts,
                Destination = dst,
                EntryPath = entryPath
            });
        }
        return res;
    }

    public static async Task<List<HubRepo>> SearchAsync(string query, bool compact, CancellationToken ct)
    {
        using var http = CreateClient(1);
        var url = $"{Origin}/api/models?filter=gguf&pipeline_tag=text-generation&gated=false&sort=downloads&direction=-1&limit=35" +
                  "&expand%5B%5D=gguf&expand%5B%5D=safetensors&expand%5B%5D=createdAt&expand%5B%5D=lastModified&expand%5B%5D=downloads&expand%5B%5D=siblings";
        if (!string.IsNullOrWhiteSpace(query)) url += "&search=" + Uri.EscapeDataString(query.Trim());
        if (compact) url += "&num_parameters=min%3A1%2Cmax%3A1B";

        using var res = await http.GetAsync(url, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(ct);
        var items = JsonSerializer.Deserialize<List<HubRepo>>(body, JsonOpts) ?? new();
        if (!compact) return items;

        return items.Where(item =>
        {
            var count = item.Gguf?.Total > 0 ? item.Gguf.Total : item.Safetensors?.Total ?? 0;
            if (count <= 0 || count >= 1_000_000_000L) return false;
            var nm = item.Id.Split('/')[^1];
            foreach (Match m in SizeTagRx.Matches(nm))
            {
                if (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) > 1.0) return false;
            }
            return item.Siblings?.Any(s =>
                s.Rfilename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
                !GgufValidator.AuxiliaryPattern.IsMatch(s.Rfilename.Split('/')[^1])) == true;
        }).ToList();
    }

    public static async Task<HubRepo> GetRepoAsync(string repoId, CancellationToken ct)
    {
        if (!RepoRx.IsMatch(repoId ?? "") || DotSegRx.IsMatch(repoId ?? ""))
            throw new InvalidOperationException("Enter a valid Hugging Face repository ID.");

        using var http = CreateClient(1);
        using var res = await http.GetAsync($"{Origin}/api/models/{repoId}?blobs=true", ct);
        var code = (int)res.StatusCode;
        if (code is 401 or 403 or 404)
            throw new InvalidOperationException("Hugging Face could not find a public repository at that ID.");
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<HubRepo>(body, JsonOpts);
    }

    public static async Task<string> DownloadVariantAsync(HubInstallPayload payload, TransferProgress prog, CancellationToken ct)
    {
        var v = payload.Variant;
        if (!ShaRx.IsMatch(payload.Revision ?? "") || !RepoRx.IsMatch(payload.Repo ?? "") || DotSegRx.IsMatch(payload.Repo ?? ""))
            throw new InvalidOperationException("Hugging Face did not return a valid repository and revision.");

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LocalAgenticHydraSource.json" };
        foreach (var f in v.Files) allowed.Add(f.Rfilename.Split('/')[^1]);

        var exists = Directory.Exists(v.Destination);
        if (exists)
        {
            if (!payload.Reinstall) throw new InvalidOperationException("This model already has a local download folder.");
            ConfirmFolder(v.Destination, allowed);
        }

        var parent = Path.GetDirectoryName(v.Destination)!;
        var root = Path.GetPathRoot(parent)!;
        if (new DriveInfo(root).AvailableFreeSpace < v.Bytes)
            throw new InvalidOperationException("There is insufficient free disk space for this download.");

        Directory.CreateDirectory(parent);
        var stage = Path.Combine(parent, $".incoming-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        var invalid = Path.GetInvalidFileNameChars();
        using var http = CreateClient(6);

        try
        {
            foreach (var part in v.Files)
            {
                ct.ThrowIfCancellationRequested();
                var name = part.Rfilename.Split('/')[^1];
                if (!name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(invalid) >= 0)
                    throw new InvalidOperationException("The source contains an invalid GGUF filename.");

                prog.Part++;
                var encoded = string.Join("/", part.Rfilename.Split('/').Select(Uri.EscapeDataString));
                var uri = $"{Origin}/{payload.Repo}/resolve/{payload.Revision}/{encoded}";
                await HubTransfer.DownloadAsync(http, uri, Path.Combine(stage, name), part.Size, part.Lfs?.Sha256 ?? "", prog, ct);
            }

            ct.ThrowIfCancellationRequested();
            var rec = new HubDownloadRecord
            {
                Repo = payload.Repo, Revision = payload.Revision, SourcePath = v.SourcePath, Files = v.Files
            };
            File.WriteAllText(Path.Combine(stage, "LocalAgenticHydraSource.json"),
                JsonSerializer.Serialize(rec, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            string prev = null;
            if (exists)
            {
                ConfirmFolder(v.Destination, allowed);
                prev = Path.Combine(parent, $".previous-{Guid.NewGuid():N}");
                Directory.Move(v.Destination, prev);
            }
            try { Directory.Move(stage, v.Destination); }
            catch
            {
                if (prev != null) Directory.Move(prev, v.Destination);
                throw;
            }
            stage = null;
            if (prev != null)
            {
                try
                {
                    foreach (var nm in allowed)
                    {
                        var oldFile = Path.Combine(prev, nm);
                        if (File.Exists(oldFile)) File.Delete(oldFile);
                    }
                    Directory.Delete(prev);
                }
                catch (Exception ex) { AppPaths.Log($"Old copy remains at {prev}: {ex.Message}", "Warning"); }
            }
            return v.EntryPath;
        }
        finally
        {
            if (stage != null && Directory.Exists(stage))
            {
                foreach (var fp in Directory.EnumerateFiles(stage)) File.Delete(fp);
                Directory.Delete(stage);
            }
        }
    }

    private static void ConfirmFolder(string dir, HashSet<string> allowed)
    {
        var di = new DirectoryInfo(dir);
        if (!di.Exists || (di.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The model folder changed or contains unrelated files. Local Agentic Hydra kept the current files.");
        foreach (var entry in di.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo || !allowed.Contains(entry.Name) || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The model folder changed or contains unrelated files. Local Agentic Hydra kept the current files.");
        }
    }

    private static HttpClient CreateClient(int maxConns)
    {
        var handler = new HttpClientHandler { MaxConnectionsPerServer = maxConns };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalAgenticHydra/1.0");
        return http;
    }
}
