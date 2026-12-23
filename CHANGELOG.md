# Changelog

## 1.3.0

### Added

- Agentic workspace tools: `create_file`, `read_file`, `edit_file`, `append_file`,
  `list_files`, `delete_file`, `move_rename_file`, `grep_search`, `glob_files`,
  `outline`, `run_command` (with permission gating), and web fetching via
  WebView2.
- File checkpoints, revert dialog, and unified diff viewer (`DiffBuilder` and
  `DiffViewerWindow`) for inspecting and rolling back agent edits.
- Command palette (`Ctrl+K`), slash commands, keyboard shortcuts controller,
  message queue for concurrent turns, attachments controller, workspace drawer,
  turn inspector, and system prompt viewer.
- Streaming Markdown sanitizer, callout boxes, GFM task items, and improved
  virtualizer height estimation for tool cards and code fences.
- Persistent workspace memory store (`MemoryStore`) and `SystemPromptBuilder`
  supporting Basic, Coding, and Full tool profiles.
- CUDA/TurboQuant runtime installer support and NVFP4 helper dialog.
- HTML conversation export and tool usage rollups.
- Expanded Lucide icon set and 23 thinking animations with live preview.

### Changed

- Upgraded chat renderer, virtualizer, and streaming controller to handle
  inline tool/thought cards, incremental block commits, and smoother scrolling.
- Improved `ChatClient` tool call parsing for fragmented deltas, repeated names,
  and XML/JSON fallback formats.
- Expanded unit test suite to 64 passing tests covering tools, guardrails,
  checkpoints, diffs, streaming Markdown, and message queuing.

### Fixed

- Hardened `WorkspaceGuard` against path traversal, executable writes,
  private/loopback/CGNAT/IPv6 ULA URLs, and sensitive paths.
- Made `edit_file` tolerant of line-number prefixes, indentation drift, and
  CRLF/LF mismatches while rejecting ambiguous targets.
- Closing Local Agentic Hydra now stops llama-server, the OpenCode CLI, and all
  their child processes. If the app exits unexpectedly, Windows closes its
  cleanup job and stops those processes too.
- Skip large GGUF metadata string arrays with a bulk scan so models with big
  tokenizers no longer hang the launcher window at startup.

## 1.2.0

### Added

- Configurable model library and tuned model path. Set them in Settings or with
  the `LOCALAGENTICHYDRA_MODEL_ROOT` environment variable.
- Headless check options: `-SkipClient`, `-ModelPath`, and
  `LOCALAGENTICHYDRA_CHECK_MODEL`.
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
