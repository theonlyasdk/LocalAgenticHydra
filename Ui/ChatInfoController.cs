// Updates the chat info panel, token usage rollup, context ring arc, and context popup.
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class ChatInfoController
{
    private readonly ChatWindow _win;
    private readonly Func<ChatTarget> _getTarget;
    private readonly Func<string> _getBrand;

    public ChatInfoController(ChatWindow win, Func<ChatTarget> getTarget, Func<string> getBrand)
    {
        _win = win;
        _getTarget = getTarget;
        _getBrand = getBrand;
    }

    public void SetVisible(bool visible)
    {
        _win.ChatInfoPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _win.ChatInfoButton.Background = visible ? MarkdownParser.GetBrush("#314B65") : Brushes.Transparent;
        _win.ChatInfoButton.ToolTip = visible ? "Hide chat information" : "Chat information";
        if (visible)
        {
            Update(_win.CurrentConversation);
            Animations.Ease(_win.ChatInfoMove, TranslateTransform.XProperty, 14, 0, 170);
            Animations.Ease(_win.ChatInfoPanel, UIElement.OpacityProperty, 0, 1.0, 170);
        }
    }

    public void Update(Conversation chat)
    {
        var count = chat?.Messages.Count ?? 0;
        _win.ChatInfoTitle.Text = chat?.Title ?? "New chat";
        _win.ChatInfoCount.Text = count == 1 ? "1 message" : $"{count} messages";
        UpdateUsage(chat);

        ChatTurn lastReply = null;
        if (chat != null)
        {
            for (var i = chat.Messages.Count - 1; i >= 0; i--)
            {
                if (chat.Messages[i].Role == "assistant" && !string.IsNullOrEmpty(chat.Messages[i].ModelName))
                {
                    lastReply = chat.Messages[i];
                    break;
                }
            }
        }
        if (lastReply != null)
        {
            _win.ChatInfoModel.Text = !string.IsNullOrEmpty(lastReply.ModelShortName) ? lastReply.ModelShortName : lastReply.ModelName;
            var brand = !string.IsNullOrEmpty(lastReply.RuntimeBrand) ? lastReply.RuntimeBrand : _getBrand();
            _win.ChatInfoProvider.Text = lastReply.Provider == "Local" ? $"Local Agentic Hydra local {brand}"
                : !string.IsNullOrEmpty(lastReply.Provider) ? lastReply.Provider : "Provider unavailable";
        }
        else
        {
            _win.ChatInfoModel.Text = "No model recorded";
            _win.ChatInfoProvider.Text = "No provider recorded";
        }

        DateTimeOffset? first = null, last = null;
        if (chat != null)
        {
            foreach (var t in chat.Messages)
            {
                if (DateTimeOffset.TryParse(t.CreatedAt, out var dt))
                {
                    first ??= dt;
                    last = dt;
                }
            }
        }
        if (first.HasValue && last.HasValue)
        {
            var s = first.Value.ToLocalTime().ToString("g");
            var e = last.Value.ToLocalTime().ToString("g");
            _win.ChatInfoDates.Text = s == e ? s : $"From {s}\nTo {e}";
        }
        else _win.ChatInfoDates.Text = "No timestamps recorded";

        _win.ChatInfoSysPrompt.Text = chat?.SystemPrompt ?? "";
        _win.ChatInfoTempOverride.Text = chat?.TemperatureOverride ?? "";
        _win.ChatInfoMaxTokOverride.Text = chat?.MaxTokensOverride?.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    private void UpdateUsage(Conversation chat)
    {
        var sum = ChatUsage.Compute(chat);
        _win.ChatInfoSize.Text = sum.Bytes >= 1 << 20 ? $"Chat text: {sum.Bytes / (double)(1 << 20):N2} MiB"
            : sum.Bytes >= 1 << 10 ? $"Chat text: {sum.Bytes / (double)(1 << 10):N1} KiB"
            : $"Chat text: {sum.Bytes:N0} B";

        var targets = new (string Key, System.Windows.Controls.TextBlock Box)[]
        {
            ("total", _win.ChatInfoTotalTokens),
            ("input", _win.ChatInfoInputTokens),
            ("output", _win.ChatInfoOutputTokens),
            ("cached", _win.ChatInfoCachedTokens)
        };
        foreach (var (k, box) in targets)
        {
            if (sum.Counts[k] == 0) box.Text = "Unavailable";
            else
            {
                var v = $"{sum.Sums[k]:N0}";
                box.Text = sum.Counts[k] < sum.Replies ? $"{v} (partial)" : v;
            }
        }

        _win.ChatInfoTokenCoverage.Text = sum.Reported > 0
            ? $"Server usage from {sum.Reported} of {sum.Replies} replies. Input can include repeated history. Cached tokens are part of input."
            : "The server has not reported token usage for these replies.";

        var statsParts = new List<string>();
        if (sum.ToolCalls > 0)
            statsParts.Add($"{sum.ToolCalls} tool calls ({sum.ToolFailed} failed)");
        if (sum.FilesCreated > 0 || sum.FilesEdited > 0)
            statsParts.Add($"{sum.FilesCreated} created, {sum.FilesEdited} edited");
        if (sum.AvgTokensPerSecond > 0)
            statsParts.Add($"avg {sum.AvgTokensPerSecond:0.0} tok/s");
        if (sum.TotalElapsedSeconds > 0)
            statsParts.Add($"{sum.TotalElapsedSeconds:0.0}s total");
        _win.ChatInfoToolsSummary.Text = statsParts.Count > 0 ? string.Join(" · ", statsParts) : "No tool calls yet.";

        var (used, limit, configured) = UpdateContext(chat, sum.Latest);

        var showMeter = limit > 0 && used.HasValue;
        _win.ChatInfoContextMeter.Visibility = showMeter ? Visibility.Visible : Visibility.Collapsed;
        if (showMeter) _win.ChatInfoContextMeter.Value = Math.Min(100, 100.0 * used.Value / limit.Value);

        var ctx = showMeter ? $"Last request: {used.Value:N0} / {limit.Value:N0} tokens"
            : limit > 0 ? $"Window: {limit.Value:N0} tokens"
            : used.HasValue ? $"Last request: {used.Value:N0} tokens. Window unavailable."
            : "Context window unavailable.";
        if (limit > 0 && configured) ctx += " (configured)";
        _win.ChatInfoContext.Text = ctx;
    }

    public void UpdateContext(Conversation chat) => UpdateContext(chat, ChatUsage.GetLatestAssistant(chat));

    private (long? Used, long? Limit, bool Configured) UpdateContext(Conversation chat, ChatTurn recent)
    {
        var limit = recent?.ContextLimit;
        var configured = recent?.ContextSource == "configured";
        if (recent == null)
        {
            var act = _getTarget();
            limit = act?.ContextLimit;
            configured = act?.ContextSource == "configured";
        }
        var used = recent?.Usage?.Total;
        UpdateContextRing(used, limit, recent?.Usage);
        return (used, limit, configured);
    }

    private void UpdateContextRing(long? used, long? limit, TurnUsage usage)
    {
        var hasLim = limit > 0;
        var hasUsed = used.HasValue;
        var ratio = hasLim && hasUsed ? Math.Max(0.0, Math.Min(1.0, (double)used.Value / limit.Value)) : 0.0;

        if (ratio <= 0) _win.ChatContextArc.Data = null;
        else if (ratio >= 0.999) _win.ChatContextArc.Data = Geometry.Parse("M 8.5,1 A 7.5,7.5 0 1 1 8.49,1 Z");
        else
        {
            var ang = 2.0 * Math.PI * ratio - Math.PI / 2.0;
            var x = (8.5 + 7.5 * Math.Cos(ang)).ToString("0.###", CultureInfo.InvariantCulture);
            var y = (8.5 + 7.5 * Math.Sin(ang)).ToString("0.###", CultureInfo.InvariantCulture);
            var large = ratio > 0.5 ? 1 : 0;
            _win.ChatContextArc.Data = Geometry.Parse($"M 8.5,1 A 7.5,7.5 0 {large} 1 {x},{y}");
        }
        _win.ChatContextArc.Stroke = MarkdownParser.GetBrush(
            ratio >= 0.9 ? "#E66A6A" : ratio >= 0.75 ? "#E8B84B" : "#6EB5FF");

        if (hasLim && hasUsed)
        {
            var pct = 100.0 * used.Value / limit.Value;
            _win.ChatContextButton.ToolTip = $"Context usage: {used.Value:N0} / {limit.Value:N0} tokens ({pct:N1}%)";
            _win.ChatContextPopupSummary.Text = $"{used.Value:N0} / {limit.Value:N0} tokens ({pct:N1}%)";
        }
        else if (hasLim)
        {
            _win.ChatContextButton.ToolTip = $"Context window: {limit.Value:N0} tokens (no requests yet)";
            _win.ChatContextPopupSummary.Text = $"Window: {limit.Value:N0} tokens (no requests yet)";
        }
        else if (hasUsed)
        {
            _win.ChatContextButton.ToolTip = $"Context usage: {used.Value:N0} tokens (window unavailable)";
            _win.ChatContextPopupSummary.Text = $"{used.Value:N0} tokens used (window unavailable)";
        }
        else
        {
            _win.ChatContextButton.ToolTip = "Context window unavailable";
            _win.ChatContextPopupSummary.Text = "Context window unavailable.";
        }

        var inp = usage?.Input ?? 0;
        var cached = usage?.Cached != null ? Math.Min(inp, usage.Cached.Value) : 0;
        var uncached = Math.Max(0, inp - cached);
        var outp = usage?.Output ?? 0;
        var free = hasLim ? Math.Max(0, limit.Value - uncached - cached - outp) : 0;

        _win.ChatContextUncachedText.Text = hasUsed ? $"{uncached:N0}" : "—";
        _win.ChatContextCachedText.Text = hasUsed ? $"{cached:N0}" : "—";
        _win.ChatContextOutputText.Text = hasUsed ? $"{outp:N0}" : "—";
        _win.ChatContextFreeText.Text = hasLim ? $"{free:N0}" : "—";

        _win.ChatContextColInput.Width = new GridLength(uncached, GridUnitType.Star);
        _win.ChatContextColCached.Width = new GridLength(cached, GridUnitType.Star);
        _win.ChatContextColOutput.Width = new GridLength(outp, GridUnitType.Star);
        _win.ChatContextColFree.Width = new GridLength(hasLim ? free : hasUsed ? 0 : 1, GridUnitType.Star);

        var (sysEst, toolEst) = ChatStreamingController.EstimatePromptOverhead(App.Settings.EnableTools, App.Settings.ToolProfile, App.Settings.EnableShellTool);
        var showOverhead = sysEst > 0 || toolEst > 0;
        var overheadVis = showOverhead ? Visibility.Visible : Visibility.Collapsed;
        _win.ChatContextOverheadDivider.Visibility = overheadVis;
        _win.ChatContextOverheadGrid.Visibility = overheadVis;
        _win.ChatContextOverheadNote.Visibility = overheadVis;
        if (showOverhead)
        {
            _win.ChatContextSystemText.Text = $"~{sysEst:N0}";
            _win.ChatContextToolsText.Text = $"~{toolEst:N0}";
        }
    }
}
