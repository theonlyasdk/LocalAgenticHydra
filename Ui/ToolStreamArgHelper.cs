// Extracts partial arguments/content from streamed tool JSON and formats tool card summaries.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Tools;

namespace LocalAgenticHydra.Ui.Chat;

internal static class ToolStreamArgHelper
{
    private static readonly Regex PartialArgRx = new(
        @"""(?:path|file_path|file|filename|source|url|query|pattern|command)""\s*:\s*""((?:\\.|[^""\\])+)",
        RegexOptions.Compiled);

    private static readonly Regex CompletedPathArgRx = new(
        @"""(?:path|file_path|file|filename)""\s*:\s*""((?:\\.|[^""\\])+)""",
        RegexOptions.Compiled);

    private static readonly Regex ContentFieldRx = new(@"""(?:content|text)""\s*:\s*""", RegexOptions.Compiled);
    private static readonly Regex ReplacementFieldRx = new(@"""(?:replacement|new_text|new_string|replace)""\s*:\s*""", RegexOptions.Compiled);

    public static bool TryExtractCompletedPathArg(string raw, out string path)
    {
        path = null;
        if (string.IsNullOrEmpty(raw)) return false;
        var m = CompletedPathArgRx.Match(raw);
        if (!m.Success) return false;
        try { path = JsonSerializer.Deserialize<string>($"\"{m.Groups[1].Value}\""); }
        catch { path = m.Groups[1].Value; }
        return !string.IsNullOrWhiteSpace(path);
    }

    public static string ExtractPartialArg(string raw)
    {
        var m = PartialArgRx.Match(raw ?? "");
        if (!m.Success) return "";
        var v = m.Groups[1].Value;
        try { v = JsonSerializer.Deserialize<string>($"\"{v}\"") ?? v; }
        catch { v = v.Replace(@"\\", @"\").Replace(@"\""", "\""); }
        return v.Length > 64 ? v[..61] + "..." : v;
    }

    public static string ApplyFinalToolPayloads(string md, ConcurrentDictionary<string, string> payloads)
    {
        if (string.IsNullOrEmpty(md) || payloads == null || payloads.IsEmpty) return md;
        return Regex.Replace(md, @"```(?:tool|thought)\r?\n(\{[^\r\n]*\})\r?\n```", m =>
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Groups[1].Value);
                if (doc.RootElement.TryGetProperty("id", out var idEl) &&
                    idEl.GetString() is { Length: > 0 } id &&
                    payloads.TryGetValue(id, out var finalJson))
                {
                    var fence = m.Value.StartsWith("```thought", StringComparison.Ordinal) ? "thought" : "tool";
                    return $"```{fence}\n{finalJson}\n```";
                }
            }
            catch { }
            return m.Value;
        });
    }

    public static bool IsValidJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    public static string ExtractPartialContent(string raw, string key = "content")
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var rx = key == "replacement" ? ReplacementFieldRx : ContentFieldRx;
        var m = rx.Match(raw);
        if (!m.Success) return "";
        var start = m.Index + m.Length;
        var sb = new StringBuilder(Math.Min(raw.Length - start, 4096));
        for (var i = start; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '"') break;
            if (ch != '\\') { sb.Append(ch); continue; }
            if (i + 1 >= raw.Length) break; // Incomplete escape at end of streamed chunk.
            var esc = raw[++i];
            switch (esc)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (i + 4 >= raw.Length) return sb.ToString();
                    var hex = raw.Substring(i + 1, 4);
                    if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                    {
                        sb.Append((char)code);
                        i += 4;
                    }
                    else sb.Append("\\u").Append(hex);
                    break;
                default: sb.Append(esc); break;
            }
        }
        return sb.ToString();
    }

    public static int CountLines(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var n = 1;
        foreach (var ch in s) if (ch == '\n') n++;
        return n;
    }

    public static string TrimTail(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        var cut = s.Length - max;
        var nl = s.IndexOf('\n', cut);
        if (nl >= 0 && nl < s.Length - 1) cut = nl + 1;
        return "... (earlier content hidden)\n" + s[cut..];
    }

    public static string FormatBytes(int chars) =>
        chars >= 1024 ? $"{chars / 1024.0:0.0} KB" : $"{chars} B";

    public static string EnsureValidJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? raw : "{}";
        }
        catch { return "{}"; }
    }

    public static string SummarizeToolArg(ToolCall tc)
    {
        if (string.IsNullOrWhiteSpace(tc.Arguments)) return "";
        try
        {
            using var doc = JsonDocument.Parse(tc.Arguments);
            var r = doc.RootElement;
            foreach (var key in new[] { "query", "url", "path", "file_path", "file", "filename", "source", "pattern", "command" })
            {
                if (r.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
                    return s.Length > 80 ? s[..77] + "..." : s;
            }
        }
        catch { /* Fall back to partial extraction for truncated JSON arguments. */ }
        return ExtractPartialArg(tc.Arguments);
    }

    public static string SummarizeToolResult(ToolResult res)
    {
        if (string.IsNullOrWhiteSpace(res.Content)) return res.Ok ? "Done" : "Failed";
        if (res.Name == "web_search" && res.Ok)
        {
            if (res.Content.StartsWith("No search results", StringComparison.OrdinalIgnoreCase)) return "No results";
            var n = res.Content.Split('\n').Count(l => l.Length > 2 && char.IsDigit(l[0]) && l[1] == '.');
            return n == 1 ? "1 result" : $"{n} results";
        }
        if (res.Name == "list_files" && res.Ok)
        {
            var lines = res.Content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 1)
            {
                var shown = string.Join(", ", lines.Take(3));
                var extra = lines.Length > 3 ? $" (+{lines.Length - 3} more)" : "";
                var summary = $"{shown}{extra} ({lines.Length} items)";
                return summary.Length > 90 ? summary[..87] + "..." : summary;
            }
        }
        var first = res.Content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first.Length > 90 ? first[..87] + "..." : first;
    }
}
