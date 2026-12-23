// Persistent user memory/preferences store optionally injected into the system prompt.
using System.Text.Json;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Core;

public sealed class MemoryEntry
{
    public string Id { get; set; } = $"mem_{Guid.NewGuid():N}";
    public string Text { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string CreatedAt { get; set; } = DateTimeOffset.Now.ToString("o");
}

public static class MemoryStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object LockObj = new();
    private static List<MemoryEntry> _cache;

    private static string FilePath => Path.Combine(AppPaths.ConfigDir, "Memories.json");

    public static List<MemoryEntry> Load()
    {
        lock (LockObj)
        {
            if (_cache != null) return _cache.ToList();
            try
            {
                if (File.Exists(FilePath))
                    _cache = JsonSerializer.Deserialize<List<MemoryEntry>>(File.ReadAllText(FilePath)) ?? [];
                else
                    _cache = [];
            }
            catch { _cache = []; }
            return _cache.ToList();
        }
    }

    public static IReadOnlyList<string> GetEnabledTexts() =>
        Load().Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Text)).Select(m => m.Text.Trim()).ToList();

    public static void Save(List<MemoryEntry> entries)
    {
        lock (LockObj)
        {
            _cache = entries?.ToList() ?? [];
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_cache, JsonOpts));
        }
    }

    public static void Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var list = Load();
        list.Add(new MemoryEntry { Text = text.Trim() });
        Save(list);
    }

    public static void Remove(string id)
    {
        var list = Load();
        list.RemoveAll(m => m.Id == id);
        Save(list);
    }
}
