// Centralized application paths, logging, and legacy folder migration.
namespace LocalAgenticHydra.Core;

public static class AppPaths
{
    public const string AppName = "Local Agentic Hydra";
    public const string AppVersion = "1.3.0";

    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ASDK", "LocalAgenticHydra");

    public static string ConfigDir => Path.Combine(DataDir, "Config");
    public static string ChatsDir => Path.Combine(DataDir, "Data");
    public static string ModelsDir => Path.Combine(DataDir, "Models");
    public static string RuntimeRoot => Path.Combine(DataDir, "Runtimes");
    public static string WorkspaceDir => Path.Combine(DataDir, "Workspace");
    public static string WebViewDir => Path.Combine(DataDir, "WebView2");
    public static string LogsDir => Path.Combine(DataDir, "Logs");

    public static string SettingsPath => Path.Combine(ConfigDir, "Settings.json");
    public static string ChatsPath => Path.Combine(ChatsDir, "Chats.json");
    public static string PromptsPath => Path.Combine(ChatsDir, "Prompts.json");
    public static string LogPath => Path.Combine(LogsDir, "App.log");

    private static string[] LegacyDirs =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ASDK", "Local Agentic Hydra"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gemma OpenCode")
    ];

    public static string ResolveModelRoot(AppSettings cfg)
    {
        var env = Environment.GetEnvironmentVariable("LOCALAGENTICHYDRA_MODEL_ROOT");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        if (!string.IsNullOrWhiteSpace(cfg?.ModelRoot)) return Path.GetFullPath(cfg.ModelRoot);
        return ModelsDir;
    }

    public static string ResolveTunedModelPath(AppSettings cfg, string modelRoot)
    {
        if (!string.IsNullOrWhiteSpace(cfg?.TunedModelPath)) return Path.GetFullPath(cfg.TunedModelPath);
        return Path.Combine(modelRoot, "Gemma4", "gemma-4-26B-A4B-it-Q4_K_M", "model.gguf");
    }

    public static void EnsureDirectories()
    {
        foreach (var dir in new[] { DataDir, ConfigDir, ChatsDir, ModelsDir, RuntimeRoot, WorkspaceDir, LogsDir })
            Directory.CreateDirectory(dir);
    }

    public static void MigrateLegacyData()
    {
        EnsureDirectories();
        foreach (var legacy in LegacyDirs)
        {
            if (!Directory.Exists(legacy)) continue;
            try
            {
                MoveIfMissing(Path.Combine(legacy, "Settings.json"), SettingsPath);
                MoveIfMissing(Path.Combine(legacy, "Chats.json"), ChatsPath);
                MoveIfMissing(Path.Combine(legacy, "Prompts.json"), PromptsPath);
                MoveIfMissing(Path.Combine(legacy, "app.log"), LogPath);
                MoveIfMissing(Path.Combine(legacy, "app.log.1"), LogPath + ".1");
                foreach (var log in Directory.EnumerateFiles(legacy, "llama-*.log"))
                    MoveIfMissing(log, Path.Combine(LogsDir, Path.GetFileName(log)));
                foreach (var bak in Directory.EnumerateFiles(legacy, "Settings.json*.bak"))
                    MoveIfMissing(bak, Path.Combine(ConfigDir, Path.GetFileName(bak)));
                MergeDir(Path.Combine(legacy, "Models"), ModelsDir);
                MergeDir(Path.Combine(legacy, "Runtimes"), RuntimeRoot);
                MergeDir(Path.Combine(legacy, "Workspace"), WorkspaceDir);
                MergeDir(Path.Combine(legacy, "Config"), ConfigDir);
                MergeDir(Path.Combine(legacy, "Data"), ChatsDir);
                MergeDir(Path.Combine(legacy, "Logs"), LogsDir);

                if (!Directory.EnumerateFileSystemEntries(legacy).Any())
                    Directory.Delete(legacy);
            }
            catch (Exception ex)
            {
                Log($"Legacy data migration failed from {legacy}: {ex.Message}", "Warning");
            }
        }
    }

    public static void Log(string msg, string level = "Info")
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 1024 * 1024)
            {
                var old = LogPath + ".1";
                if (File.Exists(old)) File.Delete(old);
                File.Move(LogPath, old);
            }
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {msg}{Environment.NewLine}";
            File.AppendAllText(LogPath, line, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // Logging must never interrupt user actions.
        }
    }

    public static string FormatPageUsage(double pct, long totalBytes)
    {
        var v = Math.Max(0, Math.Min(100, pct));
        if (totalBytes > 0)
            return $"{totalBytes * v / 100 / (1024d * 1024 * 1024):N1} / {totalBytes / (1024d * 1024 * 1024):N1} GiB ({v:N0}%)";
        return $"{v:N0}%";
    }

    public static string FormatSize(long bytes) =>
        bytes >= 1L << 30
            ? $"{bytes / (double)(1L << 30):N2} GiB"
            : $"{bytes / (double)(1L << 20):N1} MiB";

    private static void MoveIfMissing(string src, string dst)
    {
        if (!File.Exists(src) || File.Exists(dst)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(src, dst);
    }

    private static void MergeDir(string srcDir, string dstDir)
    {
        if (!Directory.Exists(srcDir)) return;
        Directory.CreateDirectory(dstDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(srcDir))
        {
            var dst = Path.Combine(dstDir, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                if (!Directory.Exists(dst)) Directory.Move(entry, dst);
                else MergeDir(entry, dst);
            }
            else if (!File.Exists(dst))
            {
                File.Move(entry, dst);
            }
        }
        if (!Directory.EnumerateFileSystemEntries(srcDir).Any())
            Directory.Delete(srcDir);
    }
}
