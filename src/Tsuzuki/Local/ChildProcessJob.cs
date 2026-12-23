using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tsuzuki.Local;

// Local workers start their own children (llama-server). A kill-on-close job ties the whole tree to this app, so a crash
// or forced exit cannot leave gigabytes of model memory behind.
internal static class ChildProcessJob
{
    private static readonly Lazy<nint> Job = new(Create);

    /// <summary>Ties the process to this app, and it and all it starts to the handle: disposing that ends them. Killing the process tree
    /// does not: once the worker is gone, nobody finds what it started.</summary>
    public static SafeHandle Add(Process process)
    {
        var tree = new SafeWaitHandle(Create(), ownsHandle: true);
        if (AssignProcessToJobObject(Job.Value, process.Handle) && AssignProcessToJobObject(tree.DangerousGetHandle(), process.Handle)) return tree;
        int error = Marshal.GetLastPInvokeError();
        tree.Dispose();
        throw new Win32Exception(error, "Could not tie the local worker to this app.");
    }

    /// <summary>Every process the app started that still runs, workers and their children alike.</summary>
    internal static int[] ProcessIds()
    {
        if (!Job.IsValueCreated) return Array.Empty<int>();
        // Two counts, then one pointer-sized id each. shortcut: at most 64 processes, the app starts four to six.
        var list = new nint[1 + 64];
        if (!QueryInformationJobObject(Job.Value, 3, list, list.Length * nint.Size, 0)) return Array.Empty<int>();
        int count = (int)((long)list[0] >> 32);
        return Array.ConvertAll(list[1..(1 + count)], id => (int)id);
    }

    private static nint Create()
    {
        nint job = CreateJobObject(0, null);
        if (job == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create the local worker job.");
        var limits = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = 0x2000 } };
        int length = Marshal.SizeOf<ExtendedLimitInformation>();
        nint buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(job, 9, buffer, (uint)length))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not configure the local worker job.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, nint info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(nint job, int infoClass, [Out] nint[] info, int length, nint returnedLength);
}
