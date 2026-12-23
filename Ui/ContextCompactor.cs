// Summarizes older conversation turns into CompactedSummary to stay within context limits.
using System.Text;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Ui.Chat;

public static class ContextCompactor
{
    public const int KeepRecentMessages = 4;

    public static bool NeedsCompaction(ChatTurn latestAssistant, double threshold = 0.85)
    {
        if (latestAssistant?.ContextLimit is not > 0 || latestAssistant.Usage?.Total is not > 0)
            return false;
        return (double)latestAssistant.Usage.Total.Value / latestAssistant.ContextLimit.Value >= threshold;
    }

    public static async Task<(bool Ok, string Summary, int CompactedCount, string Error)> CompactAsync(
        Conversation conv,
        ChatTarget target,
        CancellationToken ct)
    {
        if (conv == null || target == null) return (false, "", 0, "No active conversation or model.");
        var keep = Math.Min(KeepRecentMessages, conv.Messages.Count);
        var cut = conv.Messages.Count - keep;
        if (cut <= 0 || cut <= conv.CompactedUpToIndex)
            return (false, "", 0, "Not enough older messages to compact.");

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(conv.CompactedSummary))
            sb.AppendLine("Existing summary:\n" + conv.CompactedSummary.Trim()).AppendLine();
        sb.AppendLine("Messages to fold into the summary:");
        for (var i = conv.CompactedUpToIndex; i < cut; i++)
        {
            var m = conv.Messages[i];
            var body = m.Role == "assistant" ? ChatStreamingController.StripToolAndThoughtFences(m.Content) : m.Content;
            if (body.Length > 1500) body = body[..1500] + " ...";
            sb.AppendLine($"[{m.Role.ToUpperInvariant()}]: {body}");
        }

        var req = new Dictionary<string, object>
        {
            ["model"] = target.Model,
            ["stream"] = false,
            ["max_tokens"] = 512,
            ["temperature"] = 0.1,
            ["messages"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["role"] = "system",
                    ["content"] = "Summarize the conversation into concise bullet points preserving key facts, file names, decisions, errors, and open tasks. Do not invent details."
                },
                new Dictionary<string, object>
                {
                    ["role"] = "user",
                    ["content"] = sb.ToString()
                }
            }
        };
        if (target.IsLocal)
            req["chat_template_kwargs"] = new Dictionary<string, object> { ["enable_thinking"] = false };

        try
        {
            var outBuf = new StringBuilder();
            var body = ChatClient.BuildBody(req, target);
            await ChatClient.StreamAsync(target, body, new CompletionMetrics(), s => outBuf.Append(s), ct).ConfigureAwait(false);
            var summary = outBuf.ToString().Trim();
            if (summary.Length == 0) return (false, "", 0, "Model returned an empty summary.");
            return (true, summary, cut, "");
        }
        catch (Exception ex)
        {
            return (false, "", 0, ex.Message);
        }
    }
}
