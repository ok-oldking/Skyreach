using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A blocked merge reaches the main chat once, which can let the same work go on without the user.</summary>
[Collection("Merges 2")]
public sealed class MergeStatusTests : ParallelWork
{
    [Fact]
    public async Task ABlockedMergeWakesTheChatOnceAndItsWorkCanGoOnInItsWorktree()
    {
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks, "Accounts");
        Git(run.Folder, "rm", "-q", "old.txt");
        Git(run.Folder, "commit", "-q", "-m", "Accounts");
        Write(run.Folder, "other.txt", "uncommitted");
        End(run);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Commit);

        AgentReport? blocked = null;
        await UntilAsync(() =>
        {
            while (tasks.NextReport() is { } next)
            {
                if (next.Id.Contains("merge:")) { blocked = next; return true; }
                tasks.Reported(next.Id);
            }
            return false;
        }, "the blocked merge");
        Assert.Null(blocked!.Say);
        var update = JsonSerializer.Deserialize<JsonElement>(blocked.Text[(blocked.Text.IndexOf("\n{", StringComparison.Ordinal) + 1)..(blocked.Text.LastIndexOf('}') + 1)]).Items("updates").Last();
        Assert.Equal((id, "merge is blocked", "commit"), (update.Str("task_id"), update.Str("state"), update.Str("needs")));
        Assert.True(update.Bool("may_continue"));
        tasks.BeginReport(blocked.Id, away: true);
        tasks.Reported(blocked.Id);
        Assert.Null(tasks.NextReport());

        // Only the chat with the worktree can go on, and pushing or merging by hand is not offered here.
        Task<ToolResult> InReport(string tool, object args) => tasks.AskAsync(tool, JsonSerializer.SerializeToElement(args), false, default);
        Assert.True((await InReport(AgentTools.Send, new { project = _project, continues = id, message = "Add the other file", summary = "Mend" })).Error);
        Assert.True((await InReport(AgentTools.Integrate, new { id })).Error);
        var sent = await InReport(AgentTools.Send, new { chat = run.Chat, continues = id, message = "Add the other file", summary = "Mend" });
        Assert.False(sent.Error, sent.Text);
        var mending = await StartedAsync("Add the other file");
        Assert.Equal(run.Folder, mending.Folder);
        Write(mending.Folder, "other.txt", "other\n");
        Commit(mending.Folder, "Mend", "other.txt");
        End(mending);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(File.Exists(Path.Combine(_project, "other.txt")));
        Assert.Contains("automatic attempt 1 of 2", tasks.News(fromUser: true));
    }
}
