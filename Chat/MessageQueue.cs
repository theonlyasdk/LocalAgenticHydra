// Pure per-conversation FIFO message queue model for follow-up prompts sent while generating.
namespace LocalAgenticHydra.Chat;

public sealed record QueuedMessage(
    string Id,
    string Text,
    string HiddenContext = null,
    string DisplayNote = null,
    DateTimeOffset CreatedAt = default)
{
    public string PreviewText =>
        string.Join(" ", (Text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
}

public sealed class MessageQueue
{
    private readonly Dictionary<string, List<QueuedMessage>> _queues = new(StringComparer.Ordinal);

    public IReadOnlyList<QueuedMessage> GetItems(string convId) =>
        !string.IsNullOrEmpty(convId) && _queues.TryGetValue(convId, out var list) ? list : [];

    public int Count(string convId) =>
        !string.IsNullOrEmpty(convId) && _queues.TryGetValue(convId, out var list) ? list.Count : 0;

    public QueuedMessage Enqueue(string convId, string text, string hiddenContext = null, string displayNote = null)
    {
        if (string.IsNullOrEmpty(convId)) return null;
        var trimmed = (text ?? "").Trim();
        var hasAtt = !string.IsNullOrEmpty(hiddenContext);
        if (trimmed.Length == 0 && !hasAtt) return null;
        if (trimmed.Length == 0) trimmed = $"Review attached file(s): {displayNote}";

        var item = new QueuedMessage(
            $"q_{Guid.NewGuid():N}",
            trimmed,
            string.IsNullOrEmpty(hiddenContext) ? null : hiddenContext,
            string.IsNullOrEmpty(displayNote) ? null : displayNote,
            DateTimeOffset.Now);
        if (!_queues.TryGetValue(convId, out var list))
        {
            list = [];
            _queues[convId] = list;
        }
        list.Add(item);
        return item;
    }

    public QueuedMessage Dequeue(string convId)
    {
        if (string.IsNullOrEmpty(convId) || !_queues.TryGetValue(convId, out var list) || list.Count == 0)
            return null;
        var first = list[0];
        list.RemoveAt(0);
        if (list.Count == 0) _queues.Remove(convId);
        return first;
    }

    public QueuedMessage TakeById(string convId, string id)
    {
        if (string.IsNullOrEmpty(convId) || string.IsNullOrEmpty(id) || !_queues.TryGetValue(convId, out var list))
            return null;
        var idx = list.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (idx < 0) return null;
        var item = list[idx];
        list.RemoveAt(idx);
        if (list.Count == 0) _queues.Remove(convId);
        return item;
    }

    public bool Remove(string convId, string id) => TakeById(convId, id) != null;

    public bool MoveToFront(string convId, string id)
    {
        if (string.IsNullOrEmpty(convId) || string.IsNullOrEmpty(id) || !_queues.TryGetValue(convId, out var list))
            return false;
        var idx = list.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;
        if (idx == 0) return true;
        var item = list[idx];
        list.RemoveAt(idx);
        list.Insert(0, item);
        return true;
    }

    public bool ReplaceText(string convId, string id, string newText)
    {
        if (string.IsNullOrEmpty(convId) || string.IsNullOrEmpty(id) || !_queues.TryGetValue(convId, out var list))
            return false;
        var trimmed = (newText ?? "").Trim();
        if (trimmed.Length == 0) return false;
        var idx = list.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;
        list[idx] = list[idx] with { Text = trimmed };
        return true;
    }

    public void Clear(string convId)
    {
        if (!string.IsNullOrEmpty(convId)) _queues.Remove(convId);
    }
}
