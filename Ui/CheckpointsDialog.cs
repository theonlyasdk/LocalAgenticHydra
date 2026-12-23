// Session checkpoint browser dialog allowing side-by-side diff preview and safe revert of edits.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public static class CheckpointsDialog
{
    public static void Show(Window owner, string workspaceRoot)
    {
        var win = new Window
        {
            Owner = owner,
            Title = "Session Checkpoints",
            Width = 640,
            Height = 480,
            MinWidth = 440,
            MinHeight = 320,
            Background = MarkdownParser.GetBrush("#141920"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontFamily = new FontFamily("Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var root = new DockPanel { Margin = new Thickness(16) };
        var hdr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        hdr.Children.Add(Icons.Badge("history", "#F3C37A", "#322716", 30, 15, 7));
        hdr.Children.Add(new TextBlock { Text = "Session Checkpoints", FontSize = 14.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        root.Children.Add(hdr);
        DockPanel.SetDock(hdr, Dock.Top);

        var list = new StackPanel();
        var miniStyle = owner?.TryFindResource("MiniActionButton") as Style;
        var cps = FileCheckpointStore.GetAll();
        if (cps.Count == 0)
        {
            list.Children.Add(new TextBlock { Text = "No file checkpoints recorded in this session yet.", Foreground = MarkdownParser.GetBrush("#8EA0B5"), FontSize = 12.5, Margin = new Thickness(0, 12, 0, 0) });
        }
        else
        {
            foreach (var cp in cps)
            {
                var item = cp;
                var row = new DockPanel { LastChildFill = true };
                var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var diffBtn = new Button { Style = miniStyle, Content = Icons.ButtonLabel("diff", "Diff", "#B38CFF", 11, 4), Margin = new Thickness(0, 0, 5, 0) };
                diffBtn.Click += (_, _) => DiffViewerWindow.Open(win, item.Id, item.RelPath, workspaceRoot);
                var revBtn = new Button { Style = miniStyle, Content = Icons.ButtonLabel("undo-2", "Revert", "#F3C37A", 11, 4) };
                revBtn.Click += (_, _) =>
                {
                    var (ok, msg) = FileCheckpointStore.Revert(item.Id);
                    MarkdownParser.ToolNoticeHandler?.Invoke(ok ? "ok" : "err", msg);
                };
                btns.Children.Add(diffBtn);
                btns.Children.Add(revBtn);
                row.Children.Add(btns);
                DockPanel.SetDock(btns, Dock.Right);

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = item.RelPath, FontFamily = new FontFamily("Consolas"), FontSize = 12, Foreground = MarkdownParser.GetBrush("#ECF2FA"), TextTrimming = TextTrimming.CharacterEllipsis });
                info.Children.Add(new TextBlock { Text = $"{(item.Existed ? "Modified" : "Created")} · {item.CreatedAt.ToLocalTime():h:mm:ss tt}", FontSize = 10.5, Foreground = MarkdownParser.GetBrush("#7F95AE") });
                row.Children.Add(info);

                list.Children.Add(new Border
                {
                    Background = MarkdownParser.GetBrush("#1B2430"),
                    BorderBrush = MarkdownParser.GetBrush("#2D3D50"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 6),
                    Child = row
                });
            }
        }

        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.Content = root;
        win.ShowDialog();
    }
}
