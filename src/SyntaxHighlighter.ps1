$script:syntaxHighlighterSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'SyntaxHighlighter.cs'))

function Initialize-LocalModelChatSyntaxHighlighter {
    if ('LocalModelChatSyntaxHighlighter' -as [type]) { return $true }
    try {
        $refs = @(
            'System.Core.dll'
            [Windows.Documents.InlineCollection].Assembly.Location
            [Windows.Media.SolidColorBrush].Assembly.Location
            [Windows.DependencyObject].Assembly.Location
            [System.Xaml.XamlReader].Assembly.Location
        ) | Select-Object -Unique
        Add-Type -TypeDefinition $script:syntaxHighlighterSource -ReferencedAssemblies $refs -ErrorAction Stop
        return $true
    } catch {
        return $false
    }
}

function Add-LocalModelChatHighlightedCode($Inlines, [string]$Code, [string]$Language) {
    if ([string]::IsNullOrEmpty($Code)) { return }
    if (Initialize-LocalModelChatSyntaxHighlighter) {
        [LocalModelChatSyntaxHighlighter]::AddHighlightedRuns($Inlines, $Code, $Language)
    } else {
        [void]$Inlines.Add([Windows.Documents.Run]::new($Code))
    }
}
