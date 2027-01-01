using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>Nothing has a lasting row above the message box. What goes on is shown by the control that it is about.</summary>
public partial class CompanionOverlayTests
{
    private static string[] Words(Visual root) => [.. root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text is { Length: > 0 }).Select(t => t.Text!)];
    private static string[] Rows(OverlayWindow window) => [.. window.Notices.Children.Where(c => c.IsVisible).SelectMany(c => c is TextBlock { Text: { } text } ? [text] : Words(c))];
    private static Rect Place(Control control, Visual window) => new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);

    [Theory]
    [InlineData("zh", 700, "自由麦克风", "录音中")]
    [InlineData("zh", 520, "自由麦克风", "录音中")]
    [InlineData("en", 700, "Free mic", "Recording")]
    [InlineData("en", 520, "Free mic", "Recording")]
    public Task OnlyTheMicControlsTellAboutFreeMic(string language, int width, string standby, string recording)
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var microphone = await ListenFreelyAsync(host, vm);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            vm.ReducedMotion = true;
            vm.IsConnected = true;
            vm.ConnectionStatus = vm.Status = Localizer.T("Connected to Codex");
            async Task Shows(bool full, bool records)
            {
                vm.IsExpanded = full;
                await Drawn();
                Assert.Empty(Rows(window));
                Assert.DoesNotContain(Words(window), w => w.Contains("聆听中") || w.Contains("正在听") || w.Contains(" · listening") || w.Contains("hearing you"));
                Assert.Equal(1, Words(window).Count(w => w == (records ? recording : standby)));
                Assert.Equal(!full, window.SmallMicText.IsEffectivelyVisible);
                if (!full) Assert.Equal(records ? recording : standby, window.SmallMicText.Text);
                else Assert.Equal(!records, window.FreeMicIcon.IsEffectivelyVisible);
                Assert.Contains(standby, AutomationProperties.GetName(window.Mic));
                Assert.Equal(records, AutomationProperties.GetName(window.Mic)!.Contains(recording + "."));
                Look(window, $"feedback-{language}-{width}-{(full ? "full" : "small")}-{(records ? "recording" : "standby")}");
            }
            foreach (var full in new[] { true, false, true }) await Shows(full, records: false);
            var idle = Place(window.Composer, window);
            // The view changes while the user speaks, and the other way round.
            foreach (var start in new[] { true, false })
            {
                await Shows(start, false);
                microphone.Speak(0.5);
                await Until(() => vm.IsTakingSpeech);
                await Shows(start, true);
                await Shows(!start, true);
                var sent = chat.Sent.Count;
                microphone.Pause(3);
                await Until(() => !vm.FreeMicHearing && chat.Sent.Count > sent);
                chat.Finish();
                await Until(() => !vm.IsReplyPending && !vm.IsSending);
                await Shows(!start, false);
                await Shows(start, false);
            }
            await Shows(true, false);
            Assert.Equal(idle, Place(window.Composer, window));
        }
        finally { Localizer.Instance.SetLanguage("en"); window.Close(); }
    }, provider: Fake(chat));
    }

    [Theory]
    [InlineData("zh", 520)]
    [InlineData("en", 700)]
    public Task TheSendButtonShowsThatAMessageIsOnItsWay(string language, int width)
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.Language = language;
            Localizer.Instance.SetLanguage(language);
            var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
            try
            {
                window.Show();
                vm.ReducedMotion = true;
                vm.IsExpanded = true;
                chat.Connect(true, "Connected to Codex");
                await Drawn();
                Assert.Empty(Rows(window));
                var sending = Localizer.T("Sending…");
                void Sends(bool now)
                {
                    Assert.Equal((now, now), (vm.IsSending, window.SendProgress.Live));
                    Assert.Equal(now, AutomationProperties.GetName(window.SendButton) == sending);
                    Assert.DoesNotContain(sending, Words(window));
                }
                Sends(false);

                // What was pasted is still read. A second Enter sends nothing more.
                using var read = new ManualResetEventSlim();
                var reading = vm.AttachPictureAsync(() => { read.Wait(TimeSpan.FromSeconds(20)); return Png(40, 20); });
                vm.ComposerText = "First";
                window.Input.Focus();
                for (var i = 0; i < 3; i++) window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await Drawn();
                Sends(true);
                Assert.Empty(chat.Sent);
                read.Set();
                await reading;
                await Until(() => chat.Sent.Count > 0);
                await Drawn();
                Assert.Single(chat.Sent);
                Assert.Equal(("First", ""), (vm.Prompt, vm.ComposerText));
                Sends(true);
                Assert.Empty(Rows(window));
                Look(window, $"feedback-sending-{language}-{width}");

                // The button can send the next words meanwhile, and says so.
                vm.ComposerText = "Next";
                Assert.True(vm.IsSending && vm.SendCommand.CanExecute(null));
                Assert.Equal(Localizer.T("Send"), AutomationProperties.GetName(window.SendButton));
                vm.ComposerText = "";

                // It has arrived. The conversation tells what comes next.
                chat.Accept();
                await Until(() => !vm.IsSending);
                await Drawn();
                Sends(false);
                Assert.Empty(Rows(window));
                Assert.Contains(Localizer.T("Waiting for the reply…"), Words(window.ReplyProgress));
                Look(window, $"feedback-waiting-{language}-{width}");
                // Beside the details of a task the conversation is not there, and in the small view neither.
                vm.IsExpanded = false;
                await Drawn();
                Assert.Equal([Localizer.T("Waiting for the reply…")], Rows(window));
                vm.IsExpanded = true;
                chat.Answer("Done.");
                chat.End();
                await Until(() => !vm.IsReplyPending);
                await Drawn();
                Assert.Empty(Rows(window));
                Assert.False(window.ReplyProgress.IsEffectivelyVisible);

                // One that fails comes back, with the reason, until it is sent again.
                vm.ComposerText = "Second";
                await vm.SendCommand.ExecuteAsync(null);
                Sends(true);
                chat.Refuse();
                await Until(() => vm.StatusIsError);
                await Drawn();
                Sends(false);
                Assert.Equal("Second", vm.ComposerText);
                var error = Assert.Single(Rows(window));
                Assert.Equal(vm.Status, error);
                vm.EndStatus(error);
                Assert.True(vm.ShowStatus);
                Look(window, $"feedback-failed-{language}-{width}");
                foreach (var full in new[] { false, true })
                {
                    vm.IsExpanded = full;
                    await Drawn();
                    Assert.Equal([error], Rows(window));
                }
                await vm.SendCommand.ExecuteAsync(null);
                await Drawn();
                Assert.Equal(["First", "Second", "Second"], chat.Sent.Select(r => r.Text));
                Sends(true);
                Assert.Empty(Rows(window));

                // A stop before it arrives.
                vm.Stop();
                chat.Refuse("Stopped");
                await Until(() => !vm.IsReplyPending);
                await Drawn();
                Sends(false);

                // The user can close an error.
                vm.ShowError("Synthetic");
                await Drawn();
                Press(window, window.DismissStatusButton, new Point(11, 11));
                await Drawn();
                Assert.False(vm.StatusIsError || vm.ShowStatus);
            }
            finally { Localizer.Instance.SetLanguage("en"); window.Close(); }
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public Task ATaskOnItsWayIsShownByItsCard(string language)
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.Language = language;
            Localizer.Instance.SetLanguage(language);
            var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
            try
            {
                window.Show();
                vm.ReducedMotion = true;
                vm.IsExpanded = true;
                vm.ComposerText = "Start both";
                await vm.SendCommand.ExecuteAsync(null);
                chat.Accept();
                await Until(() => !vm.IsSending);

                // Without a card, the send button says it, and the next look at the tasks ends that.
                vm.OnTaskSending("a", "Synthetic one");
                await Drawn();
                var text = Localizer.T("Sending a task to {0}…", "Synthetic one");
                Assert.Equal((true, text), (vm.IsSending, AutomationProperties.GetName(window.SendButton)));
                Assert.DoesNotContain(text, Words(window));
                Assert.Empty(Rows(window));
                vm.RefreshTasks();
                Assert.False(vm.IsSending);

                // Two at once: each card has its own state, and nothing repeats it.
                vm.ShowTaskList([Task_("a", AgentTaskStage.Sending, "Synthetic one"), Task_("b", AgentTaskStage.Sending, "Synthetic two")], Now);
                vm.SelectedTab = TaskTab.Running;
                await Drawn();
                Assert.Equal(2, Words(window).Count(w => w.Contains(Localizer.T("Being delivered"))));
                Assert.Empty(Rows(window));
                Assert.DoesNotContain(text, Words(window));
                Assert.False(vm.IsSending);
                Look(window, $"feedback-tasks-{language}");

                // A draft that waits for the user has its card in the full view, and none in the small one.
                vm.ShowTaskList([Task_("c", AgentTaskStage.Draft, "Synthetic draft")], Now);
                vm.SelectedTab = TaskTab.NeedsYou;
                await Drawn();
                Assert.Contains("Synthetic draft", Words(window));
                vm.IsExpanded = false;
                await Drawn();
                Assert.DoesNotContain("Synthetic draft", Words(window));
            }
            finally { Localizer.Instance.SetLanguage("en"); window.Close(); }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task OnlyWhatMattersNowHasARow()
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
            try
            {
                window.Show();
                vm.IsExpanded = true;
                chat.Connect(false, "Connecting to Codex…");
                await Drawn();
                Assert.Equal(["Connecting to Codex…"], Rows(window));
                // Other news does not hide for good that the connection is missing.
                vm.Status = "Nothing was heard";
                vm.EndStatus("Nothing was heard");
                await Drawn();
                Assert.Equal(["Connecting to Codex…"], Rows(window));
                chat.Connect(true, "Connected to Codex");
                await Drawn();
                Assert.Empty(Rows(window));
                var composer = Place(window.Composer, window);
                Assert.True(composer.Y - Place(window.FullView, window).Bottom <= 12, "There is a gap above the message box.");

                vm.Status = "Reply stopped";
                await Drawn();
                Assert.Equal(["Reply stopped"], Rows(window));
                vm.EndStatus("Something older");
                Assert.Equal("Reply stopped", vm.Status);
                vm.EndStatus("Reply stopped");
                await Drawn();
                Assert.Empty(Rows(window));
                Assert.Equal(composer, Place(window.Composer, window));

                // Why free mic dropped something lies over the gap.
                vm.OnUtteranceRejected(0, "not for Skyreach or unclear");
                await Drawn();
                Assert.Empty(Rows(window));
                Assert.Contains(vm.MicNote, Words(window.DictationRow));
                Assert.Equal(composer, Place(window.Composer, window));
                Look(window, "feedback-ignored");
            }
            finally { window.Close(); }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ALostMicrophoneIsShownUntilItIsBack() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            vm.IsConnected = true;
            vm.ReducedMotion = false;
            vm.IsExpanded = true;
            var microphone = await LoseMicrophoneAsync(host, vm);
            await Drawn();
            const string lost = "Free mic · disconnected, waiting for Synthetic";
            Assert.Equal([vm.Status], Rows(window));
            Assert.False(vm.FreeMicLive || window.FreeMicIcon.Moves);
            Assert.Contains(lost, vm.MicTip);
            Press(window, window.DismissStatusButton, new Point(11, 11));
            foreach (var full in new[] { true, false })
            {
                vm.IsExpanded = full;
                await Drawn();
                Assert.Equal([lost], Rows(window));
            }
            Assert.Equal("Free mic", window.SmallMicText.Text);
            Look(window, "feedback-lost-small");
            await ReturnAsync(microphone);
            await Until(() => vm.SpeakFreely);
            vm.IsExpanded = true;
            await Drawn();
            Assert.Empty(Rows(window));
            Assert.True(vm.FreeMicLive && window.FreeMicIcon.Moves);
            vm.SetFreeMic(false);
            await Drawn();
            Assert.Empty(Rows(window));
            Assert.False(window.FreeMicIcon.Moves);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public Task OnlyTheWavesOfTheFreeMicIconMove(double scale) => Run(async (_, _, _) =>
    {
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            foreach (var (width, height) in new[] { (22.5, 18.0), (20.0, 16.0) })
            {
                var clock = new HandClock();
                var dark = theme == ThemeVariant.Dark;
                var icon = new FreeMicGlyph { Clock = clock, Width = width, Height = height, Foreground = new SolidColorBrush(Color.Parse(dark ? "#4CC9F0" : "#267091")) };
                var window = new Window { Content = icon, Width = 60, Height = 40, RequestedThemeVariant = theme, Background = dark ? Brushes.Black : Brushes.White };
                try
                {
                    window.Show();
                    window.SetRenderScaling(scale);
                    (byte[] Pixels, PixelSize Size) Shot()
                    {
                        icon.InvalidateVisual();
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        using var picture = window.CaptureRenderedFrame()!;
                        return (PetSpriteTests.Pixels(picture), picture.PixelSize);
                    }
                    // How far the picture is from the background, in the middle third and beside it.
                    (long Mic, long Waves) Ink((byte[] Pixels, PixelSize Size) shot)
                    {
                        var (mic, waves) = (0L, 0L);
                        var left = icon.TranslatePoint(default, window)!.Value.X * scale;
                        for (var y = 0; y < shot.Size.Height; y++)
                            for (var x = 0; x < shot.Size.Width; x++)
                            {
                                var at = (x + 0.5 - left) / (width * scale) * 30;
                                var value = Math.Abs(shot.Pixels[(y * shot.Size.Width + x) * 4 + 1] - (dark ? 0 : 255));
                                if (at is > 8 and < 22) mic += value;
                                else if (at is > 0 and < 30) waves += value;
                            }
                        return (mic, waves);
                    }
                    await Drawn();
                    Assert.False(icon.Moves);
                    var off = Ink(Shot());
                    icon.Live = true;
                    Assert.True(icon.Moves);
                    var bright = Ink(Shot());
                    clock.Advance(FreeMicGlyph.Period / 2);
                    var dim = Ink(Shot());
                    Look(window, $"glyph-{(dark ? "dark" : "light")}-{width}-{scale}-dim");
                    clock.Advance(FreeMicGlyph.Period / 2);
                    var again = Ink(Shot());
                    Assert.True(off.Mic > 0 && off.Waves > 0);
                    foreach (var shot in new[] { bright, dim, again }) Assert.InRange(shot.Mic, off.Mic * 0.97, off.Mic * 1.03);
                    Assert.True(dim.Waves < bright.Waves * 0.75 && off.Waves < bright.Waves * 0.6, $"{off} {bright} {dim}");
                    Assert.Equal(bright, again);

                    // Without motion the waves are there, and stay.
                    icon.ReducedMotion = true;
                    Assert.False(icon.Moves);
                    Assert.Equal((1, 1), icon.Waves);
                    var still = Ink(Shot());
                    clock.Advance(FreeMicGlyph.Period / 2);
                    Assert.Equal(still, Ink(Shot()));
                    Assert.True(still.Waves >= bright.Waves);
                    Look(window, $"glyph-{(dark ? "dark" : "light")}-{width}-{scale}-still");
                    icon.ReducedMotion = false;
                    Assert.True(icon.Moves);
                    icon.Live = false;
                    Assert.False(icon.Moves);
                    Assert.Equal((FreeMicGlyph.Faint, FreeMicGlyph.Faint), icon.Waves);
                }
                finally { window.Close(); }
                Assert.False(icon.Moves);
            }
    });
}
