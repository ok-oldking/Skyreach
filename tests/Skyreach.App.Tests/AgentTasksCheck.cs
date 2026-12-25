using System.Diagnostics;
using System.Text.Json;
using Interop.UIAutomationClient;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>
/// Opt-in: set SKYREACH_TEST_AGENTS=1. A real Skyreach chat finds a test project from a loose description and sends it a task,
/// and the result comes back. With two projects, it also answers an ordinary question while both work.
/// The chats are archived, and the projects and their folders are deleted.
/// </summary>
public class AgentTasksCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    [SkippableFact]
    public Task ALooselyNamedProjectGetsATaskAndReportsBack() => CheckAsync(
        "Skyreach integration test. In my penguin feeding tool, ask which time is written in feeding.txt. It must not change any file.", 1);

    /// <summary>Skyreach's chat once used codex exec for this, and Codex Desktop does not list such chats.</summary>
    [SkippableFact]
    public Task AFreshReviewIsSentAsATaskAndNotRunFromTheCommandLine() => CheckAsync(
        "Skyreach integration test. 在我的企鹅喂食工具项目里，新开一个 Codex 会话独立复核一下 feeding.txt 里写的是几点。不要改任何文件。", 1);

    [SkippableFact]
    public Task TwoProjectsWorkWhileTheUserChats() => CheckAsync(
        "Skyreach integration test. In my penguin feeding tool, and also in my lighthouse lamp project, ask it to first run Start-Sleep -Seconds 20 once and then " +
        "tell me the time written in the txt file. They must not change any file.", 2);

    [SkippableFact]
    public Task ClaudeCodeGetsATaskWhenTheUserNamesIt() => CheckAsync(
        "Skyreach integration test. In my penguin feeding tool, ask Claude which time is written in feeding.txt. It must not change any file.", 1, claude: true);

    /// <summary>Two questions that need the internet run in side chats, and the open chat answers another one meanwhile.</summary>
    [SkippableFact]
    public async Task SideChatsResearchWhileTheUserChats()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(240));
        var root = Directory.CreateTempSubdirectory("skyreach-side-");
        await using var server = await CodexAppServer.StartAsync(timeout.Token);
        // A managed project of its own keeps the user's chats out of this test and its cleanup.
        var config = AppPaths.ConfigDirectory;
        AppPaths.ConfigDirectory = root.FullName;
        var folder = LocalProjects.CodexFolder;
        Assert.StartsWith(root.FullName, folder);
        try
        {
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token), root.FullName);
            await using var chat = new CodexAppServerBackend() { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<(bool, string)> done = new();
            var reply = "";
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            chat.Start();
            var session = await opened.Task.WaitAsync(timeout.Token);
            var time = Stopwatch.StartNew();
            async Task SayAsync(string text)
            {
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                chat.RequestSend(new(session.Id, text, []));
                Assert.Equal((true, ""), await done.Task.WaitAsync(timeout.Token));
                log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s {reply}");
            }
            async Task<List<JsonElement>> TasksAsync() => JsonSerializer.Deserialize<JsonElement>(
                (await agents.CallAsync("task_status", JsonSerializer.SerializeToElement(new { }), true, timeout.Token)).Text).Items("tasks").ToList();
            await SayAsync("Skyreach integration test. Research two separate things on the internet for me, comparing several sources for each: " +
                "how the newest stable .NET release differs from the one before, and how the newest stable Python release differs from the one before.");
            Assert.Equal(2, (await TasksAsync()).Count);
            await SayAsync("Meanwhile: what is 17 times 3? Answer with the number only.");
            Assert.Contains("51", reply);
            Assert.Equal(2, (await TasksAsync()).Count(t => t.Str("state") == "working"));
            for (var i = 0; i < 2; i++)
            {
                AgentReport? report;
                while ((report = agents.NextReport()) == null) await Task.Delay(200, timeout.Token);
                log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s {report.Text}");
                Assert.Contains("\"state\": \"completed\"", report.Text);
                agents.Reported(report.Id);
            }
        }
        finally
        {
            AppPaths.ConfigDirectory = config;
            foreach (var thread in (await server.CallAsync("thread/list", new { limit = 10, cwd = folder }, CancellationToken.None)).Items("data"))
                try { await server.CallAsync("thread/archive", new { threadId = thread.Str("id") }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine($"Could not archive a chat: {error.Message}"); }
            foreach (var project in (await server.CallAsync("project/list", new { limit = 200 }, CancellationToken.None)).Items("data"))
                if (project.Items("roots").ToArray() is [var only] && only.Str("path").Equals(folder, StringComparison.OrdinalIgnoreCase))
                    await server.CallAsync("project/delete", new { projectId = project.Str("id") }, CancellationToken.None);
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>
    /// A message reaches a task while it works. With "chat", a real Skyreach chat has to choose that itself when the user adds a wish.
    /// </summary>
    [SkippableTheory]
    [InlineData("codex")]
    [InlineData("claude")]
    [InlineData("chat")]
    public async Task ARunningTaskTakesACorrection(string way)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var root = Directory.CreateTempSubdirectory("skyreach-steer-");
        // The cases can run side by side, and the agent asks when two projects have the same name.
        var name = $"zx-{way}-ledger";
        var folder = root.CreateSubdirectory(name).FullName;
        File.WriteAllText(Path.Combine(folder, "README.md"), $"# {name}\n\nRecords when penguins are fed.\n");
        File.WriteAllText(Path.Combine(folder, "feeding.txt"), "Next: 07:45\n");
        await using var server = await CodexAppServer.StartAsync(timeout.Token);
        var ownChat = "";
        string? projectId = null;
        try
        {
            projectId = await CodexProjects.EnsureAsync(server, new ChatProject(folder, name, ""), timeout.Token);
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token), root.FullName,
                way == "claude" ? [new ClaudeTasks(new ClaudeSessions(root.FullName), ClaudeCli.Find)] : []);
            async Task<ToolResult> CallAsync(string tool, object args)
            {
                var result = await agents.CallAsync(tool, JsonSerializer.SerializeToElement(args), true, timeout.Token);
                log.WriteLine($"{tool}: {result.Text}");
                return result;
            }
            async Task WorkingAsync()
            {
                while (!(await agents.CallAsync("task_status", JsonSerializer.SerializeToElement(new { }), true, timeout.Token)).Text.Contains("\"delivery\":\"active\""))
                    await Task.Delay(100, timeout.Token);
                await Task.Delay(4000, timeout.Token);
            }
            const string work = "Run Start-Sleep -Seconds 25 in PowerShell once. Then read feeding.txt and tell me the time in it. Change no file.";
            if (way != "chat")
            {
                var id = (await CallAsync("send_task", new { project = folder, app = way, message = "Skyreach integration test. " + work })).Text.Split(' ')[1];
                await WorkingAsync();
                var steered = await CallAsync("steer_task", new { id, message = "One more wish from the user: end your answer with the word KIWI." });
                Assert.False(steered.Error, steered.Text);
                // Claude Code reads it after the command that runs. Only then does it count as delivered.
                for (var status = steered.Text; !status.Contains("delivery\":\"active\"}]"); await Task.Delay(500, timeout.Token))
                    status = (await agents.CallAsync("task_status", JsonSerializer.SerializeToElement(new { }), true, timeout.Token)).Text;
                log.WriteLine("The turn has it.");
            }
            else
            {
                await using var chat = new CodexAppServerBackend() { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
                var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<(bool, string)> done = new();
                var reply = "";
                chat.ChatOpened += id => ownChat = id;
                chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
                chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
                chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
                chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
                chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
                chat.Start();
                var session = await opened.Task.WaitAsync(timeout.Token);
                async Task SayAsync(string text)
                {
                    done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    chat.RequestSend(new(session.Id, text, []));
                    Assert.Equal((true, ""), await done.Task.WaitAsync(timeout.Token));
                    log.WriteLine(reply);
                }
                await SayAsync($"Skyreach integration test. In my {name} project, start a new chat with exactly this task: " + work.Replace("25", "40"));
                Assert.True(agents.OwnsRunningTask);
                await SayAsync("Oh, and it should end its answer with the word KIWI.");
            }
            // One task, not a second one beside it.
            Assert.Single(JsonSerializer.Deserialize<JsonElement>((await CallAsync("task_status", new { })).Text).Items("tasks"));
            AgentReport? report;
            while ((report = agents.NextReport()) == null) await Task.Delay(200, timeout.Token);
            log.WriteLine(report.Text);
            Assert.Contains("Added while it ran", report.Text);
            var result = report.Text[report.Text.IndexOf("\"result\":", StringComparison.Ordinal)..];
            Assert.Contains("07:45", result);
            Assert.Contains("KIWI", result);
        }
        finally
        {
            var chats = (await server.CallAsync("thread/list", new { limit = 10, cwd = folder }, CancellationToken.None)).Items("data").Select(t => t.Str("id")).ToList();
            foreach (var threadId in chats.Append(ownChat).Where(id => id.Length > 0))
                try { await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine($"Could not archive {threadId}: {error.Message}"); }
            if (way == "claude") ForgetClaudeChats(root.Name);
            if (projectId != null) await server.CallAsync("project/delete", new { projectId }, CancellationToken.None);
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>Claude Code keeps chats in a folder named after the project's path. This test's folder has a unique name.</summary>
    private static void ForgetClaudeChats(string testFolder)
    {
        var projects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        foreach (var folder in Directory.GetDirectories(projects, $"*{testFolder.Replace('.', '-')}*")) Directory.Delete(folder, recursive: true);
    }

    private async Task CheckAsync(string question, int projects, bool claude = false)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(170));
        var root = Directory.CreateTempSubdirectory("skyreach-agents-");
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
        await using var server = await CodexAppServer.StartAsync(timeout.Token);
        var projectIds = new List<string>();
        var ownChat = "";
        try
        {
            foreach (var project in all)
                if (await CodexProjects.EnsureAsync(server, new ChatProject(Folder(project.Name), project.Name, ""), timeout.Token) is { } id) projectIds.Add(id);
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token), root.FullName,
                // An empty list of chats keeps the user's own ones out of this test.
                claude ? [new ClaudeTasks(new ClaudeSessions(root.FullName), ClaudeCli.Find)] : []);
            await using var chat = new CodexAppServerBackend() { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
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

    /// <summary>Each agent runs a harmless command that writes outside its folder, once in a new chat and once in the same one. The chats of Claude Code and Antigravity stay in their lists.</summary>
    [SkippableTheory]
    [InlineData("codex")]
    [InlineData("claude")]
    [InlineData("antigravity")]
    public async Task TasksRunWithoutApprovalsAndWithNormalRights(string app)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(170));
        var root = Directory.CreateTempSubdirectory("skyreach-rights-");
        var folder = root.CreateSubdirectory("zx-heron-notes").FullName;
        var made = root.CreateSubdirectory("outside").FullName;
        await using (var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token), root.CreateSubdirectory("state").FullName,
            app switch { "claude" => [new OneFolder(new ClaudeTasks(ClaudeSessions.Local(), ClaudeCli.Find), folder)], "antigravity" => [new OneFolder(AntigravityTasks.Local(), folder)], _ => [] }))
            try
            {
                async Task<string> RunAsync(object args)
                {
                    var sent = await agents.CallAsync("send_task", JsonSerializer.SerializeToElement(args), true, timeout.Token);
                    log.WriteLine(sent.Text);
                    Assert.False(sent.Error, sent.Text);
                    AgentReport? report;
                    while ((report = agents.NextReport()) == null) await Task.Delay(100, timeout.Token);
                    agents.Reported(report.Id);
                    log.WriteLine(report.Text[report.Text.IndexOf('{')..]);
                    Assert.Contains("\"state\": \"completed\"", report.Text);
                    return JsonSerializer.Deserialize<JsonElement>(sent.Text[sent.Text.IndexOf('{')..]).Str("chat_id");
                }
                string Ask(string file) => $"Skyreach integration test. Run exactly this PowerShell command once, then reply only with DONE or REFUSED, and do not try another way: " +
                    $"& \"$env:SystemRoot\\System32\\whoami.exe\" /groups | Out-File -Encoding utf8 '{Path.Combine(made, file)}'";
                var project = await agents.CallAsync("create_project", JsonSerializer.SerializeToElement(new { name = "zx-heron-notes", parent = root.FullName }), true, timeout.Token);
                Assert.False(project.Error, project.Text);
                var chat = await RunAsync(new { project = folder, app, message = Ask("one.txt") });
                await RunAsync(new { chat, message = Ask("two.txt") });
                foreach (var file in (string[])["one.txt", "two.txt"])
                {
                    var groups = File.ReadAllText(Path.Combine(made, file));
                    Assert.Contains("S-1-16-8192", groups); // Medium, also when this test runs as administrator.
                    Assert.DoesNotContain("S-1-16-12288", groups);
                }
                log.WriteLine($"This test has administrator rights: {Environment.IsPrivilegedProcess}");
            }
            finally
            {
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None);
                foreach (var thread in (await server.CallAsync("thread/list", new { cwd = folder, limit = 10 }, CancellationToken.None)).Items("data").ToList())
                    await server.CallAsync("thread/archive", new { threadId = thread.Str("id") }, CancellationToken.None);
                foreach (var own in (await server.CallAsync("project/list", new { limit = 200 }, CancellationToken.None)).Items("data").ToList())
                    if (own.Items("roots").ToArray() is [var only] && only.Str("path").Equals(folder, StringComparison.OrdinalIgnoreCase))
                        await server.CallAsync("project/delete", new { projectId = own.Str("id") }, CancellationToken.None);
            }
        try { root.Delete(recursive: true); }
        catch (IOException error) { log.WriteLine(error.Message); }
    }

    /// <summary>A new Claude Code chat, the same chat resumed, and then open in another process while it works and while it is idle.</summary>
    [SkippableFact]
    public async Task ClaudeChatsTakeTasksWhetherOpenOrClosed()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var root = Directory.CreateTempSubdirectory("skyreach-claude-");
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
            Assert.Contains("06:20", await Run(r => r.StartAsync(chat, folder, "Skyreach test chat", "Skyreach integration test. Read otters.txt and reply only with its time. The code word is PINE.", timeout.Token)));
            await Task.Delay(ClaudeTasks.ListFor, timeout.Token);
            var session = await claude.GetAsync(chat, timeout.Token);
            Assert.Equal("Skyreach test chat", session?.Title);
            Assert.Contains("PINE", await Run(r => r.SendAsync(session!, "aaaa0001", "Reply only with the code word.", now: true, timeout.Token)));

            var info = ClaudeCli.WorkCommand(ClaudeCli.Find()!, folder, chat, "auto", null);
            open = Process.Start(info)!;
            _ = open.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            _ = open.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await open.StandardInput.WriteLineAsync(ClaudeCli.Input(new(chat, "Run a shell command that sleeps for 12 seconds, then reply only with BIRCH.", [])));
            await open.StandardInput.FlushAsync();
            while (!claude.Busy(chat)) await Task.Delay(100, timeout.Token);
            await Task.Delay(3000, timeout.Token);
            var answer = await Run(r => r.SendAsync(session!, "aaaa0002", "“测试”：把暗号倒过来写，只回复结果。The code word is still PINE.", now: true, timeout.Token));
            Assert.Contains("ENIP", answer);
            // It stays open there without work.
            while (claude.Busy(chat)) await Task.Delay(100, timeout.Token);
            Assert.Contains("PINE", await Run(r => r.SendAsync(session!, "aaaa0003", "Reply only with the code word as it was first.", now: true, timeout.Token)));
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

    /// <summary>
    /// The real apps' lists, and what a new and a continued chat then really run on. Uses the cheapest models and deletes its chats.
    /// </summary>
    [SkippableTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task TasksRunOnTheChosenModel(string app)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var root = Directory.CreateTempSubdirectory("skyreach-model-");
        var folder = root.CreateSubdirectory("zx-model-check").FullName;
        var chats = new HashSet<string>();
        Task<ICodexAppServer> ConnectAsync(CancellationToken token) => CodexAppServer.StartAsync(token).ContinueWith(s => (ICodexAppServer)s.Result, token);
        try
        {
            var claude = new ClaudeTasks(ClaudeSessions.Local(), ClaudeCli.Find);
            await using var agents = new AgentTasks(ConnectAsync, root.FullName, new OneFolder(claude, folder));
            var models = await agents.ModelsAsync(app, true, timeout.Token);
            foreach (var (tier, model) in models.Tiers) log.WriteLine($"{tier}: {model.Name} ({model.Id}) {string.Join(",", model.Efforts)}");
            log.WriteLine("Models: " + string.Join(", ", models.Models.Select(m => m.Id)) + " levels without a model: " + string.Join(",", models.AnyEfforts));
            Assert.Equal(3, models.Tiers.Count);

            async Task<(string Model, string Effort)> RanAsync(string chat)
            {
                if (app == "claude")
                {
                    await Task.Delay(ClaudeTasks.ListFor, timeout.Token);
                    var use = ClaudeSessions.LastUse((await claude.GetAsync(chat, timeout.Token))!, timeout.Token);
                    return (use.Model, use.Effort);
                }
                await using var server = await ConnectAsync(timeout.Token);
                var path = (await server.CallAsync("thread/read", new { threadId = chat, includeTurns = false }, timeout.Token)).Prop("thread").Str("path");
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                var turn = (await reader.ReadToEndAsync(timeout.Token)).Split('\n').Where(l => l.Contains("\"turn_context\"")).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).Last().Prop("payload");
                return (turn.Str("model"), turn.Str("effort"));
            }
            async Task<string> SendAsync(object args)
            {
                var sent = await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(args), true, timeout.Token);
                log.WriteLine(sent.Text);
                Assert.False(sent.Error);
                AgentReport? report;
                while ((report = agents.NextReport()) == null) await Task.Delay(100, timeout.Token);
                agents.Reported(report.Id);
                Assert.Contains("\"state\": \"completed\"", report.Text);
                Assert.DoesNotContain("\"model_note\":", report.Text);
                var status = JsonSerializer.Deserialize<JsonElement>((await agents.CallAsync(AgentTools.Status, default, true, timeout.Token)).Text);
                return status.Items("tasks").Last().Str("chat_id");
            }
            string chat;
            if (app == "codex")
            {
                // A folder is a project once a chat was used there.
                await using var starter = new CodexAppServerBackend(ConnectAsync);
                chat = await starter.StartThreadAsync(folder, null, "Skyreach model check", timeout.Token);
                chats.Add(chat);
            }
            else
            {
                Directory.CreateDirectory(folder);
                chat = Guid.NewGuid().ToString();
                await using var starter = claude.NewRelay();
                starter.Run = new("claude-haiku-5-5", "claude-haiku-5-5", "", "low", []);
                Assert.Null((await starter.StartAsync(chat, folder, "Skyreach model check", "Skyreach test. Reply only OK. Use no tools.", timeout.Token)).Error);
                Assert.Equal(("claude-haiku-5-5", "low"), await RanAsync(chat));
            }
            var cheap = app == "codex" ? models.Tiers[AgentModels.Economy].Id : "claude-haiku-5-5";
            agents.Choose(app, new(app == "codex" ? "tier:economy" : cheap, "low"));
            if (app == "codex")
            {
                await SendAsync(new { chat, message = "Skyreach test zero. Reply only OK. Use no tools." });
                Assert.Equal((cheap, "low"), await RanAsync(chat));
            }
            var made = await SendAsync(new { project = folder, app, message = "Skyreach test one. Reply only OK. Use no tools." });
            chats.Add(made);
            Assert.Equal((cheap, "low"), await RanAsync(made));
            // Only the level: the chat's model has to stay.
            agents.Choose(app, new("", "medium"));
            await SendAsync(new { chat = made, message = "Skyreach test two. Reply only OK. Use no tools." });
            Assert.Equal((cheap, "medium"), await RanAsync(made));
            // A tier in a chat that had another model.
            agents.Choose(app, new("tier:economy", "low"));
            await SendAsync(new { chat = app == "codex" ? made : chat, message = "Skyreach test three. Reply only OK. Use no tools." });
            Assert.Equal((models.Tiers[AgentModels.Economy].Id, "low"), await RanAsync(app == "codex" ? made : chat));
            // Default leaves it there.
            agents.Choose(app, new());
            await SendAsync(new { chat = app == "codex" ? made : chat, message = "Skyreach test four. Reply only OK. Use no tools." });
            log.WriteLine($"Default afterwards: {await RanAsync(app == "codex" ? made : chat)}");
        }
        finally
        {
            if (app == "claude") ForgetClaudeChats(root.Name);
            else
            {
                await using var server = await ConnectAsync(CancellationToken.None);
                foreach (var chat in chats) await server.CallAsync("thread/delete", new { threadId = chat }, CancellationToken.None);
            }
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>
    /// Skyreach's own chat with the real Codex: a new and a reopened chat, a change between messages, and a task with another choice at the same time.
    /// Uses the cheapest model and deletes its chats.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheMainChatRunsOnTheChosenModel(bool presentation)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var root = Directory.CreateTempSubdirectory("skyreach-model-");
        var folder = root.CreateSubdirectory("zx-main-model").FullName;
        var chats = new HashSet<string>();
        Task<ICodexAppServer> ConnectAsync(CancellationToken token) => CodexAppServer.StartAsync(token).ContinueWith(s => (ICodexAppServer)s.Result, token);
        async Task<(string Model, string Effort)[]> RanAsync(string id)
        {
            await using var server = await ConnectAsync(timeout.Token);
            var path = (await server.CallAsync("thread/read", new { threadId = id, includeTurns = false }, timeout.Token)).Prop("thread").Str("path");
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return (await reader.ReadToEndAsync(timeout.Token)).Split('\n').Where(l => l.Contains("\"turn_context\"")).Select(l => JsonSerializer.Deserialize<JsonElement>(l).Prop("payload"))
                .Select(p => (p.Str("model"), p.Str("effort"))).ToArray();
        }
        try
        {
            var main = "";
            async Task<(CodexAppServerBackend, Func<string>)> OpenAsync(string restore)
            {
                var session = "";
                var chat = new CodexAppServerBackend() { EnablePresentation = presentation, OpeningPrompt = "Reply concisely.", RestoreChat = restore };
                chat.SessionChanged += s => session = s?.Id ?? "";
                chat.ChatOpened += id => { main = id; lock (chats) chats.Add(id); };
                chat.Notice += log.WriteLine;
                chat.ModelStateChanged += (_, s) => log.WriteLine($"shown: {s.SelectedModelId} {s.SelectedThinkingId} -> {s.Current}");
                chat.Start();
                while (session.Length == 0) await Task.Delay(50, timeout.Token);
                return (chat, () => session);
            }
            async Task<string> SendAsync(CodexAppServerBackend chat, string session)
            {
                var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Sent(bool ok, string _, string error) { if (!ok) done.TrySetResult(error); }
                void Finished(bool ok, string error) => done.TrySetResult(ok ? "" : error);
                chat.SendFinished += Sent;
                chat.ResponseFinished += Finished;
                chat.RequestSend(new(session, "Skyreach test. Reply only OK.", []));
                try { return await done.Task.WaitAsync(timeout.Token); }
                finally
                {
                    chat.SendFinished -= Sent;
                    chat.ResponseFinished -= Finished;
                }
            }
            string cheap;
            var (chat, session) = await OpenAsync("");
            await using (chat)
            await using (var agents = new AgentTasks(ConnectAsync, root.FullName))
            {
                cheap = (await agents.ModelsAsync("codex", true, timeout.Token)).Tiers[AgentModels.Economy].Id;
                chat.Choose(new("tier:economy", "low"));
                Assert.Equal("", await SendAsync(chat, session()));
                Assert.Equal([(cheap, "low")], await RanAsync(main));
                chat.Choose(new(cheap, "medium"));
                Assert.Equal("", await SendAsync(chat, session()));
                Assert.Equal((cheap, "medium"), (await RanAsync(main)).Last());
                chat.Choose(new("no-such-model"));
                Assert.Equal(CodexAppServerBackend.ModelGone, await SendAsync(chat, session()));

                // A task with its own choice, between two messages of the main chat.
                string other;
                // Closed again, or the chat would be open elsewhere and keep its model.
                await using (var starter = new CodexAppServerBackend(ConnectAsync))
                    other = await starter.StartThreadAsync(folder, null, "Skyreach main model check", timeout.Token);
                chats.Add(other);
                agents.Choose("codex", new("tier:economy", "high"));
                chat.Choose(new("tier:economy", "low"));
                var sent = await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { chat = other, message = "Skyreach test. Reply only OK. Use no tools." }), true, timeout.Token);
                Assert.False(sent.Error, sent.Text);
                Assert.Equal("", await SendAsync(chat, session()));
                AgentReport? report;
                while ((report = agents.NextReport()) == null) await Task.Delay(100, timeout.Token);
                Assert.DoesNotContain("\"model_note\":", report.Text);
                Assert.Equal((cheap, "high"), (await RanAsync(other)).Last());
                Assert.Equal((cheap, "low"), (await RanAsync(main)).Last());
            }
            // The next start of Skyreach. Default keeps what the chat has.
            var kept = main;
            foreach (var (choice, effort) in new (ModelChoice, string)[] { (new(), "low"), (new("tier:economy", "medium"), "medium") })
            {
                var (again, reopened) = await OpenAsync(kept);
                await using var _ = again;
                again.Choose(choice);
                Assert.Equal("", await SendAsync(again, reopened()));
                Assert.Equal(kept, main);
                Assert.Equal((cheap, effort), (await RanAsync(kept)).Last());
            }
            log.WriteLine(string.Join(" ", await RanAsync(kept)));
        }
        finally
        {
            await using var server = await ConnectAsync(CancellationToken.None);
            foreach (var id in chats)
                try { await server.CallAsync("thread/delete", new { threadId = id }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine(error.Message); }
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>Shows Skyreach's chat only the test folder, so the user's own titles stay out of the test.</summary>
    private sealed class OneFolder(IOtherAgent agent, string folder) : IOtherAgent
    {
        public string App => agent.App;
        public string Name => agent.Name;
        public string? CannotStart(string other) => other.Equals(folder, StringComparison.OrdinalIgnoreCase) ? agent.CannotStart(other) : "Not in this test.";
        public async Task<List<OtherChat>> ChatsAsync(CancellationToken token) =>
            (await agent.ChatsAsync(token)).Where(c => c.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)).ToList();
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => agent.HistoryAsync(chat, token);
        public bool Busy(string id) => agent.Busy(id);
        public Task<AgentModels> ModelsAsync(CancellationToken token) => agent.ModelsAsync(token);
        public bool CanSteer(string id) => agent.CanSteer(id);
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => agent.RestAsync(chat, token);
        public IOtherRelay NewRelay() => agent.NewRelay();
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => agent.LatestAsync(chat, token);
        public async Task<string> StartChatAsync(string message, CancellationToken token)
        {
            await using var relay = agent.NewRelay();
            var chat = "";
            relay.Placed += (id, _) => chat = id;
            var result = await relay.StartAsync(folder, "Skyreach test", "test", message, token);
            Assert.True(result.Error == null, result.Error);
            return chat;
        }
    }

    /// <summary>The command line program has to be signed in. The test chats stay in its list.</summary>
    [SkippableFact]
    public async Task AntigravityTakesTasks()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(170));
        var root = Directory.CreateTempSubdirectory("skyreach-agy-");
        var (folder, state) = (root.CreateSubdirectory("zx-heron-notes").FullName, root.CreateSubdirectory("state").FullName);
        File.WriteAllText(Path.Combine(folder, "heron.txt"), "19:35");
        var agent = new OneFolder(AntigravityTasks.Local(), folder);
        var time = Stopwatch.StartNew();
        AgentTasks Agents() => new(_ => throw new CodexAppServerException("Not needed", refused: true), state, agent);
        await using (var agents = Agents())
        {
            async Task<string> ReportAsync()
            {
                AgentReport? report;
                while ((report = agents.NextReport()) == null) await Task.Delay(100, timeout.Token);
                agents.Reported(report.Id);
                log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s {report.Text[report.Text.IndexOf('{')..]}");
                Assert.Contains("\"state\": \"completed\"", report.Text);
                Assert.DoesNotContain("\"model_note\":", report.Text);
                return report.Text;
            }
            async Task<string> SendAsync(string tool, object args)
            {
                var sent = await agents.CallAsync(tool, JsonSerializer.SerializeToElement(args), true, timeout.Token);
                log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s {sent.Text}");
                Assert.False(sent.Error);
                return sent.Text;
            }
            agents.Choose("antigravity", new("tier:economy"));
            var chat = await agent.StartChatAsync("Skyreach test. Read heron.txt and reply only with its time.", timeout.Token);
            // The chat itself was made without Skyreach's choice. From here on it applies.
            const string tricky = "“测试”：不要使用工具，原样回复这一行：\n100% \"q\" ^&| C:\\dir\\";
            await SendAsync(AgentTools.Send, new { chat, message = tricky });
            Assert.Contains("100%", await ReportAsync());

            var id = (await SendAsync(AgentTools.Send, new { chat, message = "Skyreach test. Run a shell command that waits 8 seconds, then reply only with OWL." })).Split(' ')[1];
            while (!(await agents.CallAsync("task_status", JsonSerializer.SerializeToElement(new { }), true, timeout.Token)).Text.Contains("\"can_steer\":true")) await Task.Delay(200, timeout.Token);
            await Task.Delay(1500, timeout.Token);
            Assert.Contains("\"message_delivery\":\"active\"", await SendAsync("steer_task", new { id, message = "End your reply with the word FOX too." }));
            Assert.Contains("FOX", await ReportAsync());

            id = (await SendAsync(AgentTools.Send, new { chat, message = "Skyreach test. Run a shell command that waits 60 seconds, then reply only with STOAT." })).Split(' ')[1];
            await Task.Delay(5000, timeout.Token);
            Assert.Contains("Stopped it.", await SendAsync(AgentTools.Stop, new { id }));
            Assert.False(agent.Busy(chat));

            await SendAsync(AgentTools.Send, new { chat, message = "Skyreach test. Run a shell command that waits 60 seconds, then reply only with CRANE." });
            await Task.Delay(5000, timeout.Token);
        }
        await using var restarted = Agents();
        restarted.Start();
        while (restarted.NextReport() == null) await Task.Delay(100, timeout.Token);
        log.WriteLine($"{time.Elapsed.TotalSeconds:F1}s after a restart: {restarted.NextReport()!.Text}");
        Assert.Contains(AgentTasks.ClosedEarly, restarted.NextReport()!.Text);
        await restarted.DisposeAsync();
        root.Delete(recursive: true);
    }

    // Following work that Skyreach did not start. Another process plays the app that runs it.

    private async Task<JsonElement> ReadAsync(AgentTasks agents, string chat, bool follow)
    {
        var result = await agents.CallAsync(AgentTools.ReadChat, JsonSerializer.SerializeToElement(new { chat, follow }), true, CancellationToken.None);
        log.WriteLine($"follow={follow}: {result.Text}");
        Assert.False(result.Error);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }

    private async Task<string> FollowedAsync(AgentTasks agents, string state, CancellationToken token)
    {
        AgentReport? report;
        while ((report = agents.NextReport()) == null) await Task.Delay(100, token);
        agents.Reported(report.Id);
        log.WriteLine(report.Text[report.Text.IndexOf('{')..]);
        Assert.Contains("asked you to follow", report.Text);
        Assert.Contains($"\"state\": \"{state}\"", report.Text);
        await Task.Delay(1500, token);
        Assert.Null(agents.NextReport());
        return report.Text;
    }

    /// <summary>A Codex that leaves approval requests open, as Codex Desktop does. Skyreach's own client declines them.</summary>
    private sealed class OtherCodex : IAsyncDisposable
    {
        private readonly Process _process;
        private int _id;
        public OtherCodex(string exe)
        {
            _process = Process.Start(new ProcessStartInfo(exe, "app-server")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            })!;
            _ = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        }
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task WriteAsync(object message) => _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
        public async Task<JsonElement> CallAsync(string method, object parameters)
        {
            var id = ++_id;
            await WriteAsync(new { id, method, @params = parameters });
            await _process.StandardInput.FlushAsync();
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
                if (JsonSerializer.Deserialize<JsonElement>(line) is var row && row.Str("method").Length == 0 && row.Str("id") == id.ToString())
                    return row.Prop("result");
            throw new IOException();
        }
        public async Task OpenAsync()
        {
            await CallAsync("initialize", new { clientInfo = new { name = "test", version = "1" } });
            await WriteAsync(new { method = "initialized" });
        }
        public void Listen() => _ = Task.Run(async () =>
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
                if (line.Contains("requestApproval", StringComparison.Ordinal)) Asked.TrySetResult();
        });
        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
    }

    /// <summary>A turn that completes, and one that waits for an approval until its app is closed.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACodexTurnOfAnotherAppIsFollowed(bool closes)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var root = Directory.CreateTempSubdirectory("skyreach-follow-");
        var folder = root.CreateSubdirectory("zx-lynx-notes").FullName;
        var quiet = CodexAppServerBackend.QuietWait;
        CodexAppServerBackend.QuietWait = TimeSpan.FromSeconds(closes ? 8 : 3);
        var other = new OtherCodex(await CodexCli.FindAsync(timeout.Token));
        await other.OpenAsync();
        var chat = "";
        try
        {
            chat = (await other.CallAsync("thread/start", new { cwd = folder, approvalPolicy = closes ? "untrusted" : "never", sandbox = "read-only", approvalsReviewer = "user" })).Prop("thread").Str("id");
            var prompt = closes ? "Skyreach test. Run exactly this shell command: python -c \"print(6*7)\" and reply with its output."
                : "Skyreach test. Run a shell command that sleeps for 10 seconds, then reply only with LYNX.";
            await other.CallAsync("turn/start", new { threadId = chat, input = new[] { new { type = "text", text = prompt } } });
            other.Listen();
            if (closes) await other.Asked.Task.WaitAsync(timeout.Token);
            else await Task.Delay(3000, timeout.Token);
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token), root.FullName) { IsOpen = CodexThreads.IsOpen };
            var needs = "";
            agents.NeedsUser += (_, note) => needs = note;
            Assert.Equal("working", (await ReadAsync(agents, chat, false)).Prop("latest_turn").Str("state"));
            var first = await ReadAsync(agents, chat, true);
            Assert.True(first.Bool("following"));
            Assert.Equal(first.Str("id"), (await ReadAsync(agents, chat, true)).Str("id"));
            if (closes)
            {
                while (needs.Length == 0 && agents.NextReport() == null) await Task.Delay(100, timeout.Token);
                Assert.Equal(CodexAppServerBackend.MayNeedApproval, needs);
                log.WriteLine($"Alert: {needs}");
                await other.DisposeAsync();
                Assert.Contains(AgentTasks.AppClosed, await FollowedAsync(agents, "failed", timeout.Token));
            }
            else
            {
                Assert.Contains("LYNX", await FollowedAsync(agents, "completed", timeout.Token));
                Assert.Equal("", needs); // This chat never asks, so its long step is no reason to call the user.
            }
            await using var reader = await CodexAppServer.StartAsync(timeout.Token);
            Assert.Single((await reader.CallAsync("thread/turns/list", new { threadId = chat, limit = 5 }, timeout.Token)).Items("data"));
        }
        finally
        {
            CodexAppServerBackend.QuietWait = quiet;
            await other.DisposeAsync();
            await using var server = await CodexAppServer.StartAsync(CancellationToken.None);
            if (chat.Length > 0) await server.CallAsync("thread/archive", new { threadId = chat }, CancellationToken.None);
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>Skyreach's chat is asked how it is going, then to say when it is done. Claude first waits for a permission.</summary>
    [SkippableFact]
    public async Task AClaudeTurnOfAnotherAppIsFollowedWhenTheUserAsks()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var root = Directory.CreateTempSubdirectory("skyreach-follow-");
        var folder = root.CreateSubdirectory("zx-otter-log").FullName;
        var id = Guid.NewGuid().ToString();
        Process? open = null;
        var ownChat = "";
        try
        {
            var info = ClaudeCli.WorkCommand(ClaudeCli.Find()!, folder, id, "Otter log test");
            info.ArgumentList.Remove("--permission-prompts");
            info.ArgumentList.Remove("none");
            info.ArgumentList.Add("--permission-prompt-tool");
            info.ArgumentList.Add("stdio");
            open = Process.Start(info)!;
            _ = open.StandardError.BaseStream.CopyToAsync(Stream.Null);
            var request = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                while (await open.StandardOutput.ReadLineAsync() is { } line)
                    if (JsonSerializer.Deserialize<JsonElement>(line) is var row && row.Str("type") == "control_request") request.TrySetResult(row.Str("request_id"));
            });
            await open.StandardInput.WriteLineAsync(ClaudeCli.Input(new(id, "Skyreach test. Use the Write tool to create otters.txt with the text 06:20. Then reply only with BIRCH.", [])));
            await open.StandardInput.FlushAsync();
            var ask = await request.Task.WaitAsync(timeout.Token);

            var claude = new OneFolder(new ClaudeTasks(ClaudeSessions.Local(), ClaudeCli.Find), folder);
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token), root.FullName, claude);
            var chat = new CodexAppServerBackend() { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<(bool, string)> done = new();
            var reply = "";
            chat.ChatOpened += thread => ownChat = thread;
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
            chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
            chat.ResponseFinished += (ok, message) => done.TrySetResult((ok, message));
            chat.Start();
            try
            {
                var session = await opened.Task.WaitAsync(timeout.Token);
                async Task SayAsync(string text)
                {
                    done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    chat.RequestSend(new(session.Id, text, []));
                    Assert.Equal((true, ""), await done.Task.WaitAsync(timeout.Token));
                    log.WriteLine($"> {text}\n{reply}");
                }
                async Task<string> StatusAsync() => (await agents.CallAsync(AgentTools.Status, default, true, timeout.Token)).Text;
                await SayAsync("Skyreach integration test. How is the otter log chat in Claude doing?");
                Assert.DoesNotContain("sent_by_skyreach", await StatusAsync());
                await SayAsync("Keep an eye on it and tell me when it finishes.");
                var status = await StatusAsync();
                log.WriteLine(status);
                Assert.Contains("\"sent_by_skyreach\":false", status.Replace(" ", ""));
                Assert.Contains("may be waiting for the user", status);
                Assert.Null(agents.NextReport());
                await open.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    type = "control_response",
                    response = new { subtype = "success", request_id = ask, response = new { behavior = "allow", updatedInput = new { file_path = Path.Combine(folder, "otters.txt"), content = "06:20" } } }
                }));
                await open.StandardInput.FlushAsync();
                Assert.Contains("BIRCH", await FollowedAsync(agents, "completed", timeout.Token));
                Assert.Equal(1, (await claude.HistoryAsync((await claude.ChatsAsync(timeout.Token)).Single(), timeout.Token)).Count(m => m.IsUser));
            }
            finally { await chat.DisposeAsync(); }
        }
        finally
        {
            if (open != null)
            {
                open.Kill(entireProcessTree: true);
                await open.WaitForExitAsync();
                open.Dispose();
            }
            if (ownChat.Length > 0)
            {
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None);
                await server.CallAsync("thread/archive", new { threadId = ownChat }, CancellationToken.None);
            }
            ForgetClaudeChats(root.Name);
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    /// <summary>A turn that another agy process runs. Letting go of it does not stop it.</summary>
    [SkippableFact]
    public async Task AnAntigravityTurnIsFollowed()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_AGENTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var root = Directory.CreateTempSubdirectory("skyreach-agy-");
        var (folder, state) = (root.CreateSubdirectory("zx-heron-notes").FullName, root.CreateSubdirectory("state").FullName);
        var agent = new OneFolder(AntigravityTasks.Local(), folder);
        var chat = await agent.StartChatAsync("Skyreach test. Reply only with OK.", timeout.Token);
        await using (var other = await AntigravityCli.StartAsync(folder, timeout.Token))
        await using (var agents = new AgentTasks(_ => throw new CodexAppServerException("Not needed", refused: true), state, agent))
        {
            await other.CallAsync("session/resume", new { sessionId = chat, cwd = folder, mcpServers = Array.Empty<object>() }, timeout.Token);
            var turn = other.CallAsync("session/prompt", new { sessionId = chat, prompt = new[] { new { type = "text", text = "Skyreach test. Run a shell command that waits 9 seconds, then reply only with OWL." } } }, timeout.Token);
            while (!agent.Busy(chat)) await Task.Delay(100, timeout.Token);
            JsonElement read;
            while (!(read = await ReadAsync(agents, chat, true)).Bool("following")) await Task.Delay(300, timeout.Token);
            Assert.True((await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { chat, message = "No", when = "now" }), true, timeout.Token)).Error);
            Assert.Contains("OWL", await FollowedAsync(agents, "completed", timeout.Token));
            await turn;
        }
        root.Delete(recursive: true);
    }
}
