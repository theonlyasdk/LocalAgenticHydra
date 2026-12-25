// Shared visual effects, diff panel, status glyphs, and thought card builder for tool cards.
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using LocalAgenticHydra.Tools;

namespace LocalAgenticHydra.Chat;

internal static class ToolCardEffects
{
    private static readonly HashSet<string> AnimatedToolKeys = new(StringComparer.Ordinal);

    public static void ResetAnimations() => AnimatedToolKeys.Clear();

    public static bool TryMarkAnimated(string key) => AnimatedToolKeys.Add(key);

    public static UIElement BuildDiffPanel(string diff)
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
                Background = bg != null ? MarkdownParser.GetBrush(bg) : Brushes.Transparent,
                Padding = new Thickness(4, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = raw,
                    FontFamily = MarkdownParser.MonoFont,
                    FontSize = 11,
                    Foreground = MarkdownParser.GetBrush(fg),
                    TextWrapping = TextWrapping.NoWrap
                }
            });
        }
        return sp;
    }

    public static System.Windows.Shapes.Path CreateThoughtIcon() => new()
    {
        Data = Geometry.Parse("M9.937 15.5A2 2 0 0 0 8.5 14.063l-6.135-1.582a.5.5 0 0 1 0-.962L8.5 9.936A2 2 0 0 0 9.937 8.5l1.582-6.135a.5.5 0 0 1 .963 0L14.063 8.5A2 2 0 0 0 15.5 9.937l6.135 1.581a.5.5 0 0 1 0 .964L15.5 14.063a2 2 0 0 0-1.437 1.437l-1.582 6.135a.5.5 0 0 1-.963 0z"),
        Stroke = MarkdownParser.GetBrush("#8EA0B5"),
        StrokeThickness = 1.75,
        StrokeLineJoin = PenLineJoin.Round,
        Width = 14,
        Height = 14,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 8, 0)
    };

    public static System.Windows.Documents.BlockUIContainer BuildThoughtCard(string json)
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
            ThoughtProgressHub.TryGetLatest(id, out var latestThought))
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
            Foreground = MarkdownParser.GetBrush("#8EA0B5"),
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
            Foreground = MarkdownParser.GetBrush("#8FA3BA"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            Text = text,
            Visibility = MarkdownParser.ExpandThinking && !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed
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
                        if (MarkdownParser.ExpandThinking && body.Visibility != Visibility.Visible)
                            body.Visibility = Visibility.Visible;
                    }
                    if (done)
                    {
                        label.Foreground = MarkdownParser.GetBrush("#8EA0B5");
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
                ThoughtProgressHub.Updated += OnThought;
                if (ThoughtProgressHub.TryGetLatest(id, out var s))
                    OnThought(id, s.Seconds, s.Text, s.Done);
            };
            panel.Unloaded += (_, _) => ThoughtProgressHub.Updated -= OnThought;
        }

        return new System.Windows.Documents.BlockUIContainer(panel) { Margin = new Thickness(0, 2, 0, 4) };
    }

    public static FrameworkElement BuildToolStatusGlyph(bool isRunning, bool isErr, string dotColor)
    {
        if (isRunning)
        {
            var pulseDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = MarkdownParser.GetBrush(dotColor),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var pulse = new DoubleAnimation(1.0, 0.3, new Duration(TimeSpan.FromMilliseconds(700)))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };
            pulseDot.BeginAnimation(UIElement.OpacityProperty, pulse);
            return pulseDot;
        }
        return new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(isErr ? "M 18 6 L 6 18 M 6 6 L 18 18" : "M 20 6 L 9 17 L 4 12"),
            Stroke = MarkdownParser.GetBrush(dotColor),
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

    public static void ApplyClipReveal(FrameworkElement el, double minHeight = 28)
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
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var anim = new DoubleAnimation(0, targetH, new Duration(TimeSpan.FromMilliseconds(180)))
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

    public static void AttachToolHover(Border box, SolidColorBrush borderBrush, Func<string> getBaseHex)
    {
        box.MouseEnter += (_, _) =>
        {
            var anim = new ColorAnimation(
                (Color)ColorConverter.ConvertFromString("#425B78"),
                new Duration(TimeSpan.FromMilliseconds(120)));
            borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        };
        box.MouseLeave += (_, _) =>
        {
            var target = (Color)ColorConverter.ConvertFromString(getBaseHex());
            var anim = new ColorAnimation(
                target,
                new Duration(TimeSpan.FromMilliseconds(160)))
            {
                FillBehavior = FillBehavior.Stop
            };
            borderBrush.Color = target;
            borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        };
    }

    public static void ApplyShimmer(TextBlock tb)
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
            var anim = new DoubleAnimation(-1.0, 1.0, new Duration(TimeSpan.FromMilliseconds(1100)))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            tx.BeginAnimation(TranslateTransform.XProperty, anim);
        };
    }
}
