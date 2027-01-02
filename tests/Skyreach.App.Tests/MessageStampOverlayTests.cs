using Avalonia.Threading;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task DesktopAndPhoneMessagesCarryTheirSourceOnlyToTheAgent()
    {
        var chat = new SkilledChat();
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat);
            var instructions = chat.OpeningPrompt;
            Assert.Contains(MessageStamp.Instructions, instructions);
            const string literal = "[14:40 voice] words";
            Say(vm, literal);
            var first = Assert.Single(chat.Sent);
            Assert.Equal(MessageInput.Typed, first.Stamp!.Input);
            Assert.False(vm.PromptIsVoice);
            Assert.True(first.Stamp.Fresh);
            Assert.Equal(literal, vm.Prompt);
            Assert.Equal(literal, vm.ConversationTitle);
            Assert.Equal(first.Stamp.Add(literal), first.AgentMessage);
            await vm.SendKeepingDraftAsync("more");
            var spoken = Assert.Single(chat.Steered);
            Assert.Equal(MessageInput.Voice, spoken.Stamp!.Input);
            Assert.True(vm.PromptIsVoice);
            Assert.Equal(first.Stamp.Sent, spoken.Stamp.Previous);
            Assert.False(spoken.Stamp.Fresh);
            chat.Accept();
            Dispatcher.UIThread.RunJobs();

            Assert.Null(vm.SendFromPhone(new("phone", null, "voice"), "phone", heard: "played", freeMic: true));
            var mic = chat.Steered[^1];
            Assert.True(mic.FreeMic);
            Assert.Equal("played", mic.Heard);
            Assert.Equal(MessageInput.Mic, mic.Stamp!.Input);
            Assert.True(vm.PromptIsVoice);
            Assert.Equal(spoken.Stamp.Sent, mic.Stamp.Previous);
            Assert.Null(vm.SendFromPhone(new("phone", null, "voice"), "push"));
            Assert.Equal(MessageInput.Voice, chat.Steered[^1].Stamp!.Input);
            Assert.True(vm.PromptIsVoice);
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Assert.Null(vm.SendFromPhone(new("phone", "1", "typed"), "words"));
            Assert.Equal(MessageInput.Typed, chat.Sent[^1].Stamp!.Input);
            Assert.False(vm.PromptIsVoice);
            Assert.Equal(chat.Steered[^1].Stamp!.Sent, chat.Sent[^1].Stamp!.Previous);
            Assert.Equal(instructions, chat.OpeningPrompt);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task CorrectionFollowsTheBubbleThroughSteeringIgnoringAndPhoneSync()
    {
        var chat = new SkilledChat();
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat);
            var desk = vm.CreateDesk();
            await vm.SendKeepingDraftAsync("刚才 scary 做的图标");
            var first = Assert.Single(chat.Sent);
            Assert.Equal(first.Text, vm.DisplayPrompt);
            Assert.Null(vm.OriginalPrompt);
            Assert.True(vm.PromptIsVoice);
            chat.Accept();
            Dispatcher.UIThread.RunJobs();
            var shown = desk.Look().Messages.Last();
            var eventId = (string)shown.Fixed["eventId"]!;
            Assert.True((bool)shown.Fixed["isVoice"]!);
            await vm.SendKeepingDraftAsync("噪声", freeMic: true);
            chat.Correct(first.Stamp!.VoiceId!, "刚才 Skyreach 做的图标");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("噪声", vm.DisplayPrompt);
            Assert.True(vm.PromptIsVoice);
            var archived = Assert.Single(vm.History);
            Assert.Equal(("刚才 Skyreach 做的图标", first.Text), (archived.Text, archived.OriginalText));
            Assert.True(archived.IsVoice);
            Assert.Equal(archived.Text, desk.Look().Messages.Single(m => m.Id == shown.Id).Text);
            Assert.Equal(eventId, (string?)desk.Look().Messages.Single(m => m.Id == shown.Id).Fixed["eventId"]);
            chat.Ignore();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((archived.Text, first.Text), (vm.DisplayPrompt, vm.OriginalPrompt));
            Assert.Equal(eventId, (string?)desk.Look().Messages.Last(m => (string?)m.Fixed["role"] == "user").Fixed["eventId"]);
            Assert.True(vm.PromptIsVoice);
            chat.Correct(chat.Steered[0].Stamp!.VoiceId!, "late");
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(archived.Text, vm.DisplayPrompt);
            Assert.True(vm.PromptIsVoice);
            Say(vm, "typed");
            chat.Correct(first.Stamp.VoiceId!, "wrong turn");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("typed", vm.DisplayPrompt);
            Assert.Null(vm.OriginalPrompt);
            Assert.False(vm.PromptIsVoice);
            Assert.Equal(archived, vm.History[0]);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ADelayedJoinReceiptCannotMoveTheNewAnswerOrLoseItsCorrection()
    {
        var chat = new SkilledChat { JoinReceipt = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat);
            Say(vm, "First");
            chat.Accept();
            chat.Answer("Earlier answer");
            Dispatcher.UIThread.RunJobs();
            var joining = vm.SendKeepingDraftAsync("AB store");
            var id = Assert.Single(chat.Steered).Stamp!.VoiceId!;
            chat.Correct(id, "AB store");
            chat.Correct(id, "App Store");
            chat.Restart();
            chat.Answer("New answer");
            chat.End();
            await Until(() => !vm.IsReplyPending);
            chat.JoinReceipt.SetResult(true);
            await joining;
            Assert.Equal(["First", "Earlier answer"], vm.History.Select(m => m.Text));
            Assert.Equal(("App Store", "AB store", "New answer"), (vm.DisplayPrompt, vm.OriginalPrompt, vm.ReplyText));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task UnchangedVoiceHasNoMarkAndOriginalOpensOnlyAfterAnEdit()
    {
        var chat = new SkilledChat();
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat);
            await vm.SendKeepingDraftAsync("AB store", freeMic: true);
            var id = chat.Sent.Single().Stamp!.VoiceId!;
            chat.Correct(id, "AB store");
            Dispatcher.UIThread.RunJobs();
            Assert.Null(vm.OriginalPrompt);
            chat.Correct(id, "App Store");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(("App Store", "AB store"), (vm.DisplayPrompt, vm.OriginalPrompt));
            var bubble = new Skyreach.App.Controls.SentMessage { Text = vm.DisplayPrompt, OriginalText = vm.OriginalPrompt };
            var mark = Assert.Single(bubble.Children.OfType<Avalonia.Controls.Button>());
            var original = Assert.IsType<Avalonia.Controls.Border>(bubble.Children.Last());
            Assert.False(original.IsVisible);
            mark.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Assert.True(original.IsVisible);
            Assert.Equal("AB store", Assert.IsType<Avalonia.Controls.SelectableTextBlock>(original.Child).Text);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task EditedDictationCountsAsTypedAndFailedDeliveryLeavesOnlyTheOriginalDraft()
    {
        var chat = new PlainChat();
        return Run(async (_, vm, _) =>
        {
            await Opened(vm, chat);
            vm.SetDictatedText("original", sendOnFinish: false);
            vm.SendCommand.Execute(null);
            Assert.Equal(MessageInput.Voice, chat.Sent[^1].Stamp!.Input);
            Assert.True(vm.PromptIsVoice);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            vm.SetDictatedText("original", sendOnFinish: false);
            Say(vm, "edited");
            Assert.Equal(MessageInput.Typed, chat.Sent[^1].Stamp!.Input);
            Assert.False(vm.PromptIsVoice);
            chat.Refuse();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal("edited", vm.ComposerText);
            Say(vm, "/compact");
            Assert.Null(chat.Sent[^1].Stamp);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);

            var ledger = new ConversationLedger();
            var line = ledger.Get(ledger.Open(null, "codex", "chat-a", "", true))!;
            Assert.Equal(chat.Sent[0].Stamp!.Sent, line.LastHuman);
            Assert.False(line.Parts.Single().NeedsDate);
            await vm.SendKeepingDraftAsync("spoken", freeMic: true);
            Assert.Equal(MessageInput.Mic, chat.Sent[^1].Stamp!.Input);
            Assert.Equal(line.LastHuman, chat.Sent[^1].Stamp!.Previous);
        }, provider: Fake(chat));
    }
}
