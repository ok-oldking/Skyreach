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
            Assert.True(first.Stamp.Fresh);
            Assert.Equal(literal, vm.Prompt);
            Assert.Equal(literal, vm.ConversationTitle);
            Assert.Equal(first.Stamp.Add(literal), first.AgentMessage);
            await vm.SendKeepingDraftAsync("more");
            var spoken = Assert.Single(chat.Steered);
            Assert.Equal(MessageInput.Voice, spoken.Stamp!.Input);
            Assert.Equal(first.Stamp.Sent, spoken.Stamp.Previous);
            Assert.False(spoken.Stamp.Fresh);
            chat.Accept();
            Dispatcher.UIThread.RunJobs();

            Assert.Null(vm.SendFromPhone(new("phone", null, "voice"), "phone", heard: "played", freeMic: true));
            var mic = chat.Steered[^1];
            Assert.True(mic.FreeMic);
            Assert.Equal("played", mic.Heard);
            Assert.Equal(MessageInput.Mic, mic.Stamp!.Input);
            Assert.Equal(spoken.Stamp.Sent, mic.Stamp.Previous);
            Assert.Null(vm.SendFromPhone(new("phone", null, "voice"), "push"));
            Assert.Equal(MessageInput.Voice, chat.Steered[^1].Stamp!.Input);
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Assert.Null(vm.SendFromPhone(new("phone", "1", "typed"), "words"));
            Assert.Equal(MessageInput.Typed, chat.Sent[^1].Stamp!.Input);
            Assert.Equal(chat.Steered[^1].Stamp!.Sent, chat.Sent[^1].Stamp!.Previous);
            Assert.Equal(instructions, chat.OpeningPrompt);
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
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            vm.SetDictatedText("original", sendOnFinish: false);
            Say(vm, "edited");
            Assert.Equal(MessageInput.Typed, chat.Sent[^1].Stamp!.Input);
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
