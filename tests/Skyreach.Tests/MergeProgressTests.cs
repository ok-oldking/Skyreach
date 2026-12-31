using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

/// <summary>What the user sees of a merge while its check still runs, and what is left of that afterwards.</summary>
[Collection("Merges 1")]
public sealed class MergeProgressTests : ParallelWork
{
    private static readonly DateTimeOffset Start = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A check that prints, then waits until <see cref="Answer"/> ends this try.</summary>
    private string Script()
    {
        var folder = _root.CreateSubdirectory("check").FullName;
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(folder, "check.cmd"), $"""
                @echo off
                set n=1
                if exist "{folder}\ran1" set n=2
                if exist "{folder}\ran2" set n=3
                echo x>"{folder}\ran%n%"
                echo password=hunter2hunter2
                if %n%==1 echo   Failed App.Tests.Flaky [12 ms]
                for /L %%i in (1,1,30) do echo line %%i of try %n%
                :wait
                if not exist "{folder}\go%n%" (ping -n 2 127.0.0.1 >nul & goto wait)
                echo Tests ended %n%
                set /p code=<"{folder}\go%n%"
                exit /b %code%

                """.ReplaceLineEndings("\r\n"));
            return $"call \"{folder}\\check.cmd\"";
        }
        File.WriteAllText(Path.Combine(folder, "check.sh"), $"""
            n=1
            [ -e "{folder}/ran1" ] && n=2
            [ -e "{folder}/ran2" ] && n=3
            echo x > "{folder}/ran$n"
            echo password=hunter2hunter2
            [ $n = 1 ] && echo "  Failed App.Tests.Flaky [12 ms]"
            i=1; while [ $i -le 30 ]; do echo "line $i of try $n"; i=$((i+1)); done
            while [ ! -e "{folder}/go$n" ]; do sleep 0.1; done
            echo "Tests ended $n"
            exit "$(cat "{folder}/go$n")"

            """.ReplaceLineEndings("\n"));
        return $"sh \"{folder}/check.sh\"";
    }

    private void Answer(int attempt, int code)
    {
        var file = Path.Combine(_root.FullName, "check", "go" + attempt);
        File.WriteAllText(file + ".new", code + "\n");
        File.Move(file + ".new", file);
    }

    private async Task<(string Id, string Row)> CheckedAsync(AgentTasks tasks)
    {
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "feature.txt", "feature\n");
        Commit(run.Folder, "Feature", "feature.txt");
        End(run);
        return (id, AgentTasks.MergePrefix + id);
    }

    private static Task PrintsAsync(AgentTasks tasks, string row, string text) => UntilAsync(() => tasks.Read(row)?.Text.Contains(text) == true, text);

    [Fact]
    public async Task OutputStepsAndARetryShowWhileTheCheckRunsAndStayAfterTheMerge()
    {
        await using var tasks = Merging(check: Script());
        tasks.Start();
        var (id, row) = await CheckedAsync(tasks);

        // Nothing has ended yet.
        await PrintsAsync(tasks, row, "line 30 of try 1");
        var read = tasks.Read(row)!;
        Assert.False(read.Ended);
        Assert.Contains("line 25 of try 1", read.Text);
        Assert.DoesNotContain("line 10 of try 1", read.Text);
        Assert.DoesNotContain("hunter2", read.Text);
        Assert.Contains("Earlier errors:", read.Text);
        Assert.Contains("Failed App.Tests.Flaky", read.Text);
        Assert.True(read.Output is { Any: true });
        Assert.True(read.Steps[^1] is { Text: "Running the project's check", Runs: true, Started: not null });
        Assert.Contains(read.Steps, s => s is { Text: "Preparing a clean copy for the check", Runs: false, Ended: not null });
        Assert.Equal("Running the project's check", tasks.StepOf(row)!.Text);
        Assert.True(tasks.Snapshot().Single(t => t.Id == row) is { Stage: AgentTaskStage.Working, Ended: null, Step.Text: "Running the project's check" });

        Answer(1, 1);
        await PrintsAsync(tasks, row, "line 30 of try 2");
        read = tasks.Read(row)!;
        Assert.Contains("The check failed and is tried once more. Failed tests: App.Tests.Flaky", read.Text);
        Assert.DoesNotContain("of try 1", read.Text);
        Assert.Contains(read.Steps, s => s is { Text: "Running the project's check · failed", Runs: false });
        Assert.Equal("Running the project's check, second try", tasks.StepOf(row)!.Text);

        Answer(2, 0);
        await MergeAsync(tasks, id, MergeState.Merged);
        await UntilAsync(() => tasks.Read(row)!.Steps.All(s => !s.Runs), "all steps are over");
        read = tasks.Read(row)!;
        Assert.True(read.Ended);
        Assert.Null(read.Output);
        Assert.Null(tasks.StepOf(row));
        Assert.Contains("Tests ended 2", read.Text);
        Assert.Contains("tried once more", read.Text);
        Assert.Equal(["Running the project's check · failed", "Preparing a clean copy for the check", "Running the project's check, second try · passed", "Updating the project's folder"],
            read.Steps.Select(s => s.Text).TakeLast(4));
        Assert.All(read.Steps, s => Assert.NotNull(s.Ended));
    }

    [Fact]
    public async Task AFailedCheckKeepsItsOutputAndEachTry()
    {
        await using var tasks = Merging(check: Script());
        tasks.Start();
        foreach (var (attempt, code) in new[] { (1, 1), (2, 1), (3, 0) }) { _root.CreateSubdirectory("check"); Answer(attempt, code); }
        var (id, row) = await CheckedAsync(tasks);
        var merge = await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Check);
        Assert.DoesNotContain("hunter2", merge.Output);
        await UntilAsync(() => tasks.Read(row)!.Steps.All(s => !s.Runs), "all steps are over");
        var read = tasks.Read(row)!;
        Assert.True(read.Ended);
        Assert.Contains("passes on main without them", read.Text);
        Assert.Contains("Tests ended 2", read.Text);
        Assert.DoesNotContain("Tests ended 3", read.Text);
        Assert.Equal(["Running the project's check · failed", "Running the project's check, second try · failed", "Checking main without these changes · passed"],
            read.Steps.Select(s => s.Text).Where(t => t.Contains(" · ")));
        Assert.Null(tasks.StepOf(row));
    }

    [Fact]
    public void ALongSilenceIsToldAndTheOutputStaysShort()
    {
        var clock = new HandClock(Start);
        var progress = new MergeProgress(clock);
        progress.Begin(true, "Running the project's check");
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new AgentTaskOutput(Start.UtcDateTime, false), progress.Output);
        Assert.Equal("", progress.Text);

        progress.Print("Build started");
        var heard = clock.Utc;
        clock.Advance(AgentStep.StallsAfter);
        Assert.Equal(new AgentTaskOutput(heard, true), progress.Output);
        Assert.Equal(AgentStep.StallsAfter, progress.Step!.Stalled(clock.Utc));
        Assert.Equal(TimeSpan.FromMinutes(6), Assert.Single(progress.Steps).Took(clock.Utc));

        // An empty line is a sign of life, but nothing to read.
        progress.Print("   ");
        Assert.Null(progress.Step!.Stalled(clock.Utc));
        progress.Print("x.cs(1,2): error CS1002: ; expected");
        for (var i = 0; i < 5000; i++) progress.Print($"row {i} " + new string('-', 5000));
        progress.Print("Same");
        progress.Print("Same");
        var lines = progress.Text.Split('\n');
        Assert.Equal(MergeProgress.KeptLines, lines.Count(l => l.StartsWith("row ") || l == "Same"));
        Assert.Single(lines, "Same");
        Assert.Contains("x.cs(1,2): error CS1002: ; expected", lines);
        Assert.All(lines, l => Assert.InRange(l.Length, 0, MergeProgress.LongestLine + 1));

        progress.End(true);
        progress.Print("Too late");
        Assert.DoesNotContain("Too late", progress.Text);
        Assert.Null(progress.Step);
        Assert.Null(progress.Output);
        // Each one of several that did not pass together goes on with the same history, without the output of the others.
        var next = progress.Next();
        Assert.Equal(("", "Running the project's check · passed"), (next.Text, Assert.Single(next.Steps).Text));
        for (var i = 0; i < 20; i++) next.Begin(false, "Preparing a clean copy for the check");
        Assert.Equal(MergeProgress.KeptStages, next.Steps.Select(s => s.Id).Distinct().Count());
        Localizer.Instance.SetLanguage("zh");
        try { Assert.Equal("正在为检查准备干净的副本", next.Step!.Text); }
        finally { Localizer.Instance.SetLanguage("en"); }
    }

    [Theory]
    [InlineData("\u001b[31mFailed\u001b[0m\tTwo", "Failed Two")]
    [InlineData("API_KEY=abc123 next", "API_KEY=… next")]
    [InlineData("\"access_token\": \"a b c\"", "\"access_token\": …")]
    [InlineData("Authorization: Bearer abcdefgh.ijkl", "Authorization: Bearer …")]
    [InlineData("git clone https://me:pa55@example.com/x", "git clone https://me:…@example.com/x")]
    [InlineData("using ghp_abcdefghijklmnop1234", "using …")]
    [InlineData("  Passed App.Tests.TheTokenIsReadFromTheSettingsAndNothingElseIsTouchedByIt2 [3 ms]", "  Passed App.Tests.TheTokenIsReadFromTheSettingsAndNothingElseIsTouchedByIt2 [3 ms]")]
    [InlineData("Passed!  - Failed: 0, Passed: 812, Skipped: 3, Total: 815, Duration: 2 m - App.Tests.dll (net10.0)", "Passed!  - Failed: 0, Passed: 812, Skipped: 3, Total: 815, Duration: 2 m - App.Tests.dll (net10.0)")]
    public void LinesAreReadableAndHoldNoSecrets(string printed, string shown) => Assert.Equal(shown, CheckOutput.Clean(printed));

    [Fact]
    public async Task EveryLineArrivesOnceAndTheWholeTextIsUnchanged()
    {
        List<string> lines = [];
        var text = "one\r\ntwo\n\n10%\r20%\rlast " + new string('x', 9000);
        using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
        Assert.Equal(text, await CheckOutput.ReadAsync(reader, lines.Add, default));
        Assert.Equal(["one", "two", "10%", "20%"], lines.Take(4));
        Assert.Equal(5, lines.Count);
        Assert.InRange(lines[4].Length, 1, 4000);
    }
}
