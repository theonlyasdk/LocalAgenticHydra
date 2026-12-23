// Recovers tool calls leaked as XML/JSON text blocks by small local models.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Tools;

public static class ToolCallFallbackParser
{
    private static readonly Regex XmlCallRx = new(
        @"<tool_call>\s*(\{[\s\S]*?\})\s*</tool_call>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsonFenceCallRx = new(
        @"```(?:json|tool_call)\s*\r?\n(\s*\{[\s\S]*?""name""\s*:[\s\S]*?\}\s*)\r?\n```",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> KnownTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_files", "read_file", "create_file", "append_file", "edit_file", "delete_file",
        "move_rename_file", "grep_search", "glob_files", "get_file_outline", "run_command",
        "web_search", "fetch_url", "download_url"
    };

    public static List<ToolCall> ExtractLeakedToolCalls(string text, out string cleanedText)
    {
        cleanedText = text ?? "";
        if (string.IsNullOrWhiteSpace(text)) return [];

        var calls = new List<ToolCall>();
        var toStrip = new List<(int Start, int Len)>();

        void Scan(Regex rx)
        {
            foreach (Match m in rx.Matches(text))
            {
                if (!TryParseCall(m.Groups[1].Value, out var tc)) continue;
                calls.Add(tc);
                toStrip.Add((m.Index, m.Length));
            }
        }

        if (text.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase)) Scan(XmlCallRx);
        if (calls.Count == 0 && text.Contains("\"name\"", StringComparison.Ordinal)) Scan(JsonFenceCallRx);

        if (toStrip.Count > 0)
        {
            var cur = text;
            foreach (var (s, l) in toStrip.OrderByDescending(x => x.Start))
                cur = cur.Remove(s, l);
            cleanedText = cur.Trim();
        }
        return calls;
    }

    private static bool TryParseCall(string rawJson, out ToolCall tc)
    {
        tc = null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("name", out var nEl) || nEl.ValueKind != JsonValueKind.String) return false;
            var name = nEl.GetString() ?? "";
            if (!KnownTools.Contains(name)) return false;

            string argsJson = "{}";
            if (root.TryGetProperty("arguments", out var aEl))
                argsJson = aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "{}" : aEl.GetRawText();
            else if (root.TryGetProperty("parameters", out var pEl))
                argsJson = pEl.ValueKind == JsonValueKind.String ? pEl.GetString() ?? "{}" : pEl.GetRawText();

            tc = new ToolCall { Id = $"fb_{Guid.NewGuid():N}", Name = name, Arguments = argsJson };
            return true;
        }
        catch { return false; }
    }
}
