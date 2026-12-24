using System.Diagnostics;
using Skyreach.App.Services;

namespace Skyreach.App.Tests;

/// <summary>A daily refresh closes Skyreach only while nothing is going on, and takes its request back when that takes too long.</summary>
public class RestartTests
{
    private static string Script
    {
        get
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(folder!.FullName, "tools", "daily-exit.ps1"))) folder = folder.Parent;
            return Path.Combine(folder.FullName, "tools", "daily-exit.ps1");
        }
    }

    // Stands in for Skyreach: a process that this test can close.
    private static Process StandIn() => Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;

    private static async Task<string> AskAsync(Process app, int seconds, Func<Task>? meanwhile = null)
    {
        var info = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", $". '{Script}'; Request-DailyExit (Get-Process -Id {app.Id}) {seconds}" }) info.ArgumentList.Add(argument);
        using var script = Process.Start(info)!;
        var output = script.StandardOutput.ReadToEndAsync();
        var error = script.StandardError.ReadToEndAsync();
        if (meanwhile != null) await meanwhile();
        await script.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
        Assert.Equal("", await error);
        return (await output).Trim();
    }

    private static DailyRefresh Listen(Process app, Func<bool> idle) => new(app.Id, idle) { QuietFor = TimeSpan.FromMilliseconds(300) };

    /// <summary>What the timer in App does.</summary>
    private static async Task ServeAsync(Process app, DailyRefresh refresh, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (refresh.TryAccept()) { app.Kill(); return; }
            try { await Task.Delay(50, stop); } catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefreshWaitsForTheReplyAndIsTakenBackWhenItTakesTooLong(bool finishes)
    {
        using var app = StandIn();
        try
        {
            var busy = true;
            using var refresh = Listen(app, () => !Volatile.Read(ref busy));
            using var stop = new CancellationTokenSource();
            var serving = ServeAsync(app, refresh, stop.Token);
            var answer = await AskAsync(app, finishes ? 30 : 2, async () =>
            {
                if (!finishes) return;
                await Task.Delay(2_000);
                Assert.False(app.HasExited);
                Volatile.Write(ref busy, false);
            });
            Assert.Equal(finishes ? "exited" : "busy", answer);
            if (!finishes)
            {
                // The refresh gave up. Becoming idle later must not close Skyreach, because nobody would start it again.
                Volatile.Write(ref busy, false);
                await Task.Delay(1_000);
                Assert.False(app.HasExited);
            }
            stop.Cancel();
            await serving;
        }
        finally { if (!app.HasExited) app.Kill(); }
    }

    [Fact]
    public async Task AnOlderBuildIsLeftAlone()
    {
        using var app = StandIn();
        try
        {
            // It only has the event that used to close it at once.
            using var old = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\Skyreach.RefreshExit.{app.Id}");
            Assert.Equal("unsupported", await AskAsync(app, 20));
            Assert.False(old.WaitOne(0));
            Assert.False(app.HasExited);
        }
        finally { app.Kill(); }
    }

    [Fact]
    public async Task ACopyThatTheUserClosesMeanwhileStaysClosed()
    {
        using var app = StandIn();
        using var refresh = Listen(app, () => false);
        Assert.Equal("closed", await AskAsync(app, 30, async () => { await Task.Delay(1_500); app.Kill(); }));
    }

    [Fact]
    public async Task OnlyARequestFromAScriptThatStillWaitsCounts()
    {
        var id = -Random.Shared.Next(1, int.MaxValue);
        using var refresh = new DailyRefresh(id, () => true) { QuietFor = TimeSpan.Zero };
        using var request = EventWaitHandle.OpenExisting($@"Local\Skyreach.RefreshExit.{id}");
        request.Set();
        Assert.False(refresh.TryAccept());
        using var waiting = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\Skyreach.RefreshWaiting.{id}");
        await Task.Yield();
        Assert.True(refresh.TryAccept());
        Assert.False(refresh.TryAccept());
    }

    [Fact]
    public async Task AShortPauseBetweenTwoRepliesIsNotIdle()
    {
        var id = -Random.Shared.Next(1, int.MaxValue);
        var idle = true;
        using var refresh = new DailyRefresh(id, () => idle) { QuietFor = TimeSpan.FromMilliseconds(400) };
        using var request = EventWaitHandle.OpenExisting($@"Local\Skyreach.RefreshExit.{id}");
        using var waiting = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\Skyreach.RefreshWaiting.{id}");
        request.Set();
        Assert.False(refresh.TryAccept());
        await Task.Delay(500);
        idle = false;
        Assert.False(refresh.TryAccept());
        idle = true;
        Assert.False(refresh.TryAccept());
        await Task.Delay(500);
        Assert.True(refresh.TryAccept());
    }
}
