using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Skyreach.Core.Chat;

/// <summary>
/// A command line program with redirected input and output: an agent's, or one that an agent may have installed. Agents run without asking
/// for approval, so these programs never get administrator rights: when Skyreach has them, the program starts with the user's normal rights, or not at all.
/// </summary>
internal sealed partial class CliProcess : IDisposable
{
    internal const string KeepsRights = "Skyreach runs as administrator and could not start this program with normal rights, so it did not start it.";
    private readonly Process _process;
    /// <summary>For tying the program to Skyreach's lifetime.</summary>
    internal Process Process => _process;

    private readonly ProcessTree? _tree;

    private CliProcess(Process process, StreamWriter input, StreamReader output, StreamReader error, ProcessTree? tree) =>
        (_process, StandardInput, StandardOutput, StandardError, _tree) = (process, input, output, error, tree);

    public StreamWriter StandardInput { get; }
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }
    public int Id => _process.Id;
    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;
    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);
    public Task WaitForExitAsync(CancellationToken token = default) => _process.WaitForExitAsync(token);

    /// <summary>End the program and everything it started. For an agent, that includes what it left in the background, also when it has ended itself.</summary>
    public void Kill()
    {
        _tree?.End();
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException) { } // It has just ended.
    }

    public void Dispose()
    {
        foreach (var stream in (IDisposable[])[StandardInput, StandardOutput, StandardError])
            try { stream.Dispose(); }
            catch (Exception error) when (error is IOException or InvalidOperationException) { } // Unsent input of a program that has ended.
        _process.Dispose();
        _tree?.Dispose();
    }

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Set for an agent that works on a task from Skyreach's chat, and for all that it starts.</summary>
    internal const string TaskVariable = "SKYREACH_TASK";

    /// <summary>A hidden program whose input and output Skyreach handles.</summary>
    public static ProcessStartInfo Command(string exe, string folder, params ReadOnlySpan<string> arguments)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = folder, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // An agent can have started this Skyreach, for example to test it.
        info.Environment.Remove(TaskVariable);
        info.Environment.Remove(CodexMcpHost.TokenVariable);
        return info;
    }

    /// <summary>Throws a <see cref="Win32Exception"/> when the program cannot start, or not with normal rights.</summary>
    /// <param name="keepTree">For an agent: keep track of everything it starts, so that nothing of it is left when it is stopped or Skyreach crashes.</param>
    public static CliProcess Start(ProcessStartInfo info, bool keepTree = false)
    {
        if (OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) return StartWithNormalRights(info, keepTree);
        var process = Process.Start(info) ?? throw new Win32Exception("The program did not start.");
        // It has only just begun to load, so it has started nothing yet.
        return new(process, process.StandardInput, process.StandardOutput, process.StandardError, keepTree ? ProcessTree.Of(process.Handle) : null);
    }

    /// <summary>What a short command prints, such as its version. Null when it fails or takes too long.</summary>
    public static async Task<(int Code, string Output)?> RunAsync(ProcessStartInfo info, TimeSpan limit, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(limit);
        CliProcess process;
        try { process = Start(info); }
        catch (Win32Exception error) when (error.Message != KeepsRights) { return null; }
        using (process)
            try
            {
                process.StandardInput.Close();
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, stop.Token);
                var output = await process.StandardOutput.ReadToEndAsync(stop.Token);
                await errors;
                await process.WaitForExitAsync(stop.Token);
                return (process.ExitCode, output.Trim());
            }
            catch (Exception error) when (error is IOException || error is OperationCanceledException && !token.IsCancellationRequested) { return null; }
            finally { if (!process.HasExited) process.Kill(); }
    }

    // Normal rights

    private static readonly Lock Starting = new();

    /// <summary>
    /// Skyreach's own token without the administrator's groups and privileges. It still counts as a full one, so Windows never elevates what runs with it:
    /// "runas" reports success and starts the program with the same normal rights. That is on purpose. The user's linked token could elevate, and where UAC asks
    /// nothing, any command of an agent could then become administrator unseen. <see cref="AdminMcp"/> is the one way up. Windows starts a program with such a token without
    /// the help of another process. The new program waits until Skyreach has checked what it really got.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static CliProcess StartWithNormalRights(ProcessStartInfo info, bool keepTree)
    {
        using var token = NormalToken();
        var input = NewPipe(PipeDirection.Out);
        var output = NewPipe(PipeDirection.In);
        var error = NewPipe(PipeDirection.In);
        try
        {
            Process process;
            ProcessTree? tree;
            // One at a time, or a program could keep the pipes of another one open.
            lock (Starting)
            {
                using var childInput = OtherEnd(input);
                using var childOutput = OtherEnd(output);
                using var childError = OtherEnd(error);
                (process, tree) = Create(token, info, childInput, childOutput, childError, keepTree);
            }
            return new(process, new(input.Stream, info.StandardInputEncoding ?? Utf8) { AutoFlush = true },
                new(output.Stream, info.StandardOutputEncoding ?? Utf8), new(error.Stream, info.StandardErrorEncoding ?? Utf8), tree);
        }
        catch
        {
            input.Stream.Dispose();
            output.Stream.Dispose();
            error.Stream.Dispose();
            throw;
        }
    }

    private static (NamedPipeServerStream Stream, string Name, PipeDirection Direction) NewPipe(PipeDirection direction)
    {
        // Unlike an anonymous pipe, this one can stop waiting for a program that says nothing. The rest is the same: without a buffer
        // a message only leaves Skyreach while the program reads, and Claude Code never got it.
        var name = $"skyreach-{Guid.NewGuid():N}";
        return (new(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, PipeBuffer, PipeBuffer), name, direction);
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OtherEnd((NamedPipeServerStream Stream, string Name, PipeDirection Direction) pipe)
    {
        var inherited = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        var end = CreateFileW($@"\\.\pipe\{pipe.Name}", pipe.Direction == PipeDirection.Out ? GenericRead | WriteAttributes : GenericWrite | ReadAttributes, 0, ref inherited, OpenExisting, 0, 0);
        if (end.IsInvalid) throw Failed();
        pipe.Stream.WaitForConnection();
        return end;
    }

    [SupportedOSPlatform("windows")]
    private static SafeAccessTokenHandle NormalToken()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAssignPrimary | TokenDuplicate | TokenQuery | TokenAdjustDefault, out var own)) throw Failed();
        using (own)
        {
            if (!CreateRestrictedToken(own, LuaToken, 0, 0, 0, 0, 0, 0, out var normal)) throw Failed();
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var user = identity.User ?? throw new Win32Exception(KeepsRights);
                // What the program creates belongs to the user. Before, it belonged to the administrators.
                SetSid(normal, TokenOwner, user, null);
                SetSid(normal, TokenIntegrityLevel, new SecurityIdentifier("S-1-16-8192"), GroupIntegrity);
                var access = new RawAcl(RawAcl.AclRevision, 2);
                foreach (var sid in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
                    access.InsertAce(access.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, GenericAll, sid, false, null));
                var bytes = new byte[access.BinaryLength];
                access.GetBinaryForm(bytes, 0);
                SetPointer(normal, TokenDefaultDacl, bytes, null);
                return normal;
            }
            catch
            {
                normal.Dispose();
                throw;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetSid(SafeAccessTokenHandle token, int kind, SecurityIdentifier sid, int? attributes)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        SetPointer(token, kind, bytes, attributes);
    }

    private static unsafe void SetPointer(SafeAccessTokenHandle token, int kind, byte[] value, int? attributes)
    {
        fixed (byte* start = value)
        {
            var data = stackalloc nint[2];
            data[0] = (nint)start;
            data[1] = attributes ?? 0;
            if (!SetTokenInformation(token, kind, (nint)data, attributes == null ? sizeof(nint) : 2 * sizeof(nint))) throw Failed();
        }
    }

    private static unsafe (Process, ProcessTree?) Create(SafeAccessTokenHandle token, ProcessStartInfo info, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error, bool keepTree)
    {
        var handles = stackalloc nint[] { input.DangerousGetHandle(), output.DangerousGetHandle(), error.DangerousGetHandle() };
        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        ProcessInformation created = default;
        var listed = false;
        ProcessTree? tree = null;
        try
        {
            if (!(listed = InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                || !UpdateProcThreadAttribute(attributes, 0, HandleList, (nint)handles, 3 * sizeof(nint), 0, 0)) throw Failed();
            var startup = new StartupInfo
            {
                Size = sizeof(StartupInfo), Flags = UseStdHandles, Input = handles[0], Output = handles[1], Error = handles[2], Attributes = attributes
            };
            var line = (CommandLine(info) + '\0').ToCharArray();
            var environment = (string.Concat(info.Environment.Where(v => v.Value != null).OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
                .Select(v => $"{v.Key}={v.Value}\0")) + '\0').ToCharArray();
            fixed (char* command = line, variables = environment)
                if (!CreateProcessAsUserW(token, null, command, 0, 0, true, NoWindow | Suspended | UnicodeEnvironment | ExtendedStartup, variables,
                    info.WorkingDirectory.Length > 0 ? info.WorkingDirectory : null, ref startup, out created)) throw Failed();
            if (!HasNormalRights(created.Process)) throw new Win32Exception(KeepsRights);
            var process = Process.GetProcessById(created.ProcessId);
            _ = process.SafeHandle; // Keeps the exit code readable.
            if (keepTree) tree = ProcessTree.Of(created.Process);
            if (ResumeThread(created.Thread) == uint.MaxValue)
            {
                process.Dispose();
                throw Failed();
            }
            return (process, tree);
        }
        catch
        {
            tree?.Dispose();
            if (created.Process != 0) TerminateProcess(created.Process, 1);
            throw;
        }
        finally
        {
            if (created.Process != 0) CloseHandle(created.Process);
            if (created.Thread != 0) CloseHandle(created.Thread);
            if (listed) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }
    }

    /// <summary>Whether a process has neither an administrator's token nor more than medium integrity.</summary>
    internal static unsafe bool HasNormalRights(nint process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        using (token)
        {
            int elevated;
            if (!GetTokenInformation(token, TokenElevation, &elevated, sizeof(int), out _) || elevated != 0) return false;
            var level = stackalloc byte[128];
            if (!GetTokenInformation(token, TokenIntegrityLevel, level, 128, out _)) return false;
            var sid = *(byte**)level;
            return *(int*)(sid + 8 + 4 * (sid[1] - 1)) <= MediumIntegrity;
        }
    }

    /// <summary>Whether a process has an administrator's token. Null when there is no such process or Windows does not tell.</summary>
    internal static unsafe bool? IsElevated(int id)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var process = OpenProcess(QueryLimited, false, id);
        if (process.IsInvalid || !OpenProcessToken(process.DangerousGetHandle(), TokenQuery, out var token)) return null;
        using (token)
        {
            int elevated;
            return GetTokenInformation(token, TokenElevation, &elevated, sizeof(int), out _) ? elevated != 0 : null;
        }
    }

    internal static string CommandLine(ProcessStartInfo info)
    {
        var line = new StringBuilder().Append('"').Append(info.FileName).Append('"');
        foreach (var argument in info.ArgumentList)
        {
            line.Append(' ');
            if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
            {
                line.Append(argument);
                continue;
            }
            line.Append('"');
            var slashes = 0;
            foreach (var c in argument)
            {
                // Backslashes only count as escapes in front of a quote.
                if (c == '\\') { slashes++; continue; }
                line.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
                slashes = 0;
            }
            line.Append('\\', 2 * slashes).Append('"');
        }
        return line.ToString();
    }

    private static Win32Exception Failed() => new(Marshal.GetLastPInvokeError());

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ReadAttributes = 0x80, WriteAttributes = 0x100, OpenExisting = 3;
    private const int PipeBuffer = 65536, GenericAll = 0x10000000, GroupIntegrity = 0x20, MediumIntegrity = 0x2000, UseStdHandles = 0x100;
    private const uint TokenAssignPrimary = 1, TokenDuplicate = 2, TokenQuery = 8, TokenAdjustDefault = 0x80, LuaToken = 4;
    private const int TokenOwner = 4, TokenDefaultDacl = 6, TokenElevation = 20, TokenIntegrityLevel = 25;
    private const uint Suspended = 4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;
    private const nint HandleList = 0x20002;
    private const uint QueryLimited = 0x1000;

    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public nint Process, Thread; public int ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, Input, Output, Error, Attributes;
    }

    [LibraryImport("kernel32.dll")] private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32.dll")] private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int process);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returned);
    [LibraryImport("kernel32.dll")] private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, int disabled, nint disable, int deleted, nint delete, int restricted, nint restrict,
        out SafeAccessTokenHandle result);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(SafeAccessTokenHandle token, int kind, nint value, int length);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token, int kind, void* value, int length, out int returned);
    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessAsUserW(SafeAccessTokenHandle token, string? application, char* command, nint process, nint thread,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, char* environment, string? folder, ref StartupInfo startup, out ProcessInformation created);
}
