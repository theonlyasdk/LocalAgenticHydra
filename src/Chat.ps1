$chatHistoryPath = Join-Path $folder 'Chats.json'
. (Join-Path $PSScriptRoot 'ChatView.ps1')
$script:chatLocalModelChat = $null
$script:localModelChatChatSidebarWidth = 196
$chatReplyWorker = {
    param($Url, $Key, $Body, $Pieces, $Cancellation, $Metrics)
    $ErrorActionPreference = 'Stop'
    function Read-LocalModelChatResponseMetrics($Packet) {
        if ($Packet.timings.predicted_per_second) { $Metrics.TokensPerSecond = $Packet.timings.predicted_per_second }
        $usage = $Packet.usage
        $inputCount = if ($null -ne $usage.prompt_tokens) { $usage.prompt_tokens } else { $usage.input_tokens }
        $outputCount = if ($null -ne $usage.completion_tokens) { $usage.completion_tokens } else { $usage.output_tokens }
        $cacheCount = if ($null -ne $usage.prompt_tokens_details.cached_tokens) { $usage.prompt_tokens_details.cached_tokens }
            elseif ($null -ne $usage.input_tokens_details.cached_tokens) { $usage.input_tokens_details.cached_tokens }
            else { $usage.prompt_cache_hit_tokens }
        if ($null -eq $cacheCount -and $null -eq $Metrics.CachedTokens) { $cacheCount = $Packet.timings.cache_n }
        $fields = @{ InputTokens = $inputCount; CompletionTokens = $outputCount; TotalTokens = $usage.total_tokens; CachedTokens = $cacheCount }
        foreach ($name in $fields.Keys) {
            $number = 0L
            if ($null -ne $fields[$name] -and [long]::TryParse([string]$fields[$name], [ref]$number) -and $number -ge 0) {
                $Metrics[$name] = $number
            }
        }
    }
    Add-Type -AssemblyName System.Net.Http
    $token = $Cancellation.Token
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = -not ([uri]$Url).IsLoopback
    $http = [Net.Http.HttpClient]::new($handler)
    $http.Timeout = [TimeSpan]::FromSeconds(45)
    if ($Key) { $http.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Key) }
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, $Url)
    $request.Content = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json')
    try {
        $response = $http.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $token).GetAwaiter().GetResult()
        try {
            if (-not $response.IsSuccessStatusCode) {
                $detail = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                try { $detail = (ConvertFrom-Json -InputObject $detail).error.message } catch { $detail = '' }
                throw "The inference server returned HTTP $([int]$response.StatusCode). $detail"
            }
            if ($response.Content.Headers.ContentType.MediaType -ne 'text/event-stream') {
                $replyText = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $result = ConvertFrom-Json -InputObject $replyText
                Read-LocalModelChatResponseMetrics $result
                $reply = $result.choices[0].message.content
                if ($reply) { $Pieces.Enqueue([string]$reply) }
                return
            }
            $inputStream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
            $reader = [IO.StreamReader]::new($inputStream, [Text.Encoding]::UTF8)
            try {
                $receivedFinish = $false
                while ($true) {
                    $token.ThrowIfCancellationRequested()
                    $lineTask = $reader.ReadLineAsync()
                    if (-not $lineTask.IsCompleted) {
                        if (-not $lineTask.Wait(75)) {
                            $idle = [Diagnostics.Stopwatch]::StartNew()
                            while (-not $lineTask.Wait(125)) {
                                $token.ThrowIfCancellationRequested()
                                if ($idle.Elapsed.TotalSeconds -ge 180) { throw 'Timed out waiting for the next response from the inference server.' }
                            }
                        }
                    }
                    $line = $lineTask.GetAwaiter().GetResult()
                    if ($null -eq $line) {
                        if ($receivedFinish) { break }
                        throw 'The stream ended before the server finished the reply.'
                    }
                    if (-not $line.StartsWith('data:')) { continue }
                    $eventData = $line.Substring(5).TrimStart()
                    if ($eventData -eq '[DONE]') { break }
                    $chunk = ConvertFrom-Json -InputObject $eventData
                    if ($chunk.error.message) { throw $chunk.error.message }
                    if ($chunk.timings -or $chunk.usage) { Read-LocalModelChatResponseMetrics $chunk }
                    if ($chunk.choices) {
                        if ($chunk.choices[0].finish_reason) { $receivedFinish = $true }
                        $piece = $chunk.choices[0].delta.content
                        if ($piece) { $Pieces.Enqueue([string]$piece) }
                    }
                }
            } finally { $reader.Dispose() }
        } finally { $response.Dispose() }
    } finally {
        $request.Dispose()
        $http.Dispose()
    }
}

function Set-LocalModelChatWaiting([bool]$Visible) {
    $view = $script:chatLocalModelChat
    $visibility = if ($Visible) { 'Visible' } else { 'Collapsed' }
    if ($view.Waiting.Visibility -eq $visibility) { return }
    if ($Visible) {
        $view.WaitingPattern = if ($script:localModelChatSettings.ThinkingRandom) {
            $localModelChatThinkingPatterns | Where-Object Id -NE $view.WaitingPattern.Id | Get-Random
        } else { Get-LocalModelChatThinkingPattern $script:localModelChatSettings.ThinkingPattern }
    }
    Set-LocalModelChatThinkingView $view.Thinking $view.WaitingPattern $Visible
    $view.Waiting.Visibility = $visibility
    if ($Visible -and $view.FollowBottom) { Move-LocalModelChatChatToBottom }
}

function Update-LocalModelChatChatModelPicker {
    $view = $script:chatLocalModelChat
    $settings = $script:localModelChatSettings
    $local = $settings.ChatServer -eq 'Local'
    $view.SettingModel = $true
    try {
        if ($local) {
            if ($view.ModelPickerMode -ne 'Local') {
                $view.ModelPicker.ItemTemplate = $view.Window.FindResource('ChatLocalModelItem')
                $view.ModelPicker.ItemsSource = $picker.Items
                $view.ModelPickerMode = 'Local'
            }
            $selectedModel = $picker.SelectedItem
            $view.ModelPicker.ToolTip = if ($selectedModel) { $selectedModel.Name } else { 'Add a GGUF in the main window.' }
        } else {
            if ($view.ModelPickerMode -ne 'External' -or -not [object]::ReferenceEquals($view.ModelPickerSettings, $settings)) {
                $view.ModelPicker.ItemTemplate = $view.Window.FindResource('ChatExternalModelItem')
                $view.ModelPicker.ItemsSource = @(@($settings.ServerModel) + @($settings.ServerModels) | Where-Object { $_ } | Sort-Object -Unique)
                $view.ModelPickerMode = 'External'
                $view.ModelPickerSettings = $settings
            }
            $selectedModel = $settings.ServerModel
            $view.ModelPicker.ToolTip = if ($selectedModel) { "$selectedModel ($($settings.ChatServer))" } else { 'Choose a model in Settings > Servers.' }
        }
        if ($view.ModelPicker.SelectedItem -ne $selectedModel) { $view.ModelPicker.SelectedItem = $selectedModel }
        $view.ModelPicker.IsEnabled = -not ($view.Job -or $view.PendingStart) -and $view.ModelPicker.HasItems
    } finally { $view.SettingModel = $false }
}

function Select-LocalModelChatChatModel {
    $view = $script:chatLocalModelChat
    if ($view.SettingModel -or -not $view.ModelPicker.SelectedItem) { return }
    if ($view.Job -or $view.PendingStart) { Update-LocalModelChatChatModelPicker; return }
    $selectedModel = $view.ModelPicker.SelectedItem
    try {
        if ($script:localModelChatSettings.ChatServer -eq 'Local') {
            if ($selectedModel -eq $picker.SelectedItem) { return }
            if ($script:server -and $selectedModel.Path -ne $script:activeModel.Path) {
                $dialogOptions = @{
                    Owner = $view.Window; Title = 'Switch local model?'; Accept = 'Switch model'; Cancel = 'Keep current'
                    Message = "Stop $($script:activeModel.Name) and select $($selectedModel.Name) for the next chat message?"
                }
                $decision = Show-LocalModelChatDialog @dialogOptions
                if (-not $decision.Accepted) { return }
                Stop-Gemma
                $status.Text = "$(Get-SelectedRuntimeNoun) stopped."
            }
            $picker.SelectedItem = $selectedModel
            $view.Feedback.Text = "Selected $($selectedModel.Name)."
        } elseif ($selectedModel -ne $script:localModelChatSettings.ServerModel) {
            $next = $script:localModelChatSettings.Clone()
            $next.ServerModel = [string]$selectedModel
            Save-LocalModelChatSettings $next
            $view.Feedback.Text = "Selected $selectedModel."
        }
    } catch { $view.Feedback.Text = $_.Exception.Message }
    finally { Update-LocalModelChatChatControls }
}

function Update-LocalModelChatChatControls {
    $view = $script:chatLocalModelChat
    if (-not $view) { return }
    $busy = $null -ne $view.Job
    $queued = $view.PendingStart
    $target = Get-LocalModelChatChatTarget
    Set-LocalModelChatWaiting ($busy -and -not $view.Job.Reply -and -not $view.Job.Cancellation.IsCancellationRequested)
    $view.Model.Text = if ($target) { $target.Name }
        elseif ($script:server) { 'Model is loading' } else { 'Start a server in Local Model Chat to send messages' }
    $buttonMode = if ($busy) { 'Stop reply' } elseif ($queued) { 'Cancel queued message' } else { 'Send' }
    $sendKey = if ($script:localModelChatSettings.SendShortcut -eq 'Ctrl+Enter') { 'Ctrl+Enter' } else { 'Enter' }
    $view.Shortcut.Text = "$sendKey to send / Shift+Enter for a new line"
    $view.Send.ToolTip = if ($buttonMode -eq 'Send') { "Send ($sendKey)" } else { $buttonMode }
    if ($view.Send.Tag -ne $buttonMode) {
        $view.Send.Tag = $buttonMode
        $view.Send.Content = New-LocalModelChatIcon $(if ($busy -or $queued) { 'square' } else { 'arrow-up' }) 21 '#0D233A'
        [Windows.Automation.AutomationProperties]::SetName($view.Send, $buttonMode)
    }
    $view.Send.IsEnabled = if ($busy) { -not $view.Job.Cancellation.IsCancellationRequested }
        elseif ($queued) { $true }
        else { ($target -or $script:localModelChatSettings.ChatServer -eq 'Local') -and -not [string]::IsNullOrWhiteSpace($view.Draft.Text) }
    $view.New.IsEnabled = -not ($busy -or $queued)
    $view.List.IsEnabled = -not ($busy -or $queued)
    $view.Draft.IsReadOnly = $busy -or $queued
    $view.InfoButton.IsEnabled = [bool]$view.Current
    $view.Export.IsEnabled = -not $busy -and [bool]$view.Current.Messages.Count
    Update-LocalModelChatChatModelPicker
}

function Save-LocalModelChatChat {
    $view = $script:chatLocalModelChat
    if (-not $view.CanSave) { return }
    $temporary = "$chatHistoryPath.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [void][IO.Directory]::CreateDirectory($folder)
        $records = [object[]]::new($view.History.Count)
        $view.History.CopyTo($records, 0)
        $json = ConvertTo-Json -InputObject $records -Depth 8
        [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
        if ([IO.File]::Exists($chatHistoryPath)) { [IO.File]::Replace($temporary, $chatHistoryPath, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $chatHistoryPath) }
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Add-LocalModelChatMessageDetail($Panel, [string]$IconName, [string]$Value, [string]$Description) {
    $group = [Windows.Controls.StackPanel]::new()
    $group.Orientation = 'Horizontal'
    $group.Margin = [Windows.Thickness]::new(0,0,8,0)
    $group.ToolTip = $Description
    [void]$group.Children.Add((New-LocalModelChatIcon $IconName 12 '#ACB9CA'))
    $text = [Windows.Controls.TextBlock]::new()
    $text.Margin = [Windows.Thickness]::new(3,0,0,0)
    $text.VerticalAlignment = 'Center'
    $text.Text = $Value
    [void]$group.Children.Add($text)
    [void]$Panel.Children.Add($group)
}

function New-LocalModelChatSelectableMessage([string]$Content, [switch]$PlainText) {
    $hasMarkdown = -not $PlainText -and (-not $Content -or $Content -match '(`|\*\*|__|~~|\*[^*\s]|\bhttps?://|(?m)^\s*(?:#{1,6}\s|```|>|[-*+]\s|\d+\.\s)|\|.+\|)')
    if ($PlainText -or -not $hasMarkdown) {
        $messageText = [Windows.Controls.TextBox]::new()
        $messageText.Style = $null
        $messageText.Background = [Windows.Media.Brushes]::Transparent
        $messageText.BorderThickness = [Windows.Thickness]::new(0)
        $messageText.Padding = [Windows.Thickness]::new(0)
        $messageText.Foreground = '#ECF2FA'
        $messageText.FontSize = 14
        $messageText.TextWrapping = 'Wrap'
        $messageText.VerticalContentAlignment = 'Top'
        $messageText.IsReadOnly = $true
        $messageText.Text = $Content
        [Windows.Automation.AutomationProperties]::SetName($messageText, 'Message text')
        Set-LocalModelChatTextMenu $messageText -ReadOnly
        return $messageText
    }
    $messageText = New-LocalModelChatMarkdownMessage $Content
    Set-LocalModelChatTextMenu $messageText -ReadOnly
    return $messageText
}

function Complete-LocalModelChatMessageSelection($Reply, [string]$Content) {
    $switchText = [Windows.Threading.DispatcherTimer]::new()
    $switchText.Interval = [TimeSpan]::FromMilliseconds(160)
    $switchText.Tag = @{ Reply = $Reply; Content = $Content }
    $switchText.Add_Tick({
        param($sender, $eventArgs)
        $sender.Stop()
        $pending = $sender.Tag
        $sender.Tag = $null
        $finished = $pending.Reply
        if (-not [Windows.Window]::GetWindow($finished.Bubble)) { return }
        $finished.Bubble.BeginAnimation([Windows.FrameworkElement]::HeightProperty, $null)
        $finished.Bubble.Height = [double]::NaN
        $finished.Bubble.ClipToBounds = $false
        $finished.Surface.ClipToBounds = $false
        $selectable = New-LocalModelChatSelectableMessage $pending.Content
        if ($selectable -is [Windows.Controls.TextBox]) {
            $finished.Surface.Children.RemoveAt(0)
            $finished.Surface.Children.Insert(0, $selectable)
            $finished.Text = $selectable
            $finished.Copy.Tag = $selectable
            $finished.Root.Tag = $selectable
        } else {
            $finished.Text.MaxWidth = Get-LocalModelChatMarkdownMaxWidth $pending.Content
            $finished.Text.Document = ConvertTo-LocalModelChatMarkdownDocument $pending.Content
            Add-Member -InputObject $finished.Text -NotePropertyName 'Text' -NotePropertyValue $pending.Content -Force
        }
    })
    $switchText.Start()
}

function Get-LocalModelChatModelShortName($Target) {
    $display = if ($Target.IsLocal) { $Target.Name } else { $Target.Model }
    $display = $display -replace '\s+/\s+.*$', '' -replace '^[^\s/]+/', '' -replace '(?i)\.gguf$', ''
    $display = $display -replace '(?i)[-_ .](?:i?q[1-8](?:[_-][a-z0-9]+)*|bf16|f16|f32)$', ''
    if (-not $display) { $display = $Target.Model }
    if ($display.Length -gt 42) { $display = $display.Substring(0, 39) + '...' }
    return $display
}

function New-LocalModelChatChatMessageControl($View, $Turn, [switch]$Pop) {
    $isUser = $Turn.role -eq 'user'
    $align = if ($isUser) { 'Right' } else { 'Left' }
    $message = [Windows.Controls.StackPanel]::new()
    $message.Margin = if ($isUser) { [Windows.Thickness]::new(46,0,0,16) } else { [Windows.Thickness]::new(0,0,36,16) }
    $bubble = [Windows.Controls.Border]::new()
    $bubble.HorizontalAlignment = $align
    $bubble.CornerRadius = [Windows.CornerRadius]::new(16)
    $bubble.Padding = [Windows.Thickness]::new(10,10,10,10)
    $bubble.Background = if ($isUser) { '#25405C' } else { '#202A36' }
    $text = New-LocalModelChatSelectableMessage ([string]$Turn.content) -PlainText:$isUser
    $surface = [Windows.Controls.Grid]::new()
    [void]$surface.Children.Add($text)
    $fade = [Windows.Controls.Border]::new()
    $fade.Height = 10
    $fade.VerticalAlignment = 'Bottom'
    $fade.IsHitTestVisible = $false
    $fade.Opacity = 0
    $fill = $bubble.Background.Color
    $fade.Background = [Windows.Media.LinearGradientBrush]::new(
        [Windows.Media.Color]::FromArgb(0, $fill.R, $fill.G, $fill.B), $fill, 90)
    [void]$surface.Children.Add($fade)
    $bubble.Child = $surface
    [void]$message.Children.Add($bubble)
    $details = [Windows.Controls.StackPanel]::new()
    $details.Orientation = 'Horizontal'
    $details.HorizontalAlignment = $align
    $details.Margin = [Windows.Thickness]::new(2,3,2,0)
    [Windows.Documents.TextElement]::SetForeground($details, '#ACB9CA')
    [Windows.Documents.TextElement]::SetFontSize($details, 11)
    $speaker = if ($isUser) { 'You' } elseif ($Turn.modelShortName) { $Turn.modelShortName } else { 'Assistant' }
    $speakerDetails = if (-not $isUser -and $Turn.modelName) { $Turn.modelName } else { $speaker }
    Add-LocalModelChatMessageDetail $details $(if ($isUser) { 'user-round' } else { 'bot' }) $speaker $speakerDetails
    $time = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse([string]$Turn.createdAt, [ref]$time)) {
        $localTime = $time.ToLocalTime()
        Add-LocalModelChatMessageDetail $details 'clock-3' $localTime.ToString('MMM d, h:mm tt') $localTime.ToString('f')
    }
    $rate = [Windows.Controls.StackPanel]::new()
    $rate.Orientation = 'Horizontal'
    if ($Turn.tokensPerSecond -gt 0) {
        Add-LocalModelChatReplyRate $rate $Turn
    }
    [void]$details.Children.Add($rate)
    $copy = [Windows.Controls.Button]::new()
    $copy.Style = $view.Window.FindResource('ChatIconButton')
    $copy.Content = New-LocalModelChatIcon 'copy' 14 '#BCD2EC'
    $copy.ToolTip = 'Copy message'
    $copy.IsEnabled = [bool]$Turn.content
    $copy.Tag = $text
    [Windows.Automation.AutomationProperties]::SetName($copy, 'Copy message')
    $copy.Add_Click({
        param($sender, $eventArgs)
        try {
            [Windows.Clipboard]::SetText($sender.Tag.Text)
            $script:chatLocalModelChat.Feedback.Text = 'Message copied.'
        } catch { $script:chatLocalModelChat.Feedback.Text = $_.Exception.Message }
    })
    [void]$details.Children.Add($copy)
    [void]$message.Children.Add($details)
    $message.Tag = $text
    Set-LocalModelChatContextMenu $message @(
        @{ Label = 'Copy message'; Enable = { param($c) [bool]$c.Control.Tag.Text }; Run = {
            param($c) [Windows.Clipboard]::SetText($c.Control.Tag.Text)
            $script:chatLocalModelChat.Feedback.Text = 'Message copied.'
        } }
    )
    if ($Pop) { Start-LocalModelChatBubblePop $bubble $isUser }
    return @{ Text = $text; Copy = $copy; Rate = $rate; Bubble = $bubble; Root = $message; Surface = $surface; Fade = $fade }
}

function Add-LocalModelChatChatMessage($Turn, [switch]$Pop) {
    return (Add-LocalModelChatVirtualizedTurn $script:chatLocalModelChat $Turn -Pop:$Pop)
}

function Add-LocalModelChatReplyRate($Panel, $Turn) {
    $label = '{0:N1} tok/s' -f $Turn.tokensPerSecond
    if ($Turn.rateEstimated) { $label = "~$label" }
    $brand = if ($Turn.provider -eq 'Local') {
        if ($Turn.runtimeBrand) { $Turn.runtimeBrand } else { Get-LocalModelChatSelectedBrand $picker.SelectedItem }
    } else { 'llama.cpp' }
    Add-LocalModelChatMessageDetail $Panel 'gauge' $label $(if ($Turn.rateEstimated) { 'Average across the request' } else { "Generation speed reported by $brand" })
}

function ConvertTo-LocalModelChatCompletionBody([hashtable]$Request, $Target) {
    $payload = $Request.Clone()
    $provider = $localModelChatProviderDetails[$Target.Provider]
    if ($provider.TokenLimit -and $payload.ContainsKey('max_tokens')) {
        $payload[$provider.TokenLimit] = $payload.max_tokens
        $payload.Remove('max_tokens')
    }
    if ($payload.stream -and ($Target.IsLocal -or $provider.StreamUsage -or
        $Target.Provider -in 'Ollama','vLLM','llama.cpp server','Lemonade')) {
        $payload.stream_options = @{ include_usage = $true }
    }
    return ConvertTo-Json -InputObject $payload -Depth 8 -Compress
}

function Start-LocalModelChatCompletion($Request, $Target) {
    $queue = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    $cancelReply = [Threading.CancellationTokenSource]::new()
    $metrics = [hashtable]::Synchronized(@{
        TokensPerSecond = 0; InputTokens = $null; CompletionTokens = $null; TotalTokens = $null; CachedTokens = $null
    })
    $worker = [PowerShell]::Create()
    try {
        $body = ConvertTo-LocalModelChatCompletionBody $Request $Target
        $key = if ($Target.Secret) { Get-LocalModelChatSecret $Target.Secret } else { $Target.Key }
        [void]$worker.AddScript($chatReplyWorker.ToString()).AddArgument("$($Target.Url)/chat/completions").
            AddArgument($key).AddArgument($body).AddArgument($queue).AddArgument($cancelReply).AddArgument($metrics)
        $handle = $worker.BeginInvoke()
        return @{
            Worker = $worker; Handle = $handle; Queue = $queue; Cancellation = $cancelReply
            Metrics = $metrics; Clock = [Diagnostics.Stopwatch]::StartNew(); Reply = $null; Turn = $null; Target = $Target
            Received = [Text.StringBuilder]::new(); Shown = 0; LastFrame = 0; Run = $null; RunStarted = 0
        }
    } catch {
        $worker.Dispose()
        $cancelReply.Dispose()
        throw
    }
}

function Receive-LocalModelChatText($Job) {
    $piece = ''
    $text = [Text.StringBuilder]::new()
    while ($Job.Queue.TryDequeue([ref]$piece)) { [void]$text.Append($piece) }
    return $text.ToString()
}

function Update-LocalModelChatConversations([switch]$KeepHeader) {
    $view = $script:chatLocalModelChat
    $view.Refreshing = $true
    try {
        $view.List.Items.Refresh()
        $view.List.SelectedItem = $view.Current
        if ($view.Current -and -not $KeepHeader) {
            $view.TitleReveal = $null
            $view.Title.Text = $view.Current.Title
            Update-LocalModelChatTitleRing
        }
        if ($view.InfoPanel.Visibility -eq 'Visible') { Update-LocalModelChatChatInfo }
    } finally { $view.Refreshing = $false }
}

function Start-LocalModelChatTitle($Conversation, $Target) {
    $view = $script:chatLocalModelChat
    if ($view.TitleJob -or $view.Closing -or -not $script:localModelChatSettings.AutoTitles -or $Conversation.TitleMode -ne 'pending') { return }
    $first = [string]$Conversation.Messages[0].content
    $first = $first.Substring(0, [Math]::Min($first.Length, 1200))
    $cloud = $localModelChatProviderDetails[$Target.Provider].Cloud
    try {
        $titleRequest = @{
            model = $Target.Model
            messages = @(@{ role = 'user'; content = "Give this chat a title of two to six words. Reply with only the title.`n`nFirst message:`n$first" })
            stream = $false
            max_tokens = if ($cloud) { 192 } else { 48 }
        }
        if (-not $cloud) { $titleRequest.temperature = 0.1 }
        if ($Target.IsLocal) { $titleRequest.chat_template_kwargs = @{ enable_thinking = $false } }
        $view.TitleJob = Start-LocalModelChatCompletion $titleRequest $Target
        $view.TitleJob.Conversation = $Conversation
        Update-LocalModelChatTitleRing
    } catch {
        # The initial message remains the title if the model cannot generate one.
        Write-LocalModelChatLog "Automatic title generation failed: $($_.Exception.Message)" 'Warning'
    }
}

function Update-LocalModelChatTitle {
    $view = $script:chatLocalModelChat
    $job = $view.TitleJob
    if (-not $job -or -not $job.Handle.IsCompleted) { return }
    try {
        $null = $job.Worker.EndInvoke($job.Handle)
        $conversation = $job.Conversation
        if ($job.Cancellation.IsCancellationRequested -or $conversation.TitleMode -ne 'pending' -or
            -not $view.History.Contains($conversation)) { return }
        $title = (Receive-LocalModelChatText $job).Trim() -split '\r?\n' | Select-Object -First 1
        $title = ($title -replace '^Title:\s*', '').Trim([char[]]' "`''*')
        if ($title) {
            $conversation.Title = $title.Substring(0, [Math]::Min($title.Length, 72))
            Update-LocalModelChatConversations -KeepHeader
            Start-LocalModelChatTitleReveal $conversation
        }
        $conversation.TitleMode = 'auto'
        try { Save-LocalModelChatChat } catch { $view.Feedback.Text = "Could not save chats. $($_.Exception.Message)" }
    } catch {
        # A failed title request leaves the conversation and its draft intact.
        Write-LocalModelChatLog "Automatic title update failed: $($_.Exception.Message)" 'Warning'
    } finally {
        $job.Worker.Dispose()
        $job.Cancellation.Dispose()
        $view.TitleJob = $null
        Update-LocalModelChatTitleRing
    }
}

function Show-LocalModelChatConversation($Conversation) {
    $view = $script:chatLocalModelChat
    $view.Current = $Conversation
    $view.TitleReveal = $null
    $view.Title.Text = if ($Conversation) { $Conversation.Title } else { 'New chat' }
    Update-LocalModelChatTitleRing
    if (-not $Conversation) { Set-LocalModelChatChatInfo $false }
    elseif ($view.InfoPanel.Visibility -eq 'Visible') { Update-LocalModelChatChatInfo }
    Set-LocalModelChatVirtualizedTurns $view $Conversation.Messages $Conversation
    $view.Empty.Visibility = if ($Conversation) { 'Collapsed' } else { 'Visible' }
    $view.Feedback.Text = $view.StorageError
    $view.Draft.Clear()
    Move-LocalModelChatChatToBottom
    Update-LocalModelChatChatControls
}

function Confirm-LocalModelChatChatStartup($Owner, [string]$ModelName) {
    $choice = Show-LocalModelChatDialog -Owner $Owner -Title 'Start local server?' -Message "Start $(Get-LocalModelChatSelectedBrand $picker.SelectedItem) with $ModelName and send this message when the model is ready?" -Accept 'Start and send' -Cancel 'Not now' -Remember
    return @{ Start = $choice.Accepted; Remember = $choice.Remember; Choice = if ($choice.Accepted) { 'Always' } else { 'Never' } }
}

function Request-LocalModelChatChatStartup {
    $view = $script:chatLocalModelChat
    if (-not $picker.SelectedItem) {
        $view.Feedback.Text = 'Select or download a GGUF model in the main window first.'
        return
    }
    if (-not $script:server) {
        if ($script:localModelChatSettings.ChatAutoStart -eq 'Never') {
            $view.Feedback.Text = 'Start the server in the main window, then send the draft.'
            return
        }
        if ($script:localModelChatSettings.ChatAutoStart -ne 'Always') {
            $choice = Confirm-LocalModelChatChatStartup $view.Window $picker.SelectedItem.Name
            if ($choice.Remember) {
                $stored = $script:localModelChatSettings.Clone()
                $stored.ChatAutoStart = $choice.Choice
                try { Save-LocalModelChatSettings $stored } catch { $view.StorageError = "Could not save the startup choice. $($_.Exception.Message)" }
            }
            if (-not $choice.Start) { return }
        }
        try { Start-SelectedModel; Update-Buttons }
        catch {
            $view.Feedback.Text = $_.Exception.Message
            $status.Text = $_.Exception.Message
            Update-Buttons
            return
        }
    }
    $view.PendingStart = $true
    $view.Feedback.Text = 'Your message will send when the model is ready.'
    Update-LocalModelChatChatControls
}

function Update-LocalModelChatQueuedMessage {
    $view = $script:chatLocalModelChat
    if (-not $view.PendingStart) { return }
    if ($script:localModelChatSettings.ChatServer -ne 'Local') {
        $view.PendingStart = $false
        $view.Feedback.Text = 'Chat provider changed. Your draft is still here.'
    } elseif ($script:ready) {
        $view.PendingStart = $false
        Send-LocalModelChatChat
    } elseif (-not $script:server) {
        $view.PendingStart = $false
        $view.Feedback.Text = "Your draft is still here. $($status.Text)"
    } else { return }
    Update-LocalModelChatChatControls
}

function Send-LocalModelChatChat {
    $view = $script:chatLocalModelChat
    if ($view.Job -or $view.PendingStart) { return }
    $content = $view.Draft.Text.Trim()
    if (-not $content) { return }
    $target = Get-LocalModelChatChatTarget
    if (-not $target) {
        if ($script:localModelChatSettings.ChatServer -eq 'Local') { Request-LocalModelChatChatStartup }
        return
    }
    $conversation = $view.Current
    if (-not $conversation) {
        $title = $content -replace '\s+', ' '
        if ($title.Length -gt 48) { $title = $title.Substring(0, 48) + '...' }
        $conversation = [pscustomobject]@{ Title = $title; TitleMode = 'pending'; Messages = @() }
        $view.Current = $conversation
        $view.History.Insert(0, $conversation)
        $view.List.SelectedItem = $conversation
    }
    $turn = [pscustomobject]@{ role = 'user'; content = $content; createdAt = [DateTimeOffset]::Now.ToString('o') }
    $conversation.Messages += $turn
    $view.Draft.Clear()
    $view.Empty.Visibility = 'Collapsed'
    [void](Add-LocalModelChatChatMessage $turn -Pop)
    Move-LocalModelChatChatToBottom
    if ($view.InfoPanel.Visibility -eq 'Visible') { Update-LocalModelChatChatInfo }
    $view.Feedback.Text = 'Waiting for the model...'
    try { Save-LocalModelChatChat } catch { $view.StorageError = "Could not save chats. $($_.Exception.Message)" }

    if ($view.TitleJob) { $view.TitleJob.Cancellation.Cancel() }
    try {
        $messages = @(foreach ($turn in $conversation.Messages) { @{ role = $turn.role; content = $turn.content } })
        $request = @{
            model = $target.Model
            messages = $messages
            stream = $true
            max_tokens = [int]$script:localModelChatSettings.ReplyTokens
        }
        if ([string]$script:localModelChatSettings.Temperature -ne '') { $request.temperature = [double]$script:localModelChatSettings.Temperature }
        $view.Job = Start-LocalModelChatCompletion $request $target
        $view.VisualTimer.Start()
    } catch {
        $view.Feedback.Text = $_.Exception.Message
    }
    Update-LocalModelChatChatControls
}

function Update-LocalModelChatReply {
    $view = $script:chatLocalModelChat
    $job = $view.Job
    if (-not $job) { return }
    $finished = $job.Handle.IsCompleted
    if (-not $job.Queue.IsEmpty) { [void]$job.Received.Append((Receive-LocalModelChatText $job)) }
    $deltaText = Receive-LocalModelChatVisibleText $job $finished
    if ($deltaText.Length) {
        if (-not $job.Reply) {
            $job.Turn = [pscustomobject]@{
                role = 'assistant'; content = ''; createdAt = [DateTimeOffset]::Now.ToString('o')
                tokensPerSecond = 0; rateEstimated = $false
                modelShortName = Get-LocalModelChatModelShortName $job.Target
                modelName = $job.Target.Name; provider = $job.Target.Provider
                runtimeBrand = if ($job.Target.IsLocal) { $script:runtimeBrand } else { '' }
            }
            $job.Reply = Add-LocalModelChatChatMessage $job.Turn -Pop
            Set-LocalModelChatWaiting $false
            $view.Feedback.Text = 'Generating reply...'
        }
        Add-LocalModelChatVisibleText $job $deltaText
        Update-LocalModelChatBubbleHeight $view $job.Reply
    }
    if (-not $finished -or $job.Shown -lt $job.Received.Length) { return }
    $message = ''
    try {
        $null = $job.Worker.EndInvoke($job.Handle)
        if (-not $job.Reply) { $message = 'The model returned no reply text.' }
    } catch { $message = $_.Exception.GetBaseException().Message }
    if ($job.Cancellation.IsCancellationRequested) { $message = 'Reply stopped.' }
    if ($job.Reply) {
        $job.Turn.content = $job.Received.ToString()
        $total = $job.Metrics.TotalTokens
        if ($null -eq $total -and $null -ne $job.Metrics.InputTokens -and $null -ne $job.Metrics.CompletionTokens) {
            $total = $job.Metrics.InputTokens + $job.Metrics.CompletionTokens
        }
        $usage = [pscustomobject]@{
            input = $job.Metrics.InputTokens; output = $job.Metrics.CompletionTokens
            cached = $job.Metrics.CachedTokens; total = $total
        }
        $job.Turn | Add-Member -NotePropertyName usage -NotePropertyValue $usage
        $job.Turn | Add-Member -NotePropertyName contextLimit -NotePropertyValue $job.Target.ContextLimit
        $job.Turn | Add-Member -NotePropertyName contextSource -NotePropertyValue $job.Target.ContextSource
        $job.Turn.tokensPerSecond = [double]$job.Metrics.TokensPerSecond
        if ($job.Turn.tokensPerSecond -le 0 -and $job.Metrics.CompletionTokens -gt 0) {
            $job.Turn.tokensPerSecond = $job.Metrics.CompletionTokens / [Math]::Max(0.1, $job.Clock.Elapsed.TotalSeconds)
            $job.Turn.rateEstimated = $true
        }
        if ($job.Turn.tokensPerSecond -gt 0) { Add-LocalModelChatReplyRate $job.Reply.Rate $job.Turn }
        $view.Current.Messages += $job.Turn
        Complete-LocalModelChatMessageSelection $job.Reply $job.Turn.content
        if ($view.InfoPanel.Visibility -eq 'Visible') { Update-LocalModelChatChatInfo }
        try { Save-LocalModelChatChat } catch { $view.StorageError = "Could not save chats. $($_.Exception.Message)" }
    }
    $job.Worker.Dispose()
    $job.Cancellation.Dispose()
    $view.Job = $null
    $view.Feedback.Text = (@($message, $view.StorageError) | Where-Object { $_ }) -join ' '
    if ($view.Closing) { $view.Window.Close() }
    else {
        Update-LocalModelChatChatControls
        [void]$view.Draft.Focus()
        if (-not $message -and $job.Reply) { Start-LocalModelChatTitle $view.Current $job.Target }
    }
}

function Edit-LocalModelChatConversation($Conversation) {
    $view = $script:chatLocalModelChat
    $choice = Show-LocalModelChatDialog -Owner $view.Window -Title 'Rename chat' -InputLabel '_Title' -Value $Conversation.Title -InputLimit 72 -Accept 'Save' -Cancel 'Cancel'
    if (-not $choice.Accepted) { return }
    $Conversation.Title = $choice.Text
    $Conversation | Add-Member -NotePropertyName TitleMode -NotePropertyValue 'manual' -Force
    Update-LocalModelChatConversations
    Save-LocalModelChatChat
}

function Remove-LocalModelChatConversation($Conversation) {
    $view = $script:chatLocalModelChat
    $answer = Show-LocalModelChatDialog -Owner $view.Window -Title 'Delete chat?' -Message "Delete '$($Conversation.Title)' and its messages from this PC?" -Accept 'Delete chat' -Cancel 'Keep chat' -Kind Danger
    if (-not $answer.Accepted) { return }
    if ($view.Current -eq $Conversation) {
        $view.List.SelectedIndex = -1
        Show-LocalModelChatConversation $null
    }
    [void]$view.History.Remove($Conversation)
    Save-LocalModelChatChat
}

function Open-LocalModelChatChat {
    if ($script:chatLocalModelChat) {
        if ($script:chatLocalModelChat.Window.WindowState -eq 'Minimized') { $script:chatLocalModelChat.Window.WindowState = 'Normal' }
        [void]$script:chatLocalModelChat.Window.Activate()
        return
    }
    if ($script:cachedChatMarkup) {
        $chatMarkup = $script:cachedChatMarkup
    } else {
        [xml]$chatMarkup = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Chat.xaml'))
        $script:cachedChatMarkup = $chatMarkup
    }
    $chatWindow = [Windows.Markup.XamlReader]::Load([System.Xml.XmlNodeReader]::new($chatMarkup))
    Enable-LocalModelChatSmoothScroll $chatWindow
    $chatWindow.Resources.MergedDictionaries.Add($window.Resources)
    foreach ($iconName in $script:localModelChatIcons.Keys) {
        $chatWindow.Resources.Add("Icon-$iconName", $script:localModelChatIcons[$iconName])
    }
    $chatWindow.Owner = $window
    $chatWindow.Icon = $window.Icon
    $history = [Collections.ObjectModel.ObservableCollection[object]]::new()
    $canSave = $true
    $storageError = ''
    if ([IO.File]::Exists($chatHistoryPath)) {
        try {
            $savedChats = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($chatHistoryPath))
            foreach ($savedChat in $savedChats) {
                if ($savedChat.Title -and $savedChat.Messages) { $history.Add($savedChat) }
            }
        } catch {
            $storageError = "Could not open saved chats. $($_.Exception.Message)"
            $canSave = $false
        }
    }
    $chatTick = [Windows.Threading.DispatcherTimer]::new()
    $chatTick.Interval = [TimeSpan]::FromMilliseconds(100)
    $visualTick = [Windows.Threading.DispatcherTimer]::new()
    $visualTick.Interval = [TimeSpan]::FromMilliseconds(17)
    $script:chatLocalModelChat = @{
        Window = $chatWindow; List = $chatWindow.FindName('ChatList'); New = $chatWindow.FindName('NewChat')
        Title = $chatWindow.FindName('ChatTitle'); Model = $chatWindow.FindName('ChatModel')
        ModelPicker = $chatWindow.FindName('ChatModelPicker'); ModelPickerMode = ''; ModelPickerSettings = $null; SettingModel = $false
        TitleRing = $chatWindow.FindName('ChatTitleRing'); TitleSpin = $chatWindow.FindName('ChatTitleSpin'); TitleReveal = $null
        Sidebar = $chatWindow.FindName('ChatSidebar')
        InfoButton = $chatWindow.FindName('ChatInfoButton'); InfoPanel = $chatWindow.FindName('ChatInfoPanel'); InfoMove = $chatWindow.FindName('ChatInfoMove')
        ContextButton = $chatWindow.FindName('ChatContextButton'); ContextArc = $chatWindow.FindName('ChatContextArc')
        ContextPopup = $chatWindow.FindName('ChatContextPopup'); ContextPopupSummary = $chatWindow.FindName('ChatContextPopupSummary')
        ContextColInput = $chatWindow.FindName('ChatContextColInput'); ContextColCached = $chatWindow.FindName('ChatContextColCached')
        ContextColOutput = $chatWindow.FindName('ChatContextColOutput'); ContextColFree = $chatWindow.FindName('ChatContextColFree')
        ContextUncachedText = $chatWindow.FindName('ChatContextUncachedText'); ContextCachedText = $chatWindow.FindName('ChatContextCachedText')
        ContextOutputText = $chatWindow.FindName('ChatContextOutputText'); ContextFreeText = $chatWindow.FindName('ChatContextFreeText')
        InfoTitle = $chatWindow.FindName('ChatInfoTitle'); InfoCount = $chatWindow.FindName('ChatInfoCount')
        InfoModel = $chatWindow.FindName('ChatInfoModel'); InfoProvider = $chatWindow.FindName('ChatInfoProvider'); InfoDates = $chatWindow.FindName('ChatInfoDates')
        InfoSize = $chatWindow.FindName('ChatInfoSize'); InfoContext = $chatWindow.FindName('ChatInfoContext')
        InfoContextMeter = $chatWindow.FindName('ChatInfoContextMeter'); InfoTokenCoverage = $chatWindow.FindName('ChatInfoTokenCoverage')
        InfoTokens = @{
            total = $chatWindow.FindName('ChatInfoTotalTokens'); input = $chatWindow.FindName('ChatInfoInputTokens')
            output = $chatWindow.FindName('ChatInfoOutputTokens'); cached = $chatWindow.FindName('ChatInfoCachedTokens')
        }
        Export = $chatWindow.FindName('ChatExport')
        Messages = $chatWindow.FindName('ChatMessages'); Scroll = $chatWindow.FindName('ChatScroll'); Virtualizer = $null
        Jump = $chatWindow.FindName('ChatJumpBottom'); JumpScale = $chatWindow.FindName('ChatJumpScale'); FollowBottom = $true
        Waiting = $chatWindow.FindName('ChatWaiting'); Thinking = New-LocalModelChatThinkingView; WaitingPattern = $null
        Empty = $chatWindow.FindName('ChatEmpty'); Draft = $chatWindow.FindName('ChatDraft')
        PlusButton = $chatWindow.FindName('ChatPlusButton'); PlusPopup = $chatWindow.FindName('ChatPlusPopup')
        PromptLibraryItem = $chatWindow.FindName('ChatPromptLibraryItem'); PromptPopup = $chatWindow.FindName('ChatPromptPopup')
        PromptSaveDraft = $chatWindow.FindName('ChatPromptSaveDraft'); PromptList = $chatWindow.FindName('ChatPromptList')
        Send = $chatWindow.FindName('ChatSend'); Feedback = $chatWindow.FindName('ChatFeedback'); Shortcut = $chatWindow.FindName('ChatShortcut')
        History = $history; Current = $null; Job = $null; TitleJob = $null; Timer = $chatTick; VisualTimer = $visualTick
        Refreshing = $false; PendingStart = $false
        CanSave = $canSave; StorageError = $storageError; Closing = $false
    }
    $chatView = $script:chatLocalModelChat
    $chatWindow.Tag = $chatView.Title
    $chatView.Waiting.Child = $chatView.Thinking.Root
    $chatView.ModelPicker.Add_SelectionChanged({ Select-LocalModelChatChatModel })
    $chatView.ContextButton.Add_Click({
        $popup = $script:chatLocalModelChat.ContextPopup
        $popup.IsOpen = -not $popup.IsOpen
    })
    $chatView.InfoButton.Add_Click({ Set-LocalModelChatChatInfo ($script:chatLocalModelChat.InfoPanel.Visibility -ne 'Visible') })
    $chatWindow.FindName('ChatInfoClose').Add_Click({ Set-LocalModelChatChatInfo $false; [void]$script:chatLocalModelChat.InfoButton.Focus() })
    $chatView.Export.Add_Click({
        try { Export-LocalModelChatConversation }
        catch { [void](Show-LocalModelChatDialog -Owner $script:chatLocalModelChat.Window -Title 'Could not export chat' -Message $_.Exception.Message -Kind Error) }
    })
    $chatView.Jump.Add_Click({ Move-LocalModelChatChatToBottom })
    $chatView.Scroll.Add_ScrollChanged({
        param($sender, $eventArgs)
        if ($eventArgs.OriginalSource -ne $sender -or -not $script:chatLocalModelChat) { return }
        $currentView = $script:chatLocalModelChat
        if ($eventArgs.VerticalChange -lt 0 -or ($eventArgs.VerticalChange -ne 0 -and $eventArgs.ExtentHeightChange -eq 0)) {
            $currentView.FollowBottom = $sender.ScrollableHeight - $sender.VerticalOffset -lt 30
        }
        if ($eventArgs.ExtentHeightChange -ne 0 -and $currentView.FollowBottom) { $sender.ScrollToEnd() }
        if ($eventArgs.VerticalChange -ne 0) { Update-LocalModelChatVirtualizedViewport $currentView }
        Update-LocalModelChatJumpButton
    })
    $chatView.Scroll.Add_SizeChanged({
        if ($script:chatLocalModelChat.Job.Reply) { Update-LocalModelChatBubbleHeight $script:chatLocalModelChat $script:chatLocalModelChat.Job.Reply }
    })
    Set-LocalModelChatTextMenu $chatView.Draft
    Set-LocalModelChatContextMenu $chatView.List -Rows -Actions @(
        @{ Label = 'New chat'; Enable = { -not ($script:chatLocalModelChat.Job -or $script:chatLocalModelChat.PendingStart) }; Run = {
            param($c) Invoke-LocalModelChatMenuButton $c.Control 'NewChat'
        } }
        @{ Label = 'Copy title'; Enable = { param($c) [bool]$c.Row }; Run = {
            param($c) [Windows.Clipboard]::SetText($c.Row.Title)
        } }
        @{ Label = 'Rename chat'; Enable = { param($c) $c.Row -and -not $script:chatLocalModelChat.Job }; Run = {
            param($c) Edit-LocalModelChatConversation $c.Row
        } }
        @{ Label = 'Delete chat'; Enable = { param($c) $c.Row -and -not $script:chatLocalModelChat.Job }; Run = {
            param($c) Remove-LocalModelChatConversation $c.Row
        } }
    )
    Set-LocalModelChatContextMenu $chatWindow @(
        @{ Label = 'New chat'; Enable = { -not ($script:chatLocalModelChat.Job -or $script:chatLocalModelChat.PendingStart) }; Run = {
            param($c) Invoke-LocalModelChatMenuButton $c.Control 'NewChat'
        } }
        @{ Label = 'Copy conversation'; Enable = { [bool]$script:chatLocalModelChat.Current.Messages.Count }; Run = {
            $lines = foreach ($turn in $script:chatLocalModelChat.Current.Messages) {
                $speaker = if ($turn.role -eq 'user') { 'You' } elseif ($turn.modelShortName) { $turn.modelShortName } else { 'Assistant' }
                "$speaker`n$($turn.content)"
            }
            [Windows.Clipboard]::SetText(($lines -join "`r`n`r`n"))
        } }
        @{ Label = 'Export conversation'; Enable = { $script:chatLocalModelChat.Export.IsEnabled }; Run = { Export-LocalModelChatConversation } }
    )
    $chatView.List.ItemsSource = $history
    $chatView.List.Add_SelectionChanged({
        if ($script:chatLocalModelChat.Refreshing) { return }
        $selected = $script:chatLocalModelChat.List.SelectedItem
        if ($selected) { Show-LocalModelChatConversation $selected }
    })
    $chatView.List.AddHandler([Windows.Controls.Primitives.ButtonBase]::ClickEvent, [Windows.RoutedEventHandler]{
        param($sender, $eventArgs)
        $action = $eventArgs.OriginalSource
        if ($action -isnot [Windows.Controls.Button] -or $action.Tag -notin 'rename', 'delete' -or
            -not $action.DataContext -or $script:chatLocalModelChat.Job) { return }
        $eventArgs.Handled = $true
        try {
            if ($action.Tag -eq 'rename') { Edit-LocalModelChatConversation $action.DataContext }
            else { Remove-LocalModelChatConversation $action.DataContext }
        } catch { $script:chatLocalModelChat.Feedback.Text = $_.Exception.Message }
    })
    $chatView.New.Add_Click({
        $script:chatLocalModelChat.List.SelectedIndex = -1
        Show-LocalModelChatConversation $null
        [void]$script:chatLocalModelChat.Draft.Focus()
    })
    $chatView.Draft.Add_TextChanged({ Update-LocalModelChatChatControls })
    $chatView.Draft.Add_PreviewKeyDown({
        param($sender, $eventArgs)
        $sendModifier = if ($script:localModelChatSettings.SendShortcut -eq 'Ctrl+Enter') {
            [Windows.Input.ModifierKeys]::Control
        } else { [Windows.Input.ModifierKeys]::None }
        if ($eventArgs.Key -eq [Windows.Input.Key]::Return -and [Windows.Input.Keyboard]::Modifiers -eq $sendModifier) {
            $eventArgs.Handled = $true
            if (-not $script:chatLocalModelChat.Job -and $script:chatLocalModelChat.Send.IsEnabled) { Send-LocalModelChatChat }
        }
    })
    $chatView.PlusButton.Add_Click({
        $popup = $script:chatLocalModelChat.PlusPopup
        $popup.IsOpen = -not $popup.IsOpen
    })
    $chatView.PromptLibraryItem.Add_Click({
        $v = $script:chatLocalModelChat
        $v.PlusPopup.IsOpen = $false
        Show-LocalModelChatPromptLibrary $v
    })
    $chatView.PromptSaveDraft.Add_Click({
        $v = $script:chatLocalModelChat
        $text = $v.Draft.Text.Trim()
        if (-not $text) { return }
        $v.PromptPopup.IsOpen = $false
        $firstLine = ($text -split "\r?\n")[0].Trim()
        $defaultTitle = if ($firstLine.Length -gt 32) { $firstLine.Substring(0, 29) + '...' } else { $firstLine }
        $choice = Show-LocalModelChatDialog -Owner $v.Window -Title 'Save prompt' -Message 'Enter a short title for this prompt.' -InputLabel 'Prompt title' -Value $defaultTitle -InputLimit 60 -Accept 'Save' -Cancel 'Cancel'
        if (-not $choice.Accepted -or -not $choice.Text) { return }
        $items = [Collections.Generic.List[hashtable]]::new([hashtable[]](Get-LocalModelChatPrompts))
        $items.Insert(0, @{ Title = $choice.Text; Text = $text })
        Save-LocalModelChatPrompts $items
        Show-LocalModelChatPromptLibrary $v
    })
    $chatView.Send.Add_Click({
        if ($script:chatLocalModelChat.Job) {
            $script:chatLocalModelChat.Job.Cancellation.Cancel()
            $script:chatLocalModelChat.Feedback.Text = 'Stopping reply...'
            Update-LocalModelChatChatControls
        } elseif ($script:chatLocalModelChat.PendingStart) {
            $script:chatLocalModelChat.PendingStart = $false
            $script:chatLocalModelChat.Feedback.Text = 'Queued message cancelled. Your draft is still here.'
            Update-LocalModelChatChatControls
        } else { Send-LocalModelChatChat }
    })
    $chatWindow.Add_Closing({
        param($sender, $eventArgs)
        if ($script:chatLocalModelChat.Job) {
            $eventArgs.Cancel = $true
            $script:chatLocalModelChat.Closing = $true
            $script:chatLocalModelChat.Job.Cancellation.Cancel()
        }
    })
    $chatWindow.Add_Closed({
        $closedView = $script:chatLocalModelChat
        Set-LocalModelChatWaiting $false
        Set-LocalModelChatTitleRing $false
        $closedView.Timer.Stop()
        $closedView.VisualTimer.Stop()
        if ($closedView.Sidebar.ActualWidth -gt 0) { $script:localModelChatChatSidebarWidth = $closedView.Sidebar.ActualWidth }
        foreach ($job in $closedView.Job, $closedView.TitleJob) {
            if ($job) {
                $job.Cancellation.Cancel()
                $job.Worker.Dispose()
                $job.Cancellation.Dispose()
            }
        }
        $script:chatLocalModelChat = $null
    })
    $area = Get-WindowWorkArea $window
    $gap = 12
    $spaceForChat = $area.Width - $window.ActualWidth - $gap
    $chatWindow.Height = [Math]::Min($area.Height, $chatWindow.Height)
    $chatWindow.WindowStartupLocation = 'Manual'
    if ($spaceForChat -ge $chatWindow.MinWidth) {
        $chatWindow.Width = [Math]::Min($spaceForChat, $chatWindow.Width)
        $groupWidth = $window.ActualWidth + $gap + $chatWindow.Width
        $mainLeft = [Math]::Max($area.Left, [Math]::Min($window.Left, $area.Right - $groupWidth))
        $chatWindow.Left = $mainLeft + $window.ActualWidth + $gap
    } else {
        $chatWindow.Width = [Math]::Min($area.Width, $chatWindow.Width)
        $mainLeft = $area.Left
        $chatWindow.Left = $area.Right - $chatWindow.Width
    }
    $chatWindow.Top = [Math]::Max($area.Top, [Math]::Min($window.Top, $area.Bottom - $chatWindow.Height))
    $sidebarWidth = [Math]::Min($script:localModelChatChatSidebarWidth, $chatWindow.Width - 325)
    $chatView.Sidebar.Width = [Windows.GridLength]::new([Math]::Max($chatView.Sidebar.MinWidth, $sidebarWidth))
    $chatTick.Add_Tick({
        Update-LocalModelChatQueuedMessage
        if ($script:chatLocalModelChat) { Update-LocalModelChatTitle }
    })
    $visualTick.Add_Tick({
        Update-LocalModelChatReply
        if (-not $script:chatLocalModelChat) { return }
        Update-LocalModelChatTitleReveal
        if (-not ($script:chatLocalModelChat.Job -or $script:chatLocalModelChat.TitleReveal)) { $script:chatLocalModelChat.VisualTimer.Stop() }
    })
    $chatTick.Start()
    Show-LocalModelChatConversation $null
    Set-LauncherWindowValue ([Windows.Window]::LeftProperty) $mainLeft $true
    if ([Windows.SystemParameters]::ClientAreaAnimation) {
        $entrance = [Windows.Media.Animation.DoubleAnimation]::new(0.7, 1.0, [Windows.Duration]::new([TimeSpan]::FromMilliseconds(180)))
        $entrance.FillBehavior = 'Stop'
        $chatWindow.BeginAnimation([Windows.UIElement]::OpacityProperty, $entrance)
    }
    $chatWindow.Show()
    [void]$chatView.Draft.Focus()
}
