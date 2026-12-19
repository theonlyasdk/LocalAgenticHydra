// Manages async SSE reply streaming, incremental Markdown updates, and automatic title reveals.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using LocalModelChat.Chat;
using LocalModelChat.Core;
using LocalModelChat.Tools;

namespace LocalModelChat.Ui.Chat;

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
    public const string ToolSystemPrompt =
        "You are a concise, capable assistant running in Local Model Chat with real tools.\n" +
        "- Available tools: web_search, fetch_url, list_files, read_file, create_file, edit_file, delete_file.\n" +
        "- When the user asks for current events, facts, web lookups, URLs, or workspace file work, ALWAYS call the matching tool immediately — never say you lack web or file access.\n" +
        "- If web_search returns no results, retry once with a shorter or broader query before giving up.\n" +
        "- Summarize search results clearly with source titles and URLs. Read files before editing them.\n" +
        "- Be accurate and concise; never invent tool output.";

    public static (long SystemTokens, long ToolTokens) EstimatePromptOverhead(bool useTools)
    {
        if (!useTools) return (0, 0);
        var sys = (long)Math.Ceiling(Encoding.UTF8.GetByteCount(ToolSystemPrompt) / 4.0);
        var json = JsonSerializer.Serialize(ToolSchemas.BuildAll());
        var tools = (long)Math.Ceiling(Encoding.UTF8.GetByteCount(json) / 4.0);
        return (sys, tools);
    }
    public ActiveStream Active { get; private set; }
    public TitleRevealState Reveal { get; private set; }
    public CancellationTokenSource TitleCts { get; private set; }
    public Conversation TitleConv { get; private set; }

    public bool IsBusy => Active != null;
    public bool IsTitleWorking => TitleCts != null && !TitleCts.IsCancellationRequested;

    public void StartReply(ChatTarget target, Conversation conv, Func<string, string, bool> confirmTool = null)
    {
        CancelTitle();
        var toolFenceRx = new System.Text.RegularExpressions.Regex(@"```tool\s*\r?\n[\s\S]*?\r?\n```", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var msgs = conv.Messages.Select(m => new Dictionary<string, object>
        {
            ["role"] = m.Role,
            ["content"] = m.Role == "assistant" ? toolFenceRx.Replace(m.Content ?? "", "").Trim() : m.Content
        }).ToList();

        var useTools = App.Settings.EnableTools;
        var workspace = string.IsNullOrWhiteSpace(App.Settings.ToolsWorkspace)
            ? AppPaths.WorkspaceDir
            : App.Settings.ToolsWorkspace;
        var schemas = useTools ? ToolSchemas.BuildAll() : null;
        if (useTools && !msgs.Any(m => (string)m["role"] == "system"))
        {
            msgs.Insert(0, new Dictionary<string, object>
            {
                ["role"] = "system",
                ["content"] = ToolSystemPrompt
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
        for (var round = 0; round < WorkspaceGuard.MaxToolRounds; round++)
        {
            var req = new Dictionary<string, object>
            {
                ["model"] = target.Model,
                ["messages"] = msgs,
                ["stream"] = true,
                ["max_tokens"] = App.Settings.ReplyTokens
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
            if (double.TryParse(App.Settings.Temperature, NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
                req["temperature"] = temp;

            var body = ChatClient.BuildBody(req, target);
            var calls = schemas != null ? new List<ToolCall>() : null;
            var roundText = new StringBuilder();
            try
            {
                await ChatClient.StreamAsync(target, body, stream.Metrics, s =>
                {
                    roundText.Append(s);
                    stream.Queue.Enqueue(s);
                }, calls, ct, r =>
                {
                    ChatClient.ObservedThinkingModels.Add(target.Model ?? "");
                    ChatClient.ObservedThinkingModels.Add(target.Name ?? "");
                    stream.ReasoningQueue.Enqueue(r);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (round > 0)
            {
                // Feed follow-up stream errors back as a plain summary turn instead of stopping dead.
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["content"] = $"The previous tool follow-up failed with an error: {ex.Message}. Please explain briefly or try a simpler response."
                });
                schemas = null;
                continue;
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

            var validCalls = calls.Where(c => !string.IsNullOrWhiteSpace(c.Name)).ToList();
            if (validCalls.Count == 0) return;

            // Assign stable IDs once so assistant tool_calls and tool responses always match.
            foreach (var tc in validCalls)
            {
                if (string.IsNullOrEmpty(tc.Id)) tc.Id = $"call_{Guid.NewGuid():N}";
            }

            msgs.Add(new Dictionary<string, object>
            {
                ["role"] = "assistant",
                ["content"] = roundText.Length > 0 ? roundText.ToString() : "",
                ["tool_calls"] = validCalls.Select(c => new Dictionary<string, object>
                {
                    ["id"] = c.Id,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object>
                    {
                        ["name"] = c.Name,
                        ["arguments"] = EnsureValidJsonObject(c.Arguments)
                    }
                }).ToList()
            });

            lastToolRound = round;
            foreach (var tc in validCalls)
            {
                ct.ThrowIfCancellationRequested();
                ToolResult res;
                try
                {
                    res = await ChatTools.ExecuteAsync(tc, workspace, confirmTool, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    res = new ToolResult(tc.Id, tc.Name, $"Error executing {tc.Name}: {ex.Message}", false);
                }
                var modelContent = !res.Ok && res.Content.Contains("Expected end of string", StringComparison.OrdinalIgnoreCase)
                    ? $"{res.Content}\nHint: Your tool call JSON was truncated or malformed. Retry with shorter content or valid JSON arguments."
                    : res.Content;
                var argSummary = SummarizeToolArg(tc);
                var detail = SummarizeToolResult(res);
                var payload = JsonSerializer.Serialize(new
                {
                    name = tc.Name,
                    arg = argSummary,
                    status = res.Ok ? "ok" : "error",
                    detail
                });
                stream.Queue.Enqueue($"\n```tool\n{payload}\n```\n");
                msgs.Add(new Dictionary<string, object>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = res.CallId,
                    ["content"] = modelContent
                });
            }
        }
        stream.Queue.Enqueue($"\n\n> *Stopped after {WorkspaceGuard.MaxToolRounds} tool rounds (safety limit).*");
    }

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

    private static string SummarizeToolArg(ToolCall tc)
    {
        if (string.IsNullOrWhiteSpace(tc.Arguments)) return "";
        try
        {
            using var doc = JsonDocument.Parse(tc.Arguments);
            var r = doc.RootElement;
            foreach (var key in new[] { "query", "url", "path" })
            {
                if (r.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
                    return s.Length > 80 ? s[..77] + "..." : s;
            }
        }
        catch { /* Ignore malformed args JSON. */ }
        return "";
    }

    private static string SummarizeToolResult(ToolResult res)
    {
        if (string.IsNullOrWhiteSpace(res.Content)) return res.Ok ? "Done" : "Failed";
        if (res.Name == "web_search" && res.Ok)
        {
            if (res.Content.StartsWith("No search results", StringComparison.OrdinalIgnoreCase)) return "No results";
            var n = res.Content.Split('\n').Count(l => l.Length > 2 && char.IsDigit(l[0]) && l[1] == '.');
            return n == 1 ? "1 result" : $"{n} results";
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
        if (SystemParameters.ClientAreaAnimation && !job.Cts.IsCancellationRequested)
        {
            var weight = 1.0 - Math.Exp(-dt / 75.0);
            count = Math.Max(1, (int)Math.Ceiling(rem * weight));
            if (count < rem && char.IsHighSurrogate(job.Received[job.ShownLen + count - 1])) count++;
            if (!finished && count == rem && char.IsHighSurrogate(job.Received[^1])) count--;
        }
        if (count <= 0) return "";
        var text = job.Received.ToString(job.ShownLen, count);
        // Never drip a ```tool card character-by-character; flush the whole block at once.
        var fullRem = job.Received.ToString(job.ShownLen, rem);
        var toolStart = fullRem.IndexOf("```tool\n", StringComparison.Ordinal);
        if (toolStart >= 0 && toolStart < count)
        {
            var toolEnd = fullRem.IndexOf("\n```", toolStart + 8, StringComparison.Ordinal);
            if (toolEnd >= 0)
            {
                count = Math.Min(rem, toolEnd + 4);
                text = job.Received.ToString(job.ShownLen, count);
            }
            else if (!finished)
            {
                count = toolStart;
                if (count == 0) return "";
                text = job.Received.ToString(job.ShownLen, count);
            }
        }
        // Hold back incomplete Markdown links [label](url... until closing ')' or newline arrives.
        var forceLinkMd = false;
        if (!finished)
        {
            var combined = job.Shown.ToString() + text;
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
        _ = forceLinkMd;
        job.ShownLen += count;
        return text;
    }

    public void AppendVisibleText(string delta)
    {
        var job = Active;
        if (job?.Reply?.TextControl is not RichTextBox rtb) return;
        job.Shown.Append(delta);
        var elapsed = job.Clock.Elapsed.TotalMilliseconds;
        var forceMd = delta.Contains("```tool\n", StringComparison.Ordinal) || delta.Contains("](", StringComparison.Ordinal);
        if (forceMd || elapsed - job.LastMdMs >= 220.0)
        {
            var cLen = job.CommittedLen;
            var cBlk = job.CommittedBlocks;
            var prevAnim = MarkdownParser.AnimateToolCards;
            MarkdownParser.AnimateToolCards = true;
            try { MessageRenderer.UpdateTail(rtb.Document, job.Shown.ToString(), ref cLen, ref cBlk); }
            finally { MarkdownParser.AnimateToolCards = prevAnim; }
            job.CommittedLen = cLen;
            job.CommittedBlocks = cBlk;
            job.ActiveRun = null;
            job.LastMdMs = elapsed;
        }
        else
        {
            var doc = rtb.Document;
            var run = CreateFadeRun(delta);
            if (doc.Blocks.LastBlock is BlockUIContainer { Child: Border { Child: TextBlock codeTb } })
            {
                codeTb.Inlines.Add(run);
            }
            else
            {
                var last = doc.Blocks.Count > 0 ? doc.Blocks.LastBlock as Paragraph : null;
                if (last == null)
                {
                    last = new Paragraph { Margin = new Thickness(0) };
                    doc.Blocks.Add(last);
                }
                last.Inlines.Add(run);
            }
            job.ActiveRun = run;
        }
        job.Reply.CopyButton.IsEnabled = true;
    }

    private static Run CreateFadeRun(string delta)
    {
        var fg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEC, 0xF2, 0xFA)) { Opacity = 0 };
        var anim = new System.Windows.Media.Animation.DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(160)))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        fg.BeginAnimation(System.Windows.Media.Brush.OpacityProperty, anim);
        return new Run(delta) { Foreground = fg };
    }

    public void FinalizeControl(ReplyUiHandle reply, string content)
    {
        if (reply == null) return;
        var hasMd = MarkdownParser.HasMarkdown(content);
        if (!hasMd)
        {
            var plain = MessageRenderer.CreateMessageControl(content, true);
            reply.Surface.Children.RemoveAt(0);
            reply.Surface.Children.Insert(0, plain);
            reply.TextControl = plain;
            reply.Tag.Control = plain;
        }
        else if (reply.TextControl is RichTextBox rtb)
        {
            if (Active != null)
            {
                var cLen = Active.CommittedLen;
                var cBlk = Active.CommittedBlocks;
                MessageRenderer.UpdateTail(rtb.Document, content, ref cLen, ref cBlk);
                Active.CommittedLen = cLen;
                Active.CommittedBlocks = cBlk;
            }
            else rtb.Document = MessageRenderer.BuildDocument(content);
            rtb.MaxWidth = MarkdownParser.EstimateMaxWidth(content);
        }
    }

    public void ClearActive()
    {
        Active?.Cts.Dispose();
        Active = null;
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
