// Zip backup and restore for Settings.json and Chats.json.
using System.IO.Compression;
using System.Text.Json;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Ui.Settings;

public static class SettingsBackup
{
    public static void Export(string zipPath)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var entries = new[]
        {
            (Path: AppPaths.SettingsPath, Name: "Settings.json"),
            (Path: AppPaths.ChatsPath, Name: "Chats.json"),
            (Path: AppPaths.PromptsPath, Name: "Prompts.json")
        };
        foreach (var (src, name) in entries)
        {
            if (File.Exists(src))
                zip.CreateEntryFromFile(src, name, CompressionLevel.Optimal);
        }
    }

    public static AppSettings Restore(string zipPath, AppSettings current)
    {
        var stage = Path.Combine(Path.GetTempPath(), $"LocalAgenticHydraRestore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var name in new[] { "Settings.json", "Chats.json", "Prompts.json" })
                    zip.GetEntry(name)?.ExtractToFile(Path.Combine(stage, name), true);
            }
            var settingsFile = Path.Combine(stage, "Settings.json");
            if (!File.Exists(settingsFile)) throw new InvalidOperationException("The backup does not contain Settings.json.");
            var loaded = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(settingsFile));
            var merged = SettingsStore.Merge(current, loaded);
            SettingsStore.Save(merged);

            var chats = Path.Combine(stage, "Chats.json");
            if (File.Exists(chats))
            {
                Directory.CreateDirectory(AppPaths.ChatsDir);
                File.Copy(chats, AppPaths.ChatsPath, true);
            }
            var prompts = Path.Combine(stage, "Prompts.json");
            if (File.Exists(prompts))
            {
                Directory.CreateDirectory(AppPaths.ChatsDir);
                File.Copy(prompts, AppPaths.PromptsPath, true);
            }
            return merged;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }
}
