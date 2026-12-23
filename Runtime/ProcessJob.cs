// Win32 kill-on-close Job Object and process tree termination helpers.
using System.Diagnostics;
using System.Runtime.InteropServices;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Runtime;

public sealed class ProcessJob : IDisposable
{
    private IntPtr _handle;

    public void Attach(Process proc)
    {
        if (proc == null) return;
        if (_handle == IntPtr.Zero)
        {
            _handle = CreateKillOnClose();
            if (_handle == IntPtr.Zero)
            {
                AppPaths.Log($"Could not create the cleanup job: {Marshal.GetLastWin32Error()}.", "Warning");
                return;
            }
        }
        try
        {
            if (!AssignProcessToJobObject(_handle, proc.Handle))
                AppPaths.Log($"Could not add PID {proc.Id} to the cleanup job: {Marshal.GetLastWin32Error()}.", "Warning");
        }
        catch (Exception ex)
        {
            AppPaths.Log($"Could not add PID {proc.Id} to the cleanup job: {ex.Message}", "Warning");
        }
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public static void KillTree(Process proc)
    {
        if (proc == null) return;
        try
        {
            using var kill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/PID {proc.Id} /T /F")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            kill?.WaitForExit(3000);
        }
        catch
        {
            // Fall through to managed Kill if taskkill fails.
        }
        try
        {
            if (!proc.WaitForExit(3000)) proc.Kill(true);
        }
        catch
        {
            // Process may have already exited.
        }
    }

    private static IntPtr CreateKillOnClose()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtendedLimitInfo();
        info.BasicLimitInformation.LimitFlags = 0x2000;
        var len = Marshal.SizeOf<ExtendedLimitInfo>();
        var buf = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, buf, false);
            if (!SetInformationJobObject(job, 9, buf, (uint)len))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
            return job;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInfo
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOp, WriteOp, OtherOp, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInfo
    {
        public BasicLimitInfo BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attrs, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
