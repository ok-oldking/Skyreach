using System.Text.Json;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.App.Tests;

/// <summary>
/// What the next reply gets to know about one that was cut off. The chats and the other agent are made up, and the test makes the tool calls that a model would make.
/// So this shows what Skyreach tells and which sends it allows, not what a real model does with it.
/// </summary>
public partial class CompanionOverlayTests
{
    private const string Artwork = "Fix the whale's mouth in the pet artwork chat. Only change the picture, and do not commit.";
    private const string Question = "Does OK-WW run as admin?";

    /// <summary>One other chat that takes messages as a test wants it.</summary>
    private sealed class ArtworkAgent(string project) : IOtherAgent
    {
        public readonly List<(string Chat, string Message)> Messages = [];
        public bool Confirms = true;
        /// <summary>What a look into the chat shows: null when it cannot be read.</summary>
        public bool? Arrived;
        public string App => "claude";
        public string Name => "Claude Code";
        public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.FromResult<List<OtherChat>>([new(App, "pet-chat", "Pet artwork", project, DateTime.UtcNow), new(App, "ww-chat", "OK-WW", project, DateTime.UtcNow)]);
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => Task.FromResult<IReadOnlyList<ChatMessage>>([]);
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatRest?>(null);
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatTurn?>(null);
        public Task<(bool Known, ChatTurn? Turn)> FindAsync(OtherChat chat, string task, string place, string message, CancellationToken token) =>
            Task.FromResult((Arrived != null, Arrived == true ? new ChatTurn(place, false, message, "Done") : null));
        public bool Busy(string chat) => false;
        public bool CanSteer(string chat) => false;
        public string? CannotStart(string folder) => null;
        public IOtherRelay NewRelay() => new Relay(this);

        private sealed class Relay(ArtworkAgent owner) : IOtherRelay
        {
            public bool OwnsRunningTask => false;
            public bool RunsElsewhere => false;
            public bool CanSteer => false;
            public string Written => "";
            public TokenUse? Tokens => null;
            public ModelRun? Run { get; set; }
            public event Action<ModelUse>? Used { add { } remove { } }
            public event Action<string>? Note { add { } remove { } }
            public event Action? RunsHere { add { } remove { } }
            public event Action<string, string>? Placed;
            public event Action<Delivery>? Delivered;
            public Task<RelayResult> StartAsync(string folder, string title, string id, string message, CancellationToken token) => throw new InvalidOperationException("Every test names a chat.");
            public Task<RelayResult> SendAsync(OtherChat chat, string id, string message, bool now, CancellationToken token)
            {
                owner.Messages.Add((chat.Id, HandoverNote.Remove(message)));
                Placed?.Invoke(chat.Id, id);
                if (!owner.Confirms) return Task.FromResult(new RelayResult(false, "No receipt came.", "", Unsure: true));
                Delivered?.Invoke(Delivery.Active);
                return Task.FromResult(new RelayResult(true, null, "Done", ""));
            }
            public Task<RelayResult> RejoinAsync(OtherChat chat, string id, string place, bool ranHere, CancellationToken token) => Task.FromResult(new RelayResult(true, null, "Done", ""));
            public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) => Task.FromResult(new RelayResult(true, null, "Done", ""));
            public Task SteerAsync(string message, Action<Delivery> delivered, CancellationToken token) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private Task RunInterrupted(PlainChat chat, Func<AppHost, OverlayViewModel, ArtworkAgent, Task> test, string confirmation = TaskConfirmation.Immediate) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var other = new ArtworkAgent(state.Directory.CreateSubdirectory("pets").FullName);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, other) { ConfirmationMode = confirmation };
        host.Agents = agents;
        await Opened(vm, chat, Talk);
        await test(host, vm, other);
    }, provider: Fake(chat));

    private static Task<ToolResult> Use(AppHost host, string tool, object args, bool maySend = true) => host.Agents.AskAsync(tool, JsonSerializer.SerializeToElement(args), maySend, default);
    private static Task<ToolResult> SendArtwork(AppHost host, bool maySend = true) =>
        Use(host, AgentTools.Send, new { chat = "pet-chat", message = "Fix the whale's mouth. Only change the picture. Do not commit.", summary = "Fix the whale's mouth" }, maySend);

    /// <summary>A typed message while a reply runs ends that one and goes out.</summary>
    private static async Task Interrupt(OverlayViewModel vm, PlainChat chat, string text)
    {
        var sent = chat.Sent.Count;
        chat.Accept();
        Say(vm, text);
        Assert.Equal(sent, chat.Sent.Count);
        chat.Stop();
        await Until(() => chat.Sent.Count == sent + 1);
        Assert.Equal(text, chat.Sent[^1].Text);
    }

    private static async Task Complete(OverlayViewModel vm, PlainChat chat)
    {
        chat.Finish();
        await Until(() => !vm.IsReplyPending);
    }

    private static async Task StopReply(OverlayViewModel vm, PlainChat chat)
    {
        chat.Accept();
        vm.Stop();
        chat.Stop();
        await Until(() => !vm.IsReplyPending);
    }

    private static string NoteOf(PlainChat chat) => chat.Sent[^1].Handover ?? "";
    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public Task ASideQuestionKeepsTheArtworkCorrectionForExactlyOneSend()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            Say(vm, Artwork);
            Assert.Equal("", NoteOf(chat));
            // The lookups before send_task.
            await Use(host, AgentTools.Find, new { search = "pet" });
            await Use(host, AgentTools.ReadChat, new { chat = "pet-chat" });
            await Interrupt(vm, chat, Question);

            var note = NoteOf(chat);
            Assert.Contains($"The user asked: \"{Artwork}\"", note);
            Assert.Contains("the user sent the next message before it was finished. That alone does not cancel it.", note);
            Assert.Contains("It sent and changed no tasks", note);
            Assert.Contains("Answer the new message first.", note);
            Assert.Contains("original scope, limits and confirmation rules", note);
            // The question stays what the user wrote.
            Assert.Equal((Question, Question), (chat.Sent[^1].Text, vm.Prompt));
            // Skyreach itself sends nothing for it.
            Assert.Empty(other.Messages);

            // What a model that follows the note does.
            var sent = await SendArtwork(host);
            Assert.False(sent.Error, sent.Text);
            await Complete(vm, chat);
            Assert.Equal([("pet-chat", "Fix the whale's mouth. Only change the picture. Do not commit.")], other.Messages);

            // The reply that got the note is completed, so it is over.
            Say(vm, "Thanks");
            Assert.DoesNotContain("The user asked", NoteOf(chat));
            await Complete(vm, chat);
            Assert.Single(other.Messages);
        });
    }

    [Fact]
    public Task OnlyAChatNamedInTheUsersOwnMessageGetsATaskWithoutACountdown()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            Task<ToolResult> SendNamed(string words) => host.Agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                chat = "pet-chat", message = "Fix the whale", when = "now", summary = "Fix the whale",
                assessment = new { risk = "safe", intent = "clear", requirements = "complete", very_clear = true, target_words = words }
            }), true, default);
            var title = (await other.ChatsAsync(default)).Single(c => c.Id == "pet-chat").Title;

            Say(vm, "Fix the whale");
            var guessed = await SendNamed(title);
            Assert.False(guessed.Error, guessed.Text);
            Assert.Contains("30-second countdown", guessed.Text);
            Assert.Empty(other.Messages);
            // The reply cannot send its own draft. What the user says next can confirm it.
            var id = host.Agents.Snapshot().Single().Id;
            Task<ToolResult> SendDraft() => host.Agents.CallAsync(AgentTools.Steer, JsonSerializer.SerializeToElement(new { id, dispatch = "immediate" }), true, default);
            Assert.True((await SendDraft()).Error);
            await Complete(vm, chat);
            Say(vm, "Yes, send it");
            Assert.False((await SendDraft()).Error);
            // The relay records the message before the task ends. Until then the
            // identical second request is a duplicate and returns the first id.
            await Until(() => host.Agents.Snapshot().Single().Ended != null);
            Assert.Single(other.Messages);
            await Complete(vm, chat);

            Say(vm, $"In {title}, fix the whale");
            var named = await SendNamed(title);
            Assert.False(named.Error, named.Text);
            await Until(() => other.Messages.Count == 2);
            await Complete(vm, chat);
        }, TaskConfirmation.Smart);
    }

    [Fact]
    public Task RepeatedInterruptionsKeepEveryRequestUntilAReplyIsCompleted()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            Say(vm, Artwork);
            await Interrupt(vm, chat, Question);
            await Interrupt(vm, chat, "And what is the time?");
            var note = NoteOf(chat);
            Assert.True(note.IndexOf(Artwork, StringComparison.Ordinal) is > 0 and var first && first < note.IndexOf(Question, StringComparison.Ordinal));
            Assert.Equal((1, 1, 2), (Count(note, Artwork), Count(note, Question), Count(note, "no such call was made")));

            // The third reply sent it, and was cut off after that.
            Assert.False((await SendArtwork(host)).Error);
            await Interrupt(vm, chat, "Louder, please.");
            note = NoteOf(chat);
            Assert.Equal((1, 1), (Count(note, "- send_task: task"), Count(note, "chat pet-chat")));
            Assert.Contains("active. It arrived.", note);
            Assert.Contains("Never repeat what is listed above as delivered", note);

            // A message that never reached the agent settles nothing either.
            chat.Refuse();
            await Until(() => !vm.IsReplyPending);
            vm.ComposerText = "";
            Say(vm, "Again");
            Assert.Contains(Artwork, NoteOf(chat));
            await Complete(vm, chat);
            Say(vm, "Bye");
            Assert.DoesNotContain(Artwork, NoteOf(chat));
            Assert.Single(other.Messages);
        });
    }

    [Fact]
    public Task AStoppedRequestIsToldAsCancelled()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (_, vm, other) =>
        {
            Say(vm, Artwork);
            await StopReply(vm, chat);
            Assert.Single(chat.Sent);
            Say(vm, Question);
            var note = NoteOf(chat);
            Assert.Contains("the user stopped it. Treat the request as cancelled.", note);
            Assert.DoesNotContain("That alone does not cancel it", note);
            Assert.Contains("stays that way, unless the new message asks for it again", note);
            await Complete(vm, chat);
            Say(vm, "Thanks");
            Assert.DoesNotContain(Artwork, NoteOf(chat));
            Assert.Empty(other.Messages);
        });
    }

    [Fact]
    public Task StoppingTheReplyThatWasToFinishARequestCancelsThatToo()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (_, vm, other) =>
        {
            Say(vm, Artwork);
            await Interrupt(vm, chat, Question);
            // Stop also wins over a message that is about to replace the reply.
            chat.Accept();
            Say(vm, "Something else");
            vm.Stop();
            chat.Stop();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal((2, "Something else"), (chat.Sent.Count, vm.ComposerText));
            vm.SendCommand.Execute(null);
            var note = NoteOf(chat);
            Assert.Equal((1, 1), (Count(note, "Later the user also stopped a reply that was to finish this."), Count(note, "the user stopped it. Treat the request as cancelled.")));
            Assert.Empty(other.Messages);
        });
    }

    [Fact]
    public Task ACorrectionComesWithTheRequestThatItChanges()
    {
        var chat = new SkilledChat();
        return RunInterrupted(chat, async (_, vm, other) =>
        {
            Say(vm, Artwork);
            chat.Accept();
            // Spoken words join the reply instead of ending it.
            await vm.SendKeepingDraftAsync("Also make the eyes bigger.", freeMic: true);
            Assert.Single(chat.Steered);
            Assert.Null(chat.Steered[0].Handover);
            await Interrupt(vm, chat, "No, leave the mouth. Only the eyes.");
            var note = NoteOf(chat);
            Assert.Contains($"The user asked: \"{Artwork}\"\nThe user added: \"Also make the eyes bigger.\"\n", note);
            Assert.Contains("The latest words of the user count. Follow corrections.", note);
            Assert.Equal("No, leave the mouth. Only the eyes.", chat.Sent[^1].Text);
            Assert.Empty(other.Messages);
        });
    }

    [Fact]
    public Task ADraftStillNeedsItsConfirmationAfterAnInterruption()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            Say(vm, Artwork);
            Assert.False((await SendArtwork(host)).Error);
            await Interrupt(vm, chat, Question);
            Assert.Contains("a draft that waits for the user's confirmation. Nothing was sent.", NoteOf(chat));
            Assert.Contains("A draft still needs the user's confirmation.", NoteOf(chat));
            // The same request again makes no second card and sends nothing.
            Assert.Contains("already exists", (await SendArtwork(host)).Text);
            await Complete(vm, chat);
            Assert.Equal((0, AgentTaskStage.Draft), (other.Messages.Count, Assert.Single(host.Agents.Snapshot()).Stage));
        }, TaskConfirmation.Always);
    }

    [Fact]
    public Task AReportInBetweenNeitherGetsNorSettlesTheRequest()
    {
        var chat = new SkilledChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            Say(vm, Artwork);
            // Nobody stopped it here, so the reason is not known.
            chat.Accept();
            chat.Stop();
            await Until(() => !vm.IsReplyPending);

            var report = new AgentReport("t1", "A task ended.");
            vm.Deliver(report);
            Assert.True(chat.Sent[^1].Report);
            Assert.DoesNotContain(Artwork, NoteOf(chat));
            Assert.True((await SendArtwork(host, maySend: false)).Error);
            await Complete(vm, chat);
            Assert.Empty(other.Messages);

            // What the user says during a report joins it and brings the note.
            vm.Deliver(report);
            chat.Accept();
            await vm.SendKeepingDraftAsync(Question, freeMic: true);
            Assert.Contains(Artwork, chat.Steered[^1].Handover);
            Assert.Contains("unknown. Skyreach cannot tell whether the user cancelled it.", chat.Steered[^1].Handover);
            // That reply is cut off too, so nothing is settled.
            await Interrupt(vm, chat, "Wait.");
            Assert.Equal((1, 1), (Count(NoteOf(chat), Artwork), Count(NoteOf(chat), Question)));
            Assert.DoesNotContain("A task ended.", NoteOf(chat));
            await Complete(vm, chat);
            Say(vm, "Thanks");
            Assert.DoesNotContain(Artwork, NoteOf(chat));
        });
    }

    [Fact]
    public Task AnUncertainDeliveryIsToldAndNotSentAgainWithoutALook()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            other.Confirms = false;
            Say(vm, Artwork);
            Assert.True((await SendArtwork(host)).Error);
            await Interrupt(vm, chat, Question);
            var note = NoteOf(chat);
            Assert.Contains("unconfirmed. It may or may not have arrived.", note);
            Assert.DoesNotContain("no such call was made", note);
            Assert.Contains("Send it again only if that shows that it never arrived.", note);

            // Skyreach looks too. While nobody can tell, and when it did arrive, it sends nothing.
            other.Confirms = true;
            Assert.True((await SendArtwork(host)).Error);
            other.Arrived = true;
            Assert.True((await SendArtwork(host)).Error);
            Assert.Single(other.Messages);
            // The state is the one of now, also for the same reply.
            await Interrupt(vm, chat, "And?");
            Assert.Contains("active. It arrived.", NoteOf(chat));
        });
    }

    [Fact]
    public Task AMessageThatNeverArrivedCanBeSentOnceMore()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (host, vm, other) =>
        {
            other.Confirms = false;
            Say(vm, Artwork);
            Assert.True((await SendArtwork(host)).Error);
            await Interrupt(vm, chat, Question);
            (other.Confirms, other.Arrived) = (true, false);
            var again = await SendArtwork(host);
            Assert.False(again.Error, again.Text);
            Assert.Equal(["pet-chat", "pet-chat"], other.Messages.Select(m => m.Chat));
        });
    }

    [Fact]
    public Task AnInterruptedRequestStaysInItsConversation()
    {
        var chat = new LongChat();
        return RunInterrupted(chat, async (_, vm, _) =>
        {
            Say(vm, Artwork);
            await StopReply(vm, chat);
            chat.Show(new ChatSession("b", "plain", Talk));
            await Until(() => vm.Session?.Id == "b");
            chat.Name("chat-b");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Say(vm, Question);
            Assert.Equal("", NoteOf(chat));
            await Complete(vm, chat);

            chat.Show(new ChatSession("c", "plain", Talk));
            await Until(() => vm.Session?.Id == "c");
            chat.Name("chat-a");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Say(vm, "Back again");
            Assert.Contains(Artwork, NoteOf(chat));
        });
    }

    [Fact]
    public Task AnErrorKeepsTheRequestAndAFinishedReplyDoesNot()
    {
        var chat = new PlainChat();
        return RunInterrupted(chat, async (_, vm, _) =>
        {
            Say(vm, Artwork);
            chat.Accept();
            chat.Break("Something broke");
            await Until(() => !vm.IsReplyPending);
            Say(vm, Question);
            Assert.Contains("an error ended it. The user did not cancel it.", NoteOf(chat));
            // It was completed just before the next message could stop it.
            chat.Accept();
            Say(vm, "Next");
            chat.End();
            await Until(() => chat.Sent[^1].Text == "Next");
            Assert.Equal("", NoteOf(chat));
        });
    }

    [Fact]
    public Task IgnoredSpeechDoesNotUseUpTheNote()
    {
        var chat = new SkilledChat();
        return RunInterrupted(chat, async (_, vm, _) =>
        {
            Say(vm, Artwork);
            await StopReply(vm, chat);
            await vm.SendKeepingDraftAsync("Is dinner ready?", freeMic: true);
            Assert.Contains(Artwork, NoteOf(chat));
            chat.Accept();
            chat.Ignore();
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Say(vm, Question);
            Assert.Contains(Artwork, NoteOf(chat));
            Assert.DoesNotContain("dinner", NoteOf(chat));
        });
    }
}
