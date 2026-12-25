// llama-server executable discovery, managed runtime lookup, and BasinKV rules.
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;

namespace LocalAgenticHydra.Runtime;

public sealed record ResolvedRuntime(FileInfo Executable, string Device);

public static class RuntimeResolver
{
    private static readonly Regex BasinDir = new(@"[\\/]bin-basinkv[\\/]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BonsaiModel = new(@"Bonsai.*PTQ1_0", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static FileInfo GetManagedRuntime(string pkg)
    {
        if (!Directory.Exists(AppPaths.RuntimeRoot)) return null;
        var arch = string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase)
            ? "arm64" : "x64";
        var rx = new Regex($@"^b(\d+)-{Regex.Escape(pkg)}-{arch}$", RegexOptions.IgnoreCase);
        return Directory.EnumerateDirectories(AppPaths.RuntimeRoot)
            .Select(d => new { Dir = d, Match = rx.Match(Path.GetFileName(d)) })
            .Where(x => x.Match.Success)
            .OrderByDescending(x => int.Parse(x.Match.Groups[1].Value))
            .SelectMany(x => Directory.EnumerateFiles(x.Dir, "llama-server.exe", SearchOption.AllDirectories))
            .Select(f => new FileInfo(f))
            .FirstOrDefault();
    }

    private static readonly Lazy<bool> NvidiaDetected = new(DetectNvidiaGpu);

    public static bool HasNvidiaGpu() => NvidiaDetected.Value;

    private static bool DetectNvidiaGpu()
    {
        if (FindOnPath("nvidia-smi.exe") != null) return true;
        var sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
        return File.Exists(sys32);
    }

    public static ResolvedRuntime Resolve(AppSettings cfg, string sourceOverride = null)
    {
        var src = sourceOverride ?? cfg.RuntimeSource;
        FileInfo exe = null;
        string dev = null;

        if (src == "Custom")
        {
            if (!string.IsNullOrEmpty(cfg.RuntimePath) && File.Exists(cfg.RuntimePath))
                exe = new FileInfo(cfg.RuntimePath);
        }
        else if (src == "Managed")
        {
            exe = GetManagedRuntime(cfg.RuntimePackage);
            if (cfg.RuntimePackage is "cpu" or "turboquant-cpu") dev = "none";
        }
        else
        {
            var sys = FindOnPath("llama-server.exe");
            if (sys != null) exe = new FileInfo(sys);
            else exe = (HasNvidiaGpu() ? GetManagedRuntime("cuda") : null)
                ?? GetManagedRuntime("turboquant-vulkan")
                ?? GetManagedRuntime("vulkan")
                ?? GetManagedRuntime("cuda")
                ?? GetManagedRuntime("turboquant-cpu")
                ?? GetManagedRuntime("cpu");
        }

        if (cfg.RuntimeDevice == "CPU only") dev = "none";
        return new ResolvedRuntime(exe, dev);
    }

    public static string[] GetBasinKvArgs(string exePath, string modelPath) =>
        BasinDir.IsMatch(exePath ?? "") && BonsaiModel.IsMatch(modelPath ?? "")
            ? ["--oasiskv", "--oasiskv-resident", "2048", "--oasiskv-cap", "8",
               "--oasiskv-index", "sphere", "--oasiskv-beta", "0.10", "--oasiskv-kv-quant", "wht_int4"]
            : [];

    public static bool IsBasinKvMode(string exePath, string modelPath, string dev, bool hasMmproj) =>
        dev != "none" && !hasMmproj && GetBasinKvArgs(exePath, modelPath).Length > 0;

    public static bool IsTurboQuant(string exePath) =>
        (exePath ?? "").Contains("turboquant", StringComparison.OrdinalIgnoreCase);

    public static bool IsCuda(string exePath) =>
        (exePath ?? "").Contains("-cuda-", StringComparison.OrdinalIgnoreCase);

    public static string GetBrand(string exePath, string modelPath, string dev, bool hasMmproj) =>
        IsBasinKvMode(exePath, modelPath, dev, hasMmproj) ? "BasinKV"
        : IsTurboQuant(exePath) ? "TurboQuant"
        : IsCuda(exePath) ? "llama.cpp CUDA"
        : "llama.cpp";

    public static string GetSelectedBrand(AppSettings cfg, ModelEntry sel)
    {
        if (sel == null) return "llama.cpp";
        if (sel.IsPuliPacked) return "Puli 1.5 CUDA";
        var rt = Resolve(cfg);
        if (rt.Executable == null) return "llama.cpp";
        return GetBrand(rt.Executable.FullName, sel.Path, rt.Device, !string.IsNullOrEmpty(sel.Mmproj));
    }

    public static string FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(full)) return full;
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
        }
        return null;
    }
}
