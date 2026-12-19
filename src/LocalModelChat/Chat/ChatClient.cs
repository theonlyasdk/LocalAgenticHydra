// Async SSE and JSON OpenAI-compatible chat completion client with usage/timings metrics.
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalModelChat.Core;
using LocalModelChat.Tools;

namespace LocalModelChat.Chat;

public sealed class CompletionMetrics
{
    public double TokensPerSecond { get; set; }
    public long? InputTokens { get; set; }
    public long? CompletionTokens { get; set; }
    public long? TotalTokens { get; set; }
    public long? CachedTokens { get; set; }
}

public static class ChatClient
{
    public static string BuildBody(Dictionary<string, object> req, ChatTarget target)
    {
        var payload = new Dictionary<string, object>(req);
        var info = ProviderCatalog.Get(target.Provider);
        if (!string.IsNullOrEmpty(info.TokenLimit) && payload.TryGetValue("max_tokens", out var mt))
        {
            payload[info.TokenLimit] = mt;
            payload.Remove("max_tokens");
        }
        var stream = payload.TryGetValue("stream", out var sv) && sv is true;
        if (stream && (target.IsLocal || info.StreamUsage ||
            target.Provider is "Ollama" or "vLLM" or "llama.cpp server" or "Lemonade"))
        {
            payload["stream_options"] = new Dictionary<string, object> { ["include_usage"] = true };
        }
        return JsonSerializer.Serialize(payload);
    }

    public static Task StreamAsync(ChatTarget target, string body, CompletionMetrics metrics,
        Action<string> onChunk, CancellationToken ct) =>
        StreamAsync(target, body, metrics, onChunk, null, ct);

    public static readonly HashSet<string> ObservedThinkingModels = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsThinkingModel(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (ObservedThinkingModels.Contains(name)) return true;
        var s = name.ToLowerInvariant();
        return s.Contains("qwen3") || s.Contains("deepseek-r1") || s.Contains("qwq") ||
               s.Contains("thinking") || s.Contains("reasoner") || s.Contains("reasoning") ||
               s.Contains("minicpm") || s.Contains("ornith") || s.Contains("gemma-4") || s.Contains("gemma4") ||
               s.Contains("gpt-oss") || s.Contains("glm-4") || s.Contains("glm4") ||
               s.Contains("r1-") || s.Contains("r1:") || s.Contains("o1-") || s.Contains("o3-") || s.Contains("o4-");
    }

    public static async Task StreamAsync(ChatTarget target, string body, CompletionMetrics metrics,
        Action<string> onChunk, List<ToolCall> toolCalls, CancellationToken ct, Action<string> onReasoning = null)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = !new Uri($"{target.Url}/chat/completions").IsLoopback
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
        var key = !string.IsNullOrEmpty(target.Secret) ? SettingsStore.UnprotectSecret(target.Secret) : target.Key;
        if (!string.IsNullOrEmpty(key))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{target.Url}/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            var errBody = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var detail = "";
            try
            {
                using var ed = JsonDocument.Parse(errBody);
                if (ed.RootElement.TryGetProperty("error", out var eo) && eo.TryGetProperty("message", out var em))
                    detail = em.GetString() ?? "";
            }
            catch { /* Ignore non-JSON error bodies. */ }
            throw new InvalidOperationException($"The inference server returned HTTP {(int)res.StatusCode}. {detail}".Trim());
        }

        if (res.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            var txt = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            ReadMetrics(doc.RootElement, metrics);
            if (doc.RootElement.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0 &&
                ch[0].TryGetProperty("message", out var msg))
            {
                if (msg.TryGetProperty("content", out var c) && c.GetString() is { Length: > 0 } reply)
                    onChunk(reply);
                if (toolCalls != null && msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    ReadToolCalls(tcs, toolCalls);
            }
            return;
        }

        using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var sr = new StreamReader(stream, Encoding.UTF8);
        var finished = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromSeconds(180));
            string line;
            try
            {
                line = await sr.ReadLineAsync(idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for the next response from the inference server.");
            }
            if (line == null)
            {
                if (finished) break;
                throw new EndOfStreamException("The stream ended before the server finished the reply.");
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].TrimStart();
            if (data == "[DONE]") break;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var eo) && eo.TryGetProperty("message", out var em) && em.GetString() is { Length: > 0 } err)
                throw new InvalidOperationException(err);
            ReadMetrics(root, metrics);
            if (root.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0)
            {
                var c0 = ch[0];
                if (c0.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    finished = true;
                if (c0.TryGetProperty("delta", out var d))
                {
                    if (onReasoning != null)
                    {
                        if (d.TryGetProperty("reasoning_content", out var rc) && rc.GetString() is { Length: > 0 } r1)
                            onReasoning(r1);
                        else if (d.TryGetProperty("reasoning", out var rg) && rg.GetString() is { Length: > 0 } r2)
                            onReasoning(r2);
                    }
                    if (d.TryGetProperty("content", out var ctEl) && ctEl.GetString() is { Length: > 0 } piece)
                        onChunk(piece);
                    if (toolCalls != null && d.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                        ReadToolCalls(tcs, toolCalls);
                }
            }
        }
    }

    public static async Task<List<string>> ListModelsAsync(string baseUrl, string key, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalModelChat/1.0");
        if (!string.IsNullOrEmpty(key))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var res = await http.GetAsync($"{baseUrl}/models", ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"The server returned HTTP {(int)res.StatusCode}.");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The reply did not contain an OpenAI-compatible model list.");
        return data.EnumerateArray()
            .Select(e => e.TryGetProperty("id", out var id) ? id.GetString() : null)
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct()
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ReadToolCalls(JsonElement arr, List<ToolCall> calls)
    {
        foreach (var el in arr.EnumerateArray())
        {
            var idx = el.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var n) ? n : calls.Count;
            while (calls.Count <= idx) calls.Add(new ToolCall());
            var tc = calls[idx];
            if (el.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } idStr) tc.Id = idStr;
            if (el.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
            {
                if (fn.TryGetProperty("name", out var nm) && nm.GetString() is { Length: > 0 } nmStr) tc.Name += nmStr;
                if (fn.TryGetProperty("arguments", out var ag) && ag.GetString() is { } agStr) tc.Arguments += agStr;
            }
        }
    }

    private static void ReadMetrics(JsonElement pkt, CompletionMetrics m)
    {
        if (pkt.TryGetProperty("timings", out var tim))
        {
            if (tim.TryGetProperty("predicted_per_second", out var pps) && pps.TryGetDouble(out var tps) && tps > 0)
                m.TokensPerSecond = tps;
            if (m.CachedTokens == null && tim.TryGetProperty("cache_n", out var cn) && TryLong(cn, out var c))
                m.CachedTokens = c;
        }
        if (!pkt.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return;

        if (TryProp(u, "prompt_tokens", out var inp) || TryProp(u, "input_tokens", out inp)) m.InputTokens = inp;
        if (TryProp(u, "completion_tokens", out var outp) || TryProp(u, "output_tokens", out outp)) m.CompletionTokens = outp;
        if (TryProp(u, "total_tokens", out var tot)) m.TotalTokens = tot;

        if (u.TryGetProperty("prompt_tokens_details", out var ptd) && TryProp(ptd, "cached_tokens", out var cc)) m.CachedTokens = cc;
        else if (u.TryGetProperty("input_tokens_details", out var itd) && TryProp(itd, "cached_tokens", out cc)) m.CachedTokens = cc;
        else if (TryProp(u, "prompt_cache_hit_tokens", out cc)) m.CachedTokens = cc;
    }

    private static bool TryProp(JsonElement obj, string name, out long val)
    {
        val = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && TryLong(el, out val);
    }

    private static bool TryLong(JsonElement el, out long val)
    {
        val = 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out val) && val >= 0) return true;
        return el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out val) && val >= 0;
    }
}
