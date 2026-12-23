// Shared WPF easing, bubble pop-in, skeleton shimmer, and crossfade animations.
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LocalAgenticHydra.Ui.Helpers;

public static class Animations
{
    private static readonly KeySpline EaseOut = new(0.23, 1, 0.32, 1);

    public static void Ease(IAnimatable target, DependencyProperty prop, double from, double to, int ms = 150)
    {
        if (target is DependencyObject dobj) dobj.SetValue(prop, to);
        DoubleAnimationUsingKeyFrames anim = null;
        if (SystemParameters.ClientAreaAnimation)
        {
            anim = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), EaseOut));
        }
        target.BeginAnimation(prop, anim);
    }

    public static void FadeIn(UIElement el, int ms = 240)
    {
        if (el == null) return;
        el.Visibility = Visibility.Visible;
        if (!SystemParameters.ClientAreaAnimation)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Opacity = 1.0;
            return;
        }
        var from = el.Opacity < 0.99 ? el.Opacity : 0.0;
        var anim = new DoubleAnimation(from, 1.0, new Duration(TimeSpan.FromMilliseconds(ms)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        el.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    public static void FadeOutCollapse(FrameworkElement el, int ms = 240, Action onDone = null)
    {
        if (el == null || el.Visibility == Visibility.Collapsed) return;
        if (Equals(el.Tag, "FadingOut")) return;
        if (!SystemParameters.ClientAreaAnimation)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Visibility = Visibility.Collapsed;
            el.Opacity = 1.0;
            onDone?.Invoke();
            return;
        }
        el.Tag = "FadingOut";
        var anim = new DoubleAnimation(el.Opacity, 0.0, new Duration(TimeSpan.FromMilliseconds(ms)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            if (!Equals(el.Tag, "FadingOut")) return;
            el.Tag = null;
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Visibility = Visibility.Collapsed;
            el.Opacity = 1.0;
            onDone?.Invoke();
        };
        el.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    public static void ShowSkeleton(FrameworkElement skel)
    {
        if (skel == null) return;
        skel.Tag = null;
        skel.BeginAnimation(UIElement.OpacityProperty, null);
        skel.Opacity = 1.0;
        skel.Visibility = Visibility.Visible;
    }

    public static void Crossfade(FrameworkElement skeleton, UIElement content, int ms = 240, Action onDone = null)
    {
        FadeOutCollapse(skeleton, ms, onDone);
        if (content != null) FadeIn(content, ms);
    }

    public static void BubblePop(FrameworkElement bubble, bool fromRight)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var scale = new ScaleTransform();
        bubble.RenderTransform = scale;
        bubble.RenderTransformOrigin = new Point(fromRight ? 1 : 0, 0.5);
        var pop = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        pop.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        pop.KeyFrames.Add(new SplineDoubleKeyFrame(1.02, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105)), EaseOut));
        pop.KeyFrames.Add(new SplineDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(190)), EaseOut));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        Ease(bubble, UIElement.OpacityProperty, 0.68, 1.0, 160);
    }

    public static void WindowFadeIn(Window win, int ms = 180)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var anim = new DoubleAnimation(0.7, 1.0, new Duration(TimeSpan.FromMilliseconds(ms))) { FillBehavior = FillBehavior.Stop };
        win.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    public static LinearGradientBrush CreateShimmerBrush(TranslateTransform transform)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            RelativeTransform = transform
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 119, 185, 254), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(54, 170, 214, 255), 0.5));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 119, 185, 254), 1.0));
        return brush;
    }

    public static void StartShimmer(FrameworkElement el)
    {
        if (el == null) return;
        var tx = new TranslateTransform(-1, 0);
        var br = CreateShimmerBrush(tx);
        if (el is System.Windows.Controls.Border b) b.Background = br;
        else if (el is System.Windows.Shapes.Shape s) s.Fill = br;
        if (SystemParameters.ClientAreaAnimation)
            tx.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-1.0, 1.0, new Duration(TimeSpan.FromMilliseconds(1150))) { RepeatBehavior = RepeatBehavior.Forever });
    }
}
