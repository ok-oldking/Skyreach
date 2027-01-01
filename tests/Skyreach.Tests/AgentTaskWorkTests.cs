using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    [Theory]
    [InlineData("Investigation needs implementation.\nSKYREACH: incomplete | Not finished.")]
    [InlineData("Investigation needs implementation.\nSKYREACH-ITEM agent | Implement it\nSKYREACH: attention | Not finished.")]
    public async Task NoNewEngineeringBacklogOrFalseSuccess(string answer)
    {
        var codex = new Codex(_wow) { Answer = answer };
        await using var tasks = Tasks(codex);
        tasks.Start();
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Build", when = "now", summary = Asked }));
        codex.Status = "completed";
        var report = await ReportAsync(tasks);
        Assert.True(AgentReport.Task(report.Text) is { IsUnresolved: true, IsDone: false, Work: null });
        tasks.Reported(report.Id);
        Assert.Null(tasks.NextReport());
        Assert.True((await Call(tasks, "task_status", new { list = "follow_ups" })).Error);
        Assert.StartsWith("Investigation needs implementation.", tasks.Read(id)!.Text);
    }

}
