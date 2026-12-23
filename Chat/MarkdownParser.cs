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
    private static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");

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
    private static readonly HashSet<string> AnimatedToolKeys = new(StringComparer.Ordinal);
    public static void ResetToolCardAnimations() => AnimatedToolKeys.Clear();

    private sealed record ToolCardInfo(string Id, string Name, string Label, string Accent, string IconName, string Arg, string TopSub, string BottomSub, bool IsRunning, bool IsErr, bool ShouldAnimate);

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
                if (string.Equals(lang, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(BuildToolCard(string.Join("\n", code)));
                    i++;
                    continue;
                }
                if (string.Equals(lang, "thought", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(BuildThoughtCard(string.Join("\n", code)));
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
        ConjoinToolCards(blocks);
        return blocks;
    }

    public static void ConjoinToolCards(IEnumerable<Block> blocks, bool group = true)
    {
        if (group) GroupSameToolCards(blocks);
        var list = blocks as IList<Block> ?? blocks.ToList();
        var i = 0;
        while (i < list.Count)
        {
            if (list[i] is not BlockUIContainer { Child: Border { Tag: "tool-card" } }) { i++; continue; }
            var start = i;
            while (i < list.Count && list[i] is BlockUIContainer { Child: Border { Tag: "tool-card" } }) i++;
            var count = i - start;
            for (var k = 0; k < count; k++)
            {
                var box = (Border)((BlockUIContainer)list[start + k]).Child;
                if (count == 1)
                {
                    box.CornerRadius = new CornerRadius(8);
                    box.BorderThickness = new Thickness(1);
                    box.Margin = new Thickness(0, 2, 0, 4);
                }
                else if (k == 0)
                {
                    box.CornerRadius = new CornerRadius(8, 8, 0, 0);
                    box.BorderThickness = new Thickness(1, 1, 1, 1);
                    box.Margin = new Thickness(0, 2, 0, 0);
                }
                else if (k == count - 1)
                {
                    box.CornerRadius = new CornerRadius(0, 0, 8, 8);
                    box.BorderThickness = new Thickness(1, 0, 1, 1);
                    box.Margin = new Thickness(0, 0, 0, 4);
                }
                else
                {
                    box.CornerRadius = new CornerRadius(0);
                    box.BorderThickness = new Thickness(1, 0, 1, 1);
                    box.Margin = new Thickness(0);
                }
            }
        }
    }

    private static void GroupSameToolCards(IEnumerable<Block> blocks)
    {
        var list = blocks.ToList();
        var i = 0;
        while (i < list.Count)
        {
            if (list[i] is not BlockUIContainer { Child: Border { Tag: "tool-card", DataContext: ToolCardInfo first } })
            {
                i++;
                continue;
            }
            var start = i;
            var group = new List<ToolCardInfo> { first };
            i++;
            while (i < list.Count &&
                   list[i] is BlockUIContainer { Child: Border { Tag: "tool-card", DataContext: ToolCardInfo next } } &&
                   string.Equals(next.Name, first.Name, StringComparison.Ordinal))
            {
                group.Add(next);
                i++;
            }
            if (group.Count < 2) continue;

            var firstBuc = (BlockUIContainer)list[start];
            firstBuc.Child = BuildGroupedToolCard(group);
            for (var k = start + 1; k < i; k++)
            {
                if (blocks is BlockCollection bc) bc.Remove(list[k]);
                else if (blocks is IList<Block> bl) bl.Remove(list[k]);
            }
        }
    }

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

    private static BlockUIContainer BuildThoughtCard(string json)
    {
        string id = "", status = "done", text = "";
        double seconds = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("id", out var iEl)) id = iEl.GetString() ?? "";
            if (r.TryGetProperty("status", out var sEl)) status = sEl.GetString() ?? "done";
            if (r.TryGetProperty("seconds", out var secEl) && secEl.ValueKind == JsonValueKind.Number) seconds = secEl.GetDouble();
            if (r.TryGetProperty("text", out var tEl)) text = tEl.GetString() ?? "";
        }
        catch { }

        var isThinking = string.Equals(status, "thinking", StringComparison.OrdinalIgnoreCase);
        if (isThinking && !string.IsNullOrEmpty(id) &&
            LocalAgenticHydra.Tools.ThoughtProgressHub.TryGetLatest(id, out var latestThought))
        {
            if (!string.IsNullOrEmpty(latestThought.Text)) text = latestThought.Text;
            seconds = latestThought.Seconds;
            if (latestThought.Done) isThinking = false;
        }
        var label = new TextBlock
        {
            Text = isThinking ? $"Thinking... {seconds:0.0}s" : $"Thought for {seconds:0.0}s",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = GetBrush("#8EA0B5"),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isThinking) ApplyShimmer(label);

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = Brushes.Transparent
        };
        header.Children.Add(CreateThoughtIcon());
        header.Children.Add(label);

        var body = new TextBox
        {
            Style = null,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(22, 4, 4, 2),
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = GetBrush("#8FA3BA"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            Text = text,
            Visibility = ExpandThinking && !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed
        };
        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (string.IsNullOrEmpty(body.Text)) return;
            body.Visibility = body.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            e.Handled = true;
        };

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(body);

        var panel = new Border
        {
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 2, 0, 2),
            Margin = new Thickness(0),
            Child = stack
        };

        if (!string.IsNullOrEmpty(id) && isThinking)
        {
            void OnThought(string tid, double secs, string txt, bool done)
            {
                if (!string.Equals(tid, id, StringComparison.Ordinal)) return;
                panel.Dispatcher.BeginInvoke(() =>
                {
                    if (!string.IsNullOrEmpty(txt))
                    {
                        body.Text = txt;
                        if (ExpandThinking && body.Visibility != Visibility.Visible)
                            body.Visibility = Visibility.Visible;
                    }
                    if (done)
                    {
                        label.Foreground = GetBrush("#8EA0B5");
                        label.Text = $"Thought for {secs:0.0}s";
                    }
                    else
                    {
                        label.Text = $"Thinking... {secs:0.0}s";
                    }
                });
            }
            panel.Loaded += (_, _) =>
            {
                LocalAgenticHydra.Tools.ThoughtProgressHub.Updated += OnThought;
                if (LocalAgenticHydra.Tools.ThoughtProgressHub.TryGetLatest(id, out var s))
                    OnThought(id, s.Seconds, s.Text, s.Done);
            };
            panel.Unloaded += (_, _) => LocalAgenticHydra.Tools.ThoughtProgressHub.Updated -= OnThought;
        }

        return new BlockUIContainer(panel) { Margin = new Thickness(0, 2, 0, 4) };
    }

    public static System.Windows.Shapes.Path CreateThoughtIcon() => new()
    {
        Data = Geometry.Parse("M9.937 15.5A2 2 0 0 0 8.5 14.063l-6.135-1.582a.5.5 0 0 1 0-.962L8.5 9.936A2 2 0 0 0 9.937 8.5l1.582-6.135a.5.5 0 0 1 .963 0L14.063 8.5A2 2 0 0 0 15.5 9.937l6.135 1.581a.5.5 0 0 1 0 .964L15.5 14.063a2 2 0 0 0-1.437 1.437l-1.582 6.135a.5.5 0 0 1-.963 0z"),
        Stroke = GetBrush("#8EA0B5"),
        StrokeThickness = 1.75,
        StrokeLineJoin = PenLineJoin.Round,
        Width = 14,
        Height = 14,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 8, 0)
    };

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

    private static UIElement BuildDiffPanel(string diff)
    {
        var sp = new StackPanel();
        foreach (var raw in diff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var isAdd = raw.StartsWith('+');
            var isDel = raw.StartsWith('-');
            var isHunk = raw.StartsWith("@@", StringComparison.Ordinal);
            var bg = isAdd ? "#162E24" : isDel ? "#361D22" : isHunk ? "#1A2634" : null;
            var fg = isAdd ? "#9BE7B5" : isDel ? "#F59A9A" : isHunk ? "#77B9FE" : "#B8CBE0";
            sp.Children.Add(new Border
            {
                Background = bg != null ? GetBrush(bg) : Brushes.Transparent,
                Padding = new Thickness(4, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = raw,
                    FontFamily = MonoFont,
                    FontSize = 11,
                    Foreground = GetBrush(fg),
                    TextWrapping = TextWrapping.NoWrap
                }
            });
        }
        return sp;
    }

    private static BlockUIContainer BuildToolCard(string json)
    {
        string id = "", name = "tool", arg = "", status = "ok", detail = "", preview = "", diff = "", checkpointId = "";
        double progress = -1;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("id", out var iEl)) id = iEl.GetString() ?? "";
            if (r.TryGetProperty("name", out var n)) name = n.GetString() ?? "tool";
            if (r.TryGetProperty("arg", out var a)) arg = a.GetString() ?? "";
            if (r.TryGetProperty("status", out var s)) status = s.GetString() ?? "ok";
            if (r.TryGetProperty("detail", out var d)) detail = d.GetString() ?? "";
            if (r.TryGetProperty("preview", out var pv)) preview = pv.GetString() ?? "";
            if (r.TryGetProperty("diff", out var df)) diff = df.GetString() ?? "";
            if (r.TryGetProperty("checkpointId", out var cp)) checkpointId = cp.GetString() ?? "";
            if (r.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Number)
                progress = pEl.GetDouble();
        }
        catch { /* Show fallback raw label while streaming. */ }

        var (label, accent, iconName) = name switch
        {
            "web_search" => ("Web search", "#77B9FE", "file-search"),
            "fetch_url" => ("Fetch URL", "#77B9FE", "link"),
            "download_url" => ("Download", "#77B9FE", "download"),
            "read_file" => ("Read file", "#9BE7B5", "file-text"),
            "create_file" => ("Create file", "#9BE7B5", "file-text"),
            "append_file" => ("Append file", "#89D4C8", "file-text"),
            "edit_file" => ("Edit file", "#F3C37A", "pencil"),
            "move_rename_file" => ("Move file", "#F3C37A", "folder-open"),
            "delete_file" => ("Delete file", "#F59A9A", "trash-2"),
            "list_files" => ("List files", "#B9C7D8", "folder-open"),
            "grep_search" => ("Grep search", "#77B9FE", "file-search"),
            "glob_files" => ("Find files", "#B9C7D8", "file-search"),
            "get_file_outline" => ("File outline", "#9BE7B5", "list-checks"),
            "run_command" => ("Run command", "#F3C37A", "terminal"),
            _ => (name, "#9FB2C9", "file-text")
        };

        var isErr = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                    detail.StartsWith("Error:", StringComparison.OrdinalIgnoreCase);
        var isRunning = string.Equals(status, "running", StringComparison.OrdinalIgnoreCase);
        if (isRunning && !string.IsNullOrEmpty(id) &&
            LocalAgenticHydra.Tools.ToolProgressHub.TryGetLatest(id, out var snap))
        {
            if (!string.IsNullOrWhiteSpace(snap.Arg)) arg = snap.Arg;
            if (!string.IsNullOrWhiteSpace(snap.Detail)) detail = snap.Detail;
            if (snap.Progress >= 0) progress = snap.Progress;
            if (snap.DoneOk.HasValue)
            {
                isRunning = false;
                isErr = !snap.DoneOk.Value;
                status = isErr ? "error" : "ok";
            }
        }
        // For web_search, show the result count on the top row and the query underneath.
        var topSub = name == "web_search" ? detail : arg;
        var bottomSub = name == "web_search" ? arg : detail;
        var dotColor = isErr ? "#F59A9A" : isRunning ? "#77B9FE" : "#9BE7B5";

        var row = new DockPanel { LastChildFill = true };
        var animKey = !string.IsNullOrEmpty(id) ? id : $"{name}|{arg}|{topSub}";
        var shouldAnimate = AnimateToolCards && AnimatedToolKeys.Add(animKey);
        row.Children.Add(BuildToolStatusGlyph(isRunning, isErr, dotColor));
        DockPanel.SetDock(row.Children[^1], Dock.Right);

        var icon = LocalAgenticHydra.Ui.Helpers.Icons.Create(iconName, 14, accent);
        icon.Margin = new Thickness(0, 0, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        DockPanel.SetDock(icon, Dock.Left);

        var density = ToolCallDensity ?? "Standard";
        var isCompact = string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(density, "Detailed", StringComparison.OrdinalIgnoreCase);

        row.MinHeight = isCompact ? 20 : 22;
        row.VerticalAlignment = VerticalAlignment.Center;

        var textStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = isCompact ? 11.5 : 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("#ECF2FA"),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18
        };
        if (isRunning) ApplyShimmer(labelBlock);
        textStack.Children.Add(labelBlock);
        var topSubBlock = new TextBlock
        {
            Text = topSub ?? "",
            FontFamily = DefaultUiFont,
            FontSize = isCompact ? 11 : 12,
            Foreground = GetBrush("#9FB2C9"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 340,
            Visibility = string.IsNullOrWhiteSpace(topSub) ? Visibility.Collapsed : Visibility.Visible
        };
        textStack.Children.Add(topSubBlock);
        row.Children.Add(textStack);

        var body = new StackPanel();
        body.Children.Add(row);
        var normDetail = new TextBlock
        {
            Text = bottomSub ?? "",
            FontFamily = DefaultUiFont,
            FontSize = 11.5,
            Foreground = GetBrush(isErr ? "#F59A9A" : "#7F95AE"),
            Margin = new Thickness(22, isCompact ? 2 : 3, 0, 0),
            TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            Visibility = !string.IsNullOrWhiteSpace(bottomSub) && (!isCompact || isErr) ? Visibility.Visible : Visibility.Collapsed
        };
        body.Children.Add(normDetail);

        // Collapsible live-writing preview accordion for create_file / append_file / edit_file.
        var isWriteTool = name is "create_file" or "append_file" or "edit_file";
        if (isWriteTool && !string.IsNullOrEmpty(id) &&
            LocalAgenticHydra.Tools.ToolPreviewHub.TryGetLatest(id, out var pvSnap) &&
            !string.IsNullOrEmpty(pvSnap.Text))
        {
            preview = pvSnap.Text;
        }
        Border previewBox = null;
        ScrollViewer previewScroll = null;
        TextBlock previewText = null;
        System.Windows.Shapes.Path previewChevron = null;
        Action<bool, bool> setPreviewExpanded = null;
        if (isWriteTool)
        {
            var hasPreview = !string.IsNullOrEmpty(preview) || !string.IsNullOrEmpty(diff);
            var previewExpanded = isRunning && hasPreview;
            var chevRot = new RotateTransform(previewExpanded ? 0 : -90);
            previewChevron = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 0 0 L 3.5 3.5 L 7 0"),
                Stroke = GetBrush("#7F95AE"),
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = chevRot,
                Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed
            };
            // Insert after status glyph (index 0) so OnHubUpdate can safely replace index 0.
            row.Children.Insert(1, previewChevron);
            DockPanel.SetDock(previewChevron, Dock.Right);

            previewText = new TextBlock
            {
                Text = preview,
                FontFamily = MonoFont,
                FontSize = 11,
                Foreground = GetBrush("#B8CBE0"),
                TextWrapping = TextWrapping.NoWrap
            };
            var hasDiff = !string.IsNullOrEmpty(diff);
            UIElement previewContent = hasDiff ? BuildDiffPanel(diff) : previewText;
            if (hasDiff) preview = diff;
            previewScroll = new ScrollViewer
            {
                Content = previewContent,
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(0)
            };
            previewBox = new Border
            {
                Background = GetBrush("#0E141B"),
                BorderBrush = GetBrush("#223040"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                CornerRadius = new CornerRadius(0),
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(8, 6, 4, 4),
                ClipToBounds = true,
                Child = previewScroll,
                Visibility = previewExpanded ? Visibility.Visible : Visibility.Collapsed
            };
            body.Children.Add(previewBox);

            var userToggled = false;
            setPreviewExpanded = (expand, fromUser) =>
            {
                if (fromUser) userToggled = true;
                if (!fromUser && userToggled) return;
                if (previewExpanded == expand) return;
                previewExpanded = expand;
                var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
                var dur = new Duration(TimeSpan.FromMilliseconds(160));
                if (SystemParameters.ClientAreaAnimation)
                {
                    chevRot.BeginAnimation(RotateTransform.AngleProperty,
                        new System.Windows.Media.Animation.DoubleAnimation(expand ? 0 : -90, dur) { EasingFunction = ease });
                    if (expand)
                    {
                        previewBox.Visibility = Visibility.Visible;
                        previewBox.MaxHeight = 0;
                        var openAnim = new System.Windows.Media.Animation.DoubleAnimation(0, 232, dur) { EasingFunction = ease };
                        openAnim.Completed += (_, _) => { previewBox.BeginAnimation(FrameworkElement.MaxHeightProperty, null); previewBox.MaxHeight = double.PositiveInfinity; };
                        previewBox.BeginAnimation(FrameworkElement.MaxHeightProperty, openAnim);
                    }
                    else
                    {
                        var curH = previewBox.ActualHeight > 0 ? previewBox.ActualHeight : 140;
                        var closeAnim = new System.Windows.Media.Animation.DoubleAnimation(curH, 0, dur) { EasingFunction = ease };
                        closeAnim.Completed += (_, _) => { previewBox.Visibility = Visibility.Collapsed; previewBox.BeginAnimation(FrameworkElement.MaxHeightProperty, null); previewBox.MaxHeight = double.PositiveInfinity; };
                        previewBox.BeginAnimation(FrameworkElement.MaxHeightProperty, closeAnim);
                    }
                }
                else
                {
                    chevRot.Angle = expand ? 0 : -90;
                    previewBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                }
                if (expand && !fromUser && previewScroll != null) previewScroll.ScrollToEnd();
            };

            row.Cursor = hasPreview ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
            row.Background = Brushes.Transparent;
            // Handle on tunneling down so RichTextBox does not capture the mouse and swallow mouse-up.
            row.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (!hasDiff && string.IsNullOrEmpty(previewText.Text)) return;
                setPreviewExpanded(!previewExpanded, true);
                e.Handled = true;
            };
        }

        // Quick-open, Diff & Undo action strip for completed file-mutation cards.
        if (!isRunning && (name is "create_file" or "append_file" or "edit_file" or "move_rename_file" or "delete_file"))
        {
            var actionBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 6, 0, 0) };
            var miniStyle = Application.Current?.TryFindResource("MiniActionButton") as Style;
            Button MakeMiniBtn(string iconName, string text, string tip, string fgHex, Action onClick)
            {
                var b = new Button
                {
                    Style = miniStyle,
                    Content = LocalAgenticHydra.Ui.Helpers.Icons.ButtonLabel(iconName, text, fgHex, 11, 4),
                    ToolTip = tip,
                    Foreground = GetBrush(fgHex),
                    Background = GetBrush("#1A232E"),
                    BorderBrush = GetBrush("#2A3747"),
                    Margin = new Thickness(0, 0, 5, 0)
                };
                b.PreviewMouseLeftButtonDown += (_, e) => { onClick(); e.Handled = true; };
                return b;
            }
            if (!string.IsNullOrEmpty(checkpointId))
            {
                actionBar.Children.Add(MakeMiniBtn("undo-2", "Undo", "Revert this file change from checkpoint", "#F3C37A", () =>
                {
                    var (ok, msg) = LocalAgenticHydra.Tools.FileCheckpointStore.Revert(checkpointId);
                    ToolNoticeHandler?.Invoke(ok ? "ok" : "err", msg);
                }));
                if (!string.IsNullOrWhiteSpace(arg) && name != "delete_file")
                {
                    actionBar.Children.Add(MakeMiniBtn("diff", "Diff", "Open side-by-side diff against checkpoint", "#B38CFF", () =>
                        DiffViewerHandler?.Invoke(checkpointId, arg, WorkspaceRootProvider?.Invoke() ?? AppPaths.WorkspaceDir)));
                }
            }
            if (!string.IsNullOrWhiteSpace(arg) && name != "delete_file")
            {
                var wsRoot = WorkspaceRootProvider?.Invoke() ?? AppPaths.WorkspaceDir;
                var full = Path.IsPathRooted(arg) ? arg : Path.Combine(wsRoot, arg.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    actionBar.Children.Add(MakeMiniBtn("eye", "Open", "Preview file in app", "#9ACDFF", () =>
                        LocalAgenticHydra.Ui.Chat.FilePreviewWindow.Open(Application.Current?.MainWindow, full, arg)));
                    actionBar.Children.Add(MakeMiniBtn("folder-open", "Folder", "Reveal in Explorer", "#B9C7D8", () =>
                    {
                        try { Process.Start("explorer.exe", $"/select,\"{full}\""); } catch { }
                    }));
                }
                actionBar.Children.Add(MakeMiniBtn("copy", "Copy path", "Copy relative path", "#8EA0B5", () =>
                {
                    try { Clipboard.SetText(arg); ToolNoticeHandler?.Invoke("ok", $"Copied {arg}"); } catch { }
                }));
            }
            if (actionBar.Children.Count > 0) body.Children.Add(actionBar);
        }

        var borderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isRunning ? "#3B5F88" : isErr ? "#6E3A3F" : "#2A3747"));
        var curRunning = isRunning;
        var curErr = isErr;
        var pad = isCompact ? new Thickness(9, 4, 9, 4) : isDetailed ? new Thickness(12, 8, 12, 8) : new Thickness(10, 6, 10, 6);
        UIElement cardChild = body;

        if (!string.IsNullOrEmpty(id) && isRunning)
        {
            Border fillRect = null;
            StackPanel invBody = null;
            TextBlock invTopSub = null;
            TextBlock invDetail = null;
            RectangleGeometry invClip = null;
            Grid progressGrid = null;
            var curP = Math.Clamp(progress, 0, 1);

            if (progress >= 0)
            {
                var invRow = new DockPanel { LastChildFill = true };
                var invIcon = LocalAgenticHydra.Ui.Helpers.Icons.Create(iconName, 14, "#0C1520");
                invIcon.Margin = new Thickness(0, 0, 8, 0);
                invIcon.VerticalAlignment = VerticalAlignment.Center;
                invRow.Children.Add(invIcon);
                DockPanel.SetDock(invIcon, Dock.Left);

                var invTextStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                invTextStack.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = isCompact ? 11.5 : 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetBrush("#0C1520"),
                    VerticalAlignment = VerticalAlignment.Center,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    LineHeight = isCompact ? 16 : 18
                });
                invTopSub = new TextBlock
                {
                    Text = topSub ?? "",
                    FontFamily = DefaultUiFont,
                    FontSize = isCompact ? 11 : 12,
                    Foreground = GetBrush("#142233"),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    LineHeight = isCompact ? 16 : 18,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 340,
                    Visibility = string.IsNullOrWhiteSpace(topSub) ? Visibility.Collapsed : Visibility.Visible
                };
                invTextStack.Children.Add(invTopSub);
                invRow.Children.Add(invTextStack);

                invDetail = new TextBlock
                {
                    Text = bottomSub ?? "",
                    FontFamily = DefaultUiFont,
                    FontSize = 11.5,
                    Foreground = GetBrush("#142233"),
                    Margin = new Thickness(22, isCompact ? 2 : 3, 0, 0),
                    TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                    Visibility = string.IsNullOrWhiteSpace(bottomSub) ? Visibility.Collapsed : Visibility.Visible
                };
                invBody = new StackPanel { Margin = pad, IsHitTestVisible = false };
                invBody.Children.Add(invRow);
                invBody.Children.Add(invDetail);

                body.Margin = pad;
                fillRect = new Border { Background = GetBrush(accent), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
                invClip = new RectangleGeometry(new Rect(0, 0, 0, 0));
                invBody.Clip = invClip;

                progressGrid = new Grid();
                progressGrid.Children.Add(fillRect);
                progressGrid.Children.Add(body);
                progressGrid.Children.Add(invBody);
                pad = new Thickness(0);
                cardChild = progressGrid;
            }

            void ApplyProgressWidth()
            {
                if (progressGrid == null || fillRect == null || invClip == null) return;
                var w = progressGrid.ActualWidth;
                var h = progressGrid.ActualHeight;
                if (w <= 0 || h <= 0) return;
                var fw = w * curP;
                fillRect.Width = fw;
                invClip.Rect = new Rect(0, 0, fw, h);
            }

            void OnHubUpdate(string callId, double p, string d, bool? doneOk, string nextArg)
            {
                if (!string.Equals(callId, id, StringComparison.Ordinal)) return;
                body.Dispatcher.BeginInvoke(() =>
                {
                    if (!string.IsNullOrWhiteSpace(nextArg))
                    {
                        if (name == "web_search" && doneOk != null)
                        {
                            normDetail.Text = nextArg;
                            normDetail.Visibility = !isCompact ? Visibility.Visible : Visibility.Collapsed;
                        }
                        else
                        {
                            topSubBlock.Text = nextArg;
                            topSubBlock.Visibility = Visibility.Visible;
                            if (invTopSub != null) { invTopSub.Text = nextArg; invTopSub.Visibility = Visibility.Visible; }
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(d))
                    {
                        if (name == "web_search" && doneOk != null)
                        {
                            topSubBlock.Text = d;
                            topSubBlock.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            normDetail.Text = d;
                            normDetail.Visibility = !isCompact || doneOk == false ? Visibility.Visible : Visibility.Collapsed;
                            if (invDetail != null) { invDetail.Text = d; invDetail.Visibility = Visibility.Visible; }
                        }
                    }
                    if (p >= 0 && progressGrid != null)
                    {
                        curP = Math.Clamp(p, 0, 1);
                        ApplyProgressWidth();
                    }
                    if (doneOk != null)
                    {
                        var failed = !doneOk.Value;
                        curRunning = false;
                        curErr = failed;
                        row.Children.RemoveAt(0);
                        var doneGlyph = BuildToolStatusGlyph(false, failed, failed ? "#F59A9A" : "#9BE7B5");
                        row.Children.Insert(0, doneGlyph);
                        DockPanel.SetDock(doneGlyph, Dock.Right);
                        labelBlock.Foreground = GetBrush("#ECF2FA");
                        normDetail.Foreground = GetBrush(failed ? "#F59A9A" : "#7F95AE");
                        borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                        borderBrush.Color = (Color)ColorConverter.ConvertFromString(failed ? "#6E3A3F" : "#2A3747");
                        if (fillRect != null && invBody != null)
                        {
                            fillRect.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(260))));
                            invBody.Visibility = Visibility.Collapsed;
                        }
                        setPreviewExpanded?.Invoke(false, false);
                    }
                });
            }

            void OnPreviewUpdate(string callId, LocalAgenticHydra.Tools.ToolPreviewSnapshot pv)
            {
                if (!string.Equals(callId, id, StringComparison.Ordinal) || previewText == null) return;
                body.Dispatcher.BeginInvoke(() =>
                {
                    if (string.IsNullOrEmpty(pv.Text)) return;
                    var stickBottom = previewScroll.VerticalOffset >= previewScroll.ScrollableHeight - 16;
                    previewText.Text = pv.Text;
                    if (previewChevron != null && previewChevron.Visibility != Visibility.Visible)
                    {
                        previewChevron.Visibility = Visibility.Visible;
                        row.Cursor = System.Windows.Input.Cursors.Hand;
                    }
                    if (!pv.Done)
                    {
                        setPreviewExpanded?.Invoke(true, false);
                        if (stickBottom) previewScroll.ScrollToEnd();
                    }
                    else
                    {
                        setPreviewExpanded?.Invoke(false, false);
                    }
                });
            }

            if (progressGrid != null) progressGrid.SizeChanged += (_, _) => ApplyProgressWidth();
            body.Loaded += (_, _) =>
            {
                LocalAgenticHydra.Tools.ToolProgressHub.Updated += OnHubUpdate;
                if (LocalAgenticHydra.Tools.ToolProgressHub.TryGetLatest(id, out var s))
                    OnHubUpdate(id, s.Progress, s.Detail, s.DoneOk, s.Arg);
                if (previewText != null)
                {
                    LocalAgenticHydra.Tools.ToolPreviewHub.Updated += OnPreviewUpdate;
                    if (LocalAgenticHydra.Tools.ToolPreviewHub.TryGetLatest(id, out var ps))
                        OnPreviewUpdate(id, ps);
                }
            };
            body.Unloaded += (_, _) =>
            {
                LocalAgenticHydra.Tools.ToolProgressHub.Updated -= OnHubUpdate;
                if (previewText != null) LocalAgenticHydra.Tools.ToolPreviewHub.Updated -= OnPreviewUpdate;
            };
        }

        var box = new Border
        {
            Tag = "tool-card",
            DataContext = new ToolCardInfo(id, name, label, accent, iconName, arg, topSub, bottomSub, isRunning, isErr, shouldAnimate),
            CornerRadius = new CornerRadius(8),
            Margin = isCompact ? new Thickness(0, 2, 0, 3) : isDetailed ? new Thickness(0, 3, 0, 6) : new Thickness(0, 2, 0, 4),
            Padding = pad,
            Background = GetBrush("#141B23"),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = cardChild
        };

        if (shouldAnimate) ApplyClipReveal(box);
        AttachToolHover(box, borderBrush, () => curRunning ? "#3B5F88" : curErr ? "#6E3A3F" : "#2A3747");
        return new BlockUIContainer(box) { Margin = new Thickness(0) };
    }

    private static Border BuildGroupedToolCard(List<ToolCardInfo> group)
    {
        var hydrated = new List<ToolCardInfo>(group.Count);
        foreach (var raw in group)
        {
            var g = raw;
            if (g.IsRunning && !string.IsNullOrEmpty(g.Id) &&
                LocalAgenticHydra.Tools.ToolProgressHub.TryGetLatest(g.Id, out var snap))
            {
                var nextArg = !string.IsNullOrWhiteSpace(snap.Arg) ? snap.Arg : g.Arg;
                var nextDetail = !string.IsNullOrWhiteSpace(snap.Detail) ? snap.Detail : (g.Name == "web_search" ? g.TopSub : g.BottomSub);
                var nextTop = g.Name == "web_search" ? nextDetail : nextArg;
                var nextBot = g.Name == "web_search" ? nextArg : nextDetail;
                var nextRunning = snap.DoneOk == null;
                var nextErr = snap.DoneOk.HasValue ? !snap.DoneOk.Value : g.IsErr;
                g = g with { Arg = nextArg, TopSub = nextTop, BottomSub = nextBot, IsRunning = nextRunning, IsErr = nextErr };
            }
            hydrated.Add(g);
        }
        group = hydrated;

        var first = group[0];
        var anyRunning = group.Any(g => g.IsRunning);
        var anyErr = group.Any(g => g.IsErr);
        var allErr = group.All(g => g.IsErr);
        var grpIsRunning = anyRunning;
        var grpIsAllErr = allErr;
        var dotColor = allErr ? "#F59A9A" : anyRunning ? "#77B9FE" : anyErr ? "#F3C37A" : "#9BE7B5";

        var density = ToolCallDensity ?? "Standard";
        var isCompact = string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(density, "Detailed", StringComparison.OrdinalIgnoreCase);

        var header = new DockPanel { LastChildFill = true, MinHeight = isCompact ? 20 : 22, VerticalAlignment = VerticalAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand, Background = Brushes.Transparent };
        var glyph = BuildToolStatusGlyph(anyRunning, allErr, dotColor);
        header.Children.Add(glyph);
        DockPanel.SetDock(glyph, Dock.Right);

        var chevron = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 0 0 L 3.5 3.5 L 7 0"),
            Stroke = GetBrush("#7F95AE"),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        header.Children.Add(chevron);
        DockPanel.SetDock(chevron, Dock.Right);

        var icon = LocalAgenticHydra.Ui.Helpers.Icons.Create(first.IconName, 14, first.Accent);
        icon.Margin = new Thickness(0, 0, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(icon);
        DockPanel.SetDock(icon, Dock.Left);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var labelBlock = new TextBlock
        {
            Text = first.Label,
            FontSize = isCompact ? 11.5 : 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("#ECF2FA"),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18
        };
        if (anyRunning) ApplyShimmer(labelBlock);
        titleStack.Children.Add(labelBlock);
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{group.Count} calls",
            FontFamily = DefaultUiFont,
            FontSize = isCompact ? 11 : 12,
            Foreground = GetBrush("#9FB2C9"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18
        });
        header.Children.Add(titleStack);

        var borderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(anyRunning ? "#3B5F88" : allErr ? "#6E3A3F" : "#2A3747"));
        var itemStates = new List<(string Id, bool Running, bool Err)>(group.Count);
        var itemsPanel = new StackPanel { Margin = new Thickness(22, isCompact ? 4 : 6, 0, 0), ClipToBounds = true };
        for (var idx = 0; idx < group.Count; idx++)
        {
            var g = group[idx];
            var curIdx = idx;
            itemStates.Add((g.Id, g.IsRunning, g.IsErr));
            var itemRow = new DockPanel();
            var subStatus = BuildToolStatusGlyph(g.IsRunning, g.IsErr, g.IsErr ? "#F59A9A" : g.IsRunning ? "#77B9FE" : "#9BE7B5");
            subStatus.Margin = new Thickness(8, 2, 0, 0);
            subStatus.VerticalAlignment = VerticalAlignment.Top;
            itemRow.Children.Add(subStatus);
            DockPanel.SetDock(subStatus, Dock.Right);

            var subText = new StackPanel();
            var subTop = new TextBlock
            {
                Text = g.TopSub ?? "",
                FontFamily = DefaultUiFont,
                FontSize = isCompact ? 11 : 11.5,
                Foreground = GetBrush("#B8CBE0"),
                TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Visibility = string.IsNullOrWhiteSpace(g.TopSub) ? Visibility.Collapsed : Visibility.Visible
            };
            subText.Children.Add(subTop);
            var subBot = new TextBlock
            {
                Text = g.BottomSub ?? "",
                FontFamily = DefaultUiFont,
                FontSize = 11,
                Margin = new Thickness(0, string.IsNullOrWhiteSpace(g.TopSub) ? 0 : 2, 0, 0),
                Foreground = GetBrush(g.IsErr ? "#F59A9A" : "#7F95AE"),
                TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Visibility = !string.IsNullOrWhiteSpace(g.BottomSub) && (!isCompact || g.IsErr) ? Visibility.Visible : Visibility.Collapsed
            };
            subText.Children.Add(subBot);
            itemRow.Children.Add(subText);

            var itemWrap = new Border
            {
                Padding = new Thickness(0, idx == 0 ? 1 : (isCompact ? 3 : 5), 0, idx == group.Count - 1 ? 1 : (isCompact ? 3 : 5)),
                BorderBrush = GetBrush("#202C3B"),
                BorderThickness = new Thickness(0, idx > 0 && !isCompact ? 1 : 0, 0, 0),
                ClipToBounds = true,
                Child = itemRow
            };
            if (g.ShouldAnimate) ApplyClipReveal(itemWrap, 20);
            if (!string.IsNullOrEmpty(g.Id) && g.IsRunning)
            {
                void OnSubUpdate(string callId, double _, string d, bool? doneOk, string nextArg)
                {
                    if (!string.Equals(callId, g.Id, StringComparison.Ordinal)) return;
                    itemRow.Dispatcher.BeginInvoke(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(nextArg))
                        {
                            if (g.Name == "web_search" && doneOk != null)
                            {
                                subBot.Text = nextArg;
                                subBot.Visibility = !isCompact ? Visibility.Visible : Visibility.Collapsed;
                            }
                            else
                            {
                                subTop.Text = nextArg;
                                subTop.Visibility = Visibility.Visible;
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(d))
                        {
                            if (g.Name == "web_search" && doneOk != null)
                            {
                                subTop.Text = d;
                                subTop.Visibility = Visibility.Visible;
                            }
                            else
                            {
                                subBot.Text = d;
                                subBot.Visibility = !isCompact || doneOk == false ? Visibility.Visible : Visibility.Collapsed;
                            }
                        }
                        if (doneOk != null)
                        {
                            var failed = !doneOk.Value;
                            itemStates[curIdx] = (g.Id, false, failed);
                            itemRow.Children.RemoveAt(0);
                            var doneSub = BuildToolStatusGlyph(false, failed, failed ? "#F59A9A" : "#9BE7B5");
                            doneSub.Margin = new Thickness(8, 2, 0, 0);
                            doneSub.VerticalAlignment = VerticalAlignment.Top;
                            itemRow.Children.Insert(0, doneSub);
                            DockPanel.SetDock(doneSub, Dock.Right);
                            subBot.Foreground = GetBrush(failed ? "#F59A9A" : "#7F95AE");

                            var grpRunning = itemStates.Any(s => s.Running);
                            var grpAllErr = itemStates.All(s => s.Err);
                            var grpAnyErr = itemStates.Any(s => s.Err);
                            grpIsRunning = grpRunning;
                            grpIsAllErr = grpAllErr;
                            var grpColor = grpAllErr ? "#F59A9A" : grpRunning ? "#77B9FE" : grpAnyErr ? "#F3C37A" : "#9BE7B5";
                            header.Children.RemoveAt(0);
                            var grpGlyph = BuildToolStatusGlyph(grpRunning, grpAllErr, grpColor);
                            header.Children.Insert(0, grpGlyph);
                            DockPanel.SetDock(grpGlyph, Dock.Right);
                            if (!grpRunning)
                            {
                                labelBlock.Foreground = GetBrush("#ECF2FA");
                                borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                                borderBrush.Color = (Color)ColorConverter.ConvertFromString(grpAllErr ? "#6E3A3F" : "#2A3747");
                            }
                        }
                    });
                }
                itemRow.Loaded += (_, _) =>
                {
                    LocalAgenticHydra.Tools.ToolProgressHub.Updated += OnSubUpdate;
                    if (LocalAgenticHydra.Tools.ToolProgressHub.TryGetLatest(g.Id, out var s))
                        OnSubUpdate(g.Id, s.Progress, s.Detail, s.DoneOk, s.Arg);
                };
                itemRow.Unloaded += (_, _) => LocalAgenticHydra.Tools.ToolProgressHub.Updated -= OnSubUpdate;
            }
            itemsPanel.Children.Add(itemWrap);
        }

        var chevRotate = new RotateTransform(0);
        chevron.RenderTransform = chevRotate;
        var expanded = true;
        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            expanded = !expanded;
            e.Handled = true;
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(160));
            chevRotate.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(expanded ? 0 : -90, dur) { EasingFunction = ease });

            if (!SystemParameters.ClientAreaAnimation)
            {
                itemsPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            if (expanded)
            {
                itemsPanel.Visibility = Visibility.Visible;
                itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                itemsPanel.MaxHeight = double.PositiveInfinity;
                itemsPanel.Measure(new Size(Math.Max(220, itemsPanel.ActualWidth > 0 ? itemsPanel.ActualWidth : 440), double.PositiveInfinity));
                var h = Math.Max(20, itemsPanel.DesiredSize.Height);
                var anim = new System.Windows.Media.Animation.DoubleAnimation(0, h, dur) { EasingFunction = ease };
                anim.Completed += (_, _) =>
                {
                    itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                    itemsPanel.MaxHeight = double.PositiveInfinity;
                };
                itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, anim);
            }
            else
            {
                var curH = itemsPanel.ActualHeight > 0 ? itemsPanel.ActualHeight : itemsPanel.DesiredSize.Height;
                var anim = new System.Windows.Media.Animation.DoubleAnimation(curH, 0, dur) { EasingFunction = ease };
                anim.Completed += (_, _) =>
                {
                    itemsPanel.Visibility = Visibility.Collapsed;
                    itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                    itemsPanel.MaxHeight = double.PositiveInfinity;
                };
                itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, anim);
            }
        };

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(itemsPanel);

        var box = new Border
        {
            Tag = "tool-card",
            CornerRadius = new CornerRadius(8),
            Margin = isCompact ? new Thickness(0, 2, 0, 3) : isDetailed ? new Thickness(0, 3, 0, 6) : new Thickness(0, 2, 0, 4),
            Padding = isCompact ? new Thickness(9, 4, 9, 4) : isDetailed ? new Thickness(12, 8, 12, 8) : new Thickness(10, 6, 10, 6),
            Background = GetBrush("#141B23"),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = body
        };
        AttachToolHover(box, borderBrush, () => grpIsRunning ? "#3B5F88" : grpIsAllErr ? "#6E3A3F" : "#2A3747");
        return box;
    }

    private static FrameworkElement BuildToolStatusGlyph(bool isRunning, bool isErr, string dotColor)
    {
        if (isRunning)
        {
            var pulseDot = new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = GetBrush(dotColor),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var pulse = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.3, new Duration(TimeSpan.FromMilliseconds(700)))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            pulseDot.BeginAnimation(UIElement.OpacityProperty, pulse);
            return pulseDot;
        }
        return new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(isErr ? "M 18 6 L 6 18 M 6 6 L 18 18" : "M 20 6 L 9 17 L 4 12"),
            Stroke = GetBrush(dotColor),
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
    }

    private static void ApplyClipReveal(FrameworkElement el, double minHeight = 28)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var played = false;
        el.MaxHeight = 0;
        el.Loaded += (_, _) =>
        {
            if (played) return;
            played = true;
            el.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            el.MaxHeight = double.PositiveInfinity;
            var availW = el.Parent is FrameworkElement p && p.ActualWidth > 40 ? p.ActualWidth : 460;
            el.Measure(new Size(availW, double.PositiveInfinity));
            var targetH = el.DesiredSize.Height;
            if (targetH <= 1) targetH = minHeight;
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            var anim = new System.Windows.Media.Animation.DoubleAnimation(0, targetH, new Duration(TimeSpan.FromMilliseconds(180)))
            {
                EasingFunction = ease
            };
            anim.Completed += (_, _) =>
            {
                el.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                el.MaxHeight = double.PositiveInfinity;
            };
            el.BeginAnimation(FrameworkElement.MaxHeightProperty, anim);
        };
    }

    private static void AttachToolHover(Border box, SolidColorBrush borderBrush, Func<string> getBaseHex)
    {
        box.MouseEnter += (_, _) =>
        {
            var anim = new System.Windows.Media.Animation.ColorAnimation(
                (Color)ColorConverter.ConvertFromString("#425B78"),
                new Duration(TimeSpan.FromMilliseconds(120)));
            borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        };
        box.MouseLeave += (_, _) =>
        {
            var target = (Color)ColorConverter.ConvertFromString(getBaseHex());
            var anim = new System.Windows.Media.Animation.ColorAnimation(
                target,
                new Duration(TimeSpan.FromMilliseconds(160)))
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
            };
            borderBrush.Color = target;
            borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        };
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

    private static void ApplyShimmer(TextBlock tb)
    {
        var tx = new TranslateTransform(-1, 0);
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new((Color)ColorConverter.ConvertFromString("#8FB2D9"), 0.0),
                new((Color)ColorConverter.ConvertFromString("#FFFFFF"), 0.5),
                new((Color)ColorConverter.ConvertFromString("#8FB2D9"), 1.0)
            },
            new Point(0, 0), new Point(1, 0))
        {
            RelativeTransform = tx
        };
        tb.Foreground = brush;
        tb.Loaded += (_, _) =>
        {
            var anim = new System.Windows.Media.Animation.DoubleAnimation(-1.0, 1.0, new Duration(TimeSpan.FromMilliseconds(1100)))
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            tx.BeginAnimation(TranslateTransform.XProperty, anim);
        };
    }
}
