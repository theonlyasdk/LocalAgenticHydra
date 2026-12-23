// Samples RAM, CPU, page file, and optional NVIDIA GPU metrics.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Runtime;

public sealed record GpuSample(double UtilPct, int UsedMiB, int TotalMiB);

public sealed class SystemMetrics : IDisposable
{
    private PerformanceCounter _cpu;
    private PerformanceCounter _page;
    private long _pageTotalBytes;

    public string NvidiaSmi { get; private set; }
    public bool HasRam { get; private set; }
    public bool HasCpu => _cpu != null;
    public bool HasPage => _page != null;
    public long PageTotalBytes => _pageTotalBytes;

    public void Initialize()
    {
        NvidiaSmi = RuntimeResolver.FindOnPath("nvidia-smi.exe");
        HasRam = TryGetMemory(out _, out _);

        try
        {
            _cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
            _cpu.NextValue();
        }
        catch
        {
            _cpu?.Dispose();
            _cpu = null;
        }

        try
        {
            _page = new PerformanceCounter("Paging File", "% Usage", "_Total", true);
            _page.NextValue();
            if (TryGetMemory(out _, out _, out var totalPage))
                _pageTotalBytes = totalPage;
        }
        catch
        {
            _page?.Dispose();
            _page = null;
        }
    }

    public bool TryReadRam(out ulong total, out ulong avail) => TryGetMemory(out total, out avail);

    public double? ReadCpu()
    {
        if (_cpu == null) return null;
        try { return Math.Max(0, Math.Min(100, _cpu.NextValue())); }
        catch { return null; }
    }

    public double? ReadPagePct()
    {
        if (_page == null) return null;
        try { return Math.Max(0, Math.Min(100, _page.NextValue())); }
        catch { return null; }
    }

    public GpuSample ReadGpu()
    {
        if (string.IsNullOrEmpty(NvidiaSmi)) return null;
        try
        {
            var outStr = RunNvidia("--id=0 --query-gpu=utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits");
            var m = Regex.Match(outStr ?? "", @"^\s*(\d+),\s*(\d+),\s*(\d+)");
            if (!m.Success) return null;
            return new GpuSample(
                Math.Max(0, Math.Min(100, double.Parse(m.Groups[1].Value))),
                int.Parse(m.Groups[2].Value),
                int.Parse(m.Groups[3].Value));
        }
        catch
        {
            return null;
        }
    }

    public static int? ReadNvidiaFreeMiB(string exe)
    {
        if (string.IsNullOrEmpty(exe)) return null;
        try
        {
            var outStr = RunNvidiaWith(exe, "--id=0 --query-gpu=memory.free --format=csv,noheader,nounits");
            var m = Regex.Match(outStr ?? "", @"^\s*(\d+)\s*$");
            return m.Success ? int.Parse(m.Groups[1].Value) : null;
        }
        catch
        {
            return null;
        }
    }

    private string RunNvidia(string args) => RunNvidiaWith(NvidiaSmi, args);

    private static string RunNvidiaWith(string exe, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(exe, args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        });
        if (proc == null) return null;
        var line = proc.StandardOutput.ReadLine();
        proc.WaitForExit(1500);
        return line;
    }

    private static bool TryGetMemory(out ulong total, out ulong avail) =>
        TryGetMemory(out total, out avail, out _);

    private static bool TryGetMemory(out ulong total, out ulong avail, out long pageTotal)
    {
        var st = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref st)) { total = 0; avail = 0; pageTotal = 0; return false; }
        total = st.TotalPhys;
        avail = st.AvailPhys;
        pageTotal = st.TotalPageFile > st.TotalPhys ? (long)(st.TotalPageFile - st.TotalPhys) : 0;
        return true;
    }

    public void Dispose()
    {
        _cpu?.Dispose();
        _page?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buf);
}
