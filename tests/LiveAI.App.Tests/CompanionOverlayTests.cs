using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LiveAI.App.Services;
using LiveAI.App.ViewModels;
using LiveAI.Core;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Platform;
using LiveAI.Platform.Windows;
using LiveAI.Core.Voice;
using NAudio.Wave;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Themes.Fluent2;
using SkiaSharp;

namespace LiveAI.App.Tests;

[Collection("Avalonia")]
public partial class CompanionOverlayTests(ChatTranscriptTests.Desktop desktop) : IClassFixture<ChatTranscriptTests.Desktop>
{
    private sealed class Synthetic : IScreenCapture, IWindowCapture
    {
        public readonly CaptureSource Window = new("test", CaptureKind.Window, "Synthetic", 1);
        public CaptureSource? Foreground;
        public CaptureSource? Screen;
        public Synthetic() => Foreground = Window;
        public int Count;
        public bool Available(CaptureSource source) => source == Window;
        public WindowFrame CaptureIsolated(CaptureSource source)
        {
            Assert.Equal(Window, source);
            Interlocked.Increment(ref Count);
            using var bitmap = new SKBitmap(256, 256);
            bitmap.Erase(SKColors.Red);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return new WindowFrame(data.ToArray(), [0, 0, 255, 255]);
        }

        public CaptureSource? Shot;
        public byte[] CaptureWebp(CaptureSource source, bool includeCursor)
        {
            Shot = source;
            return [1, 2, 3];
        }

        public CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded) => Foreground;
        public IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded) => Screen == null ? [Window] : [Screen, Window];
    }

    private sealed class Hotkeys : IHotkeyService
    {
        public event Action<HotkeyAction>? Pressed;
        public event Action<HotkeyAction>? Released;
        public void Tap(HotkeyAction action) => Pressed?.Invoke(action);
        public void Press() => Pressed?.Invoke(HotkeyAction.HoldToTalk);
        public void Release() => Released?.Invoke(HotkeyAction.HoldToTalk);
        public void Start() { }
        public void Stop() { }
        public void SetBindings(IReadOnlyDictionary<HotkeyAction, string> bindings) { }
        public bool IsValidKey(string keyName) => true;
        public bool Conflict(string first, string second) => KeyCombination.TryParse(first, out var a) && KeyCombination.TryParse(second, out var b) && (a.Triggers(b) || b.Triggers(a));
        public void Dispose() { }
    }

    private sealed class LevelDetector : ISpeechDetector
    {
        public bool IsSpeech(float[] frame) => frame.Max() > 0.1f;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class SyntheticMicrophone : IMicrophone, IMicrophoneRecording, IMicrophoneStream
    {
        public Action<float[]>? Samples;
        /// <summary>The device stops by itself, but is still there.</summary>
        public Action? Broken;
        public Action? Lost;
        public volatile bool Connected = true;
        /// <summary>How often it was opened, and by which selection.</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Opened = [];
        public MicrophoneDevice Device => new("id", DeviceName);
        public bool IsConnected(MicrophoneDevice device) => Connected;
        public IMicrophoneStream Listen(MicrophoneDevice device, Action<float[]> samples, Action<bool> lost)
        {
            Assert.True(Connected);
            Assert.Equal(Device, device);
            return Listen("again", samples, lost);
        }
        public bool CancelsEcho => true;
        public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost)
        {
            Opened.Enqueue(deviceName);
            Broken = () => lost(false);
            Lost = () => { Connected = false; lost(true); };
            Samples = samples;
            return this;
        }
        public void Speak(double seconds) => Samples!(Enumerable.Range(0, (int)(seconds * 16_000)).Select(i => 0.25f * MathF.Sin(0.15f * i)).ToArray());
        public void Pause(double seconds = 2) => Samples!(new float[(int)(seconds * 16_000)]);
        public string DeviceName => "Synthetic";
        public float Peak => 0.25f;
        public IReadOnlyList<string> InputDevices() => [DeviceName];
        public Exception? StartError;
        public IMicrophoneRecording Start(string deviceName) => StartError == null ? this : throw StartError;
        public float[] Stop() => Enumerable.Range(0, 16_000).Select(i => 0.25f * MathF.Sin(0.15f * i)).ToArray();
        public void Dispose() { }
    }

    private Task Run(Func<AppHost, OverlayViewModel, Synthetic, Task> test, Func<PlatformServices, PlatformServices>? change = null,
        ChatProvider? provider = null) =>
        desktop.Session.Dispatch(async () =>
        {
            var previous = AppPaths.ConfigDirectory;
            var folder = Directory.CreateTempSubdirectory("liveai-test-");
            AppPaths.ConfigDirectory = folder.FullName;
            try
            {
                var store = new SettingsStore(AppPaths.ConfigFile);
                store.Settings.DefaultProvider = CodexAppServerBackend.Id;
                store.Settings.Language = "en";
                store.Settings.Prompt = "Synthetic integration test. Follow the observation goal.";
                store.Settings.CheckUpdates = false;
                store.Settings.PlayingBackend = "none";
                var fixture = new Synthetic();
                var services = WindowsDesktop.CreateServices() with { Capture = fixture, Microphone = new SyntheticMicrophone(), Hotkeys = new Hotkeys(), SpeechDetector = () => new LevelDetector() };
                await using var host = new AppHost(change?.Invoke(services) ?? services, store, provider ?? ChatProviders.Default);
                var vm = new OverlayViewModel(host)
                {
                    Session = new ChatSession("s", host.Chat.ProviderId),
                    IdleTime = () => TimeSpan.Zero
                };
                await test(host, vm, fixture);
            }
            finally
            {
                AppPaths.ConfigDirectory = previous;
                folder.Delete(true);
            }
            return true;
        }, CancellationToken.None);

    [Fact]
    public Task CodexPlaybackErrorAppearsOnTheOverlayWithoutWindowsSpeech() => Run(async (host, vm, _) =>
    {
        host.Settings.PlayingBackend = "codex";
        host.ApplyVoiceSettings();
        Assert.False(host.UsesLocalVoice);
        var revealed = false;
        vm.RevealRequested += () => revealed = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        host.Voice.ReadCodexReply(new("thread-1", "LiveAI test", ""));
        while (!vm.StatusIsError) await Task.Delay(10, timeout.Token);
        Assert.True(revealed);
        Assert.Equal("Codex Read Aloud needs a text reply.", vm.Status);
        Assert.False(vm.IsReading);
    });

    private sealed class PacedReader : ICodexReadAloud
    {
        public Action<string, double> Progress = null!;
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel) => throw new NotSupportedException();
        public string? ReadLines(System.Threading.Channels.ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
            Action<string, double> progress, CancellationToken cancel)
        {
            Progress = progress;
            started();
            Reading.SetResult();
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            return null;
        }
    }

    [Fact]
    public Task SubtitlesRevealTheWordsBeingHeardAndThePanelFitsThem() => Run(async (host, vm, _) =>
    {
        host.Settings.PlayingBackend = "codex";
        host.ApplyVoiceSettings();
        var reader = new PacedReader();
        host.Voice.SetSynthesizer(null, reader);
        var styles = Avalonia.Application.Current!.Styles;
        var existing = styles.Count;
        styles.Add(new Fluent2Theme());
        styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude((Uri?)null) { Source = new Uri("avares://LiveAI/Styles/Theme.axaml") });
        // Keep the real mouse out of the test.
        var window = new LiveAI.App.Views.OverlayWindow(host, vm) { KeepPosition = true };
        window.Show();
        try
        {
            vm.IsExpanded = false;
            var text = string.Join(" ", Enumerable.Range(1, 40).Select(i => $"This is spoken sentence number {i}."));
            var subtitle = Avalonia.Controls.NameScopeExtensions.Find<Avalonia.Controls.ScrollViewer>(window, "Subtitle")!;
            var panel = Avalonia.Controls.NameScopeExtensions.Find<Avalonia.Controls.Border>(window, "Panel")!;
            static Task Render() => Task.Delay(200);
            vm.Prompt = "How do I beat this boss?";
            await Render();
            vm.ReplyText = "I'll check.";
            await Render();
            Assert.InRange(panel.Bounds.Width, 60, 250);
            Assert.InRange(panel.Bounds.Height, 30, 70);

            host.Voice.ReadCodexLine(text, answer: true);
            await reader.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reader.Progress(text, 12.0 / text.Length);
            await Render();
            Assert.Equal("This is spoken", vm.Caption);
            Assert.InRange(panel.Bounds.Width, 60, 250);
            Assert.Equal(0, subtitle.Offset.Y);

            var offsets = new List<double>();
            foreach (var fraction in new[] { 0.3, 0.6 })
            {
                reader.Progress(text, fraction);
                await Render();
                Assert.StartsWith(vm.Caption, text);
                offsets.Add(subtitle.Offset.Y);
                Assert.Equal(subtitle.Extent.Height - subtitle.Viewport.Height, subtitle.Offset.Y, 1);
            }
            Assert.True(offsets[0] > 0 && offsets[1] > offsets[0], string.Join(", ", offsets));

            // Desktop cannot report a position, so its text must not stay hidden.
            reader.Progress("第一句。第二句。", double.NaN);
            await Render();
            Assert.Equal("第一句。第二句。", vm.Caption);
            vm.IsExpanded = true;
            await Render();
            Assert.True(panel.Bounds.Width > 500);
        }
        finally
        {
            host.Voice.Stop();
            window.Close();
            while (styles.Count > existing) styles.RemoveAt(styles.Count - 1);
        }
    });

    [Theory]
    [InlineData("Turn left, then stop.", 0, "")]
    [InlineData("Turn left, then stop.", 4, "Turn")]
    [InlineData("Turn left, then stop.", 7, "Turn left,")]
    [InlineData("Say \"yes\" now", 3, "Say")]
    [InlineData("先去桥边，然后停下。", 3, "先去桥")]
    [InlineData("先去桥边，然后停下。", 4, "先去桥边，")]
    [InlineData("Done.", 99, "Done.")]
    public void SubtitlesNeverShowPartOfAWord(string text, int heard, string expected) =>
        Assert.Equal(expected, OverlayViewModel.SpokenPart(text, heard));

    [Fact]
    public Task StopShowsTextThatWasWaitingForTheVoice() => Run(async (host, vm, _) =>
    {
        vm.ReplyText = "Answer.";
        vm.AwaitingVoice = true;
        Assert.Equal("", vm.Caption);
        host.Voice.Stop();
        vm.StopCommand.Execute(null);
        Assert.Equal("Answer.", vm.Caption);
        await Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyAPlaybackErrorOutlivesASuccessfulReply(bool playback) => Run(async (host, vm, _) =>
    {
        host.Settings.PlayingBackend = "codex";
        host.ApplyVoiceSettings();
        vm.IsReplyPending = true;
        if (playback)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            host.Voice.ReadCodexReply(new("thread-1", "LiveAI test", ""));
            while (!vm.StatusIsError) await Task.Delay(10, timeout.Token);
        }
        else vm.ShowError("The microphone was silent");
        Assert.True(vm.StatusIsError);
        vm.OnResponseFinished(true, "");
        Assert.Equal(playback, vm.StatusIsError);
        Assert.Equal(playback ? "Codex Read Aloud needs a text reply." : "", vm.Status);
        Assert.Equal(!playback, vm.CanAutoHide);
    });

    [SkippableFact]
    public Task DirectVoiceCaptionsFollowTheOriginalBubbleAndYieldToServerText() => Run(async (host, vm, fixture) =>
    {
        var cache = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", ".cache"));
        var sample = Path.Combine(cache, "speech-samples", "en.wav");
        var previous = SpeechModels.Root;
        try
        {
            SpeechModels.Root = Path.Combine(cache, "models");
            host.Settings.SttModel = SpeechModels.XAsr;
            Skip.If(!File.Exists(sample) || !SpeechModels.IsInstalled(SpeechModels.Get(SpeechModels.XAsr)));
            using var reader = new WaveFileReader(sample);
            var samples = new float[reader.SampleCount];
            Assert.Equal(samples.Length, reader.ToSampleProvider().Read(samples, 0, samples.Length));
            var audio = Assert.IsType<byte[]>(VoiceMessage.Encode(samples));

            // Submit two identical prompts before the UI can process either caption.
            for (var i = 0; i < 2; i++)
            {
                vm.IsReplyPending = false;
                vm.PendingAudio = audio;
                vm.ComposerText = "typed";
                await vm.SendCommand.ExecuteAsync(null);
                Assert.Equal("Voice message\ntyped", vm.Prompt);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (vm.DisplayPrompt == vm.Prompt || vm.History[0].Text == vm.Prompt)
                await Task.Delay(10, timeout.Token);
            Assert.EndsWith("\ntyped", vm.DisplayPrompt);
            Assert.Equal(vm.DisplayPrompt, Assert.Single(vm.History).Text);
            Assert.Equal("Voice message\ntyped", vm.Prompt);
            vm.Prompt = "Server transcript\ntyped";
            Assert.Equal(vm.Prompt, vm.DisplayPrompt);
        }
        finally { SpeechModels.Root = previous; }
    });

    [Fact]
    public Task HoldSendsAudioOnReleaseAndPreservesTypedDraft() => Run(async (host, vm, _) =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var keys = Assert.IsType<Hotkeys>(host.Platform.Hotkeys);
        vm.ComposerText = "Unsent draft";
        keys.Press();
        while (!vm.IsListening) await Task.Delay(10, timeout.Token);
        await Task.Delay(550);
        Assert.False(vm.IsReplyPending);
        keys.Release();
        while (!vm.IsReplyPending) await Task.Delay(10, timeout.Token);
        Assert.Equal("Voice message", vm.Prompt);
        Assert.Empty(vm.PromptPictures);
        Assert.Equal("Unsent draft", vm.ComposerText);
    });

    [Fact]
    public Task RecordingCanBeRemovedSentOrDiscardedBySwitchingToSherpa() => Run(async (host, vm, _) =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task Record()
        {
            vm.ToggleDictationCommand.Execute(null);
            while (!vm.IsListening) await Task.Delay(10, timeout.Token);
            vm.ToggleDictationCommand.Execute(null);
            var keys = Assert.IsType<Hotkeys>(host.Platform.Hotkeys);
            keys.Press();
            keys.Release();
            while (vm.IsDictating) await Task.Delay(10, timeout.Token);
            Assert.True(vm.HasRecording, vm.Status);
            Assert.True(vm.PendingAudio.AsSpan().StartsWith("OggS"u8));
            Assert.False(vm.IsReplyPending);
            Assert.True(vm.SendCommand.CanExecute(null));
        }

        await Record();
        vm.RemoveRecordingCommand.Execute(null);
        Assert.False(vm.SendCommand.CanExecute(null));
        await Record();
        var settings = new SettingsViewModel(host);
        try
        {
            Assert.True(settings.UseDirectAudio);
            settings.UseSherpaInput = true;
            Assert.Equal("sherpa", host.Settings.SttBackend);
            while (vm.HasRecording) await Task.Delay(10, timeout.Token);
            settings.UseDirectAudio = true;
            Assert.Equal("codex", host.Settings.SttBackend);
        }
        finally { settings.Detach(); }

        await Record();
        // The backend worker is deliberately not started in this offline fixture.
        await vm.SendCommand.ExecuteAsync(null);
        Assert.True(vm.IsReplyPending);
        Assert.Equal("Voice message", vm.Prompt);
        Assert.False(vm.HasRecording);
    });

    [Fact]
    public Task ToolsRequireReviewAndSharedWindow() => Run(async (host, vm, fixture) =>
    {
        Assert.False(vm.Watching);
        Assert.Null(host.Tools);
        await vm.ConnectToolsCommand.ExecuteAsync(null);
        var server = Assert.IsType<CodexMcpHost>(host.Tools);
        server.Bind("t");
        var start = new ProcessStartInfo();
        server.ConfigureProcess(start);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", start.Environment["LIVEAI_MCP_KEY"]);
        async Task<JsonElement> Call(string name, object arguments)
        {
            using var response = await client.PostAsJsonAsync(server.Url, new
            {
                jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name, arguments, _meta = new { threadId = "t" } }
            });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        vm.IsReplyPending = true;
        Assert.True((await Call("capture_screen", new { })).Prop("isError").GetBoolean());
        vm.StartProactive("");
        Assert.True(vm.Watching);
        Assert.Equal("image", (await Call("capture_screen", new { })).Items("content").Last().Str("type"));
        vm.StopWatching();
        Assert.True((await Call("capture_screen", new { })).Prop("isError").GetBoolean());
        Assert.Equal(1, fixture.Count);
        await Call("change_setting", new { setting = "pet_idle_seconds", value = 22 });
        Assert.True(vm.HasToolRequest);
        Assert.Equal(10, host.Settings.PetIdleSeconds);
        await vm.ApproveToolCommand.ExecuteAsync(null);
        Assert.Equal(22, host.Settings.PetIdleSeconds);
        vm.UndoSettingCommand.Execute(null);
        Assert.Equal(10, host.Settings.PetIdleSeconds);
        vm.Prompt = "Only mention mistakes when gaming.";
        await Call("memory_propose", new { topic = "gaming", preference = "Only mention mistakes", evidence = vm.Prompt });
        Assert.True(vm.HasToolRequest);
        vm.RejectToolCommand.Execute(null);
        Assert.Empty(host.Settings.ReviewedPreferences);
        vm.DisconnectTools();
        Assert.True(server.Expiry.IsCancellationRequested);
    });

    [Fact]
    public Task WatchingNeverFallsBackToTheDesktopAndManualInputHasPriority() => Run(async (_, vm, fixture) =>
    {
        fixture.Foreground = new CaptureSource("display:1", CaptureKind.Display, "Display", 2);
        vm.StartProactive("");
        Assert.False(vm.Watching);
        Assert.True(vm.StatusIsError);
        fixture.Foreground = fixture.Window;
        vm.StartProactive("");
        // Turning automatic screenshots off does not stop proactive mode, which the user turned on separately.
        vm.AutoScreenshots = false;
        Assert.True(vm.Watching);
        vm.IsReplyPending = true;
        await Task.Delay(1500);
        Assert.Equal(0, fixture.Count);
        vm.IsReplyPending = false;
        vm.ToggleProactiveCommand.Execute(null);
        Assert.False(vm.Watching);
        Assert.Empty(vm.WatchAlert);
        Assert.Empty(vm.WatchStatus);
    });

    [Fact]
    public Task OneButtonAndChatControlProactiveModeAndCodexKeepsNotes() => Run(async (host, vm, fixture) =>
    {
        fixture.Foreground = fixture.Window;
        var codex = Assert.IsType<CodexAppServerBackend>(host.Chat);
        JsonElement State() => JsonDocument.Parse(codex.ProactiveState!()).RootElement;
        void Ask(string tool, string text) => vm.OnProactiveRequested(tool, text);

        // The button sends the window with a question. Nothing is watched until the user picks.
        vm.ComposerText = "My draft";
        vm.ToggleProactiveCommand.Execute(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!vm.IsReplyPending) await Task.Delay(10, timeout.Token);
        await Until(() => fixture.Shot == fixture.Window);
        Assert.Contains("proactive mode", vm.Prompt);
        Assert.Equal("My draft", vm.ComposerText);
        Assert.False(vm.Watching);
        // Codex has started by itself before. The user picks first.
        Ask("start_proactive", "Stay silent");
        Assert.False(vm.Watching);
        Ask(CodexPresentation.ChoicesTool, "1. Warn me about bosses\n- Just chat along");
        Ask("start_proactive", "Stay silent");
        Assert.Equal(["1. Warn me about bosses", "2. Just chat along"], vm.ProactiveChoices.Select(c => c.Label));
        vm.OnResponseFinished(true, "");
        Assert.False(vm.Watching);
        fixture.Shot = null;
        // The pick is an ordinary message. The window is the one asked about, not the one in front now.
        vm.ProactiveChoices[1].Pick.Execute(null);
        while (!vm.IsReplyPending) await Task.Delay(10, timeout.Token);
        Assert.Equal("Just chat along", vm.Prompt);
        Assert.Null(fixture.Shot);
        Assert.Empty(vm.ProactiveChoices);
        fixture.Foreground = null;
        Ask("start_proactive", "Chat along");
        Assert.True(State().Bool("on"));
        Assert.False(vm.CompanionOpen);
        fixture.Foreground = fixture.Window;
        vm.OnResponseFinished(true, "");
        vm.ToggleProactiveCommand.Execute(null);
        Assert.False(State().Bool("on"));

        // A chat without the tools cannot offer choices, so the button still turns the mode on.
        await vm.AskProactiveAsync();
        vm.OnResponseFinished(true, "");
        Assert.True(vm.Watching);
        vm.StopWatching();
        // Pressing the button again cancels the choices.
        await vm.AskProactiveAsync();
        Ask(CodexPresentation.ChoicesTool, "One\nTwo");
        vm.OnResponseFinished(true, "");
        vm.ToggleProactiveCommand.Execute(null);
        Assert.Empty(vm.ProactiveChoices);
        Assert.False(vm.Watching);

        // Codex forgets to start after the answer.
        await vm.AskProactiveAsync();
        Ask(CodexPresentation.ChoicesTool, "One\nTwo");
        vm.OnResponseFinished(true, "");
        vm.ProactiveChoices[1].Pick.Execute(null);
        while (!vm.IsReplyPending) await Task.Delay(10, timeout.Token);
        vm.OnResponseFinished(true, "");
        Assert.Contains("Two", State().Str("focus"));
        vm.StopWatching();
        // Another question instead of a choice starts nothing, unless Codex takes it as an answer.
        await vm.AskProactiveAsync();
        Ask(CodexPresentation.ChoicesTool, "One\nTwo");
        vm.OnResponseFinished(true, "");
        await vm.SendKeepingDraftAsync("What is the capital of France?");
        vm.OnResponseFinished(true, "");
        Assert.False(vm.Watching);
        // "Never mind" is an answer too.
        await vm.AskProactiveAsync();
        Ask(CodexPresentation.ChoicesTool, "One\nTwo");
        vm.OnResponseFinished(true, "");
        await vm.SendKeepingDraftAsync("Never mind");
        Ask("stop_proactive", "Not wanted");
        vm.OnResponseFinished(true, "");
        Assert.False(vm.Watching);

        Ask("start_proactive", "Warn me about low health");
        Assert.True(vm.Watching);
        Assert.Equal("Warn me about low health", State().Str("focus"));
        Ask("start_proactive", "Watch the timer");
        Assert.Equal("Watch the timer", State().Str("focus"));
        Ask("stop_proactive", "Done");
        Assert.False(vm.Watching);
        // Already off, so it must not start.
        Ask("stop_proactive", "Done");
        Assert.False(vm.Watching);

        Ask(CodexPresentation.NotesTool, "- Only boss fights\n- No spoilers");
        Assert.Equal("- Only boss fights\n- No spoilers", host.Settings.ProactiveNotes);
        Assert.Equal(host.Settings.ProactiveNotes, State().Str("notes"));
        host.Settings.LearnPreferences = false;
        Ask(CodexPresentation.NotesTool, "Changed while learning is off");
        Assert.Contains("No spoilers", vm.ProactiveNotes);
        host.Settings.LearnPreferences = true;
        Ask(CodexPresentation.NotesTool, "none");
        Assert.Empty(vm.ProactiveNotes);
    });

    [Fact]
    public Task ChecksPauseWhileTheUserIsAway() => Run(async (_, vm, fixture) =>
    {
        var idle = TimeSpan.FromMinutes(3);
        vm.IdleTime = () => idle;
        vm.StartProactive("");
        await Task.Delay(1500);
        Assert.Equal(0, fixture.Count);
        Assert.Contains("waiting", vm.WatchStatus);
        idle = TimeSpan.Zero;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.Count == 0) await Task.Delay(20, timeout.Token);
        Assert.Contains("Synthetic", vm.WatchStatus);
        vm.StopWatching();
    });

    private sealed class HintReader : ICodexReadAloud
    {
        public readonly TaskCompletionSource<string> Heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel) => throw new NotSupportedException();
        public string? ReadLines(System.Threading.Channels.ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
            Action<string, double> progress, CancellationToken cancel)
        {
            started();
            var text = "";
            while (lines.WaitToReadAsync(cancel).AsTask().GetAwaiter().GetResult())
                while (lines.TryRead(out var line)) text += line;
            Heard.SetResult(text);
            return "The voice failed.";
        }
    }

    [Fact]
    public Task HintsUseTheCodexVoiceAndDismissedOnesAreRemembered() => Run(async (host, vm, _) =>
    {
        var reader = new HintReader();
        host.Settings.PlayingBackend = "codex";
        host.ApplyVoiceSettings();
        host.Voice.SetSynthesizer(null, reader);
        vm.ReplyText = "Earlier answer";
        vm.ShowHint("Dodge left.");
        Assert.True(vm.NeedsAttention);
        Assert.Equal("Dodge left.", await reader.Heard.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (host.Voice.IsPlaying || vm.IsReading) await Task.Delay(10, timeout.Token);
        // The hint stays on screen, so a voice failure needs no error. The answer keeps its own text.
        Assert.False(vm.StatusIsError);
        Assert.Equal("Dodge left.", vm.WatchAlert);
        Assert.Equal("Earlier answer", vm.ReplyText);
        vm.DismissAlertCommand.Execute(null);
        Assert.Empty(vm.WatchAlert);
        var state = ((CodexAppServerBackend)host.Chat).ProactiveState!();
        Assert.True(Assert.Single(JsonDocument.Parse(state).RootElement.Items("recent_hints")).Bool("dismissed"));
    });

    [SkippableFact]
    public async Task SyntheticWindowNotifiesThroughCodexAndStopsAtBudget()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_OBSERVER") != "1");
        await Run(async (host, vm, fixture) =>
        {
            host.Settings.DeveloperMode = true;
            vm.CheckBudget = 1;
            vm.StartProactive("If this image is red, notify me using the single word ALERT. Otherwise stay silent.");
            Assert.True(vm.Watching);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (vm.Watching) await Task.Delay(100, timeout.Token);
            Assert.Contains("ALERT", vm.WatchAlert);
            while (Directory.GetFiles(AppPaths.LogDirectory, "*.json", SearchOption.AllDirectories).Length == 0) await Task.Delay(50, timeout.Token);
            var saved = JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(AppPaths.ProactiveTraceDirectory, "*.json")))).RootElement;
            Assert.StartsWith("hint shown", saved.Str("outcome"));
            Assert.NotEmpty(saved.Str("reason"));
            Assert.Single(Directory.GetFiles(AppPaths.ProactiveTraceDirectory, "*.png"));
            Assert.Equal(3, fixture.Count);
            Assert.Empty(vm.History);
            Assert.Empty(vm.ReplyText);
            Assert.False(vm.IsReading);
        });
    }
    [Fact]
    public Task AReplyFromBeforeTheRestartIsFollowedOrOffered() => Run(async (host, vm, _) =>
    {
        vm.History.Clear();
        vm.Prompt = "Question";
        vm.ReplyText = "Half";
        vm.OnReplyRecovered("another chat", RecoveredReply.Interrupted, null);
        Assert.False(vm.CanContinue);

        vm.OnReplyRecovered("s", RecoveredReply.Following, null);
        Assert.True(vm.IsReplyPending);
        Assert.Equal(("Question", ""), (vm.Prompt, vm.ReplyText));
        Assert.Empty(vm.History);
        vm.ReplyText = "Whole";
        vm.OnResponseFinished(true, "");
        Assert.False(vm.IsReplyPending);

        // A queued message is not in the history yet.
        vm.OnReplyRecovered("s", RecoveredReply.Following, new ChatMessage("user", "Next question"));
        Assert.Equal("Next question", vm.Prompt);
        Assert.Equal(["Question", "Whole"], vm.History.Select(m => m.Text));
        vm.OnResponseFinished(false, "Stopped");

        vm.OnReplyRecovered("s", RecoveredReply.Finished, null);
        Assert.False(vm.CanContinue || vm.IsReplyPending);
        Assert.NotEqual("", vm.ChatNotice);

        vm.OnReplyRecovered("s", RecoveredReply.Interrupted, null);
        Assert.True(vm.CanContinue);
        Assert.False(vm.IsReplyPending);
        vm.ContinueReplyCommand.Execute(null);
        Assert.False(vm.CanContinue);
        Assert.True(vm.IsReplyPending);
        Assert.Equal("Continue the interrupted reply", vm.Prompt);
        var shown = vm.History.Count;
        vm.ContinueReplyCommand.Execute(null);
        Assert.Equal(shown, vm.History.Count);
        await Task.CompletedTask;
    });

    [Fact]
    public Task ADailyRefreshWaitsForRepliesFollowUpsAndDrafts() => Run((host, vm, _) =>
    {
        var chat = (CodexAppServerBackend)host.Chat;
        Assert.False(vm.IsIdle); // The last reply may still have to be recovered.
        chat.IsConnecting = false;
        Assert.True(vm.IsIdle);
        void Busy(Action start, Action end)
        {
            start();
            Assert.False(vm.IsIdle);
            end();
            Assert.True(vm.IsIdle);
        }
        Busy(() => vm.IsReplyPending = true, () => vm.IsReplyPending = false);
        Busy(() => vm.IsReading = true, () => vm.IsReading = false);
        Busy(() => vm.FollowUp = new ChatRequest("s", "Next", []), () => vm.FollowUp = null);
        Busy(() => vm.FreeMicHearing = true, () => vm.FreeMicHearing = false);
        Busy(() => vm.ComposerText = "Draft", () => vm.ComposerText = "");
        Busy(() => vm.PendingAudio = [1], () => vm.PendingAudio = null);
        Busy(() => vm.HasToolRequest = true, () => vm.HasToolRequest = false);
        return Task.CompletedTask;
    });

    [Fact]
    public Task LongSpeechIsSentOnceAndAnUncheckedRecordingWaitsForTheUser() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var microphone = await StartFreeMicAsync(host, vm);
        microphone.Speak(47);
        microphone.Pause(3.3);
        await Until(() => vm.IsReplyPending);
        Assert.Null(vm.PendingAudio);
        Assert.Empty(vm.History);
        vm.OnResponseFinished(true, "");
        await Task.Delay(300);
        Assert.False(vm.IsReplyPending);

        microphone.Speak(1);
        await Until(() => vm.FreeMicHearing);
        vm.OnUtteranceAccepted(new Utterance(2, "", [1, 2], Unchecked: true));
        Assert.Equal([1, 2], vm.PendingAudio);
        Assert.True(vm.FreeMicOn);
        Assert.False(vm.IsReplyPending);
        microphone.Pause();
        await Until(() => !host.Platform.Audio.Paused);
    });

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    private static async Task<SyntheticMicrophone> StartFreeMicAsync(AppHost host, OverlayViewModel vm)
    {
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        ((Hotkeys)host.Platform.Hotkeys).Tap(HotkeyAction.ToggleFreeMic);
        await Until(() => vm.FreeMicOn && microphone.Samples != null);
        return microphone;
    }

    [Fact]
    public Task TheResultOfATaskWaitsForTheReplyAndKeepsTheDraft() => Run(async (host, vm, _) =>
    {
        var folder = Directory.CreateTempSubdirectory("liveai-report-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "agent-tasks.json"), JsonSerializer.Serialize(new[]
            {
                new AgentTasks.Saved("t1", "chat", "client", DateTime.UtcNow, false)
            }));
            host.Agents = new AgentTasks(_ => throw new CodexAppServerException("No Codex here"), folder.FullName);
            host.Agents.Start();
            await Until(() => host.Agents.NextReport() != null);
            vm.IsReplyPending = true;
            vm.ReplyText = "Partial";
            vm.ComposerText = "My draft";
            vm.DeliverReport();
            Assert.Equal("", vm.Prompt);
            vm.OnResponseFinished(true, "");
            await Until(() => vm.Prompt.Length > 0);
            Assert.DoesNotContain("liveai_report", vm.Prompt);
            Assert.Contains(vm.History, m => m.Text == "Partial");
            Assert.Equal("My draft", vm.ComposerText);
            Assert.True(vm.IsReplyPending);
            Assert.Equal((true, true, false), (vm.PromptIsReport, vm.ShowPromptReport, vm.ShowPromptBubble));
            Assert.StartsWith("LiveAI task notification\n", vm.SubtitlePrompt);
            Assert.DoesNotContain(vm.History, m => m.IsReport);
        }
        finally { folder.Delete(recursive: true); }
    });

    [Fact]
    public Task SpeechWaitsForAReplyThatCannotTakeItInsteadOfStoppingIt() => Run(async (host, vm, fixture) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        vm.ReplyText = "Partial";
        vm.IsReplyPending = true;
        // A cough while Codex writes.
        microphone.Speak(0.2);
        microphone.Pause(0.2);
        await Until(() => vm.FreeMicHearing);
        Assert.True(host.Platform.Audio.Paused);
        microphone.Pause();
        await Until(() => !vm.FreeMicHearing);
        Assert.False(host.Platform.Audio.Paused);
        Assert.Null(vm.FollowUp);
        Assert.True(vm.IsReplyPending);

        microphone.Speak(1);
        microphone.Pause(0.2);
        await Until(() => vm.FreeMicHearing);
        Assert.Null(vm.FollowUp);
        vm.ComposerText = "My draft";
        microphone.Pause();
        // No task runs in this process, so the message cannot join one.
        await Until(() => vm.ChatNotice.Length > 0);
        Assert.Null(vm.FollowUp);
        Assert.True(vm.IsReplyPending);
        Assert.False(vm.QuittingStopsTask);
        Assert.Equal("Partial", vm.ReplyText);
        Assert.Equal("", vm.Prompt);
        vm.OnResponseFinished(true, "");
        await Until(() => vm.Prompt.Length > 0);
        // Messages carry no pictures; automatic screenshots are kept for Codex to fetch.
        Assert.Empty(vm.PromptPictures);
        Assert.Contains(vm.History, m => m.Text == "Partial");
        Assert.Equal("My draft", vm.ComposerText);
        Assert.False(host.Platform.Audio.Paused);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task SpeechCarriesWhatTheUserHeardWhenTheyBeganToSpeak(bool freeMic, bool otherChat) => Run(async (host, vm, _) =>
    {
        host.Settings.PlayingBackend = "codex";
        host.Settings.SttBackend = "codex";
        host.ApplyVoiceSettings();
        var reader = new PacedReader();
        host.Voice.SetSynthesizer(null, reader);
        const string text = "The first part is done. Claude has not tested the second part.";
        host.Voice.ReadCodexLine(text, answer: true);
        await reader.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reader.Progress(text, 30.0 / text.Length);
        if (otherChat) vm.Session = new ChatSession("other", CodexAppServerBackend.Id);
        vm.IsReplyPending = true;
        if (freeMic)
        {
            var microphone = await StartFreeMicAsync(host, vm);
            microphone.Speak(1);
            await Until(() => host.Platform.Audio.Paused);
            microphone.Pause();
        }
        else
        {
            var hotkeys = (Hotkeys)host.Platform.Hotkeys;
            hotkeys.Press();
            await Until(() => vm.IsListening);
            Assert.True(host.Platform.Audio.Paused);
            await Task.Delay(550);
            hotkeys.Release();
        }
        // No task runs in this process, so the message waits here.
        await Until(() => vm.WaitingMessages.Any());
        var message = vm.WaitingMessages.Single();
        Assert.Equal("", message.Text);
        Assert.NotNull(message.OggOpus);
        if (otherChat) { Assert.Null(message.Heard); return; }
        Assert.Contains("The first part is done.", message.Heard);
        Assert.Contains("\"Claude\"", message.Heard);
        Assert.DoesNotContain("has not tested", message.Heard);
        vm.OnResponseFinished(true, "");
        await Until(() => vm.Prompt.Length > 0);
        Assert.DoesNotContain("first part", vm.Prompt);
    });

    [Fact]
    public Task AutomaticScreenshotsAreOnByDefaultAndTurningThemOffStays() => Run(async (host, vm, _) =>
    {
        // A fresh settings folder: the switch is on.
        Assert.True(host.Settings.AutoScreenshots);
        Assert.True(vm.AutoScreenshots);
        Assert.Contains("are on", vm.AutoScreenshotsTip);
        vm.AutoScreenshots = false;
        Assert.Contains("are off", vm.AutoScreenshotsTip);
        // Saved: the next start reads it back, and another overlay shows it.
        host.Store.SaveNow();
        Assert.False(new SettingsStore(AppPaths.ConfigFile).Settings.AutoScreenshots);
        Assert.False(new OverlayViewModel(host).AutoScreenshots);
        vm.AutoScreenshots = true;
        host.Store.SaveNow();
        Assert.True(new SettingsStore(AppPaths.ConfigFile).Settings.AutoScreenshots);
        await Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TurnedOffSpeechTakesAndSendsNoPictures(bool freeMic) => Run(async (host, vm, fixture) =>
    {
        fixture.Screen = new CaptureSource("display:1", CaptureKind.Display, "Whole screen", 2);
        fixture.Foreground = fixture.Window;
        host.Settings.SttBackend = "codex";
        vm.AutoScreenshots = false;
        vm.IsReplyPending = true;
        if (freeMic)
        {
            var microphone = await StartFreeMicAsync(host, vm);
            for (var i = 0; i < 6; i++)
            {
                microphone.Speak(0.25);
                await Task.Delay(250);
            }
            microphone.Pause();
        }
        else
        {
            var hotkeys = (Hotkeys)host.Platform.Hotkeys;
            hotkeys.Press();
            await Until(() => vm.IsListening);
            await Task.Delay(1500);
            hotkeys.Release();
        }
        await Until(() => vm.WaitingMessages.Any());
        var message = vm.WaitingMessages.Single();
        Assert.Empty(message.Pictures);
        Assert.Null(message.Snapshots);
        Assert.Empty(vm.Snapshots.Of(1));
        Assert.Null(fixture.Shot);
        Assert.Equal(0, fixture.Count);
        // The agent's tools refuse too.
        foreach (var tool in new[] { SnapshotTools.List, SnapshotTools.Capture })
        {
            var result = await ((ISnapshotTools)vm.Snapshots).CallAsync(tool, JsonDocument.Parse("{}").RootElement, CancellationToken.None);
            Assert.Contains("turned automatic screenshots off", result.Text);
            Assert.Null(result.Image);
        }
    });

    [Fact]
    public Task TurningThemOffWhileSpeakingStopsThePictures() => Run(async (host, vm, fixture) =>
    {
        fixture.Foreground = fixture.Window;
        host.Settings.SttBackend = "codex";
        vm.IsReplyPending = true;
        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        hotkeys.Press();
        await Until(() => vm.IsListening);
        await Until(() => vm.Snapshots.Of(1).Count > 0);
        vm.AutoScreenshots = false;
        Assert.Empty(vm.Snapshots.Of(1));
        await Task.Delay(1300);
        Assert.Empty(vm.Snapshots.Of(1));
        hotkeys.Release();
        await Until(() => vm.WaitingMessages.Any());
        Assert.Null(vm.WaitingMessages.Single().Snapshots);
    });

    [Fact]
    public Task OnlyTheTalkAndFreeMicShortcutsAreRegistered() => Run(async (host, vm, _) =>
    {
        Assert.Equal([HotkeyAction.HoldToTalk, HotkeyAction.ToggleFreeMic], Enum.GetValues<HotkeyAction>());
        var bindings = host.HotkeyBindings();
        Assert.Equal(2, bindings.Count);
        Assert.Equal("Right Alt", bindings[HotkeyAction.HoldToTalk]);
        Assert.Equal("Right Ctrl", bindings[HotkeyAction.ToggleFreeMic]);
        Assert.DoesNotContain(bindings.Values, key => key is "Right Shift" or "Pause");

        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        hotkeys.Press();
        await Until(() => vm.IsListening);
        hotkeys.Release();
        await Until(() => !vm.IsListening);
        hotkeys.Tap(HotkeyAction.ToggleFreeMic);
        await Until(() => vm.FreeMicOn);
        hotkeys.Tap(HotkeyAction.ToggleFreeMic);
        await Until(() => !vm.FreeMicOn);
    });

    [Fact]
    public async Task AnOlderConfigRegistersOnlyTheTwoShortcuts()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-test-");
        try
        {
            var file = Path.Combine(folder.FullName, "config.json");
            await File.WriteAllTextAsync(file, """
                { "hotkey_hold": "Right Alt", "hotkey_hold_without_screenshot": "F8", "hotkey_add_screenshot": "Right Shift",
                  "hotkey_proactive": "Pause", "hotkey_free_mic": "F9", "capture_source": "auto", "check_updates": false }
                """);
            var store = new SettingsStore(file);
            var hotkeys = new Hotkeys();
            await desktop.Session.Dispatch(async () =>
            {
                await using var host = new AppHost(WindowsDesktop.CreateServices() with { Hotkeys = hotkeys }, store);
                var bindings = host.HotkeyBindings();
                Assert.Equal(new Dictionary<HotkeyAction, string> { [HotkeyAction.HoldToTalk] = "F8", [HotkeyAction.ToggleFreeMic] = "F9" }, bindings);
                Assert.True(host.Settings.AutoScreenshots);
                return true;
            }, CancellationToken.None);
        }
        finally { folder.Delete(true); }
    }

    private static void AddTheme()
    {
        if (Application.Current!.Styles.OfType<Fluent2Theme>().Any()) return;
        Application.Current.Styles.Add(new Fluent2Theme());
        Application.Current.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://LiveAI/"))
            { Source = new Uri("avares://LiveAI/Styles/Theme.axaml") });
    }

    /// <summary>The real overlay: one switch, no pickers, and only the two shortcuts on show.</summary>
    [Fact]
    public Task TheOverlayHasOneScreenshotSwitchAndTwoShortcuts() => Run(async (host, vm, _) =>
    {
        AddTheme();
        host.Store.Update(s => s.FreeMic = false);
        var window = new LiveAI.App.Views.OverlayWindow(host, vm) { KeepPosition = true };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
            Assert.Null(window.FindControl<ComboBox>("SourcePicker"));
            Assert.Null(window.FindControl<ComboBox>("PinPicker"));
            var toggle = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AutoScreenshotsSwitch")!;
            Assert.True(toggle.IsChecked);
            Assert.Equal("Right Alt", window.FindControl<TextBlock>("TalkKey")!.Text);
            Assert.Equal("Right Ctrl", window.FindControl<TextBlock>("FreeMicKey")!.Text);
            toggle.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.Settings.AutoScreenshots);
            Assert.False(vm.AutoScreenshots);
            vm.AutoScreenshots = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(toggle.IsChecked);
            // A changed key shows at once.
            host.Store.Update(s => s.HotkeyTalk = "F8");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
            Assert.Equal("F8", window.FindControl<TextBlock>("TalkKey")!.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AutoFreeMicKeepsPicturesFromTheStartOfSpeechAndSendsNone() => Run(async (host, vm, fixture) =>
    {
        fixture.Screen = new CaptureSource("display:1", CaptureKind.Display, "Whole screen", 2);
        fixture.Foreground = fixture.Window;
        host.Settings.SttBackend = "codex";
        Assert.True(vm.AutoScreenshots);
        vm.IsReplyPending = true;
        var microphone = await StartFreeMicAsync(host, vm);
        // Speech of about two and a half seconds, as it comes from a microphone.
        for (var i = 0; i < 10; i++)
        {
            microphone.Speak(0.25);
            await Task.Delay(250);
        }
        microphone.Pause();
        await Until(() => vm.WaitingMessages.Any());
        var message = vm.WaitingMessages.Single();
        Assert.Empty(message.Pictures);
        Assert.Contains("utterance 1", message.Snapshots);
        var pictures = vm.Snapshots.Of(1);
        var onset = pictures.Where(p => p.Set == 0).ToList();
        Assert.Equal(["foreground", "screen"], onset.Select(p => p.View));
        Assert.Equal("Synthetic", onset[0].Title);
        Assert.Contains(pictures, p => p.Set >= 2);
        // Nothing more after the speech ended.
        var count = vm.Snapshots.Of(1).Count;
        await Task.Delay(1500);
        Assert.Equal(count, vm.Snapshots.Of(1).Count);
    });

    [Fact]
    public Task AutoHoldToTalkKeepsTheWindowFromTheStartOfSpeech() => Run(async (host, vm, fixture) =>
    {
        fixture.Screen = new CaptureSource("display:1", CaptureKind.Display, "Whole screen", 2);
        fixture.Foreground = fixture.Window;
        host.Settings.SttBackend = "codex";
        Assert.True(vm.AutoScreenshots);
        vm.IsReplyPending = true;
        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        hotkeys.Press();
        await Until(() => vm.IsListening);
        await Task.Delay(300);
        // The user switches to another window while speaking.
        fixture.Foreground = new CaptureSource("other", CaptureKind.Window, "Other", 5);
        await Task.Delay(1300);
        hotkeys.Release();
        await Until(() => vm.WaitingMessages.Any());
        var message = vm.WaitingMessages.Single();
        Assert.Empty(message.Pictures);
        Assert.NotNull(message.Snapshots);
        var front = vm.Snapshots.Of(1).Where(p => p.View == "foreground").ToList();
        Assert.Equal("Synthetic", front[0].Title);
        Assert.Equal("Other", front[^1].Title);
        Assert.Equal(TimeSpan.FromSeconds(1), front[1].Offset);
        var count = vm.Snapshots.Of(1).Count;
        await Task.Delay(1500);
        Assert.Equal(count, vm.Snapshots.Of(1).Count);
    });

    [Fact]
    public Task AnIgnoredMessageLeavesTheScreenAtOnce() => Run(async (_, vm, _) =>
    {
        await vm.SendKeepingDraftAsync("the of seven", freeMic: true);
        Assert.Equal("the of seven", vm.Prompt);
        vm.OnUtteranceIgnored();
        Assert.Empty(vm.Prompt);
        vm.OnResponseFinished(true, "");
        Assert.Empty(vm.Prompt);
        Assert.Empty(vm.History);
        Assert.False(vm.HasConversation);
        // A typed question stays.
        await vm.SendKeepingDraftAsync("What now?");
        vm.OnUtteranceIgnored();
        Assert.Equal("What now?", vm.Prompt);
    });

    [Fact]
    public Task TextTypedWhileASpokenMessageIsSentStays() => Run(async (_, vm, _) =>
    {
        vm.ComposerText = "Old draft";
        await vm.SendKeepingDraftAsync("Spoken");
        Assert.Equal("Old draft", vm.ComposerText);
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Prompt)) vm.ComposerText = "Typed meanwhile"; };
        vm.IsReplyPending = false;
        await vm.SendKeepingDraftAsync("Spoken again");
        Assert.Equal("Typed meanwhile", vm.ComposerText);
    });

    [Fact]
    public Task FreeMicStartsAsTheUserLeftIt() => Run(async (host, vm, _) =>
    {
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        Assert.True(host.Settings.FreeMic);
        Assert.Contains(host.Settings.HotkeyTalk, vm.ComposerHint);
        vm.StartSavedFreeMic();
        await Until(() => microphone.Samples != null);
        Assert.True(vm.SpeakFreely);
        Assert.Equal("Ask anything · just speak", vm.ComposerHint);

        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        hotkeys.Tap(HotkeyAction.ToggleFreeMic);
        await Until(() => !vm.FreeMicOn);
        Assert.False(host.Settings.FreeMic);
        Assert.Contains(host.Settings.HotkeyTalk, vm.ComposerHint);
        vm.StartSavedFreeMic();
        Assert.False(vm.FreeMicOn);

        // An error is not the user's choice.
        await StartFreeMicAsync(host, vm);
        microphone.Broken!();
        await Until(() => !vm.FreeMicOn);
        Assert.True(host.Settings.FreeMic);
    });

    [Fact]
    public Task FreeMicClosesTheMicrophoneWhileNobodyIsThere() => Run(async (host, vm, _) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        foreach (var hidden in new[] { true, false })
        {
            void Leave(bool away)
            {
                if (hidden) { vm.OverlayShown = !away; return; }
                vm.FreeMicIdleLimit = away ? TimeSpan.Zero : TimeSpan.FromMinutes(10);
                vm.CheckFreeMicAway();
            }
            microphone.Samples = null;
            Leave(true);
            Assert.True(vm.FreeMicOn && vm.FreeMicWaiting && !vm.SpeakFreely);
            await Task.Delay(100);
            Assert.Null(microphone.Samples);
            Leave(false);
            await Until(() => microphone.Samples != null);
            Assert.True(vm.SpeakFreely);
        }
    });

    [Fact]
    public Task HoldToTalkComesFirstAndFreeMicContinuesAfterIt() => Run(async (host, vm, _) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        microphone.Speak(1);
        await Until(() => vm.FreeMicHearing);
        microphone.Samples = null;
        vm.ToggleDictationCommand.Execute(null);
        Assert.False(vm.FreeMicHearing);
        Assert.True(host.Platform.Audio.Paused);
        await Until(() => vm.IsListening);
        Assert.Null(microphone.Samples);
        vm.ToggleDictationCommand.Execute(null);
        await Until(() => microphone.Samples != null);
        Assert.True(vm.FreeMicOn);
        Assert.Equal("", vm.Prompt);

        microphone.Broken!();
        await Until(() => !vm.FreeMicOn);
        Assert.True(vm.StatusIsError);
        Assert.Equal("", vm.FreeMicStatus);
    });
}
