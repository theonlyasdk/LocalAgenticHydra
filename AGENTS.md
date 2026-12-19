# Agent Guidelines

This repository is being ported to a modular C# WPF application targeting `net10.0-windows`.

## Code Style

- Follow standard C# conventions:
  - File-scoped namespaces (`namespace LocalModelChat.Chat;`).
  - `PascalCase` for types, methods, properties, constants, and public members.
  - `_camelCase` for private instance fields.
  - `camelCase` for parameters and local variables.
- Prefer short, sensible variable names even for locals (`idx`, `buf`, `cfg`, `len`, `dlg`, `msg`, `req`, `res`, `sv`, `doc`, `win`). Avoid overly verbose names when context is already clear.
- Keep comments minimal. Add a brief file-header comment describing what the file does, and inline comments only where behavior is non-obvious (e.g., Win32 interop, protocol quirks, rounding/layout invariants).
- Keep files small and focused. Split large subsystems into cohesive files rather than growing 800–1000+ line classes.
- Use `async`/`await` with `CancellationToken` for I/O and streaming; avoid blocking UI threads.
- Freeze shared WPF `Brush`, `Geometry`, and other `Freezable` resources when reused.

## Project Layout

- `src/LocalModelChat/Core/` — Paths, settings, DPAPI secrets, provider catalog, models, JSON persistence.
- `src/LocalModelChat/Gguf/` — Binary GGUF metadata reader, shard validator, model entries.
- `src/LocalModelChat/Runtime/` — Win32 job object, runtime discovery, `llama-server` lifecycle, installer, OpenCode CLI, telemetry.
- `src/LocalModelChat/Hub/` — Hugging Face API client, parallel ranged download engine, model library management.
- `src/LocalModelChat/Chat/` — SSE streaming client, usage rollups, prompt store, syntax highlighter, Markdown parser, message renderer, virtualizer, thinking patterns.
- `src/LocalModelChat/Ui/` — Shared XAML theme, helpers, dialogs, and windows split by feature area (`Launcher`, `Chat`, `Settings`, `Downloader`).
- `tests/LocalModelChat.Tests/` — Automated tests for core logic, GGUF parsing, Markdown, syntax highlighting, and virtualization.

## UI Parity Rule

- Do not alter visual design, spacing, colors, typography, icons, or layout unless explicitly requested.
- When changing UI code, compare rendered views against the baseline screenshots and keep `Theme.xaml` and window XAML faithful to the original design.

## Verification

- Build: `dotnet build LocalModelChat.sln`
- Test: `dotnet run --project tests/LocalModelChat.Tests/LocalModelChat.Tests.csproj`
- If a running `LocalModelChat.exe` blocks the build, terminate it (`Stop-Process -Name LocalModelChat -Force -ErrorAction SilentlyContinue`) and retry the build.
