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
using SkiaSharp;

namespace LiveAI.App.Tests;

[Collection("Avalonia")]
public class CompanionOverlayTests(ChatTranscriptTests.Desktop desktop) : IClassFixture<ChatTranscriptTests.Desktop>
{
    private sealed class Synthetic : IScreenCapture, IWindowCapture
    {
        public readonly CaptureSource Window = new("test", CaptureKind.Window, "Synthetic", 1);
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

        public byte[] CaptureWebp(CaptureSource source, bool includeCursor) => throw new NotSupportedException();
        public CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded) => null;
        public IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded) => [Window];
    }

    private sealed class Hotkeys : IHotkeyService
    {
        public event Action<HotkeyAction>? Pressed;
        public event Action<HotkeyAction>? Released;
        public void Press() => Pressed?.Invoke(HotkeyAction.HoldWithoutScreenshot);
        public void Release() => Released?.Invoke(HotkeyAction.HoldWithoutScreenshot);
        public void Start() { }
        public void Stop() { }
        public void SetBindings(IReadOnlyDictionary<HotkeyAction, string> bindings) { }
        public bool IsValidKey(string keyName) => true;
        public void Dispose() { }
    }

    private sealed class SyntheticMicrophone : IMicrophone, IMicrophoneRecording
    {
        public string DeviceName => "Synthetic";
        public float Peak => 0.25f;
        public IReadOnlyList<string> InputDevices() => [DeviceName];
        public IMicrophoneRecording Start(string deviceName) => this;
        public float[] Stop() => Enumerable.Range(0, 16_000).Select(i => 0.25f * MathF.Sin(0.15f * i)).ToArray();
        public void Dispose() { }
    }

    private Task Run(Func<AppHost, OverlayViewModel, Synthetic, Task> test) =>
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
                await using var host = new AppHost(WindowsDesktop.CreateServices() with { Capture = fixture, Microphone = new SyntheticMicrophone(), Hotkeys = new Hotkeys() }, store);
                var vm = new OverlayViewModel(host)
                {
                    Session = new ChatSession("s", CodexAppServerBackend.Id, IsManaged: true),
                    SelectedCaptureSource = fixture.Window,
                    WatchGoal = "If this image is red, notify me using the single word ALERT. Otherwise stay silent."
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
        vm.StartWatchingCommand.Execute(null);
        Assert.True(vm.Watching);
        Assert.Equal("image", (await Call("capture_screen", new { })).Items("content").Last().Str("type"));
        vm.PauseWatchingCommand.Execute(null);
        Assert.True(vm.Paused);
        Assert.True((await Call("capture_screen", new { })).Prop("isError").GetBoolean());
        Assert.Equal(1, fixture.Count);
        vm.StopWatching();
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
        vm.SelectedCaptureSource = new CaptureSource("display:1", CaptureKind.Display, "Display", 2);
        vm.StartWatchingCommand.Execute(null);
        Assert.False(vm.Watching);
        vm.SelectedCaptureSource = fixture.Window;
        vm.StartWatchingCommand.Execute(null);
        vm.RefreshCaptureSources();
        Assert.True(vm.Watching);
        vm.IsReplyPending = true;
        await Task.Delay(1500);
        Assert.Equal(0, fixture.Count);
        vm.IsReplyPending = false;
        vm.SelectedCaptureSource = null;
        Assert.False(vm.Watching);
        Assert.Empty(vm.WatchAlert);
        Assert.False(vm.Paused);
    });

    [SkippableFact]
    public async Task SyntheticWindowNotifiesThroughCodexAndStopsAtBudget()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_OBSERVER") != "1");
        await Run(async (_, vm, fixture) =>
        {
            vm.WatchBudget = 1;
            vm.StartWatchingCommand.Execute(null);
            Assert.True(vm.Watching);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (vm.Watching) await Task.Delay(100, timeout.Token);
            Assert.Contains("ALERT", vm.WatchAlert);
            Assert.Equal(3, fixture.Count);
            Assert.Empty(vm.History);
            Assert.Empty(vm.ReplyText);
            Assert.False(vm.IsReading);
        });
    }
}
