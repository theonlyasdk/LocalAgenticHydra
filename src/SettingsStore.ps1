$localModelChatSettingsPath = Join-Path $folder 'Settings.json'
$localModelChatRuntimeRoot = Join-Path $folder 'Runtimes'
$localModelChatProviderDetails = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'Providers.psd1')
$script:localModelChatSettings = @{
    RuntimeSource = 'Auto'; RuntimePath = ''; RuntimeDevice = 'Auto'; RuntimePackage = 'cpu'
    ChatServer = 'Local'; ServerUrl = ''; ServerModel = ''; ServerSecret = ''
    LastModelPath = ''; ServerModels = @(); ModelRoot = ''; TunedModelPath = ''
    ReplyTokens = 2048; Temperature = ''; AutoTitles = $true; TokenFade = $true; SmoothScroll = $true; ChatAutoStart = 'Ask'; SendShortcut = 'Enter'
    ThinkingRandom = $true; ThinkingPattern = 'tap'
    DefaultContext = ''; DefaultThreads = ''; DefaultBatch = ''; DefaultHeadroom = ''; DefaultLan = $false
}

function Get-LocalModelChatProviderDetails { return $localModelChatProviderDetails }

function Merge-LocalModelChatSettings([hashtable]$Defaults, $Loaded) {
    $merged = @{}
    foreach ($name in $Defaults.Keys) { $merged[$name] = $Defaults[$name] }
    if ($null -ne $Loaded) {
        foreach ($name in @($Defaults.Keys)) {
            $property = $Loaded.PSObject.Properties[$name]
            if ($property -and $null -ne $property.Value) { $merged[$name] = $property.Value }
        }
    }
    return $merged
}
$script:localModelChatSettingsIssue = ''
if (Test-Path -LiteralPath $localModelChatSettingsPath -PathType Leaf) {
    try {
        $loadedSettings = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($localModelChatSettingsPath))
        $script:localModelChatSettings = Merge-LocalModelChatSettings $script:localModelChatSettings $loadedSettings
    } catch { $script:localModelChatSettingsIssue = 'Saved settings could not be read. Defaults are in use.' }
}

function Save-LocalModelChatSettings([hashtable]$Values) {
    [void][IO.Directory]::CreateDirectory($folder)
    $temporary = "$localModelChatSettingsPath.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temporary, (ConvertTo-Json -InputObject $Values), [Text.UTF8Encoding]::new($false))
        if ([IO.File]::Exists($localModelChatSettingsPath)) { [IO.File]::Replace($temporary, $localModelChatSettingsPath, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $localModelChatSettingsPath) }
        $script:localModelChatSettings = $Values
        $script:localModelChatSettingsIssue = ''
    } finally {
        [IO.File]::Delete($temporary)
    }
}

function Get-LocalModelChatManagedRuntime([string]$Package) {
    $architecture = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
    Get-ChildItem -LiteralPath $localModelChatRuntimeRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -Match "^b\d+-$Package-$architecture$" |
        Sort-Object { [int]([regex]::Match($_.Name, '\d+').Value) } -Descending |
        ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Filter 'llama-server.exe' -File -Recurse } |
        Select-Object -First 1
}

function Get-LocalModelChatChatTarget {
    if ($script:localModelChatSettings.ChatServer -ne 'Local') {
        if (-not $script:localModelChatSettings.ServerUrl -or -not $script:localModelChatSettings.ServerModel) { return }
        return @{
            Url = $script:localModelChatSettings.ServerUrl; Model = $script:localModelChatSettings.ServerModel
            Name = "$($script:localModelChatSettings.ServerModel) ($($script:localModelChatSettings.ChatServer))"
            Secret = $script:localModelChatSettings.ServerSecret; Key = ''; IsLocal = $false; Provider = $script:localModelChatSettings.ChatServer
        }
    }
    if ($script:ready) {
        return @{ Url = "$script:url/v1"; Model = $script:activeModel.Id; Name = $script:activeModel.Name
            Secret = ''; Key = $script:key; IsLocal = $true; Provider = 'Local'
            ContextLimit = if ($script:reportedContext) { $script:reportedContext } else { $script:activeContext }
            ContextSource = if ($script:reportedContext) { 'reported' } else { 'configured' } }
    }
}

function Get-LocalModelChatSecret([string]$Encrypted) {
    if ($Encrypted) {
        return [Net.NetworkCredential]::new('', (ConvertTo-SecureString -String $Encrypted)).Password
    }
    return ''
}

function Resolve-LocalModelChatServerUrl([string]$Url) {
    $serverUri = $null
    if (-not [uri]::TryCreate($Url.Trim(), [UriKind]::Absolute, [ref]$serverUri) -or
        $serverUri.Scheme -notin 'http', 'https' -or $serverUri.UserInfo -or $serverUri.Query -or $serverUri.Fragment) {
        throw 'Enter an HTTP or HTTPS API base URL, such as http://127.0.0.1:11434/v1.'
    }
    return $serverUri.AbsoluteUri.TrimEnd('/')
}
