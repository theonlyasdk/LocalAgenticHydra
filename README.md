<p align="center">
  <img src="assets/banner.svg" alt="Local Agentic Hydra — Windows desktop launcher & agentic chat for local GGUF models" width="100%" />
</p>

A simple Windows inference frontend for running and chatting with local AI models via [llama.cpp](https://github.com/ggml-org/llama.cpp).

<table>
  <tr>
    <td rowspan="2" width="34%" align="center" valign="top">
      <img src="assets/launcher.png" alt="Local Agentic Hydra launcher" width="100%" /><br />
      <sub><b>Launcher</b> — Models, live VRAM/RAM/CPU meters &amp; server controls</sub>
    </td>
    <td colspan="2" width="66%" align="center" valign="top">
      <img src="assets/chat.png" alt="Local Agentic Hydra chat" width="100%" /><br />
      <sub><b>Chat</b> — Live replies, file edits, diffs &amp; web search</sub>
    </td>
  </tr>
  <tr>
    <td width="33%" align="center" valign="middle">
      <b>Local API Server</b><br />
      <sub>OpenAI-compatible · CUDA, TurboQuant &amp; BasinKV</sub>
    </td>
    <td width="33%" align="center" valign="middle">
      <b>Built-in Agentic Tools</b><br />
      <sub>Files, search, diffs, checkpoints, shell &amp; WebView2 fetch</sub>
    </td>
  </tr>
</table>

## Features

- **Manage local models** — Browse your GGUF library, download models from Hugging Face, and see memory estimates before loading. Supports split models and vision projectors (`mmproj`).
- **One-click `llama.cpp` server** — Install or update `llama.cpp` right from the app, or bring your own executable. Runs a local OpenAI-compatible API and shuts down cleanly when closed.
- **Built-in chat** — Streaming Markdown, syntax highlighting, file attachments, slash commands, command palette (`Ctrl+K`), and 23 thinking animations.
- **Code & workspace tools** — Let the model read, edit, search, and run commands in your workspace, fetch web pages, view diffs, and roll back edits with checkpoints.
- **Live monitoring & backups** — Watch GPU, CPU, RAM, and VRAM graphs in real time. API keys stay encrypted, and chats/settings can be backed up to a zip or exported to HTML.

## Requirements

- Windows 10 or 11
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (release builds) or .NET 10 SDK (source)
- `llama-server.exe` (installable in **Settings** or provide a custom path)
- Optional: `opencode` CLI on `PATH` (or `LOCALAGENTICHYDRA_OPENCODE_CLI`) for **OpenCode**
- At least one GGUF model

## Quick Start

Download the latest zip from [Releases](https://github.com/theonlyasdk/LocalAgenticHydra/releases), extract it, and run `LocalAgenticHydra.exe`.

Select a model and choose:
- **Start Model and OpenCode** — launches `llama-server` and opens OpenCode.
- **Start Server Only** — runs the API without opening a client.
- **Open Chat** — opens the built-in WPF chat client.

Server URL, model ID, and API key appear under **llama.cpp server details**.

## Troubleshooting

- **No models listed** — Verify **Model library** in Settings; split models require all shards including the first.
- **Server won't start** — Check **View server log** and `App.log` for missing runtime files or OOM errors.
- **OpenCode not found** — Ensure `opencode --version` works or set `LOCALAGENTICHYDRA_OPENCODE_CLI`.
- **Download failed** — Check `App.log` and retry; completed shards are reused.

## Development

```powershell
# Build & run
dotnet build LocalAgenticHydra.sln
dotnet run --project LocalAgenticHydra.csproj

# Run tests
dotnet run --project tests/LocalAgenticHydra.Tests.csproj
```

| Folder | Responsibility |
| --- | --- |
| `Core/` | Paths, settings, DPAPI secrets, providers, stores |
| `Gguf/` | GGUF metadata reader, shard validator |
| `Runtime/` | Job object, `llama-server` lifecycle, installer, OpenCode, telemetry |
| `Hub/` | Hugging Face client, ranged downloads, model library |
| `Tools/` | Sandboxed workspace tools, diffs, checkpoints, shell, WebView2 |
| `Chat/` | SSE client, Markdown parser, highlighter, virtualizer, thinking styles |
| `Ui/` | `Theme.xaml`, dialogs, windows, controllers |
| `tests/` | Automated test harness |

See [CONTRIBUTING.md](CONTRIBUTING.md) and [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE) (c) theonlyasdk
