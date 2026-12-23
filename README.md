# Local Agentic Hydra

A Windows desktop launcher and chat client for local GGUF models. Download a model, serve it with [llama.cpp](https://github.com/ggml-org/llama.cpp) (`llama-server`), and use it in OpenCode or the built-in agentic chat.

<table>
  <tr>
    <td rowspan="2" width="34%" align="center" valign="top">
      <img src="assets/launcher.png" alt="Local Agentic Hydra launcher" width="100%" /><br />
      <sub><b>Launcher</b> — Models, live VRAM/RAM/CPU meters &amp; server controls</sub>
    </td>
    <td colspan="2" width="66%" align="center" valign="top">
      <img src="assets/chat.png" alt="Local Agentic Hydra chat" width="100%" /><br />
      <sub><b>Chat</b> — Streaming Markdown, tools, diffs &amp; workspace drawer</sub>
    </td>
  </tr>
  <tr>
    <td width="33%" align="center" valign="middle">
      <b>OpenAI-Compatible API</b><br />
      <sub><code>127.0.0.1:&lt;port&gt;/v1</code> · CUDA, TurboQuant &amp; BasinKV</sub>
    </td>
    <td width="33%" align="center" valign="middle">
      <b>Built-in Agentic Tools</b><br />
      <sub>Files, search, diffs, checkpoints, shell &amp; WebView2 fetch</sub>
    </td>
  </tr>
</table>

## Features

- **Model library** — Reads GGUF metadata (name, context, quantization, expert count), validates split shards (`model-00001-of-00004.gguf`), auto-attaches sibling `mmproj` vision projectors, and downloads models from Hugging Face with memory estimates.
- **Managed runtime** — Installs/updates `llama.cpp` builds (or uses a custom executable), starts an OpenAI-compatible API, and stops all child processes on exit. Custom `bin-basinkv` runtimes auto-enable BasinKV arguments for Bonsai `PTQ1_0` models.
- **Agentic chat** — Streaming Markdown, syntax highlighting, 23 thinking animations, command palette (`Ctrl+K`), slash commands, message queue, file attachments, workspace memory, and turn inspector.
- **Workspace tools** — `create_file`, `read_file`, `edit_file`, `append_file`, `list_files`, `delete_file`, `move_rename_file`, `grep_search`, `glob_files`, `outline`, permission-gated `run_command`, WebView2 web fetch, plus checkpoints, revert dialog, and unified diff viewer.
- **Monitoring & backups** — Two-minute GPU/CPU/VRAM graphs, RAM/page meters, DPAPI-encrypted API keys, zip backup/restore, and HTML chat export.

## Requirements

- Windows 10 or 11
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (release builds) or .NET 10 SDK (source)
- `llama-server.exe` (installable in **Settings** or provide a custom path)
- Optional: `opencode` CLI on `PATH` (or `LOCALAGENTICHYDRA_OPENCODE_CLI`) for **OpenCode**
- At least one GGUF model

## Quick Start

Download the latest zip from [Releases](https://github.com/theonlyasdk/LocalAgenticHydra/releases), extract it, and run `LocalAgenticHydra.exe`.

Or build from source:

```powershell
dotnet build LocalAgenticHydra.sln
dotnet run --project LocalAgenticHydra.csproj
```

Select a model and choose:
- **Start Model and OpenCode** — launches `llama-server` and opens OpenCode.
- **Start Server Only** — runs the API without opening a client.
- **Open Chat** — opens the built-in WPF chat client.

Server URL, model ID, and API key appear under **llama.cpp server details**.

## Configuration & Storage

| Path | Contents |
| --- | --- |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Models` | Default GGUF model library (`LOCALAGENTICHYDRA_MODEL_ROOT` overrides) |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Config\Settings.json` | Settings (`ModelRoot`, `TunedModelPath`, runtime & UI options) |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Data\Chats.json` | Saved conversations |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Data\Prompts.json` | Saved prompt library |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Runtimes` | Managed `llama.cpp` builds |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Workspace` | Default OpenCode and tool working folder |
| `%LOCALAPPDATA%\ASDK\LocalAgenticHydra\Logs\App.log` | App logs (rotates at 1 MB; **Settings > Open app log**) |

Key notes:
- **Parallel slots** (`--parallel`): keep at `1` for single chat, or raise to `2–4` for concurrent clients (uses extra context memory).
- **API keys**: encrypted with Windows DPAPI for the current account; backups retain that encryption.
- **LAN access**: **Allow access from other devices** binds `llama-server` to all interfaces over plain HTTP (no TLS). Use only on trusted networks.
- **Migration**: run `scripts/Migrate-Data.ps1` to move data from legacy folders.

## Troubleshooting

- **No models listed** — Verify **Model library** in Settings; split models require all shards including the first.
- **Server won't start** — Check **View server log** and `App.log` for missing runtime files or OOM errors.
- **OpenCode not found** — Ensure `opencode --version` works or set `LOCALAGENTICHYDRA_OPENCODE_CLI`.
- **Download failed** — Check `App.log` and retry; completed shards are reused.

## Development

```powershell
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
