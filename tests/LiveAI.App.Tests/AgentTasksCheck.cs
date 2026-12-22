using LiveAI.Core.Chat;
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

    private async Task CheckAsync(string question, int projects)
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
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token, find()), root.FullName);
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
            foreach (var projectId in projectIds)
                try { await server.CallAsync("project/delete", new { projectId }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine($"Could not delete the project: {error.Message}"); }
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }
}
