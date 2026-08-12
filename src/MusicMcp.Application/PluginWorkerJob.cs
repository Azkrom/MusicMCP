using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MusicMcp.Application;

internal sealed class PluginWorkerJob : IDisposable
{
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitProcessMemory = 0x00000100;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private readonly SafeFileHandle? Handle;

    private PluginWorkerJob(SafeFileHandle? HandleValue) => Handle = HandleValue;

    public static PluginWorkerJob Attach(Process Process, ulong MaximumProcessBytes)
    {
        if (!OperatingSystem.IsWindows()) return new PluginWorkerJob(null);
        var JobHandle = CreateJobObjectW(IntPtr.Zero, null);
        if (JobHandle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the plugin-worker job object.");
        try
        {
            var Limits = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitActiveProcess | JobObjectLimitProcessMemory | JobObjectLimitKillOnJobClose,
                    ActiveProcessLimit = 1,
                },
                ProcessMemoryLimit = (UIntPtr)MaximumProcessBytes,
            };
            var Size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var Pointer = Marshal.AllocHGlobal(Size);
            try
            {
                Marshal.StructureToPtr(Limits, Pointer, false);
                if (!SetInformationJobObject(JobHandle, 9, Pointer, (uint)Size)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not configure plugin-worker resource limits.");
            }
            finally
            {
                Marshal.FreeHGlobal(Pointer);
            }

            if (!AssignProcessToJobObject(JobHandle, Process.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not attach the plugin worker to its resource-limited job.");
            return new PluginWorkerJob(JobHandle);
        }
        catch
        {
            JobHandle.Dispose();
            throw;
        }
    }

    public void Dispose() => Handle?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr SecurityAttributes, string? Name);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle Job, int InformationClass, IntPtr Information, uint InformationLength);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle Job, IntPtr Process);
}
