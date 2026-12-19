// Twenty-three animated thinking indicators and their Settings preview controls.
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace LocalModelChat.Chat;

public sealed class ThinkingPattern
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public int Period { get; init; }
    public int[] Offsets { get; init; } = [0, 0, 0];
    public bool Triangle { get; init; }
    public bool LinearAngle { get; init; }
    public bool OpposeCenter { get; init; }
    public bool Text { get; init; }
    public bool Custom { get; init; }
    public double[] X { get; init; }
    public double[] Y { get; init; }
    public double[] Scale { get; init; }
    public double[] Opacity { get; init; }
    public double[] Angle { get; init; }
    public double[] Tint { get; init; }
}

public sealed class ThinkingDot
{
    public Ellipse Shape { get; init; }
    public ScaleTransform Scale { get; init; }
    public TranslateTransform Move { get; init; }
    public SolidColorBrush Ink { get; init; }
}

public sealed class ThinkingView
{
    public StackPanel Root { get; init; }
    public Canvas Stage { get; init; }
    public RotateTransform Angle { get; init; }
    public ThinkingDot[] Dots { get; init; }
    public TextBlock Label { get; init; }
    public TranslateTransform Sweep { get; init; }
    public bool IsCustom { get; set; }
}

public static class ThinkingPatterns
{
    public static readonly ThinkingPattern[] All =
    [
        new() { Id = "tap", Name = "Finger taps", Detail = "Three uneven double taps", Period = 1050, Offsets = [0, 82, 185], Y = [0, 0, 115, -5, 220, 1, 295, -2, 405, 0], Tint = [0, 0, 115, 1, 390, 0] },
        new() { Id = "wave", Name = "Wave", Detail = "A rise and fall across the row", Period = 930, Offsets = [0, 118, 248], Y = [0, 0, 185, -5, 400, 3, 635, 0], Tint = [0, 0, 185, 0.75, 580, 0] },
        new() { Id = "pulse", Name = "Pulse", Detail = "A quick swell from left to right", Period = 880, Offsets = [0, 108, 225], Scale = [0, 1, 140, 1.26, 325, 1], Tint = [0, 0, 140, 1, 330, 0], Opacity = [0, 0.67, 140, 1, 325, 0.67] },
        new() { Id = "orbit", Name = "Orbit", Detail = "A rotating triangle of three dots", Period = 1550, Offsets = [0, 125, 260], Triangle = true, Angle = [0, 0, 1550, 360], LinearAngle = true, Tint = [0, 0, 290, 0.74, 625, 0] },
        new() { Id = "rock", Name = "Pendulum", Detail = "The row rocks gently back and forth", Period = 1100, Offsets = [0, 64, 140], Angle = [0, 0, 275, -21, 825, 21, 1100, 0], Tint = [0, 0, 275, 0.7, 690, 0] },
        new() { Id = "slide", Name = "Slide", Detail = "A short horizontal sweep", Period = 940, Offsets = [0, 62, 151], X = [0, 0, 215, 2.5, 480, -2.5, 710, 0], Tint = [0, 0, 215, 0.76, 610, 0] },
        new() { Id = "ripple", Name = "Ripple", Detail = "A pulse from the center outward", Period = 1060, Offsets = [132, 0, 132], Scale = [0, 0.89, 170, 1.21, 495, 0.89], Tint = [0, 0, 170, 1, 490, 0] },
        new() { Id = "seesaw", Name = "Seesaw", Detail = "The center and edges move in opposition", Period = 920, Offsets = [0, 28, 0], OpposeCenter = true, Y = [0, 0, 255, -4, 640, 4, 920, 0], Tint = [0, 0, 255, 0.7, 680, 0] },
        new() { Id = "breathe", Name = "Breathe", Detail = "The dots brighten and expand together", Period = 1450, Offsets = [0, 0, 0], Scale = [0, 0.88, 610, 1.17, 1450, 0.88], Opacity = [0, 0.57, 610, 1, 1450, 0.57], Tint = [0, 0, 610, 0.8, 1450, 0] },
        new() { Id = "shimmer", Name = "Thinking shimmer", Detail = "A highlight travels across the dots and text", Period = 1500, Offsets = [0, 82, 201], Text = true, Tint = [0, 0, 240, 1, 600, 0] },
        new() { Id = "eq", Name = "Equalizer", Detail = "Five bars bouncing out of sync", Custom = true },
        new() { Id = "cradle", Name = "Newton's cradle", Detail = "Outer spheres swing and pass momentum", Custom = true },
        new() { Id = "helix", Name = "DNA helix", Detail = "Two counter-phased strands twist smoothly", Custom = true },
        new() { Id = "radar", Name = "Radar sweep", Detail = "Rotating scanner beam with a target blip", Custom = true },
        new() { Id = "sonar", Name = "Sonar ping", Detail = "Concentric rings radiating from a core", Custom = true },
        new() { Id = "diamond", Name = "Flip tile", Detail = "A tilted square flipping in perspective", Custom = true },
        new() { Id = "comet", Name = "Comet arc", Detail = "Dual counter-rotating spinner arcs", Custom = true },
        new() { Id = "grid", Name = "Matrix grid", Detail = "A diagonal wave across a 3x3 cube grid", Custom = true },
        new() { Id = "hourglass", Name = "Hourglass", Detail = "Sand drains and the frame flips cleanly", Custom = true },
        new() { Id = "gyro", Name = "3D gyroscope", Detail = "Tilted orbital rings around a pulsing core", Custom = true },
        new() { Id = "material", Name = "Material spinner", Detail = "Smooth rotating ring with a breathing arc", Custom = true },
        new() { Id = "compose", Name = "Material expressive", Detail = "Jetpack Compose style snap-chase ring", Custom = true },
        new() { Id = "classic", Name = "Classic radial", Detail = "Twelve radial ticks fading in sequence", Custom = true }
    ];

    private static readonly Color Accent = (Color)ColorConverter.ConvertFromString("#77B9FE");

    public static ThinkingPattern Get(string id)
    {
        if (string.Equals(id, "infinity", StringComparison.OrdinalIgnoreCase)) id = "gyro";
        return All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];
    }

    public static ThinkingView CreateView()
    {
        var root = new StackPanel { Orientation = Orientation.Horizontal };
        var angle = new RotateTransform();
        var stage = new Canvas { Width = 33, Height = 24, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = angle };
        root.Children.Add(stage);

        var dots = new ThinkingDot[3];
        for (var i = 0; i < 3; i++)
        {
            var scale = new ScaleTransform();
            var move = new TranslateTransform();
            var tg = new TransformGroup();
            tg.Children.Add(scale);
            tg.Children.Add(move);
            var ink = new SolidColorBrush(Tint(0.08));
            var shape = new Ellipse { Width = 7, Height = 7, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = tg, Fill = ink };
            Canvas.SetLeft(shape, 3 + 10 * i);
            Canvas.SetTop(shape, 8.5);
            stage.Children.Add(shape);
            dots[i] = new ThinkingDot { Shape = shape, Scale = scale, Move = move, Ink = ink };
        }

        var sweep = new TranslateTransform();
        var shine = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5), RelativeTransform = sweep };
        shine.GradientStops.Add(new GradientStop(Tint(0.1), 0.25));
        shine.GradientStops.Add(new GradientStop(Tint(0.68), 0.5));
        shine.GradientStops.Add(new GradientStop(Tint(0.1), 0.75));

        var lbl = new TextBlock
        {
            Text = "Thinking",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            FontSize = 12,
            Foreground = shine
        };
        root.Children.Add(lbl);
        return new ThinkingView { Root = root, Stage = stage, Angle = angle, Dots = dots, Label = lbl, Sweep = sweep };
    }

    public static void Apply(ThinkingView view, ThinkingPattern pat, bool playing)
    {
        var anim = playing && SystemParameters.ClientAreaAnimation;
        if (pat.Custom)
        {
            view.IsCustom = true;
            view.Label.Visibility = Visibility.Collapsed;
            view.Angle.BeginAnimation(RotateTransform.AngleProperty, null);
            view.Angle.Angle = 0;
            view.Sweep.BeginAnimation(TranslateTransform.XProperty, null);
            CustomThinkingPatterns.Build(view.Stage, pat.Id, anim);
            return;
        }
        if (view.IsCustom)
        {
            view.IsCustom = false;
            view.Stage.Children.Clear();
            view.Stage.Width = 33;
            view.Stage.Height = 24;
            foreach (var d in view.Dots) view.Stage.Children.Add(d.Shape);
        }
        view.Label.Visibility = pat.Text ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < view.Dots.Length; i++)
        {
            var d = view.Dots[i];
            var left = 3.0 + 10.0 * i;
            var top = 8.5;
            if (pat.Triangle)
            {
                var theta = 2 * Math.PI * i / 3.0 - Math.PI / 2.0;
                left = 13 + 8 * Math.Cos(theta);
                top = 8.5 + 8 * Math.Sin(theta);
            }
            Canvas.SetLeft(d.Shape, left);
            Canvas.SetTop(d.Shape, top);
            var delay = pat.Offsets[i];
            var dir = pat.OpposeCenter && i == 1 ? -1.0 : 1.0;

            SetTrack(d.Move, TranslateTransform.XProperty, anim ? pat.X : null, pat.Period, delay);
            SetTrack(d.Move, TranslateTransform.YProperty, anim ? pat.Y : null, pat.Period, delay, dir);
            SetTrack(d.Scale, ScaleTransform.ScaleXProperty, anim ? pat.Scale : null, pat.Period, delay);
            SetTrack(d.Scale, ScaleTransform.ScaleYProperty, anim ? pat.Scale : null, pat.Period, delay);
            SetTrack(d.Shape, UIElement.OpacityProperty, anim ? pat.Opacity : null, pat.Period, delay);
            SetColorTrack(d.Ink, anim ? pat.Tint : null, pat.Period, delay);
        }
        SetTrack(view.Angle, RotateTransform.AngleProperty, anim ? pat.Angle : null, pat.Period, 0, 1, pat.LinearAngle);
        SetTrack(view.Sweep, TranslateTransform.XProperty, anim && pat.Text ? [0, -0.95, 1050, 0.95] : null, pat.Period, 0, 1, true);
    }

    public static ListBoxItem CreatePreviewItem(ThinkingPattern pat)
    {
        var view = CreateView();
        var preview = new Border
        {
            Background = MarkdownParser.GetBrush("#172434"),
            CornerRadius = new CornerRadius(6),
            Width = 130,
            Height = 32,
            Margin = new Thickness(10, 0, 0, 0),
            Child = view.Root
        };
        view.Root.HorizontalAlignment = HorizontalAlignment.Center;
        view.Root.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(preview, Dock.Right);

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = pat.Name, FontWeight = FontWeights.SemiBold });
        labels.Children.Add(new TextBlock { Text = pat.Detail, Foreground = MarkdownParser.GetBrush("#ACB9CA"), FontSize = 12 });

        var row = new DockPanel();
        row.Children.Add(preview);
        row.Children.Add(labels);

        var item = new ListBoxItem { Content = row, Tag = (Pattern: pat, View: view) };
        AutomationProperties.SetName(item, pat.Name);
        Apply(view, pat, false);
        item.IsVisibleChanged += (s, _) =>
        {
            var li = (ListBoxItem)s;
            var tag = ((ThinkingPattern Pattern, ThinkingView View))li.Tag;
            Apply(tag.View, tag.Pattern, li.IsVisible);
        };
        return item;
    }

    private static void SetTrack(IAnimatable target, DependencyProperty prop, double[] frames, int period, int delay = 0, double dir = 1, bool linear = false)
    {
        if (frames == null) { target.BeginAnimation(prop, null); return; }
        var anim = new DoubleAnimationUsingKeyFrames
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            Duration = new Duration(TimeSpan.FromMilliseconds(period)),
            RepeatBehavior = RepeatBehavior.Forever
        };
        var ease = new KeySpline(0.77, 0, 0.175, 1);
        for (var i = 0; i < frames.Length; i += 2)
        {
            var kt = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frames[i]));
            var v = frames[i + 1] * dir;
            anim.KeyFrames.Add(linear ? new LinearDoubleKeyFrame(v, kt) : new SplineDoubleKeyFrame(v, kt, ease));
        }
        target.BeginAnimation(prop, anim);
    }

    private static void SetColorTrack(SolidColorBrush brush, double[] frames, int period, int delay)
    {
        if (frames == null) { brush.BeginAnimation(SolidColorBrush.ColorProperty, null); return; }
        var anim = new ColorAnimationUsingKeyFrames
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            Duration = new Duration(TimeSpan.FromMilliseconds(period)),
            RepeatBehavior = RepeatBehavior.Forever
        };
        for (var i = 0; i < frames.Length; i += 2)
        {
            var kt = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frames[i]));
            anim.KeyFrames.Add(new LinearColorKeyFrame(Tint(0.08 + 0.47 * frames[i + 1]), kt));
        }
        brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }

    private static Color Tint(double amt) => Color.FromRgb(
        (byte)(Accent.R + (255 - Accent.R) * amt),
        (byte)(Accent.G + (255 - Accent.G) * amt),
        (byte)(Accent.B + (255 - Accent.B) * amt));
}
