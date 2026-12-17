$script:promptLibraryPath = Join-Path $folder 'Prompts.json'

function Get-LocalModelChatDefaultPrompts {
    return @(
        @{ Title = 'Explain clearly'; Text = 'Explain this step-by-step in clear, simple terms with a concrete example:' }
        @{ Title = 'Review & find bugs'; Text = 'Review the following code for bugs, edge cases, and performance issues:' }
        @{ Title = 'Refactor cleanly'; Text = 'Refactor this to be cleaner, more modular, and easier to maintain:' }
        @{ Title = 'Write unit tests'; Text = 'Write thorough unit tests covering normal cases and edge cases for:' }
        @{ Title = 'Summarize concisely'; Text = 'Summarize the key points concisely in bullet points:' }
    )
}

function Get-LocalModelChatPrompts {
    if (Test-Path -LiteralPath $script:promptLibraryPath -PathType Leaf) {
        try {
            $raw = [IO.File]::ReadAllText($script:promptLibraryPath) | ConvertFrom-Json
            if ($raw) {
                $list = [Collections.Generic.List[hashtable]]::new()
                foreach ($item in @($raw)) {
                    if ($item.Title -and $item.Text) {
                        [void]$list.Add(@{ Title = [string]$item.Title; Text = [string]$item.Text })
                    }
                }
                if ($list.Count -gt 0) { return ,$list }
            }
        } catch { Write-LocalModelChatLog "Could not read prompt library: $($_.Exception.Message)" 'Warning' }
    }
    $defaults = [Collections.Generic.List[hashtable]]::new()
    foreach ($d in Get-LocalModelChatDefaultPrompts) { [void]$defaults.Add($d) }
    return ,$defaults
}

function Save-LocalModelChatPrompts($Prompts) {
    try {
        [void][IO.Directory]::CreateDirectory($folder)
        $json = ConvertTo-Json -InputObject @($Prompts) -Depth 4
        [IO.File]::WriteAllText($script:promptLibraryPath, $json, [Text.UTF8Encoding]::new($false))
    } catch { Write-LocalModelChatLog "Could not save prompt library: $($_.Exception.Message)" 'Warning' }
}

function Show-LocalModelChatPromptLibrary($View) {
    $prompts = Get-LocalModelChatPrompts
    $View.PromptList.Children.Clear()
    $View.PromptSaveDraft.IsEnabled = [bool]($View.Draft.Text.Trim())

    for ($i = 0; $i -lt $prompts.Count; $i++) {
        $entry = $prompts[$i]
        $row = [Windows.Controls.DockPanel]::new()
        $row.Margin = [Windows.Thickness]::new(0, 0, 0, 4)

        $del = [Windows.Controls.Button]::new()
        $del.Style = $View.Window.FindResource('ChatIconButton')
        $del.Width = 26
        $del.Height = 26
        $del.Content = New-LocalModelChatIcon 'trash-2' 13 '#95A7BC'
        $del.ToolTip = 'Remove prompt'
        $del.Tag = $i
        [Windows.Controls.DockPanel]::SetDock($del, 'Right')
        $del.Add_Click({
            param($s, $e)
            $items = Get-LocalModelChatPrompts
            $idx = [int]$s.Tag
            if ($idx -ge 0 -and $idx -lt $items.Count) {
                $items.RemoveAt($idx)
                Save-LocalModelChatPrompts $items
                Show-LocalModelChatPromptLibrary $script:chatLocalModelChat
            }
        })
        [void]$row.Children.Add($del)

        $btn = [Windows.Controls.Button]::new()
        $btn.Style = $null
        $btn.HorizontalContentAlignment = 'Left'
        $btn.Background = [Windows.Media.Brushes]::Transparent
        $btn.BorderThickness = [Windows.Thickness]::new(0)
        $btn.Padding = [Windows.Thickness]::new(8, 5, 8, 5)
        $btn.Cursor = 'Hand'
        $btn.Tag = $entry.Text
        $btn.ToolTip = $entry.Text
        if (-not $script:promptRowTemplate) {
            $script:promptRowTemplate = [Windows.Markup.XamlReader]::Parse('<ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button"><Border x:Name="S" Background="{TemplateBinding Background}" CornerRadius="6" Padding="{TemplateBinding Padding}"><ContentPresenter HorizontalAlignment="Left" VerticalAlignment="Center"/></Border><ControlTemplate.Triggers><Trigger Property="IsMouseOver" Value="True"><Setter TargetName="S" Property="Background" Value="#2A3A4D"/></Trigger></ControlTemplate.Triggers></ControlTemplate>')
        }
        $btn.Template = $script:promptRowTemplate

        $stack = [Windows.Controls.StackPanel]::new()
        $t1 = [Windows.Controls.TextBlock]::new()
        $t1.Text = $entry.Title
        $t1.Foreground = '#ECF2FA'
        $t1.FontSize = 13
        $t1.FontWeight = 'SemiBold'
        $t2 = [Windows.Controls.TextBlock]::new()
        $t2.Text = $entry.Text
        $t2.Foreground = '#9BB0C7'
        $t2.FontSize = 11
        $t2.TextTrimming = 'CharacterEllipsis'
        $t2.MaxWidth = 220
        [void]$stack.Children.Add($t1)
        [void]$stack.Children.Add($t2)
        $btn.Content = $stack

        $btn.Add_Click({
            param($s, $e)
            $v = $script:chatLocalModelChat
            $promptText = [string]$s.Tag
            $cur = $v.Draft.Text
            $v.Draft.Text = if ([string]::IsNullOrWhiteSpace($cur)) { $promptText + ' ' } else { $cur.TrimEnd() + "`n" + $promptText + ' ' }
            $v.PromptPopup.IsOpen = $false
            $v.Draft.CaretIndex = $v.Draft.Text.Length
            [void]$v.Draft.Focus()
        })
        [void]$row.Children.Add($btn)
        [void]$View.PromptList.Children.Add($row)
    }
    $View.PromptPopup.IsOpen = $true
}
