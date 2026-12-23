// Conversation token usage rollup, short model naming, and provider speed samples.
using System.Text;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Chat;

public sealed class UsageRollup
{
    public int Replies { get; set; }
    public int Reported { get; set; }
    public long Bytes { get; set; }
    public int ToolCalls { get; set; }
    public int ToolFailed { get; set; }
    public int FilesCreated { get; set; }
    public int FilesEdited { get; set; }
    public double AvgTokensPerSecond { get; set; }
    public double TotalElapsedSeconds { get; set; }
    public ChatTurn Latest { get; set; }
    public Dictionary<string, long> Sums { get; } = new() { ["total"] = 0, ["input"] = 0, ["output"] = 0, ["cached"] = 0 };
    public Dictionary<string, int> Counts { get; } = new() { ["total"] = 0, ["input"] = 0, ["output"] = 0, ["cached"] = 0 };
}

public static class ChatUsage
{
    private static readonly Regex SlashSuffixRx = new(@"\s+/\s+.*$", RegexOptions.Compiled);
    private static readonly Regex OrgPrefixRx = new(@"^[^\s/]+/", RegexOptions.Compiled);
    private static readonly Regex GgufExtRx = new(@"\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QuantTailRx = new(@"[-_ .](?:i?q[1-8](?:[_-][a-z0-9]+)*|nvfp4|nvfp|mxfp4|tq[12]_0|bf16|f16|f32)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ChatTurn GetLatestAssistant(Conversation chat)
    {
        var msgs = chat?.Messages;
        if (msgs == null) return null;
        for (var i = msgs.Count - 1; i >= 0; i--)
            if (msgs[i].Role == "assistant") return msgs[i];
        return null;
    }

    public static UsageRollup Compute(Conversation chat)
    {
        var r = new UsageRollup();
        if (chat?.Messages == null) return r;
        double tpsSum = 0;
        var tpsCount = 0;
        foreach (var turn in chat.Messages)
        {
            r.Bytes += Encoding.UTF8.GetByteCount(turn.Content ?? "");
            if (turn.Role != "assistant") continue;
            r.Replies++;
            r.Latest = turn;
            if (turn.ElapsedSeconds > 0) r.TotalElapsedSeconds += turn.ElapsedSeconds;
            if (turn.TokensPerSecond > 0) { tpsSum += turn.TokensPerSecond; tpsCount++; }
            if (turn.ToolStats != null)
            {
                r.ToolCalls += turn.ToolStats.Total;
                r.ToolFailed += turn.ToolStats.Failed;
                r.FilesCreated += turn.ToolStats.FilesCreated;
                r.FilesEdited += turn.ToolStats.FilesEdited;
            }
            if (turn.Usage == null) continue;
            var any = false;
            AddField(r, "total", turn.Usage.Total, ref any);
            AddField(r, "input", turn.Usage.Input, ref any);
            AddField(r, "output", turn.Usage.Output, ref any);
            AddField(r, "cached", turn.Usage.Cached, ref any);
            if (any) r.Reported++;
        }
        if (tpsCount > 0) r.AvgTokensPerSecond = tpsSum / tpsCount;
        return r;
    }

    public static string ShortModelName(ChatTarget target)
    {
        var raw = target.IsLocal ? target.Name : target.Model;
        var parts = (raw ?? "").Split(" / ", StringSplitOptions.RemoveEmptyEntries);
        var disp = parts.Length >= 3 ? parts[1]
            : parts.Length == 2 ? (QuantTailRx.IsMatch("." + parts[1]) ? parts[0] : parts[1])
            : raw ?? "";
        disp = OrgPrefixRx.Replace(disp, "");
        disp = GgufExtRx.Replace(disp, "");
        disp = QuantTailRx.Replace(disp, "");
        if (string.IsNullOrEmpty(disp)) disp = target.Model ?? "";
        return disp.Length > 42 ? disp[..39] + "..." : disp;
    }

    public static Dictionary<string, ChatTurn> LoadProviderSamples(string path = null)
    {
        var res = new Dictionary<string, ChatTurn>(StringComparer.OrdinalIgnoreCase);
        var (chats, _, _) = ChatStore.Load(path);
        foreach (var chat in chats)
        {
            foreach (var m in chat.Messages)
            {
                if (string.IsNullOrEmpty(m.Provider) || m.TokensPerSecond <= 0 || string.IsNullOrEmpty(m.CreatedAt))
                    continue;
                if (!DateTimeOffset.TryParse(m.CreatedAt, out var dt)) continue;
                if (!res.TryGetValue(m.Provider, out var prev) ||
                    !DateTimeOffset.TryParse(prev.CreatedAt, out var prevDt) || dt > prevDt)
                    res[m.Provider] = m;
            }
        }
        return res;
    }

    private static void AddField(UsageRollup r, string key, long? val, ref bool any)
    {
        if (!val.HasValue) return;
        r.Sums[key] += val.Value;
        r.Counts[key]++;
        any = true;
    }
}
