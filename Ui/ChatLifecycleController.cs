// Conversation lifecycle helpers: regenerate reply, edit & resend user turn, and fork branch.
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Ui.Chat;

public static class ChatLifecycleController
{
    public static Conversation ForkFromTurn(Conversation src, int inclusiveTurnIdx)
    {
        if (src == null || src.Messages.Count == 0) return null;
        var count = Math.Clamp(inclusiveTurnIdx + 1, 1, src.Messages.Count);
        var branch = new Conversation
        {
            Title = src.Title.EndsWith("(branch)", StringComparison.OrdinalIgnoreCase)
                ? src.Title
                : $"{src.Title} (branch)",
            TitleMode = "manual",
            ParentConversationId = src.Id,
            SystemPrompt = src.SystemPrompt,
            TemperatureOverride = src.TemperatureOverride,
            MaxTokensOverride = src.MaxTokensOverride,
            UpdatedAt = DateTimeOffset.Now.ToString("o"),
            Messages = src.Messages.Take(count).Select(CloneTurn).ToList()
        };
        if (src.CompactedUpToIndex > 0 && src.CompactedUpToIndex <= count)
        {
            branch.CompactedSummary = src.CompactedSummary;
            branch.CompactedUpToIndex = src.CompactedUpToIndex;
        }
        return branch;
    }

    public static bool PrepareRegenerate(Conversation conv, int assistantTurnIdx)
    {
        if (conv == null || assistantTurnIdx < 0 || assistantTurnIdx >= conv.Messages.Count) return false;
        if (conv.Messages[assistantTurnIdx].Role != "assistant") return false;
        // Remove the target reply and anything after it so history stays coherent.
        conv.Messages.RemoveRange(assistantTurnIdx, conv.Messages.Count - assistantTurnIdx);
        if (conv.CompactedUpToIndex > conv.Messages.Count)
        {
            conv.CompactedUpToIndex = 0;
            conv.CompactedSummary = null;
        }
        conv.UpdatedAt = DateTimeOffset.Now.ToString("o");
        return conv.Messages.Count > 0 && conv.Messages[^1].Role == "user";
    }

    public static bool PrepareEditUserTurn(Conversation conv, int userTurnIdx, string newText)
    {
        if (conv == null || userTurnIdx < 0 || userTurnIdx >= conv.Messages.Count) return false;
        if (conv.Messages[userTurnIdx].Role != "user" || string.IsNullOrWhiteSpace(newText)) return false;
        conv.Messages[userTurnIdx].Content = newText.Trim();
        conv.Messages[userTurnIdx].CreatedAt = DateTimeOffset.Now.ToString("o");
        if (userTurnIdx + 1 < conv.Messages.Count)
            conv.Messages.RemoveRange(userTurnIdx + 1, conv.Messages.Count - (userTurnIdx + 1));
        if (conv.CompactedUpToIndex > userTurnIdx)
        {
            conv.CompactedUpToIndex = 0;
            conv.CompactedSummary = null;
        }
        conv.UpdatedAt = DateTimeOffset.Now.ToString("o");
        return true;
    }

    public static List<int> FindMatchingTurnIndices(Conversation conv, string query)
    {
        if (conv == null || string.IsNullOrWhiteSpace(query)) return [];
        var q = query.Trim();
        var hits = new List<int>();
        for (var i = 0; i < conv.Messages.Count; i++)
        {
            var t = conv.Messages[i];
            if ((t.Content?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ||
                (t.Reasoning?.Contains(q, StringComparison.OrdinalIgnoreCase) == true))
                hits.Add(i);
        }
        return hits;
    }

    public static ChatTurn CloneTurn(ChatTurn t) => new()
    {
        TurnId = Guid.NewGuid().ToString("N"),
        Role = t.Role,
        Content = t.Content,
        CreatedAt = t.CreatedAt,
        TokensPerSecond = t.TokensPerSecond,
        RateEstimated = t.RateEstimated,
        ModelShortName = t.ModelShortName,
        ModelName = t.ModelName,
        Provider = t.Provider,
        RuntimeBrand = t.RuntimeBrand,
        Usage = t.Usage == null ? null : new TurnUsage { Input = t.Usage.Input, Output = t.Usage.Output, Cached = t.Usage.Cached, Total = t.Usage.Total },
        ContextLimit = t.ContextLimit,
        ContextSource = t.ContextSource,
        Reasoning = t.Reasoning,
        ThoughtSeconds = t.ThoughtSeconds,
        ElapsedSeconds = t.ElapsedSeconds,
        HiddenContext = t.HiddenContext,
        TruncatedByLength = t.TruncatedByLength,
        ToolStats = t.ToolStats == null ? null : new TurnToolStats
        {
            Total = t.ToolStats.Total, Ok = t.ToolStats.Ok, Failed = t.ToolStats.Failed,
            FilesCreated = t.ToolStats.FilesCreated, FilesEdited = t.ToolStats.FilesEdited
        }
    };
}
