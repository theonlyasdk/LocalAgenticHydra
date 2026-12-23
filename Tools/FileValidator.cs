// Lightweight post-write syntax checks (JSON, HTML tags, JS/CSS braces) so local models self-correct.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Tools;

public static class FileValidator
{
    private static readonly Regex HtmlOpenCloseRx = new(@"<(/?)(script|style|div|span|main|section|article|aside|header|footer|nav|table|ul|ol|form|button|select|textarea)\b[^>]*?(/?)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlCommentRx = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    private static readonly Regex ScriptStyleBodyRx = new(@"<(script|style)\b[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Validate(string path, string content)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(content)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".json" => ValidateJson(content),
            ".html" or ".htm" => ValidateHtml(content),
            ".css" or ".js" or ".mjs" or ".ts" or ".cs" => ValidateBraces(content, ext),
            _ => null
        };
    }

    private static string ValidateJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return null;
        }
        catch (JsonException ex)
        {
            return $"Warning: invalid JSON ({ex.Message})";
        }
    }

    private static string ValidateHtml(string text)
    {
        var cleaned = HtmlCommentRx.Replace(text, "");
        cleaned = ScriptStyleBodyRx.Replace(cleaned, m => $"<{m.Groups[1].Value}></{m.Groups[1].Value}>");
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in HtmlOpenCloseRx.Matches(cleaned))
        {
            if (m.Groups[3].Value == "/") continue;
            var tag = m.Groups[2].Value.ToLowerInvariant();
            var isClose = m.Groups[1].Value == "/";
            counts[tag] = counts.GetValueOrDefault(tag) + (isClose ? -1 : 1);
        }
        var issues = counts.Where(kv => kv.Value != 0).Select(kv =>
            kv.Value > 0 ? $"{kv.Value} unclosed <{kv.Key}>" : $"{-kv.Value} extra </{kv.Key}>").ToList();
        return issues.Count == 0 ? null : $"Warning: HTML tag mismatch ({string.Join(", ", issues.Take(4))})";
    }

    private static string ValidateBraces(string text, string ext)
    {
        var curly = 0;
        var inStr = '\0';
        var inLineComment = false;
        var inBlockComment = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (inLineComment) { if (c == '\n') inLineComment = false; continue; }
            if (inBlockComment) { if (c == '*' && next == '/') { inBlockComment = false; i++; } continue; }
            if (inStr != '\0')
            {
                if (c == '\\' && i + 1 < text.Length) { i++; continue; }
                if (c == inStr) inStr = '\0';
                continue;
            }
            if (ext != ".css" && c == '/' && next == '/') { inLineComment = true; i++; continue; }
            if (c == '/' && next == '*') { inBlockComment = true; i++; continue; }
            if (c is '"' or '\'' or '`') { inStr = c; continue; }
            if (c == '{') curly++;
            else if (c == '}') curly--;
        }
        if (curly == 0) return null;
        return curly > 0
            ? $"Warning: {curly} unclosed '{{' brace(s) detected."
            : $"Warning: {-curly} extra '}}' brace(s) detected.";
    }
}
