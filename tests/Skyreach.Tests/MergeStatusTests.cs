using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

[Collection("Merges 2")]
public sealed class MergeStatusTests : ParallelWork
{
    [Fact]
    public async Task BlockedMergeHasLocalActionsAndCannotLaunchAnAutonomousRetry()
    {
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks, "Accounts");
        Git(run.Folder, "rm", "-q", "old.txt");
        Git(run.Folder, "commit", "-q", "-m", "Accounts");
        Write(run.Folder, "other.txt", "uncommitted");
        End(run);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Commit);

        while (tasks.NextReport() is { } report)
        {
            Assert.Equal(id, report.Id);
            tasks.Reported(report.Id);
        }
        Assert.Contains(tasks.Snapshot(), row => row.MergeActions.Length > 0);
        Task<ToolResult> InReport(string tool, object args) => tasks.AskAsync(tool, JsonSerializer.SerializeToElement(args), false, default);
        Assert.True((await InReport(AgentTools.Send, new { project = _project, continues = id, message = "Add the other file", summary = "Mend" })).Error);
        Assert.True((await InReport(AgentTools.Integrate, new { id })).Error);
        var sent = await InReport(AgentTools.Send, new { chat = run.Chat, continues = id, message = "Add the other file", summary = "Mend" });
        Assert.True(sent.Error);
        Assert.False(File.Exists(Path.Combine(_project, "other.txt")));
    }
}
