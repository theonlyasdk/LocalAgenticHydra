// Chat conversation, turn, token usage, prompt, and inference target models.
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace LocalAgenticHydra.Core;

public sealed class TurnUsage
{
    [JsonPropertyName("input")] public long? Input { get; set; }
    [JsonPropertyName("output")] public long? Output { get; set; }
    [JsonPropertyName("cached")] public long? Cached { get; set; }
    [JsonPropertyName("total")] public long? Total { get; set; }
}

public sealed class TurnToolStats
{
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("ok")] public int Ok { get; set; }
    [JsonPropertyName("failed")] public int Failed { get; set; }
    [JsonPropertyName("filesCreated")] public int FilesCreated { get; set; }
    [JsonPropertyName("filesEdited")] public int FilesEdited { get; set; }
}

public sealed class ChatTurn
{
    [JsonPropertyName("turnId")] public string TurnId { get; set; }
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("tokensPerSecond")] public double TokensPerSecond { get; set; }
    [JsonPropertyName("rateEstimated")] public bool RateEstimated { get; set; }
    [JsonPropertyName("modelShortName")] public string ModelShortName { get; set; }
    [JsonPropertyName("modelName")] public string ModelName { get; set; }
    [JsonPropertyName("provider")] public string Provider { get; set; }
    [JsonPropertyName("runtimeBrand")] public string RuntimeBrand { get; set; }
    [JsonPropertyName("usage")] public TurnUsage Usage { get; set; }
    [JsonPropertyName("contextLimit")] public long? ContextLimit { get; set; }
    [JsonPropertyName("contextSource")] public string ContextSource { get; set; }
    [JsonPropertyName("reasoning")] public string Reasoning { get; set; }
    [JsonPropertyName("thoughtSeconds")] public double ThoughtSeconds { get; set; }
    [JsonPropertyName("elapsedSeconds")] public double ElapsedSeconds { get; set; }
    [JsonPropertyName("toolStats")] public TurnToolStats ToolStats { get; set; }
    [JsonPropertyName("truncatedByLength")] public bool TruncatedByLength { get; set; }
    [JsonPropertyName("hiddenContext")] public string HiddenContext { get; set; }
}

public sealed class Conversation : INotifyPropertyChanged
{
    private bool _isGenerating;
    private bool _pinned;
    public event PropertyChangedEventHandler PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "New chat";
    public string TitleMode { get; set; } = "pending";
    public string UpdatedAt { get; set; } = "";
    public string Draft { get; set; } = "";
    public string ParentConversationId { get; set; }
    public string SystemPrompt { get; set; }
    public string TemperatureOverride { get; set; }
    public int? MaxTokensOverride { get; set; }
    public string CompactedSummary { get; set; }
    public int CompactedUpToIndex { get; set; }
    public List<ChatTurn> Messages { get; set; } = new();

    public bool Pinned
    {
        get => _pinned;
        set
        {
            if (_pinned == value) return;
            _pinned = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Pinned)));
        }
    }

    [JsonIgnore]
    public bool IsGenerating
    {
        get => _isGenerating;
        set
        {
            if (_isGenerating == value) return;
            _isGenerating = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGenerating)));
        }
    }

    [JsonIgnore]
    public string GroupLabel
    {
        get
        {
            if (Pinned) return "Pinned";
            DateTimeOffset? ts = null;
            if (DateTimeOffset.TryParse(UpdatedAt, out var u)) ts = u;
            else if (Messages.Count > 0 && DateTimeOffset.TryParse(Messages[^1].CreatedAt, out var m)) ts = m;
            if (!ts.HasValue) return "Older";
            var d = ts.Value.ToLocalTime().Date;
            var today = DateTime.Today;
            if (d >= today) return "Today";
            if (d >= today.AddDays(-1)) return "Yesterday";
            if (d >= today.AddDays(-7)) return "Previous 7 Days";
            return "Older";
        }
    }
}

public sealed class PromptItem
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class ChatTarget
{
    public string Url { get; set; } = "";
    public string Model { get; set; } = "";
    public string Name { get; set; } = "";
    public string Secret { get; set; } = "";
    public string Key { get; set; } = "";
    public bool IsLocal { get; set; }
    public string Provider { get; set; } = "Local";
    public long? ContextLimit { get; set; }
    public string ContextSource { get; set; } = "";
}
