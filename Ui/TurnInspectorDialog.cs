// Read-only modal dialog inspecting raw turn JSON, tokens, model, and tool stats.
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Dialogs;

public static class TurnInspectorDialog
{
    private static readonly JsonSerializerOptions PrettyOpts = new() { WriteIndented = true };

    public static void Show(Window owner, ChatTurn turn)
    {
        if (turn == null) return;
        var win = new Window
        {
            Owner = owner,
            Title = "Inspect turn",
            Width = 700,
            Height = 560,
            MinWidth = 440,
            MinHeight = 340,
            Background = MarkdownParser.GetBrush("#141920"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontFamily = new FontFamily("Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var root = new DockPanel { Margin = new Thickness(16) };
        var hdr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        hdr.Children.Add(Icons.Badge("code", "#77B9FE", "#1A2E44", 30, 14, 7));
        var meta = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock { Text = $"Turn Inspector — {turn.Role}", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = MarkdownParser.GetBrush("#ECF2FA") });
        meta.Children.Add(new TextBlock
        {
            Text = $"Model: {turn.ModelName ?? "—"}  ·  Elapsed: {turn.ElapsedSeconds:0.0}s  ·  Speed: {turn.TokensPerSecond:0.0} tok/s  ·  Tokens: {turn.Usage?.Total?.ToString("N0") ?? "—"}",
            Foreground = MarkdownParser.GetBrush("#9EB0C4"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        });
        hdr.Children.Add(meta);
        root.Children.Add(hdr);
        DockPanel.SetDock(hdr, Dock.Top);

        var json = JsonSerializer.Serialize(turn, PrettyOpts);
        var btnStyle = owner?.TryFindResource("CompactButton") as Style;
        var btnBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var copyBtn = new Button
        {
            Style = btnStyle,
            Content = Icons.ButtonLabel("copy", "Copy JSON", "#DCE7F5", 12, 6),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Background = MarkdownParser.GetBrush("#263446"),
            BorderBrush = MarkdownParser.GetBrush("#3A4F68"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA")
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(json);
                copyBtn.Content = Icons.ButtonLabel("check", "Copied", "#9BE7B5", 12, 6);
            }
            catch { }
        };
        var closeBtn = new Button
        {
            Style = btnStyle,
            Content = Icons.ButtonLabel("x", "Close", "#ECF2FA", 12, 6),
            Padding = new Thickness(12, 6, 12, 6),
            Background = MarkdownParser.GetBrush("#315174"),
            BorderBrush = MarkdownParser.GetBrush("#496F99"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            IsCancel = true
        };
        closeBtn.Click += (_, _) => win.Close();
        btnBar.Children.Add(copyBtn);
        btnBar.Children.Add(closeBtn);
        root.Children.Add(btnBar);
        DockPanel.SetDock(btnBar, Dock.Bottom);

        var tb = new TextBlock
        {
            FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
            Padding = new Thickness(10, 8, 10, 8)
        };
        SyntaxHighlighter.AddHighlightedRuns(tb.Inlines, json, "json");
        var scroll = new ScrollViewer
        {
            Content = tb,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        root.Children.Add(new Border
        {
            Background = MarkdownParser.GetBrush("#0E141B"),
            BorderBrush = MarkdownParser.GetBrush("#2A3747"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Child = scroll
        });
        win.Content = root;
        win.ShowDialog();
    }
}
