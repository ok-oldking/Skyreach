using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

/// <summary>The talk key at the PC while the phone cannot open its microphone, or opens it late. iOS refuses it in the background.</summary>
public partial class CompanionOverlayTests
{
    private const string OpenTheApp = "The iPhone cannot open its microphone in the background. Open Skyreach Client on the phone, then hold to talk again.";
    private const string NoSoundArrived = "No sound arrived from the iPhone. Open Skyreach Client on the phone, then hold to talk again.";

    /// <summary>One iPhone that sends silence while its microphone is closed, and a clock that only the test moves.</summary>
    private sealed class TalkPress(OverlayViewModel vm, PhoneSpeech phone, AudioPeer peer, HandClock clock, SkilledChat chat)
    {
        public OverlayViewModel Vm => vm;
        public PhoneSpeech Phone => phone;
        public AudioPeer Peer => peer;
        public HandClock Clock => clock;
        public SkilledChat Chat => chat;
        public string? Error => phone.Voice["error"]?.GetValue<string>();
        public void Silence(int blocks = 1) { for (var i = 0; i < blocks; i++) peer.Feed(new float[320]); }
        public void Sound(float level = 0.4f, int blocks = 50) { for (var i = 0; i < blocks; i++) peer.Feed(Enumerable.Repeat(level, 320).ToArray()); }
        public void Refuse() => phone.ReportState(MicState("closed", false, "background"));
        public void Open()
        {
            phone.ReportState(MicState("opening", true));
            phone.ReportState(MicState("open", true));
        }

        /// <summary>The key goes down, and the PC is ready to record.</summary>
        public async Task Hold()
        {
            vm.BeginTalk();
            Assert.Equal("starting", phone.State);
            Assert.True(phone.Scenes["capture"]!.GetValue<bool>());
            await Until(() => { Silence(); return !double.IsNaN(phone.RecordingLevel); });
            Dispatcher.UIThread.RunJobs();
            NotRecording();
        }

        public void NotRecording()
        {
            Assert.False(vm.IsTakingSpeech || phone.TakingSpeech || vm.ShowFreeMicStatus);
            Assert.NotEqual(vm.RecordingLabel, vm.SmallMicLabel);
        }

        public void Ended(string message)
        {
            Assert.Equal(("idle", "no_audio"), (phone.State, Error));
            Assert.False(vm.RecordingNow || phone.HasPendingCapture || phone.Output.Paused || phone.Scenes["capture"]!.GetValue<bool>());
            NotRecording();
            Assert.Equal((message, true, true), (vm.Status, vm.StatusIsError, vm.ShowStatus));
            Assert.Empty(chat.Sent);
        }

        /// <summary>A press that the phone hears arrives once.</summary>
        public async Task Sends(Action? open = null)
        {
            await Hold();
            Assert.False(vm.StatusIsError);
            (open ?? Open)();
            Sound();
            await Until(() => vm.IsTakingSpeech);
            vm.EndTalk("send");
            await Until(() => phone.State == "idle" && chat.Sent.Count > 0);
            Silence(20);
            await Task.Delay(100);
            Assert.Single(chat.Sent);
            Assert.NotNull(chat.Sent.Single().OggOpus);
            Assert.Equal("", Error ?? "");
            Assert.False(vm.StatusIsError);
        }
    }

    private Task Pressing(Func<TalkPress, Task> test, string route = "hybrid", bool reports = true)
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var clock = new HandClock();
            vm.RecordingClock = clock;
            var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
            using var lifetime = phone;
            Assert.Null(vm.ChooseScene(phone, route, null, null));
            if (reports) phone.ReportState(MicState("closed", false, "timer"));
            var press = new TalkPress(vm, phone, peer, clock, chat);
            press.Silence();
            await test(press);
            Assert.Empty(((SyntheticMicrophone)host.Platform.Microphone).Opened);
            Assert.Equal(("phone", false), (phone.AudioOwner, vm.FreeMicSelected));
        }, PlainSound, Fake(chat));
    }

    [Theory]
    [InlineData("hybrid")]
    [InlineData("phone")]
    public Task APhoneInTheBackgroundSaysAtOnceThatItsAppMustBeOpened(string route) => Pressing(async p =>
    {
        var lines = new ConcurrentQueue<string>();
        void Record(LogLevel level, string text) => lines.Enqueue(text);
        Log.Written += Record;
        try
        {
            // The sequence of skyreach-20270101.log, 19:39:37.
            await p.Hold();
            p.Clock.Advance(0.009);
            p.Refuse();
            p.Ended(OpenTheApp);
            // The key stays down, and the silence of the phone goes on.
            for (var i = 0; i < 16; i++)
            {
                p.Silence(50);
                p.Clock.Advance(1);
                if (i % 5 == 0) await Task.Delay(210);
                p.Ended(OpenTheApp);
            }
            p.Vm.EndTalk("send");
            await Task.Delay(400);
            p.Ended(OpenTheApp);
            Assert.DoesNotContain(lines, l => l.Contains("listening shown") || l.Contains("silent_audio"));
            Assert.Contains(lines, l => l.Contains("phone cannot open its microphone reason=background after_ms="));
        }
        finally { Log.Written -= Record; }
        // Back in front, the message has done its work. The old reason comes along once more.
        p.Phone.ReportState(MicState("closed", true, "background"));
        Assert.False(p.Vm.StatusIsError);
        await p.Sends();
    }, route);

    [Fact]
    public Task APressNeverWaitsItselfIntoARecordingAndTheNextOneWorks() => Pressing(async p =>
    {
        await p.Hold();
        p.Clock.Advance(4.9);
        p.Silence();
        await Task.Delay(250);
        Assert.Equal("starting", p.Phone.State);
        p.NotRecording();
        p.Clock.Advance(0.2);
        await Until(() => p.Phone.State == "idle");
        p.Ended(NoSoundArrived);
        // Late words belong to no press, neither to this one nor to the next.
        p.Open();
        p.Sound();
        await Task.Delay(250);
        Assert.Equal("idle", p.Phone.State);
        p.Vm.EndTalk("send");
        Assert.Empty(p.Chat.Sent);
        p.Clock.Advance(3);
        p.Phone.ReportState(MicState("held", true));
        await p.Sends();
    });

    [Theory]
    [InlineData(0.1, false)]
    [InlineData(1.5, true)]
    public Task AnEarlyReleaseSendsNoSilence(double held, bool explains) => Pressing(async p =>
    {
        await p.Hold();
        p.Clock.Advance(held);
        p.Vm.EndTalk("send");
        await Until(() => p.Phone.State == "idle");
        if (explains) p.Ended(NoSoundArrived);
        else Assert.False(p.Vm.StatusIsError);
        Assert.Empty(p.Chat.Sent);
        // The refusal comes after the release. It is about a press that has ended.
        p.Refuse();
        Assert.Equal(explains, p.Vm.StatusIsError);
        Assert.Equal("idle", p.Phone.State);
        await p.Sends();
    });

    [Fact]
    public Task ARefusalJustAfterTheReleaseIsTheReasonThatIsShown() => Pressing(async p =>
    {
        await p.Hold();
        p.Clock.Advance(1);
        p.Vm.EndTalk("send");
        Assert.Equal("transcribing", p.Phone.State);
        p.Refuse();
        await Until(() => p.Phone.State == "idle");
        p.Ended(OpenTheApp);
    });

    [Fact]
    public Task WordsThatArriveJustAfterAQuickReleaseStillCount() => Pressing(async p =>
    {
        await p.Hold();
        p.Vm.EndTalk("send");
        p.Open();
        p.Sound();
        await Until(() => p.Chat.Sent.Count == 1);
        await Until(() => p.Phone.State == "idle");
        Assert.False(p.Vm.StatusIsError);
    });

    [Fact]
    public Task CancellingIsNoProblemAndALateRefusalIsIgnored() => Pressing(async p =>
    {
        await p.Hold();
        p.Clock.Advance(2);
        p.Vm.EndTalk("cancel");
        Assert.Equal("idle", p.Phone.State);
        p.Refuse();
        await Task.Delay(100);
        Assert.False(p.Vm.StatusIsError);
        Assert.Equal("", p.Error ?? "");
        await p.Sends();
    });

    [Fact]
    public Task DisconnectingEndsThePressAndAReconnectedPhoneWorks() => Pressing(async p =>
    {
        await p.Hold();
        p.Phone.Peer = null;
        Assert.Equal("idle", p.Phone.State);
        Assert.False(p.Vm.RecordingNow || p.Vm.IsTakingSpeech);
        p.Silence(5);
        p.Vm.EndTalk("send");
        await Task.Delay(300);
        Assert.Empty(p.Chat.Sent);
        p.Phone.Peer = p.Peer;
        Assert.Equal("phone", p.Phone.AudioOwner);
        p.Phone.ReportState(MicState("closed", true, "disconnected"));
        p.Silence();
        await p.Sends();
    });

    [Fact]
    public Task QuietSoundOfAnOpenMicrophoneIsShownAndTheFirstWordsAreKept() => Pressing(async p =>
    {
        await p.Hold();
        // The sound is faster than the report about it.
        p.Sound(blocks: 10);
        await Until(() => p.Vm.IsTakingSpeech);
        p.Vm.EndTalk("cancel");
        p.Clock.Advance(2);
        await p.Hold();
        p.Phone.ReportState(MicState("opening", true));
        p.Silence(10);
        Dispatcher.UIThread.RunJobs();
        p.NotRecording();
        p.Phone.ReportState(MicState("open", true));
        Dispatcher.UIThread.RunJobs();
        p.NotRecording();
        p.Sound(0.00005f, 1);
        await Until(() => p.Vm.IsTakingSpeech);
        p.Vm.EndTalk("cancel");
    });

    [Fact]
    public Task WordsFromBeforeThePcIsReadyAreInTheRecording() => Pressing(async p =>
    {
        var lines = new ConcurrentQueue<string>();
        void Record(LogLevel level, string text) => lines.Enqueue(text);
        // Old sound does not count, whatever the phone still sends between two presses.
        p.Sound(blocks: 10);
        p.Clock.Advance(1);
        Log.Written += Record;
        try
        {
            p.Vm.BeginTalk();
            p.Sound(blocks: 10);
            await Until(() => p.Vm.IsTakingSpeech);
            p.Sound(blocks: 10);
            p.Vm.EndTalk("send");
            await Until(() => p.Chat.Sent.Count == 1);
            Assert.Contains(lines, l => l.Contains("recorded_ms=400 silent=False"));
        }
        finally { Log.Written -= Record; }
    });

    [Fact]
    public Task TheLastWordsAndEventsOfThePressBeforeProveNothing() => Pressing(async p =>
    {
        await p.Hold();
        p.Open();
        p.Sound();
        await Until(() => p.Vm.IsTakingSpeech);
        p.Vm.EndTalk("cancel");
        p.Sound(blocks: 2);
        await p.Hold();
        // Still on its way when the key went down again, and the phone went to the background meanwhile.
        p.Sound(blocks: 2);
        p.Phone.ReportProcessing(true);
        p.Silence();
        Dispatcher.UIThread.RunJobs();
        p.NotRecording();
        p.Refuse();
        p.Ended(OpenTheApp);
        p.Vm.EndTalk("send");

        // The other way round: this press is heard, and only then the refusal of the one before arrives.
        p.Clock.Advance(1);
        await p.Hold();
        p.Sound();
        await Until(() => p.Vm.IsTakingSpeech);
        p.Refuse();
        Assert.True(p.Vm.IsTakingSpeech);
        Assert.False(p.Vm.StatusIsError);
        p.Vm.EndTalk("send");
        await Until(() => p.Chat.Sent.Count == 1);
    });

    [Theory]
    [InlineData("local.permission_denied", "Allow microphone access in iPhone Settings.")]
    [InlineData("local.activation", "The iPhone could not open its microphone. Check Skyreach Client on the phone, then hold to talk again.")]
    public Task OtherReasonsStayWhileTheAppIsInFront(string reason, string message) => Pressing(async p =>
    {
        await p.Hold();
        p.Phone.ReportState(MicState("closed", true, reason));
        p.Ended(message);
        p.Phone.ReportState(MicState("closed", true, reason));
        p.Ended(message);
        p.Vm.EndTalk("send");
        await p.Sends();
    });

    [Fact]
    public Task AnOlderAppThatOnlySendsSilenceIsNotShownAsRecording() => Pressing(async p =>
    {
        await p.Hold();
        p.Clock.Advance(3);
        p.Silence();
        await Task.Delay(250);
        Assert.Equal("starting", p.Phone.State);
        p.Clock.Advance(2.1);
        await Until(() => p.Phone.State == "idle");
        p.Ended(NoSoundArrived);
        p.Vm.EndTalk("send");
        await p.Sends(() => p.Phone.ReportProcessing(true));
    }, reports: false);

    [Theory]
    [InlineData("en", false)]
    [InlineData("zh", false)]
    [InlineData("zh", true)]
    public Task TheReasonIsReadableInTheSmallAndTheFullView(string language, bool full) => OnStage(async s =>
    {
        var vm = s.Vm;
        s.Host.Settings.SttBackend = "codex";
        var clock = new HandClock();
        vm.RecordingClock = clock;
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        try
        {
            Localizer.Instance.SetLanguage(language);
            vm.KeepExpanded = full;
            if (full) { s.Window.ShowFull(); await s.Look(); }
            else await OnlyThePet(s);
            phone.ReportState(MicState("closed", false, "timer"));
            peer.Feed(new float[320]);
            vm.BeginTalk();
            await s.Look();
            Assert.False(vm.IsTakingSpeech || vm.ShowFreeMicStatus);
            phone.ReportState(MicState("closed", false, "background"));
            var expected = language == "zh" ? "iPhone 在后台无法打开麦克风。请在手机上打开 Skyreach Client，再重新按住说话。" : OpenTheApp;
            for (var i = 0; i < 3; i++)
            {
                await s.Look();
                var row = s.Window.FindControl<Grid>("StatusRow")!;
                var text = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == expected);
                Assert.True(text.IsEffectivelyVisible && vm.IsContentVisible);
                Assert.DoesNotContain(text.TextLayout.TextLines, l => l.HasCollapsed);
                Assert.Equal(full, vm.IsExpanded);
                Assert.False(vm.IsTakingSpeech || vm.ShowFreeMicStatus || vm.CanAutoHide);
                clock.Advance(10);
                if (i == 1) vm.EndTalk("send");
                await Task.Delay(210);
            }
            Look(s.Window, $"phone-refused-{language}-{(full ? "full" : "small")}");
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }, change: PlainSound);
}
