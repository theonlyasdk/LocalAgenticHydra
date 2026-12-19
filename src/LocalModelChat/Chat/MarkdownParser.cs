// Markdown block/inline parser with cached frozen WPF brushes and safe streaming commit offsets.
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LocalModelChat.Core;

namespace LocalModelChat.Chat;

public static class MarkdownParser
{
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly FontFamily UiFont = new("Segoe UI");
    private static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");

    private static readonly Regex InlineRx = new(
        @"(`[^`]+`|\[[^\]]+\]\((https?://[^)\s]+)\)|\*\*\*[^*]+\*\*\*|___[^_]+___|\*\*[^*]+\*\*|__[^_]+__|~~[^~]+~~|\*[^*\r\n]+\*|_[^_\r\n]+_)",
        RegexOptions.Compiled);

    private static readonly Regex HasMarkdownRx = new(
        @"(`|\*\*|__|~~|\*[^*\s]|\bhttps?://|(?m)^\s*(?:#{1,6}\s|```|>|[-*+]\s|\d+\.\s)|\|.+\|)",
        RegexOptions.Compiled);

    private static readonly Regex FenceRx = new(@"^\s*```(\S*)", RegexOptions.Compiled);
    private static readonly Regex FenceEndRx = new(@"^\s*```\s*$", RegexOptions.Compiled);
    private static readonly Regex HeadingRx = new(@"^\s*(#{1,6})\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex RuleRx = new(@"^\s*([-*_])\s*\1\s*\1[\s\1]*$", RegexOptions.Compiled);
    private static readonly Regex QuoteRx = new(@"^\s*>\s?(.*)$", RegexOptions.Compiled);
    private static readonly Regex ListRx = new(@"^\s*([-*+]|\d+\.)\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex TableSepRx = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$|^\s*\|\s*:?-{3,}:?\s*\|\s*$", RegexOptions.Compiled);
    private static readonly Regex LineSplitRx = new(@"\r?\n", RegexOptions.Compiled);
    private static readonly Regex CodeOrTableRx = new(@"(?m)^\s*```|\|.*\|", RegexOptions.Compiled);
    private static readonly Regex LeadMarkerRx = new(@"^\s*(?:#{1,6}|>|[-*+]|\d+\.)\s+", RegexOptions.Compiled);
    private static readonly Regex InlineMarkerRx = new(@"(\*\*|__|~~|`|\*)", RegexOptions.Compiled);

    private static readonly double[] HeadingSizes = [20, 18, 16, 15, 14, 13];

    private static readonly RoutedEventHandler LinkHandler = (s, _) =>
    {
        if (s is Hyperlink link && link.Tag is string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { AppPaths.Log($"Could not open link: {ex.Message}", "Warning"); }
        }
    };

    public static FontFamily DefaultUiFont => UiFont;

    public static SolidColorBrush GetBrush(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var b)) return b;
        var col = (Color)ColorConverter.ConvertFromString(hex);
        b = new SolidColorBrush(col);
        b.Freeze();
        BrushCache[hex] = b;
        return b;
    }

    public static bool HasMarkdown(string text) =>
        string.IsNullOrEmpty(text) || HasMarkdownRx.IsMatch(text);

    public static double EstimateMaxWidth(string content)
    {
        if (string.IsNullOrEmpty(content) || CodeOrTableRx.IsMatch(content))
            return double.PositiveInfinity;

        var maxW = 0.0;
        foreach (var line in LineSplitRx.Split(content))
        {
            if (line.Length == 0) continue;
            var isH = HeadingRx.IsMatch(line);
            var clean = InlineMarkerRx.Replace(LeadMarkerRx.Replace(line, ""), "");
            var w = clean.Length * (isH ? 9.2 : 7.6);
            if (w > maxW) maxW = w;
        }
        return maxW <= 0 ? double.PositiveInfinity : Math.Ceiling(maxW + 24.0);
    }

    public static int FindCommitOffset(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 2) return 0;
        var inFence = false;
        var lastSafe = 0;
        var pos = 0;
        var len = text.Length;
        while (pos < len)
        {
            var nl = text.IndexOf('\n', pos);
            if (nl < 0) break;
            var lineEnd = nl > pos && text[nl - 1] == '\r' ? nl - 1 : nl;
            var s = pos;
            while (s < lineEnd && text[s] is ' ' or '\t') s++;
            if (lineEnd - s >= 3 && text[s] == '`' && text[s + 1] == '`' && text[s + 2] == '`')
            {
                inFence = !inFence;
                if (!inFence) lastSafe = nl + 1;
            }
            else if (!inFence && s == lineEnd)
            {
                lastSafe = nl + 1;
            }
            pos = nl + 1;
        }
        return lastSafe;
    }

    public static List<Block> ParseBlocks(string md)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrEmpty(md)) return blocks;

        var lines = LineSplitRx.Split(md);
        var para = new List<string>();
        var i = 0;

        void FlushPara()
        {
            if (para.Count == 0) return;
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
            AddInlines(p.Inlines, string.Join("\n", para));
            blocks.Add(p);
            para.Clear();
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            var fm = FenceRx.Match(line);
            if (fm.Success)
            {
                FlushPara();
                var lang = fm.Groups[1].Value;
                i++;
                var code = new List<string>();
                while (i < lines.Length && !FenceEndRx.IsMatch(lines[i])) code.Add(lines[i++]);
                var tb = new TextBlock { FontFamily = MonoFont, FontSize = 13, TextWrapping = TextWrapping.Wrap };
                SyntaxHighlighter.AddHighlightedRuns(tb.Inlines, string.Join("\n", code), lang);
                var box = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(0, 0, 0, 8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Background = GetBrush("#141B23"),
                    BorderBrush = GetBrush("#2E3B4B"),
                    BorderThickness = new Thickness(1),
                    Child = tb
                };
                blocks.Add(new BlockUIContainer(box) { Margin = new Thickness(0) });
                i++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(line)) { FlushPara(); i++; continue; }

            var hm = HeadingRx.Match(line);
            if (hm.Success)
            {
                FlushPara();
                var p = new Paragraph
                {
                    Margin = new Thickness(0, 4, 0, 6),
                    FontSize = HeadingSizes[hm.Groups[1].Value.Length - 1],
                    FontWeight = FontWeights.SemiBold
                };
                AddInlines(p.Inlines, hm.Groups[2].Value.Trim());
                blocks.Add(p);
                i++;
                continue;
            }

            if (RuleRx.IsMatch(line))
            {
                FlushPara();
                blocks.Add(new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = GetBrush("#3A4758"),
                    Margin = new Thickness(0, 4, 0, 8)
                }));
                i++;
                continue;
            }

            if (QuoteRx.IsMatch(line))
            {
                FlushPara();
                var ql = new List<string>();
                while (i < lines.Length)
                {
                    var qm = QuoteRx.Match(lines[i]);
                    if (!qm.Success) break;
                    ql.Add(qm.Groups[1].Value);
                    i++;
                }
                var q = new Paragraph
                {
                    Margin = new Thickness(0, 2, 0, 8),
                    Padding = new Thickness(10, 2, 0, 2),
                    BorderBrush = GetBrush("#4F6B8A"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Foreground = GetBrush("#B9C7D8")
                };
                AddInlines(q.Inlines, string.Join("\n", ql));
                blocks.Add(q);
                continue;
            }

            var lm = ListRx.Match(line);
            if (lm.Success)
            {
                FlushPara();
                var ordered = char.IsDigit(lm.Groups[1].Value[0]);
                var list = new List
                {
                    Margin = new Thickness(0, 0, 0, 8),
                    Padding = new Thickness(18, 0, 0, 0),
                    MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc
                };
                while (i < lines.Length)
                {
                    var im = ListRx.Match(lines[i]);
                    if (!im.Success) break;
                    var p = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                    AddInlines(p.Inlines, im.Groups[2].Value);
                    list.ListItems.Add(new ListItem(p));
                    i++;
                }
                blocks.Add(list);
                continue;
            }

            if (line.Contains('|') && i + 1 < lines.Length && TableSepRx.IsMatch(lines[i + 1]))
            {
                FlushPara();
                var headers = SplitTableRow(line);
                var sep = SplitTableRow(lines[i + 1]);
                var aligns = sep.Select(s =>
                    s.StartsWith(':') && s.EndsWith(':') ? TextAlignment.Center :
                    s.EndsWith(':') ? TextAlignment.Right : TextAlignment.Left).ToArray();
                i += 2;
                var rows = new List<string[]>();
                while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]))
                    rows.Add(SplitTableRow(lines[i++]));
                blocks.Add(BuildTable(headers, aligns, rows));
                continue;
            }

            para.Add(line);
            i++;
        }
        FlushPara();
        return blocks;
    }

    public static void AddInlines(InlineCollection inlines, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var codeBg = GetBrush("#2B3848");
        var codeFg = GetBrush("#E6EDF5");
        var linkFg = GetBrush("#7AB8F5");
        var pos = 0;

        foreach (Match m in InlineRx.Matches(text))
        {
            if (m.Index > pos) inlines.Add(new Run(text[pos..m.Index]));
            var tok = m.Value;
            if (tok.StartsWith('`') && tok.EndsWith('`'))
            {
                inlines.Add(new Run(tok[1..^1]) { FontFamily = MonoFont, Background = codeBg, Foreground = codeFg });
            }
            else if (tok.StartsWith('[') && m.Groups[2].Success)
            {
                var labelEnd = tok.IndexOf("](", StringComparison.Ordinal);
                var link = new Hyperlink(new Run(tok[1..labelEnd])) { Foreground = linkFg, Tag = m.Groups[2].Value };
                link.Click += LinkHandler;
                inlines.Add(link);
            }
            else if ((tok.StartsWith("***") && tok.EndsWith("***")) || (tok.StartsWith("___") && tok.EndsWith("___")))
            {
                inlines.Add(new Run(tok[3..^3]) { FontWeight = FontWeights.Bold, FontStyle = FontStyles.Italic });
            }
            else if ((tok.StartsWith("**") && tok.EndsWith("**")) || (tok.StartsWith("__") && tok.EndsWith("__")))
            {
                inlines.Add(new Run(tok[2..^2]) { FontWeight = FontWeights.Bold });
            }
            else if (tok.StartsWith("~~") && tok.EndsWith("~~"))
            {
                inlines.Add(new Run(tok[2..^2]) { TextDecorations = TextDecorations.Strikethrough });
            }
            else
            {
                inlines.Add(new Run(tok[1..^1]) { FontStyle = FontStyles.Italic });
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) inlines.Add(new Run(text[pos..]));
    }

    private static string[] SplitTableRow(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return t.Split('|').Select(c => c.Trim()).ToArray();
    }

    private static Table BuildTable(string[] headers, TextAlignment[] aligns, List<string[]> rows)
    {
        var border = GetBrush("#2E3B4B");
        var headBg = GetBrush("#1A2430");
        var evenBg = GetBrush("#141B23");
        var oddBg = GetBrush("#18212C");
        var cols = headers.Length;

        var tbl = new Table
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 2, 0, 8),
            BorderBrush = border,
            BorderThickness = new Thickness(1, 1, 0, 0)
        };
        for (var c = 0; c < cols; c++) tbl.Columns.Add(new TableColumn());

        void AddRow(TableRowGroup grp, string[] cells, Brush bg, bool isHead)
        {
            var row = new TableRow { Background = bg };
            for (var c = 0; c < cols; c++)
            {
                var p = new Paragraph { Margin = new Thickness(0) };
                if (c < aligns.Length) p.TextAlignment = aligns[c];
                if (isHead) p.FontWeight = FontWeights.SemiBold;
                AddInlines(p.Inlines, c < cells.Length ? cells[c] : "");
                row.Cells.Add(new TableCell(p)
                {
                    Padding = new Thickness(8, 5, 8, 5),
                    BorderBrush = border,
                    BorderThickness = new Thickness(0, 0, 1, 1)
                });
            }
            grp.Rows.Add(row);
        }

        var hg = new TableRowGroup();
        AddRow(hg, headers, headBg, true);
        tbl.RowGroups.Add(hg);

        if (rows.Count > 0)
        {
            var bg = new TableRowGroup();
            for (var r = 0; r < rows.Count; r++) AddRow(bg, rows[r], r % 2 == 0 ? evenBg : oddBg, false);
            tbl.RowGroups.Add(bg);
        }
        return tbl;
    }
}
