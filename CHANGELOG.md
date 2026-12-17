# Changelog

## Unreleased

### Added

- `LocalModelChat.vbs` starts the launcher without a PowerShell console window.
  Normal GUI runs detach from the console so the terminal does not stay open.
- BasinKV launch support for a custom runtime in a `bin-basinkv` folder running
  a Bonsai PTQ1_0 GGUF model. The server starts with full GPU offload and the
  BasinKV sparse KV arguments, with context capped at 131072.
- Two-minute graphs for GPU memory, GPU usage, and CPU usage, plus a system RAM
  bar and disk page usage meter in the launcher. Server status now sits in a
  dedicated bottom status bar to free vertical space.

### Changed

- Label the runtime as BasinKV instead of llama.cpp in launcher status,
  tooltips, server details, chat confirmations, reply speed details, and the
  Settings local provider entry when a Bonsai model runs on a `bin-basinkv`
  build. Standard runtimes still show llama.cpp.

### Fixed

- Closing Local Model Chat now stops llama-server, the OpenCode CLI, and all
  their child processes. If the app exits unexpectedly, Windows closes its
  cleanup job and stops those processes too.
- Skip large GGUF metadata string arrays with a bulk scan so models with big
  tokenizers no longer hang the launcher window at startup.

## 1.2.0

### Added

- Configurable model library and tuned model path. Set them in Settings or with
  the `LOCALMODELCHAT_MODEL_ROOT` environment variable.
- Headless check options: `-SkipClient`, `-ModelPath`, and
  `LOCALMODELCHAT_CHECK_MODEL`.
- GGUF metadata reading for display names, native context size, quantization,
  expert count, and sibling `mmproj` vision projectors.
- Parallel slots setting, passed to llama-server as `--parallel`.
- Application log at `app.log`, with an **Open app log** button in Settings.
- Settings and chat backup and restore from Settings.
- Confirmation dialog before enabling LAN access.
- Dependency-free test suite and warning-level PSScriptAnalyzer checks in CI.
- Release workflow that packages the app and publishes a GitHub release for
  version tags.

### Changed

- Native GGUF context sizes are capped at 32768 by default to avoid oversized
  KV caches, while the full native value is kept in the model entry.
- Model entries now use metadata names and quantization labels instead of file
  names when metadata is available.
- llama-server arguments are quoted with Windows argv rules, so paths with
  spaces and quotes survive.
- Settings are merged with current defaults on load, so new keys work with an
  existing `Settings.json`.
- The About window shows the app version.
- The model picker supports type-ahead, and the launcher exposes parallel slots
  alongside the existing memory settings.

### Fixed

- Readiness checks are null-safe when a server has not produced output yet.
- Settings, chat, and download errors are written to the application log
  instead of being discarded.
- The model library refresh path is safe to call from Settings after changing
  the model folder.
- Approved verbs are used for renamed internal functions.
