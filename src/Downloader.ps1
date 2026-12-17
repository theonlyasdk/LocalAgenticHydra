function Format-DownloadSize([long]$Bytes) {
    if ($Bytes -ge 1GB) { return '{0:N2} GiB' -f ($Bytes / 1GB) }
    return '{0:N1} MiB' -f ($Bytes / 1MB)
}

function Get-DownloadMemoryBudget {
    $freeRam = $null
    if ($ramInfo) {
        try { $freeRam = $ramInfo.AvailablePhysicalMemory }
        catch { Write-LocalModelChatLog "Could not read available RAM: $($_.Exception.Message)" 'Warning' }
    }
    $gpuLayers = ($numericSettings | Where-Object Name -EQ 'GpuLayers').Control.Text.Trim()
    $runtime = Resolve-LocalModelChatRuntime
    $useCuda = $gpuLayers -notmatch '^0+$' -and $runtime.Executable -and $runtime.Device -ne 'none'
    $freeGpu = if (-not $useCuda) { 0L }
    if ($useCuda -and $nvidia) {
        try {
            $reading = & $nvidia.Source --id=0 --query-gpu=memory.free --format=csv,noheader,nounits 2>$null | Select-Object -First 1
            if ($reading -match '^\s*(\d+)\s*$') {
                $freeMiB = [int]$Matches[1]
                $headroom = ($numericSettings | Where-Object Name -EQ 'Headroom').Control.Text.Trim()
                if ($headroom -notmatch '^\d{1,4}$' -or [int]$headroom -gt 8192) { $headroom = 1536 }
                $freeGpu = [long][Math]::Max(0, $freeMiB - [int]$headroom) * 1MB
            }
        } catch {
            Write-LocalModelChatLog "Could not read free GPU memory: $($_.Exception.Message)" 'Warning'
        }
    }
    [pscustomobject]@{ Ram = $freeRam; Gpu = $freeGpu; UseCuda = $useCuda }
}

function Get-HubDownloadPath([string]$Repo, [string]$Path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $identity = [Text.Encoding]::UTF8.GetBytes("$Repo/$Path")
        $suffix = [BitConverter]::ToString($hash.ComputeHash($identity)).Replace('-', '').Substring(0, 16).ToLowerInvariant()
    } finally { $hash.Dispose() }
    $slug = ($Repo -split '/')[-1] -replace '[^a-zA-Z0-9_-]', '-'
    $slug = $slug.Substring(0, [Math]::Min(24, $slug.Length))
    Join-Path (Join-Path $modelRoot 'HuggingFace') "$slug-$suffix"
}

function Get-HubVariants($Model, $MemoryBudget) {
    $files = @{}
    foreach ($file in $Model.siblings) { $files[$file.rfilename] = $file }
    foreach ($file in $Model.siblings) {
        $path = [string]$file.rfilename
        $name = ($path -split '/')[-1]
        if ($name -notmatch '\.gguf$' -or $name -match $auxiliaryFile) { continue }
        if ($name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
            $name -match '^(CON|PRN|AUX|NUL|COM[0-9\u00b9\u00b2\u00b3]|LPT[0-9\u00b9\u00b2\u00b3])\.' -or $name.Length -gt 255) { continue }
        $parts = @($file)
        if ($path -match '^(.*)-00001-of-(\d{5})\.gguf$') {
            $prefix = $Matches[1]
            $count = [int]$Matches[2]
            if ($count -lt 1 -or $count -gt $files.Count) { continue }
            $parts = @(
                for ($index = 1; $index -le $count; $index++) {
                    $part = $files[('{0}-{1:00000}-of-{2:00000}.gguf' -f $prefix, $index, $count)]
                    if ($part) { $part }
                }
            )
            if ($parts.Count -ne $count) { continue }
            $name = $name -replace '-00001-of-\d{5}(?=\.gguf$)', ''
        }
        if ($parts | Where-Object { [long]$_.size -lt 24 }) { continue }
        $bytes = [long]($parts | Measure-Object -Property size -Sum).Sum
        $sizeLabel = "$(Format-DownloadSize $bytes) download"
        if ($parts.Count -gt 1) { $sizeLabel += " ($($parts.Count) files)" }
        $estimate = $bytes + [long][Math]::Max([double]1GB, $bytes * 0.15)
        $fit = 'Unknown'
        if ($null -ne $MemoryBudget.Ram) {
            if ($estimate -le $MemoryBudget.Ram) { $fit = 'Fits' }
            elseif ($null -eq $MemoryBudget.Gpu) { $fit = 'Unknown' }
            elseif ($estimate -le ($MemoryBudget.Ram + $MemoryBudget.Gpu)) { $fit = 'Offload' }
            else { $fit = 'Unlikely' }
        }
        $destination = Get-HubDownloadPath $Model.id $path
        $installed = Test-Path -LiteralPath (Join-Path $destination (($path -split '/')[-1])) -PathType Leaf
        [pscustomobject]@{
            Name = $name
            SourcePath = $path
            SizeLabel = $sizeLabel
            MemoryLabel = "~$(Format-DownloadSize $estimate) memory"
            Fit = $fit
            Downloaded = $installed
            Bytes = $bytes
            Files = $parts
            Destination = $destination
            EntryPath = Join-Path $destination (($path -split '/')[-1])
        }
    }
}

$hubTransferSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'HubModelTransfer.cs'))

$hubWorker = {
    param($Operation, $Payload, $Cancellation, $Progress, $TransferSource)
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.Net.Http
    $handler = [Net.Http.HttpClientHandler]::new()
    if ($Operation -eq 'download') { $handler.MaxConnectionsPerServer = 6 }
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $client.DefaultRequestHeaders.UserAgent.ParseAdd('LocalModelChat/1.0')
    $token = $Cancellation.Token
    $origin = 'https://huggingface.co'
    $stage = $null
    function Confirm-ReplacementFolder($Directory, [string[]]$AllowedNames) {
        if (-not $Directory -or -not $Directory.PSIsContainer -or ($Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-ChildItem -LiteralPath $Directory.FullName -Force | Where-Object {
                $_.PSIsContainer -or $_.Name -notin $AllowedNames -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
            })) {
            throw 'The model folder changed or contains unrelated files. Local Model Chat kept the current files.'
        }
    }
    try {
        if ($Operation -eq 'search' -or $Operation -eq 'files') {
            $uri = "$origin/api/models?filter=gguf&pipeline_tag=text-generation&gated=false&sort=downloads&direction=-1&limit=35" +
                '&expand%5B%5D=gguf&expand%5B%5D=safetensors&expand%5B%5D=createdAt&expand%5B%5D=lastModified&expand%5B%5D=downloads&expand%5B%5D=siblings'
            if ($Operation -eq 'files') {
                if ($Payload -notmatch '^(?:[a-zA-Z0-9_.-]+/)?[a-zA-Z0-9_.-]+$' -or $Payload -match '(^|/)\.{1,2}(/|$)') {
                    throw 'Enter a valid Hugging Face repository ID.'
                }
                $uri = "$origin/api/models/${Payload}?blobs=true"
            } else {
                if ($Payload.Query) { $uri += '&search=' + [Uri]::EscapeDataString($Payload.Query) }
                if ($Payload.Compact) { $uri += '&num_parameters=min%3A1%2Cmax%3A1B' }
            }
            $response = $client.GetAsync($uri, $token).GetAwaiter().GetResult()
            try {
                if ([int]$response.StatusCode -in 401, 403, 404) { throw 'Hugging Face could not find a public repository at that ID.' }
                $null = $response.EnsureSuccessStatusCode()
                $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $data = ConvertFrom-Json -InputObject $body
                foreach ($item in $data) {
                    if ($Operation -eq 'search' -and $Payload.Compact) {
                        $count = [long]$item.gguf.total
                        if ($count -le 0) { $count = [long]$item.safetensors.total }
                        if ($count -le 0 -or $count -ge 1000000000) { continue }
                        # GGUF metadata can describe a projector or MTP head instead of the main model.
                        $name = ($item.id -split '/')[-1]
                        $sizes = [regex]::Matches($name, '(?i)(?<![a-z0-9.])(\d+(?:\.\d+)?)B(?=$|[^a-z0-9])')
                        if ($sizes | Where-Object { [double]::Parse($_.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture) -gt 1 }) { continue }
                        $ggufs = $item.siblings | Where-Object {
                            $_.rfilename -match '\.gguf$' -and
                            ($_.rfilename -split '/')[-1] -notmatch '^(mmproj|mtp)[-.]|-(?!00001)\d{5}-of-\d{5}\.gguf$'
                        }
                        if (-not $ggufs) { continue }
                    }
                    $item
                }
            } finally { $response.Dispose() }
            return
        }

        $variant = $Payload.Variant
        if ($Payload.Revision -notmatch '^[0-9a-f]{40}$' -or
            $Payload.Repo -notmatch '^(?:[a-zA-Z0-9_.-]+/)?[a-zA-Z0-9_.-]+$' -or
            $Payload.Repo -match '(^|/)\.{1,2}(/|$)') {
            throw 'Hugging Face did not return a valid repository and revision.'
        }
        $existing = Get-Item -LiteralPath $variant.Destination -ErrorAction SilentlyContinue
        $allowedNames = @('LocalModelChatSource.json') + @($variant.Files | ForEach-Object { ($_.rfilename -split '/')[-1] })
        if ($existing) {
            if (-not $Payload.Reinstall) { throw 'This model already has a local download folder.' }
            Confirm-ReplacementFolder $existing $allowedNames
        }
        $parent = [IO.Path]::GetDirectoryName($variant.Destination)
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($parent))
        if ($drive.AvailableFreeSpace -lt $variant.Bytes) { throw 'There is insufficient free disk space for this download.' }
        if (-not ('HubModelTransfer' -as [type])) {
            Add-Type -TypeDefinition $TransferSource -ReferencedAssemblies @('System.dll', 'System.Core.dll', [Net.Http.HttpClient].Assembly.Location)
        }
        [void][IO.Directory]::CreateDirectory($parent)
        $stage = Join-Path $parent ('.incoming-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($stage)
        foreach ($part in $variant.Files) {
            $token.ThrowIfCancellationRequested()
            $name = ($part.rfilename -split '/')[-1]
            if ($name -notmatch '\.gguf$' -or $name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
                throw 'The source contains an invalid GGUF filename.'
            }
            $Progress.Part++
            $encoded = ($part.rfilename -split '/' | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/'
            $uri = "$origin/$($Payload.Repo)/resolve/$($Payload.Revision)/$encoded"
            $target = Join-Path $stage $name
            [void][HubModelTransfer]::DownloadAsync($client, $uri, $target, [long]$part.size, [string]$part.lfs.sha256, $Progress, $token).GetAwaiter().GetResult()
        }
        $token.ThrowIfCancellationRequested()
        $sourceInfo = @{ Repo = $Payload.Repo; Revision = $Payload.Revision; SourcePath = $variant.SourcePath; Files = @($variant.Files) }
        [IO.File]::WriteAllText((Join-Path $stage 'LocalModelChatSource.json'), (ConvertTo-Json -InputObject $sourceInfo -Depth 7), [Text.UTF8Encoding]::new($false))
        $previous = $null
        if ($existing) {
            Confirm-ReplacementFolder (Get-Item -LiteralPath $variant.Destination -ErrorAction SilentlyContinue) $allowedNames
            $previous = Join-Path $parent ('.previous-' + [guid]::NewGuid().ToString('N'))
            [IO.Directory]::Move($variant.Destination, $previous)
        }
        try { [IO.Directory]::Move($stage, $variant.Destination) }
        catch {
            if ($previous) { [IO.Directory]::Move($previous, $variant.Destination) }
            throw
        }
        $stage = $null
        if ($previous) {
            try {
                foreach ($name in $allowedNames) { [IO.File]::Delete((Join-Path $previous $name)) }
                [IO.Directory]::Delete($previous)
            } catch { Write-Warning "The old copy remains at $previous." }
        }
        return $variant.EntryPath
    } finally {
        $client.Dispose()
        if ($stage -and [IO.Directory]::Exists($stage)) {
            foreach ($filePath in [IO.Directory]::EnumerateFiles($stage)) { [IO.File]::Delete($filePath) }
            [IO.Directory]::Delete($stage)
        }
    }
}

function Show-ModelDownloadDialog($Owner = $window) {
    [xml]$downloadMarkup = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="Download a model" Width="920" Height="665" MinWidth="716" MinHeight="490"
        MaxHeight="{Binding Source={x:Static SystemParameters.WorkArea}, Path=Height}"
        ShowInTaskbar="False" WindowStartupLocation="CenterOwner"
        Background="#141920" Foreground="#ECF2FA" FontFamily="Segoe UI" UseLayoutRounding="True">
    <Window.Resources>
        <Style TargetType="ListBox">
            <Setter Property="Background" Value="#19212B"/>
            <Setter Property="BorderBrush" Value="#3B4C60"/>
            <Setter Property="Foreground" Value="#ECF2FA"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="Padding" Value="4"/>
            <Setter Property="ScrollViewer.VerticalScrollBarVisibility" Value="Auto"/>
            <Setter Property="ScrollViewer.HorizontalScrollBarVisibility" Value="Disabled"/>
            <Setter Property="ScrollViewer.CanContentScroll" Value="True"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="ListBox">
                        <Border CornerRadius="8" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}">
                            <ScrollViewer Background="{TemplateBinding Background}" Focusable="False"
                                          CanContentScroll="{TemplateBinding ScrollViewer.CanContentScroll}"
                                          HorizontalScrollBarVisibility="{TemplateBinding ScrollViewer.HorizontalScrollBarVisibility}"
                                          VerticalScrollBarVisibility="{TemplateBinding ScrollViewer.VerticalScrollBarVisibility}">
                                <ItemsPresenter/>
                            </ScrollViewer>
                        </Border>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
        <Style TargetType="ListBoxItem">
            <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
            <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="ListBoxItem">
                        <Border x:Name="Row" Padding="9,7" CornerRadius="5" Background="Transparent"
                                BorderThickness="1" BorderBrush="Transparent">
                            <ContentPresenter/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Row" Property="Background" Value="#263446"/>
                            </Trigger>
                            <Trigger Property="IsSelected" Value="True">
                                <Setter TargetName="Row" Property="Background" Value="#233F5C"/>
                            </Trigger>
                            <Trigger Property="IsKeyboardFocused" Value="True">
                                <Setter TargetName="Row" Property="BorderBrush" Value="#77B9FE"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
        <Style x:Key="FitBadge" TargetType="Border">
            <Setter Property="CornerRadius" Value="4"/>
            <Setter Property="Padding" Value="6,2"/>
            <Setter Property="Background" Value="#293A4E"/>
            <Setter Property="TextElement.Foreground" Value="#BCD2EC"/>
            <Style.Triggers>
                <DataTrigger Binding="{Binding Fit}" Value="Fits">
                    <Setter Property="Background" Value="#1F3B32"/>
                    <Setter Property="TextElement.Foreground" Value="#A5E4C2"/>
                </DataTrigger>
                <DataTrigger Binding="{Binding Fit}" Value="Offload">
                    <Setter Property="Background" Value="#453823"/>
                    <Setter Property="TextElement.Foreground" Value="#F4CB85"/>
                </DataTrigger>
                <DataTrigger Binding="{Binding Fit}" Value="Unlikely">
                    <Setter Property="Background" Value="#482C37"/>
                    <Setter Property="TextElement.Foreground" Value="#F6B0C3"/>
                </DataTrigger>
            </Style.Triggers>
        </Style>
    </Window.Resources>
    <Grid Margin="24">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="*"/>
            <RowDefinition Height="Auto"/><RowDefinition Height="Auto"/>
        </Grid.RowDefinitions>
        <StackPanel>
            <TextBlock Text="Download a model" FontFamily="Segoe UI Light" FontSize="30"/>
            <TextBlock Text="Browse public GGUF models on Hugging Face." Foreground="#ACB9CA" Margin="0,3,0,16"/>
        </StackPanel>
        <DockPanel Grid.Row="1" Margin="0,0,0,12">
            <Button x:Name="HubSearchButton" DockPanel.Dock="Right" Width="98" Height="36" Margin="8,0,0,0"
                    FontSize="13" Background="#263446" Foreground="#ECF2FA" IsDefault="True" AutomationProperties.Name="Search">
                <StackPanel Orientation="Horizontal">
                    <Path Data="M 11,6 A 5,5 0 1 1 1,6 A 5,5 0 1 1 11,6 M 9.5,9.5 L 14,14"
                          Stroke="#ACD4FF" StrokeThickness="1.5" StrokeEndLineCap="Round" VerticalAlignment="Center" Margin="0,0,7,0"/>
                    <TextBlock Text="Search"/>
                </StackPanel>
            </Button>
            <ComboBox x:Name="HubSizeFilter" DockPanel.Dock="Right" Width="120" Height="36" Margin="8,0,0,0"
                      Style="{DynamicResource DarkDropdown}" AutomationProperties.Name="Filter by model parameters"/>
            <TextBox x:Name="HubQuery" Height="36" Tag="Search by model name or paste an owner/repository ID"
                     AutomationProperties.Name="Search Hugging Face models"/>
        </DockPanel>
        <Border Grid.Row="2" Background="#202A36" CornerRadius="6" Padding="10,7" Margin="0,0,0,12"
                ToolTip="Memory estimates add 15% to the GGUF size, with at least 1 GiB for runtime and context overhead. Actual memory varies with context size and offload. VRAM shown here excludes the launcher headroom setting.">
            <DockPanel>
                <TextBlock DockPanel.Dock="Right" Text="Approximate fit" Foreground="#ACB9CA" Margin="8,0,0,0"/>
                <Path DockPanel.Dock="Left" Data="M 4,4 H 12 V 12 H 4 Z M 6,6 H 10 V 10 H 6 Z M 1,6 H 4 M 1,10 H 4 M 12,6 H 15 M 12,10 H 15 M 6,1 V 4 M 10,1 V 4 M 6,12 V 15 M 10,12 V 15"
                      Stroke="#77B9FE" StrokeThickness="1.4" VerticalAlignment="Center" Margin="0,0,8,0"/>
                <TextBlock x:Name="HubMemoryBudget" TextTrimming="CharacterEllipsis"/>
            </DockPanel>
        </Border>
        <Grid Grid.Row="3">
            <Grid.ColumnDefinitions><ColumnDefinition Width="2*"/><ColumnDefinition Width="14"/><ColumnDefinition Width="3*"/></Grid.ColumnDefinitions>
            <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="*"/></Grid.RowDefinitions>
            <DockPanel Margin="0,0,0,6">
                <ComboBox x:Name="HubRepoSort" DockPanel.Dock="Right" Width="153" Height="30" Margin="6,0,0,0"
                          Style="{DynamicResource DarkDropdown}" AutomationProperties.Name="Sort repositories"
                          ToolTip="Sort the repositories in the current results."/>
                <TextBlock x:Name="HubResultsHeading" Text="Repositories" FontWeight="SemiBold" VerticalAlignment="Center"
                           TextTrimming="CharacterEllipsis"/>
            </DockPanel>
            <DockPanel Grid.Column="2" Margin="0,0,0,6">
                <ComboBox x:Name="HubFileSort" DockPanel.Dock="Right" Width="150" Height="30" Margin="6,0,0,0"
                          Style="{DynamicResource DarkDropdown}" AutomationProperties.Name="Sort GGUF files"/>
                <TextBlock x:Name="HubFilesHeading" Text="GGUF variants" FontWeight="SemiBold" VerticalAlignment="Center"
                           TextTrimming="CharacterEllipsis"/>
            </DockPanel>
            <ListBox x:Name="HubRepositories" Grid.Row="1" AutomationProperties.Name="Hugging Face repositories">
                <ListBox.ItemTemplate>
                    <DataTemplate>
                        <DockPanel ToolTip="{Binding Details}">
                            <Border x:Name="RepositoryIcon" DockPanel.Dock="Left" Width="28" Height="28" Background="#293A4E" CornerRadius="6"
                                    Margin="0,0,8,0" VerticalAlignment="Center">
                                <Path x:Name="RepositoryGlyph" Data="M 8,1 L 15,5 L 15,12 L 8,16 L 1,12 L 1,5 Z M 1,5 L 8,9 L 15,5 M 8,9 L 8,16"
                                      Stroke="#A7D1FF" StrokeThickness="1.25" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                            </Border>
                            <StackPanel>
                                <TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" FontWeight="SemiBold"/>
                                <TextBlock Text="{Binding Summary}" TextTrimming="CharacterEllipsis" Foreground="#ACB9CA" FontSize="12"/>
                                <TextBlock TextTrimming="CharacterEllipsis" Foreground="#ACB9CA" FontSize="12">
                                    <TextBlock.Style>
                                        <Style TargetType="TextBlock">
                                            <Setter Property="Text" Value="{Binding UpdatedLabel}"/>
                                            <Style.Triggers>
                                                <DataTrigger Binding="{Binding Tag, RelativeSource={RelativeSource AncestorType=ListBox}}" Value="Newest">
                                                    <Setter Property="Text" Value="{Binding CreatedLabel}"/>
                                                </DataTrigger>
                                                <Trigger Property="Text" Value="">
                                                    <Setter Property="Visibility" Value="Collapsed"/>
                                                </Trigger>
                                            </Style.Triggers>
                                        </Style>
                                    </TextBlock.Style>
                                </TextBlock>
                            </StackPanel>
                        </DockPanel>
                        <DataTemplate.Triggers>
                            <DataTrigger Binding="{Binding Downloaded}" Value="True">
                                <Setter TargetName="RepositoryIcon" Property="Background" Value="#1F3B32"/>
                                <Setter TargetName="RepositoryIcon" Property="ToolTip" Value="Contains a downloaded variant"/>
                                <Setter TargetName="RepositoryGlyph" Property="Stroke" Value="#A5E4C2"/>
                            </DataTrigger>
                        </DataTemplate.Triggers>
                    </DataTemplate>
                </ListBox.ItemTemplate>
            </ListBox>
            <ListBox x:Name="HubVariants" Grid.Row="1" Grid.Column="2" AutomationProperties.Name="GGUF files and sizes">
                <ListBox.ItemTemplate>
                    <DataTemplate>
                        <DockPanel ToolTip="{Binding SourcePath}">
                            <Border x:Name="VariantIcon" DockPanel.Dock="Left" Width="28" Height="28" Background="#293A4E" CornerRadius="6"
                                    Margin="0,0,8,0" VerticalAlignment="Center">
                                <Path x:Name="VariantGlyph" Data="M 2,1 H 10 L 14,5 V 16 H 2 Z M 10,1 V 5 H 14 M 5,9 H 11 M 5,12 H 11"
                                      Stroke="#A7D1FF" StrokeThickness="1.25" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                            </Border>
                            <StackPanel>
                                <DockPanel>
                                    <Border DockPanel.Dock="Right" Style="{StaticResource FitBadge}" Margin="8,0,0,0">
                                        <TextBlock FontSize="11" FontWeight="SemiBold">
                                            <TextBlock.Style>
                                                <Style TargetType="TextBlock">
                                                    <Setter Property="Text" Value="Fit unknown"/>
                                                    <Style.Triggers>
                                                        <DataTrigger Binding="{Binding Fit}" Value="Fits">
                                                            <Setter Property="Text" Value="Likely fits"/>
                                                        </DataTrigger>
                                                        <DataTrigger Binding="{Binding Fit}" Value="Offload">
                                                            <Setter Property="Text" Value="May fit with GPU"/>
                                                        </DataTrigger>
                                                        <DataTrigger Binding="{Binding Fit}" Value="Unlikely">
                                                            <Setter Property="Text" Value="Unlikely to fit"/>
                                                        </DataTrigger>
                                                    </Style.Triggers>
                                                </Style>
                                            </TextBlock.Style>
                                        </TextBlock>
                                    </Border>
                                    <TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
                                </DockPanel>
                                <TextBlock Foreground="#ACB9CA" FontSize="12" TextTrimming="CharacterEllipsis"><Run Text="{Binding SizeLabel, Mode=OneWay}"/><Run Text="  &#xB7;  "/><Run Text="{Binding MemoryLabel, Mode=OneWay}"/></TextBlock>
                            </StackPanel>
                        </DockPanel>
                        <DataTemplate.Triggers>
                            <DataTrigger Binding="{Binding Downloaded}" Value="True">
                                <Setter TargetName="VariantIcon" Property="Background" Value="#1F3B32"/>
                                <Setter TargetName="VariantIcon" Property="ToolTip" Value="Downloaded"/>
                                <Setter TargetName="VariantIcon" Property="AutomationProperties.Name" Value="Downloaded"/>
                                <Setter TargetName="VariantGlyph" Property="Stroke" Value="#A5E4C2"/>
                                <Setter TargetName="VariantGlyph" Property="StrokeThickness" Value="2"/>
                                <Setter TargetName="VariantGlyph" Property="Data" Value="M 2,8 L 6,12 L 14,4"/>
                            </DataTrigger>
                        </DataTemplate.Triggers>
                    </DataTemplate>
                </ListBox.ItemTemplate>
            </ListBox>
            <TextBlock x:Name="HubRepoEmpty" Grid.Row="1" Foreground="#ACB9CA" TextWrapping="Wrap"
                       Margin="20" HorizontalAlignment="Center" VerticalAlignment="Center" IsHitTestVisible="False"/>
            <TextBlock x:Name="HubFileEmpty" Grid.Row="1" Grid.Column="2" Foreground="#ACB9CA" TextWrapping="Wrap"
                       Margin="20" HorizontalAlignment="Center" VerticalAlignment="Center" IsHitTestVisible="False"/>
            <Path x:Name="HubRepoShimmer" Grid.Row="1" Margin="14,15" VerticalAlignment="Top" Height="156" Stretch="Fill"
                  Data="M0,0 H84 V14 H0 Z M0,22 H61 V30 H0 Z M0,53 H97 V67 H0 Z M0,75 H68 V83 H0 Z M0,106 H76 V120 H0 Z M0,128 H55 V136 H0 Z"
                  IsHitTestVisible="False" Visibility="Collapsed"/>
            <Path x:Name="HubFileShimmer" Grid.Row="1" Grid.Column="2" Margin="14,15" VerticalAlignment="Top" Height="156" Stretch="Fill"
                  Data="M0,0 H84 V14 H0 Z M0,22 H61 V30 H0 Z M0,53 H97 V67 H0 Z M0,75 H68 V83 H0 Z M0,106 H76 V120 H0 Z M0,128 H55 V136 H0 Z"
                  IsHitTestVisible="False" Visibility="Collapsed"/>
        </Grid>
        <StackPanel Grid.Row="4" Margin="0,12,0,12">
            <TextBlock x:Name="HubStatus" Foreground="#ACB9CA" TextWrapping="Wrap"
                       AutomationProperties.LiveSetting="Polite"/>
            <ProgressBar x:Name="HubProgress" Foreground="#77B9FE" Visibility="Collapsed" Margin="0,8,0,0"
                         AutomationProperties.Name="Model download progress"/>
            <TextBlock x:Name="HubTransfer" Foreground="#ACB9CA" TextTrimming="CharacterEllipsis" Margin="0,5,0,0" Visibility="Collapsed"/>
        </StackPanel>
        <DockPanel Grid.Row="5">
            <Button x:Name="HubClose" Content="Close" DockPanel.Dock="Right" Width="78" Height="36" Margin="8,0,0,0"
                    FontSize="13" Background="#263446" Foreground="#ECF2FA" IsCancel="True"/>
            <Button x:Name="HubDownload" Content="Download GGUF" DockPanel.Dock="Right" Width="136" Height="36" Margin="8,0,0,0"
                    FontSize="13" Background="#77B9FE" Foreground="#0D233A" IsEnabled="False"/>
            <Button x:Name="HubCancel" Content="Cancel download" DockPanel.Dock="Right" Width="122" Height="36"
                    FontSize="13" Background="#263446" Foreground="#ECF2FA" Visibility="Collapsed"/>
            <TextBlock x:Name="HubStorage" VerticalAlignment="Center" TextWrapping="Wrap"
                       Foreground="#ACB9CA" FontSize="12" Margin="0,0,12,0"/>
        </DockPanel>
    </Grid>
</Window>
'@
    $dialog = [Windows.Markup.XamlReader]::Load([System.Xml.XmlNodeReader]::new($downloadMarkup))
    $dialog.Resources.MergedDictionaries.Add($window.Resources)
    $dialog.Owner = $Owner
    $dialog.Icon = $window.Icon
    $queryBox = $dialog.FindName('HubQuery')
    $sizeFilter = $dialog.FindName('HubSizeFilter')
    $sizeFilter.ItemsSource = @('All sizes', 'Under 1B')
    $sizeFilter.SelectedIndex = 0
    $searchButton = $dialog.FindName('HubSearchButton')
    $resultsHeading = $dialog.FindName('HubResultsHeading')
    $filesHeading = $dialog.FindName('HubFilesHeading')
    $repositories = $dialog.FindName('HubRepositories')
    $variants = $dialog.FindName('HubVariants')
    Set-LocalModelChatTextMenu ($dialog.FindName('HubQuery'))
    Set-LocalModelChatContextMenu $repositories -Rows -Actions @(
        @{ Label = 'Open on Hugging Face'; Enable = { param($c) [bool]$c.Row }; Run = {
            param($c)
            $repoPath = ($c.Row.Id -split '/' | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/'
            Start-Process "https://huggingface.co/$repoPath"
        } }
        @{ Label = 'Copy repository ID'; Enable = { param($c) [bool]$c.Row }; Run = {
            param($c) [Windows.Clipboard]::SetText($c.Row.Id)
        } }
    )
    Set-LocalModelChatContextMenu $variants -Rows -Actions @(
        @{ Label = 'Download or use variant'; Enable = { param($c) [bool]$c.Row }; Run = {
            param($c)
            $c.Control.SelectedItem = $c.Row
            Invoke-LocalModelChatMenuButton $c.Control 'HubDownload'
        } }
        @{ Label = 'Copy GGUF filename'; Enable = { param($c) [bool]$c.Row }; Run = {
            param($c) [Windows.Clipboard]::SetText(($c.Row.SourcePath -split '/')[-1])
        } }
        @{ Label = 'Show download in Explorer'; Enable = { param($c) [bool]$c.Row.Downloaded }; Run = {
            param($c) Show-LocalModelChatFile $c.Row.EntryPath
        } }
    )
    $repoEmpty = $dialog.FindName('HubRepoEmpty')
    $fileEmpty = $dialog.FindName('HubFileEmpty')
    $repoShimmer = $dialog.FindName('HubRepoShimmer')
    $fileShimmer = $dialog.FindName('HubFileShimmer')
    foreach ($skeleton in $repoShimmer, $fileShimmer) {
        $brush = [Windows.Media.LinearGradientBrush]::new()
        $brush.StartPoint = [Windows.Point]::new(0, 0)
        $brush.EndPoint = [Windows.Point]::new(1, 0)
        $baseColor = [Windows.Media.Color]::FromRgb(37, 51, 67)
        $brush.GradientStops.Add([Windows.Media.GradientStop]::new($baseColor, 0.25))
        $brush.GradientStops.Add([Windows.Media.GradientStop]::new([Windows.Media.Color]::FromRgb(58, 77, 98), 0.5))
        $brush.GradientStops.Add([Windows.Media.GradientStop]::new($baseColor, 0.75))
        $brush.RelativeTransform = [Windows.Media.TranslateTransform]::new()
        $skeleton.Fill = $brush
    }
    $repoSort = $dialog.FindName('HubRepoSort')
    $fileSort = $dialog.FindName('HubFileSort')
    $repoSort.ItemsSource = @('Most downloaded', 'Recently updated', 'Newest', 'Fewest parameters', 'Most parameters', 'Name A-Z')
    $fileSort.ItemsSource = @('Smallest download', 'Largest download', 'Name A-Z')
    $repoSort.SelectedIndex = 0
    $fileSort.SelectedIndex = 0
    $memoryBudget = Get-DownloadMemoryBudget
    $ramBudgetLabel = if ($null -ne $memoryBudget.Ram) { "$(Format-DownloadSize $memoryBudget.Ram) RAM free" } else { 'Free RAM unknown' }
    $gpuBudgetLabel = if (-not $memoryBudget.UseCuda) { 'CPU only' }
        elseif ($null -ne $memoryBudget.Gpu) { "$(Format-DownloadSize $memoryBudget.Gpu) VRAM for offload" }
        else { 'Available VRAM unknown' }
    $dialog.FindName('HubMemoryBudget').Text = "This PC   $ramBudgetLabel   /   $gpuBudgetLabel"
    $downloadStatus = $dialog.FindName('HubStatus')
    $progressBar = $dialog.FindName('HubProgress')
    $transferLabel = $dialog.FindName('HubTransfer')
    $download = $dialog.FindName('HubDownload')
    $cancel = $dialog.FindName('HubCancel')
    $close = $dialog.FindName('HubClose')
    $storage = $dialog.FindName('HubStorage')
    $modelDrive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($modelRoot))
    $state = @{ Job = $null; Repo = $null; Closing = $false; Direct = $false }
    $downloadTimer = [Windows.Threading.DispatcherTimer]::new()
    $downloadTimer.Interval = [TimeSpan]::FromMilliseconds(150)

    function Set-HubEmptyState($List, $Message, $Skeleton, [bool]$Loading, [string]$EmptyText) {
        $Message.Text = if (-not $List.HasItems -and -not $Loading) { $EmptyText } else { '' }
        $visible = if ($Loading -and -not $List.HasItems) { 'Visible' } else { 'Collapsed' }
        if ($Skeleton.Visibility -eq $visible) { return }
        $Skeleton.Visibility = $visible
        $sweep = $null
        if ($visible -eq 'Visible' -and [Windows.SystemParameters]::ClientAreaAnimation) {
            $sweep = [Windows.Media.Animation.DoubleAnimation]::new(-0.8, 0.8, [Windows.Duration]::new([TimeSpan]::FromMilliseconds(1100)))
            $sweep.RepeatBehavior = [Windows.Media.Animation.RepeatBehavior]::Forever
        }
        $Skeleton.Fill.RelativeTransform.BeginAnimation([Windows.Media.TranslateTransform]::XProperty, $sweep)
    }

    function Update-DownloadControls {
        $busy = $null -ne $state.Job
        $transferring = $busy -and $state.Job.Operation -eq 'download'
        $searchButton.IsEnabled = -not $busy
        $queryBox.IsEnabled = -not $busy
        $sizeFilter.IsEnabled = -not $busy
        $repositories.IsEnabled = -not $busy
        $variants.IsEnabled = -not $busy
        $repoSort.IsEnabled = -not $busy -and $repositories.HasItems
        $fileSort.IsEnabled = -not $busy -and $variants.HasItems
        $download.IsEnabled = -not $busy -and $null -ne $variants.SelectedItem
        $progressBar.Visibility = if ($transferring) { 'Visible' } else { 'Collapsed' }
        $transferLabel.Visibility = $progressBar.Visibility
        $cancel.Visibility = $progressBar.Visibility
        $cancel.IsEnabled = $transferring -and -not $state.Job.Cancellation.IsCancellationRequested
        $download.Content = if ($variants.SelectedItem -and (Test-Path -LiteralPath $variants.SelectedItem.EntryPath -PathType Leaf)) {
            'Use installed model'
        } else { 'Download GGUF' }
        try { $diskLabel = "$(Format-DownloadSize $modelDrive.AvailableFreeSpace) free on $($modelDrive.Name.TrimEnd('\'))" }
        catch { $diskLabel = 'Free disk space unavailable' }
        if ($variants.HasItems) {
            $installedCount = @($variants.Items | Where-Object Downloaded).Count
            $diskLabel += "  /  $installedCount of $($variants.Items.Count) downloaded"
        }
        $storage.Text = $diskLabel
        $searching = $busy -and ($state.Job.Operation -eq 'search' -or ($state.Job.Operation -eq 'files' -and $state.Direct))
        $loadingFiles = $busy -and $state.Job.Operation -eq 'files'
        Set-HubEmptyState $repositories $repoEmpty $repoShimmer $searching 'No repositories to display.'
        $filePrompt = if ($repositories.SelectedItem) { 'No GGUF variants to display.' } else { 'Choose a repository to see its GGUF variants.' }
        Set-HubEmptyState $variants $fileEmpty $fileShimmer $loadingFiles $filePrompt
    }

    function Start-HubJob([string]$Operation, $Payload, [string]$Message) {
        $worker = [PowerShell]::Create()
        $cancellation = [Threading.CancellationTokenSource]::new()
        $progress = [hashtable]::Synchronized(@{ Bytes = 0L; Part = 0; Streams = 0; Verifying = $false })
        try {
            [void]$worker.AddScript($hubWorker.ToString()).AddArgument($Operation).AddArgument($Payload).
                AddArgument($cancellation).AddArgument($progress).AddArgument($hubTransferSource)
            $handle = $worker.BeginInvoke()
        } catch {
            $worker.Dispose()
            $cancellation.Dispose()
            $downloadStatus.Text = $_.Exception.Message
            return
        }
        $state.Job = @{
            Operation = $Operation; Worker = $worker; Handle = $handle; Cancellation = $cancellation
            Progress = $progress; Clock = [Diagnostics.Stopwatch]::StartNew(); Payload = $Payload
        }
        $downloadStatus.Text = $Message
        Update-DownloadControls
    }

    function Search-Hub {
        $query = $queryBox.Text.Trim()
        $state.Repo = $null
        $repositories.ItemsSource = $null
        $variants.ItemsSource = $null
        $filesHeading.Text = 'GGUF variants'
        $filesHeading.ToolTip = $null
        $compact = $sizeFilter.SelectedIndex -eq 1
        $resultsHeading.Text = if ($compact) { 'Under 1B parameters' }
            elseif ($query) { 'Search results' } else { 'Popular repositories' }
        $repoId = $query -replace '^https://huggingface\.co/', ''
        $repoId = $repoId.TrimEnd('/')
        $state.Direct = $repoId -match '^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$'
        if ($state.Direct) {
            $resultsHeading.Text = 'Search results'
            Start-HubJob 'files' $repoId "Opening $repoId..."
        } else { Start-HubJob 'search' @{ Query = $query; Compact = $compact } 'Searching Hugging Face...' }
    }

    function New-HubRepositoryRow($Model) {
        $segments = $Model.id -split '/'
        $publisher = if ($segments.Count -gt 1) { $segments[0] } else { '' }
        $parameters = [long]$Model.gguf.total
        if ($parameters -le 0) { $parameters = [long]$Model.safetensors.total }
        $summary = @($publisher)
        if ($parameters -ge 1e9) { $summary += ('{0:0.#}B params' -f ($parameters / 1e9)) }
        elseif ($parameters -gt 0) { $summary += ('{0:0.#}M params' -f ($parameters / 1e6)) }
        $created = $updated = [DateTimeOffset]::MinValue
        $createdLabel = if ([DateTimeOffset]::TryParse([string]$Model.createdAt, [ref]$created)) { 'Created {0:MMM d, yyyy}' -f $created }
        $updatedLabel = if ([DateTimeOffset]::TryParse([string]$Model.lastModified, [ref]$updated)) { 'Updated {0:MMM d, yyyy}' -f $updated }
        $downloaded = $false
        $downloadRoot = Join-Path $modelRoot 'HuggingFace'
        if (Test-Path -LiteralPath $downloadRoot -PathType Container) {
            foreach ($file in $Model.siblings) {
                $name = ($file.rfilename -split '/')[-1]
                if ($name -notmatch '\.gguf$' -or $name -match $auxiliaryFile -or
                    $name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $name.Length -gt 255) { continue }
                $directory = Get-HubDownloadPath $Model.id $file.rfilename
                if (Test-Path -LiteralPath (Join-Path $directory $name) -PathType Leaf) {
                    $downloaded = $true
                    break
                }
            }
        }
        [pscustomobject]@{
            Id = $Model.id
            Downloaded = $downloaded
            Name = $segments[-1]
            Summary = ($summary | Where-Object { $_ }) -join ' / '
            Parameters = $parameters
            HasParameters = $parameters -gt 0
            HasCreated = [bool]$createdLabel
            HasUpdated = [bool]$updatedLabel
            Created = $created
            Updated = $updated
            CreatedLabel = [string]$createdLabel
            UpdatedLabel = [string]$updatedLabel
            Downloads = [long]$Model.downloads
            Details = (@($Model.id, $createdLabel, $updatedLabel, ('{0:N0} downloads' -f [long]$Model.downloads)) | Where-Object { $_ }) -join [Environment]::NewLine
        }
    }

    function Set-HubSort($List, [string]$Order) {
        if (-not $List.ItemsSource) { return }
        $List.Tag = $Order
        $fields = switch ($Order) {
            'Most downloaded'    { '-Downloads' }
            'Recently updated'   { '-HasUpdated'; '-Updated' }
            'Newest'             { '-HasCreated'; '-Created' }
            'Fewest parameters'  { '-HasParameters'; 'Parameters' }
            'Most parameters'    { '-HasParameters'; '-Parameters' }
            'Smallest download'  { 'Bytes' }
            'Largest download'   { '-Bytes' }
        }
        $view = [Windows.Data.CollectionViewSource]::GetDefaultView($List.ItemsSource)
        $deferred = $view.DeferRefresh()
        try {
            $view.SortDescriptions.Clear()
            foreach ($field in @($fields | Where-Object { $_ }) + @('Name')) {
                $direction = if ($field.StartsWith('-')) { 'Descending' } else { 'Ascending' }
                $view.SortDescriptions.Add([ComponentModel.SortDescription]::new($field.TrimStart('-'), $direction))
            }
        } finally { $deferred.Dispose() }
    }

    function Select-DownloadedModel([string]$Path) {
        $file = Confirm-Gguf $Path
        $entry = $picker.Items | Where-Object Path -EQ $file.FullName | Select-Object -First 1
        if (-not $entry) {
            $entry = New-ModelEntry $file
            [void]$picker.Items.Add($entry)
        }
        Update-LibrarySummary
        $picker.SelectedItem = $entry
        $status.Text = 'Ready to start llama-server.'
    }

    $searchButton.Add_Click({ if (-not $state.Job) { Search-Hub } })
    $sizeFilter.Add_SelectionChanged({ if (-not $state.Job) { Search-Hub } })
    $repoSort.Add_SelectionChanged({ Set-HubSort $repositories $repoSort.SelectedItem })
    $fileSort.Add_SelectionChanged({ Set-HubSort $variants $fileSort.SelectedItem })
    $repositories.Add_SelectionChanged({
        if ($state.Job -or -not $repositories.SelectedItem) { return }
        $repoId = $repositories.SelectedItem.Id
        if ($state.Repo -and $state.Repo.id -eq $repoId) { return }
        $state.Direct = $false
        $state.Repo = $null
        $variants.ItemsSource = $null
        $filesHeading.Text = 'GGUF variants'
        $filesHeading.ToolTip = $null
        Start-HubJob 'files' $repoId "Loading files from $repoId..."
    })
    $variants.Add_SelectionChanged({
        Update-DownloadControls
        if ($state.Job -or -not $variants.SelectedItem) { return }
        $variant = $variants.SelectedItem
        $downloadStatus.Text = if (Test-Path -LiteralPath $variant.EntryPath -PathType Leaf) { 'This GGUF is already installed.' } else { '' }
    })
    $download.Add_Click({
        $variant = $variants.SelectedItem
        if ($state.Job -or -not $variant -or -not $state.Repo) { return }
        try {
            if (Test-Path -LiteralPath $variant.EntryPath -PathType Leaf) {
                Select-DownloadedModel $variant.EntryPath
                $dialog.Close()
                return
            }
            $progressBar.Value = 0
            $transferLabel.Text = ''
            $payload = @{ Variant = $variant; Repo = $state.Repo.id; Revision = $state.Repo.sha }
            Start-HubJob 'download' $payload "Downloading $($variant.Name)..."
        } catch { $downloadStatus.Text = $_.Exception.Message }
    })
    $cancel.Add_Click({
        if (-not $state.Job) { return }
        $state.Job.Cancellation.Cancel()
        $downloadStatus.Text = 'Cancelling download...'
        Update-DownloadControls
    })
    $close.Add_Click({ $dialog.Close() })
    $dialog.Add_Closing({
        param($sender, $eventArgs)
        if (-not $state.Job) { return }
        $eventArgs.Cancel = $true
        if ($state.Closing) { return }
        if ($state.Job.Operation -eq 'download' -and -not $state.Job.Cancellation.IsCancellationRequested) {
            $result = Show-LocalModelChatDialog -Owner $dialog -Title 'Cancel download?' -Message 'Partial download files will be discarded.' -Accept 'Cancel download' -Cancel 'Keep going' -Kind Danger
            if (-not $result.Accepted) { return }
        }
        $state.Closing = $true
        if ($state.Job) {
            $state.Job.Cancellation.Cancel()
            $downloadStatus.Text = 'Closing...'
            Update-DownloadControls
        } else { $eventArgs.Cancel = $false }
    })
    $downloadTimer.Add_Tick({
        $job = $state.Job
        if (-not $job) { return }
        if ($job.Operation -eq 'download') {
            $total = $job.Payload.Variant.Bytes
            $received = $job.Progress.Bytes
            $progressBar.Value = [Math]::Min(100, 100 * $received / $total)
            $rate = $received / [Math]::Max(1, $job.Clock.Elapsed.TotalSeconds)
            $transferLabel.Text = if ($job.Progress.Verifying) { 'Verifying downloaded file...' }
                else { '{0} of {1}  /  {2}/s' -f (Format-DownloadSize $received), (Format-DownloadSize $total), (Format-DownloadSize $rate) }
            if (-not $job.Progress.Verifying -and $job.Progress.Streams -gt 1) {
                $transferLabel.Text += "  /  $($job.Progress.Streams) connections"
            }
            if ($job.Payload.Variant.Files.Count -gt 1 -and $job.Progress.Part -gt 0) {
                $transferLabel.Text += "  /  File $($job.Progress.Part) of $($job.Payload.Variant.Files.Count)"
            }
        }
        if (-not $job.Handle.IsCompleted) { return }
        try {
            $output = @($job.Worker.EndInvoke($job.Handle))
            if ($state.Closing) { return }
            switch ($job.Operation) {
                'search' {
                    $rows = @(foreach ($model in $output) { if ($model.id) { New-HubRepositoryRow $model } })
                    $repositories.ItemsSource = $rows
                    Set-HubSort $repositories $repoSort.SelectedItem
                    $downloadStatus.Text = if ($rows.Count) { '' }
                        elseif ($job.Payload.Compact) { 'No matching GGUFs under 1B. Try a different name or switch to All sizes.' }
                        else { 'No public GGUF repositories found. Try a different model name or an exact repository ID.' }
                }
                'files' {
                    $state.Repo = $output | Select-Object -First 1
                    if (-not $state.Repo -or $state.Repo.private -or $state.Repo.gated) {
                        throw 'This repository requires Hugging Face sign-in or access approval.'
                    }
                    if ($state.Direct) {
                        $repositories.ItemsSource = @((New-HubRepositoryRow $state.Repo))
                        Set-HubSort $repositories $repoSort.SelectedItem
                        $repositories.SelectedIndex = 0
                    }
                    $filesHeading.ToolTip = $state.Repo.id
                    $files = @(Get-HubVariants $state.Repo $memoryBudget)
                    if ($files.Count) { $filesHeading.Text = "GGUF variants ($($files.Count))" }
                    $variants.ItemsSource = $files
                    Set-HubSort $variants $fileSort.SelectedItem
                    $downloadStatus.Text = if ($files.Count) { '' } else { 'No complete GGUF model files were found in this repository.' }
                }
                'download' {
                    Select-DownloadedModel ([string]$output[0])
                    $job.Payload.Variant.Downloaded = $true
                    $variants.Items.Refresh()
                    $variants.SelectedItem = $job.Payload.Variant
                    $repository = $repositories.SelectedItem
                    if ($repository -and -not $repository.Downloaded) {
                        $repository.Downloaded = $true
                        $repositories.Items.Refresh()
                        $repositories.SelectedItem = $repository
                    }
                    $downloadStatus.Text = "Installed $($job.Payload.Variant.Name) and selected it in Local Model Chat."
                }
            }
        } catch {
            $downloadStatus.Text = if ($job.Cancellation.IsCancellationRequested) { 'Cancelled. Partial download files were discarded.' }
                else { $_.Exception.GetBaseException().Message }
        } finally {
            $job.Worker.Dispose()
            $job.Cancellation.Dispose()
            $state.Job = $null
            if ($state.Closing) { $dialog.Close() } else { Update-DownloadControls }
        }
    })
    $dialog.Add_ContentRendered({
        [void]$queryBox.Focus()
        Search-Hub
    })
    Update-DownloadControls
    $downloadTimer.Start()
    try { [void]$dialog.ShowDialog() }
    finally { $downloadTimer.Stop() }
}
