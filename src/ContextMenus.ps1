[xml]$localModelChatMenuMarkup = @'
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <Style x:Key="LocalModelChatMenu" TargetType="ContextMenu">
        <Setter Property="Background" Value="#202A36"/>
        <Setter Property="Foreground" Value="#ECF2FA"/>
        <Setter Property="FontFamily" Value="Segoe UI"/>
        <Setter Property="FontSize" Value="13"/>
        <Setter Property="MinWidth" Value="150"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="ContextMenu">
                    <Border Background="{TemplateBinding Background}" BorderBrush="#425671" BorderThickness="1"
                            CornerRadius="8" Padding="4">
                        <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"/>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style x:Key="LocalModelChatMenuItem" TargetType="MenuItem">
        <Setter Property="Foreground" Value="#ECF2FA"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="MenuItem">
                    <Border x:Name="Surface" Background="Transparent" CornerRadius="4" Padding="9,5">
                        <DockPanel>
                            <ContentPresenter DockPanel.Dock="Left" ContentSource="Icon" Margin="0,0,8,0" VerticalAlignment="Center"/>
                            <TextBlock DockPanel.Dock="Right" Text="{TemplateBinding InputGestureText}" Foreground="#A9BED4"
                                       Margin="14,0,0,0" VerticalAlignment="Center"/>
                            <ContentPresenter ContentSource="Header" RecognizesAccessKey="True" VerticalAlignment="Center"/>
                        </DockPanel>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsHighlighted" Value="True">
                            <Setter TargetName="Surface" Property="Background" Value="#314C68"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter TargetName="Surface" Property="Opacity" Value="0.46"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>
'@
$localModelChatMenuStyles = [Windows.Markup.XamlReader]::Load([System.Xml.XmlNodeReader]::new($localModelChatMenuMarkup))

function Initialize-LocalModelChatMenu($Menu) {
    $context = $Menu.Tag
    if ($context.Built) { return }
    $context.Built = $true
    $Control = $context.Control
    $Menu.Style = $localModelChatMenuStyles['LocalModelChatMenu']
    $Menu.HasDropShadow = $true
    foreach ($action in $context.Actions) {
        $item = [Windows.Controls.MenuItem]::new()
        $item.Style = $localModelChatMenuStyles['LocalModelChatMenuItem']
        $item.Header = $action.Label
        $icon = switch -Regex ($action.Label) {
            '^Undo' { 'undo-2'; break }
            '^Cut' { 'scissors'; break }
            '^Copy .*URL' { 'link'; break }
            '^Copy' { 'copy'; break }
            '^Paste' { 'clipboard'; break }
            '^Select' { 'list-checks'; break }
            '^Rename' { 'pencil'; break }
            '^Delete' { 'trash-2'; break }
            '^New chat' { 'message-square-plus'; break }
            '^Open chat' { 'message-square'; break }
            '^Open on' { 'external-link'; break }
            '^Open models' { 'folder-open'; break }
            'Explorer|Browse' { 'file-search'; break }
            '^Download' { 'download'; break }
            'log' { 'terminal'; break }
            'Settings' { 'settings'; break }
            default { 'file-text' }
        }
        $item.Icon = New-LocalModelChatIcon $icon 15 '#A7C9EA'
        $item.Tag = @{ Action = $action; Context = $context }
        if ($action.Command) {
            $item.Command = $action.Command
            $item.CommandTarget = $Control
            if ($action.Keys) { $item.InputGestureText = $action.Keys }
        } else {
            $item.Add_Click({
                param($sender, $eventArgs)
                try { & $sender.Tag.Action.Run $sender.Tag.Context }
                catch {
                    $owner = [Windows.Window]::GetWindow($sender.Tag.Context.Control)
                    [void](Show-LocalModelChatDialog -Owner $owner -Title 'Action failed' -Message $_.Exception.Message -Kind Error)
                }
            })
        }
        [void]$Menu.Items.Add($item)
    }
}

function Set-LocalModelChatContextMenu($Control, [object[]]$Actions, [switch]$Rows) {
    $menu = [Windows.Controls.ContextMenu]::new()
    $context = @{ Control = $Control; Rows = $Rows.IsPresent; MouseTarget = $false; Row = $null; Actions = $Actions; Built = $false }
    $menu.Tag = $context
    if ($Rows) {
        $Control.Add_PreviewMouseDown({
            param($sender, $eventArgs)
            if ($eventArgs.ChangedButton -ne [Windows.Input.MouseButton]::Right) { return }
            $state = $sender.ContextMenu.Tag
            $state.MouseTarget = $true
            $row = [Windows.Controls.ItemsControl]::ContainerFromElement($sender, $eventArgs.OriginalSource)
            $state.Row = if ($row) { $row.Content } else { $null }
        })
    }
    $Control.Add_ContextMenuOpening({
        param($sender, $eventArgs)
        Initialize-LocalModelChatMenu $sender.ContextMenu
    })
    $menu.Add_Opened({
        param($sender, $eventArgs)
        Initialize-LocalModelChatMenu $sender
        $state = $sender.Tag
        if ($state.Rows -and -not $state.MouseTarget) { $state.Row = $state.Control.SelectedItem }
        foreach ($item in $sender.Items) {
            if ($item.Command) { continue }
            $check = $item.Tag.Action.Enable
            $item.IsEnabled = if ($check) { [bool](& $check $state) } else { $true }
        }
    })
    $menu.Add_Closed({
        param($sender, $eventArgs)
        $sender.Tag.MouseTarget = $false
    })
    $Control.ContextMenu = $menu
}

function Set-LocalModelChatTextMenu($Control, [switch]$ReadOnly) {
    $entries = @()
    if (-not $ReadOnly) {
        $entries += @{ Label = 'Undo'; Command = [Windows.Input.ApplicationCommands]::Undo; Keys = 'Ctrl+Z' }
        $entries += @{ Label = 'Cut'; Command = [Windows.Input.ApplicationCommands]::Cut; Keys = 'Ctrl+X' }
    }
    $entries += @{ Label = 'Copy'; Command = [Windows.Input.ApplicationCommands]::Copy; Keys = 'Ctrl+C' }
    if (-not $ReadOnly) {
        $entries += @{ Label = 'Paste'; Command = [Windows.Input.ApplicationCommands]::Paste; Keys = 'Ctrl+V' }
    } else {
        $entries += @{
            Label = 'Copy all'
            Enable = { param($menuState) [bool]$menuState.Control.Text }
            Run = { param($menuState) [Windows.Clipboard]::SetText($menuState.Control.Text) }
        }
    }
    $entries += @{ Label = 'Select all'; Command = [Windows.Input.ApplicationCommands]::SelectAll; Keys = 'Ctrl+A' }
    Set-LocalModelChatContextMenu $Control $entries
}

function Invoke-LocalModelChatMenuButton($Control, [string]$Name) {
    $button = [Windows.Window]::GetWindow($Control).FindName($Name)
    if ($button.IsEnabled) {
        $button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
    }
}

function Show-LocalModelChatFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw 'The model file could not be found.' }
    Start-Process explorer.exe -ArgumentList ('/select,"{0}"' -f $Path)
}
