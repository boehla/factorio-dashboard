using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Fdash.Api.BlockTest;

/// <summary>
/// Windows-Job, der seine Prozesse beendet, sobald der letzte Verweis auf ihn verschwindet. Das erledigt Windows
/// selbst, also auch dann, wenn das Dashboard abstuerzt oder im Task-Manager beendet wird.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class KillOnCloseJob : IDisposable {
    private const int extendedLimitInformation = 9;
    private const uint limitKillOnJobClose = 0x2000;
    private readonly SafeFileHandle handle;

    public KillOnCloseJob() {
        handle = CreateJobObject(IntPtr.Zero, null);
        if(handle.IsInvalid) throw new Win32Exception();
        ExtendedLimits limits = new ExtendedLimits();
        limits.Basic.LimitFlags = limitKillOnJobClose;
        if(!SetInformationJobObject(handle, extendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>())) {
            Win32Exception ex = new Win32Exception();
            handle.Dispose();
            throw ex;
        }
    }

    public void Add(Process process) {
        if(!AssignProcessToJobObject(handle, process.SafeHandle)) throw new Win32Exception();
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits {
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
    private struct IoCounters {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
