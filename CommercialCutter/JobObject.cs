using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CommercialCutter;

// Every ffmpeg/ffprobe child process gets assigned to this job. Its whole point is the
// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE flag: once the job handle is closed — which Windows does
// automatically when this process ends, whether that's a normal exit, a crash, or the user force-
// killing commercialcutter.exe from Task Manager — every process still assigned to the job is
// killed by the OS itself. That's the only way to reliably avoid orphaned ffmpeg processes still
// decoding a file in the background after the app is gone: cooperative cleanup (cancellation
// tokens, try/finally around Process.Kill) only runs if the app gets to unwind normally, which an
// abrupt kill or crash never gives it the chance to do.
public static class JobObject
{
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob, int JobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    private static readonly IntPtr Handle;

    static JobObject()
    {
        Handle = CreateJobObject(IntPtr.Zero, null);
        if (Handle == IntPtr.Zero) return; // best-effort — a failure here just means no auto-cleanup, not a crash

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };
        SetInformationJobObject(Handle, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    // Best-effort: if this fails (e.g. the process is already in another job on older Windows
    // versions without nested-job support), the worst case is the same orphan risk that existed
    // before this — never worth crashing the actual ffmpeg call over.
    public static void Assign(Process process)
    {
        if (Handle == IntPtr.Zero) return;
        try { AssignProcessToJobObject(Handle, process.Handle); } catch { }
    }
}
