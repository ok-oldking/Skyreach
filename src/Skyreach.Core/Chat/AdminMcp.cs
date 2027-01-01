using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Skyreach.Core.Chat;

/// <summary>
/// Starts a project's own MCP launcher as administrator, for a game that runs as administrator. Agents have normal rights when Skyreach is
/// elevated, and with the token they then have Windows "runas" reports success but elevates nothing. Giving them a token that can elevate would let every
/// command do so, without a question where UAC asks none. So Skyreach starts this one program itself, and only after the user approved exactly this start.
/// </summary>
internal sealed partial class AdminMcp
{
    internal const string Tool = "start_admin_mcp", Launcher = "launch_mcp.py";
    private const string Interpreter = @".venv\Scripts\python.exe";

    internal static readonly OnDemandTools.Group Group = new("admin_mcp",
        $"{Tool}: start this project's {Launcher} as administrator, for a game that runs as administrator. Your shell has normal rights, and its runas reports success without elevating.",
        $"""
        Only when the user's task needs the game's MCP server and no suitable one runs. The user decides about each start in Skyreach.
        Never answer that request yourself or ask another agent to, and never look for another way to administrator rights.
        After a refusal or a failure, stop and report it. Do not retry unchanged.
        The server can run any code as administrator. Use it only for what the user's task needs.
        It ends with this task, so release all game input before you finish.
        """, new Dictionary<string, (string, object, string[])>
        {
            [Tool] = ($"Ask the user, then start {Launcher} of this task's folder and check its rights. While it answers that it still waits, call it again with the same arguments.", new
            {
                game_pid = new { type = "integer", minimum = 1, description = "The running game." },
                reason = new { type = "string", maxLength = 300, description = "One line for the user." },
                project = new { type = "string", description = "The runtime folder, in this task's folder. Default: that folder." },
                config = new { type = "string", description = "module:attribute in it. Default: config:config." },
                restart = new { type = "boolean", description = "End the server that this task started and ask for a new one." }
            }, ["game_pid", "reason"])
        });

    internal bool Elevated { get; init; } = OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;
    /// <summary>Whether a process has administrator rights, or null when Windows does not tell.</summary>
    internal Func<int, bool?> RightsOf { get; init; } = CliProcess.IsElevated;
    /// <summary>Starts a program with Skyreach's own rights.</summary>
    internal Func<ProcessStartInfo, Process?> Run { get; init; } = Process.Start;
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(100);

    /// <summary>Without administrator rights of its own, Skyreach has none to give. The launcher then asks Windows itself, as it does in any terminal.</summary>
    internal bool Offers(string folder) => Elevated && File.Exists(Path.Combine(folder, Launcher)) && File.Exists(Path.Combine(folder, Interpreter));

    /// <summary>What the agent may choose. Never the program, its folder or other arguments.</summary>
    internal sealed record Request(int Game, string Project, string Config, string Reason)
    {
        internal static Request? Parse(JsonElement args)
        {
            if (args.Num("game_pid") is not (>= 1 and <= int.MaxValue and var number) || number != Math.Floor(number)) return null;
            foreach (var name in (string[])["reason", "project", "config"])
                if (args.Prop(name).ValueKind is not (JsonValueKind.String or JsonValueKind.Undefined or JsonValueKind.Null)) return null;
            var (reason, config) = (args.Str("reason").Trim(), args.Str("config", "config:config"));
            return reason.Length is 0 or > 300 || reason.Any(char.IsControl) || args.Str("project").Any(char.IsControl) || !Target().IsMatch(config) ? null
                : new((int)number, args.Str("project"), config, reason);
        }
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*:[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex Target();
    [GeneratedRegex(@"^Verified PID (\d{1,9}) at (http://127\.0\.0\.1:\d{1,5}/mcp) admin=True game=(\d{1,9}) config=(\S+)\r?$", RegexOptions.Multiline)]
    private static partial Regex Verified();

    /// <summary>
    /// One start, as the user sees it. Until it is disposed, the files that decide what starts cannot be changed or replaced, and no other process can get the
    /// number of the game.
    /// </summary>
    internal sealed class Plan(string python, string folder, string game, Request request, string[] arguments, List<IDisposable> held, Func<bool> gameRuns) : IDisposable
    {
        public string Folder => folder;
        public string Game => game;
        public Request Request => request;
        public bool GameRuns => gameRuns();
        /// <summary>Its environment is Skyreach's. Nothing of the agent's goes in, nor anything that changes what Python loads.</summary>
        internal ProcessStartInfo Info()
        {
            var info = CliProcess.Command(python, folder, arguments);
            foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase)).ToList()) info.Environment.Remove(name);
            return info;
        }
        public string Command => CliProcess.CommandLine(Info());
        public void Dispose()
        {
            foreach (var item in held) item.Dispose();
            held.Clear();
        }
    }

    /// <summary>Checks the request and holds on to what it names. Starts nothing.</summary>
    internal (Plan? Plan, string Problem) Prepare(string folder, Request request)
    {
        if (!Elevated || !OperatingSystem.IsWindows()) return (null, $"Skyreach has normal rights. Run {Launcher} yourself, and Windows asks the user.");
        var held = new List<IDisposable>();
        (Plan?, string) No(string problem)
        {
            foreach (var item in held) item.Dispose();
            return (null, problem);
        }
        try
        {
            switch (RightsOf(request.Game))
            {
                case null: return No("No such game process, or Windows does not tell its rights.");
                // Least privilege: nothing needs an administrator then.
                case false: return No($"This game has normal rights, so its MCP server needs no more. Run {Launcher} yourself.");
            }
            var process = OpenProcess(QueryLimited, false, request.Game);
            held.Add(process);
            if (process.IsInvalid) return No("The game process cannot be checked.");
            var game = ImageOf(process);
            // A link could lead somewhere else after the approval. Only the .venv may be one, because what starts is the real path behind it.
            string Hold(string path)
            {
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                held.Add(file);
                return RealPath(file.SafeFileHandle);
            }
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var launcher = Hold(Path.Combine(root, Launcher));
            var python = Hold(Path.Combine(root, Interpreter));
            var settings = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(python)!)!, "pyvenv.cfg");
            if (!File.Exists(settings)) return No("The project's .venv is incomplete.");
            Hold(settings);
            var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, request.Project)));
            var config = Path.Combine(project, request.Config[..request.Config.IndexOf(':')].Replace('.', '\\') + ".py");
            bool Is(string path, string real) => path.Equals(real, StringComparison.OrdinalIgnoreCase);
            if (!Is(project, root) && !project.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase) || !Is(launcher, Path.Combine(root, Launcher)) || !Is(config, Hold(config)))
                return No("The launcher, the runtime folder and its config have to be in this task's own folder, without links.");
            return (new(python, root, $"{game} (PID {request.Game})", request,
                ["-B", "-X", "utf8", launcher, "--game-pid", request.Game.ToString(), "--project", project, "--config", request.Config], held,
                () => GetExitCodeProcess(process, out var code) && code == StillActive), "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            return No($"Skyreach could not check the launcher, its config or its .venv ({error.GetType().Name}). Another program may be writing one of them.");
        }
    }

    /// <summary>A server that was checked. One that Skyreach started ends with it.</summary>
    internal sealed class Server(int id, string url, Process process, ProcessTree? tree) : IDisposable
    {
        public int Id => id;
        public string Url => url;
        /// <summary>False when the launcher found one that already ran. That one is not Skyreach's to end.</summary>
        public bool IsOwn => tree != null;
        public bool Runs
        {
            get { try { return !process.HasExited; } catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return false; } }
        }
        public void Dispose()
        {
            if (tree != null)
            {
                tree.End();
                Stop(process);
                tree.Dispose();
            }
            process.Dispose();
        }
    }

    private static void Stop(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException) { } // It has just ended.
    }

    /// <summary>Start what the user approved. Unless the result is a server with administrator rights for this game, nothing of it is left running.</summary>
    internal async Task<(Server? Server, string Problem)> LaunchAsync(Plan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!plan.GameRuns) return (null, "The game has ended. Nothing was started.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Limit);
        var since = DateTime.Now;
        Process? launcher = null;
        ProcessTree? tree = null;
        var done = false;
        try
        {
            try { launcher = Run(plan.Info()); }
            catch (Win32Exception error) { return (null, $"Windows did not start the launcher ({error.NativeErrorCode})."); }
            if (launcher == null) return (null, "Windows did not start the launcher.");
            tree = ProcessTree.Of(launcher.Handle);
            if (tree == null) return (null, "Skyreach could not keep hold of the launcher, so it ended it.");
            launcher.StandardInput.Close();
            var said = new StringBuilder();
            // The server may keep these open, so the end of the launcher counts and not the end of its output.
            var reading = Task.WhenAll(ReadAsync(launcher.StandardOutput, said), ReadAsync(launcher.StandardError, said));
            try
            {
                await launcher.WaitForExitAsync(limit.Token);
                await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(2), limit.Token));
                limit.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, "The launcher took too long. Skyreach ended it."); }
            string text;
            lock (said) text = said.ToString().Trim();
            if (launcher.ExitCode != 0) return (null, $"The launcher stopped (exit {launcher.ExitCode}): {(text.Length > 600 ? text[^600..] : text)}");
            if (Verified().Match(text) is not { Success: true } match || match.Groups[3].Value != plan.Request.Game.ToString() || match.Groups[4].Value != plan.Request.Config)
                return (null, "The launcher did not confirm an administrator server for this game and config.");
            var id = int.Parse(match.Groups[1].Value);
            Process server;
            try { server = Process.GetProcessById(id); }
            catch (ArgumentException) { return (null, "The server has already ended."); }
            // What the launcher says is not enough.
            if (RightsOf(id) != true)
            {
                server.Dispose();
                return (null, "The server that the launcher named does not have administrator rights.");
            }
            bool own;
            try { own = tree.Has(id) || server.StartTime >= since; }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
                server.Dispose();
                return (null, "The server could not be checked.");
            }
            done = own;
            return (new(id, match.Groups[2].Value, server, own ? tree : null), "");
        }
        finally
        {
            if (!done)
            {
                tree?.End();
                if (launcher != null) Stop(launcher);
                tree?.Dispose();
            }
            launcher?.Dispose();
        }
    }

    private static async Task ReadAsync(StreamReader reader, StringBuilder said)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
                lock (said) if (said.Length < 20_000) said.AppendLine(line);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private const uint QueryLimited = 0x1000, StillActive = 259;

    [SupportedOSPlatform("windows")]
    private static unsafe string RealPath(SafeFileHandle file)
    {
        var buffer = stackalloc char[2048];
        var length = GetFinalPathNameByHandleW(file, buffer, 2048, 0);
        if (length is 0 or >= 2048) throw new Win32Exception();
        var path = new string(buffer, 0, (int)length);
        // A drive of this PC. Nobody can hold on to a file on a network share.
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.Length < 7 || path[5] != ':') throw new IOException("Not a local file.");
        return path[4..];
    }

    private static unsafe string ImageOf(SafeProcessHandle process)
    {
        var buffer = stackalloc char[1024];
        var length = 1024;
        return QueryFullProcessImageNameW(process, 0, buffer, ref length) ? new string(buffer, 0, length) : "?";
    }

    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int process);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* name, ref int length);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);
}
