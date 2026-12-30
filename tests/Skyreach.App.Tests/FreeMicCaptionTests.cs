using Skyreach.App.ViewModels;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>Free mic recognizes an utterance before its quiet edges are cut off. The bubble shows those words, not a second try.</summary>
public partial class CompanionOverlayTests
{
    private const string FirstPass = "合入主分支。", SecondPass = "入主分支。";

    private Task Captioning(Func<OverlayViewModel, HearingChat, List<TaskCompletionSource<string?>>, Task> test)
    {
        var chat = new HearingChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var again = new List<TaskCompletionSource<string?>>();
            vm.Transcriber = (_, _) =>
            {
                again.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return again[^1].Task;
            };
            await test(vm, chat, again);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AnAcceptedUtteranceShowsItsOwnWordsWithoutAnotherRecognition()
    {
        var chat = new HearingChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var again = 0;
            vm.Transcriber = (_, _) => { again++; return Task.FromResult<string?>(SecondPass); };
            var microphone = await StartFreeMicAsync(host, vm);
            microphone.Speak(1);
            await Until(() => vm.FreeMicHearing);
            byte[] audio = [1, 2];
            vm.OnUtteranceAccepted(new Utterance(1, "", audio, Transcript: FirstPass));
            await Until(() => chat.Sent.Count == 1);
            Assert.Equal(FirstPass, vm.DisplayPrompt);
            await Drawn();
            Assert.Equal(FirstPass, vm.DisplayPrompt);
            Assert.Equal(0, again);
            Assert.Same(audio, chat.Sent[0].OggOpus);
            Assert.Equal("", chat.Sent[0].Text);
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n")]
    public Task AnUtteranceWithoutWordsIsRecognizedFromTheRecording(string? transcript) => Captioning(async (vm, _, again) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2], freeMic: true, transcript: transcript);
        Assert.Equal(vm.Prompt, vm.DisplayPrompt);
        Assert.Single(again).SetResult(SecondPass);
        await Until(() => vm.DisplayPrompt == SecondPass);
    });

    [Fact]
    public Task TheTranscriptOfTheAgentReplacesTheFirstWords() => Captioning(async (vm, chat, again) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2], freeMic: true, transcript: "可入主分支。");
        Assert.Equal("可入主分支。", vm.DisplayPrompt);
        chat.Heard(vm.Session!.Id, FirstPass);
        await Until(() => vm.DisplayPrompt == FirstPass);
        Assert.Equal(FirstPass, vm.Prompt);
        Assert.Empty(again);

        // The next message keeps the final words in the history.
        vm.IsReplyPending = false;
        await vm.SendKeepingDraftAsync("", [3, 4], freeMic: true, transcript: "Next");
        Assert.Equal(FirstPass, vm.History[^1].Text);
        Assert.Equal("Next", vm.DisplayPrompt);
    });

    [Fact]
    public Task ALateRecognitionNeverReplacesTheTranscriptOfTheAgent() => Captioning(async (vm, chat, again) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2], freeMic: true);
        chat.Heard(vm.Session!.Id, FirstPass);
        await Until(() => vm.DisplayPrompt == FirstPass);
        Assert.Single(again).SetResult(SecondPass);
        await Task.Delay(100);
        await Drawn();
        Assert.Equal(FirstPass, vm.DisplayPrompt);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALateRecognitionOfAnIgnoredMessageNeverReplacesTheNextOne(bool joined) => Captioning(async (vm, _, again) =>
    {
        if (joined) await vm.SendKeepingDraftAsync("Question");
        await vm.SendKeepingDraftAsync("", [1, 2], freeMic: true);
        var late = Assert.Single(again);
        vm.OnUtteranceIgnored();
        if (!joined) vm.IsReplyPending = false;
        await vm.SendKeepingDraftAsync("", [3, 4], freeMic: true, transcript: FirstPass);
        Assert.Equal(FirstPass, vm.DisplayPrompt);
        late.SetResult(SecondPass);
        await Task.Delay(100);
        await Drawn();
        Assert.Equal(FirstPass, vm.DisplayPrompt);
        Assert.Single(again);
    });

    [Fact]
    public Task FreeMicOfAPhoneShowsItsOwnWords() => Captioning(async (vm, chat, again) =>
    {
        Assert.Null(vm.SendFromPhone(new PhoneOrigin("mobile", null, "voice"), "", [1, 2], freeMic: true, transcript: FirstPass));
        await Until(() => vm.DisplayPrompt == FirstPass);
        Assert.Empty(again);
        Assert.Equal([1, 2], Assert.Single(chat.Sent).OggOpus!);
    });

    [Fact]
    public Task ARecordingFromHoldToTalkIsStillRecognizedFromTheRecording() => Captioning(async (vm, _, again) =>
    {
        await vm.SendKeepingDraftAsync("", [1, 2]);
        Assert.Single(again).SetResult(SecondPass);
        await Until(() => vm.DisplayPrompt == SecondPass);
    });
}
