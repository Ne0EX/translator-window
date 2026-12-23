using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tsuzuki.Local;

/// <summary>Writes one log line per second while a pass runs: memory of the app and of every process it started, and the
/// memory and load of the GPU where NVIDIA's management library is installed.</summary>
internal static class ResourceProbe
{
    private static readonly Lazy<nint> gpu = new(FirstGpu);

    /// <summary>Whether there is a card the workers can use. They know no other kind.</summary>
    internal static bool HasGpu => gpu.Value != 0;

    internal static IDisposable Start() => new Timer(_ => EventLog.Write("app", "app.resources", (Func<object?>)Sample), null, 0, 1000);

    private static object Sample()
    {
        bool measured = NvmlMemory(gpu.Value, out var memory) & NvmlLoad(gpu.Value, out var load);
        return new
        {
            appMb = WorkingSetMb(Environment.ProcessId),
            workers = ChildProcessJob.ProcessIds().Select(pid => new { pid, mb = WorkingSetMb(pid) }).ToArray(),
            gpuMb = measured ? (long?)(memory.Used >> 20) : null, gpuFreeMb = measured ? (long?)(memory.Free >> 20) : null,
            gpuLoad = measured ? (uint?)load.Gpu : null
        };
    }

    private static long? WorkingSetMb(int processId)
    {
        nint process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, processId);
        if (process == 0) return null;
        try
        {
            var counters = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
            return GetProcessMemoryInfo(process, ref counters, counters.Size) ? (long)counters.WorkingSet >> 20 : null;
        }
        finally { CloseHandle(process); }
    }

    // shortcut: the first NVIDIA GPU only, pick the workers' device when a computer with two is supported.
    private static nint FirstGpu()
    {
        try { return nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out nint device) == 0 ? device : 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }
    private static bool NvmlMemory(nint device, out GpuMemory memory) { memory = default; return device != 0 && nvmlDeviceGetMemoryInfo(device, out memory) == 0; }
    private static bool NvmlLoad(nint device, out GpuLoad load) { load = default; return device != 0 && nvmlDeviceGetUtilizationRates(device, out load) == 0; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Size, PageFaults;
        public nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool, Pagefile, PeakPagefile;
    }
    [StructLayout(LayoutKind.Sequential)] private struct GpuMemory { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] private struct GpuLoad { public uint Gpu, Memory; }

    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")] private static extern bool GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint size);
    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMemoryInfo(nint device, out GpuMemory memory);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(nint device, out GpuLoad load);
}
