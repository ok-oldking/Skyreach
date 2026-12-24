using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class ClaudeCodeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Skyreach-ClaudeTests-");
    private ClaudeSessions Sessions => new(_root.FullName);
    private static string Uuid() => Guid.NewGuid().ToString();

    private (string Id, string File, string Cwd) Create(string folder, string title)
    {
        var cwd = _root.CreateSubdirectory(folder).FullName;
        var id = Uuid();
        var file = Path.Combine(_root.CreateSubdirectory($"projects/{folder}").FullName, id + ".jsonl");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            type = "user", cwd, sessionId = id, uuid = "first", message = new { content = "test prompt" }
        }) + "\n");
        if (title != "") File.AppendAllText(file, JsonSerializer.Serialize(new { type = "custom-title", sessionId = id, customTitle = title }) + "\n");
        return (id, file, cwd);
    }

    [Fact]
    public void DiscoversLocalChatsWithoutNestedAgents()
    {
        var cli = Create("one", "");
        var named = Create("two", "My name");
        var sub = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(cli.File)!, "subagents"));
        File.Copy(cli.File, Path.Combine(sub.FullName, Uuid() + ".jsonl"));
        var list = Sessions.List(default);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, s => s.Id == cli.Id && s.Title == "test prompt" && s.Project.Id == cli.Cwd);
        Assert.Contains(list, s => s.Id == named.Id && s.Title == "My name" && s.Project.Id == named.Cwd);
    }

    [Fact]
    public void CliTitlesAndPromptPreviewsSkipSetupInstructions()
    {
        var cli = Create("one", "");
        var prompts = new PromptHistory(Path.Combine(_root.FullName, "test-prompts.json"));
        prompts.Remember(cli.Id, "test prompt");
        var sessions = new ClaudeSessions(_root.FullName, prompts);
        void Add(object row) => File.AppendAllText(cli.File, JsonSerializer.Serialize(row) + "\n");
        Add(new { type = "user", sessionId = cli.Id, message = new { content = "actual question" } });
        Assert.Equal("actual question", Assert.Single(sessions.List(default)).Title);
        Add(new { type = "custom-title", sessionId = cli.Id, customTitle = "renamed" });
        Assert.Equal("renamed", Assert.Single(sessions.List(default)).Title);
    }

    [Fact]
    public void HistoryUsesTheSelectedBranchAndOnlyVisibleMessages()
    {
        var session = Create("one", "test");
        void Add(string type, string uuid, string parentUuid, object content, bool isMeta = false) =>
            File.AppendAllText(session.File, JsonSerializer.Serialize(new
            {
                sessionId = session.Id, uuid, parentUuid, type, isMeta, message = new { content }
            }) + "\n");
        Add("assistant", "old", "first", "discarded");
        Add("assistant", "a", "first", "yes");
        Add("user", "b", "a", new[] { new { type = "text", text = "<system-reminder>private</system-reminder>" },
            new { type = "text", text = "question" } });
        Add("user", "c", "b", "metadata", true);
        Add("assistant", "d", "c", new[] { new { type = "thinking", text = "private" }, new { type = "text", text = "**answer**" } });
        File.AppendAllText(session.File, "{\"type\":");
        var history = ClaudeSessions.History(Assert.Single(Sessions.List(default)), default);
        Assert.Equal(["test prompt", "yes", "question", "answer"], history.Select(m => m.Text));
        Assert.Contains("<strong>answer</strong>", history[^1].Html);
    }

    [Fact]
    public void HiddenCommandUsesStdinAndTheExactProjectAndSession()
    {
        var id = Uuid();
        var info = ClaudeCli.WorkCommand("claude.exe", _root.FullName, id, null);
        Assert.True(info.CreateNoWindow && !info.UseShellExecute);
        Assert.True(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
        Assert.Equal(_root.FullName, info.WorkingDirectory);
        Assert.Equal(id, info.ArgumentList.Last());
        Assert.Contains("--resume", info.ArgumentList);
        var input = ClaudeCli.Input(new("tab", "--desktop\n\"hello\" 世界", [[1, 2, 3]]));
        var parts = JsonSerializer.Deserialize<JsonElement>(input).Prop("message").Items("content").ToList();
        Assert.Equal("AQID", parts[0].Prop("source").Str("data"));
        Assert.Equal("--desktop\n\"hello\" 世界", parts[1].Str("text"));
    }

    [Fact]
    public void StreamsTextOnceAndRejectsAnUnexpectedSessionOrAnError()
    {
        var id = Uuid();
        var sent = 0;
        var text = new List<string>();
        var stream = new ClaudeStream(id, () => sent++, text.Add);
        void Delta(string type, string value) => stream.Accept(JsonSerializer.SerializeToElement(new
        {
            session_id = id, type = "stream_event", @event = new { delta = new { type, text = value } }
        }));
        Delta("thinking_delta", "hidden");
        Delta("text_delta", "Hi");
        Delta("text_delta", "!");
        stream.Accept(JsonSerializer.SerializeToElement(new { session_id = id, type = "result", subtype = "success", result = "Hi!" }));
        Assert.Equal(1, sent);
        Assert.Equal(["Hi", "Hi!"], text);
        Assert.True(stream.Finished);
        Assert.Throws<ClaudeError>(() => stream.Accept(JsonSerializer.SerializeToElement(new { session_id = Uuid() })));
        Assert.Throws<ClaudeError>(() => stream.Accept(JsonSerializer.SerializeToElement(new { is_error = true })));
    }

    private static JsonElement Row(object row) => JsonSerializer.SerializeToElement(row);

    /// <summary>What Claude Code 2.1.354 sends when it resumes a chat that was cut off during a background command.</summary>
    private static IEnumerable<JsonElement> NoticeFirst(string chat, string message, bool queued, bool origin, string notice = "")
    {
        yield return Row(new { type = "system", subtype = "task_notification", session_id = chat, status = "stopped", reason = "unfinished_at_resume" });
        if (queued) yield return Row(new { type = "command_lifecycle", command_uuid = message, state = "queued", session_id = chat });
        yield return Row(new { type = "system", subtype = "init", session_id = chat, model = "claude-opus-5-6", permissionMode = "bypassPermissions" });
        yield return Row(new { type = "result", subtype = "success", session_id = chat, is_error = false, num_turns = 0, result = notice, origin = origin ? new { kind = "task-notification" } : null });
    }

    [Theory]
    [InlineData(true, true, "")]
    [InlineData(true, false, "")]
    [InlineData(false, true, "")] // The notice was done before Claude Code read the message.
    [InlineData(true, true, "The command is gone.")]
    public void AnInterruptedChatNotesItsLostCommandBeforeItTakesTheMessage(bool queued, bool origin, string notice)
    {
        var (chat, message) = (Uuid(), Uuid());
        var answer = "";
        var stream = new ClaudeStream(chat, () => { }, text => answer = text, joins: true, message);
        foreach (var row in NoticeFirst(chat, message, queued, origin, notice))
        {
            stream.Accept(row);
            Assert.False(stream.Finished);
        }
        stream.Accept(Row(new { type = "command_lifecycle", command_uuid = message, state = "started", session_id = chat }));
        stream.Accept(Row(new { type = "user", uuid = message, isReplay = true, session_id = chat }));
        stream.Accept(Row(new { type = "assistant", session_id = chat, message = new { model = "claude-opus-5-6", content = new[] { new { type = "text", text = "Committed." } } } }));
        stream.Accept(Row(new { type = "result", subtype = "success", session_id = chat, num_turns = 1, result = "Committed." }));
        Assert.True(stream.Finished);
        Assert.Equal("Committed.", answer);
    }

    [Fact]
    public void AnEmptyResultForTheMessageItselfIsStillAFailure()
    {
        var (chat, message) = (Uuid(), Uuid());
        var stream = new ClaudeStream(chat, () => { }, _ => { }, joins: true, message);
        stream.Accept(Row(new { type = "command_lifecycle", command_uuid = message, state = "queued", session_id = chat }));
        stream.Accept(Row(new { type = "command_lifecycle", command_uuid = message, state = "started", session_id = chat }));
        Assert.Throws<ClaudeError>(() => stream.Accept(Row(new { type = "result", subtype = "success", session_id = chat, result = "" })));
        // An older version tells nothing about the message.
        stream = new ClaudeStream(chat, () => { }, _ => { }, joins: true, message);
        stream.Accept(Row(new { type = "result", subtype = "success", session_id = chat, result = "Done." }));
        Assert.True(stream.Finished);
    }

    [Fact]
    public void TheLineThatClosesAnInterruptedTurnIsNoAnswer()
    {
        var session = Create("one", "test");
        void Add(string type, string uuid, string parentUuid, object message) =>
            File.AppendAllText(session.File, JsonSerializer.Serialize(new { sessionId = session.Id, uuid, parentUuid, type, message }) + "\n");
        Add("assistant", "a", "first", new { model = "claude-opus-5-6", content = new[] { new { type = "text", text = "I run the tests." } } });
        Add("assistant", "b", "a", new { model = "<synthetic>", stop_reason = "stop_sequence", content = new[] { new { type = "text", text = "No response requested." } } });
        Assert.Equal(["test prompt", "I run the tests."], ClaudeSessions.History(Assert.Single(Sessions.List(default)), default).Select(m => m.Text));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
