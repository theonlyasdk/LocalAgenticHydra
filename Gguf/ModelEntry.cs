// Model entry metadata displayed in the launcher and library manager.
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Gguf;

public sealed class ModelEntry
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Id { get; init; } = "local-model";
    public int Context { get; init; } = 16384;
    public long NativeContext { get; init; }
    public string Architecture { get; init; } = "";
    public string Quant { get; init; } = "";
    public int ExpertCount { get; init; }
    public string Mmproj { get; init; } = "";
    public bool TunedGemma { get; init; }
    public bool Downloaded { get; init; }
    public bool IsPuliPacked { get; init; }

    public static ModelEntry FromPuliDir(string dir, bool downloaded = false)
    {
        var fullDir = System.IO.Path.GetFullPath(dir);
        var packPath = System.IO.Path.Combine(fullDir, "pack.json");
        return new ModelEntry
        {
            Path = packPath,
            Name = "Loyal Puli 1.5 30B / Ternary CUDA",
            Id = "loyal-puli-1.5-30b",
            Context = 8192,
            NativeContext = 131072,
            Architecture = "muse_glimmer",
            Quant = "glimmer-ternary-v1",
            IsPuliPacked = true,
            Downloaded = downloaded
        };
    }

    public static ModelEntry FromFile(FileInfo file, string modelRoot, string tunedPath)
    {
        GgufInfo info = null;
        try { info = GgufReader.GetInfo(file.FullName); }
        catch (Exception ex) { AppPaths.Log($"Could not read GGUF metadata from {file.FullName}: {ex.Message}", "Warning"); }

        var isTuned = false;
        if (!string.IsNullOrEmpty(tunedPath))
        {
            try { isTuned = string.Equals(file.FullName, System.IO.Path.GetFullPath(tunedPath), StringComparison.OrdinalIgnoreCase); }
            catch { isTuned = false; }
        }

        var fallback = string.Equals(System.IO.Path.GetFileNameWithoutExtension(file.Name), "model", StringComparison.OrdinalIgnoreCase)
            ? file.Directory?.Name ?? file.Name
            : System.IO.Path.GetFileNameWithoutExtension(file.Name);

        var name = isTuned ? "Gemma 4 26B A4B / Q4_K_M"
            : info != null && !string.IsNullOrEmpty(info.Name) ? info.Name
            : fallback;

        if (!isTuned && info != null && !string.IsNullOrEmpty(info.Quant) &&
            !name.Contains(info.Quant, StringComparison.OrdinalIgnoreCase))
            name = $"{name} / {info.Quant}";

        var id = isTuned
            ? "gemma-4-26b-a4b"
            : Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrEmpty(id)) id = "local-model";

        var ctx = isTuned ? 32768
            : info != null && info.Context > 0 ? (int)Math.Min(info.Context, 32768)
            : 16384;

        var mmproj = "";
        if (file.DirectoryName != null && Directory.Exists(file.DirectoryName))
        {
            mmproj = Directory.EnumerateFiles(file.DirectoryName, "mmproj*.gguf", SearchOption.TopDirectoryOnly)
                .FirstOrDefault() ?? "";
        }

        var hfRoot = !string.IsNullOrEmpty(modelRoot) ? System.IO.Path.Combine(modelRoot, "HuggingFace") + "\\" : "";
        return new ModelEntry
        {
            Path = file.FullName,
            Name = name,
            Id = id,
            Context = ctx,
            NativeContext = info?.Context ?? 0,
            Architecture = info?.Architecture ?? "",
            Quant = info?.Quant ?? "",
            ExpertCount = info?.ExpertCount ?? 0,
            Mmproj = mmproj,
            TunedGemma = isTuned,
            Downloaded = hfRoot.Length > 0 && file.FullName.StartsWith(hfRoot, StringComparison.OrdinalIgnoreCase)
        };
    }
}
