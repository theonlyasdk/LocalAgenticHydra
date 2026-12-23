// Builds selectable WPF message controls and performs smooth, low-flicker Markdown tail updates.
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;

namespace LocalAgenticHydra.Chat;

public static class MessageRenderer
{
    public const double ReadableMaxWidth = 780.0;
    private static ControlTemplate _rtbTemplate;

    public static FlowDocument BuildDocument(string md, bool streaming = false)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = MarkdownParser.DefaultUiFont,
            FontSize = MarkdownParser.MessageFontSize,
            LineHeight = MarkdownParser.MessageFontSize * 1.48,
            Foreground = MarkdownParser.GetBrush("#ECF2FA")
        };
        if (string.IsNullOrEmpty(md)) return doc;
        var src = streaming ? StreamingMarkdownSanitizer.Sanitize(md) : md;
        var blocks = MarkdownParser.ParseBlocks(src);
        if (blocks.Count > 0)
        {
            doc.Blocks.AddRange(blocks);
            TrimOuterMargins(doc, group: !streaming);
        }
        return doc;
    }

    public static void TrimOuterMargins(FlowDocument doc, bool group = true)
    {
        if (doc.Blocks.Count == 0) return;
        MarkdownParser.ConjoinToolCards(doc.Blocks, group);
        var first = doc.Blocks.FirstBlock;
        if (first is Paragraph or List or Table)
            first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);

        var last = doc.Blocks.LastBlock;
        if (last is Paragraph or List or Table)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        else if (last is BlockUIContainer buc && buc.Child is FrameworkElement fe)
            fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, fe.Margin.Right, 0);
    }

    public static FrameworkElement CreateMessageControl(string content, bool plainText, bool streaming = false)
    {
        if (plainText && !streaming)
        {
            var tb = new TextBox
            {
                Style = null,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Foreground = MarkdownParser.GetBrush("#ECF2FA"),
                FontSize = MarkdownParser.MessageFontSize,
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
            FontSize = MarkdownParser.MessageFontSize,
            IsReadOnly = true,
            IsUndoEnabled = false,
            IsDocumentEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxWidth = ReadableMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(-4, 0, -4, 0),
            Document = BuildDocument(content, streaming)
        };
        AutomationProperties.SetName(rtb, "Message text");
        return rtb;
    }

    public static void UpdateTail(FlowDocument doc, string shown, ref int committedLen, ref int committedBlocks, bool streaming = true)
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

        if (committedLen < shown.Length)
        {
            var rawTail = shown[committedLen..];
            var safeTail = streaming ? StreamingMarkdownSanitizer.Sanitize(rawTail) : rawTail;
            var tail = MarkdownParser.ParseBlocks(safeTail);

            // Fast in-place update when only the single trailing Paragraph changed — avoids full block tear-down flicker.
            var tailCount = doc.Blocks.Count - committedBlocks;
            if (tailCount == 1 && tail.Count == 1 &&
                doc.Blocks.LastBlock is Paragraph existingP &&
                tail[0] is Paragraph nextP &&
                Math.Abs(existingP.FontSize - nextP.FontSize) < 0.01 &&
                existingP.FontWeight == nextP.FontWeight &&
                Equals(existingP.BorderBrush, nextP.BorderBrush))
            {
                existingP.Inlines.Clear();
                while (nextP.Inlines.FirstInline != null)
                {
                    var inl = nextP.Inlines.FirstInline;
                    nextP.Inlines.Remove(inl);
                    existingP.Inlines.Add(inl);
                }
            }
            else
            {
                while (doc.Blocks.Count > committedBlocks) doc.Blocks.Remove(doc.Blocks.LastBlock);
                if (tail.Count > 0) doc.Blocks.AddRange(tail);
            }
        }
        else
        {
            while (doc.Blocks.Count > committedBlocks) doc.Blocks.Remove(doc.Blocks.LastBlock);
        }

        TrimOuterMargins(doc, group: !streaming);
    }
}
