// Lazy-built dark-themed WPF ContextMenus for controls, list rows, and text boxes.
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LocalAgenticHydra.Ui.Dialogs;

namespace LocalAgenticHydra.Ui.Helpers;

public sealed class MenuAction
{
    public string Label { get; init; } = "";
    public string Icon { get; init; }
    public ICommand Command { get; init; }
    public string Keys { get; init; }
    public Func<MenuState, bool> Enable { get; init; }
    public Action<MenuState> Run { get; init; }
}

public sealed class MenuState
{
    public FrameworkElement Control { get; init; }
    public bool Rows { get; init; }
    public bool MouseTarget { get; set; }
    public object Row { get; set; }
    public MenuAction[] Actions { get; init; }
    public bool Built { get; set; }
}

public static class Menus
{
    public static void Attach(FrameworkElement ctrl, MenuAction[] actions, bool rows = false)
    {
        var menu = new ContextMenu();
        var st = new MenuState { Control = ctrl, Rows = rows, Actions = actions };
        menu.Tag = st;

        if (rows)
        {
            ctrl.PreviewMouseDown += (s, e) =>
            {
                if (e.ChangedButton != MouseButton.Right || s is not ItemsControl ic) return;
                st.MouseTarget = true;
                var container = ItemsControl.ContainerFromElement(ic, e.OriginalSource as DependencyObject) as ContentControl;
                st.Row = container?.Content;
            };
        }

        ctrl.ContextMenuOpening += (_, _) => EnsureBuilt(menu, st);
        menu.Opened += (_, _) =>
        {
            EnsureBuilt(menu, st);
            if (st.Rows && !st.MouseTarget && st.Control is Selector sel) st.Row = sel.SelectedItem;
            foreach (MenuItem mi in menu.Items)
            {
                if (mi.Command != null) continue;
                var act = (MenuAction)mi.Tag;
                mi.IsEnabled = act.Enable?.Invoke(st) ?? true;
            }
        };
        menu.Closed += (_, _) => st.MouseTarget = false;
        ctrl.ContextMenu = menu;
    }

    public static void AttachCopy(TextBlock tb, string label = "Copy message") => Attach(tb,
    [
        new MenuAction
        {
            Label = label,
            Enable = s => !string.IsNullOrEmpty(((TextBlock)s.Control).Text),
            Run = s => Clipboard.SetText(((TextBlock)s.Control).Text)
        }
    ]);

    public static void AttachText(Control ctrl, bool readOnly = false)
    {
        var list = new List<MenuAction>();
        if (!readOnly)
        {
            list.Add(new MenuAction { Label = "Undo", Command = ApplicationCommands.Undo, Keys = "Ctrl+Z" });
            list.Add(new MenuAction { Label = "Cut", Command = ApplicationCommands.Cut, Keys = "Ctrl+X" });
        }
        list.Add(new MenuAction { Label = "Copy", Command = ApplicationCommands.Copy, Keys = "Ctrl+C" });
        if (!readOnly)
        {
            list.Add(new MenuAction { Label = "Paste", Command = ApplicationCommands.Paste, Keys = "Ctrl+V" });
        }
        else
        {
            list.Add(new MenuAction
            {
                Label = "Copy all",
                Enable = st => !string.IsNullOrEmpty(GetText(st.Control)),
                Run = st => Clipboard.SetText(GetText(st.Control))
            });
        }
        list.Add(new MenuAction { Label = "Select all", Command = ApplicationCommands.SelectAll, Keys = "Ctrl+A" });
        Attach(ctrl, list.ToArray());
    }

    public static void InvokeButton(FrameworkElement anyInWin, string name)
    {
        if (Window.GetWindow(anyInWin)?.FindName(name) is Button btn && btn.IsEnabled)
            btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    public static void RevealInExplorer(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The model file could not be found.", path);
        Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    private static void EnsureBuilt(ContextMenu menu, MenuState st)
    {
        if (st.Built) return;
        st.Built = true;
        menu.Style = Application.Current.TryFindResource("LocalAgenticHydraMenu") as Style;
        menu.HasDropShadow = true;
        var itemStyle = Application.Current.TryFindResource("LocalAgenticHydraMenuItem") as Style;

        foreach (var act in st.Actions)
        {
            var mi = new MenuItem
            {
                Style = itemStyle,
                Header = act.Label,
                Icon = Icons.Create(act.Icon ?? PickIcon(act.Label), 15, "#A7C9EA"),
                Tag = act
            };
            if (act.Command != null)
            {
                mi.Command = act.Command;
                mi.CommandTarget = st.Control;
                if (!string.IsNullOrEmpty(act.Keys)) mi.InputGestureText = act.Keys;
            }
            else
            {
                mi.Click += (_, _) =>
                {
                    try { act.Run?.Invoke(st); }
                    catch (Exception ex)
                    {
                        var owner = Window.GetWindow(st.Control);
                        AppDialog.Show(owner, "Action failed", ex.Message, kind: DialogKind.Error);
                    }
                };
            }
            menu.Items.Add(mi);
        }
    }

    private static string GetText(FrameworkElement el) => el switch
    {
        TextBox tb => tb.Text,
        RichTextBox rtb => new System.Windows.Documents.TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd).Text.TrimEnd('\r', '\n'),
        _ => ""
    };

    private static string PickIcon(string label)
    {
        if (label.StartsWith("Undo")) return "undo-2";
        if (label.StartsWith("Cut")) return "scissors";
        if (label.StartsWith("Copy") && label.Contains("URL")) return "link";
        if (label.StartsWith("Copy")) return "copy";
        if (label.StartsWith("Paste")) return "clipboard";
        if (label.StartsWith("Select")) return "list-checks";
        if (label.StartsWith("Rename")) return "pencil";
        if (label.StartsWith("Delete")) return "trash-2";
        if (label.StartsWith("New chat")) return "message-square-plus";
        if (label.StartsWith("Open chat")) return "message-square";
        if (label.StartsWith("Open on")) return "external-link";
        if (label.StartsWith("Open models")) return "folder-open";
        if (label.Contains("Explorer") || label.Contains("Browse")) return "file-search";
        if (label.StartsWith("Download")) return "download";
        if (label.Contains("log")) return "terminal";
        if (label.Contains("Settings")) return "settings";
        return "file-text";
    }
}
