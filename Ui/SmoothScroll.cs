// Global smooth wheel scrolling for WPF ScrollViewers (windows, dialogs, and popups).
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LocalAgenticHydra.Ui.Helpers;

public static class SmoothScroll
{
    private sealed class ScrollTarget
    {
        public ScrollViewer Viewer;
        public double Current;
        public double Target;
        public double LastSet;
    }

    private static readonly Dictionary<ScrollViewer, ScrollTarget> ActiveTargets = new();
    private static readonly Stopwatch Clock = new();
    private static double _lastSec;
    private static bool _active;
    private static bool _globalRegistered;

    public static Func<bool> IsEnabled { get; set; }

    public static void RegisterGlobal()
    {
        if (_globalRegistered) return;
        _globalRegistered = true;
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent,
            new MouseWheelEventHandler(OnScrollViewerMouseWheel));
    }

    public static void Attach(Window win)
    {
        if (win == null) return;
        RegisterGlobal();
        win.Closed += (_, _) => PruneTargets();
    }

    public static void AdjustOffset(ScrollViewer sv, double delta)
    {
        if (sv == null || delta == 0.0) return;
        if (!ActiveTargets.TryGetValue(sv, out var entry)) return;
        entry.Current = Math.Max(0.0, entry.Current + delta);
        entry.Target = Math.Max(0.0, Math.Min(Math.Max(0.0, sv.ScrollableHeight), entry.Target + delta));
        entry.LastSet = Math.Max(0.0, entry.LastSet + delta);
    }

    public static void Cancel(ScrollViewer sv)
    {
        if (sv == null) return;
        sv.Unloaded -= OnViewerUnloaded;
        ActiveTargets.Remove(sv);
    }

    private static void OnScrollViewerMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || (IsEnabled != null && !IsEnabled())) return;
        if (sender is not ScrollViewer sv) return;
        if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled || sv.ScrollableHeight <= 0) return;
        if (sv.CanContentScroll) return;

        var max = sv.ScrollableHeight;
        var hasActive = ActiveTargets.TryGetValue(sv, out var entry) && Math.Abs(sv.VerticalOffset - entry.LastSet) <= 2.0;
        var cur = hasActive ? entry.Current : sv.VerticalOffset;
        var tgt = hasActive ? entry.Target : sv.VerticalOffset;

        // Allow inner scroll viewers at an edge to pass the wheel event to an outer scroll viewer.
        if (e.Delta > 0 && cur <= 0.1 && tgt <= 0.1) return;
        if (e.Delta < 0 && cur >= max - 0.1 && tgt >= max - 0.1) return;

        e.Handled = true;
        if (!hasActive)
        {
            entry = new ScrollTarget { Viewer = sv, Current = sv.VerticalOffset, Target = sv.VerticalOffset, LastSet = sv.VerticalOffset };
            ActiveTargets[sv] = entry;
            sv.Unloaded += OnViewerUnloaded;
        }
        entry.Target = Math.Max(0.0, Math.Min(max, entry.Target - e.Delta / 120.0 * 96.0));

        if (!_active)
        {
            Clock.Restart();
            _lastSec = 0.0;
            _active = true;
            CompositionTarget.Rendering += OnRender;
        }
    }

    private static void OnViewerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.Unloaded -= OnViewerUnloaded;
            ActiveTargets.Remove(sv);
        }
    }

    private static void OnRender(object sender, EventArgs e)
    {
        var now = Clock.Elapsed.TotalSeconds;
        var dt = Math.Max(0.001, Math.Min(0.05, now - _lastSec));
        _lastSec = now;
        var alpha = 1.0 - Math.Exp(-dt * 18.0);

        List<ScrollViewer> done = null;
        foreach (var (sv, entry) in ActiveTargets)
        {
            if (!sv.IsLoaded || sv.ScrollableHeight <= 0 || Math.Abs(sv.VerticalOffset - entry.LastSet) > 2.0)
            {
                (done ??= new()).Add(sv);
                continue;
            }
            var diff = entry.Target - entry.Current;
            if (Math.Abs(diff) < 0.35)
            {
                sv.ScrollToVerticalOffset(entry.Target);
                (done ??= new()).Add(sv);
            }
            else
            {
                entry.Current += diff * alpha;
                entry.LastSet = entry.Current;
                sv.ScrollToVerticalOffset(entry.Current);
            }
        }

        if (done != null)
        {
            foreach (var sv in done)
            {
                sv.Unloaded -= OnViewerUnloaded;
                ActiveTargets.Remove(sv);
            }
        }
        if (ActiveTargets.Count == 0 && _active)
        {
            CompositionTarget.Rendering -= OnRender;
            _active = false;
            Clock.Stop();
        }
    }

    private static void PruneTargets()
    {
        var dead = ActiveTargets.Keys.Where(sv => !sv.IsLoaded).ToList();
        foreach (var sv in dead)
        {
            sv.Unloaded -= OnViewerUnloaded;
            ActiveTargets.Remove(sv);
        }
        if (ActiveTargets.Count == 0 && _active)
        {
            CompositionTarget.Rendering -= OnRender;
            _active = false;
            Clock.Stop();
        }
    }
}
