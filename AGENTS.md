# Agent Guidelines

Modular C# WPF application targeting `net10.0-windows`.

## Code Style

- File-scoped namespaces (`namespace LocalAgenticHydra.Chat;`).
- `PascalCase` for types, methods, properties, constants, and public members. `_camelCase` for private fields, `camelCase` for parameters and locals.
- Short local names when context is clear (`idx`, `buf`, `msg`, `res`). Avoid overly verbose names.
- Comments: brief file header, plus inline comments only for non-obvious behavior (Win32 interop, protocol quirks, layout invariants). No narration comments.
- `async`/`await` with `CancellationToken` for I/O and streaming. Never block the UI thread.
- Freeze shared WPF `Brush` and `Geometry` resources when reused.

## File Size & DRY Rule

Apply on every change, not as later cleanup. Do not add feature code to an oversized file.

- Targets: `.cs` file 400 lines max, method 80 lines max. Check the length before editing. XAML windows are exempt from the line target, not from the duplication rule: shared styles go in `Ui/Theme.xaml`, shared behavior in a controller or helper class.
- Over target: extract the next cohesive block to a new file in the same folder first. Files over 600 lines get no growth beyond a small bug fix, and a split in the same change.
- One main type, one responsibility per file. Name files after their type and follow repo patterns: `XxxController` for behavior from code-behind, `XxxHelper`/`XxxParser`/`XxxBuilder`/`XxxStore` for stateless or reused logic. No generic `Utils`/`Common`/`Manager` dumping grounds.
- Extraction ladder: private helper method in the same class for one-off local logic; new helper or controller class in the same folder when reused, testable, or a second responsibility; shared helper in the owning folder when used across folders. Pass differences as parameters instead of copying and tweaking.
- DRY: grep for existing logic, strings, constants, paths, and styles before writing new code. The second occurrence gets extracted immediately, as a helper or a `const`. Do not wait for a third. Colors and styles live in `Theme.xaml`, never as inline copies.
- Splits move code only: same behavior, namespaces, and public signatures. Build and test the extraction before adding the feature change.
- Debt, not precedent: `Ui/ChatWindow.xaml.cs`, `Chat/MarkdownParser.cs`, `Ui/ChatStreamingController.cs`, and `Tools/ChatTools.cs` are all over 1,000 lines. Any change touching one extracts at least one cohesive block.

## Project Layout

- `Core/`: paths, settings, DPAPI secrets, provider catalog, stores, models.
- `Gguf/`: GGUF metadata reader, shard validator, model entries.
- `Runtime/`: llama-server lifecycle, runtime discovery and install, process job, system metrics, OpenCode launcher.
- `Hub/`: Hugging Face client, downloads and transfers, model library.
- `Tools/`: sandboxed workspace tools (search, outline, diff, checkpoints, validation, shell), WebView2 fetcher.
- `Chat/`: SSE streaming client, Markdown parser, syntax highlighter, prompt store, virtualizer, message queue and renderer, thinking patterns, usage rollups.
- `Ui/`: `Theme.xaml`, helpers, dialogs, windows, and their controllers.
- `tests/`: single-file test harness (`Program.cs`) covering core logic, GGUF, tools, Markdown, highlighting, and virtualization.

## UI Parity Rule

- Do not change visual design, spacing, colors, typography, icons, or layout unless asked. When changing UI code, keep `Theme.xaml` and window XAML faithful and compare rendered views against the baseline screenshots.

## Verification

- Build: `dotnet build LocalAgenticHydra.sln`
- Test: `dotnet run --project tests/LocalAgenticHydra.Tests.csproj`
- If a running `LocalAgenticHydra.exe` blocks the build, terminate it (`Stop-Process -Name LocalAgenticHydra -Force -ErrorAction SilentlyContinue`) and retry.
