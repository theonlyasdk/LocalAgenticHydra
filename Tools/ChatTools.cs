// Guarded tool executor for sandboxed workspace file operations and web search/fetch.
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Tools;

public static class ChatTools
{
    private const int MaxRedirects = 5;
    private const int MaxWebFetchBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj"
    };

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        CookieContainer = new CookieContainer(),
        UseCookies = true
    })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private static readonly Regex ScriptStyleRx = new(@"<(script|style|noscript|svg)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MetaDescRx = new(
        @"<meta[^>]+(?:name|property)=[""'](?:description|og:description|twitter:description)[""'][^>]+content=[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DdgResultRx = new(
        @"<a[^>]*class=""result__a""[^>]*href=""([^""]+)""[^>]*>([\s\S]*?)</a>(?:[\s\S]*?<a[^>]*class=""result__snippet""[^>]*>([\s\S]*?)</a>)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WsRx = new(@"\s+", RegexOptions.Compiled);

    static ChatTools()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
        Http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
    }

    public static async Task<ToolResult> ExecuteAsync(
        ToolCall call,
        string workspaceRoot,
        Func<string, string, bool> confirm,
        CancellationToken ct,
        string permissionMode = "Ask",
        Action<double, string> onProgress = null,
        bool allowJsonRepair = true,
        string turnId = null,
        bool allowShell = false,
        int shellTimeoutSeconds = 20)
    {
        try
        {
            var mode = permissionMode ?? "Ask";
            var isReadOnly = string.Equals(mode, "ReadOnly", StringComparison.OrdinalIgnoreCase);
            var isTurbo = string.Equals(mode, "Turbo", StringComparison.OrdinalIgnoreCase);
            var autoFiles = isTurbo || string.Equals(mode, "WorkspaceAuto", StringComparison.OrdinalIgnoreCase);
            var autoWeb = isTurbo || string.Equals(mode, "AutoWeb", StringComparison.OrdinalIgnoreCase);

            Func<string, string, bool> GuardConfirm(Func<string, string, bool> fn) =>
                fn == null ? null : (title, msg) => !ct.IsCancellationRequested && fn(title, msg);

            var fileConfirm = autoFiles ? null : GuardConfirm(confirm);
            var webConfirm = autoWeb ? null : GuardConfirm(confirm);
            var shellConfirm = isTurbo ? null : GuardConfirm(confirm);

            if (isReadOnly && call.Name is "create_file" or "append_file" or "edit_file" or "delete_file" or "move_rename_file" or "download_url" or "run_command")
                throw new UnauthorizedAccessException($"'{call.Name}' is blocked in Read Only permission mode.");
            if (call.Name == "run_command" && !allowShell)
                throw new UnauthorizedAccessException("'run_command' is disabled. Enable it in Settings > Tools & Web.");

            string checkpointId = null;
            string diff = null;

            JsonDocument doc = null;
            try
            {
                doc = string.IsNullOrWhiteSpace(call.Arguments)
                    ? JsonDocument.Parse("{}")
                    : JsonDocument.Parse(call.Arguments);
            }
            catch (JsonException jex)
            {
                // Local models frequently forget to escape quotes/newlines inside large write/edit JSON strings.
                if (allowJsonRepair && call.Name is "create_file" or "append_file" &&
                    TryRepairCreateFileArgs(call.Arguments, out var rPath, out var rContent))
                {
                    var repaired = call.Name == "append_file"
                        ? AppendFile(workspaceRoot, rPath, rContent, fileConfirm, isTurbo, turnId, call.Id, out checkpointId)
                        : CreateFile(workspaceRoot, rPath, rContent, fileConfirm, isTurbo, turnId, call.Id, out checkpointId);
                    return new ToolResult(call.Id, call.Name, repaired, true, checkpointId);
                }
                if (allowJsonRepair && call.Name == "edit_file" &&
                    TryRepairEditFileArgs(call.Arguments, out var ePath, out var eTarget, out var eRepl, out var eStart, out var eEnd))
                {
                    var repaired = EditFile(workspaceRoot, ePath, eTarget, eRepl, eStart, eEnd, false, fileConfirm, isTurbo, turnId, call.Id, out checkpointId, out diff);
                    return new ToolResult(call.Id, call.Name, repaired, true, checkpointId, diff);
                }
                return new ToolResult(call.Id, call.Name,
                    $"Error: Tool arguments were truncated or invalid JSON ({jex.Message}). Keep files smaller, split HTML/CSS/JS into separate files, or write in chunks with create_file + append_file.", false);
            }
            using var _ = doc;
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolResult(call.Id, call.Name, "Error: Tool arguments must be a JSON object.", false);

            var output = call.Name switch
            {
                "list_files" => ListFiles(workspaceRoot, StrAny(args, "path", "dir", "directory"), isTurbo),
                "grep_search" => SearchTools.GrepSearch(
                    workspaceRoot,
                    StrAny(args, "query", "pattern", "search"),
                    StrAny(args, "path", "dir", "directory"),
                    Str(args, "glob"),
                    OptBool(args, "regex"),
                    OptBool(args, "case_sensitive"),
                    isTurbo),
                "glob_files" => SearchTools.GlobFiles(
                    workspaceRoot,
                    StrAny(args, "pattern", "glob"),
                    StrAny(args, "path", "dir", "directory"),
                    isTurbo),
                "get_file_outline" => OutlineTool.GetFileOutline(
                    workspaceRoot,
                    StrAny(args, "path", "file_path", "file", "filename"),
                    isTurbo),
                "read_file" => ReadFile(workspaceRoot, StrAny(args, "path", "file_path", "file", "filename"), OptInt(args, "start_line"), OptInt(args, "end_line"), isTurbo),
                "create_file" => CreateFile(
                    workspaceRoot,
                    StrAny(args, "path", "file_path", "file", "filename"),
                    StrAny(args, "content", "text"),
                    fileConfirm, isTurbo, turnId, call.Id, out checkpointId,
                    args.TryGetProperty("overwrite", out var ovEl) && ovEl.ValueKind == JsonValueKind.True),
                "append_file" => AppendFile(workspaceRoot, StrAny(args, "path", "file_path", "file", "filename"), StrAny(args, "content", "text"), fileConfirm, isTurbo, turnId, call.Id, out checkpointId),
                "edit_file" => EditFile(
                    workspaceRoot,
                    StrAny(args, "path", "file_path", "file", "filename"),
                    StrAny(args, "target", "old_text", "old_string", "search", "find"),
                    StrAny(args, "replacement", "new_text", "new_string", "replace"),
                    OptInt(args, "start_line"),
                    OptInt(args, "end_line"),
                    OptBool(args, "replace_all"),
                    fileConfirm,
                    isTurbo,
                    turnId,
                    call.Id,
                    out checkpointId,
                    out diff),
                "move_rename_file" => MoveRenameFile(
                    workspaceRoot,
                    StrAny(args, "source", "from", "old_path", "path"),
                    StrAny(args, "destination", "to", "new_path", "target"),
                    fileConfirm,
                    isTurbo,
                    turnId,
                    call.Id,
                    out checkpointId),
                "delete_file" => DeleteFile(workspaceRoot, StrAny(args, "path", "file_path", "file", "filename"), fileConfirm, isTurbo, turnId, call.Id, out checkpointId),
                "run_command" => await ShellTool.RunCommandAsync(
                    workspaceRoot,
                    StrAny(args, "command", "cmd"),
                    OptInt(args, "timeout_seconds") ?? shellTimeoutSeconds,
                    isTurbo,
                    shellConfirm,
                    ct).ConfigureAwait(false),
                "web_search" => await WebSearchAsync(Str(args, "query"), ct).ConfigureAwait(false),
                "fetch_url" => await FetchUrlAsync(Str(args, "url"), webConfirm, ct).ConfigureAwait(false),
                "download_url" => await DownloadUrlAsync(workspaceRoot, Str(args, "url"), StrAny(args, "path", "file_path", "file"), isTurbo, webConfirm, onProgress, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown tool '{call.Name}'.")
            };
            if (call.Name is "create_file" or "append_file" or "edit_file")
            {
                var rel = StrAny(args, "path", "file_path", "file", "filename");
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    try
                    {
                        var writtenPath = WorkspaceGuard.ResolvePath(workspaceRoot, rel, false, isTurbo);
                        if (File.Exists(writtenPath) && new FileInfo(writtenPath).Length <= WorkspaceGuard.MaxReadBytes)
                        {
                            var warn = FileValidator.Validate(writtenPath, File.ReadAllText(writtenPath, Encoding.UTF8));
                            if (!string.IsNullOrEmpty(warn)) output = $"{output}\n{warn}";
                        }
                    }
                    catch { }
                }
            }
            return new ToolResult(call.Id, call.Name, output, true, checkpointId, diff);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ToolResult(call.Id, call.Name, $"Error: {ex.Message}", false);
        }
    }

    private static string ListFiles(string root, string relPath, bool turbo)
    {
        Directory.CreateDirectory(root);
        var dir = WorkspaceGuard.ResolvePath(root, relPath, false, turbo);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Directory not found: {relPath}");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var items = new List<string>();
        var stack = new Stack<string>();
        stack.Push(dir);
        var truncated = false;

        while (stack.Count > 0 && !truncated)
        {
            var cur = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(cur); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

            var subDirs = new List<string>();
            foreach (var entry in entries.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(entry);
                var isDir = Directory.Exists(entry);
                if (isDir && SkippedDirs.Contains(name)) continue;

                var rel = turbo && !entry.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                    ? entry.Replace('\\', '/')
                    : Path.GetRelativePath(fullRoot, entry).Replace('\\', '/');
                items.Add(isDir ? $"{rel}/" : rel);
                if (items.Count >= WorkspaceGuard.MaxListEntries)
                {
                    items.Add("... (truncated)");
                    truncated = true;
                    break;
                }
                if (isDir) subDirs.Add(entry);
            }
            for (var i = subDirs.Count - 1; i >= 0; i--) stack.Push(subDirs[i]);
        }
        return items.Count == 0 ? "(workspace is empty)" : string.Join("\n", items);
    }

    private static string ReadFile(string root, string relPath, int? startLine, int? endLine, bool turbo)
    {
        var path = WorkspaceGuard.ResolvePath(root, relPath, false, turbo);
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

    private static string CreateFile(string root, string relPath, string content, Func<string, string, bool> confirm, bool turbo, string turnId, string callId, out string checkpointId, bool overwrite = false)
    {
        checkpointId = null;
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true, turbo: turbo);
        if (string.IsNullOrWhiteSpace(relPath)) throw new ArgumentException("File path is required.");
        if (!overwrite && File.Exists(path))
            throw new InvalidOperationException($"File already exists: {relPath}. Use edit_file to modify it, append_file to add to it, or create_file with overwrite=true to replace it.");
        var bytes = Encoding.UTF8.GetByteCount(content ?? "");
        if (bytes > WorkspaceGuard.MaxWriteBytes)
            throw new InvalidOperationException($"Content exceeds max write size ({WorkspaceGuard.MaxWriteBytes / 1024} KiB).");
        var actionLabel = overwrite && File.Exists(path) ? "Allow file overwrite?" : "Allow file creation?";
        var verb = overwrite && File.Exists(path) ? "Overwrite" : "Create";
        if (confirm != null && !confirm(actionLabel, $"{verb} '{relPath}' ({bytes:N0} bytes) in the workspace?"))
            return "Cancelled by user.";

        checkpointId = FileCheckpointStore.CaptureBeforeWrite(turnId, callId, path, relPath);
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(path, content ?? "", new UTF8Encoding(false));
        FileCheckpointStore.RecordAfterWrite(checkpointId, path);
        return $"{(overwrite ? "Wrote" : "Created")} {relPath} ({bytes:N0} bytes).";
    }

    private static string AppendFile(string root, string relPath, string content, Func<string, string, bool> confirm, bool turbo, string turnId, string callId, out string checkpointId)
    {
        checkpointId = null;
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true, turbo: turbo);
        if (string.IsNullOrWhiteSpace(relPath)) throw new ArgumentException("File path is required.");
        var chunk = content ?? "";
        var exists = File.Exists(path);
        var existing = exists ? File.ReadAllText(path, Encoding.UTF8) : "";
        var totalBytes = Encoding.UTF8.GetByteCount(existing) + Encoding.UTF8.GetByteCount(chunk);
        if (totalBytes > WorkspaceGuard.MaxWriteBytes)
            throw new InvalidOperationException($"Resulting file exceeds max write size ({WorkspaceGuard.MaxWriteBytes / 1024} KiB).");
        var chunkBytes = Encoding.UTF8.GetByteCount(chunk);
        if (confirm != null && !confirm(exists ? "Allow file append?" : "Allow file creation?",
                exists ? $"Append {chunkBytes:N0} bytes to '{relPath}'?" : $"Create '{relPath}' ({chunkBytes:N0} bytes) in the workspace?"))
            return "Cancelled by user.";

        checkpointId = FileCheckpointStore.CaptureBeforeWrite(turnId, callId, path, relPath);
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        if (!exists)
        {
            File.WriteAllText(path, chunk, new UTF8Encoding(false));
            FileCheckpointStore.RecordAfterWrite(checkpointId, path);
            return $"Created {relPath} ({chunkBytes:N0} bytes).";
        }
        File.AppendAllText(path, chunk, new UTF8Encoding(false));
        FileCheckpointStore.RecordAfterWrite(checkpointId, path);
        return $"Appended {chunkBytes:N0} bytes to {relPath} (now {totalBytes:N0} bytes).";
    }

    private static string EditFile(
        string root,
        string relPath,
        string target,
        string replacement,
        int? startLine,
        int? endLine,
        bool replaceAll,
        Func<string, string, bool> confirm,
        bool turbo,
        string turnId,
        string callId,
        out string checkpointId,
        out string diff)
    {
        checkpointId = null;
        diff = null;
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true, turbo: turbo);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {relPath}");
        var fi = new FileInfo(path);
        if (fi.Length > WorkspaceGuard.MaxReadBytes)
            throw new InvalidOperationException($"File exceeds max edit size ({WorkspaceGuard.MaxReadBytes / 1024} KiB).");

        var text = File.ReadAllText(path, Encoding.UTF8);
        var eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var rawRepl = replacement ?? "";

        // Mode 1: Direct 1-indexed line-range replacement when target is omitted.
        if (string.IsNullOrEmpty(target))
        {
            if (!startLine.HasValue)
                throw new ArgumentException("Provide either target text or start_line (and optional end_line) to edit.");
            var spans = SplitLinesWithSpans(text);
            var total = spans.Count;
            if (startLine.Value < 1 || startLine.Value > Math.Max(1, total))
                throw new InvalidOperationException($"start_line {startLine.Value} is out of range (file has {total} lines).");
            var end = endLine ?? startLine.Value;
            if (end < startLine.Value || end > Math.Max(1, total))
                throw new InvalidOperationException($"end_line {end} is out of range (start_line={startLine.Value}, file has {total} lines).");

            var rangeStart = total == 0 ? 0 : spans[startLine.Value - 1].Start;
            var rangeEnd = total == 0 ? 0 : spans[end - 1].End;
            var useRepl = NormalizeEol(rawRepl, eol);
            // Keep original trailing newline when replacing a line that ended with one unless replacement already has it.
            var origSlice = text[rangeStart..rangeEnd];
            if (origSlice.EndsWith('\n') && useRepl.Length > 0 && !useRepl.EndsWith('\n'))
                useRepl += eol;

            var next = text[..rangeStart] + useRepl + text[rangeEnd..];
            diff = DiffBuilder.BuildUnifiedDiff(text, next);
            return CommitEdit(path, relPath, next, confirm, turnId, callId, out checkpointId,
                $"Edited {relPath} (replaced lines {startLine.Value}–{end}).");
        }

        // Mode 2: Multi-stage resilient target matching (exact -> EOL -> strip 'N: ' -> trimmed lines).
        bool ok = false;
        string updated = "", summary = "", err = "";
        if (startLine.HasValue)
        {
            var spans = SplitLinesWithSpans(text);
            if (spans.Count > 0)
            {
                // Try exact requested line range first to disambiguate duplicate text cleanly.
                var exLo = Math.Clamp(startLine.Value, 1, spans.Count);
                var exHi = Math.Clamp(endLine ?? startLine.Value, exLo, spans.Count);
                (ok, updated, summary, err) = TryApplyEdit(text, spans[exLo - 1].Start, spans[exHi - 1].End, target, rawRepl, eol, replaceAll);
                if (!ok && err.StartsWith("Target text was not found", StringComparison.Ordinal))
                {
                    var lo = Math.Clamp(startLine.Value - 5, 1, spans.Count);
                    var hi = Math.Clamp((endLine ?? startLine.Value) + 5, lo, spans.Count);
                    (ok, updated, summary, err) = TryApplyEdit(text, spans[lo - 1].Start, spans[hi - 1].End, target, rawRepl, eol, replaceAll);
                }
            }
        }
        if (!ok && (err.Length == 0 || err.StartsWith("Target text was not found", StringComparison.Ordinal)))
            (ok, updated, summary, err) = TryApplyEdit(text, 0, text.Length, target, rawRepl, eol, replaceAll);
        if (!ok) throw new InvalidOperationException(err);

        diff = DiffBuilder.BuildUnifiedDiff(text, updated);
        return CommitEdit(path, relPath, updated, confirm, turnId, callId, out checkpointId, $"Edited {relPath} ({summary}).");
    }

    private static string CommitEdit(string path, string relPath, string next, Func<string, string, bool> confirm, string turnId, string callId, out string checkpointId, string msg)
    {
        checkpointId = null;
        var bytes = Encoding.UTF8.GetByteCount(next);
        if (bytes > WorkspaceGuard.MaxWriteBytes)
            throw new InvalidOperationException($"Edited file exceeds max size ({WorkspaceGuard.MaxWriteBytes / 1024} KiB).");
        if (confirm != null && !confirm("Allow file edit?", $"Modify '{relPath}' in the workspace?"))
            return "Cancelled by user.";
        checkpointId = FileCheckpointStore.CaptureBeforeWrite(turnId, callId, path, relPath);
        File.WriteAllText(path, next, new UTF8Encoding(false));
        FileCheckpointStore.RecordAfterWrite(checkpointId, path);
        return msg;
    }

    private static string MoveRenameFile(string root, string relSrc, string relDst, Func<string, string, bool> confirm, bool turbo, string turnId, string callId, out string checkpointId)
    {
        checkpointId = null;
        if (string.IsNullOrWhiteSpace(relSrc) || string.IsNullOrWhiteSpace(relDst))
            throw new ArgumentException("Both source and destination paths are required.");
        var src = WorkspaceGuard.ResolvePath(root, relSrc, allowWrite: true, turbo: turbo);
        var dst = WorkspaceGuard.ResolvePath(root, relDst, allowWrite: true, turbo: turbo);
        var isDir = Directory.Exists(src);
        if (!isDir && !File.Exists(src)) throw new FileNotFoundException($"Source not found: {relSrc}");
        if (File.Exists(dst) || Directory.Exists(dst))
            throw new InvalidOperationException($"Destination already exists: {relDst}");
        if (confirm != null && !confirm("Allow move/rename?", $"Move '{relSrc}' to '{relDst}'?"))
            return "Cancelled by user.";

        var parent = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        checkpointId = FileCheckpointStore.CaptureBeforeWrite(turnId, callId, dst, relDst, src, relSrc);
        if (isDir) Directory.Move(src, dst);
        else File.Move(src, dst);
        FileCheckpointStore.RecordAfterWrite(checkpointId, dst);
        return $"Moved {relSrc} to {relDst}.";
    }

    private static (bool Ok, string Updated, string Summary, string Error) TryApplyEdit(
        string text,
        int winStart,
        int winEnd,
        string rawTarget,
        string rawRepl,
        string eol,
        bool replaceAll)
    {
        var window = text[winStart..winEnd];
        var stripped = StripLineNumberPrefixes(rawTarget, out var hadLineNums);

        var attempts = new List<(string Target, string Repl, string Note)>
        {
            (rawTarget, rawRepl, "exact"),
            (NormalizeEol(rawTarget, eol), NormalizeEol(rawRepl, eol), "eol-normalized")
        };
        if (hadLineNums)
        {
            attempts.Add((stripped, rawRepl, "stripped line numbers"));
            attempts.Add((NormalizeEol(stripped, eol), NormalizeEol(rawRepl, eol), "stripped line numbers"));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (t, r, note) in attempts)
        {
            if (string.IsNullOrEmpty(t) || !seen.Add(t)) continue;
            var matches = FindAllIndexes(window, t);
            if (matches.Count == 0) continue;
            if (matches.Count > 1 && !replaceAll)
            {
                var lineNums = string.Join(", ", matches.Take(6).Select(m => LineNumberAt(text, winStart + m)));
                var extra = matches.Count > 6 ? $", +{matches.Count - 6} more" : "";
                return (false, "", "",
                    $"Target text matches multiple locations ({matches.Count}: lines {lineNums}{extra}). Pass start_line/end_line, include more context, or set replace_all: true.");
            }

            if (replaceAll)
            {
                var sb = new StringBuilder(text.Length + (r.Length - t.Length) * matches.Count);
                sb.Append(text, 0, winStart);
                var cursor = 0;
                foreach (var pos in matches)
                {
                    sb.Append(window, cursor, pos - cursor);
                    sb.Append(r);
                    cursor = pos + t.Length;
                }
                sb.Append(window, cursor, window.Length - cursor);
                sb.Append(text, winEnd, text.Length - winEnd);
                return (true, sb.ToString(), $"replaced {matches.Count} occurrences", "");
            }

            var absIdx = winStart + matches[0];
            var startLn = LineNumberAt(text, absIdx);
            var endLn = LineNumberAt(text, Math.Max(absIdx, absIdx + t.Length - 1));
            var next = text[..absIdx] + r + text[(absIdx + t.Length)..];
            var via = note == "exact" ? "" : $" via {note}";
            var spanLabel = startLn == endLn ? $"line {startLn}" : $"lines {startLn}–{endLn}";
            return (true, next, $"{spanLabel}{via}", "");
        }

        // Fallback: trimmed line-by-line match (handles indentation drift & trailing whitespace).
        var cleanTarget = hadLineNums ? stripped : rawTarget;
        var normTarget = NormalizeEol(cleanTarget, "\n");
        var tLines = normTarget.Split('\n');
        if (tLines.Length > 1 && tLines[^1].Length == 0) tLines = tLines[..^1];
        if (tLines.Length > 0 && tLines.Any(l => l.Trim().Length > 0))
        {
            var spans = SplitLinesWithSpans(text);
            var trimmedMatches = new List<(int StartLineIdx, int EndLineIdx)>();
            var firstFileLine = Math.Max(0, LineNumberAt(text, winStart) - 1);
            var lastFileLine = Math.Min(spans.Count - 1, LineNumberAt(text, Math.Max(winStart, winEnd - 1)) - 1);

            for (var i = firstFileLine; i <= lastFileLine - tLines.Length + 1; i++)
            {
                var allMatch = true;
                for (var k = 0; k < tLines.Length; k++)
                {
                    var fTrim = text[spans[i + k].ContentStart..spans[i + k].ContentEnd].Trim();
                    if (!string.Equals(fTrim, tLines[k].Trim(), StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch) trimmedMatches.Add((i, i + tLines.Length - 1));
            }

            if (trimmedMatches.Count > 1 && !replaceAll)
            {
                var lineNums = string.Join(", ", trimmedMatches.Take(6).Select(m => m.StartLineIdx + 1));
                var extra = trimmedMatches.Count > 6 ? $", +{trimmedMatches.Count - 6} more" : "";
                return (false, "", "",
                    $"Target text matches multiple locations ({trimmedMatches.Count}: lines {lineNums}{extra}). Pass start_line/end_line, include more context, or set replace_all: true.");
            }
            if (trimmedMatches.Count == 1)
            {
                var (sIdx, eIdx) = trimmedMatches[0];
                var matchIndent = GetLeadingWhitespace(text[spans[sIdx].ContentStart..spans[sIdx].ContentEnd]);
                var firstNonEmptyTarget = tLines.FirstOrDefault(l => l.Trim().Length > 0) ?? "";
                var targetIndent = GetLeadingWhitespace(firstNonEmptyTarget);
                var useRepl = ReindentBlock(NormalizeEol(rawRepl, eol), targetIndent, matchIndent, eol);
                if (rawTarget.EndsWith('\n') && useRepl.EndsWith(eol, StringComparison.Ordinal))
                    useRepl = useRepl[..^eol.Length];

                var sOff = spans[sIdx].ContentStart;
                var eOff = spans[eIdx].ContentEnd;
                var next = text[..sOff] + useRepl + text[eOff..];
                var spanLabel = sIdx == eIdx ? $"line {sIdx + 1}" : $"lines {sIdx + 1}–{eIdx + 1}";
                return (true, next, $"{spanLabel} via whitespace-flexible match", "");
            }
        }

        // Not found: return closest lines with line numbers so the model can self-correct in 1 turn.
        var hints = FindClosestLines(text, cleanTarget, 3);
        var hintMsg = hints.Count > 0
            ? "\nClosest lines in file:\n" + string.Join("\n", hints) + "\nRetry using exact text or pass start_line/end_line."
            : " Read the file again or pass start_line/end_line.";
        return (false, "", "", $"Target text was not found in the file.{hintMsg}");
    }

    private static readonly Regex LineNumPrefixRx = new(@"^\s*\d+:\s?", RegexOptions.Compiled);
    private static readonly Regex TokenRx = new(@"[A-Za-z0-9_]+", RegexOptions.Compiled);

    private static string StripLineNumberPrefixes(string target, out bool strippedAny)
    {
        strippedAny = false;
        if (string.IsNullOrEmpty(target)) return target;
        var norm = target.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = norm.Split('\n');
        var nonEmpty = 0;
        var prefixed = 0;
        foreach (var l in lines)
        {
            if (l.Trim().Length == 0) continue;
            nonEmpty++;
            if (LineNumPrefixRx.IsMatch(l)) prefixed++;
        }
        if (nonEmpty == 0 || prefixed != nonEmpty) return target;
        strippedAny = true;
        var eol = target.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return string.Join(eol, lines.Select(l => l.Trim().Length == 0 ? l : LineNumPrefixRx.Replace(l, "")));
    }

    private static string NormalizeEol(string s, string eol) =>
        (s ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", eol, StringComparison.Ordinal);

    private static List<int> FindAllIndexes(string haystack, string needle)
    {
        var list = new List<int>();
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            list.Add(idx);
            idx += needle.Length;
        }
        return list;
    }

    private static int LineNumberAt(string text, int index)
    {
        var ln = 1;
        var end = Math.Clamp(index, 0, text.Length);
        for (var i = 0; i < end; i++) if (text[i] == '\n') ln++;
        return ln;
    }

    private readonly record struct LineSpan(int Start, int End, int ContentStart, int ContentEnd);

    private static List<LineSpan> SplitLinesWithSpans(string text)
    {
        var list = new List<LineSpan>();
        if (text.Length == 0) return list;
        var pos = 0;
        while (pos < text.Length)
        {
            var nl = text.IndexOf('\n', pos);
            if (nl < 0)
            {
                list.Add(new LineSpan(pos, text.Length, pos, text.Length));
                break;
            }
            var contentEnd = nl > pos && text[nl - 1] == '\r' ? nl - 1 : nl;
            list.Add(new LineSpan(pos, nl + 1, pos, contentEnd));
            pos = nl + 1;
        }
        return list;
    }

    private static string GetLeadingWhitespace(string line)
    {
        var i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
        return line[..i];
    }

    private static string ReindentBlock(string repl, string oldIndent, string newIndent, string eol)
    {
        if (string.Equals(oldIndent, newIndent, StringComparison.Ordinal)) return repl;
        var lines = repl.Split(eol, StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0) continue;
            if (oldIndent.Length > 0 && lines[i].StartsWith(oldIndent, StringComparison.Ordinal))
                lines[i] = newIndent + lines[i][oldIndent.Length..];
            else if (oldIndent.Length == 0 && i == 0)
                lines[i] = newIndent + lines[i];
        }
        return string.Join(eol, lines);
    }

    private static List<string> FindClosestLines(string text, string target, int topK)
    {
        var queryTokens = TokenRx.Matches(target ?? "").Select(m => m.Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var needle = (target ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        if (queryTokens.Count == 0 && needle.Length == 0) return [];

        var spans = SplitLinesWithSpans(text);
        var scored = new List<(double Score, int Line, string Snippet)>();
        for (var i = 0; i < spans.Count; i++)
        {
            var raw = text[spans[i].ContentStart..spans[i].ContentEnd];
            var trim = raw.Trim();
            if (trim.Length == 0) continue;
            double score = 0;
            if (needle.Length >= 3 && trim.Contains(needle, StringComparison.OrdinalIgnoreCase)) score += 3.0;
            var lineTokens = TokenRx.Matches(trim).Select(m => m.Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            if (lineTokens.Count > 0 && queryTokens.Count > 0)
            {
                var hits = lineTokens.Count(queryTokens.Contains);
                if (hits > 0) score += (double)hits / Math.Sqrt(lineTokens.Count * queryTokens.Count);
            }
            if (score > 0.25)
            {
                var snip = trim.Length > 100 ? trim[..97] + "..." : trim;
                scored.Add((score, i + 1, $"{i + 1}: {snip}"));
            }
        }
        return scored.OrderByDescending(x => x.Score).ThenBy(x => x.Line).Take(topK).Select(x => x.Snippet).ToList();
    }

    private static string DeleteFile(string root, string relPath, Func<string, string, bool> confirm, bool turbo, string turnId, string callId, out string checkpointId)
    {
        checkpointId = null;
        var path = WorkspaceGuard.ResolvePath(root, relPath, allowWrite: true, turbo: turbo);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {relPath}");
        if (confirm != null && !confirm("Allow file deletion?", $"Permanently delete '{relPath}' from the workspace?"))
            return "Cancelled by user.";
        checkpointId = FileCheckpointStore.CaptureBeforeWrite(turnId, callId, path, relPath);
        File.Delete(path);
        FileCheckpointStore.RecordAfterWrite(checkpointId, path);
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
        else
            await AppendDuckDuckGoAsync(q, results, 5, ct).ConfigureAwait(false);

        if (results.Count < 3)
            await AppendWikipediaAsync(q, results, 5 - results.Count, ct).ConfigureAwait(false);

        if (results.Count == 0 && !wantsNews)
            await AppendGoogleNewsAsync(q, results, 5, ct).ConfigureAwait(false);
        else if (results.Count == 0 && wantsNews)
            await AppendDuckDuckGoAsync(q, results, 5, ct).ConfigureAwait(false);

        return results.Count == 0
            ? "No search results found."
            : string.Join("\n", results.Select((r, i) => $"{i + 1}. {r}"));
    }

    private static async Task AppendDuckDuckGoAsync(string query, List<string> results, int max, CancellationToken ct)
    {
        try
        {
            var url = $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}";
            using var res = await SendPublicAsync(new Uri(url), ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return;
            var html = await ReadBoundedStringAsync(res, MaxWebFetchBytes, ct).ConfigureAwait(false);
            foreach (Match m in DdgResultRx.Matches(html))
            {
                if (results.Count >= max) break;
                var href = WebUtility.HtmlDecode(m.Groups[1].Value);
                if (href.Contains("uddg=", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = href.IndexOf("uddg=", StringComparison.OrdinalIgnoreCase);
                    var raw = href[(idx + 5)..].Split('&')[0];
                    try { href = Uri.UnescapeDataString(raw); }
                    catch { continue; }
                }
                var title = CleanHtml(m.Groups[2].Value);
                var snippet = CleanHtml(m.Groups[3].Value);
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(href)) continue;
                var entry = $"{title}\n   URL: {href}";
                if (!string.IsNullOrWhiteSpace(snippet)) entry += $"\n   {snippet}";
                results.Add(entry);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppPaths.Log($"DuckDuckGo search failed: {ex.Message}", "Warning"); }
    }

    private static async Task AppendGoogleNewsAsync(string query, List<string> results, int max, CancellationToken ct)
    {
        try
        {
            var url = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query)}&hl=en-US&gl=US&ceid=US:en";
            using var res = await SendPublicAsync(new Uri(url), ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return;
            var xml = await ReadBoundedStringAsync(res, MaxWebFetchBytes, ct).ConfigureAwait(false);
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
                var desc = CleanHtml(item.SelectSingleNode("description")?.InnerText);
                if (string.IsNullOrWhiteSpace(title)) continue;
                var entry = $"{title}\n   URL: {link}";
                if (!string.IsNullOrWhiteSpace(pub)) entry += $"\n   Published: {pub}";
                if (!string.IsNullOrWhiteSpace(desc) && !desc.Equals(title, StringComparison.OrdinalIgnoreCase))
                    entry += $"\n   {desc}";
                results.Add(entry);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppPaths.Log($"Google News search failed: {ex.Message}", "Warning"); }
    }

    private static async Task AppendWikipediaAsync(string query, List<string> results, int max, CancellationToken ct)
    {
        try
        {
            var url = $"https://en.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit={Math.Max(1, max)}&srsearch={Uri.EscapeDataString(query)}";
            using var res = await SendPublicAsync(new Uri(url), ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await ReadBoundedStringAsync(res, MaxWebFetchBytes, ct).ConfigureAwait(false));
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppPaths.Log($"Wikipedia search failed: {ex.Message}", "Warning"); }
    }

    private static async Task<HttpResponseMessage> SendPublicAsync(Uri startUri, CancellationToken ct)
    {
        var cur = startUri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            cur = WorkspaceGuard.ValidatePublicUrl(cur.ToString());
            var addrs = await Dns.GetHostAddressesAsync(cur.DnsSafeHost, ct).ConfigureAwait(false);
            if (addrs.Any(WorkspaceGuard.IsPrivateOrReserved))
                throw new UnauthorizedAccessException("URL resolves to a private or reserved IP address.");

            using var req = CreateBrowserRequest(cur);
            var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var code = (int)res.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && res.Headers.Location != null)
            {
                var next = res.Headers.Location.IsAbsoluteUri ? res.Headers.Location : new Uri(cur, res.Headers.Location);
                res.Dispose();
                cur = next;
                continue;
            }
            return res;
        }
        throw new InvalidOperationException("Too many redirects while fetching URL.");
    }

    private static async Task<string> ReadBoundedStringAsync(HttpResponseMessage res, int maxBytes, CancellationToken ct)
    {
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        var total = 0;
        while (total < maxBytes)
        {
            var toRead = Math.Min(buf.Length, maxBytes - total);
            var n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
            total += n;
        }
        var cs = res.Content.Headers.ContentType?.CharSet;
        Encoding enc = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(cs))
        {
            try { enc = Encoding.GetEncoding(cs.Trim('"')); }
            catch { enc = Encoding.UTF8; }
        }
        return enc.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<string> FetchUrlAsync(string rawUrl, Func<string, string, bool> confirm, CancellationToken ct)
    {
        var uri = WorkspaceGuard.ValidatePublicUrl(rawUrl);
        var addrs = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
        if (addrs.Any(WorkspaceGuard.IsPrivateOrReserved))
            throw new UnauthorizedAccessException("URL resolves to a private or reserved IP address.");
        if (confirm != null && !confirm("Allow web fetch?", $"Fetch content from:\n{uri}"))
            return "Cancelled by user.";

        using var res = await SendPublicAsync(uri, ct).ConfigureAwait(false);

        string text = null;
        if (res.IsSuccessStatusCode)
        {
            var body = await ReadBoundedStringAsync(res, MaxWebFetchBytes, ct).ConfigureAwait(false);
            var isHtml = res.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;
            text = isHtml ? CleanHtml(ScriptStyleRx.Replace(body, " ")) : body.Trim();
            if (isHtml && ShouldFallbackToBrowser(uri, text))
                text = await WebBrowserFetcher.FetchTextAsync(uri.ToString(), ct).ConfigureAwait(false) ?? text;
            if (isHtml && string.IsNullOrWhiteSpace(text))
                text = ExtractMetaDescription(body);
        }
        else if (IsBrowserFallbackStatus(res.StatusCode))
        {
            text = await WebBrowserFetcher.FetchTextAsync(uri.ToString(), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                return $"Error: HTTP {(int)res.StatusCode} ({res.ReasonPhrase}) when fetching {uri.Host}. Try a different search result.";
        }
        else
        {
            res.EnsureSuccessStatusCode();
        }

        text ??= "";
        if (text.Length > WorkspaceGuard.MaxWebChars)
            text = text[..WorkspaceGuard.MaxWebChars] + "\n... (truncated)";
        return string.IsNullOrWhiteSpace(text) ? "(empty response)" : text;
    }

    private static HttpRequestMessage CreateBrowserRequest(Uri uri)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
        return req;
    }

    private static bool IsBrowserFallbackStatus(HttpStatusCode code) =>
        code is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    private static bool ShouldFallbackToBrowser(Uri uri, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (uri.Host.Equals("news.google.com", StringComparison.OrdinalIgnoreCase) && text.Length < 120) return true;
        return text.StartsWith("Just a moment", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Enable JavaScript and cookies to continue", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractMetaDescription(string html)
    {
        var m = MetaDescRx.Match(html ?? "");
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : "";
    }

    private static async Task<string> DownloadUrlAsync(
        string root,
        string rawUrl,
        string relPath,
        bool turbo,
        Func<string, string, bool> confirm,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        var uri = WorkspaceGuard.ValidatePublicUrl(rawUrl);
        var addrs = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
        if (addrs.Any(WorkspaceGuard.IsPrivateOrReserved))
            throw new UnauthorizedAccessException("URL resolves to a private or reserved IP address.");

        string rawName = null;
        if (string.IsNullOrWhiteSpace(relPath))
        {
            rawName = Path.GetFileName(uri.AbsolutePath);
            try { rawName = Uri.UnescapeDataString(rawName); } catch { }
        }
        var fileName = string.IsNullOrWhiteSpace(relPath)
            ? SanitizeFileName(rawName)
            : relPath.Trim();
        if (string.IsNullOrWhiteSpace(fileName) || fileName == "/" || fileName.EndsWith('/') || fileName.EndsWith('\\'))
            fileName = "download.bin";

        var dest = WorkspaceGuard.ResolvePath(root, fileName, allowWrite: true, turbo: turbo);
        if (Directory.Exists(dest))
            throw new InvalidOperationException($"Destination path is an existing directory: {fileName}");
        if (confirm != null && !confirm("Allow file download?", $"Download from:\n{uri}\n\nSave to:\n{fileName}"))
            return "Cancelled by user.";

        var dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var res = await SendPublicAsync(uri, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();

        var total = res.Content.Headers.ContentLength;
        var tmp = dest + $".{Guid.NewGuid():N}.part";
        long received = 0;
        var lastTick = Environment.TickCount64;

        try
        {
            await using (var src = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 16384, true))
            {
                var buf = new byte[16384];
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    received += n;
                    var now = Environment.TickCount64;
                    if (onProgress != null && now - lastTick >= 70)
                    {
                        lastTick = now;
                        var ratio = total is > 0 ? Math.Clamp((double)received / total.Value, 0, 1) : 0.35;
                        var lbl = total is > 0
                            ? $"{FormatSize(received)} / {FormatSize(total.Value)} ({ratio * 100:0}%)"
                            : $"{FormatSize(received)} downloaded";
                        onProgress(ratio, lbl);
                    }
                }
            }
            if (File.Exists(dest)) File.Replace(tmp, dest, null);
            else File.Move(tmp, dest);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }

        onProgress?.Invoke(1.0, $"{FormatSize(received)} (100%)");
        return $"Downloaded {fileName} ({FormatSize(received)}).";
    }

    private static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "download.bin";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "download.bin" : cleaned;
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" :
        bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" :
        $"{bytes} B";

    private static string CleanHtml(string html) =>
        WsRx.Replace(WebUtility.HtmlDecode(TagRx.Replace(html ?? "", " ")), " ").Trim();

    private static readonly Regex RepairPathRx = new(@"""(?:path|file_path|file|filename)""\s*:\s*""((?:\\.|[^""\\])+)""", RegexOptions.Compiled);
    private static readonly Regex RepairContentRx = new(@"""(?:content|text)""\s*:\s*""", RegexOptions.Compiled);
    private static readonly Regex RepairTargetKeyRx = new(@"""(?:target|old_text|old_string|search|find)""\s*:\s*""", RegexOptions.Compiled);
    private static readonly Regex RepairReplKeyRx = new(@""",\s*""(?:replacement|new_text|new_string|replace)""\s*:\s*""", RegexOptions.Compiled);
    private static readonly Regex RepairStartLineRx = new(@"""start_line""\s*:\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex RepairEndLineRx = new(@"""end_line""\s*:\s*(\d+)", RegexOptions.Compiled);

    public static bool TryRepairCreateFileArgs(string raw, out string path, out string content)
    {
        path = "";
        content = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.TrimEnd();
        // Only rescue completed JSON objects ending in "}, never truncated mid-stream outputs.
        if (!trimmed.EndsWith("\"}", StringComparison.Ordinal)) return false;

        var pm = RepairPathRx.Match(trimmed);
        var cm = RepairContentRx.Match(trimmed);
        if (!pm.Success || !cm.Success || cm.Index <= pm.Index) return false;

        var rawPath = pm.Groups[1].Value;
        try { path = JsonSerializer.Deserialize<string>($"\"{rawPath}\"") ?? rawPath; }
        catch { path = rawPath.Replace(@"\\", @"\").Replace(@"\""", "\""); }
        if (string.IsNullOrWhiteSpace(path)) return false;

        var start = cm.Index + cm.Length;
        var end = trimmed.Length - 2; // Closing '"' right before '}'
        if (end < start) return false;

        content = UnescapeLooseJsonString(trimmed, start, end);
        return true;
    }

    public static bool TryRepairEditFileArgs(
        string raw,
        out string path,
        out string target,
        out string replacement,
        out int? startLine,
        out int? endLine)
    {
        path = "";
        target = "";
        replacement = "";
        startLine = null;
        endLine = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.TrimEnd();
        if (!trimmed.EndsWith("\"}", StringComparison.Ordinal)) return false;

        var pm = RepairPathRx.Match(trimmed);
        var rm = RepairReplKeyRx.Match(trimmed);
        if (!pm.Success || !rm.Success || rm.Index <= pm.Index) return false;

        var rawPath = pm.Groups[1].Value;
        try { path = JsonSerializer.Deserialize<string>($"\"{rawPath}\"") ?? rawPath; }
        catch { path = rawPath.Replace(@"\\", @"\").Replace(@"\""", "\""); }
        if (string.IsNullOrWhiteSpace(path)) return false;

        var sm = RepairStartLineRx.Match(trimmed);
        if (sm.Success && int.TryParse(sm.Groups[1].Value, out var sl)) startLine = sl;
        var em = RepairEndLineRx.Match(trimmed);
        if (em.Success && int.TryParse(em.Groups[1].Value, out var el)) endLine = el;

        var tm = RepairTargetKeyRx.Match(trimmed);
        if (tm.Success && tm.Index < rm.Index)
        {
            var tStart = tm.Index + tm.Length;
            var tEnd = rm.Index;
            if (tEnd < tStart) return false;
            target = UnescapeLooseJsonString(trimmed, tStart, tEnd);
        }
        else if (!startLine.HasValue)
        {
            return false;
        }

        var rStart = rm.Index + rm.Length;
        var rEnd = trimmed.Length - 2;
        if (rEnd < rStart) return false;
        replacement = UnescapeLooseJsonString(trimmed, rStart, rEnd);
        return true;
    }

    private static string UnescapeLooseJsonString(string s, int start, int end)
    {
        var sb = new StringBuilder(end - start);
        for (var i = start; i < end; i++)
        {
            var ch = s[i];
            if (ch != '\\') { sb.Append(ch); continue; }
            if (i + 1 >= end) { sb.Append('\\'); break; }
            var esc = s[++i];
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
                    if (i + 4 < end && int.TryParse(s.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var code))
                    {
                        sb.Append((char)code);
                        i += 4;
                    }
                    else sb.Append("\\u");
                    break;
                default: sb.Append(esc); break;
            }
        }
        return sb.ToString();
    }

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    private static string StrAny(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var v = el.GetString();
                if (!string.IsNullOrEmpty(v)) return v;
            }
        }
        return "";
    }

    private static int? OptInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : null;

    private static bool OptBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.True;
}
