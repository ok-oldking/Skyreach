using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>What the user just said comes into view in the full conversation, also when its transcript is late.</summary>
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
    public Task ATypedMessageDoesNotMoveTheView() => InLongChat(async (vm, _, scroller, _) =>
    {
        vm.ComposerText = "Typed";
        await vm.SendCommand.ExecuteAsync(null);
        await Drawn();
        Assert.Equal("Typed", vm.Prompt);
        Assert.Equal(20, scroller.Offset.Y);
    });
}
