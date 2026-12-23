// Builds a compact, context-aware system prompt with date, OS, workspace, permission mode, tools, and AGENTS.md.
using System.Text;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Tools;

namespace LocalAgenticHydra.Chat;

public sealed record PromptBuildResult(string Text, bool LoadedAgentsFile, string AgentsFileName);

public static class SystemPromptBuilder
{
    private const int MaxAgentsBytes = 4096;
    private const int MaxSnapshotEntries = 40;

    public static PromptBuildResult Build(
        bool useTools,
        string profile,
        bool allowShell,
        string permissionMode,
        string workspace,
        int maxReplyTokens,
        long? contextLimit = null,
        string customGlobalInstructions = null,
        string chatSystemPrompt = null,
        IReadOnlyList<string> userMemories = null)
    {
        var sb = new StringBuilder(1024);
        var now = DateTimeOffset.Now;
        var mode = string.IsNullOrWhiteSpace(permissionMode) ? "Ask" : permissionMode;
        var prof = string.IsNullOrWhiteSpace(profile) ? "Full" : profile;
        var isBasic = string.Equals(prof, "Basic", StringComparison.OrdinalIgnoreCase);
        var isCoding = string.Equals(prof, "Coding", StringComparison.OrdinalIgnoreCase);

        sb.AppendLine("You are a precise, capable assistant running in Local Agentic Hydra.");
        sb.AppendLine($"Environment: Windows (PowerShell 5.1 — no `&&`, `||`, `grep`, or `rm -rf`; use `;`), local time {now:yyyy-MM-dd HH:mm} ({now:dddd}, UTC{now:zzz}).");

        if (maxReplyTokens > 0)
        {
            var ctxInfo = contextLimit is > 0 ? $" / context window {contextLimit:N0} tokens" : "";
            sb.AppendLine($"Budget: max_tokens={maxReplyTokens:N0} per reply{ctxInfo}. Keep single tool calls comfortably under this limit.");
        }

        if (useTools)
        {
            var wsName = string.IsNullOrWhiteSpace(workspace) ? "Workspace" : workspace;
            sb.AppendLine($"Workspace: `{wsName}` (use relative paths). Permission mode: `{mode}`.");
            if (string.Equals(mode, "ReadOnly", StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("- ReadOnly mode is active: do NOT call create_file, append_file, edit_file, delete_file, move_rename_file, download_url, or run_command.");

            var toolList = ToolSchemas.BuildAll(prof, allowShell)
                .Select(s => s.TryGetValue("function", out var fObj) && fObj is Dictionary<string, object> f && f.TryGetValue("name", out var nm) ? nm?.ToString() : null)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
            sb.AppendLine($"Available tools ({prof} profile): {string.Join(", ", toolList)}.");
            sb.AppendLine("- Call matching tools immediately for web lookups, URLs, or workspace file work — never claim you lack access.");

            if (!isBasic)
                sb.AppendLine("- Prefer `grep_search`, `glob_files`, and `get_file_outline` to locate code quickly before reading full files.");
            if (!isCoding)
                sb.AppendLine("- If `web_search` returns no results, retry once with a shorter or broader query. Cite sources as `[Title](url)`.");
            sb.AppendLine("- Read files before editing them. Never copy `N: ` line-number prefixes from `read_file` into `edit_file` target or replacement.");
            sb.AppendLine("- For large files (HTML/CSS/JS), split into separate files or create the first chunk with `create_file` and extend in smaller chunks with `append_file` so JSON arguments never truncate.");
            sb.AppendLine("- For edits, prefer small unique `target` blocks or 1-indexed `start_line`/`end_line` ranges in `edit_file`.");
            if (allowShell)
                sb.AppendLine("- `run_command` executes PowerShell 5.1 inside the workspace root and requires user approval outside Turbo mode.");
            sb.AppendLine("- Never repeat an identical failing tool call and never claim a file was created/edited if the tool returned an error.");

            var snap = BuildWorkspaceSnapshot(workspace);
            if (!string.IsNullOrEmpty(snap))
                sb.AppendLine($"Workspace entries (top-level):\n{snap}");
        }

        sb.AppendLine("Formatting: write clean Markdown with language tags on code fences (e.g. ```html). Close every fence and never output raw `<tool_call>` XML/JSON blocks.");

        var loadedAgents = false;
        string agentsName = null;
        if (useTools && !string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace))
        {
            foreach (var candidate in new[] { "LOCALMODEL.md", "AGENTS.md" })
            {
                var p = Path.Combine(workspace, candidate);
                if (!File.Exists(p)) continue;
                try
                {
                    var raw = File.ReadAllText(p, Encoding.UTF8);
                    if (raw.Length > MaxAgentsBytes) raw = raw[..MaxAgentsBytes] + "\n...(truncated)";
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        sb.AppendLine($"\nProject instructions ({candidate}):\n{raw.Trim()}");
                        loadedAgents = true;
                        agentsName = candidate;
                        break;
                    }
                }
                catch { }
            }
        }

        if (userMemories is { Count: > 0 })
        {
            var memLines = userMemories.Where(m => !string.IsNullOrWhiteSpace(m)).Take(25).Select(m => $"- {m.Trim()}");
            var joined = string.Join("\n", memLines);
            if (!string.IsNullOrEmpty(joined))
                sb.AppendLine($"\nUser preferences / memory:\n{joined}");
        }

        if (!string.IsNullOrWhiteSpace(customGlobalInstructions))
            sb.AppendLine($"\nGlobal instructions:\n{customGlobalInstructions.Trim()}");

        if (!string.IsNullOrWhiteSpace(chatSystemPrompt))
            sb.AppendLine($"\nChat instructions:\n{chatSystemPrompt.Trim()}");

        return new PromptBuildResult(sb.ToString().Trim(), loadedAgents, agentsName);
    }

    private static string BuildWorkspaceSnapshot(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return "";
        try
        {
            var items = new DirectoryInfo(workspace)
                .EnumerateFileSystemInfos()
                .Where(f => f.Name is not (".git" or "node_modules" or "bin" or "obj" or ".vs" or "dist"))
                .OrderByDescending(f => f is DirectoryInfo)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSnapshotEntries)
                .Select(f => f is DirectoryInfo ? f.Name + "/" : f.Name)
                .ToList();
            return items.Count == 0 ? "(empty folder)" : string.Join(", ", items);
        }
        catch { return ""; }
    }
}
