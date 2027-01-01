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
/// Windows starts a program from the Microsoft Store outside of the job, and pwsh, the shell of most agents, can be one. So this also looks again and again
/// for what the known programs started, and gives what is outside a job of its own, which then has all that comes from there.
/// </summary>
internal sealed partial class ProcessTree : IDisposable
{
    private readonly SafeFileHandle _job;
    private readonly Lock _gate = new();
    /// <summary>The programs outside, each with its own job.</summary>
    private readonly List<(uint Id, SafeProcessHandle Process, SafeFileHandle Job)> _outside = [];
    private readonly Timer _look;
    internal static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(500);

    private ProcessTree(SafeFileHandle job)
    {
        _job = job;
        _look = new Timer(_ => { lock (_gate) Look(); }, null, LookEvery, LookEvery);
    }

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

    /// <summary>Whether a program belongs to it.</summary>
    public bool Has(int id)
    {
        lock (_gate)
        {
            if (_job.IsClosed) return false;
            Look();
            return Members(_job).Contains((uint)id) || _outside.Any(o => o.Id == id || Members(o.Job).Contains((uint)id));
        }
    }

    /// <summary>End all of it now.</summary>
    public void End()
    {
        lock (_gate)
        {
            if (_job.IsClosed) return;
            // Before their parents are gone, which tell where they belong.
            Look();
            foreach (var job in _outside.Select(o => o.Job).Prepend(_job))
                if (!TerminateJobObject(job, 1)) Log.Warning($"Could not end an agent's programs ({Marshal.GetLastPInvokeError()}).");
        }
    }

    /// <summary>What still runs may go on, such as an app that the user asked for.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_job.IsClosed) return;
            _look.Dispose();
            foreach (var (_, process, job) in _outside)
            {
                Release(job);
                process.Dispose();
            }
            _outside.Clear();
            Release(_job);
        }

        static void Release(SafeFileHandle job)
        {
            Limit(job, 0);
            job.Dispose();
        }
    }

    /// <summary>Find what the known programs started outside. Call it inside the lock.</summary>
    private void Look()
    {
        if (_job.IsClosed) return;
        // Nothing of these is left, also not of what they started.
        foreach (var gone in _outside.Where(o => Members(o.Job).Count == 0).ToList())
        {
            _outside.Remove(gone);
            gone.Process.Dispose();
            gone.Job.Dispose();
        }
        var known = Members(_job);
        foreach (var (id, _, job) in _outside)
        {
            // Its number cannot be used again while this is open.
            known.Add(id);
            known.UnionWith(Members(job));
        }
        if (known.Count == 0) return;
        var all = All();
        for (var found = true; found;)
        {
            found = false;
            foreach (var (id, parent) in all)
            {
                if (known.Contains(id) || !known.Contains(parent) || Keep(id, parent) is not { } kept) continue;
                _outside.Add(kept);
                known.Add(id);
                known.UnionWith(Members(kept.Job));
                found = true;
            }
        }
    }

    private static (uint Id, SafeProcessHandle Process, SafeFileHandle Job)? Keep(uint id, uint parent)
    {
        var process = OpenProcess(Terminate | SetQuota | QueryLimited, false, id);
        using var above = OpenProcess(QueryLimited, false, parent);
        // A number is used again, so a child that is older than its parent is none.
        if (!process.IsInvalid && !above.IsInvalid && Started(process) is { } child && Started(above) is { } started && child >= started)
        {
            var job = CreateJobObjectW(0, null);
            if (!job.IsInvalid && Limit(job, KillOnClose) && AssignProcessToJobObject(job, process.DangerousGetHandle())) return (id, process, job);
            job.Dispose();
        }
        process.Dispose();
        return null;
    }

    private static long? Started(SafeProcessHandle process) => GetProcessTimes(process, out var created, out _, out _, out _) ? created : null;

    /// <summary>The programs that run in a job.</summary>
    private static unsafe HashSet<uint> Members(SafeFileHandle job)
    {
        // Two counts, then the numbers.
        const int most = 1024;
        var data = new nuint[most + 1];
        fixed (nuint* start = data)
        {
            // It fills what fits when there are more.
            QueryInformationJobObject(job, BasicProcessIdList, start, data.Length * sizeof(nuint), 0);
            return [.. data.Skip(1).Take((int)Math.Min(((uint*)start)[1], most)).Select(id => (uint)id)];
        }
    }

    private static unsafe List<(uint Id, uint Parent)> All()
    {
        var all = new List<(uint, uint)>();
        using var snapshot = CreateToolhelp32Snapshot(SnapProcesses, 0);
        if (snapshot.IsInvalid) return all;
        var entry = new ProcessEntry { Size = (uint)sizeof(ProcessEntry) };
        for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry)) all.Add((entry.Id, entry.Parent));
        return all;
    }

    private const uint Terminate = 0x1, SetQuota = 0x100, QueryLimited = 0x1000, SnapProcesses = 0x2;
    private const int BasicProcessIdList = 3;

    /// <summary>PROCESSENTRY32W</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        public fixed char File[260];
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

    [LibraryImport("kernel32.dll")] private static partial SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [LibraryImport("kernel32.dll")] private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint process);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool QueryInformationJobObject(SafeFileHandle job, int kind, void* data, int length, nint returned);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int length);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AssignProcessToJobObject(SafeFileHandle job, nint process);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateJobObject(SafeFileHandle job, uint code);
}
