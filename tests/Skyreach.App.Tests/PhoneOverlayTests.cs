using Skyreach.Core.Chat;
using Skyreach.Core.Phone;

namespace Skyreach.App.Tests;

/// <summary>A paired phone uses the conversation of this PC, but never its draft or its voice.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task AMessageFromAPhoneLeavesTheDraftOfThisPcAlone()
    {
        var chat = new PlainChat();
        return Run(async (_, vm, _) =>
        {
            chat.Show(new ChatSession("a", "plain", [new("user", "Hello"), new("assistant", "Hi.")]));
            await Until(() => vm.Session?.Id == "a");
            var desk = vm.CreateDesk();
            var lost = new List<(string?, string)>();
            vm.PhoneMessageLost += (origin, code) => lost.Add((origin.ClientId, code));
            vm.ComposerText = "A draft";

            Assert.Null(desk.Send(new("phone", "m1", "typed"), " From the phone "));
            Assert.Equal("From the phone", Assert.Single(chat.Sent).Text);
            Assert.True(vm.IsReplyPending);
            chat.Accept();
            chat.Answer("Yes");
            await Until(() => desk.Look().Messages[^1].Text == "Yes");
            var view = desk.Look();
            Assert.Equal(["Hello", "Hi.", "From the phone", "Yes"], view.Messages.Select(m => m.Text));
            Assert.Equal(("m1", "typed", "streaming"), ((string?)view.Messages[2].Fixed["clientId"], (string?)view.Messages[2].Fixed["input"], view.Messages[3].Status));
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(("complete", "idle", "A draft"), (desk.Look().Messages[^1].Status, (string?)desk.Look().Turn["state"], vm.ComposerText));
            // The phone already has these messages, so their IDs stay.
            Assert.Equal(view.Messages.Select(m => m.Id), desk.Look().Messages.Select(m => m.Id));

            // A message that the agent refuses goes back to the phone, and not into the box here, also when that is empty.
            vm.ComposerText = "";
            Assert.Null(desk.Send(new("phone", "m2", "typed"), "Again"));
            chat.Refuse();
            await Until(() => lost.Count == 1);
            Assert.Equal((("m2", "agent_error"), ""), (lost[0], vm.ComposerText));
            await Until(() => !vm.IsReplyPending);

            Assert.Null(desk.Send(new("phone", "m3", "typed"), "One"));
            chat.Accept();
            Assert.Null(desk.Send(new("phone", "m4", "typed"), "Two"));
            Assert.Equal("busy", desk.Send(new("phone", "m5", "typed"), "Three"));
            chat.Show(new ChatSession("b", "plain"));
            await Until(() => lost.Count == 2);
            Assert.Equal(("m4", ""), (lost[1].Item1, vm.ComposerText));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ThisPcDoesNotReadTheReplyToAPhone()
    {
        var chat = new PlainChat();
        return Run(async (_, vm, _) =>
        {
            chat.Show(new ChatSession("a", "plain"));
            await Until(() => vm.Session?.Id == "a");
            var desk = vm.CreateDesk();
            Assert.Null(desk.Send(new("phone", "m1", "typed"), "Question"));
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.False(vm.AwaitingVoice || vm.IsReading);
        }, provider: Fake(chat));
    }
}
