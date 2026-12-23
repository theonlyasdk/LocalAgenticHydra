// Tool-call request/result types and OpenAI-compatible function schema definitions.
namespace LocalAgenticHydra.Tools;

public sealed class ToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed record ToolResult(string CallId, string Name, string Content, bool Ok, string CheckpointId = null, string Diff = null);

public sealed record ToolProgressSnapshot(double Progress, string Detail, bool? DoneOk, string Arg);

public sealed record ThoughtProgressSnapshot(double Seconds, string Text, bool Done);

public sealed record ToolPreviewSnapshot(string Text, int TotalChars, int LineCount, bool Done);

public static class ToolPreviewHub
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ToolPreviewSnapshot> Latest = new(StringComparer.Ordinal);

    public static event Action<string, ToolPreviewSnapshot> Updated;

    public static bool TryGetLatest(string callId, out ToolPreviewSnapshot snap)
    {
        if (string.IsNullOrEmpty(callId)) { snap = null; return false; }
        return Latest.TryGetValue(callId, out snap);
    }

    public static void Clear() => Latest.Clear();

    public static void Report(string callId, string text, int totalChars, int lineCount, bool done)
    {
        if (string.IsNullOrEmpty(callId)) return;
        var snap = new ToolPreviewSnapshot(text ?? "", totalChars, lineCount, done);
        Latest[callId] = snap;
        var evt = Updated;
        if (evt == null) return;
        foreach (var d in evt.GetInvocationList())
        {
            try { ((Action<string, ToolPreviewSnapshot>)d)(callId, snap); }
            catch { }
        }
    }
}

public static class ToolProgressHub
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ToolProgressSnapshot> Latest = new(StringComparer.Ordinal);

    public static event Action<string, double, string, bool?, string> Updated;

    public static bool TryGetLatest(string callId, out ToolProgressSnapshot snap)
    {
        if (string.IsNullOrEmpty(callId)) { snap = null; return false; }
        return Latest.TryGetValue(callId, out snap);
    }

    public static void Clear() => Latest.Clear();

    public static void Report(string callId, double progress, string detail, string arg = null)
    {
        if (!string.IsNullOrEmpty(callId))
        {
            Latest.AddOrUpdate(callId,
                _ => new ToolProgressSnapshot(progress, detail, null, arg),
                (_, prev) => new ToolProgressSnapshot(
                    progress >= 0 ? progress : prev.Progress,
                    !string.IsNullOrWhiteSpace(detail) ? detail : prev.Detail,
                    prev.DoneOk,
                    !string.IsNullOrWhiteSpace(arg) ? arg : prev.Arg));
        }
        InvokeSafe(Updated, callId, progress, detail, null, arg);
    }

    public static void Complete(string callId, bool ok, string detail, string arg = null)
    {
        if (!string.IsNullOrEmpty(callId))
        {
            Latest.AddOrUpdate(callId,
                _ => new ToolProgressSnapshot(1.0, detail, ok, arg),
                (_, prev) => new ToolProgressSnapshot(
                    1.0,
                    !string.IsNullOrWhiteSpace(detail) ? detail : prev.Detail,
                    ok,
                    !string.IsNullOrWhiteSpace(arg) ? arg : prev.Arg));
        }
        InvokeSafe(Updated, callId, 1.0, detail, ok, arg);
    }

    private static void InvokeSafe(Action<string, double, string, bool?, string> evt, string callId, double progress, string detail, bool? doneOk, string arg)
    {
        if (evt == null) return;
        foreach (var d in evt.GetInvocationList())
        {
            try { ((Action<string, double, string, bool?, string>)d)(callId, progress, detail, doneOk, arg); }
            catch { }
        }
    }
}

public static class ThoughtProgressHub
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ThoughtProgressSnapshot> Latest = new(StringComparer.Ordinal);

    public static event Action<string, double, string, bool> Updated;

    public static bool TryGetLatest(string id, out ThoughtProgressSnapshot snap)
    {
        if (string.IsNullOrEmpty(id)) { snap = null; return false; }
        return Latest.TryGetValue(id, out snap);
    }

    public static void Clear() => Latest.Clear();

    public static void Report(string id, double seconds, string text, bool done)
    {
        if (!string.IsNullOrEmpty(id))
            Latest[id] = new ThoughtProgressSnapshot(seconds, text ?? "", done);
        var evt = Updated;
        if (evt == null) return;
        foreach (var d in evt.GetInvocationList())
        {
            try { ((Action<string, double, string, bool>)d)(id, seconds, text, done); }
            catch { }
        }
    }
}

public static class ToolSchemas
{
    public static List<Dictionary<string, object>> BuildAll(string profile = "Full", bool allowShell = false)
    {
        var list = new List<Dictionary<string, object>>
        {
            Fn("list_files", "List files and directories inside the workspace (skips .git, node_modules, bin, obj).", new()
            {
                ["path"] = Str("Relative folder path inside the workspace. Omit or pass '.' for root.")
            }),
            Fn("read_file", "Read a UTF-8 text file inside the workspace. Output includes 'N: ' line-number prefixes for display only (max 400 lines per call).", new()
            {
                ["path"] = Str("Relative file path inside the workspace."),
                ["start_line"] = Int("Optional 1-indexed start line."),
                ["end_line"] = Int("Optional 1-indexed end line (inclusive).")
            }, "path"),
            Fn("create_file", "Create a new text file inside the workspace. For large files, write the first part here and extend with append_file.", new()
            {
                ["path"] = Str("Relative file path inside the workspace."),
                ["content"] = Str("Text content to write.")
            }, "path", "content"),
            Fn("append_file", "Append text to the end of an existing workspace file (creates it if missing). Use to write large files in small chunks.", new()
            {
                ["path"] = Str("Relative file path inside the workspace."),
                ["content"] = Str("Text chunk to append verbatim.")
            }, "path", "content"),
            Fn("edit_file", "Edit an existing workspace file by matching target text OR by replacing a 1-indexed line range (start_line..end_line). Do NOT include read_file 'N: ' prefixes.", new()
            {
                ["path"] = Str("Relative file path inside the workspace."),
                ["target"] = Str("Existing text to replace (optional if start_line is provided)."),
                ["replacement"] = Str("Replacement text."),
                ["start_line"] = Int("Optional 1-indexed start line (replaces range directly if target omitted, or narrows search)."),
                ["end_line"] = Int("Optional 1-indexed inclusive end line."),
                ["replace_all"] = Bool("Optional. Set true to replace every occurrence of target.")
            }, "path", "replacement")
        };

        var isBasic = string.Equals(profile, "Basic", StringComparison.OrdinalIgnoreCase);
        var isCoding = string.Equals(profile, "Coding", StringComparison.OrdinalIgnoreCase);

        if (!isBasic)
        {
            list.Add(Fn("delete_file", "Delete a file inside the workspace.", new()
            {
                ["path"] = Str("Relative file path inside the workspace.")
            }, "path"));
            list.Add(Fn("move_rename_file", "Move or rename a file or directory inside the workspace.", new()
            {
                ["source"] = Str("Current relative path."),
                ["destination"] = Str("New relative path.")
            }, "source", "destination"));
            list.Add(Fn("grep_search", "Search text or regex across workspace files and return path:line: snippet.", new()
            {
                ["query"] = Str("Literal text or regex pattern."),
                ["path"] = Str("Optional relative directory to search."),
                ["glob"] = Str("Optional filename glob filter (e.g. '*.html')."),
                ["regex"] = Bool("Set true for regular expression search."),
                ["case_sensitive"] = Bool("Set true for case-sensitive search.")
            }, "query"));
            list.Add(Fn("glob_files", "Find workspace files matching a wildcard glob (e.g. '*.css', '**/*.html').", new()
            {
                ["pattern"] = Str("Wildcard glob pattern."),
                ["path"] = Str("Optional relative directory.")
            }, "pattern"));
            list.Add(Fn("get_file_outline", "List structural symbols, tags, rules, or headings with line numbers in a workspace file.", new()
            {
                ["path"] = Str("Relative file path inside the workspace.")
            }, "path"));
        }

        if (!isCoding)
        {
            list.Add(Fn("web_search", "Search the web using DuckDuckGo and return top results with URLs and snippets.", new()
            {
                ["query"] = Str("Search query.")
            }, "query"));
            list.Add(Fn("fetch_url", "Fetch plain text content from a public http or https URL.", new()
            {
                ["url"] = Str("Public http:// or https:// URL to fetch.")
            }, "url"));
            if (!isBasic)
            {
                list.Add(Fn("download_url", "Download a file from a public http or https URL to the workspace (or any path in Turbo mode).", new()
                {
                    ["url"] = Str("Public http:// or https:// file URL to download."),
                    ["path"] = Str("Optional destination file path (relative to workspace, or full path in Turbo mode).")
                }, "url"));
            }
        }

        if (allowShell)
        {
            list.Add(Fn("run_command", "Run a PowerShell command inside the workspace root (user confirmation required).", new()
            {
                ["command"] = Str("PowerShell command to execute."),
                ["timeout_seconds"] = Int("Optional timeout in seconds (default 20, max 120).")
            }, "command"));
        }

        return list;
    }

    private static Dictionary<string, object> Fn(string name, string desc, Dictionary<string, object> props, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new Dictionary<string, object>
        {
            ["name"] = name,
            ["description"] = desc,
            ["parameters"] = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = required
            }
        }
    };

    private static Dictionary<string, object> Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static Dictionary<string, object> Int(string desc) => new() { ["type"] = "integer", ["description"] = desc };
    private static Dictionary<string, object> Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
}
