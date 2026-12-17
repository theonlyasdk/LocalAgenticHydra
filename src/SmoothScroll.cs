using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

public static class LocalModelChatSmoothScroller
{
    private sealed class ScrollTarget
    {
        public ScrollViewer Viewer;
        public double Current;
        public double Target;
        public double LastSet;
    }

    private sealed class WindowState
    {
        public readonly Dictionary<ScrollViewer, ScrollTarget> Targets = new Dictionary<ScrollViewer, ScrollTarget>();
        public readonly Stopwatch Clock = new Stopwatch();
        public double LastSec;
        public bool Active;
        public EventHandler RenderHandler;
    }

    public static Func<bool> IsEnabled;

    public static void Attach(Window window)
    {
        if (window == null) return;
        WindowState state = new WindowState();

        state.RenderHandler = delegate(object sender, EventArgs e)
        {
            double now = state.Clock.Elapsed.TotalSeconds;
            double dt = Math.Max(0.001, Math.Min(0.05, now - state.LastSec));
            state.LastSec = now;
            double alpha = 1.0 - Math.Exp(-dt * 18.0);

            List<ScrollViewer> done = null;
            foreach (KeyValuePair<ScrollViewer, ScrollTarget> kv in state.Targets)
            {
                ScrollViewer sv = kv.Key;
                ScrollTarget entry = kv.Value;
                if (sv.ScrollableHeight <= 0 || Math.Abs(sv.VerticalOffset - entry.LastSet) > 2.0)
                {
                    if (done == null) done = new List<ScrollViewer>();
                    done.Add(sv);
                    continue;
                }
                double diff = entry.Target - entry.Current;
                if (Math.Abs(diff) < 0.35)
                {
                    sv.ScrollToVerticalOffset(entry.Target);
                    if (done == null) done = new List<ScrollViewer>();
                    done.Add(sv);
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
                for (int i = 0; i < done.Count; i++) state.Targets.Remove(done[i]);
            }
            if (state.Targets.Count == 0 && state.Active)
            {
                CompositionTarget.Rendering -= state.RenderHandler;
                state.Active = false;
                state.Clock.Stop();
            }
        };

        window.PreviewMouseWheel += delegate(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0) return;
            if (IsEnabled != null && !IsEnabled()) return;

            DependencyObject node = e.OriginalSource as DependencyObject;
            ScrollViewer sv = null;
            while (node != null)
            {
                ScrollViewer candidate = node as ScrollViewer;
                if (candidate != null && candidate.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled && candidate.ScrollableHeight > 0)
                {
                    sv = candidate;
                    break;
                }
                if (node is Visual || node is Visual3D)
                {
                    node = VisualTreeHelper.GetParent(node);
                }
                else
                {
                    node = LogicalTreeHelper.GetParent(node);
                }
            }
            if (sv == null) return;

            e.Handled = true;
            ScrollTarget entry;
            if (!state.Targets.TryGetValue(sv, out entry) || Math.Abs(sv.VerticalOffset - entry.LastSet) > 2.0)
            {
                entry = new ScrollTarget();
                entry.Viewer = sv;
                entry.Current = sv.VerticalOffset;
                entry.Target = sv.VerticalOffset;
                entry.LastSet = sv.VerticalOffset;
                state.Targets[sv] = entry;
            }
            double step = -(e.Delta / 120.0) * 96.0;
            entry.Target = Math.Max(0.0, Math.Min(sv.ScrollableHeight, entry.Target + step));

            if (!state.Active)
            {
                state.Clock.Restart();
                state.LastSec = 0.0;
                state.Active = true;
                CompositionTarget.Rendering += state.RenderHandler;
            }
        };

        window.Closed += delegate(object sender, EventArgs e)
        {
            if (state.Active)
            {
                CompositionTarget.Rendering -= state.RenderHandler;
                state.Active = false;
            }
            state.Clock.Stop();
            state.Targets.Clear();
        };
    }
}
