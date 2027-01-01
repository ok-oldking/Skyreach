using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The overlay while the agent still has something running in the background after its answer.</summary>
public partial class CompanionOverlayTests
{
#pragma warning disable CS0067 // Events that a fake never raises.
    private sealed class BackgroundChat : PlainChat, IBackgroundWorkChat, ISteeringChat
    {
        public bool WorksInBackground { get; private set; }
        public bool Interruptible = true;
        public int Interrupts, Steers;
        public bool TryInterruptReply()
        {
            Interrupts++;
            return Interruptible;
        }
        public Task<bool> SteerAsync(ChatRequest request)
        {
            Steers++;
            return Task.FromResult(false);
        }
        public void Work(bool on)
        {
            OwnsRunningTask = WorksInBackground = on;
            BackgroundChanged?.Invoke();
        }
        public void Cut()
        {
            Work(false);
            BackgroundStopped?.Invoke();
        }
        public void Say(string text) => LateAnswer?.Invoke(new ChatMessage("assistant", text, $"<p>{text}</p>"), text);
        public event Action? BackgroundChanged;
        public event Action? BackgroundStopped;
        public event Action<ChatMessage, string>? LateAnswer;
        public event Action<ChatRequest>? AnswerRestarted;
    }
#pragma warning restore CS0067

    private static async Task BuildAsync(BackgroundChat chat, Skyreach.App.ViewModels.OverlayViewModel vm)
    {
        await vm.SendKeepingDraftAsync("Build it.", freeMic: true);
        chat.Work(true);
        chat.Finish();
        await Until(() => !vm.IsReplyPending && vm.WorksInBackground);
    }

    [Fact]
    public Task MessagesGoOutAtOnceWhileSomethingRunsInTheBackground()
    {
        var chat = new BackgroundChat();
        return Run(async (_, vm, _) =>
        {
            await BuildAsync(chat, vm);
            await vm.SendKeepingDraftAsync("Spoken.", freeMic: true);
            Assert.Equal("Spoken.", chat.Sent[^1].Text);
            Assert.Empty(vm.WaitingMessages);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            vm.ComposerText = "Typed.";
            vm.SendCommand.Execute(null);
            await Until(() => chat.Sent.Count == 3);
            Assert.Equal(["Build it.", "Spoken.", "Typed."], chat.Sent.Select(r => r.Text));
            Assert.Equal((0, 0, 0), (chat.Steers, chat.Stops, chat.Interrupts));

            // A typed message replaces the reply that is written, and nothing else.
            chat.Accept();
            vm.ComposerText = "Instead.";
            vm.SendCommand.Execute(null);
            await Until(() => chat.Interrupts == 1);
            Assert.Equal((0, 3), (chat.Stops, chat.Sent.Count));
            chat.Stop();
            await Until(() => chat.Sent.Count == 4);
            Assert.Equal("Instead.", vm.Prompt);

            // Where the agent cannot interrupt, the message waits instead of ending everything.
            chat.Accept();
            chat.Interruptible = false;
            vm.ComposerText = "Last.";
            vm.SendCommand.Execute(null);
            await Until(() => vm.WaitingMessages.Any());
            chat.Finish();
            await Until(() => chat.Sent.Count == 5);
            Assert.Equal(("Last.", 0), (chat.Sent[^1].Text, chat.Stops));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ALateAnswerIsShownByItselfAndNeverAsTheAnswerToAnotherMessage()
    {
        var chat = new BackgroundChat();
        return Run(async (_, vm, _) =>
        {
            await BuildAsync(chat, vm);
            chat.Say("The build is done.");
            await Until(() => vm.ReplyText == "The build is done.");
            Assert.Equal(("", false, "<p>The build is done.</p>"), (vm.Prompt, vm.ShowPromptBubble, vm.ReplyHtml));
            Assert.Equal(["Build it.", "Done."], vm.History.Select(m => m.Text));

            await vm.SendKeepingDraftAsync("What now?", freeMic: true);
            chat.Say("The upload is done too.");
            await Until(() => vm.History.Count == 4);
            Assert.Equal(("What now?", "", true), (vm.Prompt, vm.ReplyText, vm.IsReplyPending));
            chat.Accept();
            chat.Answer("The tests.");
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal("The tests.", vm.ReplyText);
            Assert.Equal(["Build it.", "Done.", "The build is done.", "The upload is done too."], vm.History.Select(m => m.Text));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task TheOverlayTellsAboutTheBackgroundAndStopEndsIt()
    {
        var chat = new BackgroundChat();
        return Run(async (host, vm, _) =>
        {
            vm.IsExpanded = true;
            var window = new Skyreach.App.Views.OverlayWindow(host, vm) { KeepPosition = true };
            window.Show();
            try
            {
                bool Offers()
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    // In the conversation, and nowhere a second time.
                    Assert.False(window.StopBackgroundButton.IsEffectivelyVisible);
                    return window.StopBackgroundInChat.IsEffectivelyVisible;
                }
                Assert.False(Offers());
                await BuildAsync(chat, vm);
                Assert.True(Offers());
                Assert.StartsWith("Still working in the background", vm.Activity);
                Assert.True(vm.CanNavigate && !vm.IsBusy && vm.QuittingStopsTask && !vm.IsIdle);
                // While a reply is written, its own line is shown.
                await vm.SendKeepingDraftAsync("And?", freeMic: true);
                Assert.False(Offers());
                Assert.DoesNotContain("background", vm.Activity);
                chat.Finish();
                await Until(() => !vm.IsReplyPending);
                vm.StopBackgroundCommand.Execute(null);
                Assert.Equal(1, chat.Stops);
                chat.Cut();
                await Until(() => vm.ChatNotice == "The work in the background was stopped.");
                Assert.False(Offers());
                Assert.Equal("", vm.Activity);
                vm.StopBackgroundCommand.Execute(null);
                Assert.Equal(1, chat.Stops);
            }
            finally { window.Close(); }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AnotherAgentCanTakeOverWhileSomethingRunsInTheBackground()
    {
        var chat = new BackgroundChat();
        return Run(async (host, vm, _) =>
        {
            await BuildAsync(chat, vm);
            await Until(() => vm.IsSettled);
            Assert.True(host.SwitchProvider(Fake(new PlainChat())));
            await Until(() => vm.ChatNotice == "The work in the background was stopped.");
            Assert.False(vm.WorksInBackground);
        }, provider: Fake(chat));
    }
}
