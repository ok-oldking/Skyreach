using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>What the user just sent comes into view in the full conversation, also when its transcript is late.</summary>
public partial class CompanionOverlayTests
{
    private sealed class HearingChat : TalkingChat, IAudioChat
    {
        public event Action<string, string>? VoicePromptUpdated;
        public void Heard(string session, string text) => VoicePromptUpdated?.Invoke(session, text);
    }

    private static readonly string LongTranscript = string.Concat(Enumerable.Repeat("这是一段会换行的语音转写。", 20));

    private Task InLongChat(Func<OverlayViewModel, OverlayWindow, ScrollViewer, List<TaskCompletionSource<string?>>, Task> test, HearingChat? chat = null) =>
        InConversation(chat ?? new HearingChat(), async (_, vm, window, _) =>
        {
            var captions = new List<TaskCompletionSource<string?>>();
            vm.Transcriber = (_, _) =>
            {
                captions.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return captions[^1].Task;
            };
            for (var i = 0; i < 30; i++) vm.History.Add(new ChatMessage(i % 2 == 0 ? "user" : "assistant", $"Message {i}"));
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer"); // Shows the conversation.
            await Drawn();
            var scroller = window.FindControl<ScrollViewer>("ReplyScroller")!;
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 200);
            await ScrollBack(scroller);
            await test(vm, window, scroller, captions);
        });

    private static async Task ScrollBack(ScrollViewer scroller)
    {
        scroller.Offset = new Vector(0, 20);
        await Drawn();
        Assert.Equal(20, scroller.Offset.Y);
    }

    private static void SeesTheMessage(OverlayWindow window, ScrollViewer scroller, string text)
    {
        Assert.Equal(scroller.Extent.Height - scroller.Viewport.Height, scroller.Offset.Y, 1.0);
        var bubble = window.FindControl<ChatTranscript>("Transcript")!.GetVisualDescendants().OfType<SentMessage>().Last(m => m.IsEffectivelyVisible);
        Assert.Equal(text, bubble.Text);
        Assert.InRange(bubble.TranslatePoint(default, scroller)!.Value.Y, -1, scroller.Viewport.Height);
        Assert.InRange(bubble.TranslatePoint(new Point(0, bubble.Bounds.Height), scroller)!.Value.Y, 1, scroller.Viewport.Height + 1);
    }

    [Fact]
    public Task ASpokenMessageAndItsLateTranscriptComeIntoView() => InLongChat(async (vm, window, scroller, captions) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2]);
        await Drawn();
        SeesTheMessage(window, scroller, vm.Prompt);
        var extent = scroller.Extent.Height;

        await Task.Delay(200);
        captions[0].SetResult(LongTranscript);
        await Until(() => vm.DisplayPrompt == LongTranscript);
        await Drawn();
        Assert.True(scroller.Extent.Height > extent + 40); // Several lines more.
        SeesTheMessage(window, scroller, LongTranscript);

        // Nothing pulls the user back afterwards.
        await ScrollBack(scroller);
        await Task.Delay(200);
        await Drawn();
        Assert.Equal(20, scroller.Offset.Y);
    });

    [Fact]
    public Task WhatTheAgentHeardComesIntoView()
    {
        var chat = new HearingChat();
        return InLongChat(async (vm, window, scroller, _) =>
        {
            await vm.SendKeepingDraftAsync("", [1, 2]);
            await Drawn();
            chat.Heard(vm.Session!.Id, LongTranscript);
            await Until(() => vm.Prompt == LongTranscript);
            await Drawn();
            SeesTheMessage(window, scroller, LongTranscript);
            await ScrollBack(scroller);
            chat.Heard(vm.Session!.Id, LongTranscript + LongTranscript);
            await Until(() => vm.Prompt.Length > LongTranscript.Length);
            await Drawn();
            Assert.Equal(20, scroller.Offset.Y);
        }, chat);
    }

    [Fact]
    public Task RecognizedSpeechComesIntoView() => InLongChat(async (vm, window, scroller, _) =>
    {
        await vm.SendKeepingDraftAsync(LongTranscript);
        await Drawn();
        SeesTheMessage(window, scroller, LongTranscript);
    });

    [Fact]
    public Task ALateTranscriptLeavesSomeoneWhoScrolledBackAlone() => InLongChat(async (vm, _, scroller, captions) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2]);
        await Drawn();
        await ScrollBack(scroller);
        captions[0].SetResult(LongTranscript);
        await Until(() => vm.DisplayPrompt == LongTranscript);
        await Drawn();
        Assert.Equal(20, scroller.Offset.Y);
    });

    [Fact]
    public Task TheTranscriptOfAnEarlierMessageKeepsTheNewestInView() => InLongChat(async (vm, window, scroller, captions) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2]);
        vm.IsReplyPending = false;
        await vm.SendKeepingDraftAsync("", [3, 4]);
        await Drawn();
        captions[0].SetResult(LongTranscript);
        await Until(() => vm.History[^1].Text == LongTranscript);
        await Drawn();
        SeesTheMessage(window, scroller, vm.Prompt);
    });

    [Fact]
    public Task ATypedMessageComesIntoView() => InLongChat(async (vm, window, scroller, _) =>
    {
        vm.ComposerText = "Typed";
        await vm.SendCommand.ExecuteAsync(null);
        await Drawn();
        SeesTheMessage(window, scroller, "Typed");
    });

    [Theory]
    [InlineData("typed")]
    [InlineData("voice")]
    public Task APhoneMessageComesIntoView(string input) => InLongChat(async (vm, window, scroller, _) =>
    {
        Assert.Null(vm.SendFromPhone(new("phone", null, input), "From the phone"));
        await Drawn();
        SeesTheMessage(window, scroller, "From the phone");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FreeMicJoiningARunningReplyComesIntoView(bool phone)
    {
        var chat = new HearingChat();
        return InLongChat(async (vm, window, scroller, _) =>
        {
            await vm.SendKeepingDraftAsync("Start");
            chat.Accept();
            chat.Speak("Working");
            await Until(() => vm.InterimReplies.Count > 0);
            await Drawn();
            await ScrollBack(scroller);
            if (phone) Assert.Null(vm.SendFromPhone(new("phone", null, "voice"), "Also this", freeMic: true));
            else await vm.SendKeepingDraftAsync("Also this", freeMic: true);
            await Drawn();
            Assert.True(vm.IsReplyPending);
            Assert.Contains("Working", Shown(window));
            SeesTheMessage(window, scroller, "Also this");
        }, chat);
    }

    [Fact]
    public Task AMessageSentWhileCollapsedIsVisibleOnExpansion() => InLongChat(async (vm, window, scroller, _) =>
    {
        vm.IsExpanded = false;
        await Drawn();
        Assert.Null(vm.SendFromPhone(new("phone", null, "typed"), "While collapsed"));
        await Drawn();
        window.ShowFull();
        await Drawn();
        SeesTheMessage(window, scroller, "While collapsed");
    });

    [Fact]
    public Task LateGrowthFollowsTheEndUntilTheUserScrollsAway() => InLongChat(async (vm, window, scroller, _) =>
    {
        await vm.SendKeepingDraftAsync("Start");
        await Drawn();
        var extent = scroller.Extent.Height;
        vm.LocalCaption = LongTranscript;
        await Drawn();
        Assert.True(scroller.Extent.Height > extent + 40);
        SeesTheMessage(window, scroller, LongTranscript);
        await ScrollBack(scroller);
        vm.InterimReplies.Add(new("assistant", "Working"));
        await Drawn();
        Assert.Equal(20, scroller.Offset.Y);
    });

    [Fact]
    public Task StreamingLeavesTheReaderAndTheirSelectionAlone() => InLongChat(async (vm, window, scroller, _) =>
    {
        await vm.SendKeepingDraftAsync("Start");
        await Drawn();
        await ScrollBack(scroller);
        vm.ReplyText = "Answer";
        await Drawn();
        Assert.Equal(20, scroller.Offset.Y);
        scroller.ScrollToEnd();
        await Drawn();
        var transcript = window.FindControl<ChatTranscript>("Transcript")!;
        transcript.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = KeyModifiers.Control });
        Assert.True(transcript.IsSelecting);
        var offset = scroller.Offset.Y;
        vm.ReplyText += LongTranscript;
        await Drawn();
        Assert.True(transcript.IsSelecting);
        Assert.Equal(offset, scroller.Offset.Y);
    });
}
