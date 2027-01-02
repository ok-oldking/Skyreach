using System.Text.Json;
using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Localization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Skyreach.App.Tests;

/// <summary>One conversation goes on in several sessions, and nobody has to look after them.</summary>
public partial class CompanionOverlayTests
{
    private class LongChat : PlainChat, ICompactingChat
    {
        public int ContextTokens { get; set; }
        public DateTime? LastUsed { get; set; }
        public TimeSpan CacheLasts { get; set; } = CacheLife.Claude;
        public int CompactAt { get; set; }
        public bool HasWorked { get; set; }
        public int Compactions, Opened;
        public bool KeepsWaiting;
        public Func<Task<bool>> Compact = () => Task.FromResult(true);
        public Task<bool> CompactAsync()
        {
            Compactions++;
            return Compact();
        }
        public override void OpenChat(string providerId)
        {
            Opened++;
            if (!KeepsWaiting) Show(new ChatSession($"new-{Opened}", "plain"));
        }
    }

    private static readonly ChatMessage[] Talk = [new("user", "Hello"), new("assistant", "Hi.")];
    private static string[] Lines(OverlayViewModel vm) => vm.History.Select(m => (m.IsDivider ? "-- " : "") + m.Text).ToArray();

    private static async Task Opened(OverlayViewModel vm, PlainChat chat, params ChatMessage[] messages)
    {
        vm.IsConnected = true;
        chat.Show(new ChatSession("a", "plain", messages));
        await Until(() => vm.Session?.Id == "a");
        chat.Name("chat-a");
        Dispatcher.UIThread.RunJobs();
    }

    private static void Say(OverlayViewModel vm, string text)
    {
        vm.ComposerText = text;
        vm.SendCommand.Execute(null);
    }

    [Fact]
    public Task TheConversationGoesOnWithAnotherAgent()
    {
        var (first, second) = (new LongChat(), new LongChat());
        Dictionary<string, string> firstSaved = [], secondSaved = new() { ["chat"] = "older" };
        var (one, two) = (Fake(first, saved: firstSaved), Fake(second, saved: secondSaved) with { Id = "other", Name = "Other" });
        return Run(async (host, vm, _) =>
        {
            await Opened(vm, first, Talk);
            Assert.True(host.SwitchProvider(two));
            // Its older chat has nothing to do with this conversation.
            Assert.Equal(("", "Hello", "Hi."), (secondSaved["chat"], vm.Prompt, vm.ReplyText));

            // Nothing was said yet, so going back changes nothing.
            Assert.True(host.SwitchProvider(one));
            Assert.Equal("chat-a", firstSaved["chat"]);
            first.Show(new ChatSession("b", "plain", Talk));
            await Until(() => vm.Session?.Id == "b");
            first.Name("chat-a");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(("Hello", "Hi.", 0), (vm.Prompt, vm.ReplyText, vm.History.Count));
            Say(vm, "Again");
            Assert.Null(first.Sent[^1].Handover);
            first.Finish();
            await Until(() => !vm.IsReplyPending);

            Assert.True(host.SwitchProvider(two));
            second.Show(new ChatSession("c", "other"));
            await Until(() => vm.Session?.Id == "c");
            Assert.DoesNotContain(vm.History, m => m.IsDivider);
            Say(vm, "And now?");
            Assert.Equal(["Hello", "Hi.", "Again", "Done.", "-- Continued with Plain"], Lines(vm));
            Assert.Contains("User: Again\n\nYou: Done.", second.Sent[^1].Handover);
            second.Accept();
            second.Name("chat-c");
            second.Finish();
            await Until(() => !vm.IsReplyPending);
            // Only once.
            Say(vm, "Thanks");
            Assert.Null(second.Sent[^1].Handover);
            second.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Single(vm.History, m => m.IsDivider);
            Assert.Equal("chat-c", secondSaved["chat"]);
            Assert.Equal(("chat-c", 5), (SavedConversation.Read()!.Chat, SavedConversation.Read()!.Messages.Count));

            // Start fresh knows nothing of it.
            vm.NewChatCommand.Execute(null);
            await Until(() => vm.Session?.Id == "new-1");
            Assert.False(vm.HasConversation);
            Say(vm, "Something else");
            Assert.Null(second.Sent[^1].Handover);
        }, provider: one);
    }

    private sealed class ToolChat : LongChat, IToolChat
    {
        public Skyreach.Core.Platform.IDesktopControl? Desktop { get; set; }
        public IAgentTools? Agents { get; set; }
        public ISnapshotTools? Snapshots { get; set; }
        public IHistoryTools? History { get; set; }
        public IAppTools? App { get; set; }
#pragma warning disable CS0067
        public event Action<string>? Operating;
        public event Action<string>? Progress;
        public event Action<string>? Notice;
        public event Action? UtteranceIgnored;
#pragma warning restore CS0067
    }

    [Fact]
    public Task OneConversationIsOneLineAcrossAccountsUntilTheUserStartsANewChat()
    {
        var (own, relay) = (new ToolChat { ContextTokens = 200_000, IsConnecting = false }, new ToolChat { IsConnecting = false });
        var (one, two) = (Fake(own), Fake(relay) with { Id = "codex@relay", App = "codex@relay" });
        return Run(async (host, vm, _) =>
        {
            string[] Parts() => new ConversationLedger().Get(vm.Lines.Open(null, host.Provider.App, host.Provider == two ? "chat-b" : "chat-a", "", false))!.Parts.Select(p => $"{p.App} {p.Chat} {p.Reason}").ToArray();
            await Opened(vm, own, Talk);
            Assert.Same(vm.Past, own.History);
            Say(vm, "Question");
            own.Finish();
            await Until(() => !vm.IsReplyPending);
            vm.TickSession(DateTime.UtcNow.AddSeconds(40));
            await Until(() => vm.IsIdle);
            Assert.Equal(1, own.Compactions);

            Assert.True(host.SwitchProvider(two));
            Assert.Same(vm.Past, relay.History);
            // Skyreach could be closed before the other account answers.
            var kept = SavedConversation.Read()!;
            Assert.Equal((two.Id, true, 4), (kept.Provider, kept.IsPending, kept.Messages.Count));
            Assert.NotNull(new ConversationLedger().Get(kept.Line)!.Parts.Single().Compacted);
            relay.Show(new ChatSession("s2", two.Id));
            await Until(() => vm.Session?.Id == "s2");
            Say(vm, "And now?");
            Assert.True(relay.Sent[^1].Stamp!.Fresh);
            Assert.Equal(own.Sent[^1].Stamp!.Sent, relay.Sent[^1].Stamp!.Previous);
            Assert.Contains("ended in its session 1", relay.Sent[^1].Handover);
            relay.Accept();
            relay.Name("chat-b");
            relay.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(["codex chat-a start", "codex@relay chat-b switched"], Parts());

            // The app went away and came back to the same chat.
            relay.Show(new ChatSession("s3", two.Id, Talk));
            await Until(() => vm.Session?.Id == "s3");
            relay.Name("chat-b");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, Parts().Length);
            // Another app has the chat open, so it goes on in a copy.
            relay.Name("chat-copy");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("codex@relay chat-copy copied", Parts()[^1]);

            vm.NewChatCommand.Execute(null);
            await Until(() => vm.Session?.Id == "new-1");
            relay.Name("chat-new");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, Parts().Length);
            var line = vm.Lines.Open(null, two.App, "chat-new", "", false);
            Assert.Equal("chat-new", Assert.Single(vm.Lines.Get(line)!.Parts).Chat);
        }, provider: one);
    }

    [Fact]
    public Task AnUnfinishedChangeOfTheAccountGoesOnAfterARestart()
    {
        var chat = new ToolChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            var line = vm.Lines.Open(null, "codex@old", "restart-a", "copied", used: true);
            new SavedConversation("plain", "", Talk) { Line = line }.Save();
            vm.IsConnected = true;
            chat.Show(new ChatSession("b", "plain"));
            await Until(() => vm.Session?.Id == "b");
            Say(vm, "Go on");
            Assert.Contains("ended in its session 1", chat.Sent[^1].Handover);
            chat.Accept();
            chat.Name("restart-b");
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(["restart-a", "restart-b"], new ConversationLedger().Get(line)!.Parts.Select(p => p.Chat));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task WhatWasSaidBeforeIsBackAfterARestart()
    {
        var chat = new LongChat();
        return Run(async (_, vm, _) =>
        {
            vm.IsConnected = true;
            new SavedConversation("plain", "chat-a", [.. Talk, new(ChatMessage.DividerRole, "Continued with Plain")]).Save();
            await Opened(vm, chat, new("user", "And now?"), new("assistant", "Later."));
            Assert.Equal(["Hello", "Hi.", "-- Continued with Plain"], Lines(vm));
            Assert.Equal(("And now?", "Later."), (vm.Prompt, vm.ReplyText));

            // Skyreach was closed after the agent changed, and before anything was said.
            chat.Show(null!);
            await Until(() => vm.Session == null);
            new SavedConversation("plain", "", Talk).Save();
            chat.Show(new ChatSession("b", "plain"));
            await Until(() => vm.Session?.Id == "b");
            Assert.Equal(("Hello", "Hi."), (vm.Prompt, vm.ReplyText));
            Say(vm, "Go on");
            Assert.Contains("You: Hi.", chat.Sent[^1].Handover);
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AMessageThatTheSessionCannotTakeGoesToANewOne(bool afterSending)
    {
        var chat = new LongChat();
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            Say(vm, "Question");
            if (afterSending) { chat.Accept(); chat.Break("Your input exceeds the context window of this model"); }
            else chat.Refuse(ClaudeCodeBackend.Gone);
            await Until(() => chat.Sent.Count == 2);
            Assert.Equal(("new-1", "Question"), (chat.Sent[1].SessionId, chat.Sent[1].Text));
            Assert.Equal(chat.Sent[0].Stamp!.Sent, chat.Sent[1].Stamp!.Sent);
            Assert.Equal(chat.Sent[0].Stamp!.Previous, chat.Sent[1].Stamp!.Previous);
            Assert.True(chat.Sent[1].Stamp!.Fresh);
            Assert.Contains("User: Hello", chat.Sent[1].Handover);
            Assert.DoesNotContain("Question", chat.Sent[1].Handover);
            Assert.True(vm.IsReplyPending);
            Assert.False(vm.StatusIsError);
            Assert.Equal(["Hello", "Hi.", "-- Continued in a new session"], Lines(vm));
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(("Question", "Done.", ""), (vm.Prompt, vm.ReplyText, vm.ComposerText));

            // A session that never answered is not replaced by another one, again and again.
            vm.NewChatCommand.Execute(null);
            await Until(() => vm.Session?.Id == "new-2");
            Say(vm, "Too much");
            chat.Accept();
            chat.Break("Your input exceeds the context window of this model");
            await Until(() => !vm.IsReplyPending);
            Assert.True(vm.StatusIsError);
            Assert.Equal((2, 3), (chat.Opened, chat.Sent.Count));
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task WhatTheAgentDidIsNotDoneTwice(bool worked, bool recording)
    {
        var chat = new LongChat { HasWorked = worked };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            Say(vm, "Delete it");
            chat.Accept();
            chat.Break(recording ? AntigravityBackend.BadRecording : "Your input exceeds the context window of this model");
            await Until(() => vm.Session?.Id == "new-1" && !vm.IsReplyPending);
            Assert.Single(chat.Sent);
            Assert.True(vm.StatusIsError);
            Assert.Equal("Delete it", vm.Prompt);
            Say(vm, "Well?");
            Assert.Contains("User: Delete it", chat.Sent[1].Handover);
            Assert.Equal(["Hello", "Hi.", "Delete it", "-- Continued in a new session"], Lines(vm));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AMessageComesBackWhenNoNewSessionOpens()
    {
        var chat = new LongChat { KeepsWaiting = true };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            Say(vm, "Question");
            chat.Refuse(ClaudeCodeBackend.Gone);
            await Until(() => chat.Opened == 1);
            chat.FailToOpen("Not now");
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(("Question", true), (vm.ComposerText, vm.StatusIsError));
            Assert.Null(SavedConversation.Read());
        }, provider: Fake(chat));
    }

    [Fact]
    public Task CorrectedHistorySurvivesRestartAndGoesOnceToTheShortenedChat()
    {
        var chat = new LongChat { ContextTokens = 200_000, IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            var message = new ChatMessage("user", "AB store").Correct("App Store");
            new SavedConversation("plain", "chat-a", [message]).Save();
            var restored = SavedConversation.Read()!.Messages.Single();
            Assert.Equal(message.Text, restored.Text);
            Assert.True(restored.WasCorrected);
            Assert.Null(restored.OriginalText);
            await Opened(vm, chat, restored, new("assistant", "OK"));
            Assert.Equal(message.Text, vm.DisplayPrompt);
            Assert.Null(vm.OriginalPrompt);
            Say(vm, "More");
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            vm.TickSession(DateTime.UtcNow.AddSeconds(40));
            Assert.Equal(1, chat.Compactions);
            Say(vm, "Next");
            Assert.Contains("App Store", chat.Sent[^1].Handover);
            Assert.DoesNotContain("AB store", chat.Sent[^1].Handover);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Say(vm, "Again");
            Assert.Null(chat.Sent[^1].Handover);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ALongChatIsShortenedInAPauseAndNotTooOften()
    {
        var chat = new LongChat { ContextTokens = 200_000, IsConnecting = false };
        return Run(async (host, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            Assert.Equal(180_000, chat.CompactAt);
            var now = DateTime.UtcNow;
            // Nothing was said since it was opened.
            vm.TickSession(now.AddMinutes(1));
            Assert.Equal(0, chat.Compactions);
            async Task Reply(int size)
            {
                Say(vm, "Question");
                chat.Finish();
                await Until(() => !vm.IsReplyPending);
                chat.ContextTokens = size;
            }
            await Reply(190_000);
            vm.TickSession(DateTime.UtcNow.AddSeconds(20));
            Assert.Equal(0, chat.Compactions);
            var running = new TaskCompletionSource<bool>();
            chat.Compact = () => running.Task;
            vm.TickSession(DateTime.UtcNow.AddSeconds(40));
            vm.TickSession(DateTime.UtcNow.AddSeconds(41));
            Assert.Equal(1, chat.Compactions);
            // Nobody sees it, but Skyreach is not idle.
            Assert.Equal((false, false, ""), (vm.IsReplyPending, vm.IsIdle, vm.Status));
            chat.ContextTokens = 175_000;
            running.SetResult(true);
            await Until(() => vm.IsIdle);
            await Reply(200_000);
            Assert.True(chat.Sent[^1].Stamp!.Fresh);
            vm.TickSession(DateTime.UtcNow.AddSeconds(40));
            Assert.Equal(1, chat.Compactions);
            await Reply(206_000);
            vm.TickSession(DateTime.UtcNow.AddSeconds(40));
            Assert.Equal(2, chat.Compactions);

            host.Store.Update(s => s.CompactChatAt = 220_000);
            await Reply(219_000);
            vm.TickSession(DateTime.UtcNow.AddSeconds(40));
            Assert.Equal(2, chat.Compactions);
            Assert.Equal(0, chat.Opened);
        }, provider: Fake(chat));
    }

    /// <summary>Shortening reads the whole chat, so it is only worth it while the agent still has it in its cache. How long that is depends on the provider.</summary>
    [Theory]
    [InlineData(5, 4, true)]
    [InlineData(5, 6, false)]
    [InlineData(40, 39, true)]
    [InlineData(40, 41, false)]
    [InlineData(60, 59, true)]
    [InlineData(60, 61, false)]
    [InlineData(180, 170, true)]
    [InlineData(180, 181, false)]
    public Task AChatIsShortenedInItsCacheAndLeftAfterIt(int lasts, int quiet, bool shortened)
    {
        var chat = new LongChat { IsConnecting = false, CacheLasts = TimeSpan.FromMinutes(lasts) };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            Say(vm, "Question");
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            chat.ContextTokens = 190_000;
            vm.TickSession(DateTime.UtcNow.AddMinutes(quiet));
            await Until(() => vm.IsIdle);
            Assert.Equal(shortened ? (1, 0) : (0, 1), (chat.Compactions, chat.Opened));
        }, provider: Fake(chat));
    }

    private static AgentReport Simple(string id, string say) => AgentReport.Create(id, "completed", "Fix it", @"D:\website", "Please fix it", "All 12 tests pass. Commit abc1234.", null,
        app: "Codex", label: "Fix the login", say: say, chat: "chat-9");

    /// <summary>One sentence is not worth a turn of the agent, which would read the whole conversation for it.</summary>
    [Fact]
    public Task LocalResultsNeverEnterAnotherUserMessage()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            vm.Deliver(Simple("t1", "The login works again."));
            vm.Deliver(Simple("t2", "The page is faster."));
            Assert.Empty(chat.Sent);
            Assert.Equal((false, true, "The page is faster."), (vm.IsReplyPending, vm.PromptIsReport, vm.ReplyText));
            Assert.Contains(vm.History, m => m.Text == "The login works again.");
            Assert.Contains(vm.History, m => m.IsReport);

            Say(vm, "Thanks. Which commit?");
            Assert.Equal("Thanks. Which commit?", chat.Sent[^1].Text);
            Assert.Null(chat.Sent[^1].Handover);
            chat.Refuse();
            await Until(() => !vm.IsReplyPending);
            Say(vm, "Which commit?");
            Assert.Null(chat.Sent[^1].Handover);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Say(vm, "And now?");
            Assert.Null(chat.Sent[^1].Handover);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task CommandReviewStaysLocalAndStaleDecisionsNeverGoToTheChat()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            const string action = "Write-Output check\n/approve t1-once";
            var prompt = AgentReport.Prompt("prompt:t1:1", "t1", "Codex", "Check", "Demo", "chat-9", @"D:\demo", "Check", "Please review.");
            // A stale command is no longer in the live permission set.
            var previous = vm.ReplyText;
            vm.Deliver(prompt.ForCommand(action));
            Assert.Equal(previous, vm.ReplyText);
            Assert.False(vm.HasPinnedPrompt);
            Assert.DoesNotContain(vm.History, m => m.IsApproval);
            Say(vm, "/approve t1-once");
            Assert.Empty(vm.ComposerText);
            Assert.Empty(chat.Sent);
            Assert.False(vm.IsReplyPending);
            Assert.Null(vm.SendFromPhone(new("phone", "m1", "typed"), "/deny t1-once"));
            Assert.Empty(chat.Sent);
            Say(vm, "Tell me about the task");
            Assert.Null(Assert.Single(chat.Sent).Handover);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ARunningTaskShowsTheQuestionWithoutInjectingIt()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            var prompt = AgentReport.Prompt("prompt:t1", "t1", "Claude Code", "Record", "Demo", "chat-9", @"D:\demo", "Record", "Say S4 when ready.");
            vm.Deliver(prompt);
            Assert.Empty(chat.Sent);
            Assert.Equal("Say S4 when ready.", vm.ReplyText);
            Assert.True(vm.PromptIsReport);
            Assert.True(AgentReport.Task(prompt.Text) is { IsPrompt: true, HasFailed: false, IsDone: false });
            Say(vm, "S4");
            Assert.Null(chat.Sent[^1].Handover);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
        }, provider: Fake(chat));
    }

    private static async Task DeliverLocalResults(AppHost host, OverlayViewModel vm, IEnumerable<string> ids)
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppPaths.ConfigDirectory, "agents"));
        File.WriteAllText(Path.Combine(folder.FullName, "agent-tasks.json"), JsonSerializer.Serialize(ids.Select(id =>
            new AgentTasks.Saved(id, "chat-" + id, "client-" + id, DateTime.UtcNow, false, Summary: "Fix " + id,
                Outcome: new("completed", DateTime.UtcNow, Delivery.Active, null, "proof " + id, null, false, true, null, null)))));
        host.Agents = new AgentTasks(_ => throw new InvalidOperationException(), folder.FullName);
        host.Agents.Start();
        vm.DeliverReport();
        await Until(() => host.Agents.NextReport() == null);
    }

    [Fact]
    public async Task TwoChineseTaskUpdatesChangeOnlyTheSpeechRequest()
    {
        var chat = new LongChat { IsConnecting = false };
        var speakers = new Speakers();
        using var server = new FakeVoice.Server((_, _, stream) =>
            FakeVoice.SendAsync(stream, "200 OK", "audio/pcm;rate=16000", new byte[20]));
        try
        {
            await Run(async (host, vm, _) =>
            {
                await Opened(vm, chat, Talk);
                host.Settings.PlayingBackend = "remote";
                host.Settings.RemoteTtsUrl = server.Address;
                host.Settings.RemoteTtsModel = "test";
                host.ApplyVoiceSettings();
                try
                {
                    Localizer.Instance.SetLanguage("zh");
                    await DeliverLocalResults(host, vm, ["r1", "r2"]);
                    await Until(() => !host.Voice.IsPlaying);
                }
                finally { Localizer.Instance.SetLanguage(host.Settings.Language); }

                Assert.Empty(chat.Sent);
                const string shown = "2 项任务更新：Fix r1, Fix r2";
                Assert.Equal(shown, vm.ReplyText);
                var reply = new ReplyView { Text = vm.ReplyText };
                var block = Assert.Single(reply.Children.OfType<SelectableTextBlock>());
                block.SelectionEnd = shown.Length;
                using var copy = ChatClipboard.Create([block], plainOnly: true);
                Assert.Equal(shown, copy?.TryGetText());

                var request = Assert.Single(server.Requests);
                Assert.Equal("/v1/audio/speech", request.Path);
                using var payload = JsonDocument.Parse(request.Body);
                Assert.Equal("两项任务更新：Fix r1, Fix r2。", payload.RootElement.GetProperty("input").GetString());
            }, services => services with { Audio = speakers }, provider: Fake(chat));
        }
        finally { speakers.TurnOff(); }
    }

    [Fact]
    public Task FiveLocalResultsUseOneNotificationAndNoChatTurn()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (host, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            var ids = Enumerable.Range(1, 5).Select(i => $"r{i}").ToList();
            await DeliverLocalResults(host, vm, ids);
            Assert.Empty(chat.Sent);
            Assert.StartsWith("5 task updates", vm.ReplyText);
            Assert.Equal(ids, vm.History.Select(m => m.Task).Append(vm.PromptTask).OfType<TaskReport>().Select(t => t.Id));
            vm.DeliverReport();
            Assert.Equal(4, vm.History.Count(m => m.IsReport));
            Say(vm, "I am back");
            Assert.Null(Assert.Single(chat.Sent).Handover);
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData("completed", "en", "“Fix it” is done in another conversation.")]
    [InlineData("failed", "en", "“Fix it” failed in another conversation. The build fails.")]
    [InlineData("completed", "zh", "另一个会话中的“Fix it”已完成。")]
    [InlineData("failed", "zh", "另一个会话中的“Fix it”失败了。出错了，请重试。原始错误：The build fails.")]
    public Task AResultOfAnotherConversationIsToldHereAndKeptThere(string state, string language, string told)
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage(language);
            vm.IsExpanded = true;
            var other = Guid.NewGuid().ToString("N");
            var report = AgentReport.Create("t1", state, "Fix it", @"D:\website", "Please fix it", "Proof", state == "failed" ? "The build fails." : "", app: "Codex") with { Conversation = other, Body = "Proof" };
            vm.ShowTaskList([Task_("t1", state == "failed" ? AgentTaskStage.Failed : AgentTaskStage.Completed, "Fix it", ended: true)], Now);
            vm.Deliver(report);
            Assert.Equal((told, true), (vm.ChatNotice, vm.ShowChatNotice));
            Assert.Equal(("Hello", "Hi.", 0), (vm.Prompt, vm.ReplyText, vm.History.Count));
            Assert.Equal("t1", Assert.Single(vm.Lines.Results(other)).Task?.Id);
            Assert.Empty(chat.Sent);
            // The same one again is no news.
            vm.ExpireTaskNotice(DateTime.UtcNow.AddMinutes(1));
            Assert.Equal("", vm.ChatNotice);
            vm.Deliver(report);
            Assert.Equal("", vm.ChatNotice);
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData(false, "3 task updates, 2 failed: Fix r1, Fix r2, Fix r3")]
    [InlineData(true, "3 task updates in other conversations, 2 failed: Fix r1, Fix r2, Fix r3")]
    public Task OneAnnouncementOfSeveralResultsTellsHowManyFailed(bool elsewhere, string told)
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (host, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            var folder = Directory.CreateDirectory(Path.Combine(AppPaths.ConfigDirectory, "agents"));
            var line = elsewhere ? Guid.NewGuid().ToString("N") : null;
            File.WriteAllText(Path.Combine(folder.FullName, "agent-tasks.json"), JsonSerializer.Serialize(Enumerable.Range(1, 3).Select(i =>
                new AgentTasks.Saved("r" + i, "chat-" + i, "client-" + i, DateTime.UtcNow, false, Summary: "Fix r" + i, Conversation: line,
                    Outcome: new(i == 2 ? "completed" : "failed", DateTime.UtcNow, Delivery.Active, i == 2 ? null : "It broke.", "proof", null, false, i == 2, null, null)))));
            host.Agents = new AgentTasks(_ => throw new InvalidOperationException(), folder.FullName);
            host.Agents.Start();
            vm.DeliverReport();
            await Until(() => host.Agents.NextReport() == null);
            Assert.Equal(told, elsewhere ? vm.ChatNotice : vm.ReplyText);
            Assert.Equal(elsewhere ? "Hi." : told, vm.ReplyText);
            Assert.Empty(chat.Sent);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task RestoredResultsKeepTheirPlaceInTheConversation()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            AgentReport Result(string id) => AgentReport.Create(id, "completed", "Task " + id, @"D:\website", "Request", "Proof " + id, "", app: "Codex", say: "Summary " + id) with { Body = "Proof " + id };
            string[] All() => [.. vm.History.Select(m => m.Task?.Id ?? m.Text), vm.PromptTask?.Id ?? vm.Prompt, vm.ReplyText];
            ChatMessage[] second = [new("user", "Second"), new("assistant", "Two.")], third = [new("user", "Third"), new("assistant", "Three.")];
            async Task Reopen(params ChatMessage[] messages)
            {
                chat.Show(new ChatSession("b" + messages.Length, "plain", [new("user", "Another"), new("assistant", "Chat.")]));
                await Until(() => vm.Session?.Id == "b" + messages.Length);
                chat.Name("chat-b");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["Another", "Chat."], All());
                chat.Show(new ChatSession("a" + messages.Length, "plain", messages));
                await Until(() => vm.Session?.Id == "a" + messages.Length);
                chat.Name("chat-a");
                Dispatcher.UIThread.RunJobs();
            }
            await Opened(vm, chat, Talk);
            vm.Deliver(Result("t1"));
            vm.Deliver(Result("t2"));
            Assert.Equal(["Hello", "Hi.", "t1", "Summary t1", "t2", "Summary t2"], All());

            // Nothing came after them, so the last one is the latest exchange again.
            await Reopen(Talk);
            Assert.Equal(["Hello", "Hi.", "t1", "Summary t1", "t2", "Summary t2"], All());
            Assert.True(vm.PromptIsReport);

            await Reopen([.. Talk, .. second, .. third]);
            Assert.Equal(["Hello", "Hi.", "t1", "t2", "Second", "Two.", "Third", "Three."], All());
            Assert.Equal(("Third", false), (vm.Prompt, vm.PromptIsReport));

            // One that came while another conversation was open belongs at the end, and stays there when this one goes on.
            var line = vm.Lines.Open(null, "codex", "chat-a", "start", true);
            await Reopen([.. Talk, .. second]);
            chat.Show(new ChatSession("c", "plain", [new("user", "Another"), new("assistant", "Chat.")]));
            await Until(() => vm.Session?.Id == "c");
            chat.Name("chat-b");
            Dispatcher.UIThread.RunJobs();
            vm.Deliver(Result("t3") with { Conversation = line });
            chat.Show(new ChatSession("d", "plain", [.. Talk, .. second]));
            await Until(() => vm.Session?.Id == "d");
            chat.Name("chat-a");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["Hello", "Hi.", "t1", "t2", "Second", "Two.", "t3", "Summary t3"], All());
            await Reopen([.. Talk, .. second, .. third]);
            Assert.Equal(["Hello", "Hi.", "t1", "t2", "Second", "Two.", "t3", "Third", "Three."], All());
        }, provider: Fake(chat));
    }

    [Fact]
    public Task RawDelegatedReportsStayOutOfTheMainTimelineWhileDetailsAndOrdinaryChatStayIntact()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            const string markdownTableReport = """
                ## Remote and local

                | Worktree | Branch | Status | Link |
                | --- | --- | --- | --- |
                | desktop | master | f3e0cf2 | https://github.com/example/skyreach-desktop/pull/8 |

                **Your call:** merge or leave open?
                """;
            const string rawLogReport = """
                [18:20:01] Building Skyreach.slnx...
                [18:20:14] Passed! - Failed: 0, Passed: 42, Skipped: 0
                [18:20:15] Stack trace details omitted
                """;
            const string ordinaryMarkdown = """
                ## Summary table

                | Item | Result |
                | --- | --- |
                | Chat | Preserved |

                See https://github.com/example/skyreach-desktop/pull/8 for context.
                """;

            await Opened(vm, chat, [new("user", "Show me a Markdown table"), new("assistant", ordinaryMarkdown)]);
            Assert.Equal(ordinaryMarkdown, vm.ReplyText);

            // 1. Live completion without short summary (e.g. raw Markdown table & "**Your call:**").
            var tableReport = AgentReport.Create("8730dbcb", "completed", "Desktop post-PR report", @"E:\projects\skyreach-desktop",
                "Check remote and local branches", markdownTableReport, null, app: "Claude Code", label: "Desktop post-PR report", say: null) with { Body = markdownTableReport };
            vm.Deliver(tableReport);
            Assert.True(vm.PromptIsReport);
            Assert.Equal("8730dbcb", vm.PromptTask?.Id);
            Assert.DoesNotContain("## Remote and local", vm.ReplyText);
            Assert.DoesNotContain("**Your call:**", vm.ReplyText);
            Assert.DoesNotContain("| Worktree |", vm.ReplyText);
            Assert.Equal(AgentReport.Visible(tableReport.Text), vm.ReplyText);

            // Full untruncated report opens on demand in task details.
            vm.ShowReportCommand.Execute(vm.PromptTask!);
            Assert.Equal(markdownTableReport, vm.TaskMarkdown);
            vm.CloseTaskCommand.Execute(null);

            // 2. Live completion with raw multi-line log and empty attention (pending/unresolved report with no short line).
            var openLogReport = AgentReport.Create("open-log", "completed", "Verify build logs", @"E:\projects\skyreach-desktop",
                "Run build and collect logs", rawLogReport, null, app: "Codex", label: "Verify build logs", say: null, attention: "") with { Body = rawLogReport };
            vm.Deliver(openLogReport);
            Assert.DoesNotContain("[18:20:01]", vm.ReplyText);
            Assert.Equal(AgentReport.Visible(openLogReport.Text), vm.ReplyText);

            // 3. Actionable question on an unresolved report is preserved, without leaking raw body.
            var actionableReport = AgentReport.Create("ask-1", "completed", "Merge check", @"E:\projects\skyreach-desktop",
                "Check PR #8", markdownTableReport, null, app: "Codex", label: "Merge check", say: null, attention: "Should I merge PR #8 now?") with { Body = markdownTableReport };
            vm.Deliver(actionableReport);
            Assert.Equal("Should I merge PR #8 now?", vm.ReplyText);
            Assert.DoesNotContain("## Remote and local", vm.ReplyText);

            // 4. Short spoken summary is preserved alongside the compact card.
            var shortReport = AgentReport.Create("9c448731", "completed", "iPhone sync check", @"E:\projects\skyreach-client",
                "Check iPhone build", rawLogReport, null, app: "Codex", label: "iPhone sync check", say: "iPhone checks passed.") with { Body = rawLogReport };
            vm.Deliver(shortReport);
            Assert.Equal("iPhone checks passed.", vm.ReplyText);
            Assert.DoesNotContain("[18:20:01]", vm.ReplyText);

            // Ordinary long Markdown assistant reply in History stays completely untouched.
            Assert.Contains(vm.History, m => m.IsReply && m.Text == ordinaryMarkdown);
            Assert.DoesNotContain(vm.History, m => m.IsReply && (m.Text.Contains("## Remote and local") || m.Text.Contains("[18:20:01]")));

            // 5. History replay / restart: persisted ConversationLedger results never leak raw Result.
            var line = vm.Lines.Open(null, "codex", "chat-a", "start", true);
            var legacyWithoutSay = AgentReport.Message(tableReport.Text) with
            {
                Task = AgentReport.Task(tableReport.Text)! with { Id = "legacy-1", Result = markdownTableReport, Say = null, Cut = false }
            };
            Assert.True(vm.Lines.Deliver(line, legacyWithoutSay, out _));
            chat.Show(new ChatSession("other", "plain", [new("user", "Other"), new("assistant", "Ok.")]));
            await Until(() => vm.Session?.Id == "other");
            chat.Name("chat-other");
            Dispatcher.UIThread.RunJobs();

            chat.Show(new ChatSession("reopened", "plain", [new("user", "Show me a Markdown table"), new("assistant", ordinaryMarkdown)]));
            await Until(() => vm.Session?.Id == "reopened");
            chat.Name("chat-a");
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(vm.History, m => m.IsReply && m.Text == ordinaryMarkdown);
            Assert.DoesNotContain("## Remote and local", vm.ReplyText);
            Assert.DoesNotContain(vm.History, m => m.IsReply && (m.Text.Contains("## Remote and local") || m.Text.Contains("[18:20:01]")));
            var restoredLegacy = vm.History.Select(m => m.Task).Append(vm.PromptTask).Single(t => t?.Id == "legacy-1")!;
            vm.ShowReportCommand.Execute(restoredLegacy);
            Assert.Equal(markdownTableReport, vm.TaskMarkdown);
            vm.CloseTaskCommand.Execute(null);

            // 6. Previously saved buggy conversation history (raw report dumped as assistant reply right after report card)
            // is compacted on display without deleting the report record or truncating Task.Result, while ordinary Markdown stays intact.
            var legacyReportCard = new ChatMessage(ChatMessage.ReportRole, AgentReport.Visible(tableReport.Text))
            {
                Task = restoredLegacy
            };
            chat.Show(new ChatSession("legacy-saved", "plain", [
                new("user", "Show me a Markdown table"),
                new("assistant", ordinaryMarkdown),
                legacyReportCard,
                new("assistant", markdownTableReport),
                new("assistant", "Approved command output") { IsApproval = true }
            ]));
            await Until(() => vm.Session?.Id == "legacy-saved");
            Assert.Contains(vm.History, m => m.IsReply && m.Text == ordinaryMarkdown);
            Assert.DoesNotContain(vm.History, m => m.IsReply && m.Text.Contains("## Remote and local"));
            Assert.Contains(vm.History, m => m.IsReply && m.Text == AgentReport.Visible(tableReport.Text));
            Assert.Equal("Approved command output", vm.ReplyText);
            Assert.Equal(markdownTableReport, vm.History.Single(m => m.Task?.Id == "legacy-1").Task!.Result);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task WebSearchSharesOneTransientRowAndNeverStartsAReply()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            vm.IsExpanded = true;
            Say(vm, "Find devices");
            vm.SearchChanged("first", true, Now);
            vm.UpdateSearch(Now.AddSeconds(9));
            Assert.Empty(vm.VisibleTasks);
            Assert.Contains("Looking up", vm.Activity);
            vm.SearchChanged("second", true, Now.AddSeconds(10));
            var only = Assert.Single(vm.VisibleTasks);
            Assert.DoesNotContain("Looking up", vm.Activity);
            vm.SearchChanged("first", false, Now.AddSeconds(11));
            Assert.Same(only, Assert.Single(vm.VisibleTasks));
            vm.ShowTaskList([Task_("side", AgentTaskStage.Working) with { Project = "Side chat" }], Now);
            Assert.Equal("side", Assert.Single(vm.VisibleTasks).Id);
            vm.SearchChanged("second", false, Now.AddSeconds(12));
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Single(chat.Sent);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AFailureIsToldWithoutTheAgent()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            vm.Deliver(AgentReport.Create("t1", "failed", "Fix it", @"D:\website", "Please fix it", "", "The build fails.", app: "Codex"));
            Assert.Empty(chat.Sent);
            Assert.Equal("The build fails.", vm.ReplyText);
            Assert.False(vm.IsReplyPending);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ALargeChatThatRestedGoesOnInANewSession()
    {
        var chat = new LongChat { ContextTokens = 50_000, LastUsed = DateTime.UtcNow.AddHours(-3) };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            vm.TickSession(DateTime.UtcNow);
            Assert.Equal(0, chat.Opened);
            chat.ContextTokens = 70_000;
            vm.TickSession(DateTime.UtcNow);
            await Until(() => vm.Session?.Id == "new-1");
            vm.TickSession(DateTime.UtcNow);
            Assert.Equal((1, 0), (chat.Opened, chat.Compactions));
            Assert.Equal(("Hello", "Hi.", 0), (vm.Prompt, vm.ReplyText, vm.History.Count));
            Say(vm, "Good morning");
            Assert.Contains("You: Hi.", chat.Sent[^1].Handover);
            Assert.Equal(["Hello", "Hi.", "-- Continued in a new session"], Lines(vm));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task TheHeaderChoosesTheAgentAndTheModel()
    {
        var chat = new PickingChat();
        return Run(async (host, vm, _) =>
        {
            vm.IsExpanded = true;
            var window = new Skyreach.App.Views.OverlayWindow(host, vm) { KeepPosition = true };
            window.Show();
            try
            {
                Assert.Equal("Plain", vm.AgentModelLabel);
                chat.Show(new ModelPickerState([new("m1", "Fast")], "m1"));
                await Until(() => vm.AgentModelLabel == "Plain · Fast");
                var button = window.FindControl<Button>("AgentButton")!;
                var menu = (MenuFlyout)button.Flyout!;
                menu.ShowAt(button);
                Dispatcher.UIThread.RunJobs();
                var items = menu.Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? "").ToList();
                Assert.Equal(["Agent", .. ChatProviders.All.Select(p => p.Name), "Model"], items.Take(ChatProviders.All.Count + 2));
                Assert.Contains("Fast", items);
                menu.Hide();
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name is "RecentButton" or "ModelButton");
            }
            finally { window.Close(); }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task TheLengthOfAChatIsSetInTheSettingsAndByTheAgent()
    {
        var chat = new LongChat();
        return Run(async (host, vm, _) =>
        {
            var settings = new SettingsViewModel(host);
            try
            {
                Assert.Equal((180d, 180d, 220d, 10d, "180k tokens"), (settings.CompactAt, settings.LeastCompactAt, settings.MostCompactAt, settings.CompactStep, settings.CompactAtText));
                settings.CompactAt = 210;
                Assert.Equal((210_000, 210_000), (host.Settings.CompactChatAt, chat.CompactAt));
                Assert.Equal("invalid", (await Set(vm, "compact_chat_at", 150_000)).GetProperty("status").GetString());
                Assert.Equal("invalid", (await Set(vm, "compact_chat_at", 300_000)).GetProperty("status").GetString());
                await Set(vm, "compact_chat_at", 200_000);
                Settle(vm);
                await Until(() => settings.CompactAt == 200);
                Assert.Equal((200_000, 200_000), (host.Settings.CompactChatAt, chat.CompactAt));
            }
            finally { settings.Detach(); }
        }, provider: Fake(chat));
    }
}
