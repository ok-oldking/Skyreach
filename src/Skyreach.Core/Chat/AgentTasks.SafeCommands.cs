using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

/// <summary>
/// Approves a clearly harmless command of a task without the user, when they turned that on. Two checks have to agree: the closed list in
/// <see cref="SafeCommand"/> and the assessment of the main chat. Everything else goes to the user with the reason.
/// </summary>
public sealed partial class AgentTasks
{
    private const int ShownDecisions = 20, KeptAdvice = 200;
    private static readonly TimeSpan ReviewerPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>The user's setting. Only <see cref="Configuration.AppSettings.ApproveSafeCommands"/> sets it, and no tool of an agent.</summary>
    public bool ApproveSafeCommands { get => _approveSafe; set => _approveSafe = value; }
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
    private async Task<(CommandConcern Concern, CommandAssessment? Assessment)> ApproveSafeAsync(AgentTask task, CodexCommandReview request)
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
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(task.Stop.Token, _shutdown.Token);
        limit.CancelAfter(AssessmentTimeout);
        try
        {
            // The files on disk count too, so all of it runs again right before the approval.
            async Task<(CommandConcern Concern, SafeCommand Command)> LookAsync()
            {
                var command = SafeCommand.Check(request, folder, task.Read);
                if (command.Concern == CommandConcern.None)
                    lock (_gate) command = command with { Concern = RefusalOf(task, request, command.Operations) };
                return (command.Concern != CommandConcern.None ? command.Concern : await command.GitConcernAsync(folder, top, request.Data.Str("cwd"), limit.Token), command);
            }
            var (concern, safe) = await Task.Run(LookAsync, limit.Token).WaitAsync(limit.Token);
            if (concern != CommandConcern.None) return (concern, null);

            CommandReviewer? main;
            while ((main = MainReviewer?.Invoke()) == null)
            {
                if (MainCanReview?.Invoke() != true) return (CommandConcern.Unavailable, null);
                await Task.Delay(ReviewerPoll, limit.Token);
            }
            // The main chat decides about others, never about itself.
            if (main.Thread == request.Thread) return (CommandConcern.Unavailable, null);
            var callId = Guid.NewGuid().ToString("N");
            var review = main.AssessAsync(callId, request, limit.Token);
            if (await Task.WhenAny(review, request.Answer).WaitAsync(limit.Token) != review) return (CommandConcern.Changed, null);
            assessment = await review;
            if (assessment == null || assessment.CallId != callId) return (CommandConcern.Unavailable, null);
            if (!assessment.Permits)
            {
                lock (_gate) RememberRefusal(task, request, safe.Operations, byUser: false);
                return (assessment is { Outcome: "allow", Risk: "low" } ? CommandConcern.NotAsked : CommandConcern.Risk, assessment);
            }

            var (now, same) = await Task.Run(LookAsync, limit.Token).WaitAsync(limit.Token);
            if (now != CommandConcern.None) return (now, assessment);
            if (same.Script != safe.Script || !main.Current() || MainReviewer?.Invoke() is not { } latest || latest.Session != main.Session || latest.Thread != main.Thread
                || latest.Server != main.Server || latest.Inputs != main.Inputs) return (CommandConcern.Changed, assessment);
            lock (_gate)
            {
                if (!CanDecide(task, request) || limit.IsCancellationRequested || (task.Message, task.Added.Count) != asked || FolderOf(task) != folder) return (CommandConcern.Changed, assessment);
                if (RefusalOf(task, request, safe.Operations) is not CommandConcern.None and var refused) return (refused, assessment);
                if (!request.Decide(true)) return (CommandConcern.Changed, assessment);
                var shown = CheckOutput.Clean(safe.Script.ReplaceLineEndings(" "));
                Decided(task, T("Approved once automatically: {0} · Harmless by the local check, low risk and part of the task by the main chat.", shown.Length > 200 ? shown[..200] + "…" : shown));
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
}
