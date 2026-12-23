// Handles / slash-command autocomplete inside the chat composer box.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed record SlashCommand(string Name, string Desc, string Icon, Action Run);

public sealed class SlashCommandController
{
    private readonly TextBox _draft;
    private readonly Popup _popup;
    private readonly ListBox _list;
    private readonly List<SlashCommand> _commands;

    public SlashCommandController(TextBox draft, Popup popup, ListBox list, List<SlashCommand> commands)
    {
        _draft = draft;
        _popup = popup;
        _list = list;
        _commands = commands ?? [];
        _list.MouseLeftButtonUp += (_, e) =>
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && dep != _list)
            {
                if (dep is ListBoxItem) { Accept(); return; }
                dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
            }
        };
    }

    public void Update()
    {
        var text = _draft.Text ?? "";
        if (!text.StartsWith('/') || text.Contains(' ') || text.Contains('\n'))
        {
            _popup.IsOpen = false;
            return;
        }
        var q = text[1..];
        var hits = _commands.Where(c => c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 0) { _popup.IsOpen = false; return; }

        _list.Items.Clear();
        foreach (var h in hits)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(Icons.Create(h.Icon, 12.5, "#77B9FE"));
            row.Children.Add(new TextBlock { Text = "/" + h.Name, FontWeight = FontWeights.SemiBold, FontSize = 12, Foreground = MarkdownParser.GetBrush("#ECF2FA"), Margin = new Thickness(8, 0, 8, 0), Width = 92 });
            row.Children.Add(new TextBlock { Text = h.Desc, FontSize = 11.5, Foreground = MarkdownParser.GetBrush("#8EA0B5") });
            _list.Items.Add(new ListBoxItem { Tag = h, Content = row, Padding = new Thickness(6, 4, 6, 4) });
        }
        _list.SelectedIndex = 0;
        _popup.IsOpen = true;
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (!_popup.IsOpen) return false;
        if (e.Key == Key.Escape) { _popup.IsOpen = false; e.Handled = true; return true; }
        if (e.Key == Key.Down && _list.Items.Count > 0)
        {
            _list.SelectedIndex = Math.Min(_list.Items.Count - 1, _list.SelectedIndex + 1);
            _list.ScrollIntoView(_list.SelectedItem);
            e.Handled = true;
            return true;
        }
        if (e.Key == Key.Up && _list.Items.Count > 0)
        {
            _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1);
            _list.ScrollIntoView(_list.SelectedItem);
            e.Handled = true;
            return true;
        }
        if (e.Key is Key.Enter or Key.Tab) { Accept(); e.Handled = true; return true; }
        return false;
    }

    public void Hide() => _popup.IsOpen = false;

    private void Accept()
    {
        if (_list.SelectedItem is not ListBoxItem { Tag: SlashCommand cmd }) { _popup.IsOpen = false; return; }
        _popup.IsOpen = false;
        _draft.Clear();
        cmd.Run?.Invoke();
    }
}
