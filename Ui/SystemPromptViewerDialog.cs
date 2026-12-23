// Dialog to inspect the exact assembled system prompt, global instructions, and persistent user memories.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Dialogs;

public static class SystemPromptViewerDialog
{
    public static void Show(Window owner, string promptText, bool loadedAgents, string agentsName)
    {
        var win = new Window
        {
            Owner = owner,
            Title = "System Prompt & Memory",
            Width = 720,
            Height = 600,
            MinWidth = 480,
            MinHeight = 400,
            Background = MarkdownParser.GetBrush("#141920"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontFamily = new FontFamily("Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var root = new DockPanel { Margin = new Thickness(16) };
        var btnStyle = owner?.TryFindResource("CompactButton") as Style;

        var hdr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        hdr.Children.Add(Icons.Badge("shield-check", "#77B9FE", "#1A2E44", 30, 15, 7));
        var meta = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock { Text = "System Prompt & Memory", FontSize = 14.5, FontWeight = FontWeights.SemiBold });
        meta.Children.Add(new TextBlock
        {
            Text = loadedAgents ? $"Active workspace rules: {agentsName}" : "No AGENTS.md / LOCALMODEL.md found in workspace root.",
            FontSize = 11.5,
            Foreground = MarkdownParser.GetBrush(loadedAgents ? "#9BE7B5" : "#8EA0B5")
        });
        hdr.Children.Add(meta);
        root.Children.Add(hdr);
        DockPanel.SetDock(hdr, Dock.Top);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = new Button { Style = btnStyle, Content = Icons.ButtonLabel("check", "Done", "#ECF2FA", 12, 5), Background = MarkdownParser.GetBrush("#315174"), BorderBrush = MarkdownParser.GetBrush("#496F99"), Padding = new Thickness(14, 6, 14, 6), IsCancel = true };
        closeBtn.Click += (_, _) => win.Close();
        footer.Children.Add(closeBtn);
        root.Children.Add(footer);
        DockPanel.SetDock(footer, Dock.Bottom);

        var tabs = new StackPanel();
        tabs.Children.Add(new TextBlock { Text = "Active assembled system prompt (read-only preview)", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = MarkdownParser.GetBrush("#A9C8E9"), Margin = new Thickness(0, 0, 0, 5) });
        var promptBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(promptText) ? "(Tools disabled — no system prompt injected yet.)" : promptText,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 190,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = MarkdownParser.GetBrush("#0E141B"),
            BorderBrush = MarkdownParser.GetBrush("#2A3747")
        };
        tabs.Children.Add(promptBox);

        tabs.Children.Add(new TextBlock { Text = "Global custom instructions (sent in every chat)", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = MarkdownParser.GetBrush("#A9C8E9"), Margin = new Thickness(0, 12, 0, 5) });
        var globalBox = new TextBox
        {
            Text = App.Settings.GlobalInstructions ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 76,
            FontSize = 12,
            Padding = new Thickness(8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = MarkdownParser.GetBrush("#0E141B"),
            BorderBrush = MarkdownParser.GetBrush("#2A3747")
        };
        globalBox.LostFocus += (_, _) =>
        {
            var next = App.Settings.Clone();
            next.GlobalInstructions = globalBox.Text.Trim();
            try { SettingsStore.Save(next); App.Settings = next; } catch { }
        };
        tabs.Children.Add(globalBox);

        tabs.Children.Add(new TextBlock { Text = "Persistent user memories", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = MarkdownParser.GetBrush("#A9C8E9"), Margin = new Thickness(0, 12, 0, 5) });
        var memList = new StackPanel();
        void RenderMemories()
        {
            memList.Children.Clear();
            var items = MemoryStore.Load();
            if (items.Count == 0)
            {
                memList.Children.Add(new TextBlock { Text = "No saved memories yet.", FontSize = 11.5, Foreground = MarkdownParser.GetBrush("#7F95AE"), Margin = new Thickness(0, 2, 0, 6) });
                return;
            }
            foreach (var m in items)
            {
                var entry = m;
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var del = new Button { Style = owner?.TryFindResource("ChatIconButton") as Style, Content = Icons.Create("trash-2", 12, "#F59A9A"), ToolTip = "Delete memory" };
                del.Click += (_, _) => { MemoryStore.Remove(entry.Id); RenderMemories(); };
                row.Children.Add(del);
                DockPanel.SetDock(del, Dock.Right);
                row.Children.Add(new Border
                {
                    Background = MarkdownParser.GetBrush("#1B2430"),
                    BorderBrush = MarkdownParser.GetBrush("#2D3D50"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 4, 8, 4),
                    Child = new TextBlock { Text = entry.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap }
                });
                memList.Children.Add(row);
            }
        }
        RenderMemories();
        var addRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var newMem = new TextBox { Height = 30, FontSize = 12, Tag = "Add preference (e.g. Prefer concise TypeScript examples)..." };
        var addBtn = new Button { Style = btnStyle, Content = Icons.ButtonLabel("message-square-plus", "Add", "#9BE7B5", 12, 5), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 0, 10, 0), Height = 30 };
        addBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(newMem.Text)) return;
            MemoryStore.Add(newMem.Text);
            newMem.Clear();
            RenderMemories();
        };
        addRow.Children.Add(addBtn);
        DockPanel.SetDock(addBtn, Dock.Right);
        addRow.Children.Add(newMem);
        tabs.Children.Add(memList);
        tabs.Children.Add(addRow);

        root.Children.Add(new ScrollViewer { Content = tabs, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.Content = root;
        win.ShowDialog();
    }
}
