// Catalog of local and cloud OpenAI-compatible inference providers.
namespace LocalAgenticHydra.Core;

public sealed record ProviderInfo(
    string Features,
    string Performance,
    string Docs,
    string Label = null,
    bool Cloud = false,
    string BaseUrl = "",
    string TokenLimit = null,
    bool StreamUsage = false,
    string Hint = null);

public static class ProviderCatalog
{
    public static readonly string[] CloudNames =
        ["OpenAI", "Gemini", "NVIDIA NIM", "OpenRouter", "Groq", "DeepSeek"];

    public static readonly string[] AllNames =
    [
        "Local", "Ollama", "LM Studio", "vLLM", "llama.cpp server", "KoboldCpp",
        "Jan", "Lemonade", "FastFlowLM", "Foundry Local",
        "OpenAI", "Gemini", "NVIDIA NIM", "OpenRouter", "Groq", "DeepSeek",
        "Custom"
    ];

    public static readonly IReadOnlyDictionary<string, ProviderInfo> Details =
        new Dictionary<string, ProviderInfo>(StringComparer.Ordinal)
        {
            ["Local"] = new(
                "Runs GGUF files from the Local Agentic Hydra library. Fine-tune context, threads, batching, and GPU offload in the main window.",
                "CPU or GPU acceleration depends on the selected llama.cpp build. Offloading more layers can help when the GPU has room.",
                "https://github.com/ggml-org/llama.cpp/tree/master/tools/server"),
            ["Ollama"] = new(
                "Model catalog, streaming chat, automatic model loading, and an OpenAI-compatible API.",
                "Throughput depends on the model, hardware acceleration, and how much of the model fits in GPU memory.",
                "https://docs.ollama.com/api/openai-compatibility",
                BaseUrl: "http://127.0.0.1:11434/v1"),
            ["LM Studio"] = new(
                "Desktop model manager with local chat, an OpenAI-compatible model list, and on-demand model loading.",
                "Compare speed with the same model and quantization. Context length, GPU offload, and the runtime affect results.",
                "https://lmstudio.ai/docs/developer/openai-compat",
                BaseUrl: "http://127.0.0.1:1234/v1"),
            ["vLLM"] = new(
                "OpenAI-compatible serving with continuous batching and paged KV cache management.",
                "Designed for GPU throughput across concurrent requests. Interactive speed also depends on model size and server load.",
                "https://docs.vllm.ai/en/latest/",
                BaseUrl: "http://127.0.0.1:8000/v1"),
            ["llama.cpp server"] = new(
                "Connects to a separately started llama-server with streaming chat and a selectable GGUF model.",
                "Build, quantization, GPU layers, and prompt length influence generation speed.",
                "https://github.com/ggml-org/llama.cpp/tree/master/tools/server",
                BaseUrl: "http://127.0.0.1:8080/v1"),
            ["KoboldCpp"] = new(
                "Portable GGUF server with a desktop launcher, streaming chat, and configurable CPU or GPU offload.",
                "Backend, GPU layers, and quantization are the main speed controls. The same model can run at different speeds on different backends.",
                "https://koboldcpp.net/docs/troubleshooting/connection/",
                BaseUrl: "http://127.0.0.1:5001/v1",
                Hint: "Load a GGUF in KoboldCpp and leave its server running."),
            ["Jan"] = new(
                "Desktop model manager with a local OpenAI-compatible API. Serve models you load in Jan.",
                "Speed depends on Jan's inference runtime, selected model, and hardware acceleration.",
                "https://docs.jan.ai/desktop/api-server",
                BaseUrl: "http://127.0.0.1:1337/v1",
                Hint: "Start the Local API Server in Jan. Enter its API key if one is configured."),
            ["Lemonade"] = new(
                "Routes requests to supported CPU, GPU, or NPU backends and manages local models through a shared API.",
                "A compatible backend and model determine which accelerator can be used.",
                "https://lemonade-server.ai/docs/",
                BaseUrl: "http://127.0.0.1:13305/v1",
                Hint: "Start Lemonade Server and select one of its available models."),
            ["FastFlowLM"] = new(
                "Serves supported models on Ryzen AI NPUs with streaming chat and an OpenAI-compatible API.",
                "Check its benchmark for your NPU generation and model. Context length and model size affect speed.",
                "https://fastflowlm.com/docs/instructions/server/openapi/",
                BaseUrl: "http://127.0.0.1:52625/v1",
                Hint: "Start flm serve with a model supported by your Ryzen AI NPU."),
            ["Foundry Local"] = new(
                "Microsoft local model catalog and an OpenAI-compatible endpoint. Model variants target supported Windows accelerators.",
                "ONNX execution provider, hardware, and model variant affect throughput. The server port can change when it restarts.",
                "https://learn.microsoft.com/en-us/azure/foundry-local/reference/reference-cli",
                BaseUrl: "",
                Hint: "Run foundry server status and paste the reported endpoint with /v1 appended. The port can change after a restart."),
            ["OpenAI"] = new(
                "Hosted GPT models through the OpenAI Chat Completions API. Choose a chat-capable model available to your API project.",
                "Model choice, reasoning effort, and context size affect time to first token and generation speed.",
                "https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create",
                Label: "OpenAI (ChatGPT API)", Cloud: true, BaseUrl: "https://api.openai.com/v1",
                TokenLimit: "max_completion_tokens", StreamUsage: true),
            ["Gemini"] = new(
                "Hosted Gemini models through Google's Chat Completions compatibility endpoint. Use a Gemini API key from Google AI Studio.",
                "Speed depends on the Gemini model, context length, and model configuration.",
                "https://ai.google.dev/gemini-api/docs/openai",
                Label: "Google Gemini API", Cloud: true, BaseUrl: "https://generativelanguage.googleapis.com/v1beta/openai"),
            ["NVIDIA NIM"] = new(
                "Hosted NVIDIA NIM chat endpoints for supported models. If model discovery is unavailable, paste the model ID from the NVIDIA catalog.",
                "Throughput varies by model and NVIDIA endpoint.",
                "https://docs.api.nvidia.com/nim/reference/llm-apis",
                Label: "NVIDIA NIM API", Cloud: true, BaseUrl: "https://integrate.api.nvidia.com/v1"),
            ["Groq"] = new(
                "Hosted chat inference through Groq's OpenAI-compatible API.",
                "Model choice and service tier affect speed and request limits.",
                "https://console.groq.com/docs/api-reference",
                Label: "Groq API", Cloud: true, BaseUrl: "https://api.groq.com/openai/v1",
                TokenLimit: "max_completion_tokens"),
            ["OpenRouter"] = new(
                "Routes chat requests to models from different providers through one API. Use the complete model ID, including its vendor prefix.",
                "Latency and throughput depend on the model and the provider that serves the request.",
                "https://openrouter.ai/docs/api_reference/overview",
                Label: "OpenRouter API", Cloud: true, BaseUrl: "https://openrouter.ai/api/v1"),
            ["DeepSeek"] = new(
                "Hosted DeepSeek chat and reasoning models through its OpenAI-compatible API.",
                "Response time depends on model choice, reasoning mode, and prompt length.",
                "https://api-docs.deepseek.com/",
                Label: "DeepSeek API", Cloud: true, BaseUrl: "https://api.deepseek.com"),
            ["Custom"] = new(
                "Connects to a server exposing OpenAI-compatible chat and model-list endpoints.",
                "Speed depends on the server hardware, model, concurrent load, and network latency.",
                "")
        };

    public static ProviderInfo Get(string name) =>
        name != null && Details.TryGetValue(name, out var info) ? info : Details["Custom"];
}
