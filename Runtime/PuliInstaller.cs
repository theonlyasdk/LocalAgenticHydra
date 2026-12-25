// Automated end-to-end installer and verifier for the Loyal Puli 1.5 packed CUDA runner.
using System.Diagnostics;
using System.Text;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Runtime;

public enum PuliSetupStage { Checking, CreatingVenv, InstallingPackages, DownloadingModel, WritingServer, Verifying, Complete }

public sealed record PuliSetupProgress(
    PuliSetupStage Stage,
    string StatusText,
    double Percent,
    string LogLine = null,
    bool IsIndeterminate = true);

public sealed record PuliSetupResult(string VenvPython, string ModelDir, string ServerScript);

public static class PuliInstaller
{
    public static async Task<PuliSetupResult> SetupAsync(
        AppSettings cfg,
        string modelRoot,
        IProgress<PuliSetupProgress> progress,
        CancellationToken ct,
        string nvidiaSmi = null)
    {
        progress?.Report(new(PuliSetupStage.Checking, "Checking GPU, disk space, and Python...", 5));
        var st = PuliLaunchHelper.Inspect(cfg, modelRoot, nvidiaSmi);
        if (!st.HasNvidiaGpu)
            throw new InvalidOperationException("No NVIDIA GPU detected (nvidia-smi not found). Loyal Puli 1.5 packed CUDA requires an NVIDIA GPU with ~8 GiB VRAM.");
        if (st.TotalVramMiB > 0 && st.TotalVramMiB < PuliLaunchHelper.MinVramMiB)
            progress?.Report(new(PuliSetupStage.Checking, $"Warning: {st.GpuName} reports {st.TotalVramMiB} MiB VRAM; Puli 1.5 peaks near ~7.4 GiB.", 8,
                $"WARN: GPU VRAM {st.TotalVramMiB} MiB is close to Puli 1.5's ~7.4 GiB requirement."));

        var venvPy = st.VenvPython;
        var modelDir = st.ModelDir;
        var needModel = string.IsNullOrEmpty(modelDir);
        var needVenv = string.IsNullOrEmpty(venvPy);
        if (needModel || needVenv)
        {
            var checkPath = needModel ? modelRoot : PuliLaunchHelper.RuntimeDir;
            CheckDiskSpace(checkPath, needModel && needVenv ? PuliLaunchHelper.MinDiskBytes : needModel ? 8L << 30 : 4L << 30);
        }

        if (needVenv)
        {
            if (string.IsNullOrEmpty(st.BasePython))
                throw new InvalidOperationException("No compatible Python (3.11–3.13) was found. Install Python 3.12 (for example: winget install Python.Python.3.12) and re-run setup.");
            progress?.Report(new(PuliSetupStage.CreatingVenv, $"Creating Python venv using {Path.GetFileName(st.BasePython)}...", 12,
                $"Creating venv at {PuliLaunchHelper.DefaultVenvDir} with {st.BasePython}"));
            Directory.CreateDirectory(PuliLaunchHelper.RuntimeDir);
            await RunCheckedAsync(st.BasePython, $"-m venv \"{PuliLaunchHelper.DefaultVenvDir}\"", PuliLaunchHelper.RuntimeDir,
                "Failed to create Python virtual environment.", line => progress?.Report(new(PuliSetupStage.CreatingVenv, line, 15, line)), ct);
            venvPy = PuliLaunchHelper.DefaultVenvPython;
        }
        else
        {
            progress?.Report(new(PuliSetupStage.CreatingVenv, $"Using existing Python environment: {venvPy}", 18, $"Reusing venv: {venvPy}"));
        }

        if (!await HasRequiredPackagesAsync(venvPy, ct))
        {
            var torchIdx = PuliLaunchHelper.ResolveTorchIndex(cfg?.PuliTorchIndex, st.CudaMajor);
            var indexUrl = $"https://download.pytorch.org/whl/{torchIdx}";
            progress?.Report(new(PuliSetupStage.InstallingPackages, $"Installing PyTorch ({torchIdx})...", 25,
                $"pip install torch --index-url {indexUrl}"));
            await RunCheckedAsync(venvPy, $"-m pip install --upgrade pip", PuliLaunchHelper.RuntimeDir,
                "Failed to upgrade pip.", line => progress?.Report(new(PuliSetupStage.InstallingPackages, "Upgrading pip...", 26, line)), ct);
            await RunCheckedAsync(venvPy, $"-m pip install torch --index-url {indexUrl}", PuliLaunchHelper.RuntimeDir,
                $"Failed to install PyTorch CUDA ({torchIdx}). Check your internet connection or try cu128 in Settings → Puli 1.5.",
                line => progress?.Report(new(PuliSetupStage.InstallingPackages, $"Installing PyTorch ({torchIdx})...", 35, line)), ct);
            await RunCheckedAsync(venvPy, "-m pip install triton-windows \"transformers>=5.25.1\" safetensors huggingface_hub",
                PuliLaunchHelper.RuntimeDir,
                "Failed to install Triton/Transformers/safetensors. Check your internet connection and retry.",
                line => progress?.Report(new(PuliSetupStage.InstallingPackages, "Installing Triton, Transformers, and safetensors...", 55, line)), ct);
        }
        else
        {
            progress?.Report(new(PuliSetupStage.InstallingPackages, "Required Python CUDA packages already installed.", 60, "Verified torch, triton, transformers, safetensors."));
        }

        if (needModel)
        {
            modelDir = Path.Combine(modelRoot, "Puli1.5");
            Directory.CreateDirectory(modelDir);
            progress?.Report(new(PuliSetupStage.DownloadingModel, $"Downloading {PuliLaunchHelper.RepoId} (~7.0 GB)...", 65,
                $"Downloading {PuliLaunchHelper.RepoId} to {modelDir}"));
            var dlCmd = $"-c \"from huggingface_hub import snapshot_download; snapshot_download('{PuliLaunchHelper.RepoId}', local_dir=r'{modelDir}', ignore_patterns=['assets/*'])\"";
            await RunCheckedAsync(venvPy, dlCmd, modelDir,
                $"Failed to download {PuliLaunchHelper.RepoId} from Hugging Face. Check your internet connection or disk space and retry.",
                line => progress?.Report(new(PuliSetupStage.DownloadingModel, "Downloading Puli 1.5 weights...", 75, line)), ct);
            if (!PuliLaunchHelper.IsPuliPackDir(modelDir))
                throw new InvalidDataException("Download finished, but pack.json/chat.py/SHA256SUMS were missing or incomplete. Re-run setup to repair.");
        }
        else
        {
            progress?.Report(new(PuliSetupStage.DownloadingModel, $"Using existing model folder: {modelDir}", 85, $"Reusing model weights: {modelDir}"));
        }

        progress?.Report(new(PuliSetupStage.WritingServer, "Writing OpenAI-compatible Puli 1.5 CUDA server...", 90,
            $"Writing {PuliLaunchHelper.ServerScriptPath}"));
        var scriptPath = PuliServerScript.WriteScript();

        progress?.Report(new(PuliSetupStage.Verifying, "Verifying CUDA, Triton, and SDPA fallback...", 95, "Running runtime probe..."));
        var probeCode = "import torch, triton, transformers, safetensors; assert torch.cuda.is_available(), 'CUDA unavailable'; print('OK:', torch.__version__, torch.cuda.get_device_name(0), 'triton', triton.__version__)";
        await RunCheckedAsync(venvPy, $"-c \"{probeCode}\"", PuliLaunchHelper.RuntimeDir,
            "CUDA/Triton verification failed. Ensure your NVIDIA driver is up to date and PyTorch matches your CUDA version.",
            line => progress?.Report(new(PuliSetupStage.Verifying, line, 98, line)), ct);

        progress?.Report(new(PuliSetupStage.Complete, "Loyal Puli 1.5 CUDA setup complete.", 100, "Ready to start.", false));
        return new PuliSetupResult(venvPy, modelDir, scriptPath);
    }

    public static async Task<string> DownloadDFlashAsync(string venvPy, string modelRoot, Action<string> onLine, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(venvPy) || !File.Exists(venvPy))
            throw new InvalidOperationException("Set up the Puli CUDA Python environment first via Auto-Setup / Repair.");
        var destDir = Path.Combine(modelRoot, "DFlash2");
        Directory.CreateDirectory(destDir);
        var destFile = Path.Combine(destDir, PuliLaunchHelper.DFlashFilename);
        var cmd = $"-c \"from huggingface_hub import hf_hub_download; print(hf_hub_download('{PuliLaunchHelper.DFlashRepoId}', '{PuliLaunchHelper.DFlashFilename}', local_dir=r'{destDir}'))\"";
        await RunCheckedAsync(venvPy, cmd, destDir, "Failed to download DFlash-2 LowVRAM-L3 drafter.", onLine, ct);
        if (!File.Exists(destFile))
            throw new FileNotFoundException("DFlash-2 download completed, but the GGUF file was missing.", destFile);
        using var sha = System.Security.Cryptography.SHA256.Create();
        await using var fs = File.OpenRead(destFile);
        var hash = Convert.ToHexStringLower(await sha.ComputeHashAsync(fs, ct));
        if (!string.Equals(hash, PuliLaunchHelper.DFlashSha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(destFile); } catch { }
            throw new InvalidDataException($"DFlash-2 SHA-256 mismatch (got {hash}, expected {PuliLaunchHelper.DFlashSha256}). File removed.");
        }
        return destFile;
    }

    private static void CheckDiskSpace(string path, long requiredBytes)
    {
        try
        {
            Directory.CreateDirectory(path);
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return;
            var free = new DriveInfo(root).AvailableFreeSpace;
            if (free < requiredBytes)
                throw new IOException($"Not enough free disk space on {root} ({AppPaths.FormatSize(free)} free, need at least {AppPaths.FormatSize(requiredBytes)}).");
        }
        catch (IOException) { throw; }
        catch (Exception ex) { AppPaths.Log($"Could not verify disk space for Puli setup: {ex.Message}", "Warning"); }
    }

    private static async Task<bool> HasRequiredPackagesAsync(string venvPy, CancellationToken ct)
    {
        try
        {
            var code = "import torch, triton, transformers, safetensors, huggingface_hub; assert torch.cuda.is_available()";
            using var p = Process.Start(new ProcessStartInfo(venvPy, $"-c \"{code}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return false;
            await p.WaitForExitAsync(ct);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task RunCheckedAsync(string exe, string args, string workDir, string errPrefix, Action<string> onLine, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var tail = new Queue<string>();
        var psi = new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = workDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var proc = new Process { StartInfo = psi };
        void Capture(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (tail)
            {
                tail.Enqueue(line);
                if (tail.Count > 12) tail.Dequeue();
            }
            onLine?.Invoke(line);
        }
        proc.OutputDataReceived += (_, e) => Capture(e.Data);
        proc.ErrorDataReceived += (_, e) => Capture(e.Data);
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        using var reg = ct.Register(() => { try { ProcessJob.KillTree(proc); } catch { } });
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { ProcessJob.KillTree(proc); } catch { }
            throw;
        }
        if (proc.ExitCode != 0)
        {
            string details;
            lock (tail) details = string.Join(Environment.NewLine, tail);
            throw new InvalidOperationException($"{errPrefix} (exit {proc.ExitCode})\n{details}".Trim());
        }
    }
}
