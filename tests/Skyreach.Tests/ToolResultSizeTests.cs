using System.Text.Json;
using Skyreach.Core.Chat;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// What the tools about other chats answer. Every answer stays in the main chat and is read again with each later step, so by default it has only what the agent needs,
/// and one argument brings the rest.
/// </summary>
public sealed class ToolResultSizeTests(ITestOutputHelper output) : IDisposable
{
    private const string Reader = "00000000-0000-0000-0000-000000000000";
    private const int Chats = 60, Projects = 20;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-sizes-");
    public void Dispose() => _root.Delete(recursive: true);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    private string Project(int number) => _root.CreateSubdirectory("projects").CreateSubdirectory($"sample-project-{number:00}").FullName;
    private static string Text(string start, int length) => string.Concat(Enumerable.Repeat(start + " ", length / start.Length + 1))[..length];

    /// <summary>A Codex with many chats, one of them with three long turns.</summary>
    private sealed class Codex(ToolResultSizeTests test) : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        private object Thread(int number) => new
        {
            id = $"{number:00000000}-0000-0000-0000-000000000000", name = Text($"Chat {number:00} about the login page", 90), cwd = test.Project(number % Projects),
            updatedAt = DateTimeOffset.UtcNow.AddHours(-number).ToUnixTimeSeconds()
        };
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = Json(parameters);
            return Task.FromResult(Json(method switch
            {
                "thread/list" => new { data = Enumerable.Range(0, Chats).Where(n => data.Str("cwd") is var cwd && (cwd.Length == 0 || cwd == test.Project(n % Projects))).Select(Thread) },
                "project/list" => new { data = Array.Empty<object>() },
                "thread/read" => new { thread = Thread(int.Parse(data.Str("threadId")[..8])) },
                "thread/turns/list" => new
                {
                    data = Enumerable.Range(1, 3).Reverse().Select(n => new
                    {
                        id = $"turn-{n}", status = "completed", completedAt = 1_800_000_000 + n,
                        items = new object[]
                        {
                            new { type = "userMessage", id = $"u{n}", clientId = $"c{n}", content = new[] { new { type = "text", text = Text($"Question {n}", 3000) } } },
                            new { type = "agentMessage", id = $"a{n}", phase = "final_answer", text = Text($"Answer {n}", 3000) + $" END{n}" }
                        }
                    })
                },
                _ => (object)new { }
            }));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Twelve tasks that ended, as they are kept: the ninth has something open and its own worktree, and the tenth failed.</summary>
    private AgentTasks Tasks()
    {
        var state = _root.CreateSubdirectory("state").FullName;
        File.WriteAllText(Path.Combine(state, "interrupted-tasks.json"), JsonSerializer.Serialize(Enumerable.Range(1, 12).Select(n => new AgentTasks.Interrupted(
            $"task{n:0000}", "claude", $"chat-{n}", DateTime.UtcNow.AddHours(-20 + n), DateTime.UtcNow.AddHours(-19 + n), n == 10 ? "failed" : "completed", n == 10 ? "The build failed." : "",
            $"Fix the login page {n}", Text($"Title of the chat {n}", 90), Project(1), Text($"Task text {n}", 900), Text($"Written {n}", 900), null,
            Overrides: new("tier:flagship", "high"), Actual: new("claude-opus-5-6", "high"), Attention: n == 9 ? "Login failed." : n == 2 ? "The user has to log in." : null,
            Place: n == 9 ? new(Project(1), Project(2), Project(2), "skyreach/task0009") : null))));
        var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new Codex(this)), state);
        tasks.Start();
        return tasks;
    }

    private async Task<JsonElement> CallAsync(AgentTasks tasks, string tool, object args)
    {
        var result = await tasks.CallAsync(tool, Json(args), true, default);
        Assert.False(result.Error, result.Text);
        output.WriteLine($"size {tool} {JsonSerializer.Serialize(args)}: {result.Text.Length}");
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }

    private static bool Has(JsonElement value, string name) => value.TryGetProperty(name, out _);

    [Fact]
    public async Task EndedTasksAreShortAndOneIdBringsAllOfATask()
    {
        await using var tasks = Tasks();
        var sent = await tasks.CallAsync(AgentTools.Send, Json(new { project = Project(3), app = "codex", message = Text("Draft text", 900), when = "now", dispatch = "confirm", notes = "Only the login page", summary = "Draft" }), true, default);
        Assert.False(sent.Error, sent.Text);
        var status = await CallAsync(tasks, AgentTools.Status, new { });
        // Only the draft is current. The two failures need decisions. The login reminder by itself does not.
        var draft = Assert.Single(status.Items("tasks"));
        Assert.Equal(("Only the login page", true, true), (draft.Str("notes"), draft.Bool("is_draft"), draft.Str("task").StartsWith("Draft text", StringComparison.Ordinal)));
        Assert.All(new[] { "id", "app", "project", "state", "delivery", "can_steer", "can_stop", "summary", "since" }, name => Assert.True(Has(draft, name), $"{name}: {draft}"));
        Assert.Equal(["task0010", "task0009"], status.Items("need_decision").Select(t => t.Str("id")));
        var failed = status.Items("need_decision").First();
        Assert.Equal(("task0010", "failed", "The build failed.", "chat-10"), (failed.Str("id"), failed.Str("state"), failed.Str("problem"), failed.Str("chat_id")));
        Assert.False(Has(status.Prop("rest"), "follow_ups"));
        Assert.Equal(10, status.Prop("rest").Num("ended"));

        // A list has what continues, repairs and settle_task need, and no long text.
        var followUps = await CallAsync(tasks, AgentTools.Status, new { list = AgentTools.FollowUps });
        Assert.Equal(["task0009"], followUps.Items("tasks").Select(t => t.Str("id")));
        var open = followUps.Items("tasks").First();
        Assert.Equal(("completed", "Login failed.", "chat-9", "skyreach/task0009", "review", "0"), (open.Str("state"), open.Str("attention"), open.Str("chat_id"), open.Str("branch"), open.Str("owner"), open.Str("revision")));
        var over = await CallAsync(tasks, AgentTools.Status, new { list = AgentTools.EndedTasks });
        Assert.Equal((11, 10, true), ((int)over.Num("total")!, over.Items("tasks").Count(), Has(over, "next_skip")));
        Assert.All(over.Items("tasks").Concat(followUps.Items("tasks")), t => Assert.All(new[] { "task", "requested", "actual", "result" }, name => Assert.False(Has(t, name), name)));
        var all = await CallAsync(tasks, AgentTools.Status, new { search = "LOGIN fix" });
        Assert.Equal((12, 10), ((int)all.Num("total")!, (int)all.Num("next_skip")!));
        Assert.Equal(["task0002", "task0001"], (await CallAsync(tasks, AgentTools.Status, new { search = "LOGIN fix", skip = 10 })).Items("tasks").Select(t => t.Str("id")));
        Assert.Empty((await CallAsync(tasks, AgentTools.Status, new { search = "login nowhere" })).Items("tasks"));
        Assert.True((await tasks.CallAsync(AgentTools.Status, Json(new { list = "nope" }), true, default)).Error);

        // The id brings the rest, also of a task that the list leaves out.
        foreach (var id in new[] { "task0009", "task0002", "task0001" })
        {
            var whole = Assert.Single((await CallAsync(tasks, AgentTools.Status, new { id })).Items("tasks"));
            Assert.Equal((id, true), (whole.Str("id"), whole.Str("task").StartsWith("Task text", StringComparison.Ordinal)));
            Assert.Equal("claude-opus-5-6", whole.Prop("actual").Str("Model"));
            Assert.StartsWith("Written", whole.Str("result"));
        }
        Assert.True((await tasks.CallAsync(AgentTools.Status, Json(new { id = "nope" }), true, default)).Error);
    }

    [Fact]
    public async Task FindChatsShowsTheLatestAndAllBringsTheRest()
    {
        await using var tasks = Tasks();
        var found = await CallAsync(tasks, AgentTools.Find, new { });
        Assert.Equal(Projects, found.Items("projects").Count());
        Assert.Equal((15, true), (found.Items("latest_chats").Count(), found.Bool("more_chats")));
        Assert.All(found.Items("latest_chats"), c => Assert.True(Has(c, "id") && Has(c, "app") && Has(c, "project") && Has(c, "active") && c.Str("title").Length <= 61));
        Assert.Equal(40, (await CallAsync(tasks, AgentTools.Find, new { all = true })).Items("latest_chats").Count());

        var searched = await CallAsync(tasks, AgentTools.Find, new { search = "login" });
        Assert.Equal((15, true), (searched.Items("chats").Count(), searched.Bool("more")));
        Assert.Equal(40, (await CallAsync(tasks, AgentTools.Find, new { search = "login", all = true })).Items("chats").Count());
        var ofProject = await CallAsync(tasks, AgentTools.Find, new { project = Project(1) });
        Assert.Equal((3, false), (ofProject.Items("chats").Count(), Has(ofProject, "more")));
        Assert.All(ofProject.Items("chats"), c => Assert.False(Has(c, "project")));
    }

    [Fact]
    public async Task ReadChatShortensOlderMessagesAndFullBringsMore()
    {
        await using var tasks = Tasks();
        var read = (await CallAsync(tasks, AgentTools.ReadChat, new { chat = Reader })).Items("messages").Select(m => m.Str("text")).ToList();
        Assert.Equal(6, read.Count);
        Assert.All(read.Take(4), t => Assert.InRange(t.Length, 300, 301));
        Assert.All(read.TakeLast(2), t => Assert.InRange(t.Length, 1200, 1201));
        var full = (await CallAsync(tasks, AgentTools.ReadChat, new { chat = Reader, full = true })).Items("messages").Select(m => m.Str("text")).ToList();
        Assert.EndsWith("END3", full[^1]);
        Assert.EndsWith("END1", full[1]);
    }

    [Theory]
    [InlineData("Codex")]
    [InlineData("Claude Code")]
    [InlineData("Antigravity")]
    public async Task LargerLocalWorkIsDelegatedAndSpeechStaysFirst(string agent)
    {
        await using var tasks = Tasks();
        await using var host = new CodexMcpHost(presentation: true) { Agents = tasks };
        var text = host.Instructions(null, agent).ReplaceLineEndings(" ");
        Assert.Contains("searching long logs, reading through a repository or analysing session files", text);
        Assert.Contains("work \"read\" and project \"side\", or the project it is about", text);
        // A quick check, the screen and disabled side chats stay with the main chat.
        Assert.Contains("one or two commands with little output", text);
        Assert.Contains("the user's screen, this chat's pictures", text);
        Assert.Contains("if disabled, do the work yourself and never retry delegation", text);
        // Codex runs the calls of a step only when the whole step is written, so no text may ask for speech together with the long answer.
        var speech = text.IndexOf("first call speak with one short sentence", StringComparison.Ordinal);
        Assert.InRange(text.IndexOf("do not need each other's results in one step", StringComparison.Ordinal), speech, int.MaxValue);
        Assert.Contains("Call speak as soon as the first useful sentence is ready, before writing the longer display_message", text);
    }
}
