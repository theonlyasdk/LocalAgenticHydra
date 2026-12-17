function Get-LocalModelChatEstimatedTurnHeight($Turn) {
    $content = [string]$Turn.content
    if (-not $content) { return 72.0 }
    $newlines = $content.Length - $content.Replace("`n", '').Length
    $lines = 1 + $newlines + [int][Math]::Floor($content.Length / 68)
    return [Math]::Max(64.0, [Math]::Min(1200.0, 46.0 + $lines * 21.0))
}

function Initialize-LocalModelChatVirtualizer($View) {
    $top = [Windows.Controls.Border]::new()
    $top.Height = 0
    $bottom = [Windows.Controls.Border]::new()
    $bottom.Height = 0
    $state = @{
        Items = [Collections.Generic.List[hashtable]]::new()
        TopSpacer = $top
        BottomSpacer = $bottom
        StartIndex = 0
        EndIndex = -1
        LastOffset = -1.0
        CacheQueue = [Collections.Generic.Queue[int]]::new()
        ConvCaches = @{}
        ConvOrder = [Collections.Generic.List[object]]::new()
        CurrentConv = $null
        Updating = $false
    }
    $View.Virtualizer = $state
    $View.Messages.Children.Clear()
    [void]$View.Messages.Children.Add($top)
    [void]$View.Messages.Children.Add($bottom)
}

function Set-LocalModelChatVirtualizedTurns($View, $Turns, $Conversation = $null) {
    if (-not $View.Virtualizer) { Initialize-LocalModelChatVirtualizer $View }
    $v = $View.Virtualizer

    if ($v.CurrentConv -and $v.CurrentConv -ne $Conversation -and $v.Items.Count -gt 0) {
        $v.ConvCaches[$v.CurrentConv] = @{
            Items = $v.Items
            StartIndex = $v.StartIndex
            EndIndex = $v.EndIndex
            TopH = $v.TopSpacer.Height
            BottomH = $v.BottomSpacer.Height
        }
        [void]$v.ConvOrder.Remove($v.CurrentConv)
        [void]$v.ConvOrder.Add($v.CurrentConv)
        while ($v.ConvOrder.Count -gt 6) {
            $evictConv = $v.ConvOrder[0]
            $v.ConvOrder.RemoveAt(0)
            $v.ConvCaches.Remove($evictConv)
        }
    }

    $View.Messages.Children.Clear()
    [void]$View.Messages.Children.Add($v.TopSpacer)
    [void]$View.Messages.Children.Add($v.BottomSpacer)
    $v.CurrentConv = $Conversation
    $v.LastOffset = -1.0
    $v.CacheQueue.Clear()

    $cached = if ($Conversation) { $v.ConvCaches[$Conversation] } else { $null }
    if ($cached -and $cached.Items.Count -eq @($Turns).Count) {
        $v.Items = $cached.Items
        $v.StartIndex = $cached.StartIndex
        $v.EndIndex = $cached.EndIndex
        $v.TopSpacer.Height = $cached.TopH
        $v.BottomSpacer.Height = $cached.BottomH
        $pos = 1
        for ($i = $v.StartIndex; $i -le $v.EndIndex; $i++) {
            $el = $v.Items[$i].Element
            if ($el) {
                $View.Messages.Children.Insert($pos, $el)
                $pos++
            }
        }
        Update-LocalModelChatVirtualizedViewport $View -FromBottom
        return
    }

    $v.Items = [Collections.Generic.List[hashtable]]::new()
    $v.StartIndex = 0
    $v.EndIndex = -1
    $v.TopSpacer.Height = 0
    $v.BottomSpacer.Height = 0

    if ($Turns) {
        foreach ($turn in $Turns) {
            [void]$v.Items.Add(@{
                Turn = $turn
                Height = Get-LocalModelChatEstimatedTurnHeight $turn
                Element = $null
                Measured = $false
            })
        }
    }
    Update-LocalModelChatVirtualizedViewport $View -FromBottom
}

function Add-LocalModelChatVirtualizedTurn($View, $Turn, [switch]$Pop) {
    if (-not $View.Virtualizer) { Initialize-LocalModelChatVirtualizer $View }
    $v = $View.Virtualizer
    $entry = @{
        Turn = $Turn
        Height = Get-LocalModelChatEstimatedTurnHeight $Turn
        Element = $null
        Measured = $false
    }
    [void]$v.Items.Add($entry)
    $reply = New-LocalModelChatChatMessageControl $View $Turn -Pop:$Pop
    $entry.Element = $reply.Root
    $idx = $v.Items.Count - 1
    if ($v.EndIndex -lt 0) {
        $v.StartIndex = $idx
        $v.EndIndex = $idx
    } else {
        $v.EndIndex = $idx
    }
    $insertAt = [Math]::Max(1, $View.Messages.Children.Count - 1)
    $View.Messages.Children.Insert($insertAt, $reply.Root)

    while (($v.EndIndex - $v.StartIndex + 1) -gt 28 -and $v.StartIndex -lt $v.EndIndex) {
        $evict = $v.Items[$v.StartIndex]
        if ($evict.Element) {
            if ($evict.Element.ActualHeight -gt 0) { $evict.Height = $evict.Element.ActualHeight + 16 }
            $View.Messages.Children.Remove($evict.Element)
            $evict.Element = $null
        }
        $v.TopSpacer.Height += $evict.Height
        $v.StartIndex++
    }
    return $reply
}

function Update-LocalModelChatVirtualizedViewport($View, [switch]$FromBottom) {
    $v = $View.Virtualizer
    if (-not $v -or $v.Updating -or $v.Items.Count -eq 0) { return }
    $v.Updating = $true
    try {
        $count = $v.Items.Count
        $viewportH = if ($View.Scroll.ViewportHeight -gt 0) { $View.Scroll.ViewportHeight } else { 600.0 }
        $buffer = 200.0
        $offset = $View.Scroll.VerticalOffset

        if (-not $FromBottom -and $v.LastOffset -ge 0 -and [Math]::Abs($offset - $v.LastOffset) -lt 100.0 -and $offset -gt 20.0 -and $offset -lt ($View.Scroll.ScrollableHeight - 20.0)) {
            return
        }
        $v.LastOffset = $offset

        if ($FromBottom) {
            $lastIdx = $count - 1
            $acc = 0.0
            $firstIdx = $lastIdx
            while ($firstIdx -gt 0 -and $acc -lt ($viewportH + $buffer)) {
                $acc += $v.Items[$firstIdx].Height
                $firstIdx--
            }
        } else {
            $topBound = [Math]::Max(0.0, $offset - $buffer)
            $bottomBound = $offset + $viewportH + $buffer
            $y = 0.0
            $firstIdx = 0
            while ($firstIdx -lt ($count - 1) -and ($y + $v.Items[$firstIdx].Height) -lt $topBound) {
                $y += $v.Items[$firstIdx].Height
                $firstIdx++
            }
            $lastIdx = $firstIdx
            $yEnd = $y
            while ($lastIdx -lt ($count - 1) -and $yEnd -lt $bottomBound) {
                $yEnd += $v.Items[$lastIdx].Height
                $lastIdx++
            }
        }

        if ($v.EndIndex -ge $v.StartIndex -and $firstIdx -eq $v.StartIndex -and $lastIdx -eq $v.EndIndex) {
            return
        }

        $width = if ($View.Scroll.ViewportWidth -gt 44) { $View.Scroll.ViewportWidth - 44 } else { 680.0 }
        $offsetDelta = 0.0
        $scrollTop = $View.Scroll.VerticalOffset

        for ($i = $v.StartIndex; $i -le $v.EndIndex; $i++) {
            if ($i -ge 0 -and $i -lt $count -and ($i -lt $firstIdx -or $i -gt $lastIdx)) {
                $it = $v.Items[$i]
                if ($it.Element) {
                    if ($it.Element.ActualHeight -gt 0) { $it.Height = $it.Element.ActualHeight + 16 }
                    $View.Messages.Children.Remove($it.Element)
                    [void]$v.CacheQueue.Enqueue($i)
                    while ($v.CacheQueue.Count -gt 40) {
                        $old = $v.CacheQueue.Dequeue()
                        if ($old -lt $firstIdx -or $old -gt $lastIdx) {
                            $v.Items[$old].Element = $null
                        }
                    }
                }
            }
        }

        $topHeight = 0.0
        for ($i = 0; $i -lt $firstIdx; $i++) { $topHeight += $v.Items[$i].Height }
        $bottomHeight = 0.0
        for ($i = $lastIdx + 1; $i -lt $count; $i++) { $bottomHeight += $v.Items[$i].Height }

        $v.TopSpacer.Height = $topHeight
        $v.BottomSpacer.Height = $bottomHeight

        $insertPos = 1
        for ($i = $firstIdx; $i -le $lastIdx; $i++) {
            $it = $v.Items[$i]
            $wasNew = $false
            if (-not $it.Element) {
                $reply = New-LocalModelChatChatMessageControl $View $it.Turn
                $it.Element = $reply.Root
                $wasNew = $true
            }
            if ($it.Element.Parent -ne $View.Messages) {
                $View.Messages.Children.Insert($insertPos, $it.Element)
            }
            if ($wasNew -and -not $FromBottom) {
                $it.Element.Measure([Windows.Size]::new($width, [double]::PositiveInfinity))
                $measured = $it.Element.DesiredSize.Height
                if ($measured -gt 0) {
                    $delta = $measured - $it.Height
                    $it.Height = $measured
                    $it.Measured = $true
                    if ($i -lt $v.StartIndex) { $offsetDelta += $delta }
                }
            }
            $insertPos++
        }

        $v.StartIndex = $firstIdx
        $v.EndIndex = $lastIdx

        if (-not $FromBottom -and [Math]::Abs($offsetDelta) -gt 1.0) {
            $View.Scroll.ScrollToVerticalOffset([Math]::Max(0.0, $scrollTop + $offsetDelta))
        }
    } finally {
        $v.Updating = $false
    }
}
