// Displays the keyboard shortcut cheat-sheet overlay triggered by Ctrl+/.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public static class ShortcutController
{
    private static readonly (string Keys, string Desc, string Icon)[] Shortcuts =
    [
        ("Ctrl+N", "New conversation", "message-square-plus"),
        ("Ctrl+K", "Open command palette", "command"),
        ("Ctrl+F", "Find in current conversation", "search"),
        ("Ctrl+E", "Toggle workspace explorer drawer", "folder-open"),
        ("Ctrl+Shift+C", "Copy last assistant reply (clean text)", "copy"),
        ("Alt+Up / Alt+Down", "Jump to previous / next message", "chevron-up"),
        ("Up (empty draft)", "Recall previous sent prompt", "history"),
        ("@filename", "Autocomplete workspace file mention", "file-text"),
        ("/command", "Slash commands in message box", "terminal"),
        ("Ctrl+/", "Show keyboard shortcuts", "keyboard"),
        ("Esc", "Close active popup/bar or stop generation", "x")
    ];

    public static void ShowCheatSheet(Window owner)
    {
        var win = new Window
        {
            Owner = owner,
            Title = "Keyboard shortcuts",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Background = MarkdownParser.GetBrush("#1B2430"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontFamily = new FontFamily("Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var sp = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        var hdr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        hdr.Children.Add(Icons.Badge("keyboard", "#77B9FE", "#1A2E44", 28, 14, 7));
        hdr.Children.Add(new TextBlock
        {
            Text = "Keyboard shortcuts",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        });
        sp.Children.Add(hdr);

        foreach (var (k, d, icon) in Shortcuts)
        {
            var dock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var keyBadge = new Border
            {
                Background = MarkdownParser.GetBrush("#141B23"),
                BorderBrush = MarkdownParser.GetBrush("#2E3D4F"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3, 8, 3),
                Child = new TextBlock { Text = k, FontFamily = new FontFamily("Consolas"), FontSize = 11, Foreground = MarkdownParser.GetBrush("#9ACDFF") }
            };
            dock.Children.Add(keyBadge);
            DockPanel.SetDock(keyBadge, Dock.Right);

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(Icons.Create(icon, 12.5, "#7F95AE"));
            left.Children.Add(new TextBlock
            {
                Text = d,
                FontSize = 12.5,
                Foreground = MarkdownParser.GetBrush("#D0DCEA"),
                Margin = new Thickness(9, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            dock.Children.Add(left);
            sp.Children.Add(dock);
        }

        var close = new Button
        {
            Style = owner?.TryFindResource("CompactButton") as Style,
            Content = Icons.ButtonLabel("x", "Close", "#DCE7F5", 12, 5),
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 10, 0, 0),
            Background = MarkdownParser.GetBrush("#315174"),
            BorderBrush = MarkdownParser.GetBrush("#496F99"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA")
        };
        close.Click += (_, _) => win.Close();
        sp.Children.Add(close);
        win.Content = sp;
        win.ShowDialog();
    }
}
