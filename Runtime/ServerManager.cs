// Manages the local llama-server process lifecycle, readiness polling, and LAN addresses.
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;

namespace LocalAgenticHydra.Runtime;

public sealed class ServerManager : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1.5) };
    private readonly ProcessJob _job = new();
    private DateTime _deadline;

    public Process Server { get; private set; }
    public Process Client { get; set; }
    public DateTime ClientStarted { get; set; }
    public bool Ready { get; set; }
    public string Url { get; private set; } = "";
    public int Port { get; private set; }
    public string ApiKey { get; private set; } = "";
    public string LogPath { get; private set; }
    public string GpuProfile { get; private set; } = "standard";
    public string RuntimeBrand { get; private set; } = "llama.cpp";
    public bool LanEnabled { get; private set; }
    public ModelEntry ActiveModel { get; private set; }
    public Dictionary<string, object> ActiveSettings { get; private set; } = new();
    public int ActiveContext { get; private set; }
    public long? ReportedContext { get; private set; }
    public bool OpenClientOnReady { get; set; }

    public ProcessJob Job => _job;

    public void Start(AppSettings cfg, ModelEntry model, Dictionary<string, object> opts, bool forceStandard, bool lan, string nvidiaSmi)
    {
        if (model == null || !File.Exists(model.Path))
            throw new InvalidOperationException("Select an existing model.");
        if (model.IsPuliPacked)
        {
            StartPuli(cfg, model, opts, lan, nvidiaSmi);
            return;
        }
        GgufValidator.Confirm(model.Path);

        ActiveModel = model;
        ActiveSettings = opts ?? new();
        ActiveContext = model.Context;
        ReportedContext = null;
        if (ActiveSettings.TryGetValue("ContextSize", out var cVal)) ActiveContext = Convert.ToInt32(cVal);

        var rt = RuntimeResolver.Resolve(cfg);
        if (rt.Executable == null)
            throw new InvalidOperationException("No llama-server runtime found. Open Settings to install one or choose an existing llama-server.exe.");

        var dev = rt.Device;
        var hasGpuLayers = ActiveSettings.TryGetValue("GpuLayers", out var glVal);
        var gpuLayers = hasGpuLayers ? Convert.ToInt32(glVal) : -1;
        if (hasGpuLayers && gpuLayers == 0) dev = "none";
        if (dev == "none" && gpuLayers > 0)
            throw new InvalidOperationException("The selected runtime is configured for CPU only. Clear GPU layers or set it to 0.");
        if (dev == "none" && ActiveSettings.TryGetValue("ExpertCache", out var ecVal) && Convert.ToInt32(ecVal) > 0)
            throw new InvalidOperationException("GPU expert cache requires GPU offload. Set the expert cache to 0 for CPU mode.");

        var useBasin = RuntimeResolver.IsBasinKvMode(rt.Executable.FullName, model.Path, dev, !string.IsNullOrEmpty(model.Mmproj));
        var useTurbo = !useBasin && RuntimeResolver.IsTurboQuant(rt.Executable.FullName);
        var basinArgs = useBasin ? RuntimeResolver.GetBasinKvArgs(rt.Executable.FullName, model.Path) : [];
        RuntimeBrand = useBasin ? "BasinKV" : useTurbo ? "TurboQuant" : "llama.cpp";
        if (useBasin && ActiveContext > 131072) ActiveContext = 131072;

        LanEnabled = lan;
        var bind = lan ? IPAddress.Any : IPAddress.Loopback;
        using (var listener = new TcpListener(bind, 0))
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        Url = $"http://127.0.0.1:{Port}";
        ApiKey = Guid.NewGuid().ToString("N");

        Directory.CreateDirectory(AppPaths.WorkspaceDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        Directory.CreateDirectory(AppPaths.LogsDir);
        LogPath = Path.Combine(AppPaths.LogsDir, $"llama-{stamp}.log");
        var outPath = Path.Combine(AppPaths.LogsDir, $"llama-{stamp}.stdout.log");

        var kvArgs = new List<string>();
        var gpuArgs = new List<string>();
        if (model.TunedGemma && dev != "none") gpuArgs.Add("--cpu-moe");
        GpuProfile = "standard";

        if (model.TunedGemma && dev == "CUDA0" && !string.IsNullOrEmpty(nvidiaSmi) && !forceStandard)
        {
            var free = SystemMetrics.ReadNvidiaFreeMiB(nvidiaSmi);
            if (free >= 7200)
            {
                gpuArgs = ["--n-cpu-moe", "23"];
                kvArgs = ["--cache-type-k", "q8_0", "--cache-type-v", "q8_0"];
                GpuProfile = "fast";
            }
        }
        if (ActiveSettings.TryGetValue("CpuExperts", out var ce)) gpuArgs = ["--n-cpu-moe", ce.ToString()!];
        if (ActiveSettings.TryGetValue("KvType", out var kv) && !useBasin)
            kvArgs = ["--cache-type-k", kv.ToString()!, "--cache-type-v", kv.ToString()!];
        else if (useTurbo)
            kvArgs = ["--cache-type-k", "turbo4", "--cache-type-v", "turbo4"];

        var flags = new Dictionary<string, string>
        {
            ["ExpertCache"] = "--moe-cache-mib",
            ["PromptCache"] = "--cache-ram",
            ["Threads"] = "--threads"
        };
        foreach (var (k, flag) in flags)
        {
            if (useBasin && k == "PromptCache") continue;
            if (ActiveSettings.TryGetValue(k, out var fv)) { gpuArgs.Add(flag); gpuArgs.Add(fv.ToString()!); }
        }
        if (ActiveSettings.Count > 0) GpuProfile = "custom";
        if (dev == "none") GpuProfile = "CPU";
        if (useBasin) GpuProfile = "basinkv";

        var layers = dev == "none" ? "0" : hasGpuLayers ? gpuLayers.ToString() : useBasin ? "99" : "auto";
        var headroom = ActiveSettings.TryGetValue("Headroom", out var hr) ? Convert.ToInt32(hr) : 1536;
        var batch = ActiveSettings.TryGetValue("BatchSize", out var bs) ? Convert.ToInt32(bs) : dev == "none" ? 256 : 512;
        var ubatch = Math.Min(dev == "none" ? 128 : 256, batch);
        var parallel = ActiveSettings.TryGetValue("ParallelSlots", out var ps) ? Math.Max(1, Convert.ToInt32(ps)) : 1;

        var args = new List<string>
        {
            "--model", model.Path, "--alias", model.Id,
            "--host", bind.ToString(), "--port", Port.ToString(), "--api-key", ApiKey
        };
        if (!string.IsNullOrEmpty(dev)) { args.Add("--device"); args.Add(dev); }
        args.AddRange(["--gpu-layers", layers]);
        args.AddRange(gpuArgs);
        args.AddRange(kvArgs);
        args.AddRange(basinArgs);
        if (!string.IsNullOrEmpty(model.Mmproj)) { args.Add("--mmproj"); args.Add(model.Mmproj); }
        if (useBasin) args.AddRange(["--fit", "off"]);
        else args.AddRange(["--fit", "on", "--fit-target", headroom.ToString()]);
        args.AddRange([
            "--ctx-size", ActiveContext.ToString(),
            "--parallel", parallel.ToString(),
            "--batch-size", batch.ToString(),
            "--ubatch-size", ubatch.ToString(),
            "--flash-attn", "on", "--jinja"
        ]);

        LaunchProcess(rt.Executable.FullName, args, rt.Executable.DirectoryName!, LogPath, outPath);
        _deadline = DateTime.UtcNow.AddMinutes(5);
        var mm = string.IsNullOrEmpty(model.Mmproj) ? "" : " with vision projector";
        AppPaths.Log($"Started llama-server for '{model.Name}' on port {Port} ({GpuProfile} mode, {parallel} slot(s){mm}).");
    }

    private void StartPuli(AppSettings cfg, ModelEntry model, Dictionary<string, object> opts, bool lan, string nvidiaSmi)
    {
        var modelDir = Path.GetDirectoryName(model.Path) ?? "";
        if (!PuliLaunchHelper.IsPuliPackDir(modelDir))
            throw new InvalidOperationException("The selected folder is not a complete Loyal Puli 1.5 packed model (missing pack.json, chat.py, or SHA256SUMS).");
        var st = PuliLaunchHelper.Inspect(cfg, Path.GetDirectoryName(modelDir), nvidiaSmi);
        if (!st.HasNvidiaGpu)
            throw new InvalidOperationException("No NVIDIA GPU detected. Loyal Puli 1.5 packed CUDA requires an NVIDIA GPU.");
        if (string.IsNullOrEmpty(st.VenvPython) || !File.Exists(st.VenvPython))
            throw new InvalidOperationException("Puli 1.5 CUDA Python environment is not set up. Run Settings → Puli 1.5 → Auto-Setup.");

        PuliServerScript.WriteScript();
        ActiveModel = model;
        ActiveSettings = opts ?? new();
        var reqCtx = ActiveSettings.TryGetValue("ContextSize", out var cVal) ? Convert.ToInt32(cVal) : (cfg?.PuliMaxContext ?? 8192);
        ActiveContext = Math.Clamp(reqCtx, 512, 131072);
        ReportedContext = null;
        RuntimeBrand = "Puli 1.5 CUDA";
        GpuProfile = "puli-cuda";
        LanEnabled = lan;

        var bind = lan ? IPAddress.Any : IPAddress.Loopback;
        using (var listener = new TcpListener(bind, 0))
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        Url = $"http://127.0.0.1:{Port}";
        ApiKey = Guid.NewGuid().ToString("N");
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        Directory.CreateDirectory(AppPaths.LogsDir);
        LogPath = Path.Combine(AppPaths.LogsDir, $"puli-{stamp}.log");
        var outPath = Path.Combine(AppPaths.LogsDir, $"puli-{stamp}.stdout.log");

        var args = PuliLaunchHelper.BuildServerArgs(cfg, modelDir, bind.ToString(), Port, ApiKey, ActiveContext);
        LaunchProcess(st.VenvPython, args, PuliLaunchHelper.RuntimeDir, LogPath, outPath);
        _deadline = DateTime.UtcNow.AddMinutes(6);
        AppPaths.Log($"Started Puli 1.5 CUDA server for '{model.Name}' on port {Port} (ctx={ActiveContext}, strength={cfg?.PuliStrength ?? "low"}).");
    }

    private void LaunchProcess(string exe, List<string> args, string workDir, string logPath, string outPath)
    {
        var errStream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        var outStream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        var psi = new ProcessStartInfo(exe, ProcessArgs.Join(args))
        {
            WorkingDirectory = workDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        var proc = new Process { StartInfo = psi };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (errStream) { var b = System.Text.Encoding.UTF8.GetBytes(e.Data + Environment.NewLine); errStream.Write(b, 0, b.Length); errStream.Flush(); }
        };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (outStream) { var b = System.Text.Encoding.UTF8.GetBytes(e.Data + Environment.NewLine); outStream.Write(b, 0, b.Length); outStream.Flush(); }
        };
        proc.Exited += (_, _) => { lock (errStream) errStream.Dispose(); lock (outStream) outStream.Dispose(); };
        proc.EnableRaisingEvents = true;
        proc.Start();
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        Server = proc;
        _job.Attach(proc);
    }

    public async Task<bool> CheckReadyAsync()
    {
        if (Server == null) throw new InvalidOperationException($"The local {RuntimeBrand} server is not running.");
        if (Server.HasExited)
        {
            var tail = "";
            if (!string.IsNullOrEmpty(LogPath) && File.Exists(LogPath))
            {
                var lines = ReadTail(LogPath, 8);
                tail = string.Join(Environment.NewLine, lines);
            }
            throw new InvalidOperationException(ActiveModel?.IsPuliPacked == true
                ? PuliLaunchHelper.FormatExitError(Server.ExitCode, tail, ActiveModel.Name)
                : FormatExitError(Server.ExitCode, tail, ActiveModel?.Name ?? "This model"));
        }
        if (DateTime.UtcNow >= _deadline)
            throw new TimeoutException("The model timed out during loading. See the server log.");

        try
        {
            using var hReq = new HttpRequestMessage(HttpMethod.Get, $"{Url}/health");
            hReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            using var hRes = await Http.SendAsync(hReq);
            if (!hRes.IsSuccessStatusCode) return false;
            using var hDoc = JsonDocument.Parse(await hRes.Content.ReadAsStringAsync());
            if (!hDoc.RootElement.TryGetProperty("status", out var st) || st.GetString() != "ok") return false;

            using var mReq = new HttpRequestMessage(HttpMethod.Get, $"{Url}/v1/models");
            mReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            using var mRes = await Http.SendAsync(mReq);
            if (!mRes.IsSuccessStatusCode) return false;
            using var mDoc = JsonDocument.Parse(await mRes.Content.ReadAsStringAsync());
            var hasModel = mDoc.RootElement.TryGetProperty("data", out var data) &&
                data.EnumerateArray().Any(x => x.TryGetProperty("id", out var id) && id.GetString() == ActiveModel?.Id);
            if (!hasModel) return false;

            try
            {
                using var pReq = new HttpRequestMessage(HttpMethod.Get, $"{Url}/props");
                pReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
                using var pRes = await Http.SendAsync(pReq);
                if (pRes.IsSuccessStatusCode)
                {
                    using var pDoc = JsonDocument.Parse(await pRes.Content.ReadAsStringAsync());
                    if (pDoc.RootElement.TryGetProperty("default_generation_settings", out var gs) &&
                        gs.TryGetProperty("n_ctx", out var nc) && nc.TryGetInt64(out var nCtx) && nCtx > 0)
                        ReportedContext = nCtx;
                }
            }
            catch (Exception ex)
            {
                AppPaths.Log($"Could not read the server context size: {ex.Message}", "Warning");
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        if (Server != null && !Server.HasExited)
        {
            AppPaths.Log($"Stopping llama-server (PID {Server.Id}).");
            ProcessJob.KillTree(Server);
        }
        if (Client != null && !Client.HasExited)
        {
            AppPaths.Log($"Stopping OpenCode CLI (PID {Client.Id}).");
            ProcessJob.KillTree(Client);
        }
        Server = null;
        Client = null;
        Ready = false;
        ReportedContext = null;
    }

    public ChatTarget GetLocalTarget()
    {
        if (!Ready || ActiveModel == null) return null;
        return new ChatTarget
        {
            Url = $"{Url}/v1",
            Model = ActiveModel.Id,
            Name = ActiveModel.Name,
            Key = ApiKey,
            IsLocal = true,
            Provider = "Local",
            ContextLimit = ReportedContext ?? ActiveContext,
            ContextSource = ReportedContext.HasValue ? "reported" : "configured"
        };
    }

    public static string[] GetLanAddresses()
    {
        var list = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var ip in nic.GetIPProperties().UnicastAddresses)
            {
                var addr = ip.Address;
                if (addr.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(addr) &&
                    !addr.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    list.Add(addr.ToString());
            }
        }
        return list.Distinct().OrderBy(x => x).ToArray();
    }

    private static string FormatExitError(int exitCode, string tail, string modelName)
    {
        if (tail.Contains("requires a weight scale", StringComparison.OrdinalIgnoreCase) &&
            tail.Contains("is missing", StringComparison.OrdinalIgnoreCase))
        {
            return $"'{modelName}' uses an older NVFP4/FP8 format missing required .scale tensors. Download a re-converted GGUF or a standard quant (e.g. Q4_K_M, IQ4_XS).";
        }
        return $"llama-server exited ({exitCode}). {tail}";
    }

    public static string[] ReadTail(string path, int maxLines)
    {
        var lines = new List<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        while (sr.ReadLine() is { } line)
        {
            lines.Add(line);
            if (lines.Count > maxLines) lines.RemoveAt(0);
        }
        return lines.ToArray();
    }

    public static string TryReadLastSpeed(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var lines = ReadTail(path, 60);
        var rx = new Regex(@"I slot print_timing:\s+id\s+\d+\s+\|\s+task\s+\d+\s+\|\s+eval time\s*=.*?\b(\d+(?:\.\d+)?)\s+tokens per second\)");
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var m = rx.Match(lines[i]);
            if (m.Success) return m.Groups[1].Value;
        }
        return null;
    }

    public void Dispose()
    {
        Stop();
        _job.Dispose();
    }
}
