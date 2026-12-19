// Custom-geometry thinking animations (equalizer, cradle, helix, radar, 3D gyro, Material, Compose, Classic).
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace LocalModelChat.Chat;

internal static class CustomThinkingPatterns
{
    public const double StageWidth = 48.0;
    public const double StageHeight = 24.0;

    private static readonly Color Accent = (Color)ColorConverter.ConvertFromString("#77B9FE");
    private static readonly Color Track = Color.FromArgb(65, 119, 185, 254);

    public static bool Build(Canvas stage, string id, bool anim)
    {
        stage.Children.Clear();
        stage.Width = StageWidth;
        stage.Height = StageHeight;

        switch (id)
        {
            case "eq": BuildEqualizer(stage, anim); return true;
            case "cradle": BuildCradle(stage, anim); return true;
            case "helix": BuildHelix(stage, anim); return true;
            case "radar": BuildRadar(stage, anim); return true;
            case "sonar": BuildSonar(stage, anim); return true;
            case "diamond": BuildDiamond(stage, anim); return true;
            case "comet": BuildComet(stage, anim); return true;
            case "grid": BuildGrid(stage, anim); return true;
            case "hourglass": BuildHourglass(stage, anim); return true;
            case "gyro": BuildGyro(stage, anim); return true;
            case "material": BuildMaterial(stage, anim); return true;
            case "compose": BuildCompose(stage, anim); return true;
            case "classic": BuildClassic(stage, anim); return true;
            default: return false;
        }
    }

    private static void BuildEqualizer(Canvas c, bool anim)
    {
        int[] periods = [680, 540, 620, 490, 730];
        int[] delays = [0, 120, 240, 90, 180];
        double[] lows = [0.28, 0.42, 0.25, 0.48, 0.32];
        double[] highs = [0.95, 0.85, 1.0, 0.78, 0.9];
        for (var i = 0; i < 5; i++)
        {
            var sy = new ScaleTransform(1, lows[i] + 0.35 * (i % 2));
            var bar = new Rectangle
            {
                Width = 3.5,
                Height = 16,
                RadiusX = 1.75,
                RadiusY = 1.75,
                Fill = Brush(0.15 + 0.1 * (i % 3)),
                RenderTransformOrigin = new Point(0.5, 1.0),
                RenderTransform = sy
            };
            Canvas.SetLeft(bar, 11 + i * 6.0);
            Canvas.SetTop(bar, 4);
            c.Children.Add(bar);
            if (anim) Loop(sy, ScaleTransform.ScaleYProperty, lows[i], highs[i], periods[i], delays[i], autoReverse: true, ease: true);
        }
    }

    private static void BuildCradle(Canvas c, bool anim)
    {
        var bar = new Rectangle { Width = 30, Height = 1.5, RadiusX = 0.75, Fill = new SolidColorBrush(Track) };
        Canvas.SetLeft(bar, 9);
        Canvas.SetTop(bar, 2);
        c.Children.Add(bar);

        for (var i = 0; i < 4; i++)
        {
            var rot = new RotateTransform(0);
            var arm = new Canvas { Width = 6, Height = 17, RenderTransformOrigin = new Point(0.5, 0), RenderTransform = rot };
            var cord = new Line { X1 = 3, Y1 = 0, X2 = 3, Y2 = 12, Stroke = new SolidColorBrush(Track), StrokeThickness = 1 };
            var ball = new Ellipse { Width = 6, Height = 6, Fill = Brush(i is 0 or 3 ? 0.45 : 0.12) };
            Canvas.SetLeft(ball, 0);
            Canvas.SetTop(ball, 11.5);
            arm.Children.Add(cord);
            arm.Children.Add(ball);
            Canvas.SetLeft(arm, 11.5 + i * 6.3);
            Canvas.SetTop(arm, 2.5);
            c.Children.Add(arm);

            if (!anim) continue;
            if (i == 0)
                Keys(rot, RotateTransform.AngleProperty, 1200, [0, 0, 260, 32, 540, 0, 1200, 0]);
            else if (i == 3)
                Keys(rot, RotateTransform.AngleProperty, 1200, [0, 0, 560, 0, 820, -32, 1100, 0, 1200, 0]);
        }
    }

    private static void BuildHelix(Canvas c, bool anim)
    {
        const int pairs = 6;
        for (var i = 0; i < pairs; i++)
        {
            var x = 8.5 + i * 6.0;
            var delay = i * 115;
            for (var strand = 0; strand < 2; strand++)
            {
                var mv = new TranslateTransform(0, strand == 0 ? -4.5 : 4.5);
                var sc = new ScaleTransform(strand == 0 ? 1.0 : 0.68, strand == 0 ? 1.0 : 0.68);
                var tg = new TransformGroup();
                tg.Children.Add(sc);
                tg.Children.Add(mv);
                var dot = new Ellipse
                {
                    Width = 4.5,
                    Height = 4.5,
                    Fill = Brush(strand == 0 ? 0.55 : 0.05),
                    Opacity = strand == 0 ? 1.0 : 0.45,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = tg
                };
                Canvas.SetLeft(dot, x);
                Canvas.SetTop(dot, 9.75);
                c.Children.Add(dot);
                if (!anim) continue;
                var d = delay + strand * 550;
                Keys(mv, TranslateTransform.YProperty, 1100, [0, -5.5, 550, 5.5, 1100, -5.5], d);
                Keys(sc, ScaleTransform.ScaleXProperty, 1100, [0, 0.9, 275, 1.12, 550, 0.9, 825, 0.58, 1100, 0.9], d);
                Keys(sc, ScaleTransform.ScaleYProperty, 1100, [0, 0.9, 275, 1.12, 550, 0.9, 825, 0.58, 1100, 0.9], d);
                Keys(dot, UIElement.OpacityProperty, 1100, [0, 0.72, 275, 1.0, 550, 0.72, 825, 0.3, 1100, 0.72], d);
            }
        }
    }

    private static void BuildRadar(Canvas c, bool anim)
    {
        var outer = new Ellipse { Width = 20, Height = 20, Stroke = new SolidColorBrush(Track), StrokeThickness = 1 };
        Canvas.SetLeft(outer, 14);
        Canvas.SetTop(outer, 2);
        c.Children.Add(outer);

        var inner = new Ellipse { Width = 10, Height = 10, Stroke = new SolidColorBrush(Color.FromArgb(40, 119, 185, 254)), StrokeThickness = 1 };
        Canvas.SetLeft(inner, 19);
        Canvas.SetTop(inner, 7);
        c.Children.Add(inner);

        var rot = new RotateTransform(0, 10, 10);
        var sweep = new Grid { Width = 20, Height = 20, RenderTransform = rot };
        sweep.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 10,10 L 10,0 A 10,10 0 0 1 18.66,5 Z"),
            Fill = new SolidColorBrush(Color.FromArgb(95, 119, 185, 254))
        });
        sweep.Children.Add(new Line { X1 = 10, Y1 = 10, X2 = 10, Y2 = 0.5, Stroke = Brush(0.55), StrokeThickness = 1.4, StrokeEndLineCap = PenLineCap.Round });
        Canvas.SetLeft(sweep, 14);
        Canvas.SetTop(sweep, 2);
        c.Children.Add(sweep);

        var blip = new Ellipse { Width = 3.2, Height = 3.2, Fill = Brush(0.75), Opacity = 0.85 };
        Canvas.SetLeft(blip, 26.5);
        Canvas.SetTop(blip, 7);
        c.Children.Add(blip);

        var center = new Ellipse { Width = 2.6, Height = 2.6, Fill = Brush(0.6) };
        Canvas.SetLeft(center, 22.7);
        Canvas.SetTop(center, 10.7);
        c.Children.Add(center);

        if (!anim) return;
        LinearLoop(rot, RotateTransform.AngleProperty, 0, 360, 1600);
        Keys(blip, UIElement.OpacityProperty, 1600, [0, 0.1, 200, 1.0, 750, 0.12, 1600, 0.1]);
    }

    private static void BuildSonar(Canvas c, bool anim)
    {
        for (var i = 0; i < 2; i++)
        {
            var sc = new ScaleTransform(anim ? 0.25 : (i == 0 ? 0.65 : 1.0), anim ? 0.25 : (i == 0 ? 0.65 : 1.0));
            var ring = new Ellipse
            {
                Width = 20,
                Height = 20,
                Stroke = Brush(0.35),
                StrokeThickness = 1.5,
                Opacity = anim ? 0 : (i == 0 ? 0.85 : 0.35),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = sc
            };
            Canvas.SetLeft(ring, 14);
            Canvas.SetTop(ring, 2);
            c.Children.Add(ring);
            if (!anim) continue;
            var d = i * 700;
            Keys(sc, ScaleTransform.ScaleXProperty, 1400, [0, 0.22, 1400, 1.15], d, linear: true);
            Keys(sc, ScaleTransform.ScaleYProperty, 1400, [0, 0.22, 1400, 1.15], d, linear: true);
            Keys(ring, UIElement.OpacityProperty, 1400, [0, 0.9, 1000, 0.3, 1400, 0.0], d, linear: true);
        }
        var core = new Ellipse { Width = 5.5, Height = 5.5, Fill = Brush(0.6) };
        Canvas.SetLeft(core, 21.25);
        Canvas.SetTop(core, 9.25);
        c.Children.Add(core);
    }

    private static void BuildDiamond(Canvas c, bool anim)
    {
        var sc = new ScaleTransform(1, 1);
        var rot = new RotateTransform(45);
        var tg = new TransformGroup();
        tg.Children.Add(sc);
        tg.Children.Add(rot);
        var tile = new Rectangle
        {
            Width = 11,
            Height = 11,
            RadiusX = 2.2,
            RadiusY = 2.2,
            Fill = Brush(0.28),
            Stroke = Brush(0.6),
            StrokeThickness = 1,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = tg
        };
        Canvas.SetLeft(tile, 18.5);
        Canvas.SetTop(tile, 6.5);
        c.Children.Add(tile);
        if (!anim) return;
        Keys(sc, ScaleTransform.ScaleXProperty, 1500, [0, 1, 350, 0.05, 700, -1, 1050, 0.05, 1400, 1, 1500, 1]);
        Keys(rot, RotateTransform.AngleProperty, 1500, [0, 45, 700, 135, 1400, 225, 1500, 225]);
    }

    private static void BuildComet(Canvas c, bool anim)
    {
        var track = new Ellipse { Width = 19, Height = 19, Stroke = new SolidColorBrush(Track), StrokeThickness = 1.6 };
        Canvas.SetLeft(track, 14.5);
        Canvas.SetTop(track, 2.5);
        c.Children.Add(track);

        var outerRot = new RotateTransform(0, 9.5, 9.5);
        var outer = new System.Windows.Shapes.Path
        {
            Width = 19,
            Height = 19,
            Data = Geometry.Parse("M 9.5,1 A 8.5,8.5 0 0 1 17.8,11.2"),
            Stroke = Brush(0.55),
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = outerRot
        };
        Canvas.SetLeft(outer, 14.5);
        Canvas.SetTop(outer, 2.5);
        c.Children.Add(outer);

        var innerRot = new RotateTransform(180, 5.5, 5.5);
        var inner = new System.Windows.Shapes.Path
        {
            Width = 11,
            Height = 11,
            Data = Geometry.Parse("M 5.5,1 A 4.5,4.5 0 0 1 10,5.5"),
            Stroke = Brush(0.15),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = innerRot
        };
        Canvas.SetLeft(inner, 18.5);
        Canvas.SetTop(inner, 6.5);
        c.Children.Add(inner);

        if (!anim) return;
        LinearLoop(outerRot, RotateTransform.AngleProperty, 0, 360, 880);
        LinearLoop(innerRot, RotateTransform.AngleProperty, 360, 0, 1280);
    }

    private static void BuildGrid(Canvas c, bool anim)
    {
        for (var r = 0; r < 3; r++)
        {
            for (var col = 0; col < 3; col++)
            {
                var sc = new ScaleTransform(1, 1);
                var sq = new Rectangle
                {
                    Width = 4,
                    Height = 4,
                    RadiusX = 1,
                    RadiusY = 1,
                    SnapsToDevicePixels = true,
                    Fill = Brush(0.2 + 0.12 * ((r + col) % 3)),
                    Opacity = anim ? 0.35 : 0.4 + 0.2 * ((r + col) % 3),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = sc
                };
                Canvas.SetLeft(sq, 16 + col * 6);
                Canvas.SetTop(sq, 4 + r * 6);
                c.Children.Add(sq);
                if (!anim) continue;
                var d = (r + (2 - col)) * 110;
                Keys(sc, ScaleTransform.ScaleXProperty, 1100, [0, 1, 220, 0.35, 480, 1, 1100, 1], d);
                Keys(sc, ScaleTransform.ScaleYProperty, 1100, [0, 1, 220, 0.35, 480, 1, 1100, 1], d);
                Keys(sq, UIElement.OpacityProperty, 1100, [0, 1.0, 220, 0.25, 480, 0.9, 1100, 0.9], d);
            }
        }
    }

    private static void BuildHourglass(Canvas c, bool anim)
    {
        var rot = new RotateTransform(0, 7, 9);
        var holder = new Canvas { Width = 14, Height = 18, RenderTransform = rot };
        holder.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 1,1 L 13,1 L 7,9 L 13,17 L 1,17 L 7,9 Z"),
            Stroke = Brush(0.45),
            StrokeThickness = 1.4,
            StrokeLineJoin = PenLineJoin.Round
        });
        var topSand = new Polygon { Points = [new Point(3.2, 2.8), new Point(10.8, 2.8), new Point(7, 7.6)], Fill = Brush(0.55) };
        var botSand = new Polygon { Points = [new Point(7, 11.2), new Point(10.8, 15.5), new Point(3.2, 15.5)], Fill = Brush(0.35), Opacity = anim ? 0.2 : 0.75 };
        holder.Children.Add(topSand);
        holder.Children.Add(botSand);
        Canvas.SetLeft(holder, 17);
        Canvas.SetTop(holder, 3);
        c.Children.Add(holder);

        if (!anim) return;
        Keys(topSand, UIElement.OpacityProperty, 1600, [0, 1, 750, 0.15, 1150, 0.15, 1600, 1]);
        Keys(botSand, UIElement.OpacityProperty, 1600, [0, 0.15, 750, 1, 1150, 1, 1600, 0.15]);
        Keys(rot, RotateTransform.AngleProperty, 1600, [0, 0, 820, 0, 1180, 180, 1600, 180]);
    }

    private static void BuildGyro(Canvas c, bool anim)
    {
        // Pure affine-transformed tilted planes keep the 3D orbital motion sub-pixel smooth on GPU.
        (double Tilt, int SpeedMs, double StartDeg, double TintAmt, double Squeeze)[] planes =
        [
            (32, 1450, 20, 0.65, 0.40),
            (-32, 1850, 200, 0.28, 0.40)
        ];

        foreach (var (tilt, ms, start, tint, squeeze) in planes)
        {
            var planeTg = new TransformGroup();
            planeTg.Children.Add(new ScaleTransform(1.0, squeeze));
            planeTg.Children.Add(new RotateTransform(tilt));
            var plane = new Canvas { Width = 26, Height = 26, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = planeTg };

            var ring = new Ellipse { Width = 24, Height = 24, Stroke = new SolidColorBrush(Track), StrokeThickness = 1.6 };
            Canvas.SetLeft(ring, 1);
            Canvas.SetTop(ring, 1);
            plane.Children.Add(ring);

            var spin = new RotateTransform(start, 13, 13);
            var arm = new Canvas { Width = 26, Height = 26, RenderTransform = spin };
            var bead = new Ellipse { Width = 5.4, Height = 5.4, Fill = Brush(tint) };
            Canvas.SetLeft(bead, 10.3);
            Canvas.SetTop(bead, -1.7);
            arm.Children.Add(bead);
            plane.Children.Add(arm);

            Canvas.SetLeft(plane, 11);
            Canvas.SetTop(plane, -1);
            c.Children.Add(plane);

            if (anim) LinearLoop(spin, RotateTransform.AngleProperty, start, start + 360, ms);
        }

        // Subtle tilted vertical flip ring for extra 3D depth.
        var flipSc = new ScaleTransform(1.0, 1.0);
        var flipRing = new Ellipse
        {
            Width = 18,
            Height = 18,
            Stroke = new SolidColorBrush(Color.FromArgb(48, 119, 185, 254)),
            StrokeThickness = 1.0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = flipSc
        };
        Canvas.SetLeft(flipRing, 15);
        Canvas.SetTop(flipRing, 3);
        c.Children.Add(flipRing);
        if (anim) Keys(flipSc, ScaleTransform.ScaleXProperty, 2200, [0, 1.0, 550, 0.12, 1100, -1.0, 1650, 0.12, 2200, 1.0]);

        var coreSc = new ScaleTransform(1, 1);
        var core = new Ellipse
        {
            Width = 5.5,
            Height = 5.5,
            Fill = Brush(0.7),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = coreSc
        };
        Canvas.SetLeft(core, 21.25);
        Canvas.SetTop(core, 9.25);
        c.Children.Add(core);
        if (anim)
        {
            Loop(coreSc, ScaleTransform.ScaleXProperty, 0.85, 1.18, 900, autoReverse: true, ease: true);
            Loop(coreSc, ScaleTransform.ScaleYProperty, 0.85, 1.18, 900, autoReverse: true, ease: true);
        }
    }

    private static void BuildMaterial(Canvas c, bool anim)
    {
        // Classic Material indeterminate ring (no track, continuous rotation + breathing arc dash offset).
        const double d = 18.0;
        const double st = 2.0;
        var circUnits = Math.PI * (d - st) / st;
        var rot = new RotateTransform(0, d / 2, d / 2);
        var ring = new Ellipse
        {
            Width = d,
            Height = d,
            Stroke = Brush(0.55),
            StrokeThickness = st,
            StrokeDashCap = PenLineCap.Round,
            StrokeDashArray = [circUnits * 0.42, circUnits],
            StrokeDashOffset = 0,
            RenderTransform = rot
        };
        Canvas.SetLeft(ring, 15);
        Canvas.SetTop(ring, 3);
        c.Children.Add(ring);
        if (!anim) return;

        LinearLoop(rot, RotateTransform.AngleProperty, 0, 360, 1568);
        var dash = new DoubleAnimationUsingKeyFrames { Duration = new Duration(TimeSpan.FromMilliseconds(1400)), RepeatBehavior = RepeatBehavior.Forever };
        var ease = new KeySpline(0.4, 0, 0.2, 1);
        dash.KeyFrames.Add(new SplineDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero), ease));
        dash.KeyFrames.Add(new SplineDoubleKeyFrame(-circUnits * 0.35, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(700)), ease));
        dash.KeyFrames.Add(new SplineDoubleKeyFrame(-circUnits, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400)), ease));
        ring.BeginAnimation(Shape.StrokeDashOffsetProperty, dash);
    }

    private static void BuildCompose(Canvas c, bool anim)
    {
        // Jetpack Compose CircularProgressIndicator style: crisp track + fast snap-grow/shrink head/tail arc.
        const double d = 18.0;
        const double st = 2.4;
        var track = new Ellipse { Width = d, Height = d, Stroke = new SolidColorBrush(Color.FromArgb(46, 119, 185, 254)), StrokeThickness = st };
        Canvas.SetLeft(track, 15);
        Canvas.SetTop(track, 3);
        c.Children.Add(track);

        var circ = Math.PI * (d - st) / st;
        var outerRot = new RotateTransform(0, d / 2, d / 2);
        var holder = new Canvas { Width = d, Height = d, RenderTransform = outerRot };

        var headRot = new RotateTransform(0, d / 2, d / 2);
        var arc = new Ellipse
        {
            Width = d,
            Height = d,
            Stroke = Brush(0.65),
            StrokeThickness = st,
            StrokeDashCap = PenLineCap.Round,
            StrokeDashArray = [circ * 0.62, circ],
            StrokeDashOffset = 0,
            RenderTransform = headRot
        };
        holder.Children.Add(arc);
        Canvas.SetLeft(holder, 15);
        Canvas.SetTop(holder, 3);
        c.Children.Add(holder);

        if (!anim) return;
        LinearLoop(outerRot, RotateTransform.AngleProperty, 0, 360, 1332);
        var ease = new KeySpline(0.4, 0, 0.2, 1);
        var stepRot = new DoubleAnimationUsingKeyFrames { Duration = new Duration(TimeSpan.FromMilliseconds(1332)), RepeatBehavior = RepeatBehavior.Forever };
        stepRot.KeyFrames.Add(new SplineDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero), ease));
        stepRot.KeyFrames.Add(new SplineDoubleKeyFrame(290, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(666)), ease));
        stepRot.KeyFrames.Add(new SplineDoubleKeyFrame(580, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1332)), ease));
        headRot.BeginAnimation(RotateTransform.AngleProperty, stepRot);

        var dash = new DoubleAnimationUsingKeyFrames { Duration = new Duration(TimeSpan.FromMilliseconds(1332)), RepeatBehavior = RepeatBehavior.Forever };
        dash.KeyFrames.Add(new SplineDoubleKeyFrame(circ * 0.50, KeyTime.FromTimeSpan(TimeSpan.Zero), ease));
        dash.KeyFrames.Add(new SplineDoubleKeyFrame(-circ * 0.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(666)), ease));
        dash.KeyFrames.Add(new SplineDoubleKeyFrame(circ * 0.50, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1332)), ease));
        arc.BeginAnimation(Shape.StrokeDashOffsetProperty, dash);
    }

    private static void BuildClassic(Canvas c, bool anim)
    {
        // Port of the 12-tick Classic radial spinner (30deg step, linear fade 1.0 -> 0.15 over 1200ms).
        const int count = 12;
        const int ms = 1200;
        const double barW = 4.6;
        const double barH = 1.6;
        for (var i = 0; i < count; i++)
        {
            var tg = new TransformGroup();
            tg.Children.Add(new TranslateTransform(6.7, 0));
            tg.Children.Add(new RotateTransform(i * 30.0));
            var bar = new Rectangle
            {
                Width = barW,
                Height = barH,
                RadiusX = 0.8,
                RadiusY = 0.8,
                Fill = Brush(0.55),
                Opacity = anim ? 1.0 : 0.15 + 0.85 * ((i + 1.0) / count),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = tg
            };
            Canvas.SetLeft(bar, 24.0 - barW / 2.0);
            Canvas.SetTop(bar, 12.0 - barH / 2.0);
            c.Children.Add(bar);

            if (!anim) continue;
            var fade = new DoubleAnimation(1.0, 0.15, new Duration(TimeSpan.FromMilliseconds(ms)))
            {
                BeginTime = TimeSpan.FromMilliseconds(-(ms / (double)count) * (count - i)),
                RepeatBehavior = RepeatBehavior.Forever
            };
            bar.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    private static SolidColorBrush Brush(double amt) => new(Color.FromRgb(
        (byte)(Accent.R + (255 - Accent.R) * amt),
        (byte)(Accent.G + (255 - Accent.G) * amt),
        (byte)(Accent.B + (255 - Accent.B) * amt)));

    private static void Loop(IAnimatable t, DependencyProperty p, double from, double to, int ms, int delay = 0, bool autoReverse = false, bool ease = false)
    {
        var a = new DoubleAnimation(from, to, new Duration(TimeSpan.FromMilliseconds(ms)))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            AutoReverse = autoReverse,
            RepeatBehavior = RepeatBehavior.Forever
        };
        if (ease) a.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
        t.BeginAnimation(p, a);
    }

    private static void LinearLoop(IAnimatable t, DependencyProperty p, double from, double to, int ms) =>
        t.BeginAnimation(p, new DoubleAnimation(from, to, new Duration(TimeSpan.FromMilliseconds(ms))) { RepeatBehavior = RepeatBehavior.Forever });

    private static void Keys(IAnimatable t, DependencyProperty p, int period, double[] frames, int delay = 0, bool linear = false)
    {
        var a = new DoubleAnimationUsingKeyFrames
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            Duration = new Duration(TimeSpan.FromMilliseconds(period)),
            RepeatBehavior = RepeatBehavior.Forever
        };
        var ease = new KeySpline(0.65, 0, 0.35, 1);
        for (var i = 0; i < frames.Length; i += 2)
        {
            var kt = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frames[i]));
            a.KeyFrames.Add(linear ? new LinearDoubleKeyFrame(frames[i + 1], kt) : new SplineDoubleKeyFrame(frames[i + 1], kt, ease));
        }
        t.BeginAnimation(p, a);
    }
}
