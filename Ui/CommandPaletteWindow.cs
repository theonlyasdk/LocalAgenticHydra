// Keyboard-first fuzzy command palette (Ctrl+K) with category icons, search count, and hints.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed record PaletteAction(string Category, string Title, string Hint, Action Run, string Icon = null);

public sealed class CommandPaletteWindow : Window
{
    private readonly List<PaletteAction> _all;
    private readonly TextBox _search;
    private readonly TextBlock _countLabel;
    private readonly ListBox _list;

    public CommandPaletteWindow(Window owner, List<PaletteAction> actions)
    {
        _all = actions ?? [];
        Owner = owner;
        Title = "Command Palette";
        Width = 540;
        Height = 420;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _search = new TextBox
        {
            Height = 40,
            FontSize = 13.5,
            Padding = new Thickness(4, 0, 8, 0),
            Background = Brushes.Transparent,
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            CaretBrush = MarkdownParser.GetBrush("#77B9FE"),
            BorderThickness = new Thickness(0),
            Tag = "Type a command, mode, or chat name..."
        };
        _countLabel = new TextBlock
        {
            FontSize = 11,
            Foreground = MarkdownParser.GetBrush("#7F95AE"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 12, 0)
        };

        var searchBar = new Border
        {
            Background = MarkdownParser.GetBrush("#141B23"),
            BorderBrush = MarkdownParser.GetBrush("#2E4054"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel
            {
                LastChildFill = true,
                Children =
                {
                    _countLabel,
                    Icons.Create("search", 15, "#7F95AE"),
                    _search
                }
            }
        };
        var sd = (DockPanel)searchBar.Child;
        DockPanel.SetDock(sd.Children[0], Dock.Right);
        var sIcon = (FrameworkElement)sd.Children[1];
        sIcon.Margin = new Thickness(12, 0, 6, 0);
        DockPanel.SetDock(sIcon, Dock.Left);

        _list = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            Padding = new Thickness(6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        _list.ItemContainerStyle = BuildContainerStyle();
        _list.MouseLeftButtonUp += (_, _) => ExecuteSelected();

        var footer = new Border
        {
            Background = MarkdownParser.GetBrush("#141B23"),
            BorderBrush = MarkdownParser.GetBrush("#243140"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 6, 12, 6),
            Child = new TextBlock
            {
                Text = "↑↓ Navigate   Enter Run   Esc Close",
                FontSize = 10.5,
                Foreground = MarkdownParser.GetBrush("#6F859E")
            }
        };

        var dock = new DockPanel();
        dock.Children.Add(searchBar);
        DockPanel.SetDock(searchBar, Dock.Top);
        dock.Children.Add(footer);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(_list);

        Content = new Border
        {
            Background = MarkdownParser.GetBrush("#1B2430"),
            BorderBrush = MarkdownParser.GetBrush("#40576F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Child = dock
        };

        _search.TextChanged += (_, _) => Filter();
        _search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key == Key.Down) { _list.SelectedIndex = Math.Min(_list.Items.Count - 1, _list.SelectedIndex + 1); _list.ScrollIntoView(_list.SelectedItem); e.Handled = true; }
            else if (e.Key == Key.Up) { _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1); _list.ScrollIntoView(_list.SelectedItem); e.Handled = true; }
            else if (e.Key == Key.Enter) { ExecuteSelected(); e.Handled = true; }
        };
        Deactivated += (_, _) => { try { Close(); } catch { } };
        Loaded += (_, _) => { Filter(); _search.Focus(); };
    }

    private void Filter()
    {
        var q = _search.Text.Trim();
        var items = string.IsNullOrEmpty(q)
            ? _all
            : _all.Where(a => FuzzyMatch(a.Title, q) ||
                              a.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                              (a.Hint?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        _list.Items.Clear();
        foreach (var act in items) _list.Items.Add(BuildRow(act));
        _countLabel.Text = $"{items.Count} item{(items.Count == 1 ? "" : "s")}";
        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
    }

    private static bool FuzzyMatch(string text, string query)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        var qi = 0;
        for (var i = 0; i < text.Length && qi < query.Length; i++)
            if (char.ToLowerInvariant(text[i]) == char.ToLowerInvariant(query[qi])) qi++;
        return qi == query.Length;
    }

    private void ExecuteSelected()
    {
        if (_list.SelectedItem is not ListBoxItem { Tag: PaletteAction act }) return;
        Close();
        act.Run?.Invoke();
    }

    private static ListBoxItem BuildRow(PaletteAction act)
    {
        var (icon, accent) = !string.IsNullOrEmpty(act.Icon) ? (act.Icon, "#9ACDFF") : act.Category switch
        {
            "Mode" => ("shield", "#F3C37A"),
            "Chat" => ("message-square", "#9BE7B5"),
            "Model" => ("bot", "#B38CFF"),
            "File" => ("file-code", "#77B9FE"),
            _ => ("zap", "#77B9FE")
        };

        var dock = new DockPanel { LastChildFill = true };
        if (!string.IsNullOrEmpty(act.Hint))
        {
            var hint = new Border
            {
                Background = MarkdownParser.GetBrush("#141B23"),
                BorderBrush = MarkdownParser.GetBrush("#2B3B4E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = act.Hint,
                    Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10.5
                }
            };
            dock.Children.Add(hint);
            DockPanel.SetDock(hint, Dock.Right);
        }

        var ic = Icons.Create(icon, 13.5, accent);
        ic.Margin = new Thickness(0, 0, 10, 0);
        dock.Children.Add(ic);
        DockPanel.SetDock(ic, Dock.Left);

        var cat = new TextBlock
        {
            Text = act.Category,
            Foreground = MarkdownParser.GetBrush("#7F95AE"),
            FontSize = 10.5,
            Width = 54,
            VerticalAlignment = VerticalAlignment.Center
        };
        dock.Children.Add(cat);
        DockPanel.SetDock(cat, Dock.Left);

        dock.Children.Add(new TextBlock
        {
            Text = act.Title,
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        return new ListBoxItem { Tag = act, Content = dock, Padding = new Thickness(8, 6, 8, 6) };
    }

    private static Style BuildContainerStyle()
    {
        var st = new Style(typeof(ListBoxItem));
        st.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        st.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        var tpl = new ControlTemplate(typeof(ListBoxItem));
        var b = new FrameworkElementFactory(typeof(Border), "Surf");
        b.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        b.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        b.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        tpl.VisualTree = b;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, MarkdownParser.GetBrush("#233245"), "Surf"));
        var sel = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        sel.Setters.Add(new Setter(Border.BackgroundProperty, MarkdownParser.GetBrush("#2B4664"), "Surf"));
        tpl.Triggers.Add(hover);
        tpl.Triggers.Add(sel);
        st.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        return st;
    }
}
