// Compact 12-tick iOS-style radial loading spinner for sidebar and inline status use.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace LocalAgenticHydra.Ui.Controls;

public sealed class ClassicSpinner : Canvas
{
    private const int Count = 12;
    private const int DurationMs = 1200;
    private readonly Rectangle[] _bars = new Rectangle[Count];
    private bool _animating;

    public ClassicSpinner()
    {
        Width = 13;
        Height = 13;
        VerticalAlignment = VerticalAlignment.Center;
        SnapsToDevicePixels = false;

        var fill = new SolidColorBrush(Color.FromRgb(0xA9, 0xC8, 0xE9));
        fill.Freeze();

        const double barW = 3.0;
        const double barH = 1.1;
        for (var i = 0; i < Count; i++)
        {
            var tg = new TransformGroup();
            tg.Children.Add(new TranslateTransform(4.2, 0));
            tg.Children.Add(new RotateTransform(i * 30.0));
            var bar = new Rectangle
            {
                Width = barW,
                Height = barH,
                RadiusX = 0.55,
                RadiusY = 0.55,
                Fill = fill,
                Opacity = 0.15 + 0.85 * ((i + 1.0) / Count),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = tg
            };
            SetLeft(bar, 6.5 - barW / 2.0);
            SetTop(bar, 6.5 - barH / 2.0);
            _bars[i] = bar;
            Children.Add(bar);
        }

        IsVisibleChanged += (_, _) => UpdateAnimation();
        Loaded += (_, _) => UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        var shouldRun = IsVisible && IsLoaded;
        if (shouldRun == _animating) return;
        _animating = shouldRun;
        for (var i = 0; i < Count; i++)
        {
            if (shouldRun)
            {
                var fade = new DoubleAnimation(1.0, 0.15, new Duration(TimeSpan.FromMilliseconds(DurationMs)))
                {
                    BeginTime = TimeSpan.FromMilliseconds(-(DurationMs / (double)Count) * (Count - i)),
                    RepeatBehavior = RepeatBehavior.Forever
                };
                _bars[i].BeginAnimation(OpacityProperty, fade);
            }
            else
            {
                _bars[i].BeginAnimation(OpacityProperty, null);
            }
        }
    }
}
