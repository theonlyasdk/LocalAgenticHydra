// Toggleable workspace explorer drawer with file-type icons, live FileSystemWatcher refresh, and context actions.
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class WorkspaceDrawerController : IDisposable
{
    private readonly ChatWindow _win;
    private readonly Border _panel;
    private readonly TextBlock _rootLabel;
    private readonly StackPanel _listPanel;
    private readonly Func<string> _getWorkspace;
    private readonly Func<HashSet<string>> _getTouched;
    private readonly Action<string> _onAttachFile;
    private FileSystemWatcher _watcher;
    private long _lastWatchTick;

    public WorkspaceDrawerController(
        ChatWindow win, Border panel, TextBlock rootLabel, StackPanel listPanel,
        Func<string> getWorkspace, Func<HashSet<string>> getTouched, Action<string> onAttachFile)
    {
        _win = win;
        _panel = panel;
        _rootLabel = rootLabel;
        _listPanel = listPanel;
        _getWorkspace = getWorkspace;
        _getTouched = getTouched;
        _onAttachFile = onAttachFile;
    }

    public bool IsOpen => _panel.Visibility == Visibility.Visible;

    public void SetVisible(bool visible)
    {
        _panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            Refresh();
            EnsureWatcher();
            Animations.Ease(_panel, UIElement.OpacityProperty, 0, 1, 160);
        }
        else StopWatcher();
    }

    public void Refresh()
    {
        var root = _getWorkspace();
        _rootLabel.Text = string.IsNullOrWhiteSpace(root) ? "(not set)" : root;
        _rootLabel.ToolTip = root;
        _listPanel.Children.Clear();

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            _listPanel.Children.Add(new TextBlock
            {
                Text = "Workspace folder is empty or missing.",
                Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                FontSize = 11.5,
                Margin = new Thickness(4, 12, 4, 0),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var files = SearchTools.EnumerateWorkspaceFiles(root, 200).ToList();
        var touched = _getTouched?.Invoke() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (files.Count == 0)
        {
            _listPanel.Children.Add(new TextBlock
            {
                Text = "No files in workspace yet.",
                Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                FontSize = 11.5,
                Margin = new Thickness(4, 12, 4, 0)
            });
            return;
        }

        var iconStyle = _win.FindResource("ChatIconButton") as Style;
        foreach (var rel in files)
        {
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            var size = 0L;
            try { size = new FileInfo(full).Length; } catch { }
            var isTouched = touched.Contains(rel) || touched.Contains(Path.GetFileName(rel));
            var (iconName, iconColor) = FileIcon(rel);

            var row = new DockPanel { LastChildFill = true };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var attachBtn = new Button
            {
                Style = iconStyle,
                Width = 22, Height = 22,
                Content = Icons.Create("message-square-plus", 11, "#9FB2C9"),
                ToolTip = "Attach to message"
            };
            attachBtn.Click += (_, e) => { e.Handled = true; _onAttachFile?.Invoke(full); };
            var revealBtn = new Button
            {
                Style = iconStyle,
                Width = 22, Height = 22,
                Content = Icons.Create("folder-open", 11, "#9FB2C9"),
                ToolTip = "Reveal in Explorer"
            };
            revealBtn.Click += (_, e) =>
            {
                e.Handled = true;
                try { Process.Start("explorer.exe", $"/select,\"{full}\""); } catch { }
            };
            actions.Children.Add(attachBtn);
            actions.Children.Add(revealBtn);
            row.Children.Add(actions);
            DockPanel.SetDock(actions, Dock.Right);

            var fileIcon = Icons.Create(iconName, 13, iconColor);
            fileIcon.Margin = new Thickness(0, 0, 7, 0);
            fileIcon.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(fileIcon);
            DockPanel.SetDock(fileIcon, Dock.Left);

            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
            if (isTouched)
            {
                nameRow.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 5, Height = 5, Fill = MarkdownParser.GetBrush("#9BE7B5"),
                    Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center
                });
            }
            nameRow.Children.Add(new TextBlock
            {
                Text = rel,
                FontSize = 11.5,
                Foreground = MarkdownParser.GetBrush(isTouched ? "#ECF2FA" : "#C4D1E0"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = rel
            });
            txt.Children.Add(nameRow);
            txt.Children.Add(new TextBlock
            {
                Text = FormatSize(size),
                FontSize = 10,
                Foreground = MarkdownParser.GetBrush("#788DA6")
            });
            row.Children.Add(txt);

            var card = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 4, 4, 4),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                Child = row
            };
            card.MouseEnter += (_, _) => card.Background = MarkdownParser.GetBrush("#263446");
            card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;
            card.MouseLeftButtonUp += (_, _) => FilePreviewWindow.Open(_win, full, rel);

            Menus.Attach(card,
            [
                new() { Label = "Open preview", Enable = _ => File.Exists(full), Run = _ => FilePreviewWindow.Open(_win, full, rel) },
                new() { Label = "Attach to message", Enable = _ => File.Exists(full), Run = _ => _onAttachFile?.Invoke(full) },
                new() { Label = "Copy relative path", Enable = _ => true, Run = _ => Clipboard.SetText(rel) },
                new() { Label = "Reveal in Explorer", Enable = _ => File.Exists(full), Run = _ => Process.Start("explorer.exe", $"/select,\"{full}\"") },
                new() { Label = "Rename file", Enable = _ => File.Exists(full), Run = _ => RenameFile(root, full, rel) },
                new() { Label = "Delete file", Enable = _ => File.Exists(full), Run = _ => DeleteFile(full, rel) }
            ]);
            _listPanel.Children.Add(card);
        }
    }

    private void RenameFile(string root, string full, string rel)
    {
        var res = AppDialog.Show(_win, "Rename file", $"Rename '{rel}' to:", "Rename", "Cancel", inputLabel: "New name", value: rel);
        if (!res.Accepted || string.IsNullOrWhiteSpace(res.Text)) return;
        try
        {
            var dest = WorkspaceGuard.ResolvePath(root, res.Text.Trim(), true, false);
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Move(full, dest);
            Refresh();
        }
        catch (Exception ex) { AppDialog.Show(_win, "Rename failed", ex.Message, kind: DialogKind.Error); }
    }

    private void DeleteFile(string full, string rel)
    {
        var res = AppDialog.Show(_win, "Delete file?", $"Delete '{rel}' permanently?", "Delete", "Cancel", DialogKind.Danger);
        if (!res.Accepted) return;
        try { File.Delete(full); Refresh(); }
        catch (Exception ex) { AppDialog.Show(_win, "Delete failed", ex.Message, kind: DialogKind.Error); }
    }

    private void EnsureWatcher()
    {
        StopWatcher();
        var root = _getWorkspace();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            void OnAny(object _, FileSystemEventArgs __)
            {
                var now = Environment.TickCount64;
                if (now - _lastWatchTick < 400) return;
                _lastWatchTick = now;
                _win.Dispatcher.BeginInvoke(() => { if (IsOpen) Refresh(); });
            }
            _watcher.Created += OnAny;
            _watcher.Deleted += OnAny;
            _watcher.Renamed += (_, __) => OnAny(null, null);
        }
        catch { }
    }

    private void StopWatcher() { _watcher?.Dispose(); _watcher = null; }

    public void Dispose() => StopWatcher();

    private static (string Icon, string Color) FileIcon(string rel) =>
        Path.GetExtension(rel).ToLowerInvariant() switch
        {
            ".html" or ".htm" => ("globe", "#F3A37A"),
            ".css" or ".scss" => ("code", "#77B9FE"),
            ".js" or ".mjs" or ".ts" or ".jsx" or ".tsx" => ("file-code", "#F3D37A"),
            ".cs" or ".py" or ".go" or ".rs" or ".json" or ".xml" or ".xaml" => ("file-code", "#9BE7B5"),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".webp" => ("image", "#B38CFF"),
            _ => ("file-text", "#8EA0B5")
        };

    private static string FormatSize(long bytes) =>
        bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" :
        bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" :
        $"{bytes} B";
}
