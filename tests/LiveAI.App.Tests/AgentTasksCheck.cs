using System.Diagnostics;
using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Chat.Antigravity;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

/// <summary>
/// Opt-in: set LIVEAI_TEST_AGENTS=1. A real LiveAI chat finds a test project from a loose description and sends it a task,
/// and the result comes back. With two projects, it also answers an ordinary question while both work.
/// The chats are archived, and the projects and their folders are deleted.
/// </summary>
public class AgentTasksCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    [SkippableFact]
    public Task ALooselyNamedProjectGetsATaskAndReportsBack() => CheckAsync(
        "LiveAI integration test. In my penguin feeding tool, ask which time is written in feeding.txt. It must not change any file.", 1);

    [SkippableFact]
    public Task TwoProjectsWorkWhileTheUserChats() => CheckAsync(
        "LiveAI integration test. In my penguin feeding tool, and also in my lighthouse lamp project, ask it to first run Start-Sleep -Seconds 20 once and then " +
        "tell me the time written in the txt file. They must not change any file.", 2);

    [SkippableFact]
    public Task ClaudeCodeGetsATaskWhenTheUserNamesIt() => CheckAsync(
        "LiveAI integration test. In my penguin feeding tool, ask Claude which time is written in feeding.txt. It must not change any file.", 1, claude: true);

    /// <summary>Claude Code keeps chats in a folder named after the project's path. This test's folder has a unique name.</summary>
    private static void ForgetClaudeChats(string testFolder)
    {
        var projects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        foreach (var folder in Directory.GetDirectories(projects, $"*{testFolder.Replace('.', '-')}*")) Directory.Delete(folder, recursive: true);
    }

    private async Task CheckAsync(string question, int projects, bool claude = false)
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(170));
        var root = Directory.CreateTempSubdirectory("liveai-agents-");
        var all = new[]
        {
            (Name: "zx-quokka-ledger", Readme: "给水族馆记录企鹅喂食时间的小工具。", File: "feeding.txt", Time: "07:45"),
            (Name: "zx-heron-beam", Readme: "Schedules the lamp of a lighthouse.", File: "lamp.txt", Time: "21:10")
        }.Take(projects).ToList();
        string Folder(string name) => Path.Combine(root.FullName, name);
        foreach (var project in all)
        {
            root.CreateSubdirectory(project.Name);
            File.WriteAllText(Path.Combine(Folder(project.Name), "README.md"), $"# {project.Name}\n\n{project.Readme}\n");
            File.WriteAllText(Path.Combine(Folder(project.Name), project.File), $"Next: {project.Time}\n");
        }
        var find = new WindowsDesktop().FindBundledCodex;
        await using var server = await CodexAppServer.StartAsync(timeout.Token, find());
        var projectIds = new List<string>();
        var ownChat = "";
        try
        {
            foreach (var project in all)
                if (await CodexProjects.EnsureAsync(server, new ChatProject(Folder(project.Name), project.Name, ""), timeout.Token) is { } id) projectIds.Add(id);
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token, find()), root.FullName,
                // An empty list of chats keeps the user's own ones out of this test.
                claude ? [new ClaudeTasks(new ClaudeSessions(root.FullName, []), ClaudeCli.Find)] : []);
            await using var chat = new CodexAppServerBackend(find) { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<(bool, string)> done = new();
            var reply = "";
            chat.ChatOpened += id => ownChat = id;
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            agents.Sending += title => log.WriteLine($"Sending to {title}");
            chat.Start();
            var session = await opened.Task.WaitAsync(timeout.Token);
            async Task SayAsync(ChatRequest request)
            {
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var started = DateTime.UtcNow;
                chat.RequestSend(request);
                Assert.Equal((true, ""), await done.Task.WaitAsync(timeout.Token));
                log.WriteLine($"{(DateTime.UtcNow - started).TotalSeconds:F1}s {reply}");
            }
            await SayAsync(new(session.Id, question, []));
            if (projects > 1)
            {
                var working = agents.OwnsRunningTask;
                await SayAsync(new(session.Id, "Meanwhile: what is 17 times 3? Answer with the number only.", []));
                Assert.Contains("51", reply);
                Assert.True(working);
            }
            var results = "";
            for (var i = 0; i < projects; i++)
            {
                AgentReport? report;
                while ((report = agents.NextReport()) == null) await Task.Delay(200, timeout.Token);
                log.WriteLine(report.Text);
                Assert.Contains("\"state\": \"completed\"", report.Text);
                Assert.Equal(claude, Directory.GetDirectories(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects"),
                    $"*{root.Name.Replace('.', '-')}*").Length > 0);
                await SayAsync(new(session.Id, report.Text, []) { Report = true });
                agents.Reported(report.Id);
                results += reply;
            }
            Assert.All(all, project => Assert.Contains(project.Time, results));
            Assert.All(all, project => Assert.Equal($"Next: {project.Time}\n", File.ReadAllText(Path.Combine(Folder(project.Name), project.File))));
            if (File.Exists(Path.Combine(root.FullName, "project-summaries.json"))) log.WriteLine(File.ReadAllText(Path.Combine(root.FullName, "project-summaries.json")));
        }
        finally
        {
            var chats = new List<string>();
            foreach (var project in all)
                chats.AddRange((await server.CallAsync("thread/list", new { limit = 10, cwd = Folder(project.Name) }, CancellationToken.None)).Items("data").Select(t => t.Str("id")));
            if (ownChat.Length > 0) chats.Add(ownChat);
            foreach (var threadId in chats)
                try { await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine($"Could not archive {threadId}: {error.Message}"); }
            if (claude) ForgetClaudeChats(root.Name);
            foreach (var projectId in projectIds)
                try { await server.CallAsync("project/delete", new { projectId }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine($"Could not delete the project: {error.Message}"); }
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>A new Claude Code chat, the same chat resumed, and then open in another process while it works.</summary>
    [SkippableFact]
    public async Task ClaudeChatsTakeTasksWhetherOpenOrClosed()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var root = Directory.CreateTempSubdirectory("liveai-claude-");
        var folder = root.CreateSubdirectory("zx-otter-log").FullName;
        File.WriteAllText(Path.Combine(folder, "otters.txt"), "Next: 06:20\n");
        var claude = new ClaudeTasks(ClaudeSessions.Local(), ClaudeCli.Find);
        var chat = Guid.NewGuid().ToString();
        Process? open = null;
        try
        {
            async Task<string> Run(Func<ClaudeTasks.Relay, Task<RelayResult>> work)
            {
                var started = DateTime.UtcNow;
                await using var relay = claude.NewRelay();
                var result = await work(relay);
                log.WriteLine($"{(DateTime.UtcNow - started).TotalSeconds:F1}s sent={result.Sent} error={result.Error} answer={result.Answer}");
                Assert.Null(result.Error);
                return result.Answer;
            }
            Assert.Contains("06:20", await Run(r => r.StartAsync(chat, folder, "LiveAI test chat", "manual", "LiveAI integration test. Read otters.txt and reply only with its time. The code word is PINE.", timeout.Token)));
            await Task.Delay(ClaudeTasks.ListFor, timeout.Token);
            var session = await claude.GetAsync(chat, timeout.Token);
            Assert.Equal("LiveAI test chat", session?.Title);
            Assert.Contains("PINE", await Run(r => r.SendAsync(session!, "aaaa0001", "Reply only with the code word.", timeout.Token)));

            var info = ClaudeCli.WorkCommand(ClaudeCli.Find()!, folder, chat, "auto", null);
            open = Process.Start(info)!;
            _ = open.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            _ = open.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await open.StandardInput.WriteLineAsync(ClaudeCli.Input(new(chat, "Run a shell command that sleeps for 12 seconds, then reply only with BIRCH.", [])));
            await open.StandardInput.FlushAsync();
            while (!claude.Busy(chat)) await Task.Delay(100, timeout.Token);
            await Task.Delay(3000, timeout.Token);
            var answer = await Run(r => r.SendAsync(session!, "aaaa0002", "“测试”：把暗号倒过来写，只回复结果。The code word is still PINE.", timeout.Token));
            Assert.Contains("ENIP", answer);
        }
        finally
        {
            if (open != null)
            {
                open.Kill(entireProcessTree: true);
                await open.WaitForExitAsync();
                open.Dispose();
            }
            ForgetClaudeChats(root.Name);
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>Shows LiveAI's chat only the test folder, so the user's own titles stay out of the test.</summary>
    private sealed class OneFolder(IOtherAgent agent, string folder) : IOtherAgent
    {
        public string App => agent.App;
        public string Name => agent.Name;
        public string? CannotStart(string other) => other.Equals(folder, StringComparison.OrdinalIgnoreCase) ? agent.CannotStart(other) : "Not in this test.";
        public async Task<List<OtherChat>> ChatsAsync(CancellationToken token) =>
            (await agent.ChatsAsync(token)).Where(c => c.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)).ToList();
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => agent.HistoryAsync(chat, token);
        public bool Busy(string id) => agent.Busy(id);
        public IOtherRelay NewRelay() => agent.NewRelay();
    }

    /// <summary>
    /// Set LIVEAI_TEST_ANTIGRAVITY to a folder that is a project in Antigravity, kept for tests, with the time 19:35 in heron.txt.
    /// Antigravity has to be open. The test chats stay in it, and its sidecar is off afterwards.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AntigravityTakesTasksInItsTestProject(bool throughCodex)
    {
        var folder = Environment.GetEnvironmentVariable("LIVEAI_TEST_ANTIGRAVITY") ?? "";
        Skip.If(folder.Length == 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(160));
        var store = AntigravityStore.Local();
        var bridge = new AntigravityBridge(store.Config);
        var agent = new OneFolder(new AntigravityTasks(store, bridge), folder);
        var state = Directory.CreateTempSubdirectory("liveai-agy-");
        var time = Stopwatch.StartNew();
        log.WriteLine($"{store.List().Count} chats in {time.ElapsedMilliseconds} ms");
        await bridge.SwitchAsync(true);
        try
        {
            var find = new WindowsDesktop().FindBundledCodex;
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token, find()), state.FullName, agent);
            async Task<string> ReportAsync()
            {
                AgentReport? report;
                while ((report = agents.NextReport()) == null) await Task.Delay(100, timeout.Token);
                agents.Reported(report.Id);
                log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s {report.Text[report.Text.IndexOf('{')..]}");
                Assert.Contains("\"state\": \"completed\"", report.Text);
                return report.Text;
            }
            if (throughCodex)
            {
                var chat = new CodexAppServerBackend(find) { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
                var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                string reply = "", ownChat = "";
                chat.ChatOpened += id => ownChat = id;
                chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
                chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
                chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
                chat.ResponseFinished += (ok, message) => { if (ok) done.TrySetResult(reply); else done.TrySetException(new Exception(message)); };
                chat.Start();
                try
                {
                    var session = await opened.Task.WaitAsync(timeout.Token);
                    chat.RequestSend(new(session.Id, "LiveAI integration test. In my bird notes project, have Antigravity tell me which time heron.txt says. Start a new chat there. It must not change any file.", []));
                    log.WriteLine(await done.Task.WaitAsync(timeout.Token));
                    Assert.Contains("19:35", await ReportAsync());
                }
                finally
                {
                    await chat.DisposeAsync(); // Codex archives no chat that is still open.
                    await using var server = await CodexAppServer.StartAsync(CancellationToken.None, find());
                    if (ownChat.Length > 0) await server.CallAsync("thread/archive", new { threadId = ownChat }, CancellationToken.None);
                }
                return;
            }
            async Task SendAsync(object args)
            {
                var sent = await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(args), true, timeout.Token);
                log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s {sent.Text}");
                Assert.False(sent.Error);
            }
            await SendAsync(new { project = folder, app = "antigravity", message = "LiveAI test. Run a shell command that waits 8 seconds, then read heron.txt and reply only with its time." });
            OtherChat? made = null;
            while ((made = (await agent.ChatsAsync(timeout.Token)).FirstOrDefault(c => c.Title.StartsWith("LiveAI test. Run", StringComparison.Ordinal) && agent.Busy(c.Id))) == null)
                await Task.Delay(100, timeout.Token);
            const string tricky = "“测试”：不要使用工具，原样回复这一行：\n100% \"q\" ^&| C:\\dir\\";
            await SendAsync(new { chat = made.Id, message = tricky });
            Assert.Contains("19:35", await ReportAsync());
            Assert.Contains("100%", await ReportAsync());

            await SendAsync(new { chat = made.Id, message = "LiveAI test. Run a shell command that waits 8 seconds, then reply only with OWL." });
            while (!agent.Busy(made.Id) || (await agent.HistoryAsync(made, timeout.Token)).Count(m => m.IsUser) < 3) await Task.Delay(100, timeout.Token);
            await agents.DisposeAsync();
            await using var restarted = new AgentTasks(_ => throw new CodexAppServerException("Not needed"), state.FullName, agent);
            restarted.Start();
            while (restarted.NextReport() == null) await Task.Delay(100, timeout.Token);
            log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s after a restart: {restarted.NextReport()!.Text}");
            Assert.Contains("OWL\"", restarted.NextReport()!.Text);
            Assert.Contains((await agent.HistoryAsync(made, timeout.Token)), m => m.IsUser && m.Text == tricky);
        }
        finally
        {
            await bridge.SwitchAsync(false);
            state.Delete(recursive: true);
        }
    }
}
