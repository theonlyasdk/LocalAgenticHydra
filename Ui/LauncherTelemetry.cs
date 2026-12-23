// Manages launcher telemetry graphs, shimmer crossfades, and decode speed updates.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Launcher;

public sealed class LauncherTelemetry
{
    private const int MaxSamples = 60;
    private readonly LauncherWindow _win;
    private readonly SystemMetrics _metrics;
    private readonly TranslateTransform _shimmerTx = new(-1, 0);
    private readonly List<double> _gpuMem = new();
    private readonly List<double> _gpuUse = new();
    private readonly List<double> _cpuUse = new();
    private readonly HashSet<Border> _revealed = new();
    private string _lastLog;
    private DateTime _lastWrite;

    public LauncherTelemetry(LauncherWindow win, SystemMetrics metrics)
    {
        _win = win;
        _metrics = metrics;
        var brush = Animations.CreateShimmerBrush(_shimmerTx);
        foreach (var ov in Overlays()) ov.Background = brush;
        _win.GpuMemoryLine.Opacity = 0;
        _win.GpuUsageLine.Opacity = 0;
        _win.CpuUsageLine.Opacity = 0;
        _win.RamBar.Opacity = 0;
        _win.PageBar.Opacity = 0;
        var anim = new DoubleAnimation(-1.0, 1.0, new Duration(TimeSpan.FromMilliseconds(1150)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _shimmerTx.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    public void Update(string logPath)
    {
        UpdateSystem();
        UpdateSpeed(logPath);
        UpdateGpu();
    }

    public void MarkGpuUnavailable()
    {
        _win.Memory.Text = "Unavailable";
        _win.GpuUsageLabel.Text = "Unavailable";
        Reveal(_win.GpuMemoryShimmer, _win.GpuMemoryLine, _win.Memory);
        Reveal(_win.GpuUsageShimmer, _win.GpuUsageLine, _win.GpuUsageLabel);
    }

    private void UpdateSystem()
    {
        if (_metrics.HasRam && _metrics.TryReadRam(out var total, out var avail) && total > 0)
        {
            var used = total - avail;
            _win.RamBar.Value = 100.0 * used / total;
            _win.RamLabel.Text = $"{used / (1024d * 1024 * 1024):N1} / {total / (1024d * 1024 * 1024):N1} GiB";
            _win.RamPressure.Visibility = avail < (1UL << 30) ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (!_metrics.HasRam)
        {
            _win.RamLabel.Text = "Unavailable";
            _win.RamBar.Value = 0;
            _win.RamPressure.Visibility = Visibility.Collapsed;
        }
        Reveal(_win.RamBarShimmer, _win.RamBar, _win.RamLabel);

        var cpu = _metrics.ReadCpu();
        if (cpu.HasValue)
        {
            _win.CpuLabel.Text = $"{cpu.Value:N0}%";
            AddSample(_cpuUse, cpu.Value);
            Plot(_win.CpuUsageLine, _cpuUse);
        }
        else _win.CpuLabel.Text = "Unavailable";
        Reveal(_win.CpuUsageShimmer, _win.CpuUsageLine, _win.CpuLabel);

        var pg = _metrics.ReadPagePct();
        if (pg.HasValue)
        {
            _win.PageBar.Value = pg.Value;
            _win.PageLabel.Text = AppPaths.FormatPageUsage(pg.Value, _metrics.PageTotalBytes);
        }
        else
        {
            _win.PageLabel.Text = "Unavailable";
            _win.PageBar.Value = 0;
        }
        Reveal(_win.PageBarShimmer, _win.PageBar, _win.PageLabel);
    }

    private void UpdateGpu()
    {
        var g = _metrics.ReadGpu();
        if (g == null) return;
        if (g.TotalMiB > 0)
        {
            var pct = Math.Max(0, Math.Min(100, 100.0 * g.UsedMiB / g.TotalMiB));
            _win.Memory.Text = $"{g.UsedMiB / 1024d:N1} / {g.TotalMiB / 1024d:N1} GiB";
            AddSample(_gpuMem, pct);
            Plot(_win.GpuMemoryLine, _gpuMem);
            Reveal(_win.GpuMemoryShimmer, _win.GpuMemoryLine, _win.Memory);
        }
        _win.GpuUsageLabel.Text = $"{g.UtilPct:N0}%";
        AddSample(_gpuUse, g.UtilPct);
        Plot(_win.GpuUsageLine, _gpuUse);
        Reveal(_win.GpuUsageShimmer, _win.GpuUsageLine, _win.GpuUsageLabel);
    }

    private void UpdateSpeed(string logPath)
    {
        if (_lastLog != logPath)
        {
            _lastLog = logPath;
            _lastWrite = default;
            _win.DecodeSpeed.Visibility = Visibility.Collapsed;
        }
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath)) return;
        var fi = new FileInfo(logPath);
        if (fi.LastWriteTimeUtc == _lastWrite) return;
        _lastWrite = fi.LastWriteTimeUtc;
        var tok = ServerManager.TryReadLastSpeed(logPath);
        if (tok != null)
        {
            _win.DecodeSpeed.Text = $"Last generation  {tok} tok/s";
            if (_win.DecodeSpeed.Visibility != Visibility.Visible) Animations.FadeIn(_win.DecodeSpeed, 220);
        }
    }

    private Border[] Overlays() =>
        [_win.GpuMemoryShimmer, _win.GpuUsageShimmer, _win.RamBarShimmer, _win.CpuUsageShimmer, _win.PageBarShimmer];

    private void Reveal(Border ov, UIElement data, UIElement label)
    {
        if (ov == null || !_revealed.Add(ov)) return;
        Animations.Crossfade(ov, data, 260, () =>
        {
            if (Overlays().All(x => x.Visibility == Visibility.Collapsed))
                _shimmerTx.BeginAnimation(TranslateTransform.XProperty, null);
        });
        if (label != null) Animations.FadeIn(label, 240);
    }

    private static void AddSample(List<double> list, double val)
    {
        list.Add(val);
        while (list.Count > MaxSamples) list.RemoveAt(0);
    }

    private static void Plot(Polyline line, List<double> samples)
    {
        line.Points.Clear();
        if (samples.Count == 0) return;
        var step = 396.0 / Math.Max(1, MaxSamples - 1);
        for (var i = 0; i < samples.Count; i++)
            line.Points.Add(new Point(2 + step * i, 2 + 44 * (1 - samples[i] / 100.0)));
    }
}
