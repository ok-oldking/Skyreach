using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>A project with a launcher that only pretends: a PowerShell script in its place starts "ping" as the server.</summary>
internal sealed class AdminProject
{
    internal const string Config = "config:config";
    internal static readonly int Game = Environment.ProcessId;
    internal readonly string Folder;
    internal readonly List<ProcessStartInfo> Started = [];
    /// <summary>The number of the server, once the launcher has started it.</summary>
    private string ServerFile => Path.Combine(Folder, "server.txt");

    internal AdminProject(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(Path.Combine(folder, ".venv", "Scripts"));
        foreach (var file in (string[])[AdminMcp.Launcher, "config.py", @".venv\pyvenv.cfg", @".venv\Scripts\python.exe"]) File.WriteAllText(Path.Combine(folder, file), "x");
    }

    /// <summary>Goes on once <see cref="ServerAsync"/> has the server, which could be ended before anyone looks at it.</summary>
    internal const string Starts = "$child = Start-Process ping -ArgumentList '-n','90','127.0.0.1' -PassThru -WindowStyle Hidden; Set-Content server.txt $child.Id; Set-Content ready.txt ok\n" +
        "while (!(Test-Path seen.txt)) { Start-Sleep -Milliseconds 20 }\n";
    internal static string Says(string id = "$($child.Id)", string game = "", string admin = "True") =>
        $"\"Verified PID {id} at http://127.0.0.1:8123/mcp admin={admin} game={(game.Length > 0 ? game : Game)} config={Config}\"\n";

    /// <param name="rights">What Windows is said to tell about a process. Null asks Windows about all but the game.</param>
    internal AdminMcp Host(string script, Func<int, bool?>? rights = null, bool elevated = true) => new()
    {
        Elevated = elevated, RightsOf = id => id == Game ? true : rights == null ? CliProcess.IsElevated(id) : rights(id),
        Run = info =>
        {
            Started.Add(info);
            var file = Path.Combine(Folder, "fake.ps1");
            File.WriteAllText(file, script);
            return Process.Start(CliProcess.Command(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), info.WorkingDirectory,
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", file));
        }
    };

    internal async Task<Process> ServerAsync()
    {
        // A renamed PID file can already be visible while Windows still holds the rename handle.
        var ready = Path.Combine(Folder, "ready.txt");
        for (var until = DateTime.UtcNow.AddSeconds(30); !File.Exists(ready); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
        var server = Process.GetProcessById(int.Parse(File.ReadAllText(ServerFile)));
        _ = server.SafeHandle;
        File.WriteAllText(Path.Combine(Folder, "seen.txt"), "");
        return server;
    }

    internal static AdminMcp.Request Request(string project = "", string config = Config, int? game = null) =>
        AdminMcp.Request.Parse(JsonSerializer.SerializeToElement(new { game_pid = game ?? Game, reason = "Test", project, config }))!;
}

public sealed class AdminMcpTests : CliProcessFixture
{
    private AdminProject Project() => new(_folder.CreateSubdirectory("game").FullName);

    [Fact]
    public void OnlyAnElevatedSkyreachOffersItAndOnlyForAProjectWithALauncher()
    {
        var project = Project();
        Assert.True(project.Host("").Offers(project.Folder));
        Assert.False(project.Host("", elevated: false).Offers(project.Folder));
        Assert.False(project.Host("").Offers(_folder.FullName));
        Assert.Equal(Environment.IsPrivilegedProcess, new AdminMcp().Offers(project.Folder));
        var (plan, problem) = project.Host("", elevated: false).Prepare(project.Folder, AdminProject.Request());
        Assert.Null(plan);
        Assert.Contains("normal rights", problem);
    }

    [Theory]
    [InlineData("""{"game_pid":5}""")]
    [InlineData("""{"game_pid":5,"reason":"two\nlines"}""")]
    [InlineData("""{"game_pid":"5","reason":"x"}""")]
    [InlineData("""{"game_pid":1.5,"reason":"x"}""")]
    [InlineData("""{"game_pid":-1,"reason":"x"}""")]
    [InlineData("""{"game_pid":5,"reason":"x","config":"config"}""")]
    [InlineData("""{"game_pid":5,"reason":"x","config":"..\\evil:config"}""")]
    [InlineData("""{"game_pid":5,"reason":"x","config":"config:config --serve"}""")]
    [InlineData("""{"game_pid":5,"reason":"x","config":"config:config\n"}""")]
    [InlineData("""{"game_pid":5,"reason":"x","project":["a"]}""")]
    public void ARequestCannotCarryAnythingElse(string args) => Assert.Null(AdminMcp.Request.Parse(JsonSerializer.Deserialize<JsonElement>(args)));

    [Fact]
    public void ThePlanIsExactAndItsFilesCannotChangeWhileTheUserDecides()
    {
        var project = Project();
        var launcher = Path.Combine(project.Folder, AdminMcp.Launcher);
        Environment.SetEnvironmentVariable("PYTHONSKYREACHTEST", "x");
        try
        {
            var (plan, problem) = project.Host("").Prepare(project.Folder, AdminProject.Request());
            Assert.True(plan != null, problem);
            using (plan)
            {
                var info = plan.Info();
                Assert.Equal(Path.Combine(project.Folder, @".venv\Scripts\python.exe"), info.FileName);
                Assert.Equal(["-B", "-X", "utf8", launcher, "--game-pid", $"{AdminProject.Game}", "--project", project.Folder, "--config", AdminProject.Config], info.ArgumentList);
                Assert.DoesNotContain(info.Environment.Keys, k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(CodexMcpHost.TokenVariable, info.Environment.Keys);
                Assert.True(plan.GameRuns);
                foreach (var file in (string[])[AdminMcp.Launcher, "config.py", @".venv\pyvenv.cfg", @".venv\Scripts\python.exe"])
                {
                    Assert.Throws<IOException>(() => File.WriteAllText(Path.Combine(project.Folder, file), "other"));
                    Assert.Throws<IOException>(() => File.Delete(Path.Combine(project.Folder, file)));
                }
            }
            File.WriteAllText(launcher, "free again");
        }
        finally { Environment.SetEnvironmentVariable("PYTHONSKYREACHTEST", null); }
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("config")]
    [InlineData("normal game")]
    [InlineData("unknown game")]
    public void NothingIsPreparedOutsideTheTaskOrWithoutNeed(string what)
    {
        var project = Project();
        File.WriteAllText(Path.Combine(_folder.FullName, "config.py"), "x");
        var host = new AdminMcp { Elevated = true, RightsOf = _ => what switch { "normal game" => false, "unknown game" => null, _ => true } };
        var (plan, problem) = host.Prepare(project.Folder, what switch
        {
            "outside" => AdminProject.Request(".."), "config" => AdminProject.Request(config: "missing:config"), _ => AdminProject.Request()
        });
        Assert.Null(plan);
        Assert.NotEmpty(problem);
        File.WriteAllText(Path.Combine(project.Folder, AdminMcp.Launcher), "nothing holds it");
    }

    /// <summary>Here Windows itself tells the rights of the server, so this passes on both kinds of host only if they are really checked.</summary>
    [Fact]
    public async Task TheServersOwnTokenDecidesNotWhatTheLauncherSays()
    {
        var project = Project();
        var host = project.Host(AdminProject.Starts + "Start-Sleep -Milliseconds 700\n" + AdminProject.Says());
        using var plan = host.Prepare(project.Folder, AdminProject.Request()).Plan!;
        var launch = host.LaunchAsync(plan, default);
        using var process = await project.ServerAsync();
        var (server, problem) = await launch;
        Assert.Equal(Environment.IsPrivilegedProcess, server != null);
        if (server == null) Assert.Contains("does not have administrator rights", problem);
        else
        {
            Assert.Equal(process.Id, server.Id);
            Assert.True(CliProcess.IsElevated(server.Id));
            server.Dispose();
        }
        Assert.True(process.WaitForExit(5000));
    }

    [Fact]
    public void RightsAreReadFromTheProcess()
    {
        Assert.Equal(Environment.IsPrivilegedProcess, CliProcess.IsElevated(Environment.ProcessId));
        Assert.Null(CliProcess.IsElevated(int.MaxValue));
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("game")]
    [InlineData("admin")]
    [InlineData("silent")]
    [InlineData("cancel")]
    [InlineData("slow")]
    public async Task AFailedOrCancelledStartLeavesNothingBehind(string what)
    {
        var project = Project();
        var host = project.Host(AdminProject.Starts + what switch
        {
            "exit" => "[Console]::Error.WriteLine('Possible controller PID 7'); exit 1", "game" => AdminProject.Says(game: "7"), "admin" => AdminProject.Says(admin: "False"),
            "silent" => "", _ => "Start-Sleep 60"
        }, _ => true);
        if (what == "slow") host = new AdminMcp { Elevated = true, RightsOf = host.RightsOf, Run = host.Run, Limit = TimeSpan.FromSeconds(6) };
        using var plan = host.Prepare(project.Folder, AdminProject.Request()).Plan!;
        using var stop = new CancellationTokenSource();
        var launch = host.LaunchAsync(plan, stop.Token);
        using var process = await project.ServerAsync();
        if (what == "cancel")
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
        }
        else
        {
            var (server, problem) = await launch;
            Assert.Null(server);
            if (what == "exit") Assert.Contains("Possible controller PID 7", problem);
        }
        Assert.True(process.WaitForExit(5000));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAServerThatItStartedEndsWithTheTask(bool own)
    {
        var project = Project();
        using var earlier = Process.Start(new ProcessStartInfo("ping", "-n 90 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var host = project.Host(own ? AdminProject.Starts + AdminProject.Says() : AdminProject.Says(earlier.Id.ToString()), _ => true);
            using var plan = host.Prepare(project.Folder, AdminProject.Request()).Plan!;
            var launch = host.LaunchAsync(plan, default);
            if (own) (await project.ServerAsync()).Dispose();
            var (server, problem) = await launch;
            Assert.True(server != null, problem);
            Assert.Equal(own, server.IsOwn);
            using var process = Process.GetProcessById(server.Id);
            Assert.True(server.Runs);
            server.Dispose();
            Assert.Equal(own, process.WaitForExit(own ? 5000 : 300));
        }
        finally { earlier.Kill(); }
    }

    /// <summary>The same for Codex and Claude, over the connection that the agent's own process gets.</summary>
    internal static async Task VerifyAsync(string end, AgentTasks tasks, AdminProject project, Func<object, Task<JsonElement>> call, HandClock clock, Func<Task> finish, Func<Task>? assess = null)
    {
        Task<JsonElement> Ask(object args) => call(new { name = OnDemandTools.Use, arguments = new { tool = AdminMcp.Tool, arguments = args, guide = AdminMcp.Group.Code } });
        var request = new { game_pid = AdminProject.Game, reason = "Check `the` game" };
        var asked = 0;
        // Another test can shorten the wait after which a task counts as quiet, and that notice is none of these requests.
        tasks.NeedsUser += (_, text) => { if (text.Contains("administrator", StringComparison.Ordinal)) Interlocked.Increment(ref asked); };
        Assert.True((await call(new { name = AdminMcp.Tool, arguments = request })).Bool("isError")); // Not without its rules.
        var pending = Ask(request);
        if (assess != null) await assess();
        AgentReport? report = null;
        for (var until = DateTime.UtcNow.AddSeconds(8); (report = tasks.NextReport()) == null; await Task.Delay(10)) Assert.True(DateTime.UtcNow < until);
        // Regardless of the guardian verdict, only a user can approve this exact start.
        Assert.Equal(tasks.ApproveSafeCommands, report.CommandReview!.Contains(SafeCommand.Explain(CommandConcern.AdminConsent)));
        Assert.Contains(AdminMcp.Launcher, report.CommandReview);
        Assert.Contains($"--game-pid {AdminProject.Game}", report.CommandReview);
        Assert.Contains("any code as administrator", report.CommandReview);
        Assert.Contains("Check `the` game", report.CommandReview);
        Assert.Null(report.Check);
        Assert.NotNull(report.CommandReview);
        Assert.Contains("No matching", tasks.AnswerCommand(report, true)); // Not shown yet.
        Assert.False(pending.IsCompleted);
        tasks.Reported(report.Id);
        var heard = tasks.CaptureCommand();
        Assert.Contains("voice", tasks.AnswerSpokenCommand(heard, true));
        Assert.False(pending.IsCompleted);
        Assert.Empty(project.Started);
        // Another start cannot slip in under the same approval.
        Assert.Contains("still open", (await Ask(new { game_pid = AdminProject.Game + 1, reason = "x" })).GetRawText());
        Process? server = null;
        switch (end)
        {
            case "approve":
                clock.Advance(AgentTasks.AdminCall);
                Assert.Contains("Still waiting", (await pending).GetRawText());
                pending = Ask(request);
                tasks.AnswerCommand(report, true);
                server = await project.ServerAsync();
                var ready = await pending;
                Assert.False(ready.Bool("isError"), ready.GetRawText());
                Assert.Contains($"process {server.Id}", ready.GetRawText());
                Assert.Contains($"process {server.Id}", (await Ask(request)).GetRawText());
                Assert.Equal(1, asked);
                // The approval was for one start.
                var again = Ask(new { request.game_pid, request.reason, restart = true });
                for (var until = DateTime.UtcNow.AddSeconds(8); (report = tasks.NextReport()) == null; await Task.Delay(10)) Assert.True(DateTime.UtcNow < until);
                tasks.Reported(report.Id);
                tasks.AnswerCommand(report, false);
                Assert.True((await again).Bool("isError"));
                Assert.Equal(2, asked);
                Assert.False(server.HasExited);
                break;
            case "deny":
                tasks.AnswerSpokenCommand(heard, false);
                break;
            case "expire":
                clock.Advance(AgentTasks.AdminDecision);
                break;
            case "controls off":
                tasks.Desktop = null;
                break;
        }
        if (end is "deny" or "expire")
        {
            Assert.Contains(end == "expire" ? "" : "did not approve", (await pending).GetRawText());
            Assert.True((await Ask(request)).Bool("isError"));
        }
        if (end == "controls off") await pending.ContinueWith(_ => { });
        Assert.Equal(end == "approve" ? 1 : 0, project.Started.Count);
        if (end != "approve") Assert.Equal(1, asked);
        await finish();
        if (end == "stop") await pending.ContinueWith(_ => { });
        // An answer that comes too late starts nothing.
        Assert.Contains("No matching", tasks.AnswerCommand(report, true));
        Assert.Equal(end == "approve" ? 1 : 0, project.Started.Count);
        if (server != null)
            using (server) Assert.True(server.WaitForExit(5000));
    }
}

public sealed partial class AgentTasksTests
{
    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    [InlineData("expire")]
    [InlineData("controls off")]
    [InlineData("stop")]
    public async Task ACodexTaskStartsItsServerAsAdministratorOnlyAfterTheUserApproves(string end)
    {
        var project = new AdminProject(_wow);
        var clock = new HandClock(DateTimeOffset.UtcNow);
        var codex = new Codex(_wow) { RunsHere = true, Picked = end != "stop" };
        var guardian = new Guardian();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var connected = new TaskCompletionSource<CodexMcpHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state, clock)
        {
            Desktop = new TestDesktop(), AdminMcp = project.Host(AdminProject.Starts + AdminProject.Says(), _ => true), ApproveSafeCommands = true,
            ConnectPc = (_, tools, _) =>
            {
                var launch = new ProcessStartInfo();
                tools.ConfigureProcess(launch);
                http.DefaultRequestHeaders.Authorization = new("Bearer", launch.Environment[CodexMcpHost.TokenVariable]);
                tools.Listed.TrySetResult();
                connected.SetResult(tools);
                return Task.FromResult<ICodexAppServer>(codex);
            }
        };
        var sent = await Call(tasks, AgentTools.Send, new { project = _wow, app = "codex", message = "Test the game" });
        Assert.False(sent.Error, sent.Text);
        var host = await connected.Task.WaitAsync(Timeout);
        Assert.Contains(AdminMcp.Tool, host.Instructions(null));
        if (end == "deny") tasks.MainReviewer = () => new("session", "main", guardian, () => true);
        await AdminMcpTests.VerifyAsync(end, tasks, project, call => TaskAccessTests.InvokeAsync(http, host.Url,
            JsonSerializer.SerializeToNode(call)!.AsObject().Append(new("_meta", JsonSerializer.SerializeToNode(new { threadId = NewId }))).ToDictionary(p => p.Key, p => p.Value?.DeepClone())), clock, async () =>
        {
            if (end == "stop") Assert.False((await Call(tasks, AgentTools.Stop, new { id = tasks.Snapshot().Single().Id })).Error);
            else
            {
                codex.Status = "completed";
                await ReportAsync(tasks);
            }
        }, end != "deny" ? null : async () =>
        {
            var id = await guardian.Called.Task.WaitAsync(Timeout);
            Assert.Null(tasks.NextReport());
            Assert.Empty(project.Started);
            guardian.Respond(id);
        });
        Assert.Equal(end == "deny" ? 1 : 0, guardian.Count);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OtherTasksNeverHearOfAnAdministratorServer(bool elevated, bool launcher)
    {
        var folder = launcher ? _wow : _root.CreateSubdirectory("elsewhere").FullName;
        var project = new AdminProject(folder);
        var codex = new Codex(_wow) { RunsHere = true };
        var connected = new TaskCompletionSource<CodexMcpHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            Desktop = new TestDesktop(), AdminMcp = project.Host("", _ => true, elevated),
            ConnectPc = (_, tools, _) =>
            {
                tools.Listed.TrySetResult();
                connected.SetResult(tools);
                return Task.FromResult<ICodexAppServer>(codex);
            }
        };
        Assert.False((await Call(tasks, AgentTools.Send, new { project = _wow, app = "codex", message = "Go" })).Error);
        var host = await connected.Task.WaitAsync(Timeout);
        Assert.Equal(["access"], host.Groups().Select(g => g.Name));
        Assert.DoesNotContain(AdminMcp.Tool, host.Instructions(null));
        codex.Status = "completed";
        await ReportAsync(tasks);
    }
}
