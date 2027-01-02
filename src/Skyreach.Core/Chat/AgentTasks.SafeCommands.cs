using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

/// <summary>
/// Approves a clearly harmless command of a task without the user, when they turned that on. Two checks have to agree: the closed list in
/// <see cref="SafeCommand"/> and the assessment of the main chat. Only the cleanup of what the same turn of the task made, with proof for all of it,
/// needs no assessment. Everything else goes to the user with the reason.
/// </summary>
public sealed partial class AgentTasks
{
    private const int ShownDecisions = 20, KeptAdvice = 200;
    private static readonly TimeSpan ReviewerPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>The user's setting. Only <see cref="Configuration.AppSettings.ApproveSafeCommands"/> sets it, and no tool of an agent.</summary>
    public bool ApproveSafeCommands
    {
        get => _approveSafe;
        set
        {
            lock (_gate)
            {
                if (_approveSafe == value) return;
                _approveSafe = value;
                _approvalVersion++;
            }
        }
    }
    private long _approvalVersion;
    private volatile bool _approveSafe;
    /// <summary>Whether the main chat can assess commands at all, so that it is worth waiting for the end of its reply.</summary>
    internal Func<bool>? MainCanReview { get; set; }

    /// <summary>What must not be approved without the user any more.</summary>
    /// <param name="ByUser">The user refused it, which counts for all of the task and for the same operations in its project. Otherwise the main chat
    /// advised against it, and only the same operations of that chat are left to the user, so that asking again until it agrees does not help.</param>
    internal sealed record CommandRefusal(string Chat, string Project, string[] Operations, bool ByUser);
    private List<CommandRefusal>? _refusals;
    private bool _refusalsLost;
    private string RefusalsPath => Path.Combine(Path.GetDirectoryName(_path)!, "command-refusals.json");

    // Call these inside _gate.

    private List<CommandRefusal> Refusals
    {
        get
        {
            if (_refusals != null) return _refusals;
            _refusals = SavedFile.Read<List<CommandRefusal>>(RefusalsPath);
            // Without them, a refused command could be approved. The file stays for the user to look at.
            _refusalsLost = _refusals == null && File.Exists(RefusalsPath) || _refusals?.Any(r => r is not { Chat: not null, Project: not null, Operations: not null }) == true;
            return _refusals = _refusalsLost ? [] : _refusals ?? [];
        }
    }

    private void RememberRefusal(AgentTask task, CodexCommandReview request, IEnumerable<string> operations, bool byUser)
    {
        var refusal = new CommandRefusal(request.Thread, task.Folder, operations.Order(StringComparer.Ordinal).ToArray(), byUser);
        var known = Refusals;
        if (known.Any(r => r.ByUser == byUser && r.Chat == refusal.Chat && r.Project == refusal.Project && r.Operations.SequenceEqual(refusal.Operations))) return;
        known.Add(refusal);
        // What the user refused is never dropped.
        if (known.Count(r => !r.ByUser) > KeptAdvice) known.Remove(known.First(r => !r.ByUser));
        // Otherwise it would be forgotten with the next start.
        if (!_refusalsLost && !SavedFile.Write(RefusalsPath, known)) _refusalsLost = true;
    }

    private CommandConcern RefusalOf(AgentTask task, CodexCommandReview request, IReadOnlyList<string> operations)
    {
        var known = Refusals;
        if (_refusalsLost) return CommandConcern.MemoryLost;
        // Work that goes on in another chat is still the same work.
        var chats = Chain(task).SelectMany(t => new[] { t.Chat, t.OldChat }).Append(request.Thread).Where(c => c is { Length: > 0 }).ToHashSet();
        if (known.Any(r => r.ByUser && (chats.Contains(r.Chat) || r.Project.Equals(task.Folder, StringComparison.OrdinalIgnoreCase) && r.Operations.Intersect(operations).Any()))) return CommandConcern.Refused;
        return known.Any(r => !r.ByUser && chats.Contains(r.Chat) && r.Operations.Intersect(operations).Any()) ? CommandConcern.RefusedBefore : CommandConcern.None;
    }

    private void Decided(AgentTask task, string text)
    {
        task.Decisions.Add(new($"command:{Guid.NewGuid():N}", text, null, UtcNow, false));
        if (task.Decisions.Count > ShownDecisions) task.Decisions.RemoveAt(0);
        Save();
    }

    private static List<AgentTaskStep> DecisionsOf(AgentTask task) => [.. task.Decisions];

    private bool CanDecide(AgentTask task, CodexCommandReview request) => _approveSafe && !_closing && !_denied && !request.Answer.IsCompleted
        && task is { Ended: null, Followed: false, Here: null, Integrates: "", Dismissed: false } && !task.Stop.IsCancellationRequested && task.Chat == request.Thread && _tasks.Contains(task);

    /// <summary>Approves this one request, or tells why the user has to decide. It never refuses one, and never answers with more than "accept".</summary>
    private async Task<(CommandConcern Concern, CommandAssessment? Assessment)> ApproveSafeAsync(AgentTask task, CodexCommandReview request,
        long version, TestGrant? grant)
    {
        string folder;
        string? top;
        (string Message, int Added) asked;
        lock (_gate)
        {
            if (!CanDecide(task, request)) return (CommandConcern.Changed, null);
            (folder, top, asked) = (FolderOf(task), task.Place?.Top, (task.Message, task.Added.Count));
        }
        CommandAssessment? assessment = null;
        using var timeout = new CancellationTokenSource(AssessmentTimeout, _clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(task.Stop.Token, _shutdown.Token, timeout.Token);
        // Call this inside _gate.
        bool IsSame() => CanDecide(task, request) && !limit.IsCancellationRequested && _approvalVersion == version && (task.Message, task.Added.Count) == asked
            && FolderOf(task) == folder && task.Place?.Top == top;
        try
        {
            async Task<SafeCommand> LookAsync()
            {
                if (grant != null)
                    return new(grant.Operation.Matches(request) ? CommandConcern.None : CommandConcern.Changed,
                        SafeCommand.Mentioned(request.Data.Str("command")), grant.Operation.Script);
                var command = SafeCommand.Check(request, folder, task.Read);
                if (command.Concern != CommandConcern.None) return command;
                return command with { Concern = await command.GitConcernAsync(folder, top, request.Data.Str("cwd"), limit.Token) };
            }
            var safe = await Task.Run(LookAsync, limit.Token).WaitAsync(limit.Token);
            // A previous refusal is binding. Never poll the guardian until it changes its mind.
            lock (_gate)
                if (RefusalOf(task, request, safe.Operations) is not CommandConcern.None and var previous) return (previous, null);

            if (grant == null && safe is { Concern: CommandConcern.None, Build: not null })
            {
                // Decided by what Skyreach itself saw. When any of it is missing, the request goes the same way as every other one.
                var still = await Task.Run(LookAsync, limit.Token).WaitAsync(limit.Token);
                if (still.Concern == CommandConcern.None && still.Script == safe.Script && still.Build == safe.Build)
                    lock (_gate)
                    {
                        if (IsSame() && RefusalOf(task, request, safe.Operations) == CommandConcern.None && request.Builds?.Consume(safe.Build) == true && AcceptCleanup(task, request, safe))
                            return (CommandConcern.None, null);
                    }
                if (request.Answer.IsCompleted) return (CommandConcern.Changed, null);
                safe = safe with { Concern = CommandConcern.Changed, Build = null, CleanupGap = "changed during the check" };
            }
            if (safe.CleanupGap.Length > 0) Log.Info($"Task {task.Id} Codex command review: not a cleanup that the local check can approve ({safe.CleanupGap}).");

            // Local classifications are inputs to this assessment. Even potentially destructive commands
            // get one independent verdict. A verdict alone cannot establish safety or grant permission.
            var (concern, verdict, main) = await ReviewAsync(request, safe.Concern, limit.Token);
            assessment = verdict;
            if (assessment is { Permits: false } && !request.Answer.IsCompleted)
                lock (_gate) RememberRefusal(task, request, safe.Operations, byUser: false);
            if (concern != CommandConcern.None || main == null || assessment is not { Permits: true }) return (concern, assessment);

            var same = await Task.Run(LookAsync, limit.Token).WaitAsync(limit.Token);
            if (same.Concern != CommandConcern.None) return (same.Concern, assessment);
            if (same.Script != safe.Script || same.Build != safe.Build || !main.Current() || MainReviewer?.Invoke() is not { } latest || latest.Session != main.Session || latest.Thread != main.Thread
                || latest.Server != main.Server || latest.Inputs != main.Inputs) return (CommandConcern.Changed, assessment);
            lock (_gate)
            {
                if (!IsSame() ||
                    grant != null && (!ReferenceEquals(grant, task.Grant) || !grant.Covers(task, main, request))) return (CommandConcern.Changed, assessment);
                if (RefusalOf(task, request, safe.Operations) is not CommandConcern.None and var refused) return (refused, assessment);
                if (!request.Decide(true)) return (CommandConcern.Changed, assessment);
                var shown = CheckOutput.Clean(safe.Script.ReplaceLineEndings(" "));
                Decided(task, grant != null ? T("Approved once automatically, as you allowed with /authorize-test.") :
                    T("Approved once automatically: {0} · Harmless by the local check, low risk and part of the task by the main chat.", shown.Length > 200 ? shown[..200] + "…" : shown));
                Log.Info($"Task {task.Id} Codex command review: automatic accept once ({string.Join(", ", safe.Operations)}). Local check passed, main chat: low risk, fits the task.");
                return (CommandConcern.None, assessment);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Like above, nothing of the request and no message of the server goes into the log.
            Log.Info($"Task {task.Id} automatic command check failed ({error.GetType().Name}).");
            return (CommandConcern.Unavailable, assessment);
        }
        finally { limit.Cancel(); }
    }

    /// <summary>Call this inside _gate. The user gets one message, and only after Codex has the answer.</summary>
    private bool AcceptCleanup(AgentTask task, CodexCommandReview request, SafeCommand safe)
    {
        var names = safe.Build!.Paths.Split('\n').Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var name = CheckOutput.Clean(names[0] ?? "");
        if (name.Length > 60) name = name[..60] + "…";
        var item = names.Count > 1 ? T("{0} and {1} more", name, names.Count - 1) : name;
        var notice = new TaskNotice(task.Id, task.App, AppName(task.App), task.Label, TaskNoticeKind.CleanupApproved)
            { Cleanup = (Path.GetFileName(Path.TrimEndingDirectorySeparator(task.Folder)), item, Guid.NewGuid().ToString("N")) };
        request.OnAccepted = () => TaskNotice?.Invoke(notice);
        if (!request.Decide(true)) return false;
        Decided(task, T("Approved once automatically: deleting “{0}”, which this task made itself. Skyreach checked that on this PC.", item));
        Log.Info($"Task {task.Id} Codex command review: automatic accept once (cleanup of {names.Count} own items). Local proof of creation in this turn, no assessment.");
        return true;
    }

    private async Task<(CommandConcern Concern, CommandAssessment? Verdict, CommandReviewer? Main)> ReviewAsync(
        CodexCommandReview request, CommandConcern local, CancellationToken token, bool wait = true)
    {
        if (SafeCommand.Sensitive(request)) return (CommandConcern.Secrets, null, null);
        CommandReviewer? main;
        while ((main = MainReviewer?.Invoke()) == null)
        {
            if (!wait || MainCanReview?.Invoke() != true) return (CommandConcern.Unavailable, null, null);
            if (request.Answer.IsCompleted) return (CommandConcern.Changed, null, null);
            await Task.Delay(ReviewerPoll, _clock, token);
        }
        if (main.Thread == request.Thread || request.Answer.IsCompleted) return (CommandConcern.Unavailable, null, null);
        var callId = Guid.NewGuid().ToString("N");
        var review = main.AssessAsync(callId, request, token);
        if (await Task.WhenAny(review, request.Answer).WaitAsync(token) != review) return (CommandConcern.Changed, null, null);
        var verdict = await review;
        if (verdict == null || verdict.CallId != callId) return (CommandConcern.Unavailable, null, null);
        return (ApprovalPolicy.Assess(local, verdict), verdict, main);
    }
}
