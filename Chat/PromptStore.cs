// Load, save, and provide default entries for the chat prompt library.
using System.Text;
using System.Text.Json;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Chat;

public static class PromptStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    public static List<PromptItem> Defaults() =>
    [
        new() { Title = "Explain clearly", Text = "Explain this step-by-step in clear, simple terms with a concrete example:" },
        new() { Title = "Review & find bugs", Text = "Review the following code for bugs, edge cases, and performance issues:" },
        new() { Title = "Refactor cleanly", Text = "Refactor this to be cleaner, more modular, and easier to maintain:" },
        new() { Title = "Write unit tests", Text = "Write thorough unit tests covering normal cases and edge cases for:" },
        new() { Title = "Summarize concisely", Text = "Summarize the key points concisely in bullet points:" }
    ];

    public static List<PromptItem> Load(string path = null)
    {
        var file = path ?? AppPaths.PromptsPath;
        if (File.Exists(file))
        {
            try
            {
                var items = JsonSerializer.Deserialize<List<PromptItem>>(File.ReadAllText(file), ReadOpts);
                var valid = items?.Where(p => !string.IsNullOrEmpty(p.Title) && !string.IsNullOrEmpty(p.Text)).ToList();
                if (valid is { Count: > 0 }) return valid;
            }
            catch (Exception ex)
            {
                AppPaths.Log($"Could not read prompt library: {ex.Message}", "Warning");
            }
        }
        return Defaults();
    }

    public static void Save(IEnumerable<PromptItem> items, string path = null)
    {
        var file = path ?? AppPaths.PromptsPath;
        try
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(file, JsonSerializer.Serialize(items, WriteOpts), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            AppPaths.Log($"Could not save prompt library: {ex.Message}", "Warning");
        }
    }
}
