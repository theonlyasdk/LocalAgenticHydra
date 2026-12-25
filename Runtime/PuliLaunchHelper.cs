// Helpers for Loyal Puli 1.5 packed ternary model detection, runtime resolution, and error formatting.
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Runtime;

public sealed record PuliRuntimeStatus(
    bool HasNvidiaGpu,
    string GpuName,
    int TotalVramMiB,
    int CudaMajor,
    string BasePython,
    string VenvPython,
    string ModelDir,
    bool HasServerScript,
    string[] Issues)
{
    public bool CanLaunch =>
        HasNvidiaGpu &&
        !string.IsNullOrEmpty(VenvPython) && File.Exists(VenvPython) &&
        !string.IsNullOrEmpty(ModelDir) && PuliLaunchHelper.IsPuliPackDir(ModelDir);
}

public static class PuliLaunchHelper
{
    public const string RepoId = "LoyalAI/Loyal-Puli-1.5-30B";
    public const string DFlashRepoId = "ARRANCORE/DFlash2-Muse-Glimmer-1.5-30B-LowVRAM";
    public const string DFlashFilename = "DFlash2-Muse-Glimmer-1.5-30B-LowVRAM-L3.gguf";
    public const string DFlashSha256 = "e0642d7fee440b86a2426f4143ca257664e699ccbba25eae573be4aed22b649f";
    public const string PackFormat = "glimmer-ternary-v1";
    public const long MinDiskBytes = 12L * 1024 * 1024 * 1024;
    public const int MinVramMiB = 7500;
    public const string ServerScriptName = "puli_server.py";
    public static readonly string[] Strengths = ["low", "medium", "high", "xhigh"];
    public static readonly string[] TorchIndexes = ["auto", "cu130", "cu128"];
    public static readonly string[] SpecModes = ["auto", "lookup", "dflash2", "off"];
    public static readonly string[] KvDtypes = ["bf16", "q8"];

    private static readonly Regex CudaVerRx = new(@"CUDA Version:\s*(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PyListRx = new(@"^\s*-V:(\S+)\s+(.+\.exe)\s*$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex PyVerRx = new(@"Python\s+(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string RuntimeDir => Path.Combine(AppPaths.RuntimeRoot, "puli-cuda");
    public static string DefaultVenvDir => Path.Combine(RuntimeDir, ".venv");
    public static string DefaultVenvPython => Path.Combine(DefaultVenvDir, "Scripts", "python.exe");
    public static string ServerScriptPath => Path.Combine(RuntimeDir, ServerScriptName);

    public static string[] CandidateScratchDirs =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "scratch", "puli-1.5")
    ];

    public static bool IsPuliPackFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        if (!string.Equals(Path.GetFileName(path), "pack.json", StringComparison.OrdinalIgnoreCase)) return false;
        return IsPuliPackDir(Path.GetDirectoryName(path));
    }

    public static bool IsPuliPackDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        var pack = Path.Combine(dir, "pack.json");
        var chat = Path.Combine(dir, "chat.py");
        var sums = Path.Combine(dir, "SHA256SUMS");
        if (!File.Exists(pack) || !File.Exists(chat) || !File.Exists(sums)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(pack));
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                string.Equals(fmt.GetString(), PackFormat, StringComparison.OrdinalIgnoreCase))
                return true;
            return File.Exists(Path.Combine(dir, "layer-00.st")) && File.Exists(Path.Combine(dir, "config.json"));
        }
        catch
        {
            return false;
        }
    }

    public static long? GetPackWeightBytes(string packOrDir)
    {
        try
        {
            var dir = File.Exists(packOrDir) ? Path.GetDirectoryName(packOrDir) : packOrDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            return Directory.EnumerateFiles(dir, "*.st", SearchOption.TopDirectoryOnly)
                .Sum(f => new FileInfo(f).Length);
        }
        catch
        {
            return null;
        }
    }

    public static string FindModelDir(AppSettings cfg, string modelRoot = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(cfg?.PuliModelDir)) candidates.Add(cfg.PuliModelDir);
        if (!string.IsNullOrWhiteSpace(modelRoot))
        {
            candidates.Add(Path.Combine(modelRoot, "Puli1.5"));
            candidates.Add(Path.Combine(modelRoot, "Loyal-Puli-1.5-30B"));
        }
        candidates.Add(Path.Combine(AppPaths.ModelsDir, "Puli1.5"));
        foreach (var s in CandidateScratchDirs) candidates.Add(Path.Combine(s, "Puli1.5"));

        return candidates.FirstOrDefault(IsPuliPackDir) ?? "";
    }

    public static string FindDFlashPath(AppSettings cfg, string modelRoot = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(cfg?.PuliDFlashPath)) candidates.Add(cfg.PuliDFlashPath);
        if (!string.IsNullOrWhiteSpace(modelRoot))
            candidates.Add(Path.Combine(modelRoot, "DFlash2", DFlashFilename));
        candidates.Add(Path.Combine(AppPaths.ModelsDir, "DFlash2", DFlashFilename));
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    public static string FindVenvPython(AppSettings cfg)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(cfg?.PuliPythonPath)) candidates.Add(cfg.PuliPythonPath);
        candidates.Add(DefaultVenvPython);
        foreach (var s in CandidateScratchDirs)
            candidates.Add(Path.Combine(s, ".venv", "Scripts", "python.exe"));
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    public static string FindSystemPython()
    {
        var py = RuntimeResolver.FindOnPath("py.exe");
        if (py != null)
        {
            var listOut = RunQuick(py, "-0p", 4000);
            var candidates = new List<(string Exe, int Minor)>();
            foreach (Match m in PyListRx.Matches(listOut))
            {
                var tag = m.Groups[1].Value;
                var exe = m.Groups[2].Value.Trim();
                if (tag.EndsWith("t", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) continue;
                var vm = Regex.Match(tag, @"3\.(\d+)");
                if (vm.Success && int.TryParse(vm.Groups[1].Value, out var minor) && minor is >= 11 and <= 13)
                    candidates.Add((exe, minor));
            }
            var pick = candidates.OrderByDescending(c => c.Minor == 12).ThenByDescending(c => c.Minor).FirstOrDefault();
            if (!string.IsNullOrEmpty(pick.Exe)) return pick.Exe;
        }

        foreach (var name in new[] { "python3.12.exe", "python.exe" })
        {
            var exe = RuntimeResolver.FindOnPath(name);
            if (exe == null) continue;
            var ver = RunQuick(exe, "--version", 3000);
            var vm = PyVerRx.Match(ver);
            if (vm.Success && vm.Groups[1].Value == "3" && int.TryParse(vm.Groups[2].Value, out var minor) && minor is >= 11 and <= 13)
                return exe;
        }
        return "";
    }

    public static (bool Ok, string GpuName, int TotalVramMiB, int CudaMajor) ProbeNvidia(string nvidiaSmi = null)
    {
        var smi = !string.IsNullOrEmpty(nvidiaSmi) && File.Exists(nvidiaSmi)
            ? nvidiaSmi
            : RuntimeResolver.FindOnPath("nvidia-smi.exe")
              ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
        if (!File.Exists(smi)) return (false, "", 0, 0);

        var csv = RunQuick(smi, "--query-gpu=name,memory.total --format=csv,noheader,nounits", 4000);
        if (string.IsNullOrWhiteSpace(csv)) return (false, "", 0, 0);
        var line = csv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var parts = line.Split(',');
        var gpu = parts.Length > 0 ? parts[0].Trim() : "NVIDIA GPU";
        var vram = parts.Length > 1 && int.TryParse(parts[1].Trim(), out var v) ? v : 0;

        var full = RunQuick(smi, "", 4000);
        var cm = CudaVerRx.Match(full);
        var cudaMajor = cm.Success && int.TryParse(cm.Groups[1].Value, out var c) ? c : 12;
        return (true, gpu, vram, cudaMajor);
    }

    public static PuliRuntimeStatus Inspect(AppSettings cfg, string modelRoot = null, string nvidiaSmi = null)
    {
        var issues = new List<string>();
        var (hasGpu, gpu, vram, cudaMajor) = ProbeNvidia(nvidiaSmi);
        if (!hasGpu) issues.Add("No NVIDIA GPU detected (nvidia-smi not found). Puli 1.5 packed CUDA requires an NVIDIA GPU.");
        else if (vram > 0 && vram < MinVramMiB) issues.Add($"GPU VRAM is {vram} MiB; Puli 1.5 needs ~7.4 GiB peak VRAM.");

        var basePy = FindSystemPython();
        var venvPy = FindVenvPython(cfg);
        if (string.IsNullOrEmpty(venvPy) && string.IsNullOrEmpty(basePy))
            issues.Add("No Python 3.11–3.13 found. Install Python 3.12 (e.g. winget install Python.Python.3.12).");
        if (string.IsNullOrEmpty(venvPy))
            issues.Add("Puli CUDA Python environment (.venv) is not set up yet.");

        var modelDir = FindModelDir(cfg, modelRoot);
        if (string.IsNullOrEmpty(modelDir))
            issues.Add($"Loyal Puli 1.5 packed weights ({RepoId}) were not found locally.");

        return new PuliRuntimeStatus(hasGpu, gpu, vram, cudaMajor, basePy, venvPy, modelDir, File.Exists(ServerScriptPath), issues.ToArray());
    }

    public static List<string> BuildServerArgs(AppSettings cfg, string modelDir, string bindHost, int port, string apiKey, int contextSize)
    {
        var strength = Strengths.Contains(cfg?.PuliStrength, StringComparer.OrdinalIgnoreCase)
            ? cfg!.PuliStrength.ToLowerInvariant() : "low";
        var specMode = SpecModes.Contains(cfg?.PuliSpecMode, StringComparer.OrdinalIgnoreCase)
            ? cfg!.PuliSpecMode.ToLowerInvariant() : "auto";
        var kvDtype = KvDtypes.Contains(cfg?.PuliKvDtype, StringComparer.OrdinalIgnoreCase)
            ? cfg!.PuliKvDtype.ToLowerInvariant() : "bf16";
        var prefill = Math.Clamp(cfg?.PuliPrefill > 0 ? cfg.PuliPrefill : 1024, 64, 8192);
        var ctx = Math.Clamp(contextSize > 0 ? contextSize : (cfg?.PuliMaxContext > 0 ? cfg.PuliMaxContext : 8192), 512, 131072);
        var args = new List<string>
        {
            "-u", ServerScriptPath,
            "--model-dir", modelDir,
            "--host", bindHost,
            "--port", port.ToString(),
            "--api-key", apiKey,
            "--max-context", ctx.ToString(),
            "--prefill", prefill.ToString(),
            "--strength", strength,
            "--spec-mode", specMode,
            "--kv-dtype", kvDtype
        };
        var dflashPath = FindDFlashPath(cfg);
        if (!string.IsNullOrEmpty(dflashPath))
        {
            args.Add("--dflash-path");
            args.Add(dflashPath);
        }
        if (cfg?.PuliPrefixCache == false) args.Add("--no-prefix-cache");
        if (cfg?.PuliVerifyChecksums == false) args.Add("--skip-verify");
        if (cfg?.PuliRecoverLoops == false) args.Add("--no-recover");
        if (cfg?.PuliSdpaFallback == false) args.Add("--no-sdpa-fallback");
        return args;
    }

    public static string FormatExitError(int exitCode, string tail, string modelName)
    {
        if (tail.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
            tail.Contains("CUDA out of memory", StringComparison.OrdinalIgnoreCase))
            return $"'{modelName}' ran out of GPU memory (needs ~7.4 GiB VRAM). Close other GPU apps or lower Puli max context in Settings → Puli 1.5.";
        if (tail.Contains("Checksum failed", StringComparison.OrdinalIgnoreCase))
            return $"A model file failed SHA-256 verification. Run Puli 1.5 Setup to redownload corrupted weights, or disable checksum verification temporarily.\n{tail}";
        if (tail.Contains("USE_FLASH_ATTENTION", StringComparison.OrdinalIgnoreCase))
            return "PyTorch lacks FlashAttention on Windows. Enable 'SDPA fallback for Windows' in Settings → Puli 1.5.";
        if (tail.Contains("No module named", StringComparison.OrdinalIgnoreCase))
            return $"Puli CUDA Python environment is missing a required package. Run Settings → Puli 1.5 → Auto-Setup / Repair.\n{tail}";
        if (tail.Contains("triton", StringComparison.OrdinalIgnoreCase) && tail.Contains("error", StringComparison.OrdinalIgnoreCase))
            return $"Triton kernel compilation failed. Ensure Visual Studio C++ Build Tools are installed and re-run Auto-Setup.\n{tail}";
        return $"Puli 1.5 server exited ({exitCode}). {tail}".Trim();
    }

    public static string ResolveTorchIndex(string setting, int cudaMajor) =>
        setting is "cu130" or "cu128" ? setting : cudaMajor >= 13 ? "cu130" : "cu128";

    private static string RunQuick(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return "";
            var txt = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } }
            return txt;
        }
        catch
        {
            return "";
        }
    }
}
