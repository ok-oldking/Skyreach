using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// Everything that one agent starts, also what outlives the program between them. Windows finds a process only through a parent that still
/// runs, so ending the tree by its parents misses a loop that a shell left in the background. A job object keeps all of them.
/// When Skyreach is killed, Windows closes the job and ends them too.
/// </summary>
internal sealed partial class ProcessTree : IDisposable
{
    private readonly SafeFileHandle _job;
    private ProcessTree(SafeFileHandle job) => _job = job;

    /// <summary>Null where there are no jobs, or when Windows refuses. The program then runs without one.</summary>
    /// <param name="process">A process that has started nothing yet.</param>
    public static ProcessTree? Of(nint process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job = CreateJobObjectW(0, null);
        // Nothing may break away: Git Bash moves its background programs out of a job that lets it.
        if (!job.IsInvalid && Limit(job, KillOnClose) && AssignProcessToJobObject(job, process)) return new(job);
        Log.Warning($"Could not keep an agent's programs together ({new Win32Exception(Marshal.GetLastPInvokeError()).Message}).");
        job.Dispose();
        return null;
    }

    /// <summary>End all of it now.</summary>
    public void End()
    {
        if (!_job.IsClosed && !TerminateJobObject(_job, 1)) Log.Warning($"Could not end an agent's programs ({Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>What still runs may go on, such as an app that the user asked for.</summary>
    public void Dispose()
    {
        if (_job.IsClosed) return;
        Limit(_job, 0);
        _job.Dispose();
    }

    private static bool Limit(SafeFileHandle job, uint flags)
    {
        var limits = new ExtendedLimits { Flags = flags };
        return SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>());
    }

    private const int ExtendedLimitInformation = 9;
    private const uint KillOnClose = 0x2000;

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION. Only the flags are used.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Others, ReadBytes, WrittenBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int length);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AssignProcessToJobObject(SafeFileHandle job, nint process);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateJobObject(SafeFileHandle job, uint code);
}
