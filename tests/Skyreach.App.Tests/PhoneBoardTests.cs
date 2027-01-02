using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>The task list on a phone: the real session, desk and tasks, with agents that only exist here.</summary>
public partial class CompanionOverlayTests
{
    private sealed class BoardPeer : IPhonePeer
    {
        private readonly PhoneFrames _frames = new();
        public readonly List<JsonObject> Got = [];
        public bool Closed;
        public Action<string>? Sent;
        public Action? Dropped;
        public void Send(string frame)
        {
            Sent?.Invoke(frame);
            if (_frames.Add(frame) is { } message) Got.Add(message);
        }
        public void SendAudio(ReadOnlySpan<byte> opus, uint timestamp, bool first, int queuedMs = 0) { }
        public event Action<DecodedAudio>? Audio { add { } remove { } }
        public event Action<string>? Received;
        private Action? _left;
        event Action? IPhonePeer.Closed { add => _left += value; remove => _left -= value; }
        public void Receive(string frame) => Received?.Invoke(frame);
        public void Leave() => _left?.Invoke();
        public void Dispose() { Closed = true; Sent = null; Dropped?.Invoke(); }
        public JsonObject Last(string type) => (JsonObject)Got.Last(g => (string)g["type"]! == type)["data"]!;

        public JsonObject Fetch(string type, JsonObject data, string response)
        {
            var id = Guid.NewGuid().ToString("N");
            Receive(new JsonObject { ["v"] = 1, ["id"] = id, ["type"] = type, ["data"] = data }.ToJsonString());
            var answer = Got.Single(g => (string?)g["replyTo"] == id);
            Assert.Equal(response, (string?)answer["type"]);
            return answer["data"]!.AsObject();
        }

        /// <returns>"ack" or the code of the error.</returns>
        public string Ask(string type, JsonObject data)
        {
            var id = Guid.NewGuid().ToString("N");
            Receive(new JsonObject { ["v"] = 1, ["id"] = id, ["type"] = type, ["at"] = PhoneTime.Text(DateTime.UtcNow), ["data"] = data }.ToJsonString());
            var answer = Got.Last(g => (string?)g["replyTo"] == id);
            return (string)answer["type"]! == "ack" ? "ack" : (string)answer["data"]!["code"]!;
        }

        public void Hello(string? stream = null, long? last = null) => Receive(new JsonObject
        {
            ["v"] = 1, ["id"] = Guid.NewGuid().ToString("N"), ["type"] = "hello", ["at"] = PhoneTime.Text(DateTime.UtcNow),
            ["data"] = new JsonObject { ["deviceId"] = "phone", ["app"] = "skyreach-client/2", ["board"] = true, ["stream"] = stream, ["lastSeq"] = last }
        }.ToJsonString());
    }

    /// <summary>What a phone shows after applying everything it was told, as its app does.</summary>
    private sealed class BoardState
    {
        public readonly Dictionary<string, JsonObject> Tasks = [];
        public List<string> Order = [];
        public List<string> Top = [];
        public JsonArray Projects = [];
        public string Name = "";
        private int _read;

        public BoardState Read(BoardPeer peer)
        {
            for (; _read < peer.Got.Count; _read++)
            {
                var data = (JsonObject)(peer.Got[_read]["data"] ?? new JsonObject());
                if (data["topOrder"] is JsonArray top) Top = [.. top.Select(t => (string)t!)];
                switch ((string)peer.Got[_read]["type"]!)
                {
                    case "snapshot":
                        Tasks.Clear();
                        foreach (var task in data["tasks"]!.AsArray()) Tasks[(string)task!["id"]!] = (JsonObject)task;
                        Order = [.. data["tasks"]!.AsArray().Select(t => (string)t!["id"]!)];
                        (Projects, Name) = (data["projects"]!.AsArray(), (string)data["assistantName"]!);
                        break;
                    case "task.changed":
                        var id = (string)data["task"]!["id"]!;
                        if (Tasks.TryAdd(id, (JsonObject)data["task"]!)) Order.Add(id); else Tasks[id] = (JsonObject)data["task"]!;
                        break;
                    case "task.removed": Top.Remove((string)data["taskId"]!); Tasks.Remove((string)data["taskId"]!); Order.Remove((string)data["taskId"]!); break;
                    case "board.changed": (Projects, Order) = (data["projects"]!.AsArray(), [.. data["order"]!.AsArray().Select(o => (string)o!)]); break;
                    case "agents.changed": Name = (string)data["assistantName"]!; break;
                }
            }
            return this;
        }
        public JsonObject Titled(string title) => Tasks.Values.SingleOrDefault(t => ((string)t["title"]!).Contains(title)) ?? throw new InvalidOperationException(title + " is not among " + string.Join("\n", Tasks.Values.Select(t => t.ToJsonString())));
        public JsonObject Project(string name) => (JsonObject)Projects.Single(p => (string)p!["name"]! == name)!;
        public List<string> Queue => [.. Order.Where(i => (string)Tasks[i]["tab"]! == "queue").Select(i => (string)Tasks[i]["title"]!)];
    }

    /// <summary>Queue: a paused project with three tasks and one without any. Needs you: a draft with a choice. Running: a task without progress for 23 minutes.</summary>
    private sealed class BoardFixture : IAsyncDisposable
    {
        private readonly TempState _state = new();
        public readonly UiFakeOther Claude, Work, Dsh, Empty, Busy;
        public readonly AgentTasks Agents;
        public readonly OverlayViewModel Vm;
        public readonly PhoneSession Session;
        public string Secret => _state.Directory.FullName;

        public BoardFixture(AppHost host, OverlayViewModel vm, Action<Action> post)
        {
            var catalog = ClaudeModels(Model_("opus", "Opus", "low", "high"));
            UiFakeOther New(string folder, string app) => new(_state.Directory.CreateSubdirectory(folder).FullName, app)
                { Catalog = catalog, Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            (Claude, Work, Dsh, Empty, Busy) = (New("alpha", "claude"), New("alpha", "claude@work"), New("alpha", "dsh"), New("empty", "antigravity"), New("busy", "codex-test"));
            Busy.Step = new("Bash: dotnet test", DateTime.UtcNow.AddMinutes(-23));
            Agents = new(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), _state.Directory.FullName, Claude, Work, Dsh, Empty, Busy);
            Vm = vm;
            host.Agents = Agents;
            Session = new("phone", "PC", vm.CreateDesk(), post);
        }

        public async Task SendAsync(UiFakeOther agent, string title, string dispatch, string work = "edit")
        {
            var sent = await Agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project = agent.Project, app = agent.App, message = title, summary = title, dispatch, work }), true, default);
            Assert.False(sent.Error, sent.Text);
            Vm.RefreshTasks();
        }

        public async Task FillAsync()
        {
            await SendAsync(Claude, "First", "confirm");
            await SendAsync(Empty, "Gone", "confirm");
            foreach (var task in Agents.Snapshot()) Assert.True(Agents.SetQueuePaused(task.ProjectKey, true));
            await SendAsync(Claude, "Second", "confirm");
            await SendAsync(Claude, "Third", "confirm");
            foreach (var task in Agents.Snapshot()) Assert.True(await Agents.SendDraftAsync(task.Id));
            await Agents.StopTaskAsync(Agents.Snapshot().Single(t => t.Title.Contains("Gone")).Id);
            await SendAsync(Claude, "Draft", "confirm");
            await SendAsync(Busy, "Slow", "immediate");
            await Until(() => Busy.Starts == 1);
            Vm.RefreshTasks();
        }

        public async ValueTask DisposeAsync()
        {
            Session.Dispose();
            foreach (var agent in new[] { Claude, Work, Dsh, Empty, Busy }) agent.Active?.TrySetResult(new(true, null, "SKYREACH: done | Ready.", ""));
            await Agents.DisposeAsync();
            _state.Dispose();
        }
    }

    [Fact]
    public Task PhoneVoiceFramesReplaceTheMeterAndClearItWhenSpeechEnds() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, a => a());
        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        var idle = peer.Last("snapshot")["voice"]!;
        Assert.False((bool)idle["takingSpeech"]!);
        Assert.Null(idle["level"]);
        vm.IsTakingSpeech = true;
        vm.RecordingLevels = [0.8, 0.3126];
        board.Session.Tick();
        var frame = peer.Last("voice.changed");
        Assert.True((bool)frame["takingSpeech"]!);
        Assert.Equal(0.313, (double)frame["level"]!);
        vm.RecordingLevels = [0.8, 0];
        board.Session.Tick();
        Assert.Equal(0, (double)peer.Last("voice.changed")["level"]!);
        Assert.True((bool)peer.Last("voice.changed")["takingSpeech"]!);
        vm.IsTakingSpeech = false;
        board.Session.Tick();
        Assert.Null(peer.Last("voice.changed")["level"]);
        Assert.False((bool)peer.Last("voice.changed")["takingSpeech"]!);
    });

    [Fact]
    public Task PhoneTopOrderFollowsDesktopAcrossPausesReorderingAndReconnect() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        var peer = new BoardPeer();
        var paused = Task_("paused", AgentTaskStage.Unconfirmed, ended: true) with { PausedProject = true, Submitted = Now };
        var timeout = Task_("timeout", AgentTaskStage.Stopped, problem: CodexAppServerBackend.ApprovalTimeout, ended: true)
            with { CanContinue = true, Submitted = Now.AddMinutes(-1) };
        var ask = Task_("ask", AgentTaskStage.NeedsUser) with { Submitted = Now.AddMinutes(-2) };
        var background = Enumerable.Range(0, 200).Select(i => Task_("old" + i, AgentTaskStage.Completed, ended: true)).ToArray();
        var run = Task_("run", AgentTaskStage.Working);
        var waiting = Task_("queue", AgentTaskStage.Queued);
        vm.IsExpanded = false;
        vm.ShowTaskList([.. background, paused, timeout, waiting, ask, run], Now);
        board.Session.Attach(peer);
        peer.Hello();
        Assert.Contains("taskTopOrder", peer.Last("welcome").ToJsonString());
        var state = new BoardState().Read(peer);
        void Matches()
        {
            board.Session.Tick();
            Assert.Equal(Ids(vm.ActiveTasks), state.Read(peer).Top);
            Assert.All(state.Top, id => Assert.True(state.Tasks.ContainsKey(id)));
        }
        Matches();
        Assert.Equal(["ask", "timeout", "paused", "run", "queue"], state.Top);
        Assert.True((bool)state.Tasks["paused"]["pausesProject"]!);
        Assert.True((bool)state.Tasks["timeout"]["approvalTimedOut"]!);
        Assert.Equal("unverified", (string?)state.Tasks["paused"]["stage"]);
        // Only the order changes. No task payload or project changed.
        vm.ShowTaskList([.. background, paused, timeout, waiting, ask with { Submitted = Now.AddHours(1) }, run], Now);
        Matches();
        Assert.Equal(["timeout", "paused", "ask", "run", "queue"], state.Top);
        Assert.DoesNotContain(peer.Got, g => (string?)g["type"] == "task.changed");
        vm.IsReplyPending = true;
        vm.SearchChanged("lookup", true, Now);
        vm.UpdateSearch(Now.AddSeconds(11));
        Matches();
        Assert.Contains("main-search", state.Top);
        vm.SearchChanged("lookup", false, Now.AddSeconds(12));
        Matches();
        Assert.DoesNotContain("main-search", state.Tasks.Keys);
        var stream = (string)peer.Last("welcome")["stream"]!;
        var seq = (long)peer.Got.Last(g => g["seq"] != null)["seq"]!;
        board.Session.Detach(null);
        vm.ShowTaskList([paused with { PausedProject = false }, timeout with { CanContinue = false }, run], Now);
        peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello(stream, seq);
        Assert.True((bool)peer.Last("welcome")["resumed"]!);
        var resumed = new BoardState { Top = state.Top, Order = state.Order };
        foreach (var pair in state.Tasks) resumed.Tasks.Add(pair.Key, pair.Value);
        state = resumed;
        Matches();
        Assert.Equal(["run"], state.Top);
        Assert.DoesNotContain("ask", state.Tasks.Keys);
        Assert.Null(state.Tasks["paused"]["pausesProject"]);
        Assert.Null(state.Tasks["timeout"]["approvalTimedOut"]);
        vm.ShowTaskList([], Now);
        Matches();
        Assert.Empty(state.Top);
        Assert.Empty(state.Tasks);
        Assert.Empty(peer.Last("board.changed")["topOrder"]!.AsArray());
    });

    [Fact]
    public Task PhoneHandoffNeedsAnExplicitCurrentChoiceAndStartsOneContinuation() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var profile = state.Directory.CreateSubdirectory("profile").FullName;
        using var accounts = CodexAccounts.UseForTest(profile, Path.Combine(profile, ".codex"));
        var project = state.Directory.CreateSubdirectory("export").FullName;
        UiFakeOther FakeAgent(string app) => new(project, app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (source, target, other) = (FakeAgent("claude"), FakeAgent("claude@work"), FakeAgent("dsh"));
        var left = new Dictionary<string, double> { [source.App] = 90, [target.App] = 62, ["codex"] = 0 };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, source, target, other)
        {
            PreferQuota = false,
            UsageLimits = new(left.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
                Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, left[app], DateTime.UtcNow.AddHours(1))]))))
        };
        host.Agents = agents;
        var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = source.App, message = "Finish the export", summary = "Export", acceptance = "Verify output", dispatch = "immediate" }), true, default);
        Assert.False(sent.Error, sent.Text);
        await Until(() => source.Starts == 1);
        vm.RefreshTasks();
        var id = agents.Snapshot().Single().Id;
        var peer = new BoardPeer();
        using var session = new PhoneSession("phone", "PC", vm.CreateDesk(), a => a());
        session.Attach(peer);
        peer.Hello();
        Assert.Contains("taskHandoff", peer.Last("welcome").ToJsonString());
        var stateOnPhone = new BoardState().Read(peer);
        JsonObject Card() => stateOnPhone.Read(peer).Tasks[id];
        string Choose(string task, string choice) => peer.Ask("task.handoff", new() { ["taskId"] = task, ["choiceId"] = choice });
        Assert.Null(Card()["handoffChoices"]);
        Assert.Equal("conflict", Choose(id, target.App));
        left[source.App] = 0;
        source.Active!.SetResult(new(true, "You've hit your 5-hour limit. Resets in 1h.", "Prior progress"));
        await Until(() => agents.Snapshot().Single().CanSwitchAtLimit);
        foreach (var app in left.Keys) await agents.UsageLimits.ReadAsync(app, again: true);
        vm.RefreshTasks();
        session.Tick();
        var held = agents.Snapshot().Single();
        var choices = Card()["handoffChoices"]!.AsArray();
        Assert.Equal(["Claude Code (work)", "DeepSeek Harness"], choices.Select(c => (string)c!["name"]!));
        Assert.Equal("62%", (string?)choices[0]!["quota"]);
        Assert.Equal("unknown", (string?)choices[1]!["level"]);
        Assert.DoesNotContain("handoff", Card()["actions"]!.ToJsonString());
        Assert.False(vm.Tasks.Single().EditingAssignment);
        var choice = (string)choices[0]!["id"]!;
        foreach (var secret in new[] { target.App, held.ChatId, "Prior progress", Path.GetFileName(state.Directory.FullName) })
            Assert.DoesNotContain(secret, Card().ToJsonString());
        Assert.Equal("bad_message", peer.Ask("task.handoff", new() { ["taskId"] = id }));
        Assert.Equal("not_found", Choose("missing", choice));
        Assert.Equal("conflict", Choose(id, target.App));
        Assert.Equal("conflict", Choose(id, "unlisted"));
        var old = new BoardPeer();
        using (var legacy = new PhoneSession("old", "PC", vm.CreateDesk(), a => a()))
        {
            legacy.Attach(old);
            old.Receive("""{"v":1,"id":"hello","type":"hello","data":{"deviceId":"old","app":"skyreach-client/1"}}""");
            Assert.DoesNotContain("taskHandoff", old.Last("welcome").ToJsonString());
            Assert.Null(old.Last("snapshot")["topOrder"]);
            Assert.DoesNotContain("handoffChoices", old.Last("snapshot").ToJsonString());
            Assert.Equal("unavailable", old.Ask("task.handoff", new() { ["taskId"] = id, ["choiceId"] = choice }));
        }
        agents.Allow(false);
        Assert.Equal("conflict", Choose(id, choice));
        Assert.Null(Card()["handoffChoices"]);
        agents.Allow(true);
        left[target.App] = 0;
        await agents.UsageLimits.ReadAsync(target.App, again: true);
        Assert.Equal("conflict", Choose(id, choice));
        Assert.Equal(held.ResumeAt, agents.Snapshot().Single().ResumeAt);
        Assert.Equal((1, 0, 0), (source.Starts, target.Starts, other.Starts));
        left[target.App] = 62;
        await agents.UsageLimits.ReadAsync(target.App, again: true);
        vm.RefreshTasks();
        session.Tick();
        choice = (string)Card()["handoffChoices"]![0]!["id"]!;
        var request = new JsonObject { ["v"] = 1, ["id"] = "single", ["type"] = "task.handoff",
            ["data"] = new JsonObject { ["taskId"] = id, ["choiceId"] = choice } }.ToJsonString();
        peer.Receive(request);
        peer.Receive(request);
        Assert.Equal(["ack", "ack"], peer.Got.Where(g => (string?)g["replyTo"] == "single").Select(g => (string?)g["type"]));
        Assert.Null(Card()["handoffChoices"]);
        Assert.Equal("conflict", Choose(id, choice));
        agents.CheckResumes();
        agents.CheckResumes();
        await Until(() => target.Starts == 1);
        Assert.Equal((1, 1, 0), (source.Starts, target.Starts, other.Starts));
        Assert.Contains("Finish the export", target.Sent);
        Assert.Contains("Prior progress", target.Sent);
        Assert.Equal(project, target.Folder);
        target.Active!.SetResult(new(true, null, "SKYREACH: done | Verified."));
    });

    [Fact]
    public Task PhoneTopReportsFollowTheDesktopOnlyAfterDisplay() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        const string body = "See [measurements](results.csv)";
        async Task<string> Finish(UiFakeOther agent, string title, string text)
        {
            await board.SendAsync(agent, title, "immediate", "read");
            await Until(() => agent.Starts == 1);
            var id = board.Agents.Snapshot().Single(t => t.Summary == title).Id;
            agent.Active!.SetResult(new(true, null, text + "\nSKYREACH: done | Checked."));
            await Until(() => board.Agents.Read(id)?.IsResult == true);
            board.Agents.Reported(id);
            vm.RefreshTasks();
            return id;
        }
        var first = await Finish(board.Claude, "Metrics", body);
        var second = await Finish(board.Work, "Review", "Issue at File.cs:12");
        var routine = await Finish(board.Dsh, "Routine", "Build succeeded.\nTests passed.");
        vm.History.Add(new(ChatMessage.ReportRole, "Metrics")
            { Task = vm.Tasks.Single(t => t.Id == first).Finished! with { Result = body } });
        await board.SendAsync(board.Busy, "Running", "immediate");
        await Until(() => board.Busy.Starts == 1);
        var running = board.Agents.Snapshot().Single(t => t.Summary == "Running").Id;
        vm.RefreshTasks();
        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        Assert.Contains("taskMarkRead", peer.Last("welcome").ToJsonString());
        var state = new BoardState();
        bool Top(string id) => (bool)state.Read(peer).Tasks[id]["topReport"]!;
        string Mark(string id) => peer.Ask("task.action", new() { ["taskId"] = id, ["action"] = "markRead" });
        JsonObject Detail(string id) => peer.Fetch("task.get", new() { ["taskId"] = id }, "task.detail");
        Assert.True(Top(first) && Top(second));
        Assert.Equal(Ids(vm.ActiveTasks), state.Top);
        Assert.False(Top(routine));
        Assert.False((bool)Detail(running)["isResult"]!);
        Assert.Equal("conflict", Mark(running));
        Assert.True((bool)Detail(routine)["isResult"]!);
        Assert.Equal("conflict", Mark(first));
        Assert.Equal(body, (string?)Detail(first)["text"]);
        Assert.True(Top(first));
        Assert.Equal("ack", Mark(first));
        Assert.False(Top(first));
        Assert.DoesNotContain(first, state.Top);
        Assert.Equal(Ids(vm.ActiveTasks), state.Top);
        Assert.True(Top(second));
        Assert.DoesNotContain(vm.VisibleTasks, t => t.Id == first);
        Assert.Contains(vm.CreateDesk().Look().Messages, m => (string?)m.Fixed["report"]?["id"] == first);
        Assert.Equal(body, (string?)Detail(first)["text"]);
        Assert.Equal("ack", Mark(first));
        vm.ShowReportCommand.Execute(vm.Tasks.Single(t => t.Id == second).Finished!);
        board.Session.Tick();
        Assert.False(Top(second));
        board.Agents.Allow(false);
        Assert.NotEqual("ack", Mark(routine));
    });

    [Fact]
    public Task PhoneApprovalsHaveSeparateIdentitiesEvenForTheSameCommand() => Reviewing(async (host, vm, _, server) =>
    {
        var desk = vm.CreateDesk();
        string[] Ids()
        {
            vm.RefreshTasks();
            var task = Assert.Single(desk.Look().Tasks).Task;
            Assert.DoesNotContain("/approve", task.ToJsonString());
            Assert.DoesNotContain("Write-Output", task.ToJsonString());
            var actions = task["pendingActions"]!.AsArray();
            Assert.All(actions, a => Assert.Equal("approval", (string?)a!["type"]));
            return actions.Select(a => (string)a!["id"]!).ToArray();
        }
        var first = await server.Ask(vm, host.Agents, "one", command: "Write-Output same");
        var one = Assert.Single(Ids());
        Assert.Equal(one, Assert.Single(Ids()));
        vm.DecideCommand(vm.ShownRequests.Single(), false);
        Assert.Equal("decline", await first);
        var second = await server.Ask(vm, host.Agents, "two", command: "Write-Output same");
        var two = Assert.Single(Ids());
        Assert.NotEqual(one, two);
        var third = await server.Ask(vm, host.Agents, "three");
        var both = Ids();
        Assert.Equal(2, both.Distinct().Count());
        Assert.Equal(two, both[0]);
        vm.DecideCommand(vm.ShownRequests.First(), false);
        Assert.Equal("decline", await second);
        Assert.Equal(both[1], Assert.Single(Ids()));
        vm.DecideCommand(vm.ShownRequests.Single(), false);
        Assert.Equal("decline", await third);
        Assert.Empty(Ids());
    });

    [Fact]
    public Task PhoneQuestionsKeepTheirIdentityAfterNotification() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        await board.SendAsync(board.Claude, "Work", "immediate");
        await Until(() => board.Claude.Answer != null);
        string Id()
        {
            vm.RefreshTasks();
            var action = Assert.Single(Assert.Single(vm.CreateDesk().Look().Tasks).Task["pendingActions"]!.AsArray());
            Assert.Equal("question", (string?)action!["type"]);
            return (string)action["id"]!;
        }
        board.Claude.Answer!("SKYREACH: attention | Which one?");
        var first = Id();
        board.Agents.Reported(board.Agents.NextReport()!.Id);
        Assert.Equal(first, Id());
        board.Claude.Answer!("SKYREACH: attention | What size?");
        Assert.NotEqual(first, Id());
    });

    [Fact]
    public Task PhoneMessageEventsSurviveReorderPagingAndReconnect() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        vm.History.Add(new("user", "Same") { IsVoice = true });
        vm.History.Add(new("user", "Same"));
        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        JsonArray Messages() => peer.Last("snapshot")["messages"]!.AsArray();
        string Event(int i) => (string)Messages()[i]!["eventId"]!;
        var (voice, typed) = (Event(0), Event(1));
        Assert.NotEqual(voice, typed);
        Assert.True((bool)Messages()[0]!["isVoice"]!);
        Assert.False((bool)Messages()[1]!["isVoice"]!);
        vm.History.Move(0, 1);
        board.Session.Tick();
        Assert.Equal((typed, voice), (Event(0), Event(1)));
        vm.History.Insert(0, new("assistant", "Earlier"));
        board.Session.Tick();
        Assert.Equal((typed, voice), (Event(1), Event(2)));
        peer.Leave();
        peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        Assert.Equal((typed, voice), (Event(1), Event(2)));
        var page = peer.Fetch("history.get", new() { ["beforeId"] = (string)Messages()[2]!["id"]! }, "history.page");
        Assert.Equal(typed, (string?)page["messages"]![1]!["eventId"]);
    });

    [Fact]
    public Task APhoneWorksWithQueuesAndDraftsOfThisPc() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        await board.FillAsync();
        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        var phone = new BoardState().Read(peer);

        Assert.Equal(["First", "Second", "Third"], phone.Queue);
        Assert.True((bool)phone.Project("alpha")["paused"]! && (bool)phone.Project("empty")["paused"]!);
        var (alpha, empty) = ((string)phone.Project("alpha")["key"]!, (string)phone.Project("empty")["key"]!);
        Assert.Equal(alpha, (string?)phone.Titled("Second")["projectKey"]);
        // Folders, accounts and names of this PC stay here.
        var told = peer.Last("snapshot").ToJsonString();
        foreach (var secret in new[] { Path.GetFileName(board.Secret), "claude@work", Environment.UserName + "\\\\" }) Assert.DoesNotContain(secret, told, StringComparison.OrdinalIgnoreCase);

        // How long nothing came, as on the card here: since when, which goes on counting without another message.
        var slow = phone.Titled("Slow");
        Assert.Equal(("running", 23), ((string?)slow["tab"], (int)(DateTime.UtcNow - DateTime.Parse((string)slow["stalledSince"]!).ToUniversalTime()).TotalMinutes));
        board.Busy.Step = new("Read: a.cs", DateTime.UtcNow);
        // What a task writes raises no event. The desk looks again every second.
        await Until(() => { board.Session.Tick(); return phone.Read(peer).Titled("Slow")["stalledSince"] == null; });

        // The order, and a phone that still shows the one from before.
        string Id(string title) => (string)phone.Titled(title)["id"]!;
        string Move(string project, string id, string beside, bool after) =>
            peer.Ask("queue.move", new() { ["projectKey"] = project, ["taskId"] = id, ["relative"] = beside, ["after"] = after });
        Assert.Equal("ack", Move(alpha, Id("Third"), Id("Second"), false));
        Assert.Equal(["First", "Third", "Second"], phone.Read(peer).Queue);
        Assert.Equal(["First", "Third", "Second"], board.Agents.Snapshot().Where(t => t.Stage == AgentTaskStage.Queued).Select(t => t.Title));
        Assert.Equal("conflict", Move(alpha, Id("Third"), Id("Second"), false));
        Assert.Equal("conflict", Move(alpha, Id("First"), Id("Second"), true));
        Assert.Equal("conflict", Move(empty, Id("First"), Id("Third"), true));
        Assert.Equal("conflict", Move(alpha, Id("Slow"), Id("First"), false));
        Assert.Equal("not_found", Move(alpha, Id("First"), "gone", true));
        Assert.Equal(["First", "Third", "Second"], phone.Read(peer).Queue);

        // The draft: what can be chosen, and only that.
        JsonObject Choices() => (JsonObject)phone.Read(peer).Titled("Draft")["assignment"]!;
        string Choose(string field, string value) => peer.Ask("draft.select", new() { ["taskId"] = Id("Draft"), ["field"] = field, ["value"] = value });
        Assert.Equal(("claude", false), ((string?)Choices()["agentId"], (bool)Choices()["locked"]!));
        Assert.Contains("dsh", Choices()["agents"]!.AsArray().Select(a => (string)a!["id"]!));
        Assert.Equal(2, Choices()["accounts"]!.AsArray().Count);
        // The models are read again after each choice.
        Task Read() => Until(() => !vm.CreateDesk().ReadsModels);
        await Read();
        Assert.Equal("ack", Choose("modelId", "opus"));
        Assert.Contains("high", Choices()["agents"]!.AsArray().Single(a => (string)a!["id"]! == "claude")!["models"]!.AsArray().Single(m => (string)m!["id"]! == "opus")!["efforts"]!.ToJsonString());
        await Read();
        Assert.Equal("ack", Choose("effort", "high"));
        await Read();
        Assert.Equal(("opus", "high"), ((string?)Choices()["modelId"], (string?)Choices()["effort"]));
        Assert.Equal(("not_found", "not_found", "not_found", "not_found"), (Choose("modelId", "secret"), Choose("effort", "ultra"), Choose("accountId", "claude@work"), Choose("agentId", "unknown")));
        Assert.Equal(new("opus", "high"), board.Agents.Snapshot().Single(t => t.Title == "Draft").Effective);
        var work = (string)Choices()["accounts"]!.AsArray().Single(a => (string)a!["id"]! != (string)Choices()["accountId"]!)!["id"]!;
        Assert.Equal("ack", Choose("accountId", work));
        Assert.Equal("claude@work", board.Agents.Snapshot().Single(t => t.Title == "Draft").App);
        Assert.Equal(("claude", work), ((string?)Choices()["agentId"], (string?)Choices()["accountId"]));
        Assert.Equal("ack", Choose("agentId", "dsh"));
        Assert.Equal("dsh", (string?)Choices()["agentId"]);
        Assert.Equal(("bad_message", "not_found"), (Choose("hold", "x"), peer.Ask("draft.select", new() { ["taskId"] = "gone", ["field"] = "hold", ["value"] = "" })));
        Assert.Equal("conflict", peer.Ask("draft.select", new() { ["taskId"] = Id("First"), ["field"] = "modelId", ["value"] = "opus" }));
        Assert.Equal(0, board.Claude.Starts + board.Work.Starts + board.Dsh.Starts);

        // A project without a task is resumed all the same, and then it is no longer there.
        string Pause(string project, bool paused) => peer.Ask("queue.pause", new() { ["projectKey"] = project, ["paused"] = paused });
        Assert.Equal(("ack", "ack"), (Pause(empty, true), Pause(empty, false)));
        Assert.DoesNotContain(phone.Read(peer).Projects, p => (string)p!["name"]! == "empty");
        Assert.Equal(("not_found", "not_found"), (Pause(empty, true), Pause(board.Claude.Project, false)));
        Assert.True((bool)phone.Project("alpha")["paused"]!);

        // While the phone is away this PC changes the order, the name and the queue.
        var (stream, seen) = ((string)peer.Last("welcome")["stream"]!, (long)peer.Got.Last(g => g["seq"] != null)["seq"]!);
        board.Session.Detach(null);
        Assert.True(peer.Closed);
        var first = board.Agents.Snapshot().Single(t => t.Title == "First").Id;
        Assert.True(board.Agents.MoveTask(first, board.Agents.Snapshot().Single(t => t.Title == "Third").Id, true));
        Assert.True(await board.Agents.StopTaskAsync(board.Agents.Snapshot().Single(t => t.Title == "Second").Id));
        vm.RefreshTasks();
        peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello(stream, seen);
        Assert.True((bool)peer.Last("welcome")["resumed"]!);
        Assert.DoesNotContain(peer.Got, g => (string)g["type"]! == "snapshot");
        // The state goes on from what the phone had, and then equals a fresh one.
        var resumed = new BoardState { Order = phone.Order, Projects = phone.Projects, Name = phone.Name };
        foreach (var (id, task) in phone.Tasks) resumed.Tasks[id] = task;
        Assert.Equal(["Third", "First"], resumed.Read(peer).Queue);
        peer.Hello();
        Assert.Equal(resumed.Order, new BoardState().Read(peer).Order);

        // Resumed: the first one starts at once and can no longer be moved.
        phone = new BoardState().Read(peer);
        Assert.Equal("ack", Pause(alpha, false));
        await Until(() => board.Claude.Starts == 1);
        vm.RefreshTasks();
        board.Session.Tick();
        Assert.Equal("conflict", Move(alpha, Id("First"), Id("Third"), false));
        Assert.Equal("running", (string?)phone.Read(peer).Titled("Third")["tab"]);
    });

    [Fact]
    public Task APhoneSeesTheLockAndTheCountdownOfADraftAndNothingWithoutAccess() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        board.Claude.Active = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await board.SendAsync(board.Claude, "Look", "immediate", "read");
        var source = board.Agents.Snapshot().Single().Id;
        board.Claude.Active.SetResult(new(true, null, $"Report\nSKYREACH-OPTIMIZE {source} | Fix it | Check it\nSKYREACH: done | Reviewed.", ""));
        await Until(() => board.Agents.Read(source)?.Ended == true);
        board.Agents.Reported(source);
        // Only the draft whose project has gone away should have its assignment locked.
        await board.SendAsync(board.Empty, "Offline", "confirm");
        Directory.Move(board.Empty.Project, board.Empty.Project + "-offline");
        await board.SendAsync(board.Work, "Counting", "buffered");
        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        var phone = new BoardState().Read(peer);
        await Until(() => !vm.CreateDesk().ReadsModels);
        var proposal = phone.Titled("Optimization");
        var assignment = proposal["assignment"]!;
        Assert.False((bool)assignment["locked"]!);
        string Choose(JsonObject task, string field, string value) => peer.Ask("draft.select", new() { ["taskId"] = (string)task["id"]!, ["field"] = field, ["value"] = value });
        var work = assignment["accounts"]!.AsArray().Single(a => (string)a!["id"]! != (string)assignment["accountId"]!);
        Assert.Equal("ack", Choose(proposal, "accountId", (string)work!["id"]!));
        var draft = Assert.Single(board.Agents.Snapshot(), t => t.InvestigationId == source);
        Assert.Equal(((string)proposal["id"]!, board.Work.App, true), (draft.Id, draft.App, draft.CanSend));
        await Until(() => !vm.CreateDesk().ReadsModels);

        var counting = phone.Titled("Counting");
        Assert.True(counting["dispatchAt"] != null || (int?)counting["countdownLeft"] > 0);
        Assert.Equal("ack", Choose(counting, "hold", ""));
        counting = phone.Read(peer).Titled("Counting");
        Assert.True(counting["dispatchAt"] == null && counting["countdownLeft"] == null);

        var locked = phone.Read(peer).Titled("Offline");
        Assert.True((bool)locked["assignment"]!["locked"]!);
        Assert.NotEqual("", (string)locked["assignment"]!["note"]!);
        Assert.Equal("conflict", Choose(locked, "agentId", "dsh"));
        Assert.Equal("ack", Choose(locked, "modelId", "opus"));

        // The name that the user gave is the one on the phone.
        var old = ProductName.Current;
        try
        {
            ProductName.Set("Nova", []);
            board.Session.Tick();
            Assert.Equal("Nova", phone.Read(peer).Name);
        }
        finally { ProductName.Set(old, []); }

        // The agent tools are switched off here: nothing that the phone still shows works.
        board.Agents.Allow(false);
        Assert.NotEqual("ack", Choose(counting, "modelId", "opus"));
        Assert.Equal(1, board.Claude.Starts + board.Work.Starts + board.Empty.Starts);
    });

    /// <summary>
    /// Runs tool/desktop_interop_test.dart of the Skyreach Client in SKYREACH_CLIENT against the real session, desk and tasks. Flutter has to be in the PATH.
    /// Each connection is a loopback socket with one frame per line, so WebRTC is not part of this.
    /// </summary>
    [SkippableFact]
    public Task TheAppForPhonesWorksWithThisDesk()
    {
        var client = Environment.GetEnvironmentVariable("SKYREACH_CLIENT");
        Skip.If(string.IsNullOrEmpty(client));
        return Run(async (host, vm, screen) =>
        {
            ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
            await using var board = new BoardFixture(host, vm, action => Dispatcher.UIThread.Post(action));
            await board.FillAsync();
            var old = ProductName.Current;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var ended = new CancellationTokenSource();
            _ = AcceptAsync();
            try
            {
                using var flutter = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c flutter test --no-pub -r expanded tool/desktop_interop_test.dart")
                {
                    WorkingDirectory = client, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
                    Environment = { ["SKYREACH_DESKTOP_PORT"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString() }
                })!;
                var output = flutter.StandardOutput.ReadToEndAsync();
                var errors = flutter.StandardError.ReadToEndAsync();
                for (var waited = Stopwatch.StartNew(); !flutter.HasExited && waited.Elapsed < TimeSpan.FromSeconds(90);)
                {
                    vm.RefreshTasks();
                    board.Session.Tick();
                    await Task.Delay(50);
                }
                if (!flutter.HasExited) flutter.Kill(true);
                Assert.True(flutter.ExitCode == 0, await output + await errors);
                Assert.Contains("All tests passed", await output);
                // What the app did has arrived in the tasks of this PC, and nothing was started by it but the queue it resumed.
                Assert.Equal((1, 0, 0), (board.Claude.Starts, board.Work.Starts, board.Dsh.Starts));
            }
            finally
            {
                ended.Cancel();
                ProductName.Set(old, []);
            }

            async Task AcceptAsync()
            {
                try
                {
                    while (true) _ = ServeAsync(await listener.AcceptTcpClientAsync(ended.Token));
                }
                catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
            }

            async Task ServeAsync(TcpClient socket)
            {
                using var closed = socket;
                using var reader = new StreamReader(socket.GetStream(), new UTF8Encoding(false));
                await using var writer = new StreamWriter(socket.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                BoardPeer? peer = null;
                try
                {
                    while (await reader.ReadLineAsync(ended.Token) is { } line)
                    {
                        if (line.StartsWith('!')) { writer.WriteLine(await Dispatcher.UIThread.InvokeAsync(() => Here(line[1..]))); continue; }
                        if (peer == null)
                        {
                            peer = new() { Sent = frame => { lock (writer) writer.WriteLine(frame); }, Dropped = socket.Close };
                            await Dispatcher.UIThread.InvokeAsync(() => board.Session.Attach(peer));
                        }
                        Dispatcher.UIThread.Post(() => peer.Receive(line));
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
                if (peer != null) Dispatcher.UIThread.Post(peer.Leave);
            }

            // What the user does on this PC.
            async Task<string> Here(string what)
            {
                AgentTaskView Task(string title) => board.Agents.Snapshot().Single(t => t.Title == title);
                switch (what)
                {
                    case "away":
                        board.Session.Detach(null);
                        Assert.True(board.Agents.MoveTask(Task("First").Id, Task("Third").Id, true));
                        Assert.True(await board.Agents.StopTaskAsync(Task("Second").Id));
                        ProductName.Set("Nova", []);
                        break;
                    case "progress": board.Busy.Step = new("Read: a.cs", DateTime.UtcNow); break;
                    case "deny": board.Agents.Allow(false); break;
                }
                vm.RefreshTasks();
                var draft = Task("Draft");
                return new JsonObject
                {
                    ["queue"] = new JsonArray(board.Agents.Snapshot().Where(t => t.Stage == AgentTaskStage.Queued).Select(t => (JsonNode)JsonValue.Create(t.Title)).ToArray()),
                    ["paused"] = new JsonArray(vm.QueueProjects.Where(p => p.Held).Select(p => (JsonNode)JsonValue.Create(Path.GetFileName(p.Key.TrimEnd('\\', '/')).ToLowerInvariant())).ToArray()),
                    ["app"] = draft.App, ["model"] = draft.Effective.Model, ["effort"] = draft.Effective.Effort, ["counts"] = draft.DispatchAt != null
                }.ToJsonString();
            }
        });
    }

    [Fact]
    public Task APhonePicksOneDeviceOfTheAudioMenu() => Run(async (host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        host.Settings.SttBackend = "codex";
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        string? Pick(string part, string side, string? id = null, bool confirmed = false) =>
            phone.SceneAction(new() { ["pick"] = new JsonObject { ["part"] = part, ["side"] = side, ["id"] = id, ["confirmed"] = confirmed } });
        (string?, string?) Devices() => ((string?)phone.Scenes["recordOn"], (string?)phone.Scenes["readOn"]);
        Assert.Null(Pick("input", "phone"));
        Assert.Equal("phone", Devices().Item1);
        Assert.Null(Pick("output", "pc"));
        Assert.Equal(("phone", "pc"), Devices());
        Assert.Null(Pick("output", "phone"));
        Assert.Equal(("phone", "phone"), Devices());
        foreach (var bad in new[] { Pick("both", "pc"), Pick("input", "tablet") }) Assert.Equal("bad_message", bad);
        Assert.Equal(("phone", "phone"), Devices());

        // Only the phone that records can read aloud, and the PC takes over once the phone has let go.
        Assert.Null(Pick("input", "pc", ""));
        if (vm.SwitchingAudio) Assert.Null(phone.SwitchAudio("released"));
        Assert.Equal(("pc", "pc"), Devices());
        Assert.NotNull(Pick("output", "phone"));
        vm.ToggleTalk();
        await Until(() => vm.IsListening);
        Assert.Equal("busy", Pick("input", "phone"));
        // Another speaker of this PC leaves the recording alone, so nobody has to confirm it.
        Assert.Null(Pick("output", "pc", ""));
        Assert.True(vm.IsListening);
        Assert.Null(Pick("input", "phone", confirmed: true));
        Assert.Equal("phone", Devices().Item1);
        phone.Peer = null;
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task PhoneHistoryKeepsTaskReportsCompactWhileTaskGetReturnsFullMarkdownAndMarksRead() => Run(async (host, vm, _) =>
    {
        await using var board = new BoardFixture(host, vm, action => action());
        const string fullMarkdown = """
            ## Remote and local

            | Worktree | Commit | Status |
            | --- | --- | --- |
            | desktop | f3e0cf2 | Clean |

            **Your call:** keep or remove?
            """;
        const string ordinaryAssistantMarkdown = """
            ## Normal reply

            | Column | Value |
            | --- | --- |
            | Ordinary | Kept |
            """;

        vm.History.Add(new("user", "Normal question"));
        vm.History.Add(new("assistant", ordinaryAssistantMarkdown));

        await board.SendAsync(board.Claude, "Desktop post-PR report", "immediate", "read");
        await Until(() => board.Claude.Starts == 1);
        var id = board.Agents.Snapshot().Single(t => t.Summary == "Desktop post-PR report").Id;
        // Finish WITHOUT a SKYREACH: done | <say> footer so there is no short spoken summary.
        board.Claude.Active!.SetResult(new(true, null, fullMarkdown));
        await Until(() => board.Agents.Read(id)?.IsResult == true);
        var report = Assert.IsType<AgentReport>(board.Agents.NextReport());
        vm.Deliver(report);
        vm.RefreshTasks();

        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();

        var snapshot = peer.Last("snapshot");
        var messages = snapshot["messages"]!.AsArray().Select(m => m!.AsObject()).ToList();

        // Ordinary long Markdown assistant message is preserved verbatim on the phone.
        Assert.Contains(messages, m => (string?)m["role"] == "assistant" && (string?)m["text"] == ordinaryAssistantMarkdown);
        // Delegated task report appears as compact report + brief status with stable eventId, never leaking fullMarkdown.
        var reportMsg = Assert.Single(messages, m => (string?)m["role"] == "report" && (string?)m["report"]?["id"] == id);
        Assert.False(string.IsNullOrWhiteSpace((string?)reportMsg["eventId"]));
        Assert.DoesNotContain("## Remote and local", (string?)reportMsg["text"] ?? "");
        Assert.DoesNotContain("## Remote and local", (string?)reportMsg["report"]?["detail"] ?? "");
        Assert.DoesNotContain(messages, m => (string?)m["role"] == "assistant" && ((string?)m["text"])!.Contains("## Remote and local"));

        // Task details via task.get return the full untruncated Markdown report, and markRead clears topReport.
        var state = new BoardState();
        Assert.True((bool)state.Read(peer).Tasks[id]["topReport"]!);
        var detail = peer.Fetch("task.get", new() { ["taskId"] = id }, "task.detail");
        Assert.True((bool)detail["isResult"]!);
        Assert.Equal(fullMarkdown, (string?)detail["text"]);
        Assert.Equal("ack", peer.Ask("task.action", new() { ["taskId"] = id, ["action"] = "markRead" }));
        board.Session.Tick();
        Assert.False((bool)state.Read(peer).Tasks[id]["topReport"]!);
    });
}
