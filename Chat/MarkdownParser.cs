// Markdown block/inline parser with cached frozen WPF brushes and safe streaming commit offsets.
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Chat;

public static class MarkdownParser
{
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly FontFamily UiFont = new("Segoe UI");
    internal static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");

    private static readonly Regex InlineRx = new(
        @"(`[^`]+`|\[[^\]]+\]\((https?://[^)\s]+)\)|\*\*\*[^*]+\*\*\*|___[^_]+___|\*\*[^*]+\*\*|__[^_]+__|~~[^~]+~~|\*[^*\r\n]+\*|_[^_\r\n]+_)",
        RegexOptions.Compiled);
    private static readonly Regex AutoUrlRx = new(@"https?://[^\s<>)\]]+", RegexOptions.Compiled);
    private static readonly Regex TaskItemRx = new(@"^\[([ xX])\]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex CalloutRx = new(@"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HasMarkdownRx = new(
        @"(`|\*\*|__|~~|\*[^*\s]|\bhttps?://|(?m)^\s*(?:#{1,6}\s|```|>|[-*+]\s|\d+\.\s)|\|.+\|)",
        RegexOptions.Compiled);

    private static readonly Regex FenceRx = new(@"^\s*```(\S*)", RegexOptions.Compiled);
    private static readonly Regex FenceEndRx = new(@"^\s*```\s*$", RegexOptions.Compiled);
    private static readonly Regex HeadingRx = new(@"^\s*(#{1,6})\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex RuleRx = new(@"^\s*([-*_])\s*\1\s*\1[\s\1]*$", RegexOptions.Compiled);
    private static readonly Regex QuoteRx = new(@"^\s*>\s?(.*)$", RegexOptions.Compiled);
    private static readonly Regex ListRx = new(@"^(\s*)([-*+]|\d+\.)\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex TableSepRx = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$|^\s*\|\s*:?-{3,}:?\s*\|\s*$", RegexOptions.Compiled);
    private static readonly Regex LineSplitRx = new(@"\r?\n", RegexOptions.Compiled);
    private static readonly Regex CodeOrTableRx = new(@"(?m)^\s*```|\|.*\|", RegexOptions.Compiled);
    private static readonly Regex LeadMarkerRx = new(@"^\s*(?:#{1,6}|>|[-*+]|\d+\.)\s+", RegexOptions.Compiled);
    private static readonly Regex InlineMarkerRx = new(@"(\*\*|__|~~|`|\*)", RegexOptions.Compiled);

    private static readonly double[] HeadingSizes = [20, 18, 16, 15, 14, 13];
    public static bool AnimateToolCards { get; set; }
    public static bool ExpandThinking { get; set; }
    public static string ToolCallDensity { get; set; } = "Standard";
    public static double MessageFontSize { get; set; } = 14.0;
    public static double CodeFontSize { get; set; } = 12.5;
    public static Func<string> WorkspaceRootProvider { get; set; }
    public static Action<string, string> ToolNoticeHandler { get; set; }
    public static Action<string, string> HtmlPreviewHandler { get; set; }
    public static Action<string, string, string> DiffViewerHandler { get; set; }
    public static void ResetToolCardAnimations() => ToolCardEffects.ResetAnimations();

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

    public static List<Block> ParseBlocks(string md, bool groupToolCards = true)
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
                if (string.Equals(lang, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(ToolCardRenderer.BuildToolCard(string.Join("\n", code)));
                    i++;
                    continue;
                }
                if (string.Equals(lang, "thought", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(ToolCardEffects.BuildThoughtCard(string.Join("\n", code)));
                    i++;
                    continue;
                }
                var rawCode = string.Join("\n", code);
                blocks.Add(BuildCodeBlock(rawCode, lang));
                i++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(line)) { FlushPara(); i++; continue; }

            var hm = HeadingRx.Match(line);
            if (hm.Success)
            {
                FlushPara();
                var hSize = HeadingSizes[hm.Groups[1].Value.Length - 1];
                var p = new Paragraph
                {
                    Margin = new Thickness(0, 4, 0, 6),
                    FontSize = hSize,
                    LineHeight = hSize * 1.32,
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
                var calloutMatch = ql.Count > 0 ? CalloutRx.Match(ql[0].Trim()) : Match.Empty;
                if (calloutMatch.Success)
                {
                    blocks.Add(BuildCallout(calloutMatch.Groups[1].Value.ToUpperInvariant(), calloutMatch.Groups[2].Value, ql.Skip(1)));
                    continue;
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
                var baseIndent = lm.Groups[1].Value.Length;
                var ordered = char.IsDigit(lm.Groups[2].Value[0]);
                var list = new List
                {
                    Margin = new Thickness(0, 0, 0, 8),
                    Padding = new Thickness(20, 0, 0, 0),
                    MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc
                };
                while (i < lines.Length)
                {
                    var im = ListRx.Match(lines[i]);
                    if (!im.Success) break;
                    var indent = im.Groups[1].Value.Length;
                    var rawItem = im.Groups[3].Value;
                    var tm = TaskItemRx.Match(rawItem);
                    var p = new Paragraph { Margin = new Thickness(indent > baseIndent ? 16 : 0, 0, 0, 3) };
                    if (tm.Success)
                    {
                        var done = tm.Groups[1].Value is "x" or "X";
                        p.Inlines.Add(new Run(done ? "☑ " : "☐ ") { Foreground = GetBrush(done ? "#9BE7B5" : "#7F95AE") });
                        AddInlines(p.Inlines, tm.Groups[2].Value);
                        list.MarkerStyle = TextMarkerStyle.None;
                        list.Padding = new Thickness(4, 0, 0, 0);
                    }
                    else
                    {
                        AddInlines(p.Inlines, rawItem);
                    }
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
        ConjoinToolCards(blocks, groupToolCards);
        return blocks;
    }

    public static void ConjoinToolCards(IEnumerable<Block> blocks, bool group = true) =>
        ToolCardGroupRenderer.ConjoinToolCards(blocks, group);

    public static void AddInlines(InlineCollection inlines, string text) =>
        AddInlinesRecursive(inlines, text, FontWeights.Normal, FontStyles.Normal, null);

    private static void AddInlinesRecursive(InlineCollection inlines, string text, FontWeight weight, FontStyle style, TextDecorationCollection dec)
    {
        if (string.IsNullOrEmpty(text)) return;
        var codeBg = GetBrush("#263445");
        var codeFg = GetBrush("#E6EDF5");
        var linkFg = GetBrush("#7AB8F5");
        var pos = 0;

        foreach (Match m in InlineRx.Matches(text))
        {
            if (m.Index > pos) AddPlainOrAutoLink(inlines, text[pos..m.Index], weight, style, dec, linkFg);
            var tok = m.Value;
            if (tok.StartsWith('`') && tok.EndsWith('`'))
            {
                inlines.Add(new Run(tok[1..^1]) { FontFamily = MonoFont, FontSize = Math.Max(11, MessageFontSize - 1.0), Background = codeBg, Foreground = codeFg, FontWeight = weight });
            }
            else if (tok.StartsWith('[') && m.Groups[2].Success)
            {
                var labelEnd = tok.IndexOf("](", StringComparison.Ordinal);
                var link = new Hyperlink { Foreground = linkFg, Tag = m.Groups[2].Value, TextDecorations = null };
                AddInlinesRecursive(link.Inlines, tok[1..labelEnd], weight, style, dec);
                link.Click += LinkHandler;
                inlines.Add(link);
            }
            else if ((tok.StartsWith("***") && tok.EndsWith("***")) || (tok.StartsWith("___") && tok.EndsWith("___")))
            {
                AddInlinesRecursive(inlines, tok[3..^3], FontWeights.Bold, FontStyles.Italic, dec);
            }
            else if ((tok.StartsWith("**") && tok.EndsWith("**")) || (tok.StartsWith("__") && tok.EndsWith("__")))
            {
                AddInlinesRecursive(inlines, tok[2..^2], FontWeights.Bold, style, dec);
            }
            else if (tok.StartsWith("~~") && tok.EndsWith("~~"))
            {
                AddInlinesRecursive(inlines, tok[2..^2], weight, style, TextDecorations.Strikethrough);
            }
            else
            {
                AddInlinesRecursive(inlines, tok[1..^1], weight, FontStyles.Italic, dec);
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) AddPlainOrAutoLink(inlines, text[pos..], weight, style, dec, linkFg);
    }

    private static void AddPlainOrAutoLink(InlineCollection inlines, string text, FontWeight weight, FontStyle style, TextDecorationCollection dec, Brush linkFg)
    {
        var pos = 0;
        foreach (Match um in AutoUrlRx.Matches(text))
        {
            if (um.Index > pos) inlines.Add(new Run(text[pos..um.Index]) { FontWeight = weight, FontStyle = style, TextDecorations = dec });
            var url = um.Value.TrimEnd('.', ',', ';', ':');
            var link = new Hyperlink(new Run(url) { FontWeight = weight, FontStyle = style }) { Foreground = linkFg, Tag = url };
            link.Click += LinkHandler;
            inlines.Add(link);
            pos = um.Index + url.Length;
        }
        if (pos < text.Length) inlines.Add(new Run(text[pos..]) { FontWeight = weight, FontStyle = style, TextDecorations = dec });
    }

    private static BlockUIContainer BuildCallout(string kind, string firstRest, IEnumerable<string> restLines)
    {
        var (title, icon, accent, bg, border) = kind switch
        {
            "TIP" => ("Tip", "sparkles", "#9BE7B5", "#152620", "#2E5B48"),
            "IMPORTANT" => ("Important", "info", "#B38CFF", "#211B2E", "#4D3D70"),
            "WARNING" => ("Warning", "alert-triangle", "#F3C37A", "#292214", "#6B542A"),
            "CAUTION" => ("Caution", "alert-triangle", "#F59A9A", "#2C181C", "#6E3A3F"),
            _ => ("Note", "info", "#77B9FE", "#162332", "#355373")
        };
        var bodyText = string.Join("\n", new[] { firstRest }.Concat(restLines).Where(l => !string.IsNullOrEmpty(l))).Trim();
        var hdr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, bodyText.Length > 0 ? 4 : 0) };
        hdr.Children.Add(LocalAgenticHydra.Ui.Helpers.Icons.Create(icon, 13, accent));
        hdr.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 12, Foreground = GetBrush(accent), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

        var sp = new StackPanel();
        sp.Children.Add(hdr);
        if (bodyText.Length > 0)
        {
            var tb = new TextBlock { FontSize = Math.Max(12, MessageFontSize - 0.5), Foreground = GetBrush("#D4E0EE"), TextWrapping = TextWrapping.Wrap };
            AddInlines(tb.Inlines, bodyText);
            sp.Children.Add(tb);
        }
        return new BlockUIContainer(new Border
        {
            Background = GetBrush(bg),
            BorderBrush = GetBrush(border),
            BorderThickness = new Thickness(3, 1, 1, 1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 2, 0, 8),
            Child = sp
        })
        { Margin = new Thickness(0) };
    }

    public static System.Windows.Shapes.Path CreateThoughtIcon() => ToolCardEffects.CreateThoughtIcon();

    private static BlockUIContainer BuildCodeBlock(string code, string lang)
    {
        var tb = new TextBlock { FontFamily = MonoFont, FontSize = CodeFontSize, TextWrapping = TextWrapping.NoWrap };
        SyntaxHighlighter.AddHighlightedRuns(tb.Inlines, code, lang);
        var scroller = new ScrollViewer
        {
            Content = tb,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(11, 9, 11, 9)
        };

        var header = new DockPanel
        {
            Background = GetBrush("#1A232E"),
            LastChildFill = true
        };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 6, 3) };
        var miniStyle = Application.Current?.TryFindResource("MiniActionButton") as Style;

        Button MakeBtn(string iconName, string text, string tip, RoutedEventHandler onClick)
        {
            var b = new Button
            {
                Style = miniStyle,
                Content = LocalAgenticHydra.Ui.Helpers.Icons.ButtonLabel(iconName, text, "#9FB2C9", 11, 4),
                ToolTip = tip,
                Foreground = GetBrush("#B4C6DA"),
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                Margin = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(7, 0, 7, 0)
            };
            b.PreviewMouseLeftButtonDown += (s, e) =>
            {
                onClick(s, e);
                e.Handled = true;
            };
            return b;
        }

        var lowerLang = (lang ?? "").ToLowerInvariant();
        if (lowerLang is "html" or "htm" or "svg")
        {
            btns.Children.Add(MakeBtn("play", "Preview", "Preview snippet live in WebView2", (_, _) =>
                HtmlPreviewHandler?.Invoke(code, lowerLang)));
        }
        btns.Children.Add(MakeBtn("wrap-text", "Wrap", "Toggle line wrapping", (s, _) =>
        {
            var wrap = tb.TextWrapping == TextWrapping.Wrap;
            tb.TextWrapping = wrap ? TextWrapping.NoWrap : TextWrapping.Wrap;
            if (s is Button b) b.Content = LocalAgenticHydra.Ui.Helpers.Icons.ButtonLabel("wrap-text", wrap ? "Wrap" : "NoWrap", wrap ? "#9FB2C9" : "#77B9FE", 11, 4);
        }));
        btns.Children.Add(MakeBtn("save", "Save", "Save code block to file", (_, _) =>
        {
            var ext = lowerLang switch
            {
                "html" or "htm" => ".html",
                "svg" => ".svg",
                "css" => ".css",
                "js" or "javascript" => ".js",
                "ts" or "typescript" => ".ts",
                "cs" or "csharp" => ".cs",
                "py" or "python" => ".py",
                "json" => ".json",
                "md" or "markdown" => ".md",
                _ => ".txt"
            };
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save code snippet",
                InitialDirectory = WorkspaceRootProvider?.Invoke() ?? AppPaths.WorkspaceDir,
                FileName = $"snippet{ext}",
                Filter = $"Code (*{ext})|*{ext}|All files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                try { File.WriteAllText(dlg.FileName, code, new System.Text.UTF8Encoding(false)); ToolNoticeHandler?.Invoke("ok", $"Saved {Path.GetFileName(dlg.FileName)}."); }
                catch (Exception ex) { ToolNoticeHandler?.Invoke("err", ex.Message); }
            }
        }));
        btns.Children.Add(MakeBtn("copy", "Copy", "Copy code", (s, _) =>
        {
            try
            {
                Clipboard.SetText(code);
                if (s is Button b)
                {
                    b.Content = LocalAgenticHydra.Ui.Helpers.Icons.ButtonLabel("check", "Copied", "#9BE7B5", 11, 4);
                    b.Foreground = GetBrush("#9BE7B5");
                    var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                    t.Tick += (_, _) =>
                    {
                        t.Stop();
                        b.Content = LocalAgenticHydra.Ui.Helpers.Icons.ButtonLabel("copy", "Copy", "#9FB2C9", 11, 4);
                        b.Foreground = GetBrush("#B4C6DA");
                    };
                    t.Start();
                }
            }
            catch { }
        }));

        header.Children.Add(btns);
        DockPanel.SetDock(btns, Dock.Right);
        var langChip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        langChip.Children.Add(LocalAgenticHydra.Ui.Helpers.Icons.Create("file-code", 11.5, "#6F88A6"));
        langChip.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(lowerLang) ? "code" : lowerLang,
            FontFamily = DefaultUiFont,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = GetBrush("#9AB0C9"),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(langChip);

        var stack = new StackPanel();
        stack.Children.Add(new Border
        {
            BorderBrush = GetBrush("#243140"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = header
        });
        stack.Children.Add(scroller);

        var box = new Border
        {
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 2, 0, 8),
            Background = GetBrush("#11171F"),
            BorderBrush = GetBrush("#2C3B4E"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = stack
        };
        return new BlockUIContainer(box) { Margin = new Thickness(0) };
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
