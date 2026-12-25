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
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = MarkdownParser.GetBrush("#ECF2FA")
        };
        if (string.IsNullOrEmpty(md)) return doc;
        var src = streaming ? StreamingMarkdownSanitizer.Sanitize(md) : md;
        var blocks = MarkdownParser.ParseBlocks(src, groupToolCards: !streaming);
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
            var done = MarkdownParser.ParseBlocks(chunk, groupToolCards: !streaming);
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
            var tail = MarkdownParser.ParseBlocks(safeTail, groupToolCards: !streaming);

            var tailCount = doc.Blocks.Count - committedBlocks;
            if (tailCount == 1 && tail.Count == 1 && TryPatchBlockInPlace(doc.Blocks.LastBlock, tail[0]))
            {
                // Patched trailing paragraph or bullet list in place to avoid tear-down flicker.
            }
            else if (tailCount == tail.Count && tail.Count > 1 && TryPatchLastIfPrefixMatches(doc, committedBlocks, tail))
            {
                // Leading tail blocks matched; patched only the final block.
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

    private static bool TryPatchLastIfPrefixMatches(FlowDocument doc, int committedBlocks, List<Block> tail)
    {
        var cur = doc.Blocks.Skip(committedBlocks).ToList();
        for (var i = 0; i < tail.Count - 1; i++)
        {
            if (cur[i].GetType() != tail[i].GetType()) return false;
            if (cur[i] is Paragraph ep && tail[i] is Paragraph np)
            {
                if (!string.Equals(ExtractText(ep), ExtractText(np), StringComparison.Ordinal)) return false;
            }
            else
            {
                return false;
            }
        }
        return TryPatchBlockInPlace(cur[^1], tail[^1]);
    }

    private static bool TryPatchBlockInPlace(Block existing, Block next)
    {
        if (existing is Paragraph existingP && next is Paragraph nextP)
            return TryPatchParagraph(existingP, nextP);

        if (existing is List existingL && next is List nextL &&
            existingL.MarkerStyle == nextL.MarkerStyle &&
            Math.Abs(existingL.Padding.Left - nextL.Padding.Left) < 0.1)
        {
            var existingItems = existingL.ListItems.ToList();
            var nextItems = nextL.ListItems.ToList();
            if (existingItems.Count == 0 || nextItems.Count == 0) return false;

            var minCount = Math.Min(existingItems.Count, nextItems.Count);
            for (var i = 0; i < minCount; i++)
            {
                if (existingItems[i].Blocks.Count != 1 || nextItems[i].Blocks.Count != 1) return false;
                if (existingItems[i].Blocks.FirstBlock is not Paragraph ep || nextItems[i].Blocks.FirstBlock is not Paragraph np)
                    return false;
                if (i == minCount - 1 || !string.Equals(ExtractText(ep), ExtractText(np), StringComparison.Ordinal))
                {
                    if (!TryPatchParagraph(ep, np)) return false;
                }
            }

            if (nextItems.Count > existingItems.Count)
            {
                for (var i = existingItems.Count; i < nextItems.Count; i++)
                {
                    var item = nextItems[i];
                    nextL.ListItems.Remove(item);
                    existingL.ListItems.Add(item);
                }
            }
            else if (existingItems.Count > nextItems.Count)
            {
                for (var i = existingItems.Count - 1; i >= nextItems.Count; i--)
                    existingL.ListItems.Remove(existingItems[i]);
            }
            return true;
        }

        return false;
    }

    private static bool TryPatchParagraph(Paragraph existingP, Paragraph nextP)
    {
        // Compare local values because attached paragraphs inherit FlowDocument.FontSize (14) while detached ones return 12.
        if (!Equals(existingP.ReadLocalValue(TextElement.FontSizeProperty), nextP.ReadLocalValue(TextElement.FontSizeProperty)) ||
            !Equals(existingP.ReadLocalValue(TextElement.FontWeightProperty), nextP.ReadLocalValue(TextElement.FontWeightProperty)) ||
            !Equals(existingP.ReadLocalValue(Block.BorderBrushProperty), nextP.ReadLocalValue(Block.BorderBrushProperty)) ||
            !Equals(existingP.ReadLocalValue(Block.TextAlignmentProperty), nextP.ReadLocalValue(Block.TextAlignmentProperty)) ||
            !Equals(existingP.ReadLocalValue(Block.PaddingProperty), nextP.ReadLocalValue(Block.PaddingProperty)))
            return false;

        existingP.Inlines.Clear();
        while (nextP.Inlines.FirstInline != null)
        {
            var inl = nextP.Inlines.FirstInline;
            nextP.Inlines.Remove(inl);
            existingP.Inlines.Add(inl);
        }
        return true;
    }

    private static string ExtractText(Paragraph p) =>
        new TextRange(p.ContentStart, p.ContentEnd).Text;
}
