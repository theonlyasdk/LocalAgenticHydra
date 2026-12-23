// Manages async SSE reply streaming, incremental Markdown updates, and automatic title reveals.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Tools;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class ReplyUiHandle
{
    public FrameworkElement Root { get; init; }
    public Border Bubble { get; init; }
    public Grid Surface { get; init; }
    public FrameworkElement TextControl { get; set; }
    public StackPanel RatePanel { get; init; }
    public Button CopyButton { get; init; }
    public MessageTag Tag { get; init; }
    public Border ThinkPanel { get; init; }
    public TextBlock ThinkLabel { get; init; }
    public TextBox ThinkBody { get; init; }
    public StackPanel WaitSlot { get; init; }
}

public sealed class MessageTag
{
    public FrameworkElement Control { get; set; }
    public ChatTurn Turn { get; init; }
    public string Action { get; init; } = "copy";
}

public sealed class ActiveStream
{
    public ConcurrentQueue<string> Queue { get; } = new();
    public ConcurrentQueue<string> ReasoningQueue { get; } = new();
    public CancellationTokenSource Cts { get; } = new();
    public CompletionMetrics Metrics { get; } = new();
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public Stopwatch ThinkClock { get; } = new();
    public StringBuilder Received { get; } = new();
    public StringBuilder Shown { get; } = new();
    public StringBuilder Reasoning { get; } = new();
    public bool IsThinking { get; set; }
    public bool ThoughtDone { get; set; }
    public Task Task { get; set; }
    public Conversation Conv { get; init; }
    public ChatTarget Target { get; init; }
    public ChatTurn Turn { get; set; }
    public ReplyUiHandle Reply { get; set; }
    public int ShownLen { get; set; }
    public double LastFrameMs { get; set; }
    public double LastMdMs { get; set; } = -1000.0;
    public int CommittedLen { get; set; }
    public int CommittedBlocks { get; set; }
    public Run ActiveRun { get; set; }
    public string TurnId { get; } = $"turn_{Guid.NewGuid():N}";
    public TurnToolStats ToolStats { get; } = new();
    public bool TruncatedByLength { get; set; }
    public HashSet<string> TouchedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> FinalToolPayloads { get; } = new();
}

public sealed class TitleRevealState
{
    public Conversation Conv { get; init; }
    public string Text { get; init; }
    public int[] Indices { get; init; }
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public double LengthMs { get; init; }
}

public sealed class ChatStreamingController
{
    public const int MaxToolRounds = 12;

    private static readonly Regex StripFencesRx = new(
        @"```(?:tool|thought)\s*\r?\n[\s\S]*?\r?\n```",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PartialArgRx = new(
        @"""(?:path|file_path|file|filename|source|url|query|pattern|command)""\s*:\s*""((?:\\.|[^""\\])+)",
        RegexOptions.Compiled);

    public const string ToolSystemPrompt =
        "You are a concise, capable assistant running in Local Agentic Hydra with real tools.\n" +
        "- When the user asks for current events, facts, web lookups, URLs, or workspace file work, ALWAYS call the matching tool immediately — never say you lack web or file access.\n" +
        "- Prefer grep_search, glob_files, and get_file_outline to locate code quickly before reading full files.\n" +
        "- If web_search returns no results, retry once with a shorter or broader query before giving up.\n" +
        "- Summarize search results clearly with source titles and URLs. Read files before editing them.\n" +
        "- For large files (HTML/CSS/JS), split into separate files or write the first part with create_file and extend it in small chunks with append_file so calls do not truncate.\n" +
        "- For edits, prefer small unique target blocks or 1-indexed start_line/end_line ranges in edit_file.\n" +
        "- Be accurate and concise; never invent tool output.";

    public static string LastBuiltSystemPrompt { get; private set; } = "";
    public static bool LastLoadedAgentsFile { get; private set; }
    public static string LastAgentsFileName { get; private set; }

    public static (long SystemTokens, long ToolTokens) EstimatePromptOverhead(bool useTools, string profile = null, bool allowShell = false)
    {
        if (!useTools) return (0, 0);
        var built = SystemPromptBuilder.Build(
            useTools,
            profile ?? App.Settings.ToolProfile ?? "Full",
            allowShell,
            App.Settings.ToolPermissionMode ?? "Ask",
            string.IsNullOrWhiteSpace(App.Settings.ToolsWorkspace) ? AppPaths.WorkspaceDir : App.Settings.ToolsWorkspace,
            App.Settings.ReplyTokens);
        var sys = (long)Math.Ceiling(Encoding.UTF8.GetByteCount(built.Text) / 4.0);
        var json = JsonSerializer.Serialize(ToolSchemas.BuildAll(profile ?? App.Settings.ToolProfile ?? "Full", allowShell));
        var tools = (long)Math.Ceiling(Encoding.UTF8.GetByteCount(json) / 4.0);
        return (sys, tools);
    }
    public ActiveStream Active { get; private set; }
    public TitleRevealState Reveal { get; private set; }
    public CancellationTokenSource TitleCts { get; private set; }
    public Conversation TitleConv { get; private set; }
    public bool IsBusy => Active != null;
    public bool IsTitleWorking => TitleCts != null && !TitleCts.IsCancellationRequested;

    private const int MaxLivePreviewChars = 12 * 1024;
    private const int MaxSavedPreviewChars = 8 * 1024;

    public static string StripToolAndThoughtFences(string text) =>
        string.IsNullOrEmpty(text) ? "" : StripFencesRx.Replace(text, "").Trim();

    public void StartReply(ChatTarget target, Conversation conv, Func<string, string, bool> confirmTool = null)
    {
        CancelTitle();
        ToolProgressHub.Clear();
        ThoughtProgressHub.Clear();
        ToolPreviewHub.Clear();
        var srcMsgs = conv.Messages;
        var startIdx = !string.IsNullOrWhiteSpace(conv.CompactedSummary) && conv.CompactedUpToIndex > 0 && conv.CompactedUpToIndex < srcMsgs.Count
            ? conv.CompactedUpToIndex
            : 0;
        var msgs = srcMsgs.Skip(startIdx).Select(m =>
        {
            var body = m.Role == "assistant" ? StripToolAndThoughtFences(m.Content) : m.Content;
            if (!string.IsNullOrEmpty(m.HiddenContext)) body = $"{body}\n\n{m.HiddenContext}";
            return new Dictionary<string, object> { ["role"] = m.Role, ["content"] = body };
        }).ToList();

        var useTools = App.Settings.EnableTools;
        var workspace = string.IsNullOrWhiteSpace(App.Settings.ToolsWorkspace)
            ? AppPaths.WorkspaceDir
            : App.Settings.ToolsWorkspace;
        var schemas = useTools ? ToolSchemas.BuildAll(App.Settings.ToolProfile ?? "Full", App.Settings.EnableShellTool) : null;

        var built = SystemPromptBuilder.Build(
            useTools,
            App.Settings.ToolProfile ?? "Full",
            App.Settings.EnableShellTool,
            App.Settings.ToolPermissionMode ?? "Ask",
            workspace,
            conv.MaxTokensOverride is >= 64 ? conv.MaxTokensOverride.Value : App.Settings.ReplyTokens,
            target.ContextLimit,
            App.Settings.GlobalInstructions,
            conv.SystemPrompt,
            MemoryStore.GetEnabledTexts());
        LastBuiltSystemPrompt = built.Text;
        LastLoadedAgentsFile = built.LoadedAgentsFile;
        LastAgentsFileName = built.AgentsFileName;

        var sysParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(built.Text)) sysParts.Add(built.Text);
        if (startIdx > 0 && !string.IsNullOrWhiteSpace(conv.CompactedSummary))
            sysParts.Add("Earlier conversation summary:\n" + conv.CompactedSummary.Trim());
        if (sysParts.Count > 0 && !msgs.Any(m => (string)m["role"] == "system"))
        {
            msgs.Insert(0, new Dictionary<string, object>
            {
                ["role"] = "system",
                ["content"] = string.Join("\n\n", sysParts)
            });
        }

        var stream = new ActiveStream { Conv = conv, Target = target };
        stream.Task = Task.Run(() => RunAgentLoopAsync(target, msgs, schemas, workspace, confirmTool, stream));
        Active = stream;
    }

    private static async Task RunAgentLoopAsync(
        ChatTarget target,
        List<Dictionary<string, object>> msgs,
        List<Dictionary<string, object>> schemas,
        string workspace,
        Func<string, string, bool> confirmTool,
        ActiveStream stream)
    {
        var ct = stream.Cts.Token;
        var lastToolRound = -1;
        var retriedAfterError = false;
        var failCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var readCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var boostedMaxTokens = 0;
        for (var round = 0; ; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (schemas != null && round >= MaxToolRounds)
            {
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["content"] = "You have reached the tool call limit for this turn. Summarize what you accomplished and answer the user concisely without calling more tools."
                });
                schemas = null;
            }

            stream.Metrics.FinishReason = "";
            var baseMaxTokens = stream.Conv?.MaxTokensOverride is >= 64
                ? stream.Conv.MaxTokensOverride.Value
                : App.Settings.ReplyTokens;
            var reqMaxTokens = Math.Max(baseMaxTokens, boostedMaxTokens);
            var req = new Dictionary<string, object>
            {
                ["model"] = target.Model,
                ["messages"] = msgs,
                ["stream"] = true,
                ["max_tokens"] = reqMaxTokens
            };
            if (schemas != null)
            {
                req["tools"] = schemas;
                req["tool_choice"] = "auto";
            }
            if (ChatClient.IsThinkingModel(target.Model) || ChatClient.IsThinkingModel(target.Name))
            {
                var eff = App.Settings.ThinkingEffort ?? "Medium";
                if (target.IsLocal)
                    req["chat_template_kwargs"] = new Dictionary<string, object> { ["enable_thinking"] = !string.Equals(eff, "Off", StringComparison.OrdinalIgnoreCase) };
                else if (eff is "Low" or "Medium" or "High")
                    req["reasoning_effort"] = eff.ToLowerInvariant();
            }
            var tempSrc = !string.IsNullOrWhiteSpace(stream.Conv?.TemperatureOverride)
                ? stream.Conv.TemperatureOverride
                : App.Settings.Temperature;
            if (double.TryParse(tempSrc, NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
                req["temperature"] = temp;

            var body = ChatClient.BuildBody(req, target);
            var calls = schemas != null ? new List<ToolCall>() : null;
            var roundText = new StringBuilder();
            var roundReasoning = new StringBuilder();
            var announced = new Dictionary<int, string>();
            var announcedArgs = new Dictionary<int, string>();
            var lastPreviewTick = new Dictionary<int, long>();
            var earlyTasks = new Dictionary<int, Task<ToolResult>>();
            var queuedAnnounced = new HashSet<int>();
            string inlineThoughtId = null;
            var inlineThoughtBuf = new StringBuilder();
            var inlineThoughtClock = new Stopwatch();
            var inlineThoughtDone = false;

            void FinishInlineThought()
            {
                if (inlineThoughtId == null || inlineThoughtDone) return;
                inlineThoughtDone = true;
                inlineThoughtClock.Stop();
                var secs = inlineThoughtClock.Elapsed.TotalSeconds;
                var txt = inlineThoughtBuf.ToString();
                var finalJson = JsonSerializer.Serialize(new
                {
                    id = inlineThoughtId,
                    status = "done",
                    seconds = secs,
                    text = txt
                });
                stream.FinalToolPayloads[inlineThoughtId] = finalJson;
                stream.ToolStats.Total++;
                stream.ToolStats.Ok++;
                ThoughtProgressHub.Report(inlineThoughtId, secs, txt, true);
            }

            string earlyAbortPath = null;
            string earlyAbortCardId = null;
            string earlyAbortCallId = null;
            var isTurboMode = string.Equals(App.Settings.ToolPermissionMode, "Turbo", StringComparison.OrdinalIgnoreCase);
            using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                await ChatClient.StreamAsync(target, body, stream.Metrics, s =>
                {
                    FinishInlineThought();
                    roundText.Append(s);
                    stream.Queue.Enqueue(s);
                }, calls, roundCts.Token, r =>
                {
                    ChatClient.ObservedThinkingModels.Add(target.Model ?? "");
                    ChatClient.ObservedThinkingModels.Add(target.Name ?? "");
                    roundReasoning.Append(r);
                    if (round == 0)
                    {
                        stream.ReasoningQueue.Enqueue(r);
                    }
                    else
                    {
                        if (inlineThoughtId == null)
                        {
                            inlineThoughtId = $"thought_{round}_{Guid.NewGuid():N}";
                            inlineThoughtClock.Start();
                            var startJson = JsonSerializer.Serialize(new
                            {
                                id = inlineThoughtId,
                                status = "thinking",
                                seconds = 0.0,
                                text = ""
                            });
                            stream.Queue.Enqueue($"\n```thought\n{startJson}\n```\n");
                        }
                        inlineThoughtBuf.Append(r);
                        ThoughtProgressHub.Report(inlineThoughtId, inlineThoughtClock.Elapsed.TotalSeconds, inlineThoughtBuf.ToString(), false);
                    }
                }, deltaCalls =>
                {
                    FinishInlineThought();
                    for (var idx = 0; idx < deltaCalls.Count; idx++)
                    {
                        var dc = deltaCalls[idx];
                        if (string.IsNullOrWhiteSpace(dc.Name) || string.IsNullOrEmpty(dc.Arguments)) continue;
                        if (!announced.TryGetValue(idx, out var cardId))
                        {
                            // Keep UI cardId separate from protocol tc.Id so late server IDs never orphan cards.
                            cardId = $"card_{round}_{idx}_{Guid.NewGuid():N}";
                            announced[idx] = cardId;
                            var pArg = ExtractPartialArg(dc.Arguments);
                            announcedArgs[idx] = pArg;
                            var isDl = string.Equals(dc.Name, "download_url", StringComparison.OrdinalIgnoreCase);
                            var startDetail = dc.Name is "create_file" or "append_file" or "edit_file" ? "Writing file..."
                                : isDl ? "Starting download..." : "Running...";
                            var startPayload = JsonSerializer.Serialize(new
                            {
                                id = cardId,
                                name = dc.Name,
                                arg = pArg,
                                status = "running",
                                detail = startDetail,
                                progress = isDl ? 0.0 : -1.0
                            });
                            stream.Queue.Enqueue($"\n```tool\n{startPayload}\n```\n");
                        }
                        else
                        {
                            var pArg = ExtractPartialArg(dc.Arguments);
                            if (!string.IsNullOrEmpty(pArg) && (!announcedArgs.TryGetValue(idx, out var prev) || prev != pArg))
                            {
                                announcedArgs[idx] = pArg;
                                ToolProgressHub.Report(cardId, -1, null, pArg);
                            }
                        }

                        // Fail fast on create_file if the target already exists so small/local models don't waste thousands of tokens.
                        if (earlyAbortPath == null &&
                            dc.Name == "create_file" &&
                            !dc.Arguments.Contains("\"overwrite\"", StringComparison.OrdinalIgnoreCase) &&
                            TryExtractCompletedPathArg(dc.Arguments, out var fullPathArg))
                        {
                            try
                            {
                                var resolved = WorkspaceGuard.ResolvePath(workspace, fullPathArg, allowWrite: true, turbo: isTurboMode);
                                if (File.Exists(resolved))
                                {
                                    earlyAbortPath = fullPathArg;
                                    earlyAbortCardId = cardId;
                                    earlyAbortCallId = string.IsNullOrEmpty(dc.Id) ? $"call_{Guid.NewGuid():N}" : dc.Id;
                                    var errMsg = $"Error: File already exists: {fullPathArg}. Stopped early to save tokens — use read_file/edit_file to modify it, append_file to add to it, or create_file with overwrite=true to replace it.";
                                    var fp = JsonSerializer.Serialize(new
                                    {
                                        id = cardId,
                                        name = "create_file",
                                        arg = fullPathArg,
                                        status = "error",
                                        detail = errMsg
                                    });
                                    stream.FinalToolPayloads[cardId] = fp;
                                    ToolProgressHub.Complete(cardId, false, errMsg, fullPathArg);
                                    roundCts.Cancel();
                                    return;
                                }
                            }
                            catch { /* Ignore invalid partial paths; normal validation will handle them. */ }
                        }

                        // Stream live content preview for create_file / append_file / edit_file (throttled for UI smoothness).
                        if (dc.Name is "create_file" or "append_file" or "edit_file" && !earlyTasks.ContainsKey(idx))
                        {
                            var nowTick = Environment.TickCount64;
                            if (!lastPreviewTick.TryGetValue(idx, out var prevTick) || nowTick - prevTick >= 65)
                            {
                                var key = dc.Name == "edit_file" ? "replacement" : "content";
                                var content = ExtractPartialContent(dc.Arguments, key);
                                if (content.Length > 0)
                                {
                                    lastPreviewTick[idx] = nowTick;
                                    var lines = CountLines(content);
                                    var shownPreview = TrimTail(content, MaxLivePreviewChars);
                                    ToolPreviewHub.Report(cardId, shownPreview, content.Length, lines, false);
                                    ToolProgressHub.Report(cardId, -1,
                                        $"Writing file... ({lines} {(lines == 1 ? "line" : "lines")}, {FormatBytes(content.Length)})",
                                        announcedArgs.GetValueOrDefault(idx));
                                }
                            }
                        }
                    }

                    // Once the model advances to a later tool call, earlier read-only calls can run immediately
                    // instead of sitting stuck on "Running..." while a big create_file JSON streams.
                    for (var prevIdx = 0; prevIdx < deltaCalls.Count - 1; prevIdx++)
                    {
                        var pc = deltaCalls[prevIdx];
                        if (string.IsNullOrWhiteSpace(pc.Name) || !announced.TryGetValue(prevIdx, out var pCardId)) continue;
                        if (earlyTasks.ContainsKey(prevIdx)) continue;

                        if (pc.Name is "list_files" or "read_file" or "grep_search" or "glob_files" or "get_file_outline" && IsValidJsonObject(pc.Arguments))
                        {
                            var callCopy = new ToolCall { Id = pc.Id, Name = pc.Name, Arguments = pc.Arguments };
                            var pArgSummary = SummarizeToolArg(callCopy);
                            earlyTasks[prevIdx] = Task.Run(async () =>
                            {
                                ToolResult res;
                                try
                                {
                                    res = await ChatTools.ExecuteAsync(
                                        callCopy, workspace, confirmTool, ct, App.Settings.ToolPermissionMode,
                                        turnId: stream.TurnId, allowShell: App.Settings.EnableShellTool, shellTimeoutSeconds: App.Settings.ShellTimeoutSeconds).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                                catch (Exception ex)
                                {
                                    res = new ToolResult(callCopy.Id, callCopy.Name, $"Error executing {callCopy.Name}: {ex.Message}", false);
                                }
                                var d = SummarizeToolResult(res);
                                var fp = JsonSerializer.Serialize(new
                                {
                                    id = pCardId,
                                    name = callCopy.Name,
                                    arg = pArgSummary,
                                    status = res.Ok ? "ok" : "error",
                                    detail = d
                                });
                                stream.FinalToolPayloads[pCardId] = fp;
                                ToolProgressHub.Complete(pCardId, res.Ok, d, pArgSummary);
                                return res;
                            }, ct);
                        }
                        else if (pc.Name is not ("list_files" or "read_file" or "grep_search" or "glob_files" or "get_file_outline") && queuedAnnounced.Add(prevIdx))
                        {
                            ToolProgressHub.Report(pCardId, -1, "Queued...", announcedArgs.GetValueOrDefault(prevIdx));
                        }
                    }
                }).ConfigureAwait(false);
                FinishInlineThought();
            }
            catch (OperationCanceledException) when (earlyAbortPath != null && !ct.IsCancellationRequested)
            {
                FinishInlineThought();
                var errMsg = $"Error: File already exists: {earlyAbortPath}. Stopped early to save tokens — use read_file/edit_file to modify it, append_file to add to it, or create_file with overwrite=true to replace it.";
                stream.ToolStats.Total++;
                stream.ToolStats.Failed++;
                var sig = $"create_file|{earlyAbortPath}";
                failCounts[sig] = failCounts.GetValueOrDefault(sig) + 1;
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "assistant",
                    ["content"] = roundText.Length > 0 ? roundText.ToString() : "",
                    ["tool_calls"] = new List<Dictionary<string, object>>
                    {
                        new()
                        {
                            ["id"] = earlyAbortCallId,
                            ["type"] = "function",
                            ["function"] = new Dictionary<string, object>
                            {
                                ["name"] = "create_file",
                                ["arguments"] = JsonSerializer.Serialize(new { path = earlyAbortPath })
                            }
                        }
                    }
                });
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = earlyAbortCallId,
                    ["name"] = "create_file",
                    ["content"] = errMsg
                });
                lastToolRound = round;
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (round > 0 && !retriedAfterError && schemas != null && IsRecoverableRoundError(ex))
            {
                // Allow at most one tool-less recovery turn instead of looping forever on persistent failures.
                retriedAfterError = true;
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["content"] = $"The previous tool follow-up failed with an error: {ex.Message}. Please explain briefly or answer using the information above."
                });
                schemas = null;
                continue;
            }

            // Recover tool calls leaked as XML/JSON text when small local models miss native function calling.
            if (schemas != null && (calls == null || calls.Count == 0) && roundText.Length > 0)
            {
                var leaked = ToolCallFallbackParser.ExtractLeakedToolCalls(roundText.ToString(), out var cleaned);
                if (leaked.Count > 0)
                {
                    calls ??= new List<ToolCall>();
                    calls.AddRange(leaked);
                    roundText.Clear();
                    roundText.Append(cleaned);
                }
            }

            if (calls == null || calls.Count == 0)
            {
                // Some servers/models return an empty round right after a tool response; retry once without tools.
                if (lastToolRound == round - 1 && roundText.Length == 0 && schemas != null)
                {
                    msgs.Add(new Dictionary<string, object>
                    {
                        ["role"] = "user",
                        ["content"] = "Use the tool results above to answer the user clearly and concisely."
                    });
                    schemas = null;
                    continue;
                }
                return;
            }

            var validCalls = new List<(int OrigIdx, ToolCall Call)>();
            for (var i = 0; i < calls.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(calls[i].Name))
                    validCalls.Add((i, calls[i]));
            }
            if (validCalls.Count == 0)
            {
                if (lastToolRound == round - 1 && roundText.Length == 0 && schemas != null)
                {
                    msgs.Add(new Dictionary<string, object>
                    {
                        ["role"] = "user",
                        ["content"] = "Use the tool results above to answer the user clearly and concisely."
                    });
                    schemas = null;
                    continue;
                }
                return;
            }

            // Assign stable protocol IDs once so assistant tool_calls and tool responses always match.
            foreach (var (_, tc) in validCalls)
            {
                if (string.IsNullOrEmpty(tc.Id)) tc.Id = $"call_{Guid.NewGuid():N}";
            }

            var assistantMsg = new Dictionary<string, object>
            {
                ["role"] = "assistant",
                ["content"] = roundText.Length > 0 ? roundText.ToString() : "",
                ["tool_calls"] = validCalls.Select(x => new Dictionary<string, object>
                {
                    ["id"] = x.Call.Id,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object>
                    {
                        ["name"] = x.Call.Name,
                        ["arguments"] = EnsureValidJsonObject(x.Call.Arguments)
                    }
                }).ToList()
            };
            if (roundReasoning.Length > 0)
                assistantMsg["reasoning_content"] = roundReasoning.ToString();
            msgs.Add(assistantMsg);

            lastToolRound = round;
            var hitRepeatFailure = false;
            var truncatedByLength = string.Equals(stream.Metrics.FinishReason, "length", StringComparison.OrdinalIgnoreCase);

            for (var idx = 0; idx < validCalls.Count; idx++)
            {
                var (origIdx, tc) = validCalls[idx];
                ct.ThrowIfCancellationRequested();
                var argSummary = SummarizeToolArg(tc);
                var isDownload = string.Equals(tc.Name, "download_url", StringComparison.OrdinalIgnoreCase);
                if (!announced.TryGetValue(origIdx, out var cardId))
                {
                    cardId = $"card_{round}_{origIdx}_{Guid.NewGuid():N}";
                    announced[origIdx] = cardId;
                    var startPayload = JsonSerializer.Serialize(new
                    {
                        id = cardId,
                        name = tc.Name,
                        arg = argSummary,
                        status = "running",
                        detail = tc.Name is "create_file" or "append_file" or "edit_file" ? "Writing file..."
                            : isDownload ? "Starting download..." : "Running...",
                        progress = isDownload ? 0.0 : -1.0
                    });
                    stream.Queue.Enqueue($"\n```tool\n{startPayload}\n```\n");
                }
                else
                {
                    ToolProgressHub.Report(cardId, -1, tc.Name is "create_file" or "append_file" or "edit_file" ? "Writing file..." : null, argSummary);
                }

                ToolResult res;
                var readKey = tc.Name is "list_files" or "read_file" or "grep_search" or "glob_files" or "get_file_outline"
                    ? $"{tc.Name}|{EnsureValidJsonObject(tc.Arguments)}" : null;
                if (earlyTasks.TryGetValue(origIdx, out var earlyTask))
                {
                    res = await earlyTask.ConfigureAwait(false);
                    res = res with { CallId = tc.Id };
                }
                else if (readKey != null && readCache.TryGetValue(readKey, out var cachedContent))
                {
                    res = new ToolResult(tc.Id, tc.Name, $"(cached duplicate result)\n{cachedContent}", true);
                }
                else
                {
                    ToolProgressHub.Report(cardId, -1, tc.Name is "create_file" or "append_file" or "edit_file" ? "Writing file..." : "Running...", argSummary);
                    try
                    {
                        res = await ChatTools.ExecuteAsync(
                            tc,
                            workspace,
                            confirmTool,
                            ct,
                            App.Settings.ToolPermissionMode,
                            isDownload ? (p, lbl) => ToolProgressHub.Report(cardId, p, lbl) : null,
                            allowJsonRepair: !truncatedByLength,
                            turnId: stream.TurnId,
                            allowShell: App.Settings.EnableShellTool,
                            shellTimeoutSeconds: App.Settings.ShellTimeoutSeconds).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        res = new ToolResult(tc.Id, tc.Name, $"Error executing {tc.Name}: {ex.Message}", false);
                    }
                }
                if (res.Ok && readKey != null) readCache[readKey] = res.Content;
                if (res.Ok && tc.Name is "create_file" or "append_file" or "edit_file" or "move_rename_file" or "delete_file")
                    readCache.Clear();

                var modelContent = res.Content;
                var wasTruncatedJson = !res.Ok &&
                    (truncatedByLength || res.Content.Contains("truncated", StringComparison.OrdinalIgnoreCase)) &&
                    res.Content.Contains("invalid JSON", StringComparison.OrdinalIgnoreCase);
                if (wasTruncatedJson)
                {
                    var key = tc.Name == "edit_file" ? "replacement" : "content";
                    var partialContent = tc.Name is "create_file" or "append_file" or "edit_file"
                        ? ExtractPartialContent(tc.Arguments, key)
                        : "";
                    var savedPartial = false;

                    // Save partial create_file / append_file output instead of discarding thousands of tokens,
                    // then instruct the model to finish via append_file with a higher token budget.
                    if (tc.Name is "create_file" or "append_file" &&
                        !string.IsNullOrWhiteSpace(argSummary) &&
                        partialContent.Length >= 80)
                    {
                        try
                        {
                            var safeArgs = JsonSerializer.Serialize(new Dictionary<string, object>
                            {
                                ["path"] = argSummary,
                                ["content"] = partialContent
                            });
                            var partialCall = new ToolCall { Id = tc.Id, Name = tc.Name, Arguments = safeArgs };
                            var partialRes = await ChatTools.ExecuteAsync(
                                partialCall,
                                workspace,
                                confirmTool,
                                ct,
                                App.Settings.ToolPermissionMode,
                                allowJsonRepair: false,
                                turnId: stream.TurnId,
                                allowShell: App.Settings.EnableShellTool,
                                shellTimeoutSeconds: App.Settings.ShellTimeoutSeconds).ConfigureAwait(false);
                            if (partialRes.Ok)
                            {
                                savedPartial = true;
                                readCache.Clear();
                                boostedMaxTokens = Math.Min(16384, Math.Max(reqMaxTokens * 2, 4096));
                                var tail = partialContent.Length > 240 ? partialContent[^240..] : partialContent;
                                modelContent =
                                    $"Partial write saved ({partialContent.Length:N0} chars) to '{argSummary}' because max_tokens ({reqMaxTokens:N0}) was hit.\n" +
                                    $"The file currently ends with:\n{tail}\n\n" +
                                    $"Continue immediately by calling append_file with path=\"{argSummary}\" and ONLY the remaining content starting right after that exact text. Do NOT call create_file again.";
                                res = partialRes with { Content = modelContent };
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { /* Fall back to standard truncation message below. */ }
                    }

                    if (!savedPartial)
                    {
                        stream.TruncatedByLength = true;
                        var wroteHint = partialContent.Length > 0 ? $" after {partialContent.Length:N0} chars" : "";
                        modelContent =
                            $"Error: Tool call '{tc.Name}' for '{argSummary}' was cut off by max_tokens ({reqMaxTokens:N0}){wroteHint}. " +
                            "Write smaller chunks using create_file followed by append_file, split HTML/CSS/JS into separate files, or use targeted edit_file line ranges.";
                        res = res with { Content = modelContent };
                    }
                }

                stream.ToolStats.Total++;
                if (res.Ok)
                {
                    stream.ToolStats.Ok++;
                    if (tc.Name == "create_file") stream.ToolStats.FilesCreated++;
                    else if (tc.Name is "edit_file" or "append_file") stream.ToolStats.FilesEdited++;
                    if (!string.IsNullOrEmpty(argSummary) && tc.Name is "create_file" or "edit_file" or "append_file" or "move_rename_file")
                        stream.TouchedFiles.Add(argSummary);
                }
                else
                {
                    stream.ToolStats.Failed++;
                    var sig = $"{tc.Name}|{EnsureValidJsonObject(tc.Arguments)}";
                    failCounts[sig] = failCounts.GetValueOrDefault(sig) + 1;
                    if (failCounts[sig] >= 2) hitRepeatFailure = true;
                }

                string savedPreview = null;
                if (tc.Name is "create_file" or "append_file" or "edit_file")
                {
                    var key = tc.Name == "edit_file" ? "replacement" : "content";
                    var fullContent = ExtractPartialContent(tc.Arguments, key);
                    if (fullContent.Length > 0)
                    {
                        var lines = CountLines(fullContent);
                        savedPreview = TrimTail(fullContent, MaxSavedPreviewChars);
                        ToolPreviewHub.Report(cardId, TrimTail(fullContent, MaxLivePreviewChars), fullContent.Length, lines, true);
                    }
                }

                var detail = SummarizeToolResult(res);
                var payloadObj = new Dictionary<string, object>
                {
                    ["id"] = cardId,
                    ["name"] = tc.Name,
                    ["arg"] = argSummary,
                    ["status"] = res.Ok ? "ok" : "error",
                    ["detail"] = detail
                };
                if (!string.IsNullOrEmpty(savedPreview)) payloadObj["preview"] = savedPreview;
                if (!string.IsNullOrEmpty(res.CheckpointId)) payloadObj["checkpointId"] = res.CheckpointId;
                if (!string.IsNullOrEmpty(res.Diff)) payloadObj["diff"] = res.Diff;
                var finalPayload = JsonSerializer.Serialize(payloadObj);
                stream.FinalToolPayloads[cardId] = finalPayload;
                ToolProgressHub.Complete(cardId, res.Ok, detail, argSummary);

                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = res.CallId,
                    ["name"] = res.Name,
                    ["content"] = modelContent
                });
            }

            if (hitRepeatFailure && schemas != null)
            {
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["content"] = "The same tool call failed twice in a row. Stop retrying that call and summarize the issue clearly for the user."
                });
                schemas = null;
            }
        }
    }

    private static bool IsRecoverableRoundError(Exception ex)
    {
        if (ex is TimeoutException or EndOfStreamException) return true;
        var msg = ex.Message ?? "";
        // Do not retry authentication/config errors as fake user messages.
        if (msg.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static readonly Regex CompletedPathArgRx = new(
        @"""(?:path|file_path|file|filename)""\s*:\s*""((?:\\.|[^""\\])+)""",
        RegexOptions.Compiled);

    private static bool TryExtractCompletedPathArg(string raw, out string path)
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

    private static bool IsValidJsonObject(string raw)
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

    private static readonly Regex ContentFieldRx = new(@"""(?:content|text)""\s*:\s*""", RegexOptions.Compiled);
    private static readonly Regex ReplacementFieldRx = new(@"""(?:replacement|new_text|new_string|replace)""\s*:\s*""", RegexOptions.Compiled);

    private static int CountLines(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var n = 1;
        foreach (var ch in s) if (ch == '\n') n++;
        return n;
    }

    private static string TrimTail(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        var cut = s.Length - max;
        var nl = s.IndexOf('\n', cut);
        if (nl >= 0 && nl < s.Length - 1) cut = nl + 1;
        return "... (earlier content hidden)\n" + s[cut..];
    }

    private static string FormatBytes(int chars) =>
        chars >= 1024 ? $"{chars / 1024.0:0.0} KB" : $"{chars} B";

    private static string EnsureValidJsonObject(string raw)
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

    public string DrainVisibleDelta(bool finished)
    {
        var job = Active;
        if (job == null) return "";
        while (job.Queue.TryDequeue(out var piece)) job.Received.Append(piece);

        var rem = job.Received.Length - job.ShownLen;
        var now = job.Clock.Elapsed.TotalMilliseconds;
        var dt = Math.Max(1.0, Math.Min(50.0, now - job.LastFrameMs));
        job.LastFrameMs = now;
        if (rem <= 0) return "";

        var count = rem;
        if (SystemParameters.ClientAreaAnimation && !job.Cts.IsCancellationRequested && !finished)
        {
            // Coalesce smoothly and snap forward to word/line boundaries so lines do not jump mid-word 60x/sec.
            var weight = 1.0 - Math.Exp(-dt / 55.0);
            count = Math.Max(1, (int)Math.Ceiling(rem * weight));
            if (count < rem)
            {
                var limit = Math.Min(rem, count + 18);
                var scan = count;
                while (scan < limit && !char.IsWhiteSpace(job.Received[job.ShownLen + scan])) scan++;
                if (scan < limit) count = scan + 1;
            }
            if (count < rem && char.IsHighSurrogate(job.Received[job.ShownLen + count - 1])) count++;
            if (count == rem && char.IsHighSurrogate(job.Received[^1])) count--;
        }
        if (count <= 0) return "";
        var text = job.Received.ToString(job.ShownLen, count);
        // Never drip ```tool or ```thought cards character-by-character; flush the whole block (and adjacent blank lines) at once.
        var fullRem = job.Received.ToString(job.ShownLen, rem);
        var (cardStart, cardTagLen) = FindNextCardFence(fullRem);
        var flushedCard = false;
        var onlyWsBeforeCard = cardStart > 0 && string.IsNullOrWhiteSpace(fullRem[..cardStart]);
        if (cardStart >= 0 && (cardStart < count || onlyWsBeforeCard))
        {
            var cardEnd = fullRem.IndexOf("\n```", cardStart + cardTagLen, StringComparison.Ordinal);
            if (cardEnd >= 0)
            {
                var end = cardEnd + 4;
                while (end < fullRem.Length && (fullRem[end] == '\r' || fullRem[end] == '\n')) end++;
                count = Math.Min(rem, end);
                text = job.Received.ToString(job.ShownLen, count);
                flushedCard = true;
            }
            else if (!finished)
            {
                count = cardStart;
                if (count == 0) return "";
                text = job.Received.ToString(job.ShownLen, count);
            }
        }
        // Hold back incomplete Markdown links [label](url... unless flushing a card or inside an open fence.
        if (!finished && !flushedCard)
        {
            var combined = job.Shown.ToString() + text;
            if (!IsInsideOpenFence(combined))
            {
                var linkOpen = combined.LastIndexOf("](", StringComparison.Ordinal);
                if (linkOpen >= 0)
                {
                    var closeParen = combined.IndexOf(')', linkOpen + 2);
                    var nextNl = combined.IndexOf('\n', linkOpen + 2);
                    if (closeParen < 0 && nextNl < 0)
                    {
                        var labelOpen = combined.LastIndexOf('[', linkOpen);
                        var shownLenNow = job.Shown.Length;
                        if (labelOpen >= shownLenNow)
                        {
                            count = labelOpen - shownLenNow;
                            if (count <= 0) return "";
                            text = job.Received.ToString(job.ShownLen, count);
                        }
                        else
                        {
                            var holdAt = linkOpen - shownLenNow;
                            if (holdAt <= 0) return "";
                            count = holdAt;
                            text = job.Received.ToString(job.ShownLen, count);
                        }
                    }
                }
            }
        }
        job.ShownLen += count;
        return text;
    }

    private static (int Index, int TagLen) FindNextCardFence(string s)
    {
        var toolIdx = s.IndexOf("```tool\n", StringComparison.Ordinal);
        var thoughtIdx = s.IndexOf("```thought\n", StringComparison.Ordinal);
        if (toolIdx >= 0 && (thoughtIdx < 0 || toolIdx <= thoughtIdx)) return (toolIdx, 8);
        if (thoughtIdx >= 0) return (thoughtIdx, 11);
        return (-1, 0);
    }

    private static bool IsInsideOpenFence(string text)
    {
        var inFence = false;
        var pos = 0;
        var len = text.Length;
        while (pos < len)
        {
            var nl = text.IndexOf('\n', pos);
            var lineEnd = nl < 0 ? len : (nl > pos && text[nl - 1] == '\r' ? nl - 1 : nl);
            var s = pos;
            while (s < lineEnd && text[s] is ' ' or '\t') s++;
            if (lineEnd - s >= 3 && text[s] == '`' && text[s + 1] == '`' && text[s + 2] == '`')
                inFence = !inFence;
            if (nl < 0) break;
            pos = nl + 1;
        }
        return inFence;
    }

    public void AppendVisibleText(string delta)
    {
        var job = Active;
        if (job?.Reply?.TextControl is not RichTextBox rtb) return;
        job.Shown.Append(delta);
        var elapsed = job.Clock.Elapsed.TotalMilliseconds;
        var forceMd = delta.Contains("```tool\n", StringComparison.Ordinal) ||
                      delta.Contains("```thought\n", StringComparison.Ordinal) ||
                      delta.Contains('\n');
        // Always update through the sanitizing Markdown tail updater (throttled ~48ms) so raw syntax never flashes.
        if (forceMd || elapsed - job.LastMdMs >= 48.0)
        {
            var cLen = job.CommittedLen;
            var cBlk = job.CommittedBlocks;
            var prevAnim = MarkdownParser.AnimateToolCards;
            MarkdownParser.AnimateToolCards = true;
            try { MessageRenderer.UpdateTail(rtb.Document, job.Shown.ToString(), ref cLen, ref cBlk, streaming: true); }
            finally { MarkdownParser.AnimateToolCards = prevAnim; }
            if (App.Settings.TokenFade && SystemParameters.ClientAreaAnimation && !forceMd && delta.Length > 0)
                FadeTrailingRun(rtb.Document, Math.Min(delta.Length, 48));
            job.CommittedLen = cLen;
            job.CommittedBlocks = cBlk;
            job.ActiveRun = null;
            job.LastMdMs = elapsed;
        }
        job.Reply.CopyButton.IsEnabled = true;
    }

    private static void FadeTrailingRun(FlowDocument doc, int tailChars)
    {
        if (doc?.Blocks.LastBlock is not Paragraph p || p.Inlines.LastInline is not Run lastRun) return;
        var txt = lastRun.Text;
        if (string.IsNullOrEmpty(txt)) return;

        var fadeRun = lastRun;
        if (txt.Length > tailChars)
        {
            var splitAt = txt.Length - tailChars;
            if (char.IsLowSurrogate(txt[splitAt]) && splitAt > 0) splitAt--;
            lastRun.Text = txt[..splitAt];
            fadeRun = new Run(txt[splitAt..])
            {
                FontFamily = lastRun.FontFamily,
                FontSize = lastRun.FontSize,
                FontWeight = lastRun.FontWeight,
                FontStyle = lastRun.FontStyle,
                TextDecorations = lastRun.TextDecorations,
                Background = lastRun.Background
            };
            p.Inlines.Add(fadeRun);
        }

        var baseCol = lastRun.Foreground is System.Windows.Media.SolidColorBrush scb
            ? scb.Color
            : System.Windows.Media.Color.FromRgb(0xEC, 0xF2, 0xFA);
        var fadeBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(40, baseCol.R, baseCol.G, baseCol.B));
        fadeRun.Foreground = fadeBrush;
        var anim = new System.Windows.Media.Animation.ColorAnimation(
            System.Windows.Media.Color.FromArgb(40, baseCol.R, baseCol.G, baseCol.B),
            baseCol,
            new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        anim.Completed += (_, _) => fadeRun.Foreground = MarkdownParser.GetBrush($"#{baseCol.R:X2}{baseCol.G:X2}{baseCol.B:X2}");
        fadeBrush.BeginAnimation(System.Windows.Media.SolidColorBrush.ColorProperty, anim);
    }

    public void FinalizeControl(ReplyUiHandle reply, string content)
    {
        if (reply == null) return;
        // Keep the RichTextBox control in place to avoid swapping controls & snapping width/height on finish.
        if (reply.TextControl is RichTextBox rtb)
        {
            var hasCardUpdates = Active != null && !Active.FinalToolPayloads.IsEmpty;
            if (Active != null && !hasCardUpdates)
            {
                var cLen = Active.CommittedLen;
                var cBlk = Active.CommittedBlocks;
                MessageRenderer.UpdateTail(rtb.Document, content, ref cLen, ref cBlk, streaming: false);
                Active.CommittedLen = cLen;
                Active.CommittedBlocks = cBlk;
            }
            else
            {
                rtb.Document = MessageRenderer.BuildDocument(content, streaming: false);
            }
            rtb.MaxWidth = MessageRenderer.ReadableMaxWidth;
        }
    }

    public void ClearActive()
    {
        Active?.Cts.Dispose();
        Active = null;
        ToolProgressHub.Clear();
        ThoughtProgressHub.Clear();
        ToolPreviewHub.Clear();
        MarkdownParser.ResetToolCardAnimations();
    }

    public void CancelTitle() => TitleCts?.Cancel();

    public void ClearReveal() => Reveal = null;

    public bool StartTitleReveal(Conversation conv, Conversation current, TextBlock titleBox)
    {
        if (conv != current) return false;
        if (!SystemParameters.ClientAreaAnimation) { titleBox.Text = conv.Title; return false; }
        var indices = StringInfo.ParseCombiningCharacters(conv.Title);
        if (indices.Length <= 1) { titleBox.Text = conv.Title; return false; }
        Reveal = new TitleRevealState
        {
            Conv = conv,
            Text = conv.Title,
            Indices = indices,
            LengthMs = Math.Min(550, Math.Max(180, indices.Length * 21))
        };
        titleBox.Text = conv.Title[..indices[1]];
        return true;
    }

    public bool StepTitleReveal(Conversation current, TextBlock titleBox)
    {
        var r = Reveal;
        if (r == null) return false;
        if (r.Conv != current) { Reveal = null; return true; }
        var prog = Math.Min(1.0, r.Clock.Elapsed.TotalMilliseconds / r.LengthMs);
        var chars = Math.Max(1, (int)Math.Floor(prog * r.Indices.Length));
        if (chars >= r.Indices.Length)
        {
            titleBox.Text = r.Text;
            Reveal = null;
            return true;
        }
        var next = r.Text[..r.Indices[chars]];
        if (titleBox.Text != next) titleBox.Text = next;
        return false;
    }

    public async void StartAutoTitleAsync(Conversation conv, ChatTarget target, Action<Conversation, string> onReady, Action onDone)
    {
        if (TitleCts != null || !App.Settings.AutoTitles || conv.TitleMode != "pending" || conv.Messages.Count == 0)
            return;

        var first = conv.Messages[0].Content ?? "";
        if (first.Length > 1200) first = first[..1200];
        var cloud = ProviderCatalog.Get(target.Provider).Cloud;
        var req = new Dictionary<string, object>
        {
            ["model"] = target.Model,
            ["messages"] = new[] { new Dictionary<string, object> { ["role"] = "user", ["content"] = $"Give this chat a title of two to six words. Reply with only the title.\n\nFirst message:\n{first}" } },
            ["stream"] = false,
            ["max_tokens"] = cloud ? 192 : 48
        };
        if (!cloud) req["temperature"] = 0.1;
        if (target.IsLocal) req["chat_template_kwargs"] = new Dictionary<string, object> { ["enable_thinking"] = false };

        var cts = new CancellationTokenSource();
        TitleCts = cts;
        TitleConv = conv;
        try
        {
            var sb = new StringBuilder();
            var body = ChatClient.BuildBody(req, target);
            await ChatClient.StreamAsync(target, body, new CompletionMetrics(), s => sb.Append(s), cts.Token);
            if (!cts.IsCancellationRequested && conv.TitleMode == "pending")
            {
                var line = sb.ToString().Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (line.StartsWith("Title:", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
                line = line.Trim(' ', '"', '`', '\'', '*');
                if (line.Length > 72) line = line[..72];
                onReady(conv, line);
            }
        }
        catch (Exception ex)
        {
            AppPaths.Log($"Automatic title update failed: {ex.Message}", "Warning");
        }
        finally
        {
            cts.Dispose();
            if (TitleCts == cts) { TitleCts = null; TitleConv = null; }
            onDone();
        }
    }

    public void DisposeAll()
    {
        Active?.Cts.Cancel();
        Active?.Cts.Dispose();
        Active = null;
        TitleCts?.Cancel();
        TitleCts?.Dispose();
        TitleCts = null;
    }
}
