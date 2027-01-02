using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    // The real task dispatcher and overlay, with no executable or live chat behind either endpoint.
    private sealed class ReviewServer(string folder) : ICodexAppServer
    {
        private readonly string _thread = Guid.NewGuid().ToString();
        public CodexCommandReviews Reviews { get; } = new();
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public ValueTask DisposeAsync() { Reviews.Close(); return ValueTask.CompletedTask; }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            object answer = method switch
            {
                "project/list" => new { data = new[] { new { id = "p", name = "Test", roots = new[] { new { path = folder } } } } },
                "thread/start" or "thread/resume" => new { thread = new { id = _thread, cwd = folder }, approvalPolicy = "on-request", approvalsReviewer = "user", sandbox = new { type = "dangerFullAccess" } },
                "thread/loaded/list" => new { data = new[] { _thread } },
                "thread/queue/add" => new { queuedSubmission = new { id = "q" } },
                "thread/queue/list" => new { data = new[] { new { id = "q" } } },
                "thread/queue/start" => new { turn = new { id = "turn" } },
                _ => new { data = Array.Empty<object>() }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(answer));
        }

        public async Task<Task<string>> Ask(OverlayViewModel vm, AgentTasks tasks, string id, bool cancel = false, string? command = null)
        {
            command ??= "Write-Output " + id;
            var answer = Reviews.ReplyAsync(JsonSerializer.SerializeToElement(new
            {
                id, method = CodexCommandReview.Method, @params = new
                {
                    threadId = _thread, turnId = "turn", itemId = id, cwd = folder, command,
                    reason = "Check marker", availableDecisions = new[] { "accept", cancel ? "cancel" : "decline" }
                }
            }));
            await Until(() => tasks.PendingPermissions().Any(p => p.CommandReview?.Contains(command) == true));
            var request = tasks.PendingPermissions().Last(p => p.CommandReview?.Contains(command) == true);
            vm.Deliver(request);
            Assert.Contains(command, request.CommandReview);
            Assert.Contains("Check marker", request.CommandReview);
            if (cancel) Assert.Contains("entire turn", request.CommandReview);
            Assert.DoesNotContain(command, vm.ReplyText);
            Assert.DoesNotContain(vm.History, m => m.IsApproval);
            return Decision();
            async Task<string> Decision() => JsonSerializer.SerializeToElement(await answer).Prop("result").Str("decision");
        }
    }

    private Task Reviewing(Func<AppHost, OverlayViewModel, SkilledChat, ReviewServer, Task> test)
    {
        var chat = new SkilledChat { IsConnecting = false };
        return Run(async (host, vm, _) =>
        {
            await Opened(vm, chat);
            using var state = new TempState();
            var folder = state.Directory.CreateSubdirectory("project").FullName;
            using var accounts = CodexAccounts.UseForTest(state.Directory.FullName);
            var server = new ReviewServer(folder);
            await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(server), state.Directory.FullName);
            host.Agents = tasks;
            var sent = await tasks.AskAsync("send_task", JsonSerializer.SerializeToElement(new
            {
                project = folder, app = "codex", message = "Synthetic task", dispatch = "immediate"
            }), true, default);
            Assert.False(sent.Error, sent.Text);
            await Until(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
            await test(host, vm, chat, server);
            Assert.Empty(chat.Sent);
            Assert.Empty(chat.Steered);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ApprovalScopeRequiresAnOpenedTaskAndStaysInTheLocalComposer() => Reviewing((host, vm, chat, server) =>
    {
        host.Agents.MainReviewer = () => new(vm.Session!.Id, "main", server, () => true);
        Say(vm, "/authorize-test tcp 31234");
        Assert.Contains("Open the intended", vm.Status);
        vm.RefreshTasks();
        vm.ShowTaskCommand.Execute(Assert.Single(vm.Tasks));
        Say(vm, "/authorize-test tcp 31234");
        Assert.Contains("may run this once", vm.Status);
        Assert.Contains("31234", vm.Status);
        Say(vm, "/authorize-test off");
        Assert.Contains("off for this task", vm.Status);
        Assert.Empty(vm.ComposerText);
        return Task.CompletedTask;
    });

    [Fact]
    public Task OnlyOneApprovalIsPinnedAndItsButtonsCannotActOnTheNext() => Reviewing(async (host, vm, chat, server) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            var first = await server.Ask(vm, host.Agents, "first");
            var second = await server.Ask(vm, host.Agents, "second", cancel: true);
            Assert.True(vm.TrySpokenDecision(vm.BeginApprovalSpeech(), "通过审批"));
            Assert.Contains("Several commands", vm.Status);
            Assert.False(first.IsCompleted || second.IsCompleted);
            await Drawn();
            Button ButtonFor(string label) => window.GetVisualDescendants().OfType<TaskReportCard>()
                .Where(c => c.IsEffectivelyVisible).SelectMany(c => c.GetVisualDescendants().OfType<Button>())
                .First(b => b.Content as string == label);
            async Task Press(Button button)
            {
                button.BringIntoView();
                await Drawn();
                Click(window, button, new Point(12, 10));
            }
            var old = ButtonFor("Approve once");
            await Press(old);
            Assert.Equal("accept", await first.WaitAsync(TimeSpan.FromSeconds(2)));
            old.RaiseEvent(new(Button.ClickEvent));
            Assert.False(second.IsCompleted);
            await Press(ButtonFor("Deny and stop turn"));
            Assert.Equal("cancel", await second.WaitAsync(TimeSpan.FromSeconds(2)));
            await Drawn();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Approve once");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("git status --short", false)]
    [InlineData("\"C:\\\\Program Files\\\\PowerShell\\\\7\\\\pwsh.exe\" -Command \"Write-Output \\\"a  b\\\" 'c'\"", true)]
    [InlineData("bash -lc 'echo `date`\n```\n  <b>**x**</b> [y](https://example.org) &amp;\n\nexit 0'", false)]
    [InlineData("bash -lc 'echo `date`\n```\n  <b>**x**</b> [y](https://example.org) &amp;\n\nexit 0'", true)]
    public Task ACommandToApproveIsALiteralCodeBlock(string command, bool codex) => Reviewing(async (host, vm, chat, server) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            var answer = await server.Ask(vm, host.Agents, "shown", command: command);
            await Drawn();
            var reply = Assert.IsType<PermissionRow>(Assert.Single(vm.ListRows)).Panel.GetVisualDescendants().OfType<ReplyView>().Single();
            reply.IsCodex = codex;
            void Check(ReplyView view)
            {
                var blocks = view.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
                var code = blocks.Where(b => b.Tag as string == "pre").ToArray();
                Assert.Equal(command, code[0].Text);
                Assert.All(code, b => Assert.Equal(Avalonia.Media.TextWrapping.Wrap, b.TextWrapping));
                Assert.Empty(blocks.SelectMany(b => b.Inlines?.OfType<ReplyView.LinkRun>() ?? []));
                Assert.DoesNotContain(blocks, b => (b.Text ?? b.Inlines?.Text ?? "").Contains("\"command\""));
            }
            await Drawn();
            Check(reply);
            // The next request gets its own entry below, without changing the command being reviewed.
            var next = await server.Ask(vm, host.Agents, "next");
            await Drawn();
            Check(reply);
            Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(b => b.Content as string == "Approve once"));
            Assert.False(answer.IsCompleted || next.IsCompleted);
            var requests = vm.ShownRequests.ToArray();
            Assert.Equal(2, requests.Length);
            vm.DecideCommand(requests[0], false);
            Assert.Equal("decline", await answer.WaitAsync(TimeSpan.FromSeconds(2)));
            // What is over answers nothing any more.
            vm.DecideCommand(requests[0], true);
            Assert.False(next.IsCompleted);
            vm.DecideCommand(requests[1], false);
            Assert.Equal("decline", await next.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ApprovalUsesTheFinalLocalTranscriptBeforeSendingAudio() => Reviewing(async (host, vm, chat, server) =>
    {
        host.Settings.SttBackend = "codex";
        var answer = await server.Ask(vm, host.Agents, "audio");
        var final = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = false;
        vm.Transcriber = (_, _) => { called = true; return final.Task; };
        vm.ComposerText = "draft";
        var keys = (Hotkeys)host.Platform.Hotkeys;
        keys.Press();
        await Until(() => vm.IsListening);
        await Task.Delay(550);
        keys.Release();
        await Until(() => called);
        Assert.False(answer.IsCompleted);
        final.SetResult("通过审批。");
        Assert.Equal("accept", await answer.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("draft", vm.ComposerText);
    });

    [Fact]
    public Task ApprovalUsesAcceptedFreeMicSpeechOnce() => Reviewing(async (host, vm, chat, server) =>
    {
        host.Settings.SttBackend = "codex";
        var first = await server.Ask(vm, host.Agents, "free");
        var mic = await StartFreeMicAsync(host, vm);
        mic.Speak(1);
        await Until(() => vm.FreeMicHearing);
        Assert.False(first.IsCompleted);
        vm.OnUtteranceAccepted(new Utterance(1, "", [1], Transcript: "拒绝审批。"));
        Assert.Equal("decline", await first.WaitAsync(TimeSpan.FromSeconds(2)));
        var another = await server.Ask(vm, host.Agents, "free2");
        vm.OnUtteranceAccepted(new Utterance(1, "", [1], Transcript: "通过审批"));
        Assert.False(another.IsCompleted);
        vm.DecideCommand(vm.ShownRequests.Single(), false);
        Assert.Equal("decline", await another.WaitAsync(TimeSpan.FromSeconds(2)));
    });

    [Fact]
    public Task ApprovalIgnoresQuotesPlaybackAndLateSpeech() => Reviewing(async (host, vm, chat, server) =>
    {
        var first = await server.Ask(vm, host.Agents, "old");
        var old = vm.BeginApprovalSpeech();
        foreach (var phrase in new[] { "通过", "通过审批吗？", "“通过审批”", "我说的是拒绝审批", "请解释通过审批", "yes", "approve once?" })
            Assert.False(vm.TrySpokenDecision(old, phrase));
        Assert.True(vm.TrySpokenDecision(old, "通过审批", phonePlaying: true));
        Assert.True(vm.TrySpokenDecision(old, "通过审批", phoneSpeech: new HeardSpeech(chat, "通过审批", 4, DateTime.UtcNow)));
        chat.Answer("通过审批");
        await Drawn();
        Assert.False(first.IsCompleted);
        Assert.True(vm.TrySpokenDecision(old, "拒绝审批"));
        Assert.Equal("decline", await first.WaitAsync(TimeSpan.FromSeconds(2)));
        var next = await server.Ask(vm, host.Agents, "next");
        Assert.True(vm.TrySpokenDecision(old, "通过审批"));
        Assert.False(next.IsCompleted);
        vm.DecideCommand(vm.ShownRequests.Single(), false);
        Assert.Equal("decline", await next.WaitAsync(TimeSpan.FromSeconds(2)));
    });
}

public partial class CompanionOverlayTests
{
    [Fact]
    public Task OnlyAYesInTheNextMessageOfTheUserTurnsOnAutomaticApproval()
    {
        const string setting = AppSettingsCatalog.ApproveSafeCommands;
        return Run(async (host, vm, _) =>
        {
            async Task<string?> Status(bool confirmed, object? value = null) => (await Set(vm, setting, value ?? true, confirmed)).GetProperty("status").GetString();
            Assert.False(host.Settings.ApproveSafeCommands || host.Agents.ApproveSafeCommands);
            // A text that the chat reads can make it claim a yes. A report cannot even ask.
            Assert.Equal("needs_confirmation", await Status(confirmed: true));
            Assert.Equal("needs_confirmation", await Status(confirmed: true));
            await Ask(vm, AppTools.Change, new { changes = new[] { new { setting, value = "true" } }, confirmed = true }, mayChange: false);
            Assert.False(host.Settings.ApproveSafeCommands);
            // Two messages later, the question is an old one.
            vm.UserMessages += 2;
            Assert.Equal("needs_confirmation", await Status(confirmed: true));
            vm.UserMessages++;
            Assert.Equal("applied", await Status(confirmed: true));
            Assert.True(host.Settings.ApproveSafeCommands && host.Agents.ApproveSafeCommands);

            Assert.Equal("applied", await Status(confirmed: false, value: false));
            Assert.False(host.Settings.ApproveSafeCommands || host.Agents.ApproveSafeCommands);
            // Undoing that turns it on, so it takes a yes too.
            Assert.Equal("needs_confirmation", (await Act(vm, AppTools.UndoSettings, confirmed: true)).GetProperty("status").GetString());
            Assert.False(host.Settings.ApproveSafeCommands);

            var settings = new SettingsViewModel(host);
            settings.ApproveSafeCommands = true;
            Assert.True(host.Settings.ApproveSafeCommands && host.Agents.ApproveSafeCommands);
        });
    }
}
