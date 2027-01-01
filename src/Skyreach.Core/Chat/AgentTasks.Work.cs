using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>Numbers are stable within a source task. They are never renumbered on partial acceptance.</summary>
public sealed record WorkCriterion(int Number, string Owner, string Text, string? Target = null);
public sealed record WorkChange(DateTime At, string By, string Kind, WorkCriterion[] Before, string? Evidence);
public sealed record WorkLog(int Revision, WorkCriterion[] Open, WorkChange[] History)
{
    // A public job can still be observed without creating a reminder or a queue hold.
    public WorkCriterion[]? Watching { get; init; }
}
public sealed record PendingWork(string Owner, int Revision, WorkCriterion[] Criteria, string? Handling);

public sealed partial class AgentTasks
{
    private const string ItemPrefix = "SKYREACH-ITEM ";

    // Older answers are opaque. Don't guess an owner, split on punctuation or infer success from a title.
    private static string DescribeWork(IEnumerable<WorkCriterion> items) => string.Join("\n", items.Select(i => i.Text));

    private static WorkCriterion[] Criteria(AgentTask task) => task.Work?.Open is { Length: > 0 } open ? open :
        [new(1, task.Waiting ? "external" : "review", task.Attention ?? "")];

    private PendingWork? WorkOf(AgentTask task)
    {
        if (!task.IsOpen || task.Dismissed || task.Work == null) return null;
        var criteria = Criteria(task);
        var next = _tasks.FirstOrDefault(t => t.Ended == null && !t.IsDraft && !t.Dismissed &&
            (t.ResumesAction == task || t.Repairs == task.Id || Before(t).Any(p => p.ResumesAction == task || p.Repairs == task.Id)));
        // Assignment of a compound request is not a claim on every independent user action.
        // One that only waits has not taken anything over yet.
        var owner = next != null && Took(next) && (criteria.Length == 1 || criteria.All(c => c.Owner != "user")) ? "handling" :
            criteria.Any(c => c.Owner == "user") ? "user" :
            criteria.Any(c => c.Owner is "review" or "agent") ? "review" :
            criteria.Any(c => c.Owner == "external") ? "external" : "optional";
        return new(owner, task.Work?.Revision ?? 0, criteria, next?.Id);
    }

    private const string Retired = "retired";
    private static bool HasRetired(WorkLog? work) => work?.History.Any(c => c.Kind == Retired) == true;

    // The owner describes who can act, never whether a follow-up is needed.
    // Old reports have free text rather than an error code. Look only at an
    // outstanding point or explicit check evidence, not the narrative of a result.
    private const RegexOptions ErrorOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\b(fail(ed|s|ing|ure|ures)?|errors?|crash(ed|es|ing)?|broken|timed out|denied|refused|rejected|did not pass|does not work|cannot (build|start|connect))\b|失败|报错|错误|崩溃|异常退出|未通过|无法(启动|连接|构建)|被拒绝|超时", ErrorOptions)]
    private static partial Regex ErrorWords();

    [GeneratedRegex(@"\b(no|zero|0|without|if|unless|whether|resolved|fixed)\b[^.,;\n]{0,28}\b(fail\w*|errors?|crash\w*)\b|" +
        @"\b(errors?|failures?|crash(es)?) (were |are |is )?(resolved|fixed|handling|diagnosis|reporting|messages?|recovery|logs?)\b|" +
        @"(没有|无|若|如果|已修复|是否|0 个?)[^，。；\n]{0,10}(失败|报错|错误|崩溃)|(失败|报错|错误|崩溃)(处理|诊断|提示|已修复|已解决)", ErrorOptions)]
    private static partial Regex NotAnError();

    private static bool ReportsError(string? text) => !string.IsNullOrEmpty(text) &&
        !text.StartsWith("Verification outstanding for ", StringComparison.OrdinalIgnoreCase) &&
        !text.StartsWith("以下需求仍待验证：", StringComparison.Ordinal) &&
        ErrorWords().IsMatch(NotAnError().Replace(text, ""));

    private IEnumerable<AgentTask> BlockedBy(AgentTask task) => _tasks.Where(t =>
        t is { Ended: null, IsDraft: false, JoinedTo.Length: 0 } && t != task &&
        (t.After == task.Id || Needed(t) == task));

    private string[]? BlockedTasks(AgentTask task) =>
        task.Ended != null && BlockedBy(task).Select(t => $"{t.Label} ({t.Id})").ToArray() is { Length: > 0 } names ? names : null;

    private const string Continued = "continued";
    private static bool HasContinuation(AgentTask task) => task.Work?.History.Any(h => h.Kind == Continued) == true;
}
