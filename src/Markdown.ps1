function Add-LocalModelChatMarkdownInlines($Inlines, [string]$Text) {
    if (-not $Text) { return }
    $pattern = '(`[^`]+`|\[[^\]]+\]\((https?://[^)\s]+)\)|\*\*\*[^*]+\*\*\*|___[^_]+___|\*\*[^*]+\*\*|__[^_]+__|~~[^~]+~~|\*[^*\r\n]+\*|_[^_\r\n]+_)'
    $pos = 0
    foreach ($m in [regex]::Matches($Text, $pattern)) {
        if ($m.Index -gt $pos) {
            [void]$Inlines.Add([Windows.Documents.Run]::new($Text.Substring($pos, $m.Index - $pos)))
        }
        $tok = $m.Value
        if ($tok.StartsWith('`') -and $tok.EndsWith('`')) {
            $run = [Windows.Documents.Run]::new($tok.Substring(1, $tok.Length - 2))
            $run.FontFamily = [Windows.Media.FontFamily]::new('Consolas, Cascadia Mono, Courier New')
            $run.Background = '#2B3848'
            $run.Foreground = '#E6EDF5'
            [void]$Inlines.Add($run)
        } elseif ($tok.StartsWith('[') -and $m.Groups[2].Success) {
            $labelEnd = $tok.IndexOf('](')
            $label = $tok.Substring(1, $labelEnd - 1)
            $url = $m.Groups[2].Value
            $link = [Windows.Documents.Hyperlink]::new([Windows.Documents.Run]::new($label))
            $link.Foreground = '#7AB8F5'
            $link.Tag = $url
            $link.Add_Click({ param($s, $e) try { Start-Process $s.Tag } catch { Write-LocalModelChatLog "Could not open link: $($_.Exception.Message)" 'Warning' } })
            [void]$Inlines.Add($link)
        } elseif (($tok.StartsWith('***') -and $tok.EndsWith('***')) -or ($tok.StartsWith('___') -and $tok.EndsWith('___'))) {
            $run = [Windows.Documents.Run]::new($tok.Substring(3, $tok.Length - 6))
            $run.FontWeight = 'Bold'
            $run.FontStyle = 'Italic'
            [void]$Inlines.Add($run)
        } elseif (($tok.StartsWith('**') -and $tok.EndsWith('**')) -or ($tok.StartsWith('__') -and $tok.EndsWith('__'))) {
            $run = [Windows.Documents.Run]::new($tok.Substring(2, $tok.Length - 4))
            $run.FontWeight = 'Bold'
            [void]$Inlines.Add($run)
        } elseif ($tok.StartsWith('~~') -and $tok.EndsWith('~~')) {
            $run = [Windows.Documents.Run]::new($tok.Substring(2, $tok.Length - 4))
            $run.TextDecorations = [Windows.TextDecorations]::Strikethrough
            [void]$Inlines.Add($run)
        } else {
            $run = [Windows.Documents.Run]::new($tok.Substring(1, $tok.Length - 2))
            $run.FontStyle = 'Italic'
            [void]$Inlines.Add($run)
        }
        $pos = $m.Index + $m.Length
    }
    if ($pos -lt $Text.Length) {
        [void]$Inlines.Add([Windows.Documents.Run]::new($Text.Substring($pos)))
    }
}

function Split-LocalModelChatTableRow([string]$Line) {
    $trimmed = $Line.Trim()
    if ($trimmed.StartsWith('|')) { $trimmed = $trimmed.Substring(1) }
    if ($trimmed.EndsWith('|')) { $trimmed = $trimmed.Substring(0, $trimmed.Length - 1) }
    $cells = @($trimmed -split '\|')
    for ($c = 0; $c -lt $cells.Count; $c++) {
        $cells[$c] = $cells[$c].Trim()
    }
    return $cells
}

function New-LocalModelChatMarkdownTable([string[]]$Headers, [string[]]$Alignments, [object[]]$Rows) {
    $table = [Windows.Documents.Table]::new()
    $table.CellSpacing = 0
    $table.Margin = [Windows.Thickness]::new(0, 2, 0, 8)
    $table.BorderBrush = '#2E3B4B'
    $table.BorderThickness = [Windows.Thickness]::new(1, 1, 0, 0)
    $colCount = $Headers.Count
    for ($c = 0; $c -lt $colCount; $c++) {
        [void]$table.Columns.Add([Windows.Documents.TableColumn]::new())
    }

    $addRow = {
        param($Group, [string[]]$Cells, [string]$Bg, [bool]$IsHeader)
        $row = [Windows.Documents.TableRow]::new()
        $row.Background = $Bg
        for ($c = 0; $c -lt $colCount; $c++) {
            $cellText = if ($c -lt $Cells.Count) { $Cells[$c] } else { '' }
            $p = [Windows.Documents.Paragraph]::new()
            $p.Margin = [Windows.Thickness]::new(0)
            if ($c -lt $Alignments.Count) { $p.TextAlignment = $Alignments[$c] }
            if ($IsHeader) { $p.FontWeight = 'SemiBold' }
            Add-LocalModelChatMarkdownInlines $p.Inlines $cellText
            $cell = [Windows.Documents.TableCell]::new($p)
            $cell.Padding = [Windows.Thickness]::new(8, 5, 8, 5)
            $cell.BorderBrush = '#2E3B4B'
            $cell.BorderThickness = [Windows.Thickness]::new(0, 0, 1, 1)
            [void]$row.Cells.Add($cell)
        }
        [void]$Group.Rows.Add($row)
    }

    $headerGroup = [Windows.Documents.TableRowGroup]::new()
    & $addRow $headerGroup $Headers '#1A2430' $true
    [void]$table.RowGroups.Add($headerGroup)

    if ($Rows.Count -gt 0) {
        $bodyGroup = [Windows.Documents.TableRowGroup]::new()
        for ($r = 0; $r -lt $Rows.Count; $r++) {
            $bg = if ($r % 2 -eq 0) { '#141B23' } else { '#18212C' }
            & $addRow $bodyGroup $Rows[$r] $bg $false
        }
        [void]$table.RowGroups.Add($bodyGroup)
    }
    return $table
}

function ConvertTo-LocalModelChatMarkdownDocument([string]$Markdown) {
    $doc = [Windows.Documents.FlowDocument]::new()
    $doc.PagePadding = [Windows.Thickness]::new(0)
    $doc.FontFamily = [Windows.Media.FontFamily]::new('Segoe UI')
    $doc.FontSize = 14
    $doc.Foreground = '#ECF2FA'
    if ([string]::IsNullOrEmpty($Markdown)) { return $doc }

    $lines = $Markdown -split "\r?\n"
    $i = 0
    $paraLines = [Collections.Generic.List[string]]::new()

    $flushParagraph = {
        if ($paraLines.Count -eq 0) { return }
        $p = [Windows.Documents.Paragraph]::new()
        $p.Margin = [Windows.Thickness]::new(0, 0, 0, 8)
        Add-LocalModelChatMarkdownInlines $p.Inlines ($paraLines -join "`n")
        [void]$doc.Blocks.Add($p)
        $paraLines.Clear()
    }

    while ($i -lt $lines.Count) {
        $line = $lines[$i]

        if ($line -match '^\s*```(\S*)') {
            $codeLang = $Matches[1]
            & $flushParagraph
            $i++
            $codeLines = [Collections.Generic.List[string]]::new()
            while ($i -lt $lines.Count -and $lines[$i] -notmatch '^\s*```\s*$') {
                [void]$codeLines.Add($lines[$i])
                $i++
            }
            $codeText = [Windows.Controls.TextBlock]::new()
            $codeText.FontFamily = [Windows.Media.FontFamily]::new('Consolas, Cascadia Mono, Courier New')
            $codeText.FontSize = 13
            $codeText.TextWrapping = 'Wrap'
            Add-LocalModelChatHighlightedCode $codeText.Inlines ($codeLines -join "`n") $codeLang

            $codeBox = [Windows.Controls.Border]::new()
            $codeBox.CornerRadius = [Windows.CornerRadius]::new(6)
            $codeBox.Margin = [Windows.Thickness]::new(0, 0, 0, 8)
            $codeBox.Padding = [Windows.Thickness]::new(10, 8, 10, 8)
            $codeBox.Background = '#141B23'
            $codeBox.BorderBrush = '#2E3B4B'
            $codeBox.BorderThickness = [Windows.Thickness]::new(1)
            $codeBox.Child = $codeText

            $buc = [Windows.Documents.BlockUIContainer]::new($codeBox)
            $buc.Margin = [Windows.Thickness]::new(0)
            [void]$doc.Blocks.Add($buc)
            $i++
            continue
        }

        if ($line -match '^\s*$') {
            & $flushParagraph
            $i++
            continue
        }

        if ($line -match '^\s*(#{1,6})\s+(.+)$') {
            & $flushParagraph
            $level = $Matches[1].Length
            $sizes = @(20, 18, 16, 15, 14, 13)
            $h = [Windows.Documents.Paragraph]::new()
            $h.Margin = [Windows.Thickness]::new(0, 4, 0, 6)
            $h.FontSize = $sizes[$level - 1]
            $h.FontWeight = 'SemiBold'
            Add-LocalModelChatMarkdownInlines $h.Inlines $Matches[2].Trim()
            [void]$doc.Blocks.Add($h)
            $i++
            continue
        }

        if ($line -match '^\s*([-*_])\s*\1\s*\1[\s\1]*$') {
            & $flushParagraph
            $rule = [Windows.Controls.Border]::new()
            $rule.Height = 1
            $rule.Background = '#3A4758'
            $rule.Margin = [Windows.Thickness]::new(0, 4, 0, 8)
            [void]$doc.Blocks.Add([Windows.Documents.BlockUIContainer]::new($rule))
            $i++
            continue
        }

        if ($line -match '^\s*>\s?(.*)$') {
            & $flushParagraph
            $quoteLines = [Collections.Generic.List[string]]::new()
            while ($i -lt $lines.Count -and $lines[$i] -match '^\s*>\s?(.*)$') {
                [void]$quoteLines.Add($Matches[1])
                $i++
            }
            $q = [Windows.Documents.Paragraph]::new()
            $q.Margin = [Windows.Thickness]::new(0, 2, 0, 8)
            $q.Padding = [Windows.Thickness]::new(10, 2, 0, 2)
            $q.BorderBrush = '#4F6B8A'
            $q.BorderThickness = [Windows.Thickness]::new(3, 0, 0, 0)
            $q.Foreground = '#B9C7D8'
            Add-LocalModelChatMarkdownInlines $q.Inlines ($quoteLines -join "`n")
            [void]$doc.Blocks.Add($q)
            continue
        }

        if ($line -match '^\s*([-*+]|\d+\.)\s+(.+)$') {
            & $flushParagraph
            $ordered = $Matches[1] -match '^\d+\.$'
            $list = [Windows.Documents.List]::new()
            $list.Margin = [Windows.Thickness]::new(0, 0, 0, 8)
            $list.Padding = [Windows.Thickness]::new(18, 0, 0, 0)
            $list.MarkerStyle = if ($ordered) { 'Decimal' } else { 'Disc' }
            while ($i -lt $lines.Count -and $lines[$i] -match '^\s*([-*+]|\d+\.)\s+(.+)$') {
                $itemPara = [Windows.Documents.Paragraph]::new()
                $itemPara.Margin = [Windows.Thickness]::new(0, 0, 0, 3)
                Add-LocalModelChatMarkdownInlines $itemPara.Inlines $Matches[2]
                [void]$list.ListItems.Add([Windows.Documents.ListItem]::new($itemPara))
                $i++
            }
            [void]$doc.Blocks.Add($list)
            continue
        }

        if ($line -match '\|' -and ($i + 1) -lt $lines.Count -and $lines[$i + 1] -match '^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$|^\s*\|\s*:?-{3,}:?\s*\|\s*$') {
            & $flushParagraph
            $headers = Split-LocalModelChatTableRow $line
            $sepCells = Split-LocalModelChatTableRow $lines[$i + 1]
            $alignments = foreach ($s in $sepCells) {
                if ($s -match '^:-+:$') { 'Center' }
                elseif ($s -match '-+:$') { 'Right' }
                else { 'Left' }
            }
            $i += 2
            $bodyRows = [Collections.Generic.List[object]]::new()
            while ($i -lt $lines.Count -and $lines[$i] -match '\|' -and $lines[$i] -notmatch '^\s*$') {
                [void]$bodyRows.Add((Split-LocalModelChatTableRow $lines[$i]))
                $i++
            }
            [void]$doc.Blocks.Add((New-LocalModelChatMarkdownTable $headers $alignments $bodyRows.ToArray()))
            continue
        }

        [void]$paraLines.Add($line)
        $i++
    }
    & $flushParagraph

    if ($doc.Blocks.Count -gt 0) {
        $first = $doc.Blocks.FirstBlock
        if ($first -is [Windows.Documents.Paragraph] -or $first -is [Windows.Documents.List] -or $first -is [Windows.Documents.Table]) {
            $first.Margin = [Windows.Thickness]::new($first.Margin.Left, 0, $first.Margin.Right, $first.Margin.Bottom)
        }
        $last = $doc.Blocks.LastBlock
        if ($last -is [Windows.Documents.Paragraph] -or $last -is [Windows.Documents.List] -or $last -is [Windows.Documents.Table]) {
            $last.Margin = [Windows.Thickness]::new($last.Margin.Left, $last.Margin.Top, $last.Margin.Right, 0)
        } elseif ($last -is [Windows.Documents.BlockUIContainer] -and $last.Child -is [Windows.FrameworkElement]) {
            $m = $last.Child.Margin
            $last.Child.Margin = [Windows.Thickness]::new($m.Left, $m.Top, $m.Right, 0)
        }
    }
    return $doc
}

$script:markdownRichTextTemplate = $null
$script:markdownTypeface = $null
function Get-LocalModelChatMarkdownMaxWidth([string]$Content) {
    if ([string]::IsNullOrEmpty($Content) -or $Content -match '(?m)^\s*```|\|.*\|') { return [double]::PositiveInfinity }
    if (-not $script:markdownTypeface) {
        $script:markdownTypeface = [Windows.Media.Typeface]::new(
            [Windows.Media.FontFamily]::new('Segoe UI'),
            [Windows.FontStyles]::Normal,
            [Windows.FontWeights]::SemiBold,
            [Windows.FontStretches]::Normal)
    }
    $maxW = 0.0
    foreach ($line in ($Content -split "\r?\n")) {
        if (-not $line) { continue }
        $isHeading = $line -match '^\s*#{1,6}\s+'
        $clean = $line -replace '^\s*(?:#{1,6}|>|[-*+]|\d+\.)\s+', '' -replace '(\*\*|__|~~|`|\*)', ''
        $size = if ($isHeading) { 20.0 } else { 14.0 }
        $ft = [Windows.Media.FormattedText]::new(
            $clean,
            [Globalization.CultureInfo]::CurrentUICulture,
            [Windows.FlowDirection]::LeftToRight,
            $script:markdownTypeface,
            $size,
            [Windows.Media.Brushes]::White)
        if ($ft.WidthIncludingTrailingWhitespace -gt $maxW) {
            $maxW = $ft.WidthIncludingTrailingWhitespace
        }
    }
    if ($maxW -le 0) { return [double]::PositiveInfinity }
    return [Math]::Ceiling($maxW + 24.0)
}

function New-LocalModelChatMarkdownMessage([string]$Content) {
    if (-not $script:markdownRichTextTemplate) {
        $tplXml = '<ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RichTextBox"><ScrollViewer x:Name="PART_ContentHost" Focusable="False" Padding="0" Margin="0" VerticalScrollBarVisibility="Disabled" HorizontalScrollBarVisibility="Disabled"/></ControlTemplate>'
        $script:markdownRichTextTemplate = [Windows.Markup.XamlReader]::Parse($tplXml)
    }
    $box = [Windows.Controls.RichTextBox]::new()
    $box.Template = $script:markdownRichTextTemplate
    $box.Background = [Windows.Media.Brushes]::Transparent
    $box.BorderThickness = [Windows.Thickness]::new(0)
    $box.Padding = [Windows.Thickness]::new(0)
    $box.Foreground = '#ECF2FA'
    $box.FontSize = 14
    $box.IsReadOnly = $true
    $box.IsUndoEnabled = $false
    $box.IsDocumentEnabled = $true
    $box.VerticalScrollBarVisibility = 'Disabled'
    $box.HorizontalScrollBarVisibility = 'Disabled'
    $box.MaxWidth = Get-LocalModelChatMarkdownMaxWidth $Content
    $box.Document = ConvertTo-LocalModelChatMarkdownDocument $Content
    [Windows.Automation.AutomationProperties]::SetName($box, 'Message text')
    Add-Member -InputObject $box -NotePropertyName 'Text' -NotePropertyValue $Content -Force
    return $box
}
