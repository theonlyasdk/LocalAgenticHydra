[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingConvertToSecureStringWithPlainText', '', Justification = 'The API key is user input encrypted for at-rest storage with DPAPI, not used as a credential here.')]
param()
function Get-LocalModelChatProviderSamples {
    $samples = @{}
    if (-not [IO.File]::Exists($chatHistoryPath)) { return $samples }
    try {
        $history = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($chatHistoryPath))
        foreach ($chat in $history) {
            foreach ($message in $chat.Messages) {
                if (-not $message.provider -or $message.tokensPerSecond -le 0 -or -not $message.createdAt) { continue }
                $previous = $samples[$message.provider]
                if (-not $previous -or [DateTimeOffset]$message.createdAt -gt [DateTimeOffset]$previous.createdAt) {
                    $samples[$message.provider] = $message
                }
            }
        }
    } catch {
        Write-LocalModelChatLog "Could not read provider samples: $($_.Exception.Message)" 'Warning'
    }
    return $samples
}

$localModelChatSettingsWorker = {
    param($Operation, $Options, $Progress, $Cancel)
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.Net.Http
    $api = [Net.Http.HttpClient]::new()
    $api.Timeout = [TimeSpan]::FromSeconds(25)
    $api.DefaultRequestHeaders.UserAgent.ParseAdd('LocalModelChat/1.0')
    $token = $Cancel.Token
    $stage = $null
    try {
        if ($Operation -eq 'models') {
            if ($Options.Key) { $api.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Options.Key) }
            $response = $api.GetAsync("$($Options.Url)/models", $token).GetAwaiter().GetResult()
            try {
                if (-not $response.IsSuccessStatusCode) { throw "The server returned HTTP $([int]$response.StatusCode)." }
                $result = ConvertFrom-Json -InputObject $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                if (-not $result.PSObject.Properties['data']) { throw 'The reply did not contain an OpenAI-compatible model list.' }
                foreach ($entry in $result.data) { if ($entry.id) { [string]$entry.id } }
            } finally { $response.Dispose() }
            return
        }
        $Progress.Text = 'Finding the latest matching llama.cpp build...'
        $response = $api.GetAsync('https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=12', $token).GetAwaiter().GetResult()
        try {
            [void]$response.EnsureSuccessStatusCode()
            $releases = ConvertFrom-Json -InputObject $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        } finally { $response.Dispose() }
        $suffix = "bin-win-$($Options.Package)-$($Options.Arch).zip"
        $asset = $null
        foreach ($release in $releases) {
            if ($release.tag_name -notmatch '^b\d+$') { continue }
            $filename = "llama-$($release.tag_name)-$suffix"
            $asset = $release.assets | Where-Object Name -EQ $filename | Select-Object -First 1
            if ($asset) { break }
        }
        if (-not $asset) { throw 'No matching Windows archive was found in recent llama.cpp releases.' }
        $tag = $release.tag_name
        $url = "https://github.com/ggml-org/llama.cpp/releases/download/$tag/$filename"
        if ($asset.browser_download_url -ne $url -or $asset.digest -notmatch '^sha256:[a-f0-9]{64}$') {
            throw 'The release did not provide the expected URL and SHA-256 digest.'
        }
        $destination = Join-Path $Options.Root "$tag-$($Options.Package)-$($Options.Arch)"
        if (Test-Path -LiteralPath $destination) {
            if (Get-ChildItem -LiteralPath $destination -Recurse -Filter 'llama-server.exe' -File) { return $tag }
            throw 'An incomplete runtime folder is already present at the installation path.'
        }
        [void][IO.Directory]::CreateDirectory($Options.Root)
        $stage = Join-Path $Options.Root ('.install-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($stage)
        $archive = Join-Path $stage 'runtime.zip'
        $Progress.Text = "Downloading llama.cpp $tag ($([Math]::Round($asset.size / 1MB)) MiB)..."
        $response = $api.GetAsync($url, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $token).GetAwaiter().GetResult()
        try {
            [void]$response.EnsureSuccessStatusCode()
            $inputStream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
            $outputStream = [IO.File]::Open($archive, 'CreateNew', 'Write', 'None')
            try {
                $buffer = [byte[]]::new(512KB)
                $received = 0L
                while ($true) {
                    $token.ThrowIfCancellationRequested()
                    $read = $inputStream.ReadAsync($buffer, 0, $buffer.Length, $token)
                    if (-not $read.IsCompleted) {
                        $idle = [Diagnostics.Stopwatch]::StartNew()
                        while (-not $read.Wait(125)) {
                            $token.ThrowIfCancellationRequested()
                            if ($idle.Elapsed.TotalSeconds -ge 30) { throw 'The runtime download stopped responding.' }
                        }
                    }
                    $count = $read.GetAwaiter().GetResult()
                    if (-not $count) { break }
                    $received += $count
                    if ($received -gt $asset.size) { throw 'The archive exceeded the official download size.' }
                    $outputStream.Write($buffer, 0, $count)
                    $Progress.Text = 'Downloading llama.cpp {0} ({1:N1} of {2:N1} MiB)...' -f $tag, ($received / 1MB), ($asset.size / 1MB)
                }
            } finally { $outputStream.Dispose(); $inputStream.Dispose() }
        } finally { $response.Dispose() }
        $token.ThrowIfCancellationRequested()
        $Progress.Text = "Verifying llama.cpp $tag..."
        if ((Get-Item -LiteralPath $archive).Length -ne $asset.size -or
            ('sha256:' + (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash) -ne $asset.digest) {
            throw 'The downloaded archive did not match the official size and checksum.'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $expanded = Join-Path $stage 'package'
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $expanded)
        if (-not (Get-ChildItem -LiteralPath $expanded -Recurse -Filter 'llama-server.exe' -File)) {
            throw 'The archive did not contain llama-server.exe.'
        }
        $token.ThrowIfCancellationRequested()
        [IO.Directory]::Move($expanded, $destination)
        return $tag
    } finally {
        $api.Dispose()
        if ($stage -and [IO.Directory]::Exists($stage)) {
            $resolved = (Resolve-Path -LiteralPath $stage).Path
            $rootPath = (Resolve-Path -LiteralPath $Options.Root).Path
            if ([IO.Path]::GetDirectoryName($resolved) -eq $rootPath -and
                [IO.Path]::GetFileName($resolved) -match '^\.install-[a-f0-9]{32}$') {
                [IO.Directory]::Delete($resolved, $true)
            }
        }
    }
}

function Set-LocalModelChatLaunchDefaults([switch]$SkipLan) {
    $window.FindName('ContextSize').Text = [string]$script:localModelChatSettings.DefaultContext
    $window.FindName('Threads').Text = [string]$script:localModelChatSettings.DefaultThreads
    $window.FindName('BatchSize').Text = [string]$script:localModelChatSettings.DefaultBatch
    $window.FindName('Headroom').Text = [string]$script:localModelChatSettings.DefaultHeadroom
    if (-not $SkipLan -and -not $script:server) { $lanAccess.IsChecked = [bool]$script:localModelChatSettings.DefaultLan }
}

function Open-LocalModelChatSettings {
    [xml]$markup = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Settings.xaml'))
    $dialog = [Windows.Markup.XamlReader]::Load([System.Xml.XmlNodeReader]::new($markup))
    Enable-LocalModelChatSmoothScroll $dialog
    $dialog.Resources.MergedDictionaries.Add($window.Resources)
    foreach ($iconName in 'box','folder-open','refresh-cw','trash-2') {
        $dialog.Resources.Add("Icon-$iconName", $script:localModelChatIcons[$iconName])
    }
    $dialog.Owner = $window
    $dialog.Icon = $window.Icon
    $work = Get-WindowWorkArea $window
    $dialog.MaxHeight = [Math]::Max($dialog.MinHeight, $work.Height)
    $dialog.MaxWidth = [Math]::Max($dialog.MinWidth, $work.Width)
    $ui = @{}
    foreach ($name in 'RuntimeSource','RuntimePath','BrowseRuntime','RuntimeDevice','RuntimePackage','InstallRuntime','RuntimeSummary',
        'ChatServer','ExternalFields','ProviderHint','ProviderTitle','ProviderFeatures','ProviderPerformance','ProviderSample','ProviderDocs',
        'ServerUrl','ServerModel','ServerKey','ForgetKey','KeyHint','LoadModels','RemoteModels',
        'ReplyTokens','Temperature','AutoTitles','TokenFade','SmoothScroll','ChatAutoStart','SendShortcut','DefaultContext','DefaultThreads','DefaultBatch','DefaultHeadroom','DefaultLan',
        'ManagedModels','ManagedModelsEmpty','ManagedModelCount','ManageGetModels','ManageRefresh','ThinkingRandom','ThinkingPatterns',
        'ModelsPath','AppDataPath','RuntimeFolderPath','SettingsModelsFolder','SettingsChooseModels','SettingsDataFolder','SettingsRuntimeFolder','SettingsAppLog',
        'ExportSettings','RestoreSettings','SaveSettings','SettingsStatus') { $ui[$name] = $dialog.FindName($name) }
    $sources = @('Auto', 'Managed', 'Custom')
    $cloudProviders = @('OpenAI', 'Gemini', 'NVIDIA NIM', 'OpenRouter', 'Groq', 'DeepSeek')
    $providers = @('Local', 'Ollama', 'LM Studio', 'vLLM', 'llama.cpp server', 'KoboldCpp', 'Jan', 'Lemonade', 'FastFlowLM', 'Foundry Local') + $cloudProviders + @('Custom')
    $packages = @('cpu', 'vulkan')
    $autoStartModes = @('Ask', 'Always', 'Never')
    $providerUrls = @{
        Ollama = 'http://127.0.0.1:11434/v1'; 'LM Studio' = 'http://127.0.0.1:1234/v1'
        vLLM = 'http://127.0.0.1:8000/v1'; 'llama.cpp server' = 'http://127.0.0.1:8080/v1'
        KoboldCpp = 'http://127.0.0.1:5001/v1'; Jan = 'http://127.0.0.1:1337/v1'
        Lemonade = 'http://127.0.0.1:13305/v1'; FastFlowLM = 'http://127.0.0.1:52625/v1'
        'Foundry Local' = ''; Custom = ''
    }
    $providerHints = @{
        KoboldCpp = 'Load a GGUF in KoboldCpp and leave its server running.'
        Jan = 'Start the Local API Server in Jan. Enter its API key if one is configured.'
        Lemonade = 'Start Lemonade Server and select one of its available models.'
        FastFlowLM = 'Start flm serve with a model supported by your Ryzen AI NPU.'
        'Foundry Local' = 'Run foundry server status and paste the reported endpoint with /v1 appended. The port can change after a restart.'
    }
    foreach ($name in $cloudProviders) { $providerUrls[$name] = $localModelChatProviderDetails[$name].BaseUrl }
    $original = $script:localModelChatSettings
    $ui.RuntimeSource.ItemsSource = @('Automatic detection', 'Local Model Chat-managed llama.cpp', 'Choose an existing executable')
    $ui.RuntimeSource.SelectedIndex = [Math]::Max(0, [array]::IndexOf($sources, $original.RuntimeSource))
    $ui.RuntimeDevice.ItemsSource = @('Auto', 'CPU only')
    $ui.RuntimeDevice.SelectedItem = $original.RuntimeDevice
    if ($ui.RuntimeDevice.SelectedIndex -lt 0) { $ui.RuntimeDevice.SelectedIndex = 0 }
    $ui.RuntimePackage.ItemsSource = @('CPU', 'Vulkan GPU')
    $ui.RuntimePackage.SelectedIndex = [Math]::Max(0, [array]::IndexOf($packages, $original.RuntimePackage))
    $ui.ChatServer.ItemsSource = @("Local Model Chat local $(Get-LocalModelChatSelectedBrand $picker.SelectedItem)") + @(foreach ($name in $providers[1..($providers.Count - 2)]) {
        if ($localModelChatProviderDetails[$name].Label) { $localModelChatProviderDetails[$name].Label } else { $name }
    }) + @('Custom OpenAI-compatible server')
    $ui.ChatServer.SelectedIndex = [Math]::Max(0, [array]::IndexOf($providers, $original.ChatServer))
    $ui.ChatAutoStart.ItemsSource = @('Ask first', 'Always start and send', 'Never start from chat')
    $ui.ChatAutoStart.SelectedIndex = [Math]::Max(0, [array]::IndexOf($autoStartModes, $original.ChatAutoStart))
    $ui.SendShortcut.ItemsSource = @('Enter', 'Ctrl+Enter')
    $ui.SendShortcut.SelectedIndex = if ($original.SendShortcut -eq 'Ctrl+Enter') { 1 } else { 0 }
    $ui.ThinkingRandom.IsChecked = [bool]$original.ThinkingRandom
    $selectedThinking = Get-LocalModelChatThinkingPattern $original.ThinkingPattern
    foreach ($pattern in $localModelChatThinkingPatterns) {
        $preview = New-LocalModelChatThinkingPreview $pattern
        [void]$ui.ThinkingPatterns.Items.Add($preview)
        if ($pattern.Id -eq $selectedThinking.Id) { $ui.ThinkingPatterns.SelectedItem = $preview }
    }
    foreach ($name in 'RuntimePath','ServerUrl','ServerModel','ReplyTokens','Temperature','DefaultContext','DefaultThreads','DefaultBatch','DefaultHeadroom') {
        $ui[$name].Text = [string]$original[$name]
        Set-LocalModelChatTextMenu $ui[$name]
    }
    foreach ($name in 'AutoTitles','TokenFade','SmoothScroll','DefaultLan') { $ui[$name].IsChecked = [bool]$original[$name] }
    $ui.ModelsPath.Text = $modelRoot
    $ui.AppDataPath.Text = $folder
    $ui.RuntimeFolderPath.Text = $localModelChatRuntimeRoot
    foreach ($name in 'ModelsPath','AppDataPath','RuntimeFolderPath') { Set-LocalModelChatTextMenu $ui[$name] -ReadOnly }
    $ui.KeyHint.Text = if ($original.ServerSecret) { 'A key is saved for the current URL. Leave blank to keep it for that URL.' } else { 'Saved keys are encrypted for your Windows account.' }
    if ($original.ChatServer -ne 'Local' -and $original.ServerModels.Count) {
        $ui.RemoteModels.ItemsSource = @($original.ServerModels)
        $ui.RemoteModels.Visibility = 'Visible'
    }
    $ui.SettingsStatus.Text = $script:localModelChatSettingsIssue
    $detected = (Resolve-LocalModelChatRuntime 'Auto').Executable
    $samples = Get-LocalModelChatProviderSamples
    $state = @{ Job = $null; Closing = $false; RuntimeMode = $null; CustomPath = $original.RuntimePath; ModelDiscovery = $null; ModelRoot = $modelRoot }
    $poll = [Windows.Threading.DispatcherTimer]::new()
    $poll.Interval = [TimeSpan]::FromMilliseconds(180)

    function Update-ManagedModels {
        $pathBefore = $ui.ManagedModels.SelectedItem.Path
        $rows = @(Get-LocalModelChatLibraryRows | Sort-Object Name)
        $ui.ManagedModels.ItemsSource = $rows
        $ui.ManagedModels.SelectedItem = $rows | Where-Object Path -EQ $pathBefore | Select-Object -First 1
        $ui.ManagedModelCount.Text = if ($rows.Count -eq 1) { '1 available model' } else { "$($rows.Count) available models" }
        $ui.ManagedModelsEmpty.Visibility = if ($rows.Count) { 'Collapsed' } else { 'Visible' }
    }

    function Update-SettingsDialog {
        $enabled = -not $state.Job
        $mode = $sources[$ui.RuntimeSource.SelectedIndex]
        if ($state.RuntimeMode -eq 'Custom') { $state.CustomPath = $ui.RuntimePath.Text }
        $custom = $mode -eq 'Custom'
        $ui.RuntimePath.IsReadOnly = -not $custom
        $ui.RuntimePath.IsEnabled = $enabled
        $ui.BrowseRuntime.IsEnabled = $enabled -and $custom
        foreach ($name in 'RuntimeSource','RuntimeDevice','ChatServer','ExternalFields','SaveSettings','ManagedModels','ManageRefresh','SettingsChooseModels','ExportSettings','RestoreSettings') {
            $ui[$name].IsEnabled = $enabled
        }
        $ui.RuntimePackage.IsEnabled = $enabled -and $mode -ne 'Auto'
        $ui.InstallRuntime.IsEnabled = $ui.RuntimePackage.IsEnabled
        $ui.ManageGetModels.IsEnabled = $enabled -and -not $script:server
        $ui.ExternalFields.Visibility = if ($ui.ChatServer.SelectedIndex -eq 0) { 'Collapsed' } else { 'Visible' }
        $provider = $providers[$ui.ChatServer.SelectedIndex]
        $details = $localModelChatProviderDetails[$provider]
        $ui.ProviderHint.Text = if ($details.Cloud) { 'Enter a provider API key and choose a chat model. Chat requests, including automatic titles, go to this provider.' }
            elseif ($providerHints[$provider]) { $providerHints[$provider] }
            else { 'Start your inference server, then test its connection and choose a model.' }
        $ui.ProviderTitle.Text = [string]$ui.ChatServer.SelectedItem
        $ui.ProviderFeatures.Text = $details.Features
        $ui.ProviderPerformance.Text = $details.Performance
        $ui.ProviderDocs.Tag = $details.Docs
        $ui.ProviderDocs.Visibility = if ($details.Docs) { 'Visible' } else { 'Collapsed' }
        $sample = $samples[$provider]
        $ui.ProviderSample.Text = if ($sample) {
            $rate = '{0:N1} tok/s' -f $sample.tokensPerSecond
            if ($sample.rateEstimated) { $rate = "~$rate" }
            "Last measured in LocalModelChat: $rate ($($sample.modelShortName))"
        } elseif ($provider -eq 'Local' -and $script:ready -and $decodeSpeed.Text) { $decodeSpeed.Text }
        else { 'Send a chat message to see measured speed when the server provides token stats.' }
        $selectedPackage = $packages[$ui.RuntimePackage.SelectedIndex]
        $installed = Get-LocalModelChatManagedRuntime $selectedPackage
        if ($mode -eq 'Auto') { $ui.RuntimePath.Text = [string]$detected.FullName }
        elseif ($mode -eq 'Managed') { $ui.RuntimePath.Text = [string]$installed.FullName }
        elseif ($state.RuntimeMode -ne 'Custom') {
            $ui.RuntimePath.Text = if ($state.CustomPath) { $state.CustomPath } else { [string]$detected.FullName }
        }
        $state.RuntimeMode = $mode
        $ui.RuntimeSummary.Text = if ($mode -eq 'Auto') {
            if ($detected) { 'Automatic detection found this executable. Choose the managed runtime to install a build.' }
            else { 'No executable detected. Choose the managed runtime to install a build, or browse to an existing executable.' }
        } elseif ($installed) { "Installed: $($installed.FullName)" }
            else { 'Download a verified Windows archive from the official llama.cpp releases.' }
    }

    function Get-SettingsServerKey([string]$BaseUrl) {
        if ($ui.ForgetKey.IsChecked) { return '' }
        if ($ui.ServerKey.Password) { return $ui.ServerKey.Password.Trim() }
        if ($BaseUrl -ceq $original.ServerUrl) { return Get-LocalModelChatSecret $original.ServerSecret }
        return ''
    }

    function Get-SettingsServerConnection([string]$Provider) {
        $serverBase = Resolve-LocalModelChatServerUrl $ui.ServerUrl.Text
        $key = Get-SettingsServerKey $serverBase
        if ($localModelChatProviderDetails[$Provider].Cloud) {
            if (([uri]$serverBase).Scheme -ne 'https') { throw 'Use an HTTPS URL for a cloud inference provider.' }
            if (-not $key) { throw "Enter an API key for $Provider." }
        }
        return @{ Url = $serverBase; Key = $key }
    }

    function Read-SettingsInteger([string]$ControlName, [string]$Label, [int]$Minimum, [int]$Maximum, [switch]$Optional) {
        $value = $ui[$ControlName].Text.Trim()
        if (-not $value -and $Optional) { return '' }
        $number = 0
        if (-not [int]::TryParse($value, [ref]$number) -or $number -lt $Minimum -or $number -gt $Maximum) {
            throw "$Label must be a whole number from $Minimum to $Maximum."
        }
        return $number
    }

    function Start-SettingsJob([string]$Operation, $Options, [string]$Message, $Entry) {
        $worker = [PowerShell]::Create()
        $cancel = [Threading.CancellationTokenSource]::new()
        $progress = [hashtable]::Synchronized(@{ Text = $Message; Bytes = 0L; Part = 0; Verifying = $false; Streams = 0 })
        try {
            if ($Operation -in 'model-source','model-download') {
                $hubAction = if ($Operation -eq 'model-source') { 'files' } else { 'download' }
                [void]$worker.AddScript($hubWorker.ToString()).AddArgument($hubAction).AddArgument($Options).
                    AddArgument($cancel).AddArgument($progress).AddArgument($hubTransferSource)
            } else {
                [void]$worker.AddScript($localModelChatSettingsWorker.ToString()).AddArgument($Operation).
                    AddArgument($Options).AddArgument($progress).AddArgument($cancel)
            }
            $handle = $worker.BeginInvoke()
            $state.Job = @{ Kind = $Operation; Worker = $worker; Cancel = $cancel; Handle = $handle; Progress = $progress; Entry = $Entry; Options = $Options }
            $ui.SettingsStatus.Text = $Message
            Update-SettingsDialog
        } catch {
            $worker.Dispose()
            $cancel.Dispose()
            throw
        }
    }

    $ui.RuntimeSource.Add_SelectionChanged({ Update-SettingsDialog })
    $ui.RuntimePackage.Add_SelectionChanged({ Update-SettingsDialog })
    $ui.ChatServer.Add_SelectionChanged({
        $provider = $providers[$ui.ChatServer.SelectedIndex]
        if ($provider -ne 'Local') {
            $ui.ServerUrl.Text = if ($provider -eq $original.ChatServer) { $original.ServerUrl } else { $providerUrls[$provider] }
            $ui.ServerModel.Text = if ($provider -eq $original.ChatServer) { $original.ServerModel } else { '' }
            $ui.ServerKey.Clear()
            $ui.ForgetKey.IsChecked = $false
            $ui.RemoteModels.Visibility = 'Collapsed'
        }
        Update-SettingsDialog
    })
    $ui.BrowseRuntime.Add_Click({
        $browseExe = [Microsoft.Win32.OpenFileDialog]::new()
        $browseExe.Title = 'Choose llama-server.exe'
        $browseExe.Filter = 'llama.cpp server (llama-server.exe)|llama-server.exe'
        if ($browseExe.ShowDialog($dialog)) { $ui.RuntimePath.Text = $browseExe.FileName }
    })
    $ui.InstallRuntime.Add_Click({
        try {
            $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
            Start-SettingsJob 'install' @{ Root = $localModelChatRuntimeRoot; Arch = $arch; Package = $packages[$ui.RuntimePackage.SelectedIndex] } 'Checking llama.cpp releases...'
        } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
    })
    $ui.LoadModels.Add_Click({
        try {
            $provider = $providers[$ui.ChatServer.SelectedIndex]
            $connection = Get-SettingsServerConnection $provider
            $connection.Provider = $provider
            $ui.RemoteModels.Visibility = 'Collapsed'
            Start-SettingsJob 'models' $connection 'Checking the server...'
        } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
    })
    $ui.RemoteModels.Add_SelectionChanged({
        if ($ui.RemoteModels.SelectedItem) { $ui.ServerModel.Text = [string]$ui.RemoteModels.SelectedItem }
    })
    $ui.ProviderDocs.Add_Click({
        param($sender, $eventArgs)
        if ($sender.Tag) { Start-Process -FilePath $sender.Tag }
    })
    $ui.ManageGetModels.Add_Click({
        try { Show-ModelDownloadDialog $dialog; Update-ManagedModels }
        catch { [void](Show-LocalModelChatDialog -Owner $dialog -Title 'Could not open downloader' -Message $_.Exception.Message -Kind Error) }
    })
    $ui.ManageRefresh.Add_Click({
        try { Update-LocalModelChatLibrary; Update-ManagedModels; $ui.SettingsStatus.Text = 'Model library refreshed.' }
        catch { [void](Show-LocalModelChatDialog -Owner $dialog -Title 'Could not refresh models' -Message $_.Exception.Message -Kind Error) }
    })
    $ui.ManagedModels.AddHandler([Windows.Controls.Primitives.ButtonBase]::ClickEvent, [Windows.RoutedEventHandler]{
        param($sender, $eventArgs)
        $action = $eventArgs.OriginalSource
        if ($action -isnot [Windows.Controls.Button] -or $state.Job -or -not $action.DataContext.Entry -or
            $action.Tag -notin 'locate','remove','redownload') { return }
        $eventArgs.Handled = $true
        $entry = $action.DataContext.Entry
        try {
            switch ($action.Tag) {
                'locate' { Show-LocalModelChatFile $entry.Path }
                'remove' {
                    if (Remove-LocalModelChatLibraryModel $dialog $entry) {
                        Update-ManagedModels
                        $ui.SettingsStatus.Text = "Removed $($entry.Name) from the picker."
                    }
                }
                'redownload' {
                    if ($script:server -and $script:activeModel.Path -eq $entry.Path) { throw 'Stop the server before redownloading the active model.' }
                    $choice = Show-LocalModelChatDialog -Owner $dialog -Title 'Redownload model?' -Message "Download a fresh copy of '$($entry.Name)' from Hugging Face? Local Model Chat verifies the download before replacing the old files." -Accept 'Redownload' -Cancel 'Keep model'
                    if (-not $choice.Accepted) { return }
                    $record = Get-LocalModelChatDownloadRecord $entry
                    if ($record) {
                        $payload = New-LocalModelChatReinstallPayload $entry $record
                        Start-SettingsJob 'model-download' $payload "Downloading $($entry.Name)..." $entry
                    } else {
                        $sourceChoice = Show-LocalModelChatDialog -Owner $dialog -Title 'Find the original download' -Message 'This download was made before Local Model Chat kept source records.' -InputLabel 'Hugging Face repository ID or URL' -Accept 'Find model' -Cancel 'Cancel'
                        if (-not $sourceChoice.Accepted) { return }
                        $repositoryId = ($sourceChoice.Text -replace '^https://huggingface\.co/', '').TrimEnd('/')
                        Start-SettingsJob 'model-source' $repositoryId 'Looking up the original model on Hugging Face...' $entry
                    }
                }
            }
        } catch {
            Update-ManagedModels
            [void](Show-LocalModelChatDialog -Owner $dialog -Title 'Model action failed' -Message $_.Exception.Message -Kind Error)
        }
    })
    foreach ($entry in @(@('SettingsModelsFolder','ModelsPath'), @('SettingsDataFolder','AppDataPath'), @('SettingsRuntimeFolder','RuntimeFolderPath'))) {
        $ui[$entry[0]].Tag = $ui[$entry[1]].Text
        $ui[$entry[0]].Add_Click({
            param($sender, $eventArgs)
            try {
                [void][IO.Directory]::CreateDirectory($sender.Tag)
                Start-Process explorer.exe -ArgumentList ('"{0}"' -f $sender.Tag)
            } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
        })
    }
    $ui.SettingsChooseModels.Add_Click({
        $browse = [Windows.Forms.FolderBrowserDialog]::new()
        $browse.Description = 'Choose the folder that contains your GGUF models'
        $browse.SelectedPath = $state.ModelRoot
        if ($browse.ShowDialog($dialog) -eq [Windows.Forms.DialogResult]::OK) {
            $state.ModelRoot = $browse.SelectedPath
            $ui.ModelsPath.Text = $state.ModelRoot
            $ui.SettingsStatus.Text = 'Save to use the new model library.'
        }
    })
    $ui.SettingsAppLog.Add_Click({
        try {
            $logPath = Get-LocalModelChatLogPath
            if (-not [IO.File]::Exists($logPath)) { Write-LocalModelChatLog 'Application log opened from Settings.' }
            Start-Process -FilePath notepad.exe -ArgumentList (ConvertTo-ProcessArgument $logPath)
        } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
    })
    $ui.ExportSettings.Add_Click({
        $save = [Microsoft.Win32.SaveFileDialog]::new()
        $save.Title = 'Back up Local Model Chat'
        $save.Filter = 'Zip archive (*.zip)|*.zip'
        $save.FileName = 'LocalModelChat-backup.zip'
        if (-not $save.ShowDialog($dialog)) { return }
        try {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $archive = [IO.Compression.ZipFile]::Open($save.FileName, [IO.Compression.ZipArchiveMode]::Create)
            try {
                foreach ($name in 'Settings.json', 'Chats.json') {
                    $source = Join-Path $folder $name
                    if ([IO.File]::Exists($source)) {
                        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $source, $name, [IO.Compression.CompressionLevel]::Optimal)
                    }
                }
            } finally { $archive.Dispose() }
            $ui.SettingsStatus.Text = "Backup saved to $($save.FileName). API keys stay encrypted for this Windows account."
        } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
    })
    $ui.RestoreSettings.Add_Click({
        $open = [Microsoft.Win32.OpenFileDialog]::new()
        $open.Title = 'Restore Local Model Chat backup'
        $open.Filter = 'Zip archive (*.zip)|*.zip'
        if (-not $open.ShowDialog($dialog)) { return }
        try {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $stage = Join-Path ([IO.Path]::GetTempPath()) ('LocalModelChatRestore-' + [guid]::NewGuid().ToString('N'))
            [void][IO.Directory]::CreateDirectory($stage)
            try {
                $archive = [IO.Compression.ZipFile]::OpenRead($open.FileName)
                try {
                    foreach ($name in 'Settings.json', 'Chats.json') {
                        $entry = $archive.GetEntry($name)
                        if ($entry) { [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $stage $name), $true) }
                    }
                } finally { $archive.Dispose() }
                $settingsFile = Join-Path $stage 'Settings.json'
                if (-not [IO.File]::Exists($settingsFile)) { throw 'The backup does not contain Settings.json.' }
                $loaded = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($settingsFile))
                $restored = Merge-LocalModelChatSettings $script:localModelChatSettings $loaded
                Save-LocalModelChatSettings $restored
                $script:localModelChatSettings = $restored
                $chats = Join-Path $stage 'Chats.json'
                if ([IO.File]::Exists($chats)) { [IO.File]::Copy($chats, $chatHistoryPath, $true) }
                $dialog.Close()
                [void](Show-LocalModelChatDialog -Title 'Backup restored' -Message 'Close and reopen Local Model Chat to use the restored settings and chats.')
            } finally {
                [IO.Directory]::Delete($stage, $true)
            }
        } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
    })
    $ui.SaveSettings.Add_Click({
        try {
            $next = $script:localModelChatSettings.Clone()
            $next.RuntimeSource = $sources[$ui.RuntimeSource.SelectedIndex]
            $next.RuntimePath = if ($next.RuntimeSource -eq 'Custom') { $ui.RuntimePath.Text.Trim().Trim('"') } else { $state.CustomPath }
            $next.RuntimeDevice = [string]$ui.RuntimeDevice.SelectedItem
            $next.RuntimePackage = $packages[$ui.RuntimePackage.SelectedIndex]
            if ($next.RuntimeSource -eq 'Custom') {
                if (-not $next.RuntimePath -or -not [IO.Path]::IsPathRooted($next.RuntimePath) -or
                    [IO.Path]::GetFileName($next.RuntimePath) -ne 'llama-server.exe' -or
                    -not (Test-Path -LiteralPath $next.RuntimePath -PathType Leaf)) { throw 'Choose an existing llama-server.exe.' }
            }
            if ($next.RuntimeSource -eq 'Managed' -and -not (Get-LocalModelChatManagedRuntime $next.RuntimePackage)) {
                throw 'Install the selected Windows build before choosing the managed runtime.'
            }
            $next.ChatServer = $providers[$ui.ChatServer.SelectedIndex]
            if ($next.ChatServer -ne 'Local') {
                $connection = Get-SettingsServerConnection $next.ChatServer
                $next.ServerUrl = $connection.Url
                $next.ServerModel = $ui.ServerModel.Text.Trim()
                if (-not $next.ServerModel) { throw 'Enter a model ID or select one from the server results.' }
                $key = $connection.Key
                $next.ServerSecret = if ($key) { ConvertTo-SecureString $key -AsPlainText -Force | ConvertFrom-SecureString } else { '' }
                $discovery = $state.ModelDiscovery
                if ($discovery -and $discovery.Connection.Provider -eq $next.ChatServer -and
                    $discovery.Connection.Url -ceq $next.ServerUrl -and $discovery.Connection.Key -ceq $key) {
                    $next.ServerModels = @($discovery.Models)
                } elseif ($original.ChatServer -ne $next.ChatServer -or $original.ServerUrl -cne $next.ServerUrl -or
                    (Get-LocalModelChatSecret $original.ServerSecret) -cne $key) {
                    $next.ServerModels = @()
                }
            }
            $next.ReplyTokens = Read-SettingsInteger 'ReplyTokens' 'Maximum reply tokens' 1 131072
            $temperature = $ui.Temperature.Text.Trim()
            if ($temperature) {
                $number = 0.0
                if (-not [double]::TryParse($temperature, [ref]$number) -or [double]::IsNaN($number) -or $number -lt 0 -or $number -gt 2) {
                    throw 'Temperature must be a number from 0 to 2.'
                }
                $temperature = $number
            }
            $next.Temperature = $temperature
            $next.ChatAutoStart = $autoStartModes[$ui.ChatAutoStart.SelectedIndex]
            $next.SendShortcut = [string]$ui.SendShortcut.SelectedItem
            $next.ThinkingRandom = [bool]$ui.ThinkingRandom.IsChecked
            $next.ThinkingPattern = (Get-LocalModelChatThinkingPattern $ui.ThinkingPatterns.SelectedItem.Tag.Pattern.Id).Id
            $next.DefaultContext = Read-SettingsInteger 'DefaultContext' 'Context tokens' 2048 1048576 -Optional
            $next.DefaultThreads = Read-SettingsInteger 'DefaultThreads' 'CPU threads' 1 256 -Optional
            $next.DefaultBatch = Read-SettingsInteger 'DefaultBatch' 'Prompt batch size' 1 8192 -Optional
            $next.DefaultHeadroom = Read-SettingsInteger 'DefaultHeadroom' 'VRAM headroom' 0 8192 -Optional
            foreach ($name in 'AutoTitles','TokenFade','SmoothScroll','DefaultLan') { $next[$name] = [bool]$ui[$name].IsChecked }
            $next.ModelRoot = if ($state.ModelRoot -ne $modelRoot) { $state.ModelRoot } else { $original.ModelRoot }
            Save-LocalModelChatSettings $next
            if ($next.ModelRoot -ne $original.ModelRoot) {
                $script:modelRoot = Resolve-LocalModelChatModelRoot
                $script:tunedModelPath = Resolve-LocalModelChatTunedModelPath
                $modelRoot = $script:modelRoot
                Update-LocalModelChatLibrary
            }
            if ('DefaultContext','DefaultThreads','DefaultBatch','DefaultHeadroom','DefaultLan' | Where-Object { $next[$_] -ne $original[$_] }) {
                Set-LocalModelChatLaunchDefaults
            }
            if ($script:chatLocalModelChat) { Update-LocalModelChatChatControls }
            $dialog.Close()
        } catch { $ui.SettingsStatus.Text = $_.Exception.Message }
    })
    $dialog.Add_Closing({
        param($sender, $eventArgs)
        if ($state.Job) {
            $eventArgs.Cancel = $true
            $state.Closing = $true
            $state.Job.Cancel.Cancel()
            $ui.SettingsStatus.Text = 'Cancelling...'
        }
    })
    $poll.Add_Tick({
        if (-not $state.Job) { return }
        $job = $state.Job
        if (-not $job.Handle.IsCompleted) {
            if (-not $state.Closing) {
                $ui.SettingsStatus.Text = if ($job.Kind -eq 'model-download') {
                    if ($job.Progress.Verifying) { 'Verifying model files...' }
                    else { 'Redownloading {0} of {1}...' -f (Format-DownloadSize $job.Progress.Bytes), (Format-DownloadSize $job.Options.Variant.Bytes) }
                } else { $job.Progress.Text }
            }
            return
        }
        $followup = $null
        try {
            $result = @($job.Worker.EndInvoke($job.Handle))
            if ($state.Closing) { return }
            if ($job.Kind -eq 'install') {
                $ui.RuntimeSource.SelectedIndex = 1
                $ui.SettingsStatus.Text = "llama.cpp $($result[0]) installed. Save to use this build."
            } elseif ($job.Kind -eq 'models') {
                $models = @($result | ForEach-Object { [string]$_ } | Sort-Object -Unique)
                $state.ModelDiscovery = @{ Connection = $job.Options; Models = $models }
                $ui.RemoteModels.ItemsSource = $models
                $ui.RemoteModels.Visibility = if ($models.Count) { 'Visible' } else { 'Collapsed' }
                if ($models.Count -eq 1 -and -not $ui.ServerModel.Text) { $ui.RemoteModels.SelectedIndex = 0 }
                $ui.SettingsStatus.Text = "Connected. $($models.Count) model IDs returned."
            } elseif ($job.Kind -eq 'model-source') {
                $repo = $result | Select-Object -First 1
                $variant = Get-HubVariants $repo $null | Where-Object EntryPath -EQ $job.Entry.Path | Select-Object -First 1
                if (-not $variant) { throw 'That repository did not match the downloaded variant.' }
                $record = @{ Repo = $repo.id; Revision = $repo.sha; SourcePath = $variant.SourcePath; Files = $variant.Files }
                $followup = New-LocalModelChatReinstallPayload $job.Entry $record
            } else {
                $null = Confirm-Gguf ([string]$result[0])
                Update-LocalModelChatLibrary
                Update-ManagedModels
                $ui.SettingsStatus.Text = "Redownloaded $($job.Entry.Name)."
            }
        } catch { if (-not $state.Closing) { $ui.SettingsStatus.Text = $_.Exception.GetBaseException().Message } }
        finally {
            $job.Worker.Dispose()
            $job.Cancel.Dispose()
            $state.Job = $null
            if ($state.Closing) { $dialog.Close() }
            elseif ($followup) {
                try { Start-SettingsJob 'model-download' $followup "Downloading $($job.Entry.Name)..." $job.Entry }
                catch { $ui.SettingsStatus.Text = $_.Exception.Message; Update-SettingsDialog }
            } else { Update-SettingsDialog }
        }
    })
    Update-ManagedModels
    Update-SettingsDialog
    $poll.Start()
    try { [void]$dialog.ShowDialog() } finally { $poll.Stop() }
}
