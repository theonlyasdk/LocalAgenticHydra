[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$ModelsSource = '',
    [string]$RuntimesSource = '',
    [switch]$CopyOnly
)

$ErrorActionPreference = 'Stop'

$root = Join-Path $env:LOCALAPPDATA 'ASDK\LocalAgenticHydra'
$dirs = @{
    Config    = Join-Path $root 'Config'
    Data      = Join-Path $root 'Data'
    Models    = Join-Path $root 'Models'
    Runtimes  = Join-Path $root 'Runtimes'
    Workspace = Join-Path $root 'Workspace'
    Logs      = Join-Path $root 'Logs'
}

foreach ($d in $dirs.Values) {
    if (-not (Test-Path -LiteralPath $d)) {
        if ($PSCmdlet.ShouldProcess($d, 'Create directory')) {
            [void][IO.Directory]::CreateDirectory($d)
        }
    }
}

$moved = 0
$skipped = 0

function Move-EntrySafe([string]$Src, [string]$Dst) {
    if (-not (Test-Path -LiteralPath $Src)) { return }
    if (Test-Path -LiteralPath $Dst) {
        if ((Test-Path -LiteralPath $Src -PathType Container) -and (Test-Path -LiteralPath $Dst -PathType Container)) {
            Get-ChildItem -LiteralPath $Src -Force | ForEach-Object {
                Move-EntrySafe -Src $_.FullName -Dst (Join-Path $Dst $_.Name)
            }
            if (-not $CopyOnly -and -not (Get-ChildItem -LiteralPath $Src -Force | Select-Object -First 1)) {
                if ($PSCmdlet.ShouldProcess($Src, 'Remove empty directory')) {
                    Remove-Item -LiteralPath $Src -Force
                }
            }
            return
        }
        Write-Host "SKIP (exists): $Dst" -ForegroundColor DarkGray
        $script:skipped++
        return
    }

    $parent = Split-Path -Parent $Dst
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        if ($PSCmdlet.ShouldProcess($parent, 'Create directory')) {
            [void][IO.Directory]::CreateDirectory($parent)
        }
    }

    $verb = if ($CopyOnly) { 'Copy' } else { 'Move' }
    if ($PSCmdlet.ShouldProcess("$Src -> $Dst", $verb)) {
        if ($CopyOnly) {
            Copy-Item -LiteralPath $Src -Destination $Dst -Recurse
        } else {
            $srcDrive = [IO.Path]::GetPathRoot($Src)
            $dstDrive = [IO.Path]::GetPathRoot($Dst)
            if ($srcDrive -ieq $dstDrive) {
                Move-Item -LiteralPath $Src -Destination $Dst
            } else {
                Copy-Item -LiteralPath $Src -Destination $Dst -Recurse
                Remove-Item -LiteralPath $Src -Recurse -Force
            }
        }
        Write-Host "${verb}: $Src -> $Dst" -ForegroundColor Cyan
        $script:moved++
    }
}

$legacyAppDirs = @(
    (Join-Path $env:LOCALAPPDATA 'ASDK\Local Agentic Hydra'),
    (Join-Path $env:LOCALAPPDATA 'Gemma OpenCode')
)

foreach ($legacy in $legacyAppDirs) {
    if (-not (Test-Path -LiteralPath $legacy)) { continue }
    Write-Host "`nMigrating app data from: $legacy" -ForegroundColor Green

    Move-EntrySafe (Join-Path $legacy 'Settings.json') (Join-Path $dirs.Config 'Settings.json')
    Move-EntrySafe (Join-Path $legacy 'Chats.json')    (Join-Path $dirs.Data 'Chats.json')
    Move-EntrySafe (Join-Path $legacy 'Prompts.json')  (Join-Path $dirs.Data 'Prompts.json')
    Move-EntrySafe (Join-Path $legacy 'app.log')       (Join-Path $dirs.Logs 'App.log')
    Move-EntrySafe (Join-Path $legacy 'app.log.1')     (Join-Path $dirs.Logs 'App.log.1')
    Get-ChildItem -LiteralPath $legacy -Filter 'llama-*.log' -File -ErrorAction SilentlyContinue | ForEach-Object {
        Move-EntrySafe $_.FullName (Join-Path $dirs.Logs $_.Name)
    }
    Get-ChildItem -LiteralPath $legacy -Filter 'Settings.json*.bak' -File -ErrorAction SilentlyContinue | ForEach-Object {
        Move-EntrySafe $_.FullName (Join-Path $dirs.Config $_.Name)
    }
    Move-EntrySafe (Join-Path $legacy 'Models')        $dirs.Models
    Move-EntrySafe (Join-Path $legacy 'Runtimes')      $dirs.Runtimes
    Move-EntrySafe (Join-Path $legacy 'Workspace')     $dirs.Workspace
    Move-EntrySafe (Join-Path $legacy 'Config')        $dirs.Config
    Move-EntrySafe (Join-Path $legacy 'Data')          $dirs.Data
    Move-EntrySafe (Join-Path $legacy 'Logs')          $dirs.Logs

    if (-not $CopyOnly -and (Test-Path -LiteralPath $legacy) -and -not (Get-ChildItem -LiteralPath $legacy -Force | Select-Object -First 1)) {
        if ($PSCmdlet.ShouldProcess($legacy, 'Remove empty legacy directory')) {
            Remove-Item -LiteralPath $legacy -Force
        }
    }
}

if ($ModelsSource) {
    if (-not (Test-Path -LiteralPath $ModelsSource)) {
        Write-Warning "ModelsSource not found: $ModelsSource"
    } else {
        Write-Host "`nMigrating models from: $ModelsSource" -ForegroundColor Green
        Get-ChildItem -LiteralPath $ModelsSource -Force | ForEach-Object {
            Move-EntrySafe -Src $_.FullName -Dst (Join-Path $dirs.Models $_.Name)
        }
        $settingsPath = Join-Path $dirs.Config 'Settings.json'
        if ((Test-Path -LiteralPath $settingsPath) -and $PSCmdlet.ShouldProcess($settingsPath, 'Update ModelRoot to default Models folder')) {
            $json = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
            if ($json.ModelRoot -and ($json.ModelRoot.TrimEnd('\') -ieq $ModelsSource.TrimEnd('\'))) {
                $json.ModelRoot = ''
                $json | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $settingsPath -Encoding UTF8
                Write-Host "Updated ModelRoot in Settings.json to use default $($dirs.Models)" -ForegroundColor Cyan
            }
        }
    }
}

if ($RuntimesSource) {
    if (-not (Test-Path -LiteralPath $RuntimesSource)) {
        Write-Warning "RuntimesSource not found: $RuntimesSource"
    } else {
        Write-Host "`nMigrating runtimes from: $RuntimesSource" -ForegroundColor Green
        Get-ChildItem -LiteralPath $RuntimesSource -Force | ForEach-Object {
            Move-EntrySafe -Src $_.FullName -Dst (Join-Path $dirs.Runtimes $_.Name)
        }
    }
}

Write-Host "`nDone. Root: $root ($moved transferred, $skipped skipped)." -ForegroundColor Green
