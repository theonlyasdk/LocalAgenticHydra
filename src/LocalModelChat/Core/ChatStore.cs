// Persistent storage and Markdown/JSON export for chat conversations.
using System.Text;
using System.Text.Json;

namespace LocalModelChat.Core;

public static class ChatStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    public static (List<Conversation> Chats, bool CanSave, string Error) Load(string path = null)
    {
        var file = path ?? AppPaths.ChatsPath;
        if (!File.Exists(file)) return (new List<Conversation>(), true, "");
        try
        {
            var raw = File.ReadAllText(file);
            var items = JsonSerializer.Deserialize<List<Conversation>>(raw, ReadOpts) ?? new List<Conversation>();
            return (items.Where(c => !string.IsNullOrEmpty(c.Title) && c.Messages != null).ToList(), true, "");
        }
        catch (Exception ex)
        {
            return (new List<Conversation>(), false, $"Could not open saved chats. {ex.Message}");
        }
    }

    public static void Save(IReadOnlyCollection<Conversation> chats, string path = null)
    {
        var file = path ?? AppPaths.ChatsPath;
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(chats, WriteOpts);
        WriteAtomic(file, json, File.Exists(file));
    }

    public static Task SaveAsync(IReadOnlyCollection<Conversation> chats, string path = null)
    {
        var file = path ?? AppPaths.ChatsPath;
        var json = JsonSerializer.Serialize(chats, WriteOpts);
        return Task.Run(() =>
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            WriteAtomic(file, json, File.Exists(file));
        });
    }

    public static string ToExport(Conversation chat, bool asJson)
    {
        if (asJson) return JsonSerializer.Serialize(chat, WriteOpts);
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(chat.Title);
        foreach (var turn in chat.Messages)
        {
            var who = turn.Role == "user" ? "You"
                : !string.IsNullOrEmpty(turn.ModelShortName) ? turn.ModelShortName : "Assistant";
            sb.Append("\n## ").Append(who);
            if (DateTimeOffset.TryParse(turn.CreatedAt, out var dt))
                sb.Append(" - ").Append(dt.ToLocalTime().ToString("g"));
            sb.Append("\n\n").AppendLine(turn.Content);
        }
        return sb.ToString();
    }

    public static void WriteAtomic(string path, string content, bool replace)
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, $".localModelChat-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (replace && File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
