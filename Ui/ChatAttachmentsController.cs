// Manages attached context files (drag-drop / picker) and @file mention autocomplete chips.
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed record AttachedFile(string Name, string FullPath, string Content, long EstTokens);

public sealed class ChatAttachmentsController
{
    private readonly ChatWindow _win;
    private readonly WrapPanel _chipPanel;
    private readonly Popup _mentionPopup;
    private readonly ListBox _mentionList;
    private readonly Func<string> _getWorkspace;
    private readonly List<AttachedFile> _files = new();
    private int _mentionStart = -1;
    private List<string> _cachedFiles = [];
    private long _cacheTick;

    public IReadOnlyList<AttachedFile> Files => _files;

    public ChatAttachmentsController(ChatWindow win, WrapPanel chipPanel, Popup mentionPopup, ListBox mentionList, Func<string> getWorkspace)
    {
        _win = win;
        _chipPanel = chipPanel;
        _mentionPopup = mentionPopup;
        _mentionList = mentionList;
        _getWorkspace = getWorkspace;

        _mentionList.MouseLeftButtonUp += (_, _) => AcceptMention();
        _mentionList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Tab) { AcceptMention(); e.Handled = true; }
            else if (e.Key == Key.Escape) { HideMentions(); e.Handled = true; _win.ChatDraft.Focus(); }
        };
    }

    public void AttachPaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw)) continue;
            var full = Path.GetFullPath(raw);
            if (_files.Any(f => string.Equals(f.FullPath, full, StringComparison.OrdinalIgnoreCase))) continue;
            var fi = new FileInfo(full);
            if (fi.Length > WorkspaceGuard.MaxReadBytes)
            {
                _win.ChatFeedback.Text = $"Skipped {fi.Name} (exceeds {WorkspaceGuard.MaxReadBytes / 1024} KiB).";
                continue;
            }
            string text;
            try { text = File.ReadAllText(full, Encoding.UTF8); }
            catch (Exception ex) { _win.ChatFeedback.Text = $"Could not read {fi.Name}: {ex.Message}"; continue; }
            if (text.Contains('\0'))
            {
                _win.ChatFeedback.Text = $"Skipped binary file {fi.Name}.";
                continue;
            }
            var est = Math.Max(1, Encoding.UTF8.GetByteCount(text) / 4L);
            _files.Add(new AttachedFile(fi.Name, full, text, est));
            added++;
        }
        if (added > 0)
        {
            RenderChips();
            _win.ChatFeedback.Text = added == 1 ? "Attached 1 file." : $"Attached {added} files.";
        }
    }

    public void BrowseAndAttach()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Attach text or code file",
            Multiselect = true,
            InitialDirectory = Directory.Exists(_getWorkspace()) ? _getWorkspace() : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Filter = "All files (*.*)|*.*|Code & web (*.html;*.css;*.js;*.ts;*.cs;*.py;*.json;*.md;*.txt)|*.html;*.css;*.js;*.ts;*.cs;*.py;*.json;*.md;*.txt"
        };
        if (dlg.ShowDialog(_win) == true) AttachPaths(dlg.FileNames);
    }

    public (string HiddenContext, string DisplayNote) ConsumeAttachments()
    {
        if (_files.Count == 0) return ("", "");
        var sb = new StringBuilder();
        var names = new List<string>();
        foreach (var f in _files)
        {
            names.Add(f.Name);
            sb.AppendLine($"<attached_file name=\"{f.Name}\">");
            sb.AppendLine(f.Content);
            sb.AppendLine("</attached_file>");
        }
        _files.Clear();
        RenderChips();
        return (sb.ToString().TrimEnd(), $"[{string.Join(", ", names)}]");
    }

    public void Clear()
    {
        _files.Clear();
        RenderChips();
        HideMentions();
    }

    public void UpdateMentions()
    {
        var tb = _win.ChatDraft;
        var caret = tb.CaretIndex;
        var text = tb.Text ?? "";
        if (caret <= 0 || caret > text.Length) { HideMentions(); return; }

        var at = text.LastIndexOf('@', caret - 1);
        if (at < 0 || (at > 0 && !char.IsWhiteSpace(text[at - 1]))) { HideMentions(); return; }
        var token = text[(at + 1)..caret];
        if (token.Any(char.IsWhiteSpace)) { HideMentions(); return; }

        var now = Environment.TickCount64;
        if (_cachedFiles.Count == 0 || now - _cacheTick > 4000)
        {
            _cacheTick = now;
            _cachedFiles = SearchTools.EnumerateWorkspaceFiles(_getWorkspace(), 300).ToList();
        }
        var matches = string.IsNullOrEmpty(token)
            ? _cachedFiles.Take(12).ToList()
            : _cachedFiles.Where(f => f.Contains(token, StringComparison.OrdinalIgnoreCase)).Take(12).ToList();
        if (matches.Count == 0) { HideMentions(); return; }

        _mentionStart = at;
        _mentionList.ItemsSource = matches;
        _mentionList.SelectedIndex = 0;
        _mentionPopup.IsOpen = true;
    }

    public bool HandleMentionKey(KeyEventArgs e)
    {
        if (!_mentionPopup.IsOpen) return false;
        if (e.Key == Key.Escape) { HideMentions(); e.Handled = true; return true; }
        if (e.Key == Key.Down)
        {
            _mentionList.SelectedIndex = Math.Min(_mentionList.Items.Count - 1, _mentionList.SelectedIndex + 1);
            e.Handled = true;
            return true;
        }
        if (e.Key == Key.Up)
        {
            _mentionList.SelectedIndex = Math.Max(0, _mentionList.SelectedIndex - 1);
            e.Handled = true;
            return true;
        }
        if (e.Key is Key.Enter or Key.Tab)
        {
            AcceptMention();
            e.Handled = true;
            return true;
        }
        return false;
    }

    public void HideMentions()
    {
        _mentionPopup.IsOpen = false;
        _mentionStart = -1;
    }

    private void AcceptMention()
    {
        if (_mentionStart < 0 || _mentionList.SelectedItem is not string chosen) { HideMentions(); return; }
        var tb = _win.ChatDraft;
        var caret = tb.CaretIndex;
        var before = tb.Text[.._mentionStart];
        var after = caret <= tb.Text.Length ? tb.Text[caret..] : "";
        var insert = $"@{chosen} ";
        tb.Text = before + insert + after;
        tb.CaretIndex = before.Length + insert.Length;
        HideMentions();
        tb.Focus();
    }

    private void RenderChips()
    {
        _chipPanel.Children.Clear();
        _chipPanel.Visibility = _files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < _files.Count; i++)
        {
            var idx = i;
            var f = _files[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(Icons.Create("file-text", 12, "#9BE7B5"));
            row.Children.Add(new TextBlock
            {
                Text = f.Name,
                FontSize = 11.5,
                Foreground = MarkdownParser.GetBrush("#ECF2FA"),
                Margin = new Thickness(5, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = $"~{f.EstTokens:N0} tok",
                FontSize = 10.5,
                Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            var rm = new Button
            {
                Style = _win.FindResource("ChatIconButton") as Style,
                Width = 18,
                Height = 18,
                Content = Icons.Create("x", 10, "#9EB0C4"),
                ToolTip = "Remove attachment"
            };
            rm.Click += (_, _) =>
            {
                if (idx >= 0 && idx < _files.Count)
                {
                    _files.RemoveAt(idx);
                    RenderChips();
                }
            };
            row.Children.Add(rm);
            _chipPanel.Children.Add(new Border
            {
                Background = MarkdownParser.GetBrush("#1E2A38"),
                BorderBrush = MarkdownParser.GetBrush("#354A63"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(8, 3, 4, 3),
                Margin = new Thickness(0, 0, 6, 4),
                Child = row
            });
        }
    }
}
