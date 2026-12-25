using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Avalonia.Controls;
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
    public Task ASimpleResultIsToldWithoutTheAgentWhichLearnsOfItWithTheNextMessage()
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
            var note = chat.Sent[^1].Handover!;
            Assert.Contains("The user heard: The login works again.", note);
            Assert.Contains("The user heard: The page is faster.", note);
            Assert.Contains("Commit abc1234.", note);
            Assert.Contains("id chat-9", note);
            // It did not arrive, so it goes along again.
            chat.Refuse();
            await Until(() => !vm.IsReplyPending);
            Say(vm, "Which commit?");
            Assert.Contains("The user heard: The login works again.", chat.Sent[^1].Handover);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Say(vm, "And now?");
            Assert.Null(chat.Sent[^1].Handover);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AResultThatNeedsMoreGoesToTheAgent()
    {
        var chat = new LongChat { IsConnecting = false };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat, Talk);
            vm.Deliver(AgentReport.Create("t1", "failed", "Fix it", @"D:\website", "Please fix it", "", "The build fails.", app: "Codex"));
            Assert.True(chat.Sent.Single().Report);
            Assert.True(vm.IsReplyPending);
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
            AddTheme();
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
