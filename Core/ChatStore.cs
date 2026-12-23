// Persistent storage and Markdown/JSON export for chat conversations.
using System.Text;
using System.Text.Json;

namespace LocalAgenticHydra.Core;

public static class ChatStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };
    private static readonly object SaveGate = new();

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
        var json = JsonSerializer.Serialize(chats, WriteOpts);
        lock (SaveGate)
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            WriteAtomic(file, json, File.Exists(file));
        }
    }

    public static Task SaveAsync(IReadOnlyCollection<Conversation> chats, string path = null)
    {
        var file = path ?? AppPaths.ChatsPath;
        var json = JsonSerializer.Serialize(chats, WriteOpts);
        return Task.Run(() =>
        {
            lock (SaveGate)
            {
                var dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                WriteAtomic(file, json, File.Exists(file));
            }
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

    public static string ToHtmlExport(Conversation chat)
    {
        static string Esc(string s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<title>").Append(Esc(chat.Title)).AppendLine("</title>");
        sb.AppendLine("<style>body{background:#141920;color:#ecf2fa;font-family:'Segoe UI',system-ui,sans-serif;max-width:860px;margin:0 auto;padding:28px 20px;line-height:1.55}" +
            "h1{font-size:22px;margin:0 0 20px;border-bottom:1px solid #2e3b4b;padding-bottom:12px}" +
            ".msg{margin:0 0 18px;padding:14px 16px;border-radius:12px;background:#202a36}" +
            ".msg.user{background:#25405c;margin-left:60px}" +
            ".meta{font-size:11.5px;color:#9fb2c9;margin-bottom:8px}" +
            "pre{background:#10151c;border:1px solid #2a3747;border-radius:6px;padding:10px;overflow-x:auto;font-family:Consolas,monospace;font-size:12.5px;white-space:pre-wrap}" +
            "details{border-left:2px solid #2e4257;padding-left:10px;margin:8px 0;color:#9fb2c9}summary{cursor:pointer;font-size:12px}</style></head><body>");
        sb.Append("<h1>").Append(Esc(chat.Title)).AppendLine("</h1>");
        foreach (var turn in chat.Messages)
        {
            var isUser = turn.Role == "user";
            var who = isUser ? "You" : !string.IsNullOrEmpty(turn.ModelShortName) ? turn.ModelShortName : "Assistant";
            var stamp = DateTimeOffset.TryParse(turn.CreatedAt, out var dt) ? " &middot; " + Esc(dt.ToLocalTime().ToString("g")) : "";
            var speed = !isUser && turn.TokensPerSecond > 0 ? $" &middot; {turn.TokensPerSecond:0.0} tok/s" : "";
            sb.Append($"<div class=\"msg {(isUser ? "user" : "assistant")}\"><div class=\"meta\"><strong>{Esc(who)}</strong>{stamp}{speed}</div>");
            if (!string.IsNullOrWhiteSpace(turn.Reasoning))
                sb.Append($"<details><summary>Thought for {turn.ThoughtSeconds:0.0}s</summary><pre>{Esc(turn.Reasoning)}</pre></details>");
            sb.Append($"<pre>{Esc(turn.Content)}</pre></div>");
        }
        sb.AppendLine("</body></html>");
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
