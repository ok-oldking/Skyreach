using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Skyreach.App.Tests;

/// <summary>The setup wizard: nothing starts before the user agrees, and the spoken question goes through the main chat.</summary>
public partial class CompanionOverlayTests
{
    private static AgentSetup Found(AgentReadiness readiness) => new("Test CLI", "test login", "https://example.org/", _ => Task.FromResult(readiness));

    private static void GoToTest(SetupViewModel setup)
    {
        setup.NextCommand.Execute(null);
        Assert.Equal(SetupStep.Permissions, setup.Step);
        setup.NextCommand.Execute(null);
        Assert.Equal(SetupStep.Voice, setup.Step);
        setup.NextCommand.Execute(null);
        Assert.Equal(SetupStep.Test, setup.Step);
    }

    [Fact]
    public Task TheFirstRunWaitsForTheUsersAgreementAndEndsWhenTheAgentHasTheQuestion()
    {
        var chat = new SkilledChat();
        var provider = Fake(chat) with { Setup = Found(AgentReadiness.Ready) };
        return Run(async (host, vm, _) =>
        {
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            host.Settings.SttBackend = "codex";
            var setup = new SetupViewModel(host, vm, [provider]);
            var finished = 0;
            setup.Finished += () => { finished++; setup.Detach(); };
            await setup.CheckAgentsAsync();
            Assert.True(setup.Agents[0].IsReady);
            setup.NextCommand.Execute(null);

            vm.OverlayShown = false;
            // Choosing changes nothing yet.
            (setup.Screenshots, setup.PcControl, setup.LearnPreferences) = (false, false, false);
            await Task.Delay(100);
            Assert.True(host.Settings is { AutoScreenshots: true, PcControl: true, AgentTasks: true, LearnPreferences: true, SetupCompleted: false });
            Assert.False(setup.HasAgreed || vm.FreeMicOn);
            Assert.Empty(microphone.Opened);
            Assert.True(setup.ShowQuitHint);

            setup.NextCommand.Execute(null);
            Assert.True(host.Settings is { AutoScreenshots: false, PcControl: false, AgentTasks: true, LearnPreferences: false, FreeMic: true });
            Assert.Null(chat.Desktop);
            Assert.NotNull(chat.Agents);
            Assert.True(setup.HasAgreed && setup.OnVoice && !setup.ShowQuitHint);
            // On the voice page the microphone is still closed, also for the talk key.
            ((Hotkeys)host.Platform.Hotkeys).Press();
            ((Hotkeys)host.Platform.Hotkeys).Release();
            await Task.Delay(100);
            Assert.False(vm.FreeMicOn || vm.IsDictating);
            Assert.Empty(microphone.Opened);
            setup.NextCommand.Execute(null);
            Assert.True(setup.OnTest);
            // Free mic listens at once, although the overlay is still hidden. Its key does not turn it off here.
            Assert.True(setup.ListensFreely && !setup.HoldsToTalk && !setup.HasTalkKey && !setup.CanListenAgain);
            await Until(() => vm.SpeakFreely && microphone.Samples != null);
            ((Hotkeys)host.Platform.Hotkeys).Tap(HotkeyAction.ToggleFreeMic);
            Assert.True(vm.FreeMicOn && host.Settings.FreeMic);
            Assert.Equal("Free mic · listening", setup.TestStatus);
            Assert.Empty(chat.Sent);

            // A message that nobody spoke here does not end the setup.
            vm.ComposerText = "Typed";
            vm.SendCommand.Execute(null);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(0, finished);

            // Nothing to press: the user speaks, sees it, and pauses.
            microphone.Pause(0.5);
            await Until(() => setup.Levels[^1] == 0);
            Assert.False(setup.MicHeard);
            microphone.Speak(1);
            await Until(() => setup.MicHeard && setup.Levels[^1] > 0.5);
            Assert.Equal("Free mic · hearing you…", setup.TestStatus);
            microphone.Pause();
            await Until(() => chat.Sent.Count == 2);
            await Until(() => setup.Levels[^1] == 0 && !setup.MicHeard);
            Assert.Contains(setup.Levels, level => level > 0.5);
            // Just the voice of the user. The agent finds out by itself what it can do.
            var asked = chat.Sent[1];
            Assert.NotNull(asked.OggOpus);
            Assert.Equal(("", true, (string?)null), (asked.Text, asked.FreeMic, asked.Snapshots));
            Assert.Equal(0, finished);
            Assert.False(setup.CanTalk);

            chat.Finish();
            await Until(() => finished == 1);
            vm.OverlayShown = true;
            await Until(() => vm.ReplyText == "Done." && !vm.IsReplyPending);
            Assert.True(vm.FreeMicOn);
        }, provider: provider);
    }

    [Fact]
    public Task WithoutFreeMicTheUserHoldsTheirOwnKeyAndSeesTheLevel()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            var keys = (Hotkeys)host.Platform.Hotkeys;
            (host.Settings.SttBackend, host.Settings.HotkeyTalk) = ("codex", "F9");
            // A draft from before is not in the way, and comes back.
            vm.PendingAudio = [1, 2];
            var setup = new SetupViewModel(host, vm, [host.Provider]) { FreeMic = false };
            var finished = 0;
            setup.Finished += () => { finished++; setup.Detach(); };
            // On the first run the keys start with the agreement.
            if (!vm.HasStarted) vm.Start();
            GoToTest(setup);
            Assert.True(setup.HoldsToTalk && setup.HasTalkKey && !setup.ListensFreely && !setup.CanListenAgain);
            Assert.Equal("F9", setup.TalkKey);
            // The level moves before anything is recorded, and nothing is sent.
            await Until(() => microphone.Samples != null);
            microphone.Speak(1);
            await Until(() => setup.MicHeard && setup.Levels[^1] > 0.5);
            Assert.False(vm.FreeMicOn);
            Assert.Empty(chat.Sent);

            for (var i = 1; i <= 2; i++)
            {
                await Until(() => setup.CanTalk);
                keys.Press();
                await Until(() => setup.IsRecording);
                Assert.Contains("release F9", setup.TestStatus);
                // It goes on while the recording has the microphone.
                foreach (var level in new[] { -20.0, -55, -30 })
                {
                    microphone.Level = level;
                    await Until(() => setup.MicLevel == level);
                }
                Assert.True(setup.Levels.Max() - setup.Levels.Min() > 0.5);
                await Task.Delay(400);
                keys.Release();
                await Until(() => chat.Sent.Count == i);
                Assert.False(chat.Sent[^1].FreeMic);
                if (i == 2) break;
                // Not taken: the same key tries again.
                chat.Refuse();
                await Until(() => setup.TestFailed);
                Assert.Null(vm.PendingAudio);
            }
            chat.Finish();
            await Until(() => finished == 1);
            Assert.False(vm.FreeMicOn);
            Assert.Equal([1, 2], vm.PendingAudio);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task FreeMicTriesAgainAfterAnError()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            var setup = new SetupViewModel(host, vm, [host.Provider]);
            var finished = false;
            setup.Finished += () => finished = true;
            GoToTest(setup);
            await Until(() => vm.SpeakFreely && microphone.Samples != null);
            microphone.Speak(1);
            microphone.Pause();
            await Until(() => chat.Sent.Count == 1);
            chat.Refuse();
            await Until(() => setup.TestFailed);
            // It still listens, and what was refused is no draft.
            Assert.True(vm.SpeakFreely && !finished);
            Assert.Equal((null, ""), (vm.PendingAudio, vm.ComposerText));

            vm.StopFreeMic("The microphone was disconnected");
            Assert.True(setup.CanListenAgain && setup.TestFailed);
            microphone.Samples = null;
            setup.ListenAgainCommand.Execute(null);
            Assert.False(setup.CanListenAgain || setup.TestFailed);
            await Until(() => vm.SpeakFreely && microphone.Samples != null);
            microphone.Speak(1);
            microphone.Pause();
            await Until(() => chat.Sent.Count == 2);
            chat.Finish();
            await Until(() => finished);

            // Back to the voice: the microphone closes.
            setup.BackCommand.Execute(null);
            Assert.Equal(SetupStep.Voice, setup.Step);
            Assert.False(vm.FreeMicOn);
            Assert.True(host.Settings.FreeMic);
            setup.Detach();
        }, provider: Fake(chat));
    }

    private sealed class NamedVoice(string id) : ISystemVoice
    {
        public readonly List<string> Said = [];
        public string Id => id;
        public string Language => "en-US";
        public string Device => id;
        public int SampleRate => 100;
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Said.Add(text);
            yield return new float[60];
        }
    }

    [Fact]
    public async Task TheVoiceIsChosenAndTestedBeforeTheMicrophoneOpens()
    {
        var chat = new SkilledChat();
        var (one, two) = (new NamedVoice("one"), new NamedVoice("two"));
        var speakers = new Speakers();
        try { await Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            var setup = new SetupViewModel(host, vm, [host.Provider]);
            setup.NextCommand.Execute(null);
            Assert.Null(setup.Reading);
            setup.NextCommand.Execute(null);
            var reading = setup.Reading!;
            // Nobody reads: there is nothing to test.
            Assert.True(reading.NoAutomaticReading);
            Assert.Equal("Next", setup.NextLabel);

            reading.UseWindowsVoice = true;
            Assert.True(reading.NoAutomaticReading);
            Assert.Equal("windows", host.Settings.ReadingMethod);
            reading.AutomaticReading = true;
            Assert.Equal("windows", host.Settings.PlayingBackend);
            Assert.Equal("Continue without the test", setup.NextLabel);
            Assert.Equal("Press “Test the voice” and listen.", setup.VoiceHint);
            reading.WindowsVoice = reading.WindowsVoices.Single(v => v.Value == "two");
            reading.TestVoiceCommand.Execute(null);
            await Until(() => speakers.Heard.Length > 0);
            Assert.False(reading.VoicePlayed);
            await Until(() => reading.VoicePlayed);
            Assert.Empty(one.Said);
            Assert.Contains("read replies to you", string.Join(" ", two.Said));
            Assert.Equal("Next", setup.NextLabel);
            Assert.StartsWith("Did you hear the voice?", setup.VoiceHint);

            // Another voice has not been heard yet.
            reading.WindowsVoice = reading.WindowsVoices.Single(v => v.Value == "one");
            Assert.False(reading.VoicePlayed);
            // One that still needs its files says so.
            reading.UseAudioCpp = true;
            Assert.False(reading.VoiceStatusOk);
            Assert.StartsWith("This voice is not ready yet.", setup.VoiceHint);
            Assert.Equal("Continue without the test", setup.NextLabel);
            reading.UseWindowsVoice = true;

            // Going on ends the sample, so that the microphone does not hear it.
            reading.TestVoiceCommand.Execute(null);
            var heard = speakers.Heard.Length;
            await Until(() => speakers.Heard.Length > heard);
            Assert.Empty(microphone.Opened);
            setup.NextCommand.Execute(null);
            Assert.True(setup.OnTest);
            await Until(() => speakers.BufferedSeconds == 0);
            Assert.False(reading.VoicePlayed);
            Assert.Equal(("windows", "one"), (host.PlayingBackend, host.Settings.WindowsVoiceId));

            // The choice is still there on the way back, and after the wizard.
            setup.BackCommand.Execute(null);
            Assert.True(setup.OnVoice && setup.Reading!.UseWindowsVoice);
            setup.Detach();
            Assert.Equal("one", host.WindowsVoice!.Id);
            Assert.Empty(chat.Sent);
        }, services => services with { Audio = speakers, SystemVoices = [one, two] }, Fake(chat)); }
        finally { speakers.TurnOff(); }
    }

    [Fact]
    public async Task OnlyACodexPreviewPlayedToItsEndCounts()
    {
        var speakers = new[] { new CodexSpeaker("a", "A", "", new Uri("https://example.org/a.mp3")), new CodexSpeaker("b", "B", "", new Uri("https://example.org/b.mp3")) };
        TaskCompletionSource playing = new();
        var picker = new CodexVoicePicker((_, select, _) => Task.FromResult(new CodexVoiceList(select ?? "a", speakers)), (_, cancel) => playing.Task.WaitAsync(cancel));
        picker.SetActive(true);
        var preview = picker.PreviewCommand.ExecuteAsync(null);
        Assert.True(picker.Previewing && !picker.Played);
        await picker.PreviewCommand.ExecuteAsync(null);
        await preview;
        Assert.False(picker.Previewing || picker.Played);
        preview = picker.PreviewCommand.ExecuteAsync(null);
        playing.SetResult();
        await preview;
        Assert.True(picker.Played);
        picker.Selected = picker.Speakers.Single(s => s.Id == "b");
        Assert.False(picker.Played);
    }

    [Fact]
    public Task AQuestionThatWasNotTakenCanBeSpokenAgain()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            var setup = new SetupViewModel(host, vm, [host.Provider]) { FreeMic = false };
            var finished = false;
            setup.Finished += () => finished = true;
            GoToTest(setup);
            for (var i = 1; i <= 2; i++)
            {
                setup.TalkCommand.Execute(null);
                await Until(() => setup.IsRecording);
                setup.TalkCommand.Execute(null);
                await Until(() => chat.Sent.Count == i);
                if (i == 2) break;
                chat.Refuse();
                await Until(() => setup.TestFailed);
                Assert.Equal(vm.Status, setup.TestStatus);
                Assert.True(setup.CanTalk && !finished);
            }
            chat.Finish();
            await Until(() => finished);

            // Closed in the middle of a sentence: nothing is sent.
            await Until(() => !vm.IsReplyPending);
            setup.TalkCommand.Execute(null);
            await Until(() => setup.IsRecording);
            setup.Detach();
            await Until(() => !vm.IsDictating);
            Assert.Equal(2, chat.Sent.Count);
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData(AgentReadiness.Missing, AgentReadiness.SignedOut, SetupStep.Agent)]
    [InlineData(AgentReadiness.Ready, AgentReadiness.SignedOut, SetupStep.Permissions)]
    [InlineData(AgentReadiness.SignedOut, AgentReadiness.Ready, SetupStep.Permissions)]
    [InlineData(AgentReadiness.Ready, AgentReadiness.Ready, SetupStep.Agent)]
    public Task SingleAgentSetupSkipsOnlyTheChoice(AgentReadiness first, AgentReadiness second, SetupStep expected)
    {
        var one = Fake(new PlainChat()) with { Setup = Found(first) };
        var two = Fake(new PlainChat()) with { Id = "another", App = "codex@work", Setup = Found(second) };
        return Run(async (host, vm, _) =>
        {
            var setup = new SetupViewModel(host, vm, [one, two]);
            await setup.BeginSetupAsync();
            Assert.Equal(expected, setup.Step);
            Assert.False(setup.HasAgreed);
            if (expected == SetupStep.Permissions)
            {
                Assert.Equal(first == AgentReadiness.Ready ? one : two, host.Provider);
                setup.BackCommand.Execute(null);
                Assert.True(setup.OnAgent);
            }
            setup.Detach();
        }, provider: one);
    }

    [Fact]
    public Task TheFirstReadyAgentIsSuggestedUntilTheUserChooses()
    {
        ChatProvider Agent(string id, AgentReadiness readiness) => Fake(new PlainChat()) with { Id = id, Name = id, Setup = Found(readiness) };
        var (one, two, three) = (Agent("one", AgentReadiness.Missing), Agent("two", AgentReadiness.SignedOut), Agent("three", AgentReadiness.Ready));
        return Run(async (host, vm, _) =>
        {
            var setup = new SetupViewModel(host, vm, [one, two, three]);
            Assert.Equal("one", setup.AgentName);
            await setup.CheckAgentsAsync();
            Assert.Equal("three", setup.AgentName);
            Assert.Equal(["Not installed", "Not signed in", "Ready to use"], setup.Agents.Select(a => a.Status));
            Assert.Contains("test login", setup.Agents[1].Help);
            Assert.Equal("", setup.Agents[2].Help);

            // The user's choice stays, ready or not.
            setup.Agents[1].IsSelected = true;
            await setup.CheckAgentsAsync();
            Assert.Equal(["two"], setup.Agents.Where(a => a.IsSelected).Select(a => a.Name));
            Assert.Equal("one", host.Provider.Id);

            vm.IsReplyPending = true;
            setup.NextCommand.Execute(null);
            Assert.True(setup.OnAgent && setup.AgentError.Length > 0);
            vm.IsReplyPending = false;
            setup.NextCommand.Execute(null);
            Assert.Equal(("two", SetupStep.Permissions), (host.Provider.Id, setup.Step));
            setup.Detach();
        }, provider: one);
    }

    [Fact]
    public Task RunningSetupAgainPausesFreeMicAndLeavesTheRestAlone()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.SttBackend = "codex";
            vm.Start();
            await Until(() => vm.FreeMicOn);
            var settings = new SettingsViewModel(host);
            SetupViewModel? setup = null;
            settings.SetupRequested += () => setup = new SetupViewModel(host, vm, [host.Provider]);
            settings.OpenSetupCommand.Execute(null);
            settings.Detach();
            Assert.NotNull(setup);
            Assert.True(setup.HasAgreed && !setup.ShowQuitHint);
            Assert.False(vm.FreeMicOn);
            Assert.True(host.Settings.FreeMic);
            // Closed on the first page: everything goes on as before.
            setup.Detach();
            Assert.True(vm.FreeMicOn);

            setup = new SetupViewModel(host, vm, [host.Provider]) { FreeMic = false };
            GoToTest(setup);
            setup.BackCommand.Execute(null);
            Assert.Equal(SetupStep.Voice, setup.Step);
            setup.BackCommand.Execute(null);
            Assert.Equal(SetupStep.Permissions, setup.Step);
            setup.Detach();
            Assert.False(vm.FreeMicOn || host.Settings.FreeMic);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task AnAgentWithoutHearingAsksForTheSpeechModelFirst()
    {
        var previous = SpeechModels.Root;
        return Run(async (host, vm, _) =>
        {
            SpeechModels.Root = Path.Combine(Skyreach.Core.AppPaths.ConfigDirectory, "no-models");
            try
            {
                var setup = new SetupViewModel(host, vm, [host.Provider]);
                GoToTest(setup);
                Assert.True(setup.NeedsSpeechModel && !setup.CanTalk && !setup.CanListenAgain && !vm.FreeMicOn);
                Assert.Contains("Plain", setup.SpeechModelHelp);
                setup.Detach();
                await Task.CompletedTask;
            }
            finally { SpeechModels.Root = previous; }
        }, provider: Fake(new PlainChat()));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public Task TheWizardShowsEveryPageInBothLanguages(string language) => Run(async (host, vm, _) =>
    {
        Localizer.Instance.SetLanguage(language);
        var setup = new SetupViewModel(host, vm);
        var window = new SetupWindow(setup);
        try
        {
            window.Show();
            foreach (var step in Enum.GetValues<SetupStep>())
            {
                setup.Preview(step, AgentReadiness.Ready, AgentReadiness.SignedOut, AgentReadiness.Missing, AgentReadiness.Unknown);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var shown = window.GetVisualDescendants().Where(v => v.IsEffectivelyVisible).ToArray();
                var texts = shown.OfType<TextBlock>().Select(t => t.Text ?? "").Where(t => t.Length > 0).ToArray();
                Assert.DoesNotContain(texts, t => t.Contains("{0}") || t.Contains("{1}") || t.Contains("{}"));
                // In Chinese, only names stay as they are.
                if (language == "zh") Assert.All(texts, t => Assert.True(t.Any(c => c >= 0x2E80) || t is "Codex" or "Claude Code" or "Antigravity" or "DeepSeek Harness" || t == setup.TalkKey || t == "sherpa-onnx · Kokoro INT8" || t == host.Dictation.InputDevices()[0], t));
                Assert.All(shown.OfType<ToggleSwitch>(), t => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(t))));
                if (step == SetupStep.Agent) Assert.Equal(4, shown.OfType<RadioButton>().Count());
                if (step == SetupStep.Voice)
                {
                    Assert.Single(shown.OfType<ReadingOptions>());
                    Assert.Contains(setup.VoiceHint, texts);
                    Assert.Contains(language == "zh" ? "3 · 朗读" : "3 · Reading aloud", texts);
                }
                if (step == SetupStep.Permissions) Assert.Equal(4, shown.OfType<ToggleSwitch>().Count());
                if (step != SetupStep.Test) continue;
                foreach (var freeMic in new[] { true, false })
                {
                    setup.PreviewTest(freeMic);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    shown = window.GetVisualDescendants().Where(v => v.IsEffectivelyVisible).ToArray();
                    texts = shown.OfType<TextBlock>().Select(t => t.Text ?? "").Where(t => t.Length > 0).ToArray();
                    Assert.Contains(language == "zh" ? "“你可以干什么？”" : "“What can you do?”", texts);
                    Assert.Contains(setup.Instruction, texts);
                    // The key is there only for those who hold it.
                    Assert.Equal(!freeMic, texts.Contains(language == "zh" ? "右 Alt" : "Right Alt"));
                    Assert.Equal("Right Alt", host.Settings.HotkeyTalk);
                    Assert.Equal(!freeMic, shown.Any(v => v is Button { Name: "TalkButton" }));
                    Assert.Single(shown.OfType<LevelWave>());
                    if (language == "zh") Assert.All(texts, t => Assert.True(t.Any(c => c >= 0x2E80) || t == setup.TalkKey || t == host.Dictation.InputDevices()[0], t));
                }
            }
            await Task.CompletedTask;
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
        Assert.False(vm.InSetup);
    });

    /// <summary>
    /// The spoken question goes to a real agent, which gets no hint about the answer. Opt in with SKYREACH_TEST_SETUP=codex, claude or antigravity.
    /// SKYREACH_TEST_SETUP_LANGUAGE=zh asks in Chinese. Without a Windows voice for it, SKYREACH_TEST_SETUP_WAV names a recording (16 kHz, 16 bit, mono).
    /// SKYREACH_TEST_SETUP_FREE_MIC=1 speaks to free mic instead of holding the key.
    /// </summary>
    [SkippableFact]
    public async Task ARealAgentFindsOutWhatItCanDo()
    {
        var app = Environment.GetEnvironmentVariable("SKYREACH_TEST_SETUP");
        Skip.If(string.IsNullOrEmpty(app));
        var provider = ChatProviders.All.Single(p => p.App == app);
        var chinese = Environment.GetEnvironmentVariable("SKYREACH_TEST_SETUP_LANGUAGE") == "zh";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = timeout.Token;
        var models = SpeechModels.Root;
        var folder = "";
        try { await Run(async (host, vm, _) =>
        {
            async Task When(Func<bool> condition) { while (!condition()) await Task.Delay(50, token); }
            ((SyntheticMicrophone)host.Platform.Microphone).Recorded = await QuestionAsync(host, chinese, token);
            SpeechModels.Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", ".cache", "models"));
            host.Settings.Language = chinese ? "zh" : "en";
            host.Settings.BuiltInGuide = true;
            host.Settings.SttBackend = "codex";
            // The chat that the check makes is opened, not one of the user's.
            vm.Session = null;
            folder = host.Chat.SkyreachProject().Id;
            var setup = new SetupViewModel(host, vm);
            await setup.CheckAgentsAsync();
            Console.WriteLine(string.Join(", ", setup.Agents.Select(a => $"{a.Name}: {a.Status}")));
            Assert.True(setup.Agents.Single(a => a.Provider == provider).IsReady);
            setup.Agents.Single(a => a.Provider == provider).IsSelected = true;
            // The tools are offered, and the question needs none that acts.
            setup.NextCommand.Execute(null);
            var freeMic = Environment.GetEnvironmentVariable("SKYREACH_TEST_SETUP_FREE_MIC") == "1";
            (setup.Screenshots, setup.FreeMic) = (false, freeMic);
            setup.NextCommand.Execute(null);
            setup.NextCommand.Execute(null);
            var finished = false;
            setup.Finished += () => finished = true;
            Assert.False(setup.NeedsSpeechModel);
            await When(() => setup.CanTalk);
            if (freeMic)
            {
                var microphone = (SyntheticMicrophone)host.Platform.Microphone;
                await When(() => vm.SpeakFreely && microphone.Samples != null);
                microphone.Samples!(microphone.Recorded!);
                microphone.Pause();
            }
            else
            {
                setup.TalkCommand.Execute(null);
                await When(() => setup.IsRecording);
                setup.TalkCommand.Execute(null);
            }
            await When(() => finished || setup.TestFailed);
            Assert.True(finished, setup.TestStatus);
            setup.Detach();
            Assert.True(vm.IsReplyPending);
            await When(() => !vm.IsReplyPending);
            Console.WriteLine($"[{vm.DisplayPrompt}]\n{vm.ReplyText}\n{vm.Status}");
            if (Environment.GetEnvironmentVariable("SKYREACH_TEST_SETUP_OUTPUT") is { Length: > 0 } output) await File.WriteAllTextAsync(output, $"[{vm.DisplayPrompt}]\n{vm.ReplyText}", token);
            Assert.False(vm.StatusIsError, vm.Status);
            Assert.NotEqual("", vm.ReplyText);
        }, provider: provider); }
        finally
        {
            SpeechModels.Root = models;
            if (folder.Length > 0) await RemoveChatsAsync(provider, folder);
        }
    }

    private static async Task<float[]> QuestionAsync(AppHost host, bool chinese, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_TEST_SETUP_WAV") is { Length: > 0 } wav)
        {
            var bytes = await File.ReadAllBytesAsync(wav, token);
            var start = bytes.AsSpan().IndexOf("data"u8) + 8;
            return Enumerable.Range(0, (bytes.Length - start) / 2).Select(i => BitConverter.ToInt16(bytes, start + 2 * i) / 32768f).ToArray();
        }
        var voice = host.Platform.SystemVoices.First(v => v.Language.StartsWith(chinese ? "zh" : "en", StringComparison.Ordinal));
        var spoken = new List<float>();
        await foreach (var part in voice.SynthesizeAsync(chinese ? "你可以干什么？" : "What can you do?", token)) spoken.AddRange(part);
        return Enumerable.Range(0, (int)(spoken.Count * 16_000L / voice.SampleRate)).Select(i => spoken[(int)(i * (long)voice.SampleRate / 16_000)]).ToArray();
    }

    /// <summary>The agents keep their chats outside the test's folder, so those of its own project are removed again.</summary>
    private static async Task RemoveChatsAsync(ChatProvider provider, string folder)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (provider == ChatProviders.Antigravity)
        {
            if (AntigravityChats.Local().List(folder).Select(c => c.Id).ToArray() is { Length: > 0 } made)
                await CliProcess.RunAsync(CliProcess.Command(AntigravityCli.Find()!, Path.GetTempPath(), ["conversations", "clean", "--yes", .. made]), TimeSpan.FromSeconds(30), timeout.Token);
        }
        else if (provider == ChatProviders.ClaudeCode)
        {
            foreach (var chat in ClaudeSessions.Local().List(folder, timeout.Token))
            {
                File.Delete(chat.File);
                var kept = Path.GetDirectoryName(chat.File)!;
                if (!Directory.EnumerateFiles(kept, "*", SearchOption.AllDirectories).Any()) Directory.Delete(kept, recursive: true);
            }
        }
        else
        {
            await using var server = await CodexAppServer.StartAsync(timeout.Token);
            foreach (var thread in (await server.CallAsync("thread/list", new { limit = 10, cwd = folder }, timeout.Token)).Items("data"))
                await server.CallAsync("thread/archive", new { threadId = thread.Str("id") }, timeout.Token);
            foreach (var project in (await server.CallAsync("project/list", new { limit = 200 }, timeout.Token)).Items("data"))
                if (project.Items("roots").ToArray() is [var only] && only.Str("path").Equals(folder, StringComparison.OrdinalIgnoreCase))
                    await server.CallAsync("project/delete", new { projectId = project.Str("id") }, timeout.Token);
        }
    }
}
