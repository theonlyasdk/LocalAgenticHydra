// OpenCode CLI discovery and launch with generated provider configuration.
using System.Diagnostics;
using System.Text.Json;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;

namespace LocalAgenticHydra.Runtime;

public static class OpenCodeLauncher
{
    public static string FindCli()
    {
        var env = Environment.GetEnvironmentVariable("LOCALAGENTICHYDRA_OPENCODE_CLI");
        var candidates = new[]
        {
            env,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"npm\node_modules\@opencode\cli\bin\opencode.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\opencode\opencode.exe")
        };
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return Path.GetFullPath(c);

        return RuntimeResolver.FindOnPath("opencode.exe") ?? RuntimeResolver.FindOnPath("opencode");
    }

    public static string BuildConfig(string url, string key, ModelEntry model, int ctx)
    {
        var cfg = new
        {
            providers = new Dictionary<string, object>
            {
                ["gemma-local"] = new
                {
                    name = "Local llama-server",
                    package = "@opencode/ai/providers/openai-compatible",
                    settings = new { baseURL = $"{url}/v1", apiKey = key },
                    models = new Dictionary<string, object>
                    {
                        [model.Id] = new
                        {
                            name = model.Name,
                            capabilities = new { toolCall = true },
                            limit = new { context = ctx, output = 1024 }
                        }
                    }
                }
            }
        };
        return JsonSerializer.Serialize(cfg);
    }

    public static Process Launch(string cliPath, string url, string key, ModelEntry model, int ctx, ProcessJob job)
    {
        if (string.IsNullOrEmpty(cliPath) || !File.Exists(cliPath))
            throw new InvalidOperationException("OpenCode CLI not found. Install it or set LOCALAGENTICHYDRA_OPENCODE_CLI to its executable.");

        Directory.CreateDirectory(AppPaths.WorkspaceDir);
        var psi = new ProcessStartInfo(cliPath)
        {
            WorkingDirectory = AppPaths.WorkspaceDir,
            UseShellExecute = false,
            Arguments = ProcessArgs.Join(["mini", "--standalone", "--model", $"gemma-local/{model.Id}"])
        };
        psi.Environment["XDG_CONFIG_HOME"] = Path.Combine(AppPaths.DataDir, "Config");
        psi.Environment["OPENCODE_CONFIG_CONTENT"] = BuildConfig(url, key, model, ctx);
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch OpenCode CLI.");
        job.Attach(proc);
        return proc;
    }
}
