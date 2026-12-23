// Side-by-side colored diff viewer comparing a checkpoint snapshot against the current file on disk.
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public static class DiffViewerWindow
{
    public static void Open(Window owner, string checkpointId, string relPath, string workspaceRoot)
    {
        if (!FileCheckpointStore.TryGet(checkpointId, out var cp))
        {
            var notice = MarkdownParser.ToolNoticeHandler;
            notice?.Invoke("err", "Checkpoint not found or expired.");
            return;
        }
        var oldText = cp.Existed && !string.IsNullOrEmpty(cp.BackupFile) && File.Exists(cp.BackupFile)
            ? File.ReadAllText(cp.BackupFile, Encoding.UTF8)
            : "";
        var curPath = File.Exists(cp.FullPath)
            ? cp.FullPath
            : Path.Combine(workspaceRoot ?? "", (relPath ?? "").Replace('/', Path.DirectorySeparatorChar));
        var newText = File.Exists(curPath) ? File.ReadAllText(curPath, Encoding.UTF8) : "";
        OpenTexts(owner, $"Diff — {cp.RelPath}", "Before (checkpoint)", oldText, "After (current)", newText, () =>
        {
            var (ok, msg) = FileCheckpointStore.Revert(cp.Id, force: true);
            MarkdownParser.ToolNoticeHandler?.Invoke(ok ? "ok" : "err", msg);
        });
    }

    public static void OpenTexts(Window owner, string title, string leftLabel, string leftText, string rightLabel, string rightText, Action onRevert = null)
    {
        var win = new Window
        {
            Owner = owner,
            Title = title,
            Width = 980,
            Height = 640,
            MinWidth = 560,
            MinHeight = 380,
            Background = MarkdownParser.GetBrush("#141920"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontFamily = new FontFamily("Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var root = new DockPanel();
        var topBar = new Border
        {
            Background = MarkdownParser.GetBrush("#1B2430"),
            BorderBrush = MarkdownParser.GetBrush("#304054"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 9, 14, 9)
        };
        var barDock = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnStyle = owner?.TryFindResource("CompactButton") as Style;

        if (onRevert != null)
        {
            var rev = new Button
            {
                Style = btnStyle,
                Content = Icons.ButtonLabel("undo-2", "Revert file", "#F3C37A", 12, 5),
                Background = MarkdownParser.GetBrush("#332919"),
                BorderBrush = MarkdownParser.GetBrush("#6B542E"),
                Foreground = MarkdownParser.GetBrush("#F3C37A"),
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(10, 4, 10, 4)
            };
            rev.Click += (_, _) => { onRevert(); win.Close(); };
            btns.Children.Add(rev);
        }
        var closeBtn = new Button
        {
            Style = btnStyle,
            Content = Icons.ButtonLabel("x", "Close", "#DCE7F5", 12, 5),
            Padding = new Thickness(10, 4, 10, 4),
            IsCancel = true
        };
        closeBtn.Click += (_, _) => win.Close();
        btns.Children.Add(closeBtn);
        barDock.Children.Add(btns);
        DockPanel.SetDock(btns, Dock.Right);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(Icons.Badge("diff", "#B38CFF", "#25233D", 28, 14, 7));
        titleStack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        barDock.Children.Add(titleStack);
        topBar.Child = barDock;
        root.Children.Add(topBar);
        DockPanel.SetDock(topBar, Dock.Top);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        var leftLines = (leftText ?? "").Replace("\r\n", "\n").Split('\n');
        var rightLines = (rightText ?? "").Replace("\r\n", "\n").Split('\n');
        var leftPanel = BuildPane(leftLabel, "#F59A9A", "#361D22", leftLines, rightLines, isLeft: true);
        var rightPanel = BuildPane(rightLabel, "#9BE7B5", "#162E24", leftLines, rightLines, isLeft: false);

        Grid.SetColumn(leftPanel, 0);
        grid.Children.Add(leftPanel);
        var divider = new Border { Background = MarkdownParser.GetBrush("#304054") };
        Grid.SetColumn(divider, 1);
        grid.Children.Add(divider);
        Grid.SetColumn(rightPanel, 2);
        grid.Children.Add(rightPanel);

        root.Children.Add(grid);
        win.Content = root;
        win.Show();
    }

    private static UIElement BuildPane(string header, string accent, string hiBg, string[] left, string[] right, bool isLeft)
    {
        var dock = new DockPanel();
        var hdr = new Border
        {
            Background = MarkdownParser.GetBrush("#161E28"),
            BorderBrush = MarkdownParser.GetBrush("#263446"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 5, 10, 5),
            Child = new TextBlock { Text = header, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = MarkdownParser.GetBrush(accent) }
        };
        dock.Children.Add(hdr);
        DockPanel.SetDock(hdr, Dock.Top);

        var lines = isLeft ? left : right;
        var other = isLeft ? right : left;
        var sp = new StackPanel();
        var mono = new FontFamily("Consolas, Cascadia Mono, Courier New");
        for (var i = 0; i < lines.Length; i++)
        {
            var same = i < other.Length && string.Equals(lines[i], other[i], StringComparison.Ordinal);
            var row = new DockPanel
            {
                Background = same ? Brushes.Transparent : MarkdownParser.GetBrush(hiBg),
                LastChildFill = true
            };
            var num = new TextBlock
            {
                Text = (i + 1).ToString().PadLeft(4),
                FontFamily = mono,
                FontSize = 11,
                Foreground = MarkdownParser.GetBrush("#667C96"),
                Width = 42,
                Margin = new Thickness(0, 0, 8, 0),
                TextAlignment = TextAlignment.Right
            };
            row.Children.Add(num);
            DockPanel.SetDock(num, Dock.Left);
            row.Children.Add(new TextBlock
            {
                Text = lines[i],
                FontFamily = mono,
                FontSize = 11.5,
                Foreground = MarkdownParser.GetBrush(same ? "#C4D1E0" : accent),
                TextWrapping = TextWrapping.NoWrap
            });
            sp.Children.Add(row);
        }
        var scroll = new ScrollViewer
        {
            Content = sp,
            Background = MarkdownParser.GetBrush("#0E141B"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        dock.Children.Add(scroll);
        return dock;
    }
}
