# Contributing

Thanks for improving Local Agentic Hydra. The app is plain Windows PowerShell 5.1
and WPF, with no package restore and no build step.

## Requirements

- Windows 10 or 11.
- Windows PowerShell 5.1. Use `powershell.exe`, not `pwsh.exe`.
- PSScriptAnalyzer for the analyzer check.

## Run from source

Run `LocalAgenticHydra.ps1` to start the launcher without a console
window, or run from a terminal:

```powershell
powershell -ExecutionPolicy Bypass -File .\LocalAgenticHydra.ps1
```

## Tests

The test suite is dependency-free and runs on Windows PowerShell 5.1:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\Run-Tests.ps1
```

It covers argument quoting, settings merging, GGUF metadata parsing, model
validation, shard checks, model entry naming, and model size calculation. Add a
case to `tests/Run-Tests.ps1` for every bug you fix in those helpers.

Run the analyzer with the repository settings:

```powershell
Invoke-ScriptAnalyzer -Path . -Recurse -Settings .\PSScriptAnalyzerSettings.psd1
```

The settings file excludes rules that do not fit a WPF desktop app:

- `PSUseShouldProcessForStateChangingFunctions`: internal UI helpers are not
  cmdlets and do not need `-WhatIf`.
- `PSAvoidAssignmentToAutomaticVariable`: WPF handlers receive `$sender` and
  `$eventArgs`.
- `PSUseSingularNouns`: the launcher vocabulary includes names such as
  `Update-Buttons` and `Get-LaunchSettings`.
- `PSReviewUnusedParameter`: WPF delegates bind parameters positionally, so a
  handler that only reads event args still declares the leading sender.

## Layout

| Path | Purpose |
| --- | --- |
| `LocalAgenticHydra.ps1` | Entry point, launcher window, startup, check mode |
| `src/Common.ps1` | Logging, version, argv quoting, path and CLI discovery |
| `src/SettingsStore.ps1` | Settings defaults, merge, load, save, provider details |
| `src/Gguf.ps1` | GGUF parsing, model validation, model entries |
| `src/Server.ps1` | Runtime resolution and llama-server process management |
| `src/Chat.ps1`, `src/ChatView.ps1` | Built-in chat |
| `src/Downloader.ps1` | Hugging Face search and download |
| `src/Settings.ps1`, `src/Settings.xaml` | Settings dialog |
| `src/ModelLibrary.ps1` | Model scanning and library refresh |
| `src/Launcher.xaml`, `src/About.xaml` | Launcher and About views |
| `tests/Run-Tests.ps1` | Test harness |

## Adding a setting

1. Add a default to `$script:localModelChatSettings` in
   `src/SettingsStore.ps1`. The merge on load picks it up automatically.
2. Add the control to `src/Settings.xaml` and register its name in the
   `$ui` list in `src/Settings.ps1`.
3. Read and validate the value in the save handler, then write it to `$next`.
4. Wire the value into the launcher or server where it is used.
5. Add or update a test when the setting changes parsing, merging, or server
   arguments.

## Style

- Keep Windows PowerShell 5.1 compatibility.
- Use approved verbs for new functions. Rename existing internal functions only
  when the change is contained.
- Write user-facing errors to `Write-LocalAgenticHydraLog` at the point where they
  are caught, then keep the UI responsive.
- Prefer plain ASCII punctuation in scripts, XAML, and documentation.
- Do not add a package dependency for something that can be done in PowerShell
  or .NET.
- Keep the WPF event handler signature intact when converting XAML into
  scriptblocks.

## Pull request checklist

- `tests/Run-Tests.ps1` passes.
- `Invoke-ScriptAnalyzer` reports no warnings with the repository settings.
- The app starts, the launcher renders, and Settings opens.
- UI changes were checked at 100%, 125%, and 150% display scaling when possible.
- `README.md` and `CHANGELOG.md` are updated for user-visible changes.
