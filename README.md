# Local Model Chat

A Windows launcher for local GGUF models. Download a model, run it with
[llama.cpp](https://github.com/ggml-org/llama.cpp)'s `llama-server`, and open it
in OpenCode or the built-in chat.

![Local Model Chat launcher](assets/launcher.png)
*Launcher*

![Local Model Chat chat](assets/chat.png)
*Chat*

## What it does

- Lists every GGUF model in your model library and reads its name, context
  size, and quantization from the file metadata.
- Installs and updates a managed llama.cpp runtime, or uses an executable you
  already have.
- Starts an OpenAI-compatible API at `http://127.0.0.1:<port>/v1` and copies
  the base URL with one click.
- Opens OpenCode with a generated provider configuration, or chats in the
  built-in client.
- Downloads GGUF models from Hugging Face with a live size and memory estimate.
- Shows two-minute graphs for GPU memory, GPU usage, and CPU usage, plus system
  RAM and disk page usage meters, with server status in a bottom status bar.
- Keeps settings, saved conversations, and an application log in one folder.
- Stops the local server, OpenCode CLI, and their child processes when the
  launcher closes, even if the app exits unexpectedly.
- Can back up settings and chats to a zip and restore them later.
- Optionally exposes the API to other devices on the local network, behind an
  explicit confirmation.

## Requirements

- Windows 10 or 11.
- Windows PowerShell 5.1, the `powershell.exe` that ships with Windows. The UI
  is WPF and does not run on PowerShell 7.
- A `llama-server.exe`. Settings can install a managed build, or you can point
  the app at an existing executable.
- The OpenCode CLI for the OpenCode button. Install it and make sure
  `opencode` is on `PATH`, or set `LOCALMODELCHAT_OPENCODE_CLI` to the full
  path of `opencode.exe`.
- At least one GGUF model. Use an existing library, browse to a file, or
  download one in the app.

There is nothing to restore or compile. The app is plain PowerShell and XAML.

## Run

Run `LocalModelChat.ps1` to open the launcher without a PowerShell
console window. From a terminal you can also run:

```powershell
powershell -ExecutionPolicy Bypass -File .\LocalModelChat.ps1
```

The GUI detaches from the console on startup, so the PowerShell window does not
stay open behind it.

Pick a model, then choose one of:

- **Start Model and OpenCode** loads the model and opens OpenCode when the
  server is ready.
- **Start Server Only** starts llama-server and leaves the client closed.
- **Open Chat** opens the built-in chat.

The local API URL, model ID, and API key are shown under **llama.cpp server
details**. The key is required by clients that call the API.

### Headless check

```powershell
.\LocalModelChat.ps1 -Check
```

This starts a server, waits for readiness, sends one OpenCode request, and stops
the server. Use it to verify a runtime and model installation.

```powershell
.\LocalModelChat.ps1 -Check -SkipClient -ModelPath C:\models\model.gguf
```

- `-SkipClient` skips the OpenCode request.
- `-ModelPath` chooses the model for the check. Without it, the app uses
  `LOCALMODELCHAT_CHECK_MODEL`, then the configured tuned model.

Print the version:

```powershell
.\LocalModelChat.ps1 -Version
```

## Model library

By default, models come from:

```
%LOCALAPPDATA%\ASDK\LocalModelChat\Models
```

To use another folder:

1. Open **Settings**.
2. Under **Model library**, choose **Change...**.
3. Pick the folder and save.

The folder is stored as `ModelRoot` in `Settings.json`. For a temporary
override, set `LOCALMODELCHAT_MODEL_ROOT` before starting the app. The
environment variable wins over the saved setting.

Split models are supported. Choose the first shard named like
`model-00001-of-00004.gguf`; the launcher checks that every shard exists.
`mmproj` files are picked up automatically as vision projectors and are not
listed as chat models.

The tuned Gemma model path can also be overridden with `TunedModelPath` in
`Settings.json`.

## Settings

The Settings window covers:

- Runtime source: automatic detection, a managed llama.cpp build, or a custom
  executable. A custom runtime in a `bin-basinkv` folder running a Bonsai
  PTQ1_0 model starts with BasinKV sparse KV arguments automatically and is
  labeled BasinKV in the launcher and chat UI.
- Runtime device: automatic or CPU only.
- Chat provider: the local server or a configured remote provider.
- Reply length, temperature, title generation, token fade, chat auto-start, and
  the send shortcut.
- Default context, CPU threads, prompt batch size, parallel slots, and VRAM
  headroom.
- Thinking animation style.
- Model library, app data, and runtime folders.
- Backup and restore.

**Parallel slots** maps to `llama-server --parallel`. Each slot keeps its own
context, so raising it costs memory. Leave it at 1 for a single chat, or use 2
to 4 when several tools share the API.

**API keys** are encrypted with Windows DPAPI for the current Windows account.
Backups keep that encryption. A backup restored under a different Windows
account will not reveal the original keys.

## LAN access

Enable **Allow access from other devices** under the server details. The app
asks for confirmation before starting the server this way.

llama-server then listens on every network interface, and the API is reachable
by anything on the same network that has the API key. The connection is plain
HTTP, with no TLS. Use this only on a trusted network.

## Files

| Path | Contents |
| --- | --- |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Models` | Default GGUF model library |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Config\Settings.json` | Saved settings |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Data\Chats.json` | Saved conversations |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Data\Prompts.json` | Saved prompt library |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Logs\App.log` | Startup, download, and server errors |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Runtimes` | Managed llama.cpp builds |
| `%LOCALAPPDATA%\ASDK\LocalModelChat\Workspace` | OpenCode working folder |

**Settings > Open app log** opens `App.log` in Notepad. The log rotates to
`App.log.1` when it reaches 1 MB.

Run `scripts/Migrate-Data.ps1` to move existing settings, chats, runtimes, and
model folders from previous locations into `%LOCALAPPDATA%\ASDK\LocalModelChat`.

## Troubleshooting

**The model list is empty.** Check the model library path in Settings. The
launcher scans recursively for `.gguf` files. For split models, the first shard
must be present along with every other shard.

**llama-server will not start.** Open **View server log** on the launcher, then
check `app.log`. The server log shows the exact llama.cpp error, including
missing runtime files and out-of-memory failures.

**OpenCode is not found.** Install the CLI, confirm that `opencode --version`
works in a new terminal, or set `LOCALMODELCHAT_OPENCODE_CLI` to the full path
of `opencode.exe`.

**Downloads fail.** Hugging Face rate limits and network errors are written to
`app.log`. Retry the download; completed shards are reused.

**A new setting is missing after an update.** Settings are merged with the
defaults on load, so a new key appears with its default value. A corrupt
`Settings.json` falls back to defaults and reports the issue in Settings.

**The app does not start after a restore.** Restore only a backup created by
this app. If needed, close the app, rename `Settings.json`, and start again to
return to defaults.

## Development

The launcher is a single entry script plus files under `src`. XAML views live
next to their PowerShell controllers.

Run the dependency-free test suite:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\Run-Tests.ps1
```

Run the analyzer with the repository settings:

```powershell
Install-Module PSScriptAnalyzer -Scope CurrentUser
Invoke-ScriptAnalyzer -Path . -Recurse -Settings .\PSScriptAnalyzerSettings.psd1
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for the project layout and review
checklist. Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE) (c) theonlyasdk
