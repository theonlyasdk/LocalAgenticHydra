// Renders and manages the chat prompt library popup.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class ChatPromptPopupController
{
    private readonly ChatWindow _win;
    private ControlTemplate _rowTpl;

    public ChatPromptPopupController(ChatWindow win) => _win = win;

    public void Show()
    {
        var prompts = PromptStore.Load();
        _win.ChatPromptList.Children.Clear();
        _win.ChatPromptSaveDraft.IsEnabled = !string.IsNullOrWhiteSpace(_win.ChatDraft.Text);
        _rowTpl ??= (ControlTemplate)XamlReader.Parse(
            "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"Button\"><Border x:Name=\"S\" Background=\"{TemplateBinding Background}\" CornerRadius=\"6\" Padding=\"{TemplateBinding Padding}\"><ContentPresenter HorizontalAlignment=\"Stretch\" VerticalAlignment=\"Center\"/></Border><ControlTemplate.Triggers><Trigger Property=\"IsMouseOver\" Value=\"True\"><Setter TargetName=\"S\" Property=\"Background\" Value=\"#2A3A4D\"/></Trigger></ControlTemplate.Triggers></ControlTemplate>");

        if (prompts.Count == 0)
        {
            _win.ChatPromptList.Children.Add(new TextBlock
            {
                Text = "No saved prompts yet.",
                Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                FontSize = 12,
                Margin = new Thickness(6, 10, 6, 10),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            _win.ChatPromptPopup.IsOpen = true;
            return;
        }

        var iconStyle = _win.FindResource("ChatIconButton") as Style;
        for (var i = 0; i < prompts.Count; i++)
        {
            var idx = i;
            var entry = prompts[i];
            var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var summary = CollapseWhitespace(entry.Text);
            var tip = entry.Text.Length > 420 ? entry.Text[..417].TrimEnd() + "..." : entry.Text;

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = CollapseWhitespace(entry.Title),
                Foreground = MarkdownParser.GetBrush("#ECF2FA"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = summary,
                Foreground = MarkdownParser.GetBrush("#9BB0C7"),
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var btn = new Button
            {
                Style = null,
                Template = _rowTpl,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 7, 8, 7),
                Cursor = Cursors.Hand,
                ToolTip = tip,
                Content = stack
            };
            btn.Click += (_, _) =>
            {
                var cur = _win.ChatDraft.Text;
                _win.ChatDraft.Text = string.IsNullOrWhiteSpace(cur)
                    ? entry.Text + " "
                    : cur.TrimEnd() + "\n" + entry.Text + " ";
                _win.ChatPromptPopup.IsOpen = false;
                _win.ChatDraft.CaretIndex = _win.ChatDraft.Text.Length;
                _win.ChatDraft.Focus();
            };
            Grid.SetColumn(btn, 0);
            row.Children.Add(btn);

            var del = new Button
            {
                Style = iconStyle,
                Width = 26,
                Height = 26,
                Margin = new Thickness(4, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = Icons.Create("trash-2", 13, "#95A7BC"),
                ToolTip = "Remove prompt"
            };
            del.Click += (_, _) =>
            {
                var items = PromptStore.Load();
                if (idx >= 0 && idx < items.Count)
                {
                    items.RemoveAt(idx);
                    PromptStore.Save(items);
                    Show();
                }
            };
            Grid.SetColumn(del, 1);
            row.Children.Add(del);

            _win.ChatPromptList.Children.Add(row);
            if (i < prompts.Count - 1)
            {
                _win.ChatPromptList.Children.Add(new Border
                {
                    Height = 1,
                    Background = MarkdownParser.GetBrush("#263242"),
                    Margin = new Thickness(6, 2, 6, 2)
                });
            }
        }
        _win.ChatPromptPopup.IsOpen = true;
    }

    public void SaveDraft()
    {
        var text = _win.ChatDraft.Text.Trim();
        if (text.Length == 0) return;
        _win.ChatPromptPopup.IsOpen = false;
        var first = CollapseWhitespace(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
        var def = first.Length > 32 ? first[..29].TrimEnd() + "..." : first;
        var res = AppDialog.Show(_win, "Save prompt", "Enter a short title for this prompt.",
            "Save", "Cancel", inputLabel: "Prompt title", value: def, inputLimit: 60);
        if (!res.Accepted || string.IsNullOrEmpty(res.Text)) return;
        var items = PromptStore.Load();
        items.Insert(0, new PromptItem { Title = res.Text, Text = text });
        PromptStore.Save(items);
        Show();
    }

    private static string CollapseWhitespace(string text) =>
        string.Join(" ", (text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
}
