// Lightweight regex-based structural outline extractor for HTML, CSS, JS/TS, C#, Python, and Markdown.
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Tools;

public static class OutlineTool
{
    private static readonly Regex MdHeadingRx = new(@"^\s*(#{1,6})\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex HtmlSectionRx = new(@"^\s*<(header|nav|main|section|article|aside|footer|form|style|script|title|h[1-6])\b([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlIdRx = new(@"id\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CssRuleRx = new(@"^\s*(@media[^{]+|@keyframes\s+[\w-]+|[.#]?[A-Za-z_][\w\-\.\#\s>,:\[\]='""*+~()]*)\s*\{", RegexOptions.Compiled);
    private static readonly Regex JsDeclRx = new(@"^\s*(?:export\s+(?:default\s+)?)?(?:async\s+)?(function\s+\w+|class\s+\w+|const\s+\w+\s*=\s*(?:async\s*)?(?:\([^)]*\)|\w+)\s*=>)", RegexOptions.Compiled);
    private static readonly Regex CsTypeRx = new(@"^\s*(?:public|private|protected|internal|sealed|static|abstract|partial|\s)*(namespace|class|record|struct|interface|enum)\s+([\w.<>,]+)", RegexOptions.Compiled);
    private static readonly Regex CsMethodRx = new(@"^\s*(?:public|private|protected|internal|static|async|virtual|override|\s)+[\w<>\[\]?,.\s]+\s+(\w+)\s*\([^;]*$", RegexOptions.Compiled);
    private static readonly Regex PyDeclRx = new(@"^(\s*)(class|def|async\s+def)\s+([A-Za-z_]\w*)", RegexOptions.Compiled);

    public static string GetFileOutline(string root, string relPath, bool turbo)
    {
        var path = WorkspaceGuard.ResolvePath(root, relPath, false, turbo);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {relPath}");
        var fi = new FileInfo(path);
        if (fi.Length > WorkspaceGuard.MaxReadBytes)
            throw new InvalidOperationException($"File exceeds max outline size ({WorkspaceGuard.MaxReadBytes / 1024} KiB).");

        var ext = Path.GetExtension(path).ToLowerInvariant();
        var lines = File.ReadAllLines(path);
        var items = new List<string>();

        for (var i = 0; i < lines.Length && items.Count < 160; i++)
        {
            var line = lines[i];
            var ln = i + 1;
            switch (ext)
            {
                case ".md" or ".markdown":
                    var mh = MdHeadingRx.Match(line);
                    if (mh.Success) items.Add($"{ln}: {mh.Groups[1].Value} {mh.Groups[2].Value.Trim()}");
                    break;
                case ".html" or ".htm" or ".xml" or ".xaml":
                    var hs = HtmlSectionRx.Match(line);
                    if (hs.Success)
                    {
                        var idm = HtmlIdRx.Match(hs.Groups[2].Value);
                        var idPart = idm.Success ? $"#{idm.Groups[1].Value}" : "";
                        items.Add($"{ln}: <{hs.Groups[1].Value}{idPart}>");
                    }
                    break;
                case ".css" or ".scss":
                    var cr = CssRuleRx.Match(line);
                    if (cr.Success)
                    {
                        var sel = cr.Groups[1].Value.Trim();
                        if (sel.Length > 0 && sel.Length <= 80) items.Add($"{ln}: {sel}");
                    }
                    break;
                case ".js" or ".jsx" or ".ts" or ".tsx" or ".mjs":
                    var js = JsDeclRx.Match(line);
                    if (js.Success) items.Add($"{ln}: {js.Groups[1].Value.Trim()}");
                    break;
                case ".cs":
                    var ct = CsTypeRx.Match(line);
                    if (ct.Success) items.Add($"{ln}: {ct.Groups[1].Value} {ct.Groups[2].Value}");
                    else
                    {
                        var cm = CsMethodRx.Match(line);
                        if (cm.Success && !cm.Groups[1].Value.Equals("if", StringComparison.Ordinal) &&
                            !cm.Groups[1].Value.Equals("for", StringComparison.Ordinal) &&
                            !cm.Groups[1].Value.Equals("while", StringComparison.Ordinal) &&
                            !cm.Groups[1].Value.Equals("switch", StringComparison.Ordinal))
                            items.Add($"{ln}: {cm.Groups[1].Value}()");
                    }
                    break;
                case ".py":
                    var py = PyDeclRx.Match(line);
                    if (py.Success) items.Add($"{ln}: {py.Groups[1].Value}{py.Groups[2].Value} {py.Groups[3].Value}");
                    break;
                default:
                    if (line.TrimStart().StartsWith('#')) items.Add($"{ln}: {line.Trim()}");
                    break;
            }
        }

        if (items.Count == 0) return $"{relPath} ({lines.Length} lines) — no structural outline entries found.";
        return $"{relPath} ({lines.Length} lines):\n" + string.Join("\n", items);
    }
}
