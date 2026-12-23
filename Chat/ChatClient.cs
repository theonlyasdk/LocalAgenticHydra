// Async SSE and JSON OpenAI-compatible chat completion client with usage/timings metrics.
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Tools;

namespace LocalAgenticHydra.Chat;

public sealed class CompletionMetrics
{
    public double TokensPerSecond { get; set; }
    public long? InputTokens { get; set; }
    public long? CompletionTokens { get; set; }
    public long? TotalTokens { get; set; }
    public long? CachedTokens { get; set; }
    public string FinishReason { get; set; } = "";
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
        Action<string> onChunk, List<ToolCall> toolCalls, CancellationToken ct, Action<string> onReasoning = null,
        Action<List<ToolCall>> onToolCallDelta = null)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = !new Uri($"{target.Url}/chat/completions").IsLoopback
        };
        // Large tool results on local GPUs/CPUs can exceed 45s during prompt eval before headers arrive.
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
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

        if (!string.Equals(res.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var txt = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            ReadMetrics(doc.RootElement, metrics);
            if (doc.RootElement.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0)
            {
                var c0 = ch[0];
                if (TryGetStr(c0, "finish_reason", out var frStr))
                    metrics.FinishReason = frStr;
                if (c0.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    if (onReasoning != null)
                    {
                        if (TryGetStr(msg, "reasoning_content", out var r1) && r1.Length > 0) onReasoning(r1);
                        else if (TryGetStr(msg, "reasoning", out var r2) && r2.Length > 0) onReasoning(r2);
                    }
                    if (TryGetStr(msg, "content", out var reply) && reply.Length > 0)
                        onChunk(reply);
                    if (toolCalls != null && msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    {
                        ReadToolCalls(tcs, toolCalls);
                        onToolCallDelta?.Invoke(toolCalls);
                    }
                }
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
            if (root.TryGetProperty("error", out var eo) && eo.ValueKind == JsonValueKind.Object &&
                TryGetStr(eo, "message", out var err) && err.Length > 0)
                throw new InvalidOperationException(err);
            ReadMetrics(root, metrics);
            if (root.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0)
            {
                var c0 = ch[0];
                if (TryGetStr(c0, "finish_reason", out var frStr))
                {
                    metrics.FinishReason = frStr;
                    finished = true;
                }
                if (c0.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    if (onReasoning != null)
                    {
                        if (TryGetStr(d, "reasoning_content", out var r1) && r1.Length > 0)
                            onReasoning(r1);
                        else if (TryGetStr(d, "reasoning", out var r2) && r2.Length > 0)
                            onReasoning(r2);
                    }
                    if (TryGetStr(d, "content", out var piece) && piece.Length > 0)
                        onChunk(piece);
                    if (toolCalls != null && d.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    {
                        ReadToolCalls(tcs, toolCalls);
                        onToolCallDelta?.Invoke(toolCalls);
                    }
                }
            }
        }
    }

    public static async Task<List<string>> ListModelsAsync(string baseUrl, string key, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalAgenticHydra/1.0");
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

    public static void ReadToolCalls(JsonElement arr, List<ToolCall> calls)
    {
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var idStr = TryGetStr(el, "id", out var rawId) && rawId.Length > 0 ? rawId : null;
            var hasFn = el.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object;
            var fnName = hasFn && TryGetStr(fn, "name", out var rawNm) ? rawNm : null;

            int idx;
            if (el.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number && ix.TryGetInt32(out var n) && n >= 0)
            {
                idx = n;
            }
            else if (idStr != null)
            {
                idx = calls.FindIndex(c => c.Id == idStr);
                if (idx < 0) idx = calls.Count;
            }
            else if (!string.IsNullOrEmpty(fnName) && calls.Count > 0 && !string.IsNullOrEmpty(calls[^1].Name))
            {
                idx = calls.Count;
            }
            else
            {
                idx = calls.Count > 0 ? calls.Count - 1 : 0;
            }

            while (calls.Count <= idx) calls.Add(new ToolCall());
            var tc = calls[idx];
            if (idStr != null) tc.Id = idStr;
            if (hasFn)
            {
                // Avoid doubling names when providers repeat the full function name on every delta chunk.
                if (!string.IsNullOrEmpty(fnName) && !string.Equals(tc.Name, fnName, StringComparison.Ordinal))
                    tc.Name += fnName;
                if (fn.TryGetProperty("arguments", out var ag))
                {
                    if (ag.ValueKind == JsonValueKind.String) tc.Arguments += ag.GetString();
                    else if (ag.ValueKind == JsonValueKind.Object) tc.Arguments += ag.GetRawText();
                }
            }
        }
    }

    private static bool TryGetStr(JsonElement obj, string name, out string val)
    {
        val = "";
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        val = el.GetString() ?? "";
        return true;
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
