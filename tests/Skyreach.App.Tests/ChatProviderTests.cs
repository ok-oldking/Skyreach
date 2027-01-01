using System.Text.Json;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Skyreach.App.Tests;

/// <summary>The overlay with providers other than Codex. They exist only here.</summary>
public partial class CompanionOverlayTests
{
#pragma warning disable CS0067 // Events that a fake never raises.
    /// <summary>What every provider has, and nothing more.</summary>
    private class PlainChat : ILocalChatBackend
    {
        public readonly List<ChatRequest> Sent = [];
        public int Stops;
        public string ProviderId => "plain";
        public ChatProject SkyreachProject() => new(AppContext.BaseDirectory, "Skyreach", "Plain");
        public bool IsConnecting { get; set; } = true;
        public bool OwnsRunningTask { get; set; }
        public string? OpeningPrompt { get; set; }
        public string RestoreChat { get; set; } = "";
        public string DisplayName(string providerId) => "Plain";
        public void Start() { }
        public void RequestReconnect() { }
        public virtual void OpenChat(string providerId) => ChatOpened?.Invoke("new-chat");
        public void RequestSend(ChatRequest request) => Sent.Add(request);
        public void RequestStopReply() => Stops++;
        public void RequestRecentChats(string sessionId) { }
        public void OpenRecentChat(string sessionId, RecentChat chat) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        /// <summary>Like a real provider, this closes the chat before it opens another one.</summary>
        public void Show(ChatSession session)
        {
            SessionChanged?.Invoke(null);
            SessionChanged?.Invoke(session);
        }
        public void Answer(string text) => ResponseChanged?.Invoke("", text);
        public void ReadText(string text) => LocalVoiceUpdated?.Invoke(text, true);
        public void Stop() => ResponseFinished?.Invoke(false, "Stopped");
        public void End() => ResponseFinished?.Invoke(true, "");
        public void Refuse() => SendFinished?.Invoke(false, Sent[^1].Text, "Busy");
        public void Refuse(string error) => SendFinished?.Invoke(false, Sent[^1].Text, error);
        public void Accept() => SendFinished?.Invoke(true, Sent[^1].Text, "");
        public void Break(string error) => ResponseFinished?.Invoke(false, error);
        public void Name(string id) => ChatOpened?.Invoke(id);
        public void Connect(bool connected, string status)
        {
            ConnectionChanged?.Invoke(connected);
            StatusChanged?.Invoke(status);
        }
        public void FailToOpen(string error) => OpeningFailed?.Invoke(error);
        public void Finish()
        {
            SendFinished?.Invoke(true, Sent.LastOrDefault()?.Text ?? "", "");
            ResponseChanged?.Invoke("", "Done.");
            ResponseFinished?.Invoke(true, "");
        }

        public event Action<string>? ChatOpened;
        public event Action<string, bool>? LocalVoiceUpdated;
        public event Action<string, string>? ConversationTitleChanged;
        public event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
        public event Action<string>? StatusChanged;
        public event Action<bool>? ConnectionChanged;
        public event Action<ChatSession?>? SessionChanged;
        public event Action<string>? OpeningFailed;
        public event Action<bool, string, string>? SendFinished;
        public event Action<string, string>? ResponseChanged;
        public event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
        public event Action<bool, string>? ResponseFinished;
    }

    private sealed class PickingChat : PlainChat, IModelPicker
    {
        public int Requests;
        public void RequestModelOptions(string sessionId) => Requests++;
        public void RequestSelectModel(string sessionId, string modelId, string thinkingId) { }
        public void Show(ModelPickerState state) => ModelStateChanged?.Invoke("s", state);
        public event Action<string, ModelPickerState>? ModelStateChanged;
        public event Action<bool, string>? ModelSelected;
    }

    private sealed class SkilledChat : PlainChat, IVoiceCorrections, ISteeringChat, IRecoveringChat, IAudioChat, ITranscriptChat, IToolChat, IProactiveChat
    {
        public Func<byte[], CancellationToken, Task<string?>>? Transcribe { get; set; }
        public readonly List<ChatRequest> Steered = [];
        public TaskCompletionSource<bool>? JoinReceipt;
        public readonly SilentObserver Observer = new();
        public string? ObservedFolder;
        public bool Forgotten;
        public Task<bool> SteerAsync(ChatRequest request)
        {
            Steered.Add(request);
            return JoinReceipt?.Task ?? Task.FromResult(true);
        }
        public void ForgetInterrupted() => Forgotten = true;
        public IWindowObserver CreateObserver(string folder)
        {
            ObservedFolder = folder;
            return Observer;
        }
        public IDesktopControl? Desktop { get; set; }
        public IAgentTools? Agents { get; set; }
        public ISnapshotTools? Snapshots { get; set; }
        public IHistoryTools? History { get; set; }
        public IAppTools? App { get; set; }
        public Func<string>? ProactiveState { get; set; }
        public Func<string, string?>? WatchProblem { get; set; }
        public void Recover(string session, RecoveredReply state, ChatMessage? question = null) => ReplyRecovered?.Invoke(session, state, question);
        public void Ignore() => UtteranceIgnored?.Invoke();
        public void Operate(string title) => Operating?.Invoke(title);
        public void Request(string tool, string text) => ProactiveRequested?.Invoke(tool, text);
        public event Action<string, string>? VoiceCorrected;
        public void Correct(string id, string text) => VoiceCorrected?.Invoke(id, text);
        public void Hear(string session, string text) => VoicePromptUpdated?.Invoke(session, text);

        public event Action<ChatRequest>? AnswerRestarted;
        public void Restart() => AnswerRestarted?.Invoke(Steered[^1]);
        public event Action<string, RecoveredReply, ChatMessage?>? ReplyRecovered;
        public event Action<string, string>? VoicePromptUpdated;
        public event Action<string>? Operating;
        public event Action<string>? Progress;
        public event Action<string>? Notice;
        public event Action? UtteranceIgnored;
        public event Action<string, string>? ProactiveRequested;
    }
#pragma warning restore CS0067

    private sealed class SilentObserver : IWindowObserver
    {
        public volatile bool Disposed;
        public string LastReason => "";
        public readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> Pictures = [];
        public Task<string?> CheckAsync(Observation observation, CancellationToken token)
        {
            Pictures.Enqueue(observation.Frame.Png);
            return Task.FromResult<string?>(null);
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlainWorkspace : IChatWorkspace
    {
        public int Synced;
        public string Folder => "plain-folder";
        public string PointerFile => "PLAIN.md";
        public void WritePointer() => Synced++;
    }

    private static ChatProvider Fake(PlainChat chat, PlainWorkspace? workspace = null, Dictionary<string, string>? saved = null) => new(chat.ProviderId)
    {
        Name = "Plain", App = "codex", CreateChat = _ => chat, CreateWorkspace = _ => workspace ?? new PlainWorkspace(),
        SavedChat = _ => saved?.GetValueOrDefault("chat") ?? "", SaveChat = (_, id) => (saved ?? [])["chat"] = id
    };

    [Fact]
    public Task AProviderWithOnlyTheBasicsAnswersAndShowsNothingItCannotDo()
    {
        var chat = new PlainChat();
        var workspace = new PlainWorkspace();
        var saved = new Dictionary<string, string>();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            host.Settings.PlayingBackend = "codex";
            Assert.True(workspace.Synced > 0);
            Assert.False(vm.CanWatch || vm.HasAutoScreenshots || vm.HasModelPicker || vm.IsCodex);
            Assert.False(host.UsesDirectAudio);
            Assert.NotNull(host.FreeMicOptions().Model);

            // Each provider keeps its own chat. Codex's saved one stays.
            host.Settings.CodexChat = "codex-chat";
            vm.NewChatCommand.Execute(null);
            Assert.Equal("new-chat", saved["chat"]);
            Assert.Equal("codex-chat", host.Settings.CodexChat);

            // These need the agent's help, so they do nothing.
            vm.StartProactive("");
            Assert.False(vm.Watching || vm.IsReplyPending);

            vm.ComposerText = "First";
            vm.SendCommand.Execute(null);
            Assert.Equal("First", Assert.Single(chat.Sent).Text);
            // The message waits for the reply and is not lost.
            await vm.SendKeepingDraftAsync("Second", freeMic: true);
            Assert.Equal("Plain gets your message after this reply.", vm.ChatNotice);
            Assert.Equal("Second", Assert.Single(vm.WaitingMessages).Text);
            var submitted = vm.WaitingMessages.Single().Stamp!.Sent;
            Assert.Equal(0, chat.Stops);
            chat.Finish();
            await Until(() => chat.Sent.Count == 2);
            Assert.Equal("Second", chat.Sent[1].Text);
            Assert.Equal(submitted, chat.Sent[1].Stamp!.Sent);
            Assert.Equal(chat.Sent[0].Stamp!.Sent, chat.Sent[1].Stamp!.Previous);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.False(vm.AwaitingVoice || vm.IsReading);
            // Codex Read Aloud cannot read this agent, and this PC has no voice to stand in.
            Assert.Equal(("none", "codex"), (host.PlayingBackend, host.Settings.PlayingBackend));
        }, services => services with { SystemVoices = [] }, Fake(chat, workspace, saved));
    }

    [Fact]
    public Task SpeechAndAddedMessagesAreKeptForTheReviewButReportsAndIgnoredSpeechAreNot()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            string[] Kept()
            {
                var file = Path.Combine(Path.GetDirectoryName(host.Guide.Path)!, "guide-messages.json");
                return File.Exists(file) ? System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement.EnumerateArray().Select(m => m.GetProperty("Text").GetString()!).ToArray() : [];
            }
            await vm.SendKeepingDraftAsync("", audio: [1], freeMic: true);
            chat.Hear("s", "From now on, be brief");
            await Until(() => vm.Prompt == "From now on, be brief");
            await vm.SendKeepingDraftAsync("And use metric", freeMic: true);
            await Until(() => vm.Prompt == "And use metric");
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(["From now on, be brief", "And use metric"], Kept());
            // Nobody wrote this recording down.
            await vm.SendKeepingDraftAsync("", audio: [1], freeMic: true);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            await vm.SendKeepingDraftAsync("The TV talks", freeMic: true);
            chat.Ignore();
            await Until(() => vm.StatusIsError || !vm.IsReplyPending || true);
            Dispatcher.UIThread.RunJobs();
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(2, Kept().Length);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task TheOverlayLeavesOutTheButtonsOfMissingFeatures() => Run(async (host, vm, _) =>
    {
        host.Store.Update(s => s.FreeMic = false);
        var window = new Skyreach.App.Views.OverlayWindow(host, vm) { KeepPosition = true };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
            Assert.Null(window.FindControl<Button>("MoreButton"));
            Assert.Null(window.FindControl<TextBox>("NotesInput"));
            var autoHide = window.FindControl<ToggleButton>("AutoHideButton")!;
            var lockButton = window.FindControl<ToggleButton>("LockButton")!;
            Assert.Equal(host.Settings.AutoHide, autoHide.IsChecked);
            lockButton.IsChecked = !vm.IsLocked;
            Assert.Equal(lockButton.IsChecked, vm.IsLocked);
            Assert.False(window.FindControl<ToggleButton>("AutoScreenshotsSwitch")!.IsVisible);
            Assert.True(window.FindControl<Button>("Mic")!.IsVisible);
        }
        finally { window.Close(); }
    }, provider: Fake(new PlainChat()));

    [Fact]
    public Task ATaskReportIsNeverShownAsAMessageFromTheUser()
    {
        const string heading = "任务已完成：Fix it";
        var report = new ChatMessage(ChatMessage.ReportRole, heading);
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            vm.IsExpanded = true;
            var window = new Skyreach.App.Views.OverlayWindow(host, vm) { KeepPosition = true };
            window.Show();
            string[] Shown(string kind)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains(kind) && b.IsEffectivelyVisible)
                    .Select(b => string.Join("|", b.GetVisualDescendants().OfType<SelectableTextBlock>().Select(t => t.Text))).ToArray();
            }
            const string card = heading + "|Skyreach task notification";
            try
            {
                // An opened chat, with its last report still being answered.
                chat.Show(new ChatSession("a", "plain", [report, new("assistant", "It works."), new("user", heading), new("assistant", "Fine."), report]));
                await Until(() => vm.Session?.Id == "a");
                Assert.Equal((heading, "", 4), (vm.Prompt, vm.ReplyText, vm.History.Count));
                Assert.Equal([card, card], Shown("report"));
                Assert.Equal([heading], Shown("message"));
                chat.Recover("a", RecoveredReply.Following);
                await Until(() => vm.IsReplyPending);
                Assert.Equal([card, card], Shown("report"));
                chat.Answer("Half");
                await Until(() => vm.ReplyText == "Half");

                // Speech that was not meant for Skyreach brings the notice back.
                await vm.SendKeepingDraftAsync("Noise", freeMic: true);
                Assert.Equal((true, "Noise"), (vm.ShowPromptBubble, vm.Prompt));
                Assert.Equal([card, card], Shown("report"));
                chat.Ignore();
                await Until(() => vm.Prompt == heading);
                Assert.Equal((true, "Half", 4), (vm.ShowPromptReport, vm.ReplyText, vm.History.Count));
                chat.Finish();
                await Until(() => !vm.IsReplyPending);

                // The user types the same words.
                vm.ComposerText = heading;
                vm.SendCommand.Execute(null);
                await Until(() => vm.History.Count == 6);
                Assert.Equal((ChatMessage.ReportRole, "Done."), (vm.History[4].Role, vm.History[5].Text));
                Assert.True(vm.ShowPromptBubble);
                Assert.Equal([card, card], Shown("report"));
                Assert.Equal([heading, heading], Shown("message"));
                chat.Finish();
                await Until(() => !vm.IsReplyPending);

                // A report that was still waiting when Skyreach closed.
                chat.Show(new ChatSession("b", "plain", [new("user", "Hello"), new("assistant", "Hi.")]));
                await Until(() => vm.Session?.Id == "b");
                Assert.Empty(Shown("report"));
                chat.Recover("b", RecoveredReply.Following, report);
                await Until(() => vm.ShowPromptReport);
                Assert.Equal([card], Shown("report"));
                Assert.Equal(["Hello"], Shown("message"));
                chat.Show(new ChatSession("c", "plain"));
                await Until(() => vm.Session?.Id == "c");
                Assert.False(vm.PromptIsReport);
            }
            finally { window.Close(); }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task SeveralIgnoredMessagesInOneReplyAllLeaveTheScreen()
    {
        var chat = new SkilledChat();
        return Run(async (_, vm, _) =>
        {
            await vm.SendKeepingDraftAsync("One", freeMic: true);
            // A comment that was on the screen before the call.
            chat.Answer("Raid chat.");
            await Until(() => vm.ReplyText.Length > 0);
            foreach (var text in new[] { "Two", "Three" }) await vm.SendKeepingDraftAsync(text, freeMic: true);
            Assert.Equal("Three", vm.Prompt);
            for (var i = 0; i < 3; i++) chat.Ignore();
            await Until(() => vm.Prompt.Length == 0);
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(("", "", 0), (vm.Prompt, vm.ReplyText, vm.History.Count));
            Assert.False(vm.HasConversation);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AStoppedReplyCanBeContinuedOnce()
    {
        var chat = new PlainChat();
        return Run(async (_, vm, _) =>
        {
            vm.ComposerText = "Explain it";
            vm.SendCommand.Execute(null);
            chat.Answer("The first half");
            await Until(() => vm.ReplyText.Length > 0);
            vm.Stop();
            chat.Stop();
            await Until(() => vm.CanContinue);
            Assert.Equal("You stopped this reply.", vm.ChatNotice);
            Assert.False(vm.IsReplyPending);

            vm.ContinueReplyCommand.Execute(null);
            vm.ContinueReplyCommand.Execute(null);
            Assert.Equal(["Explain it", "Continue from where you stopped."], chat.Sent.Select(r => r.Text));
            Assert.False(vm.CanContinue);

            // Without any answer there is nothing to continue.
            vm.Stop();
            chat.Stop();
            await Until(() => !vm.IsReplyPending);
            Assert.False(vm.CanContinue);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task OneLineTellsWhatTheReplyDoes() => Run((_, vm, _) =>
    {
        Assert.Equal("", vm.Activity);
        vm.IsReplyPending = true;
        vm.ReplyActivity = "Waiting for the reply…";
        Assert.Equal("Waiting for the reply…", vm.Activity);
        vm.IsReading = true;
        Assert.Equal("Reading aloud. The rest is still being written…", vm.Activity);
        // The message box shows the recording.
        vm.Dictation = DictationPhase.Listening;
        Assert.Equal("", vm.Activity);
        vm.Dictation = DictationPhase.Idle;
        (vm.IsReading, vm.IsReplyPending) = (false, false);
        return Task.CompletedTask;
    }, provider: Fake(new PlainChat()));

    [Fact]
    public Task TheModelNameLoadsByItselfAndAnEmptyListIsNotAskedForAgain()
    {
        var chat = new PickingChat();
        return Run(async (_, vm, _) =>
        {
            chat.Show(new([], ""));
            await Until(() => chat.Requests == 1);
            chat.Show(new([], ""));
            await Task.Delay(100);
            Assert.Equal(1, chat.Requests);
            chat.Show(new([new("m", "Model M")], "m"));
            await Until(() => vm.ModelLabel == "Model M");
            Assert.Equal(1, chat.Requests);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AnyProviderGetsTheFeaturesItImplements()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            Assert.True(vm.CanWatch && vm.HasAutoScreenshots && host.UsesDirectAudio);
            Assert.False(vm.IsCodex);
            Assert.Same(vm.Snapshots, chat.Snapshots);
            Assert.Same(vm.Control, chat.App);

            // The permissions follow the settings, and taking one away applies at once.
            host.Store.Update(s => (s.PcControl, s.AgentTasks) = (true, true));
            host.RefreshChatSettings();
            Assert.Same(host.Platform.Control, chat.Desktop);
            Assert.Same(host.Agents, chat.Agents);
            host.Store.Update(s => (s.PcControl, s.AgentTasks) = (false, false));
            host.RefreshChatSettings();
            Assert.Null(chat.Desktop);
            Assert.Null(chat.Agents);

            await vm.SendKeepingDraftAsync("", audio: [1, 2]);
            var spoken = Assert.Single(chat.Sent);
            Assert.Equal([1, 2], spoken.OggOpus!);
            Assert.Null(spoken.Transcript);
            // Not a recording, so there are no words either. That must not throw.
            Assert.Null(await chat.Transcribe!([1, 2], CancellationToken.None));
            chat.Hear("s", "What I said");
            await Until(() => vm.Prompt == "What I said");
            chat.Operate("Notepad");
            await Until(() => vm.ReplyActivity == "Controlling Notepad…");
            await vm.SendKeepingDraftAsync("More", freeMic: true, transcript: "Understood here");
            Assert.Equal("Understood here", Assert.Single(chat.Steered).Transcript);
            Assert.Equal("More", Assert.Single(chat.Steered).Text);
            Assert.Empty(vm.WaitingMessages);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);

            chat.Recover("s", RecoveredReply.Interrupted);
            await Until(() => vm.CanContinue);
            Assert.Contains("Continue asks Plain to check", vm.ChatNotice);
            vm.DismissNoticeCommand.Execute(null);
            Assert.True(chat.Forgotten);

            chat.Request("start_proactive", "Warn me");
            await Until(() => vm.Watching);
            Assert.Equal("Warn me", JsonDocument.Parse(chat.ProactiveState!()).RootElement.GetProperty("focus").GetString());
            Assert.Equal("plain-folder", chat.ObservedFolder);
            vm.StopWatching();
            await Until(() => chat.Observer.Disposed);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ClosingAndRefreshingRespectTheTaskOfAnyProvider()
    {
        var chat = new PlainChat();
        return Run((host, vm, _) =>
        {
            Assert.False(vm.IsIdle);
            chat.IsConnecting = false;
            Assert.True(vm.IsIdle);
            chat.OwnsRunningTask = true;
            Assert.False(vm.IsIdle);
            Assert.True(host.OwnsRunningTask);
            Assert.False(vm.QuittingStopsTask);
            vm.IsReplyPending = true;
            Assert.True(vm.QuittingStopsTask);
            return Task.CompletedTask;
        }, provider: Fake(chat));
    }
}
