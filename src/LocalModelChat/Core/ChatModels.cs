// Chat conversation, turn, token usage, prompt, and inference target models.
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace LocalModelChat.Core;

public sealed class TurnUsage
{
    [JsonPropertyName("input")] public long? Input { get; set; }
    [JsonPropertyName("output")] public long? Output { get; set; }
    [JsonPropertyName("cached")] public long? Cached { get; set; }
    [JsonPropertyName("total")] public long? Total { get; set; }
}

public sealed class ChatTurn
{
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
}

public sealed class Conversation : INotifyPropertyChanged
{
    private bool _isGenerating;
    public event PropertyChangedEventHandler PropertyChanged;

    public string Title { get; set; } = "New chat";
    public string TitleMode { get; set; } = "pending";
    public List<ChatTurn> Messages { get; set; } = new();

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
