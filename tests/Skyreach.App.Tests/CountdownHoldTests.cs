using System.Text.Json;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>A task counts down only while nobody speaks and nothing is answered or read aloud.</summary>
public partial class CompanionOverlayTests
{
    private sealed class StoppedClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>One buffered task, and a check that does what the overlay does each second.</summary>
    private sealed class Countdown(OverlayViewModel vm, AgentTasks tasks, StoppedClock clock, UiFakeOther other)
    {
        public OverlayViewModel Overlay => vm;
        public int Starts => other.Starts;
        public AgentTaskView Task => tasks.Snapshot().Single();
        public bool Held => Task.CountdownLeft != null;
        public Task Create() => tasks.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
        {
            project = other.Project, app = "claude", message = "Medium task", when = "now", summary = "Medium task", dispatch = "buffered"
        }), maySend: true, CancellationToken.None);
        public void Pass(double seconds)
        {
            clock.Now += TimeSpan.FromSeconds(seconds);
            Check();
        }
        public void Check()
        {
            vm.UpdateCountdownHold(DateTime.UtcNow);
            tasks.CheckPendingDispatches();
        }
        public Task Runs() => Until(() => { Check(); return !Held; });
        public double Left => (Task.DispatchAt!.Value - clock.Now.UtcDateTime).TotalSeconds;
    }

    private Task RunCounting(Func<AppHost, Countdown, Speakers, Task> test) => RunAloud(async (host, vm, speakers) =>
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-countdown-");
        try
        {
            var (clock, other) = (new StoppedClock(), new UiFakeOther(folder.CreateSubdirectory("repo").FullName));
            await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), folder.CreateSubdirectory("state").FullName, clock, other);
            host.Agents = tasks;
            await test(host, new Countdown(vm, tasks, clock, other), speakers);
        }
        finally { folder.Delete(recursive: true); }
    });

    [Fact]
    public Task ACountdownKeepsRunningBesideAPermissionRequest() => RunCounting(async (_, countdown, _) =>
    {
        var vm = countdown.Overlay;
        vm.IsExpanded = true;
        await countdown.Create();
        countdown.Pass(1);
        var left = countdown.Left;
        using var lifetime = new CancellationTokenSource();
        var request = AskTool(vm, "files.read", lifetime.Token);
        await Until(() => vm.HasPermission);
        vm.RefreshTasks();
        Assert.True(vm.HasPermission);
        Assert.Contains(vm.ListRows, row => row is TaskItem { IsPendingDispatch: true });
        countdown.Pass(1);
        Assert.Equal(left - 1, countdown.Left);
        countdown.Pass(countdown.Left);
        await Until(() => countdown.Starts == 1);
        Assert.False(request.IsCompleted);
        lifetime.Cancel();
        Assert.Null(await request);
    });

    [Theory]
    [InlineData("free")]
    [InlineData("hold")]
    [InlineData("record")]
    public Task SpeakingPausesTheCountdownUntilTheMessageIsHandled(string way) => RunCounting(async (host, countdown, _) =>
    {
        var vm = countdown.Overlay;
        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        var microphone = way == "free" ? await StartFreeMicAsync(host, vm) : null;
        await countdown.Create();
        countdown.Pass(8);
        Assert.Equal(22, countdown.Left);

        // No check runs here: the first sound itself has to hold it.
        if (microphone != null) microphone.Speak(1);
        else if (way == "hold") hotkeys.Press();
        else vm.ToggleTalk();
        await Until(() => countdown.Held);
        Assert.True(countdown.Task.CountdownPaused);
        countdown.Pass(100);
        if (microphone == null)
        {
            await Until(() => vm.IsListening);
            await Task.Delay(550);
        }
        if (microphone != null) microphone.Pause();
        else if (way == "hold") hotkeys.Release();
        else
        {
            vm.ToggleTalk();
            await Until(() => vm.HasRecording);
            countdown.Pass(100);
            Assert.True(countdown.Held);
            await vm.SendCommand.ExecuteAsync(null);
        }
        await Until(() => { countdown.Pass(100); Assert.True(countdown.Held); return vm.IsReplyPending; });
        countdown.Pass(100);
        Assert.Equal((true, true, 0), (countdown.Held, countdown.Task.CountdownPaused, countdown.Starts));

        vm.OnResponseFinished(true, "");
        await countdown.Runs();
        Assert.Equal(22, countdown.Left);
        countdown.Pass(22);
        await Until(() => countdown.Starts == 1);
    });

    [Theory]
    [InlineData("read")]
    [InlineData("stopped")]
    [InlineData("failed")]
    [InlineData("reply failed")]
    [InlineData("silent")]
    public Task TheCountdownStartsWhenTheReplyWasReadOrEndedOtherwise(string end) => RunCounting(async (host, countdown, speakers) =>
    {
        var vm = countdown.Overlay;
        vm.IsReplyPending = true;
        await countdown.Create();
        countdown.Pass(100);
        Assert.Equal((TimeSpan.FromSeconds(30), false), (countdown.Task.CountdownLeft, countdown.Task.CountdownPaused));
        if (end is "read" or "stopped" or "failed")
        {
            host.Voice.Update("1. 2.", final: true);
            await Until(() => vm.IsReading && speakers.Heard.Length > 5);
            vm.OnResponseFinished(true, "");
            countdown.Pass(100);
            Assert.True(countdown.Held);
        }
        if (end == "stopped") vm.Stop();
        else if (end == "failed") host.Voice.SetSynthesizer(null);
        else if (end == "reply failed") vm.OnResponseFinished(false, "Broken");
        else if (end == "silent") vm.OnResponseFinished(true, "");
        await countdown.Runs();
        if (end == "read") Assert.Equal(Spoken(1, 2), speakers.Heard);
        Assert.Equal((30, 0), (countdown.Left, countdown.Starts));
    });

    [Theory]
    [InlineData("noise")]
    [InlineData("closed")]
    [InlineData("short")]
    [InlineData("removed")]
    [InlineData("reply failed")]
    public Task SpeechThatLeadsToNothingLetsTheCountdownGoOn(string what) => RunCounting(async (host, countdown, _) =>
    {
        var vm = countdown.Overlay;
        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        var microphone = what is "noise" or "closed" or "reply failed" ? await StartFreeMicAsync(host, vm) : null;
        await countdown.Create();
        countdown.Pass(28);
        if (microphone != null) microphone.Speak(1);
        else if (what == "short") hotkeys.Press();
        else vm.ToggleTalk();
        await Until(() => countdown.Held);
        if (what == "noise") vm.OnUtteranceRejected(1, "no speech");
        else if (what == "closed") vm.StopFreeMic();
        else if (what == "short") hotkeys.Release();
        else if (what == "removed")
        {
            await Until(() => vm.IsListening);
            await Task.Delay(550);
            vm.ToggleTalk();
            await Until(() => vm.HasRecording);
            vm.RemoveRecordingCommand.Execute(null);
        }
        else
        {
            microphone!.Pause();
            await Until(() => vm.IsReplyPending);
            vm.OnResponseFinished(false, "Broken");
        }
        await countdown.Runs();
        Assert.Equal((5, 0), (countdown.Left, countdown.Starts));
    });

    [Fact]
    public Task WhatNeverEndsHoldsTheCountdownOnlyForAWhile() => RunCounting((_, countdown, _) =>
    {
        var vm = countdown.Overlay;
        DateTime Later() => DateTime.UtcNow + OverlayViewModel.QuietLimit + TimeSpan.FromSeconds(1);
        vm.IsReading = true;
        Assert.Equal((CountdownHold.Reply, CountdownHold.None), (vm.CountdownHoldAt(DateTime.UtcNow), vm.CountdownHoldAt(Later())));
        vm.IsReading = false;
        vm.PendingAudio = [1];
        Assert.Equal((CountdownHold.Speech, CountdownHold.None), (vm.CountdownHoldAt(DateTime.UtcNow), vm.CountdownHoldAt(Later())));
        vm.PendingAudio = null;
        // These go on for as long as they take.
        vm.IsReplyPending = true;
        Assert.Equal(CountdownHold.Reply, vm.CountdownHoldAt(Later()));
        vm.IsReplyPending = false;
        vm.FreeMicHearing = true;
        Assert.Equal(CountdownHold.Speech, vm.CountdownHoldAt(Later()));
        vm.FreeMicHearing = false;
        return Task.CompletedTask;
    });
}
