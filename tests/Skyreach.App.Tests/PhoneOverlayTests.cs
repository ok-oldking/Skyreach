using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.Core.Chat;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;

namespace Skyreach.App.Tests;

/// <summary>A paired phone uses the conversation of this PC, but never its draft or its voice.</summary>
public partial class CompanionOverlayTests
{
    private sealed class AudioPeer : IPhonePeer
    {
        public int Packets;
        public event Action<uint, uint, byte[]>? Uplink;
        public bool AcceptsUplink => Uplink != null;
        public void SendMic(uint timestamp, byte[] payload) => Uplink?.Invoke(100, timestamp, payload);
        public void Send(string frame) { }
        public void SendAudio(ReadOnlySpan<byte> opus, uint timestamp, bool first) => Interlocked.Increment(ref Packets);
        public event Action<float[]>? Audio;
        public bool AcceptsAudio => Audio != null;
        public void Feed(float[] block) => Audio?.Invoke(block);
        public event Action<string>? Received { add { } remove { } }
        public event Action? Closed { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class MixedVoice : ISystemVoice
    {
        public string Id => "mixed";
        public string Language => "zh";
        public string Device => "Test";
        public int SampleRate => 48000;
        public ConcurrentQueue<string> Spoken { get; } = new();
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            Spoken.Enqueue(text);
            await Task.Yield();
            yield return Enumerable.Repeat(0.1f, 48000).ToArray();
        }
    }

    [Fact]
    public Task PetAudioTipShowsTheOwnerWithoutTakingPointerInput() => OnStage(async s =>
    {
        var tip = Assert.IsType<Avalonia.Controls.ToolTip>(Avalonia.Controls.ToolTip.GetTip(s.Pet));
        Avalonia.Controls.ToolTip.SetIsOpen(s.Pet, true);
        await Drawn();
        Assert.False(tip.IsHitTestVisible);
        Assert.Equal(s.Vm.PetTip, tip.Content);
        using var speech = s.Vm.CreateDesk().CreateSpeech("phone");
        speech.Identify("ios", "Test iPhone", false);
        speech.Peer = new AudioPeer();
        await Drawn();
        Assert.Contains("Test iPhone", Assert.IsType<string>(tip.Content));
        Assert.Contains("Scroll", s.Vm.PetTip);
        Assert.NotNull(s.Pet.ContextMenu);
        speech.Peer = null;
        Avalonia.Controls.ToolTip.SetIsOpen(s.Pet, false);
    });

    [Theory]
    [InlineData(520)]
    [InlineData(700)]
    [InlineData(920)]
    public Task ComposerPhoneButtonFollowsLocalAndRemoteAudioSwitches(int width) => OnStage(async s =>
    {
        s.Window.ShowFull();
        await Drawn();
        Assert.InRange((double)width, s.Window.MinWidth, s.Window.MaxWidth);
        s.Window.MinWidth = s.Window.MaxWidth = width;
        s.Window.Width = width;
        await Drawn();
        Assert.Equal(width, s.Window.Bounds.Width);
        var button = s.Window.FindControl<Button>("PhoneAudioButton")!;
        var virtualMic = s.Window.FindControl<Button>("MicrophonePicker")!;
        var glyph = button.GetVisualDescendants().OfType<PhoneGlyph>().Single();
        var free = s.Window.FindControl<Button>("FreeMicButton")!;
        var mic = s.Window.FindControl<Button>("Mic")!;
        var speaker = s.Window.FindControl<Control>("ReadAloudSwitch")!;
        var send = s.Window.FindControl<Button>("SendButton")!;
        var input = s.Window.FindControl<TextBox>("Input")!;
        var localHint = input.PlaceholderText;
        Assert.True(s.Window.FindControl<Border>("Composer")!.IsVisualAncestorOf(glyph));
        using var speech = s.Vm.CreateDesk().CreateSpeech("mobile");
        var peer = new AudioPeer();

        async Task ClickPhone()
        {
            // A route change resizes the button. Wait for the rendered hit target,
            // which can lag layout by a frame in the headless compositor.
            s.Cursor = (s.Rect.Center.X, s.Rect.Center.Y);
            await s.Look();
            var at = s.Center(button);
            s.Window.MouseMove(at);
            var hit = s.Window.InputHitTest(at) as Visual;
            if (hit != button && (hit == null || !button.IsVisualAncestorOf(hit)))
            {
                Look(s.Window, $"missed-{width}");
                Assert.Fail($"Hit {hit} at {at}, window {s.Rect}, expanded {s.Vm.IsExpanded}, enabled {button.IsEffectivelyEnabled}, visible {button.IsEffectivelyVisible}");
            }
            s.Window.MouseDown(at, MouseButton.Left);
            s.Window.MouseUp(at, MouseButton.Left);
            await Drawn();
        }

        async Task Check(string owner, string color, bool android = true)
        {
            await Drawn();
            var pc = owner is "pc" or "offline";
            Assert.Equal(pc, s.Vm.PcAudio);
            Assert.Equal(pc ? localHint : "Ask anything", input.PlaceholderText);
            Assert.Equal(pc, speaker.IsEffectivelyEnabled);
            Assert.Equal(pc, free.IsEffectivelyVisible);
            Assert.Equal(pc, mic.IsEffectivelyVisible);
            Assert.Equal(owner == "phone", peer.AcceptsAudio);
            Assert.True(glyph.IsEffectivelyVisible);
            Assert.True(virtualMic.IsEffectivelyVisible && virtualMic.IsEffectivelyEnabled);
            Assert.True(virtualMic.TranslatePoint(default, button)!.Value.X < 0);
            Assert.Equal(owner is "phone" or "pc", button.IsEffectivelyEnabled);
            Assert.Equal(new PhoneIndicator(android, owner == "offline", pc, owner == "releasing"), glyph.Indicator);
            using var image = new RenderTargetBitmap(new PixelSize(20, 20));
            using (var context = image.CreateDrawingContext()) glyph.Render(context);
            Assert.Equal(Color.Parse(color), PetSpriteTests.Pixel(image, 4, pc ? 4 : 10));
            // Pixel() constructs RGB and discards alpha. Inspect the bitmap's actual mask.
            var pixels = PetSpriteTests.Pixels(image);
            bool Filled(int x, int y) => pixels[(20 * y + x) * 4 + 3] > 128;
            foreach (var x in new[] { 7, 13 })
                foreach (var y in new[] { 5, 14 })
                    Assert.Equal(pc, Filled(x, y));
            Assert.Equal(owner == "releasing", Filled(10, 10));
            Assert.Equal(s.Vm.PhoneAudioTip, Avalonia.Automation.AutomationProperties.GetName(button));
            Assert.True(ToolTip.GetShowOnDisabled(button));
            Assert.False(Assert.IsType<ToolTip>(ToolTip.GetTip(button)).IsHitTestVisible);
            // Check actual layout across the nested capture group, even when it disappears.
            var controls = s.Window.FindControl<Border>("Composer")!.GetVisualDescendants()
                .OfType<Button>().Where(b => b.IsEffectivelyVisible && b.TemplatedParent == null).ToArray();
            Assert.Contains(send, controls);
            Assert.Contains(s.Window.FindControl<Button>("MicrophonePicker")!, controls);
            Assert.All(controls, b => Assert.Equal(30, b.Bounds.Height));
            Assert.Equal(s.Vm.PlaybackLabel, button.GetVisualDescendants().OfType<TextBlock>().Single().Text);
            foreach (var (left, right) in controls.Zip(controls.Skip(1)))
            {
                var offset = right.TranslatePoint(default, left)!.Value;
                Assert.Equal(4, offset.X - left.Bounds.Width, 1);
                Assert.Equal(0, offset.Y, 1);
            }
        }

        await Check("offline", "#94A3B8", android: false);
        Assert.Contains("disconnected", s.Vm.PhoneAudioTip);
        Assert.Contains("Enter a message", ToolTip.GetTip(send)?.ToString());
        var presenter = virtualMic.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
        virtualMic.Classes.Add("waiting");
        await Drawn();
        Assert.Equal(Color.Parse("#F0A04B"), Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Foreground).Color);
        virtualMic.IsEnabled = false;
        await Drawn();
        Assert.Equal(Color.Parse("#94A3B8"), Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Foreground).Color);
        virtualMic.IsEnabled = true;
        virtualMic.Classes.Remove("waiting");
        speech.Identify("android", "Pixel", false);
        speech.Peer = peer;
        await Check("phone", "#60A5FA");
        await ClickPhone();
        await Check("releasing", "#94A3B8");
        Assert.Null(speech.SwitchAudio("released"));
        await Check("pc", "#60A5FA");
        await ClickPhone();
        await Check("phone", "#60A5FA");

        Assert.Null(speech.SwitchAudio("pc"));
        Assert.Null(speech.SwitchAudio("released"));
        await Check("pc", "#60A5FA");
        speech.Peer = null;
        await Check("offline", "#94A3B8");
        speech.Identify("android", "Pixel", true);
        speech.Peer = peer;
        await Check("pc", "#60A5FA");
        Assert.Null(speech.SwitchAudio("phone"));
        await Check("phone", "#60A5FA");
        await ClickPhone();
        speech.Peer = null;
        await Check("offline", "#94A3B8");
        speech.Identify("ios", "iPhone", false);
        speech.Peer = peer;
        await Check("phone", "#60A5FA", android: false);

        // A click during a recording must ask before cancelling it.
        s.Host.Settings.SttBackend = "codex";
        Assert.Null(speech.Start("recording"));
        peer.Feed(new float[320]);
        await Until(() => speech.Voice["state"]!.GetValue<string>() == "listening");
        ToolTip.SetIsOpen(button, true);
        await Drawn();
        Assert.Equal(s.Vm.PhoneAudioTip, Assert.IsType<ToolTip>(ToolTip.GetTip(button)).Content);
        var clicked = false;
        button.Click += (_, _) => clicked = true;
        Assert.True(s.Vm.RecordingNow && s.Vm.CanSwitchAudio);
        await ClickPhone();
        Assert.True(clicked, $"Missed {button.Bounds} on {s.Window.Bounds}. Recording={s.Vm.RecordingNow}");
        Assert.True(s.Window.KeepFullView());
        Assert.Equal("phone", speech.AudioOwner);
        Assert.Null(speech.Stop("recording", false));
    });

    [SkippableFact]
    public Task IPhoneVirtualInputReleasesTheOwnerAndStopsOnDisconnect() => Run(async (host, vm, _) =>
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE") != "1");
        var panel = host.MicPanel;
        var mic = host.VirtualMic!;
        Assert.False(panel.Inputs()[0].Enabled);
        Assert.False(panel.Active || mic.Active);
        using var phone = vm.CreateDesk().CreateSpeech("approved");
        var peer = new AudioPeer();
        phone.Identify("iOS", "Test iPhone", false);
        phone.SupportsVirtualMic = true;
        phone.Peer = peer;
        Assert.False(host.PcAudio);
        var epoch = phone.AudioEpoch;
        panel.Select(panel.Inputs()[0]);
        Assert.True(vm.SwitchingAudio && panel.Pending);
        Assert.False(mic.Active || phone.VirtualMicRequested);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.NotEqual(epoch, phone.AudioEpoch);
        Assert.True(phone.VirtualMicRequested && host.PcAudio && panel.Pending);
        Assert.False(vm.CanSwitchAudio);
        var blocked = new PhoneGlyph { Indicator = vm.PhoneIndicator, IsEnabled = vm.CanSwitchAudio };
        using (var picture = new RenderTargetBitmap(new PixelSize(20, 20)))
        {
            using (var draw = picture.CreateDrawingContext()) blocked.Render(draw);
            Assert.Equal(Color.Parse("#94A3B8"), PetSpriteTests.Pixel(picture, 4, 4));
        }
        Assert.False(peer.AcceptsAudio || peer.AcceptsUplink || mic.Active);
        Assert.Equal("busy", phone.SwitchAudio("phone"));
        Assert.Null(phone.SwitchAudio("mic.denied"));
        Assert.False(panel.Active || host.PcAudio);
        Assert.NotNull(phone.VirtualError);
        Assert.Equal("conflict", phone.SwitchAudio("mic.open"));
        Assert.Null(phone.SwitchAudio("mic.start"));
        Assert.Null(phone.SwitchAudio("released"));
        Assert.Null(phone.SwitchAudio("mic.open"));
        Assert.Equal("conflict", phone.SwitchAudio("mic.open"));
        Assert.True(peer.AcceptsUplink);
        Assert.False(peer.AcceptsAudio);
        Assert.Equal("pc", phone.AudioOwner);
        Assert.Equal("CABLE Output (VB-Audio Virtual Cable)", host.RecordingInput);
        Assert.Equal(host.RecordingInput, host.FreeMicOptions().Device);
        var packet = PhoneMicBufferTests.Packet();
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listen = host.Platform.Microphone.Listen(host.RecordingInput, samples =>
        {
            if (samples.Any(x => Math.Abs(x) > 0.003f)) heard.TrySetResult();
        }, _ => { });
        for (uint i = 0; i < 140; i++)
        {
            peer.SendMic(i * 960, packet);
            await Task.Delay(TimeSpan.FromMilliseconds(20));
            if (heard.Task.IsCompleted && panel.Ready) break;
        }
        Assert.True(panel.Ready, mic.Error);
        Assert.True(heard.Task.IsCompleted, "No processed samples at CABLE Output");
        Assert.Equal(0, peer.Packets);
        phone.Peer = null;
        Assert.False(peer.AcceptsUplink || panel.Active || mic.Active);
        Assert.True(host.PcAudio);
        Assert.True(panel.Requested);
        Assert.Equal(host.Settings.SttInputDevice, host.RecordingInput);
    }, services => services with { Microphone = new Platform.Windows.WindowsMicrophone() }, Fake(new SkilledChat()));

    [Fact]
    public Task PhoneAudioWaitsForFreshDecodedSamplesBeforeListening() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        using var speech = vm.CreateDesk().CreateSpeech("phone");
        var peer = new AudioPeer();
        speech.Peer = peer;
        peer.Feed(new float[320]);
        Assert.Null(speech.Start("first"));
        peer.Feed([]);
        await Task.Delay(450);
        Assert.Equal("starting", speech.Voice["state"]!.GetValue<string>());
        peer.Feed(new float[320]);
        await Until(() => speech.Voice["state"]!.GetValue<string>() == "listening");
        Assert.Null(speech.Stop("first", false));

        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        speech.Changed += () =>
        {
            if (speech.Voice["error"]?.GetValue<string>() == "no_audio") timedOut.TrySetResult();
        };
        Assert.Null(speech.Start("missing"));
        await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("idle", speech.Voice["state"]!.GetValue<string>());
        Assert.Null(speech.Start("again"));
        peer.Feed(new float[320]);
        await Until(() => speech.Voice["state"]!.GetValue<string>() == "listening");
        Assert.Null(speech.Stop("again", false));
    });

    [Fact]
    public Task PhoneAudioStopsPcCaptureAndWaitsForRelease() => Run(async (host, vm, _) =>
    {
        var mic = (SyntheticMicrophone)host.Platform.Microphone;
        vm.ToggleFreeMicCommand.Execute(null);
        await Until(() => mic.Open == 1);
        using var speech = vm.CreateDesk().CreateSpeech("mobile");
        var peer = new AudioPeer();
        speech.Identify("android", "Pixel", false);
        speech.Peer = peer;
        Assert.True(vm.AndroidPhone);
        Assert.Contains("Pixel", vm.PetTip);
        Assert.Contains("Scroll", vm.PetTip);
        Assert.Contains("to computer", vm.PhoneAudioTip);
        await Until(() => mic.Open == 0);
        Assert.True(peer.AcceptsAudio);
        Assert.False(vm.PcAudio || vm.FreeMicOn || speech.FreeMicOn || speech.ReadAloud);
        Assert.True(speech.CanFreeMic);
        vm.ToggleFreeMicCommand.Execute(null);
        vm.ToggleDictationCommand.Execute(null);
        Assert.False(vm.IsDictating || vm.FreeMicOn);
        Assert.Null(speech.SetFreeMic(true));
        Assert.True(speech.FreeMicOn);
        vm.SelectAudio(null);
        Assert.Equal("releasing", speech.AudioOwner);
        Assert.False(vm.PcAudio || peer.AcceptsAudio || speech.FreeMicOn);
        Assert.Equal("unavailable", speech.Start("late"));
        Assert.Null(speech.SwitchAudio("released"));
        Assert.True(vm.PcAudio);
        Assert.False(vm.FreeMicOn);
        speech.Peer = null;
        speech.Identify("android", "Pixel", true);
        speech.Peer = new AudioPeer();
        Assert.Equal("pc", speech.AudioOwner);
        Assert.Contains("to phone", vm.PhoneAudioTip);
        Assert.Equal("unavailable", speech.SetFreeMic(true));
        var keys = (Hotkeys)host.Platform.Hotkeys;
        keys.Press();
        await Until(() => host.Dictation.IsRecording);
        Assert.Null(speech.SwitchAudio("phone"));
        keys.Release();
        await Until(() => !vm.IsDictating && !host.Dictation.IsRecording);
        Assert.False(vm.IsReplyPending || vm.PcAudio);
        speech.Peer = null;
        Assert.True(vm.PcAudio);
        vm.StartSavedFreeMic();
        Assert.False(vm.FreeMicOn || vm.IsDictating);
    });

    [Fact]
    public async Task PhoneAudioPausesAtPressAndFreeMicOpeningWithoutLosingTheReply()
    {
        var chat = new SkilledChat();
        var voice = new MixedVoice();
        await Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var desk = vm.CreateDesk();
            using var phone = desk.CreateSpeech("mobile");
            Assert.Null(phone.SelectReader("windows:0"));
            var peer = new AudioPeer();
            phone.Peer = peer;
            phone.ReadAloud = true;
            const string text = "One synthetic reply.";
            Assert.Null(desk.Send(new("mobile", "m1", "typed"), "Question"));
            chat.Accept();
            chat.Answer(text);
            chat.ReadText(text);
            await Until(() => peer.Packets >= 2);

            async Task Held()
            {
                // A frame already in the encoder can still reach the peer.
                await Task.Delay(60);
                var count = peer.Packets;
                await Task.Delay(160);
                Assert.Equal(count, peer.Packets);
            }

            Assert.Null(phone.Prepare("denied"));
            await Held();
            Assert.Null(phone.Stop("denied", false));
            var resumed = peer.Packets;
            await Until(() => peer.Packets > resumed);
            Assert.Null(phone.Prepare("manual"));
            Assert.Null(phone.Start("manual"));
            peer.Feed(new float[320]);
            await Held();
            Assert.Null(phone.Stop("manual", false));
            resumed = peer.Packets;
            await Until(() => peer.Packets > resumed);

            Assert.Null(phone.SetFreeMic(true));
            peer.Feed(new float[320]);
            await Held();
            // The opening pause times out while the free microphone stays open.
            await Until(() => peer.Packets >= 50);
            Assert.True(phone.FreeMicOn);
            Assert.Equal(text, Assert.Single(voice.Spoken));
            Assert.Null(phone.SetFreeMic(false));
        }, services => services with { SystemVoices = [voice] }, Fake(chat));
    }

    [Fact]
    public async Task PhoneAudioUsesConfiguredVoiceOnceAndDropsQueuedOpusOnSwitch()
    {
        var chat = new SkilledChat();
        var voice = new MixedVoice();
        var speakers = new Speakers();
        try
        {
            await Run(async (host, vm, _) =>
            {
                var desk = vm.CreateDesk();
                using var speech = desk.CreateSpeech("mobile");
                Assert.Null(host.PhoneReader);
                host.Settings.PlayingBackend = "codex";
                host.ApplyVoiceSettings();
                Assert.Null(host.PhoneReader);
                host.Settings.AutomaticReading = false;
                Assert.Equal("unavailable", speech.SelectReader("windows:42"));
                Assert.Null(speech.SelectReader("windows:0"));
                Assert.False(vm.ReadAloud || speech.ReadAloud);
                Assert.Equal("windows", host.Settings.ReadingMethod);
                Assert.Equal("windows:0", speech.Reader!["selected"]!.GetValue<string>());
                Assert.Same(voice, host.PhoneReader);
                var peer = new AudioPeer();
                speech.Peer = peer;
                speech.ReadAloud = true;
                const string reply = "你好 Skyreach 测试。";
                Assert.Null(desk.Send(new("mobile", "m1", "typed"), "Question"));
                chat.Accept();
                chat.Answer(reply);
                chat.ReadText(reply);
                await Until(() => peer.Packets >= 2);
                Assert.Equal(reply, Assert.Single(voice.Spoken));
                Assert.Empty(speakers.Heard);
                Assert.Null(speech.SwitchAudio("pc"));
                var count = peer.Packets;
                Assert.Null(speech.SwitchAudio("released"));
                await Task.Delay(150);
                Assert.Equal(count, peer.Packets);
                Assert.Empty(speakers.Heard);
                Assert.False(host.Voice.IsPlaying);
            }, services => services with { Audio = speakers, SystemVoices = [voice] }, Fake(chat));
        }
        finally { speakers.TurnOff(); }
    }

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
