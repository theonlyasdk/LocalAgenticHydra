// Guarded tool executor for sandboxed workspace file operations and web search/fetch.
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalModelChat.Tools;

public static class ChatTools
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 3 })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private static readonly Regex ScriptStyleRx = new(@"<(script|style)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex DdgResultRx = new(
        @"<a[^>]*class=""result__a""[^>]*href=""([^""]+)""[^>]*>([\s\S]*?)</a>(?:[\s\S]*?<a[^>]*class=""result__snippet""[^>]*>([\s\S]*?)</a>)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WsRx = new(@"\s+", RegexOptions.Compiled);

    static ChatTools()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalModelChat/1.2 (+https://github.com/theonlyasdk/LocalModelChat)");
    }

    public static async Task<ToolResult> ExecuteAsync(
        ToolCall call,
        string workspaceRoot,
        Func<string, string, bool> confirm,
        CancellationToken ct)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(call.Arguments)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(call.Arguments);
            var args = doc.RootElement;

            var output = call.Name switch
            {
                "list_files" => ListFiles(workspaceRoot, Str(args, "path")),
                "read_file" => ReadFile(workspaceRoot, Str(args, "path"), OptInt(args, "start_line"), OptInt(args, "end_line")),
                "create_file" => CreateFile(workspaceRoot, Str(args, "path"), Str(args, "content"), confirm),
                "edit_file" => EditFile(workspaceRoot, Str(args, "path"), Str(args, "target"), Str(args, "replacement"), confirm),
                "delete_file" => DeleteFile(workspaceRoot, Str(args, "path"), confirm),
                "web_search" => await WebSearchAsync(Str(args, "query"), ct).ConfigureAwait(false),
                "fetch_url" => await FetchUrlAsync(Str(args, "url"), confirm, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown tool '{call.Name}'.")
            };
            return new ToolResult(call.Id, call.Name, output, true);
        }
        catch (Exception ex)
        {
            return new ToolResult(call.Id, call.Name, $"Error: {ex.Message}", false);
        }
    }

    private static string ListFiles(string root, string relPath)
    {
        Directory.CreateDirectory(root);
        var dir = WorkspaceGuard.ResolvePath(root, relPath);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Directory not found: {relPath}");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var items = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(fullRoot, entry).Replace('\\', '/');
            if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || rel == ".git") continue;
            var isDir = Directory.Exists(entry);
            items.Add(isDir ? $"{rel}/" : rel);
            if (items.Count >= WorkspaceGuard.MaxListEntries)
            {
                items.Add("... (truncated)");
                break;
            }
        }
        return items.Count == 0 ? "(workspace is empty)" : string.Join("\n", items);
    }

    private static string ReadFile(string root, string relPath, int? startLine, int? endLine)
    {
        var path = WorkspaceGuard.ResolvePath(root, relPath);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {relPath}");
        var fi = new FileInfo(path);
        if (fi.Length > WorkspaceGuard.MaxReadBytes)
            throw new InvalidOperationException($"File exceeds max read size ({WorkspaceGuard.MaxReadBytes / 1024} KiB).");

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var start = Math.Clamp(startLine ?? 1, 1, Math.Max(1, lines.Length));
        var end = Math.Clamp(endLine ?? Math.Min(lines.Length, start + WorkspaceGuard.MaxReadLines - 1), start, Math.Max(1, lines.Length));
        if (end - start + 1 > WorkspaceGuard.MaxReadLines)
            end = start + WorkspaceGuard.MaxReadLines - 1;

        var sb = new StringBuilder();
        for (var i = start; i <= end && i <= lines.Length; i++)
            sb.AppendLine($"{i}: {lines[i - 1]}");
        if (end < lines.Length) sb.AppendLine($"... ({lines.Length - end} more lines)");
        return sb.Length == 0 ? "(empty file)" : sb.ToString().TrimEnd();
    }

    private static string CreateFile(string root, string relPath, string content, Func<string, string, bool> confirm)
    {
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true);
        if (string.IsNullOrWhiteSpace(relPath)) throw new ArgumentException("File path is required.");
        if (File.Exists(path))
            throw new InvalidOperationException($"File already exists: {relPath}. Use edit_file to modify it.");
        var bytes = Encoding.UTF8.GetByteCount(content ?? "");
        if (bytes > WorkspaceGuard.MaxWriteBytes)
            throw new InvalidOperationException($"Content exceeds max write size ({WorkspaceGuard.MaxWriteBytes / 1024} KiB).");
        if (confirm != null && !confirm("Allow file creation?", $"Create '{relPath}' ({bytes:N0} bytes) in the workspace?"))
            return "Cancelled by user.";

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(path, content ?? "", new UTF8Encoding(false));
        return $"Created {relPath} ({bytes:N0} bytes).";
    }

    private static string EditFile(string root, string relPath, string target, string replacement, Func<string, string, bool> confirm)
    {
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {relPath}");
        if (string.IsNullOrEmpty(target)) throw new ArgumentException("Target text must not be empty.");
        var fi = new FileInfo(path);
        if (fi.Length > WorkspaceGuard.MaxReadBytes)
            throw new InvalidOperationException($"File exceeds max edit size ({WorkspaceGuard.MaxReadBytes / 1024} KiB).");

        var text = File.ReadAllText(path, Encoding.UTF8);
        var idx = text.IndexOf(target, StringComparison.Ordinal);
        if (idx < 0) throw new InvalidOperationException("Target text was not found in the file.");
        var next = text[..idx] + (replacement ?? "") + text[(idx + target.Length)..];
        var bytes = Encoding.UTF8.GetByteCount(next);
        if (bytes > WorkspaceGuard.MaxWriteBytes)
            throw new InvalidOperationException($"Edited file exceeds max size ({WorkspaceGuard.MaxWriteBytes / 1024} KiB).");
        if (confirm != null && !confirm("Allow file edit?", $"Modify '{relPath}' in the workspace?"))
            return "Cancelled by user.";

        File.WriteAllText(path, next, new UTF8Encoding(false));
        return $"Edited {relPath} (replaced {target.Length} chars with {(replacement ?? "").Length} chars).";
    }

    private static string DeleteFile(string root, string relPath, Func<string, string, bool> confirm)
    {
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {relPath}");
        if (confirm != null && !confirm("Allow file deletion?", $"Permanently delete '{relPath}' from the workspace?"))
            return "Cancelled by user.";
        File.Delete(path);
        return $"Deleted {relPath}.";
    }

    private static async Task<string> WebSearchAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Query is required.");
        var q = query.Trim();
        var wantsNews = Regex.IsMatch(q, @"\b(news|latest|today|recent|headline|breaking|current)\b", RegexOptions.IgnoreCase);
        var results = new List<string>();

        if (wantsNews)
            await AppendGoogleNewsAsync(q, results, 5, ct).ConfigureAwait(false);

        if (results.Count < 3)
            await AppendWikipediaAsync(q, results, 5 - results.Count, ct).ConfigureAwait(false);

        if (results.Count == 0 && !wantsNews)
            await AppendGoogleNewsAsync(q, results, 5, ct).ConfigureAwait(false);

        return results.Count == 0
            ? "No search results found."
            : string.Join("\n", results.Select((r, i) => $"{i + 1}. {r}"));
    }

    private static async Task AppendGoogleNewsAsync(string query, List<string> results, int max, CancellationToken ct)
    {
        try
        {
            var url = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query)}&hl=en-US&gl=US&ceid=US:en";
            using var res = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return;
            var xml = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var doc = new System.Xml.XmlDocument();
            doc.LoadXml(xml);
            var items = doc.SelectNodes("//item");
            if (items == null) return;
            foreach (System.Xml.XmlNode item in items)
            {
                if (results.Count >= max) break;
                var title = CleanHtml(item.SelectSingleNode("title")?.InnerText);
                var link = item.SelectSingleNode("link")?.InnerText?.Trim() ?? "";
                var pub = item.SelectSingleNode("pubDate")?.InnerText?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                var entry = $"{title}\n   URL: {link}";
                if (!string.IsNullOrWhiteSpace(pub)) entry += $"\n   Published: {pub}";
                results.Add(entry);
            }
        }
        catch { /* Fall through to other sources. */ }
    }

    private static async Task AppendWikipediaAsync(string query, List<string> results, int max, CancellationToken ct)
    {
        try
        {
            var url = $"https://en.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit={Math.Max(1, max)}&srsearch={Uri.EscapeDataString(query)}";
            using var res = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("query", out var qObj) ||
                !qObj.TryGetProperty("search", out var arr)) return;
            foreach (var el in arr.EnumerateArray())
            {
                if (results.Count >= 5) break;
                var title = el.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                var snippet = CleanHtml(el.TryGetProperty("snippet", out var s) ? s.GetString() : "");
                if (string.IsNullOrWhiteSpace(title)) continue;
                var link = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";
                var entry = $"{title}\n   URL: {link}";
                if (!string.IsNullOrWhiteSpace(snippet)) entry += $"\n   {snippet}";
                results.Add(entry);
            }
        }
        catch { /* Fall through gracefully. */ }
    }

    private static async Task<string> FetchUrlAsync(string rawUrl, Func<string, string, bool> confirm, CancellationToken ct)
    {
        var uri = WorkspaceGuard.ValidatePublicUrl(rawUrl);
        var addrs = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
        if (addrs.Any(WorkspaceGuard.IsPrivateOrReserved))
            throw new UnauthorizedAccessException("URL resolves to a private or reserved IP address.");
        if (confirm != null && !confirm("Allow web fetch?", $"Fetch content from:\n{uri}"))
            return "Cancelled by user.";

        using var res = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var isHtml = res.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;
        var text = isHtml ? CleanHtml(ScriptStyleRx.Replace(body, " ")) : body.Trim();
        if (text.Length > WorkspaceGuard.MaxWebChars)
            text = text[..WorkspaceGuard.MaxWebChars] + "\n... (truncated)";
        return string.IsNullOrWhiteSpace(text) ? "(empty response)" : text;
    }

    private static string CleanHtml(string html) =>
        WsRx.Replace(WebUtility.HtmlDecode(TagRx.Replace(html ?? "", " ")), " ").Trim();

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    private static int? OptInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : null;
}
