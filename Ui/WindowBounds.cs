// Multi-monitor working area helper and animated window position/size updates.
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LocalAgenticHydra.Ui.Helpers;

public static class WindowBounds
{
    public static Rect GetWorkArea(Window win)
    {
        var handle = new WindowInteropHelper(win).Handle;
        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var src = PresentationSource.FromVisual(win);
        if (src?.CompositionTarget == null)
            return new Rect(area.Left, area.Top, area.Width, area.Height);
        var scale = src.CompositionTarget.TransformFromDevice;
        return new Rect(scale.Transform(new Point(area.Left, area.Top)), scale.Transform(new Point(area.Right, area.Bottom)));
    }

    public static void SetAnimatedValue(Window win, DependencyProperty prop, double target, bool animate)
    {
        var cur = (double)win.GetValue(prop);
        var baseVal = (double)win.GetAnimationBaseValue(prop);
        if (Math.Abs(baseVal - target) < 0.5) return;
        win.SetValue(prop, target);
        DoubleAnimationUsingKeyFrames anim = null;
        if (animate && SystemParameters.ClientAreaAnimation && Math.Abs(cur - target) >= 1)
        {
            anim = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(cur, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new SplineDoubleKeyFrame(target, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), new KeySpline(0.23, 1, 0.32, 1)));
        }
        win.BeginAnimation(prop, anim);
    }
}
