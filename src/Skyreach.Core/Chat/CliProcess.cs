using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Skyreach.Core.Chat;

/// <summary>
/// A command line program with redirected input and output. An elevated Skyreach starts these programs
/// with the interactive user's ordinary desktop rights or refuses to start them.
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
    /// Use the Windows shell's normal token, preserving Windows elevation semantics for a target
    /// launched by the agent. Never elevate the agent or fall back to the overlay's own token.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static CliProcess StartWithNormalRights(ProcessStartInfo info, bool keepTree)
    {
        using var token = DesktopToken();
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

    // Supplied by the desktop host. Resolve on each launch because Explorer can restart.
    internal static Func<int>? ShellProcessId { get; set; }

    [SupportedOSPlatform("windows")]
    internal static SafeAccessTokenHandle DesktopToken()
    {
        var id = ShellProcessId?.Invoke() ?? 0;
        if (id <= 0) throw new Win32Exception(KeepsRights);
        using var shell = OpenProcess(QueryLimited, false, id);
        if (shell.IsInvalid || !OpenProcessToken(shell.DangerousGetHandle(), TokenQuery | TokenDuplicate, out var token))
            throw new Win32Exception(KeepsRights);
        using (token)
        {
            // Never pass the overlay's environment, task credentials or pipes to another account.
            using var current = WindowsIdentity.GetCurrent();
            using var desktop = new WindowsIdentity(token.DangerousGetHandle());
            if (current.User == null || current.User != desktop.User || !IsDesktopToken(token)
                || !DuplicateTokenEx(token, TokenAssignPrimary | TokenDuplicate | TokenQuery, 0, SecurityImpersonation, TokenPrimary, out var primary))
                throw new Win32Exception(KeepsRights);
            return primary;
        }
    }

    internal static unsafe bool IsDesktopToken(SafeAccessTokenHandle token)
    {
        // The old LUA_TOKEN copy reported Elevated = 0 but retained type Full and broke runas.
        int type;
        return HasNormalRights(token) && GetTokenInformation(token, TokenElevationType, &type, sizeof(int), out _)
            && type is ElevationDefault or ElevationLimited;
    }

    private static unsafe (Process, ProcessTree?) Create(SafeAccessTokenHandle token, ProcessStartInfo info, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error, bool keepTree)
    {
        ProcessInformation created = default;
        ProcessTree? tree = null;
        try
        {
            // CreateProcessWithToken redirects just these three handles. It needs no general handle inheritance.
            var startup = new StartupInfo
            {
                Size = sizeof(StartupInfo), Flags = UseStdHandles,
                Input = input.DangerousGetHandle(), Output = output.DangerousGetHandle(), Error = error.DangerousGetHandle()
            };
            var line = (CommandLine(info) + '\0').ToCharArray();
            var environment = (string.Concat(info.Environment.Where(v => v.Value != null).OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
                .Select(v => $"{v.Key}={v.Value}\0")) + '\0').ToCharArray();
            fixed (char* command = line, variables = environment)
                if (!CreateProcessWithTokenW(token, 0, null, command, NoWindow | Suspended | UnicodeEnvironment, variables,
                    info.WorkingDirectory.Length > 0 ? info.WorkingDirectory : null, ref startup, out created))
                {
                    var failure = Failed();
                    if (failure.NativeErrorCode is PrivilegeNotHeld or BadTokenType) throw new Win32Exception(failure.NativeErrorCode, KeepsRights);
                    throw failure;
                }
            if (!OpenProcessToken(created.Process, TokenQuery, out var child)) throw new Win32Exception(KeepsRights);
            using (child)
                if (!IsDesktopToken(child)) throw new Win32Exception(KeepsRights);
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
        }
    }

    /// <summary>Whether a process has neither an administrator's token nor more than medium integrity.</summary>
    internal static unsafe bool HasNormalRights(nint process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        using (token) return HasNormalRights(token);
    }

    private static unsafe bool HasNormalRights(SafeAccessTokenHandle token)
    {
        int elevated;
        if (!GetTokenInformation(token, TokenElevation, &elevated, sizeof(int), out _) || elevated != 0) return false;
        var level = stackalloc byte[128];
        if (!GetTokenInformation(token, TokenIntegrityLevel, level, 128, out _)) return false;
        var sid = *(byte**)level;
        return *(int*)(sid + 8 + 4 * (sid[1] - 1)) <= MediumIntegrity;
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
    private const int PipeBuffer = 65536, MediumIntegrity = 0x2000, UseStdHandles = 0x100;
    private const uint TokenAssignPrimary = 1, TokenDuplicate = 2, TokenQuery = 8;
    private const int TokenElevationType = 18, TokenElevation = 20, TokenIntegrityLevel = 25;
    private const int ElevationDefault = 1, ElevationLimited = 3, SecurityImpersonation = 2, TokenPrimary = 1;
    private const int PrivilegeNotHeld = 1314, BadTokenType = 1349;
    private const uint Suspended = 4, UnicodeEnvironment = 0x400, NoWindow = 0x08000000;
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
        public nint ReservedData, Input, Output, Error;
    }

    [LibraryImport("kernel32.dll")] private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int process);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes security, uint disposition, uint flags, nint template);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attributes, int level, int type, out SafeAccessTokenHandle result);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token, int kind, void* value, int length, out int returned);
    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logon, string? application, char* command,
        uint flags, char* environment, string? folder, ref StartupInfo startup, out ProcessInformation created);
}
