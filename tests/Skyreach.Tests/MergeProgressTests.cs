using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

/// <summary>What the user sees of a merge while its check still runs, and what is left of that afterwards.</summary>
[Collection("Merges 1")]
public sealed class MergeProgressTests : ParallelWork
{
    private static readonly DateTimeOffset Start = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true, "", RegressionState.Missing)]
    [InlineData(false, "Failed test", RegressionState.Failed)]
    [InlineData(true, "Complete", RegressionState.Passed)]
    public async Task TheMergeSurvivesMissingOrFailedResults(bool passed, string output, object expected)
    {
        var runs = 0;
        string id;
        await using (var tasks = Merging(regression: (_, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult<(bool, string?)>((passed, output));
        }))
        {
            tasks.Start();
            (id, var run) = await BesideAsync(tasks);
            Write(run.Folder, "change", "x");
            var commit = Commit(run.Folder, "Change", "change");
            End(run, "SKYREACH-REGRESSION\n" + DoneLine);
            await MergeAsync(tasks, id, MergeState.Merged);
            await UntilAsync(() => tasks.Merges.Find(id)?.Regression == (RegressionState)expected, "recorded");
            Assert.True(InMain(commit));
            Assert.Equal(1, runs);
            Assert.Equal((RegressionState)expected != RegressionState.Passed, tasks.Merges.Find(id)!.NeedsUser);
        }
        var saved = new BranchMerges(_state);
        Assert.Equal(expected, saved.Find(id)!.Regression);
        saved.Update(id, m => m with { Regression = RegressionState.Running });
        Assert.Equal(RegressionState.Missing, new BranchMerges(_state).Find(id)!.Regression);
    }

    [Fact]
    public void RegressionScopeAndEnvironmentArePartOfCoverage()
    {
        var key = AgentTasks.RegressionKey("repo", "a", "all");
        Assert.NotEqual(key, AgentTasks.RegressionKey("repo", "a", "focused"));
        Assert.NotEqual(key, AgentTasks.RegressionKey("repo", "b", "all"));
        Assert.Equal(key, AgentTasks.RegressionKey("repo", "a", "all"));
        Assert.False(BranchMerges.CompleteResults(_project));
        Write(_project, "a.trx", """<TestRun><ResultSummary outcome="Completed"><Counters total="2" passed="1" failed="0" executed="1"/></ResultSummary></TestRun>""");
        Assert.False(BranchMerges.CompleteResults(_project));
        Write(_project, "a.trx", """<TestRun><ResultSummary outcome="Completed"><Counters total="1" passed="1" failed="0" executed="1"/></ResultSummary></TestRun>""");
        Assert.True(BranchMerges.CompleteResults(_project));
        Assert.False(BranchMerges.CompleteResults(_project, started: 2));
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
