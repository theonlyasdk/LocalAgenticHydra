// Manages async SSE reply streaming, incremental Markdown updates, and automatic title reveals.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using LocalModelChat.Chat;
using LocalModelChat.Core;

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
    public CancellationTokenSource Cts { get; } = new();
    public CompletionMetrics Metrics { get; } = new();
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public StringBuilder Received { get; } = new();
    public StringBuilder Shown { get; } = new();
    public Task Task { get; set; }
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
    public ActiveStream Active { get; private set; }
    public TitleRevealState Reveal { get; private set; }
    public CancellationTokenSource TitleCts { get; private set; }
    public Conversation TitleConv { get; private set; }

    public bool IsBusy => Active != null;
    public bool IsTitleWorking => TitleCts != null && !TitleCts.IsCancellationRequested;

    public void StartReply(ChatTarget target, Conversation conv)
    {
        CancelTitle();
        var msgs = conv.Messages.Select(m => new Dictionary<string, object>
        {
            ["role"] = m.Role,
            ["content"] = m.Content
        }).ToList();

        var req = new Dictionary<string, object>
        {
            ["model"] = target.Model,
            ["messages"] = msgs,
            ["stream"] = true,
            ["max_tokens"] = App.Settings.ReplyTokens
        };
        if (double.TryParse(App.Settings.Temperature, NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
            req["temperature"] = temp;

        var body = ChatClient.BuildBody(req, target);
        var stream = new ActiveStream { Target = target };
        stream.Task = Task.Run(() => ChatClient.StreamAsync(target, body, stream.Metrics, s => stream.Queue.Enqueue(s), stream.Cts.Token));
        Active = stream;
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
        job.ShownLen += count;
        return text;
    }

    public void AppendVisibleText(string delta)
    {
        var job = Active;
        if (job?.Reply?.TextControl is not RichTextBox rtb) return;
        job.Shown.Append(delta);
        var elapsed = job.Clock.Elapsed.TotalMilliseconds;
        if (elapsed - job.LastMdMs >= 100.0)
        {
            var cLen = job.CommittedLen;
            var cBlk = job.CommittedBlocks;
            MessageRenderer.UpdateTail(rtb.Document, job.Shown.ToString(), ref cLen, ref cBlk);
            job.CommittedLen = cLen;
            job.CommittedBlocks = cBlk;
            job.ActiveRun = null;
            job.LastMdMs = elapsed;
        }
        else
        {
            var doc = rtb.Document;
            var last = doc.Blocks.Count > 0 ? doc.Blocks.LastBlock as Paragraph : null;
            if (last == null)
            {
                last = new Paragraph { Margin = new Thickness(0) };
                doc.Blocks.Add(last);
            }
            if (job.ActiveRun == null)
            {
                job.ActiveRun = new Run(delta);
                last.Inlines.Add(job.ActiveRun);
            }
            else job.ActiveRun.Text += delta;
        }
        job.Reply.CopyButton.IsEnabled = true;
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
