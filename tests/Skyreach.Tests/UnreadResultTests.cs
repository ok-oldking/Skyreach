using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A task that was completed with something to read stays unread until the user has opened its result.</summary>
public sealed class UnreadResultTests : ParallelWork
{
    private const string Review = "## Review of PR 12\n\nTwo problems were found.";

    private static AgentTaskView? View(AgentTasks tasks, string id) => tasks.Snapshot().SingleOrDefault(t => t.Id == id);

    private async Task<string> EndAsync(AgentTasks tasks, string message, string answer)
    {
        var id = await SendAsync(tasks, new { project = _project, app = "claude", message, summary = message, work = AgentTools.WorkRead, dispatch = "immediate" });
        var run = await StartedAsync(message);
        Assert.False(View(tasks, id)!.Unread);
        run.Answer = answer;
        run.Finish();
        await ReportAsync(tasks, id);
        return id;
    }

    [Fact]
    public async Task EachResultIsReadByItselfAndStaysReadAfterARestart()
    {
        string first, second, empty;
        await using (var tasks = Tasks())
        {
            first = await EndAsync(tasks, "First", Review + "\n\nSKYREACH: done | Two problems.");
            second = await EndAsync(tasks, "Second", "One problem was found.");
            empty = await EndAsync(tasks, "Third", "SKYREACH: done | All is well.");
            // Telling the chat about it is not reading it.
            Assert.Equal((true, true, false), (View(tasks, first)!.Unread, View(tasks, second)!.Unread, View(tasks, empty)!.Unread));
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Assert.Equal((true, true), (View(tasks, first)!.Unread, View(tasks, second)!.Unread));
            tasks.MarkRead("unknown");
            tasks.MarkRead(first);
            Assert.Equal((false, true), (View(tasks, first)!.Unread, View(tasks, second)!.Unread));
            Assert.Equal(AgentTaskStage.Completed, View(tasks, first)!.Stage);
        }
        await using var later = Tasks();
        later.Start();
        Assert.False(View(later, first)!.Unread);
        Assert.True(View(later, second)!.Unread);
        // The result is still there.
        Assert.Equal((Review, true), (later.Read(first)!.Text, later.Read(first)!.IsResult));
    }

    [Fact]
    public async Task AnUnreadResultOutlastsTheFinishedTasksAfterIt()
    {
        await using var tasks = Tasks();
        var first = await EndAsync(tasks, "First", Review);
        List<string> others = [];
        for (var i = 0; i < 12; i++) others.Add(await EndAsync(tasks, "Later" + i, "SKYREACH: done | Fine."));
        Assert.True(View(tasks, first)!.Unread);
        // What was read or has nothing to read has the usual limit.
        tasks.MarkRead(first);
        Assert.Null(View(tasks, first));
        Assert.Equal(10, tasks.Snapshot().Count);
        Assert.Equal(Review, tasks.Read(first)!.Text);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("SKYREACH: done | The review is done.", false)]
    [InlineData("**The review is done.**\n\nSKYREACH: done | The review is done.", false)]
    [InlineData("Done.\n\nSKYREACH: done | The review is done.", false)]
    [InlineData("任务已完成。\nSKYREACH: done | 已检查。", false)]
    [InlineData("SKYREACH-CHECK a1 | pass | abc | Debug | Tests\nSKYREACH: done | Checked.", false)]
    [InlineData("✅", false)]
    [InlineData("No problems in PR 12.", true)]
    [InlineData("PR 12 没有发现问题。\nSKYREACH: done | 已完成审核。", true)]
    [InlineData("## Review\n\nDone.\n\nSKYREACH: done | Done.", true)]
    public void OnlyTextBesideTheStatusIsOutput(string answer, bool output) => Assert.Equal(output, TaskOutcome.HasOutput(answer));

    [Theory]
    [InlineData("## Review\nDone.\nSKYREACH-CHECK a1 | pass | abc | debug | all tests passed", "Reviewed.", false)]
    [InlineData("更新已保存，检查通过。", "已更新。", false)]
    [InlineData("Updated `settings.json`.", "Settings updated.", false)]
    [InlineData("No problems in PR 12.", "Reviewed PR 12.", false)]
    [InlineData("Build succeeded.\nTests passed.", null, false)]
    [InlineData("**All changes are committed locally and all checks passed.**", "All changes are committed locally and all checks passed.", false)]
    [InlineData("## Findings\n- Expired sessions can still create orders.\n- Retry charges the same order twice.", "Two issues found.", true)]
    [InlineData("登录耗时从 3 秒降到 1 秒。\n冷启动仍会加载整个历史记录。", "测试完成。", true)]
    [InlineData("Cache.cs:42 returns a stale token after logout.", "One issue found.", true)]
    [InlineData("See [measurements](results.csv)", "Measurements ready.", true)]
    public void OnlySubstantiveDetailsNeedATopCard(string body, string? spoken, bool expected) =>
        Assert.Equal(expected, TaskOutcome.HasDetails(body, spoken));
}
