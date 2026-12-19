// Builds selectable WPF message controls and performs incremental Markdown tail updates.
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;

namespace LocalModelChat.Chat;

public static class MessageRenderer
{
    private static ControlTemplate _rtbTemplate;

    public static FlowDocument BuildDocument(string md)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = MarkdownParser.DefaultUiFont,
            FontSize = 14,
            Foreground = MarkdownParser.GetBrush("#ECF2FA")
        };
        if (string.IsNullOrEmpty(md)) return doc;
        var blocks = MarkdownParser.ParseBlocks(md);
        if (blocks.Count > 0)
        {
            doc.Blocks.AddRange(blocks);
            TrimOuterMargins(doc);
        }
        return doc;
    }

    public static void TrimOuterMargins(FlowDocument doc)
    {
        if (doc.Blocks.Count == 0) return;
        MarkdownParser.ConjoinToolCards(doc.Blocks);
        var first = doc.Blocks.FirstBlock;
        if (first is Paragraph or List or Table)
            first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);

        var last = doc.Blocks.LastBlock;
        if (last is Paragraph or List or Table)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        else if (last is BlockUIContainer buc && buc.Child is FrameworkElement fe)
            fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, fe.Margin.Right, 0);
    }

    public static FrameworkElement CreateMessageControl(string content, bool plainText)
    {
        if (plainText || !MarkdownParser.HasMarkdown(content))
        {
            var tb = new TextBox
            {
                Style = null,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Foreground = MarkdownParser.GetBrush("#ECF2FA"),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                VerticalContentAlignment = VerticalAlignment.Top,
                IsReadOnly = true,
                Text = content ?? ""
            };
            AutomationProperties.SetName(tb, "Message text");
            return tb;
        }

        _rtbTemplate ??= (ControlTemplate)XamlReader.Parse(
            "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"RichTextBox\"><ScrollViewer x:Name=\"PART_ContentHost\" Focusable=\"False\" Padding=\"0\" Margin=\"0\" VerticalScrollBarVisibility=\"Disabled\" HorizontalScrollBarVisibility=\"Disabled\"/></ControlTemplate>");

        var rtb = new RichTextBox
        {
            Template = _rtbTemplate,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            FontSize = 14,
            IsReadOnly = true,
            IsUndoEnabled = false,
            IsDocumentEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxWidth = MarkdownParser.EstimateMaxWidth(content),
            Document = BuildDocument(content)
        };
        AutomationProperties.SetName(rtb, "Message text");
        return rtb;
    }

    public static void UpdateTail(FlowDocument doc, string shown, ref int committedLen, ref int committedBlocks)
    {
        if (doc == null) return;
        var commitAt = MarkdownParser.FindCommitOffset(shown);
        if (commitAt > committedLen)
        {
            var chunk = shown[committedLen..commitAt];
            var done = MarkdownParser.ParseBlocks(chunk);
            while (doc.Blocks.Count > committedBlocks) doc.Blocks.Remove(doc.Blocks.LastBlock);
            if (done.Count > 0)
            {
                doc.Blocks.AddRange(done);
                committedBlocks = doc.Blocks.Count;
            }
            committedLen = commitAt;
        }

        while (doc.Blocks.Count > committedBlocks) doc.Blocks.Remove(doc.Blocks.LastBlock);
        if (committedLen < shown.Length)
        {
            var tail = MarkdownParser.ParseBlocks(shown[committedLen..]);
            if (tail.Count > 0) doc.Blocks.AddRange(tail);
        }
        TrimOuterMargins(doc);
    }
}
