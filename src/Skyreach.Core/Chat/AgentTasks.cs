using System.Text.Encodings.Web;
using System.Text.Json;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

/// <summary>
/// Finds the user's other Codex, Claude Code and Antigravity chats, sends them tasks and waits for the results. It can also follow a turn that
/// is already running there. Each task has its own process, so it goes on while Skyreach's chat does something else. The agent in Skyreach's chat
/// decides what runs side by side, what waits and what is added to a running task. Skyreach only tells it what is possible and how far
/// each message got. It never turns one choice into another. Only IDs, titles and short summaries are saved: after a restart the rest is
/// read from the chat. The exceptions are a task whose message is nowhere else yet, such as one that waits for another one, and a task that was
/// interrupted: see <see cref="Interrupted"/>.
/// </summary>
public sealed partial class AgentTasks : IAgentTools, IAsyncDisposable
{
    private const int KeptInterrupted = 20, KeptDone = 20, KeptSettled = 50;
    private const int MostRunning = 20, ShownChats = 15, AllChats = 40;
    internal const string ClosedEarly = "Skyreach was closed before this task finished. Its chat shows how far it got.";
    /// <summary>Nothing went wrong that anyone knows of, but nothing shows that the work was finished either.</summary>
    internal const string NoAnswer = "It ended without a final answer, so it is not known whether the work is finished.";
    internal const string Unverified = "unverified";
    internal const string ClosedFirst = "Skyreach was closed first.";
    private const string UnknownProject = "Unknown project. Use a folder from find_chats.";
    private static readonly TimeSpan InactiveAfter = TimeSpan.FromDays(21);
    private static readonly TimeSpan Forget = TimeSpan.FromDays(7);
    /// <summary>The conversation still shows the old report, which looks unresolved again once nobody knows that it was settled.</summary>
    private static readonly TimeSpan ForgetSettled = TimeSpan.FromDays(30);
    private static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(2);
    internal static TimeSpan Patience = TimeSpan.FromHours(12);

    internal sealed record Saved(string Id, string Chat, string ClientId, DateTime Created, bool RanHere, string App = Codex, bool Followed = false,
        string Summary = "", string Title = "", string Folder = "", string? After = null, string? Message = null, List<SavedAddition>? Added = null, ModelRun? Run = null, string? Continues = null, RunOf? Scheduled = null,
        DateTime? ResumeAt = null, int ResumeCount = 0, int ImmediateLimitRetries = 0, bool ResumeDelivered = false, bool IsPostResetRetry = false, string? Problem = null, string? Written = null, TokenUse? Tokens = null, int Recoveries = 0,
        bool IsDraft = false, string? DraftNotes = null, string? OldChat = null, string? MovedFrom = null, string? Hash = null, string? Selection = null, ModelChoice? Overrides = null, ModelUse? Actual = null, bool Pc = false,
        bool Read = false, string? Shares = null, WorkPlace? Place = null, bool Waits = false, string? Integrates = null, string? Awaited = null, string? ModelNote = null, bool HoldMerge = false, Development? Development = null, DevelopmentResult? Outcome = null, string? Repairs = null,
        DateTime? Began = null, TimeSpan? Waited = null, DateTime? WaitsSince = null, TimeSpan? Worked = null, TimeSpan? InQueue = null, bool Hidden = false, List<AgentTaskStep>? Decisions = null, string? QueueKey = null, string? InvestigationId = null, string? OptimizationKey = null, Recommendation? Recommended = null, bool PickedAgent = false, bool NewSession = false, string? Conversation = null, LeftSession? Left = null, SyncWork? Sync = null, string? Handed = null, LimitOffer? Offer = null, CheckoutHold? Checkout = null, LimitChange? LimitChange = null, bool LimitLocked = false);
    /// <summary>
    /// A task that failed or was stopped, kept for a week so that a later one can continue it, also after a restart. It has the texts too, because
    /// the chat goes on in the same place, and what came before the interruption could no longer be told apart there. One that was completed is here
    /// without its texts, so that its ID and its chat are still known. It keeps them while something is open that the user has not taken away.
    /// </summary>
    internal sealed record Interrupted(string Id, string App, string Chat, DateTime Created, DateTime EndedAt, string Ended, string Problem, string Summary, string Title, string Folder,
        string Message, string Written, string? Continues, TokenUse? Tokens = null, RunOf? Scheduled = null, Delivery Delivery = Delivery.Active, string? ClientId = null, string? OldChat = null, string? MovedFrom = null, ModelChoice? Overrides = null, ModelUse? Actual = null, bool Pc = false, bool Read = false, WorkPlace? Place = null, string? Attention = null, bool Waiting = false, string? ResolvedBy = null, string? SupersededBy = null, bool? Done = null, string? ResumesAction = null, string? PublicRun = null, string? Reminder = null, string? Evidence = null, DateTime? SettledAt = null, WorkLog? Work = null, bool Dismissed = false, Development? Development = null, bool HoldMerge = false, string? Repairs = null,
        TimeSpan? Worked = null, TimeSpan? InQueue = null, bool Hidden = false, List<AgentTaskStep>? Decisions = null, string? OptimizationKey = null, string? InvestigationId = null, ApiUsage? Usage = null, bool Unread = false, SyncWork? Sync = null, string? Handed = null);
    internal sealed record SavedAddition(string Summary, Delivery State, string? Text = null);
    internal const string Codex = "codex", Claude = "claude", Gone = "The chat no longer exists.", TurnGone = "This turn is no longer in the chat.",
        TooLong = "The task took too long.", AppClosed = "The app that ran this was closed before it finished.",
        BecameBusy = "The chat is working on something else.";

    /// <summary>What was added to a task while it ran, and how far it got.</summary>
    private sealed class Addition(string text, string summary)
    {
        public readonly string Text = text, Summary = summary;
        public Delivery State;
    }

    private sealed class AgentTask(string app, string id, string chat, string clientId, DateTime created)
    {
        public volatile string App = app;
        public string Selection = "";
        public readonly string Id = id;
        public volatile string Chat = chat, ClientId = clientId;
        public readonly DateTime Created = created;
        public readonly CancellationTokenSource Stop = new();
        /// <summary>Send nothing if the chat turns out to be busy.</summary>
        public bool Now;
        public volatile Delivery Delivery;
        /// <summary>Its message has arrived, also before the last start. It stays while Skyreach looks for the turn again.</summary>
        public volatile bool Reached;
        /// <summary>The blocked task, or the merge with <see cref="MergePrefix"/>, that this one replaces or repairs, as the agent said. "" for none.</summary>
        public volatile string Repairs = "";
        /// <summary>Use it inside the lock.</summary>
        public readonly List<Addition> Added = [];
        /// <summary>A tool call still waits for this task and tells how it went, so a report would come twice.</summary>
        public bool Answering;
        /// <summary>It has ended, and its schedule is not told yet, or Skyreach still looks at what it left. The report has both.</summary>
        public bool Settling;
        public string Title = "", Folder = "", Message = "", Result = "";
        /// <summary>What the user asked for, in the user's language.</summary>
        public string Summary = "";
        /// <summary>The task that has to be completed before this one is sent. The user asked for both in one message.</summary>
        public string? Conversation;
        public volatile string? After;
        /// <summary>It is from before the last start, and Skyreach has not found its turn again yet.</summary>
        public bool Rejoined;
        public DateTime? EndedAt;
        /// <summary>When a task that waited for another one was sent.</summary>
        public DateTime? StartedAt;
        /// <summary>When the agent began to work on it, after every queue. Null when nobody knows.</summary>
        public DateTime? Began;
        /// <summary>How long it had worked when a usage limit held it, or before the last start when it had ended by then. The wait after that is no work.</summary>
        public TimeSpan? Worked;
        /// <summary>How long it has waited for the user since it began, and since when it does now. That is no work either. See <see cref="CountWait"/>.</summary>
        public TimeSpan Waited;
        public DateTime? WaitsSince;
        /// <summary>Skyreach saw it work since the last start, so it also knows when it ended.</summary>
        public bool SeenAtWork;
        /// <summary>When it was sent to wait for another task, whose end sets <see cref="StartedAt"/>.</summary>
        public DateTime? QueuedAt;
        /// <summary>How long it waited in every queue before it began.</summary>
        public TimeSpan? InQueue;
        /// <summary>It was sent before the last start, and may have begun or even ended while Skyreach was closed.</summary>
        public bool SentBefore;
        /// <summary>The user took it off the list.</summary>
        public bool Dismissed;
        /// <summary>The user took its card off the list while it paused the queue. It still pauses that, and what is open stays open.</summary>
        public bool Hidden;
        /// <summary>It was completed with something to read, and the user has not opened that yet.</summary>
        public bool Unread;
        /// <summary>Never empty, so that the user always knows what a line is about.</summary>
        public string Label => Integrates.Length > 0 ? Localization.Localizer.T("Merge: {0}", Summary)
            : (IsOpen ? null : Earlier?.Label) ?? FirstText(Summary, ClaudeSessions.Preview(Message), Title, Path.GetFileName(Folder), Id);
        /// <summary>The interrupted task that this one goes on with, as the agent said. Both are one piece of work for the user.</summary>
        public AgentTask? Earlier;
        // A request to finish open work is not evidence that the action has been satisfied.
        public AgentTask? ResumesAction;
        /// <summary>The open action that the user gave to another agent or account together with this task, before it started. The two share no chat, so only this link tells what its verified result settles.</summary>
        public AgentTask? Handed;
        public string? ResolvedBy;
        public string? SupersededBy;
        /// <summary>What was open until <see cref="Settle"/>, and what showed that it is settled.</summary>
        public string? Reminder, Evidence;
        public DateTime? SettledAt;
        // Null for records written before completion evidence was retained.
        public bool? Done;
        /// <summary>Restored from task history.</summary>
        public bool Past;
        /// <summary>What the chat had written when a task ended without a result.</summary>
        public string? Written;
        /// <summary>What the user hears about a simple result, or null to use the body.</summary>
        public string? Say;
        // Acknowledging a turn prompt must not acknowledge the still-running task.
        public AgentReport? Prompt;
        public string? PromptAnswer;
        /// <summary>The user stopped it in the task list, so no answer of the agent tells that.</summary>
        public volatile bool StoppedInList;
        public AgentReport? StatePrompt;
        public readonly List<CommandPrompt> Commands = [];
        public TestGrant? Grant;
        public readonly HashSet<CodexCommandReview> Checking = [];
        public readonly HashSet<string> RefusedRequests = [];
        /// <summary>What was decided about its commands without the user, and what was left to them, oldest first.</summary>
        public readonly List<AgentTaskStep> Decisions = [];
        public CommandPrompt? PendingCommand => Commands.FirstOrDefault(c => !c.Request.Answer.IsCompleted);
        /// <summary>What the running task asked the user for, which the list shows also after it was told, and what the task did last before that.</summary>
        public string? Asked;
        // Reporting a question clears Prompt, but the same question can still be awaiting its answer.
        public string? QuestionId;
        public string AskedAfter = "";
        public int PromptNumber;
        /// <summary>What is still open, as the agent of a completed task said. "" when it did not say what, and null when it said nothing of that kind.</summary>
        public WorkLog? Work;
        public string? Attention;
        /// <summary>What is open is only something outside that still runs, and nothing the user is needed for.</summary>
        public bool Waiting;
        public string? PublicRun;
        /// <summary>It is over, but the work is not. It stays until dismissed or resolved by a successful continuation.</summary>
        public bool Unfinished => Ended == "completed" && Done != true && !IsOpen && ResolvedBy == null && SupersededBy == null && HasRetired(Work);
        public bool Represented => !IsOpen && Work?.History.LastOrDefault()?.Kind == Continued;
        public bool IsOpen => Ended == "completed" && Attention != null;
        public bool CanResumeAction => CanGoOn && !Waiting;
        /// <summary>A task can go on with what this one left open, also when that only waited for something outside.</summary>
        public bool CanGoOn => IsOpen && Delivery == Delivery.Active && !Dismissed && Scheduled == null && Chat.Length > 0;
        public void SetEarlier(AgentTask? prior)
        {
            if (prior is { IsOpen: true } || prior?.ResolvedBy == Id) ResumesAction = prior;
            else Earlier = prior;
        }
        /// <summary>The title of the chat that it was sent to, when that one had rested and a new one got the task.</summary>
        public volatile string? MovedFrom;
        /// <summary>The chat that the work was in before it went on in this one.</summary>
        public volatile string? OldChat;
        /// <summary>See <see cref="HashOf"/>. Only from before the last start.</summary>
        public string Hash = "";
        /// <summary>The answer to the call that sent it told that.</summary>
        public volatile bool MoveTold;
        /// <summary>What it used, once it has ended. Until then its relay tells.</summary>
        public volatile TokenUse? Tokens;
        public volatile ApiUsage? FinalUsage;
        public ApiUsage? Usage => FinalUsage ?? (Followed || Relay?.Usage is not { } value ? null :
            SentBefore || Rejoined || Recoveries > 0 || ResumeCount > 0 || Spent != null ? value with { Compactions = null, Average = null } : value);
        public volatile bool RanHere;
        /// <summary>The user's choice for this task, or null to leave the chat's model alone.</summary>
        public bool Pc;
        public PreparedAccess? Prepared;
        public AccessRequest? AccessRequest;
        /// <summary>It changes no files, so it works beside everything else.</summary>
        public bool Read;
        /// <summary>The user does not want its commits in the main branch yet.</summary>
        public bool HoldMerge;
        public volatile Development? Development;
        public string QueueKey = "";
        public volatile bool WaitingForResume;
        public string ProjectKey => Development?.Key ?? QueueKey;
        /// <summary>The task whose files this one works on, or "".</summary>
        public string Shares = "";
        /// <summary>The task that this one was sent to follow, or "". Unlike <see cref="After"/>, it stays when that one is completed.</summary>
        public string Awaited = "";
        /// <summary>Its copy of the last commit was made or checked since Skyreach started.</summary>
        public bool HasCopy;
        /// <summary>Where it works in a Git repository. It stays the same for all that goes on with the task.</summary>
        public volatile WorkPlace? Place;
        /// <summary>Keep non-serial requests durable between a clean recheck and dispatch.</summary>
        public volatile bool Rechecking;
        public volatile CheckoutHold? Checkout;
        public volatile string SyncNote = "";
        /// <summary>What its agent has to solve in the main branch before the task itself, or null.</summary>
        public volatile SyncWork? Sync;
        /// <summary>Its place in the queue, while it waits for its turn.</summary>
        public volatile WorkQueue<AgentTask>.Ticket? Ticket;
        /// <summary>What it holds until its outcome is known.</summary>
        public IDisposable? Turn;
        /// <summary>The task whose worktree this one brings into the project, or "". No agent does that.</summary>
        public string Integrates = "";
        /// <summary>How far that is.</summary>
        public volatile AgentStep? IntegrationStep;
        public ProjectLookup? Lookup;
        public CodexMcpHost? PcHost;
        public ModelChoice Overrides = new();
        public volatile ModelUse? Actual;
        public volatile ModelRun? Run;
        /// <summary>That the chat uses something else than the choice, or "".</summary>
        public volatile string ModelNote = "";
        /// <summary>Skyreach did not send this. It only reads along, so stopping it leaves the chat alone.</summary>
        public bool Followed;
        /// <summary>The schedule that started it, or that started what it continues.</summary>
        public RunOf? Scheduled { get => _scheduled ?? Earlier?.Scheduled; init => _scheduled = value; }
        private readonly RunOf? _scheduled;
        /// <summary>Skyreach's own chat does it. That shows the result itself, so nothing is reported.</summary>
        public OwnRun? Here;
        public volatile string Note = "";
        public string? Problem;
        /// <summary>Null while it runs.</summary>
        public volatile string? Ended;
        public bool Reported;
        /// <summary>What became of the tasks that waited for this one, for the report.</summary>
        public string? Next;
        /// <summary>When Skyreach will automatically resume this task after a usage limit reset, in UTC.</summary>
        public DateTime? ResumeAt;
        /// <summary>Who could do it instead while it waits for its limit. See <see cref="LimitOffer"/>.</summary>
        public LimitOffer? Offer;
        /// <summary>The message of the user that came before the offer.</summary>
        public int OfferTurn;
        /// <summary>The user gave it to another agent while it waited for its limit, so it does not go on because of a reset.</summary>
        public bool Switched;
        public LimitChange? LimitChange;
        public bool LimitLocked;
        public string? PendingApp => ResumeAt != null ? LimitChange?.App : null;
        public int ResumeCount;
        public int ImmediateLimitRetries;
        public bool ResumeDelivered;
        public bool IsPostResetRetry;
        /// <summary>True while this task is held before dispatch (awaiting confirmation or counting down).</summary>
        public bool IsDraft;
        public bool PickedAgent, NewSession, EditingRequest;
        /// <summary>The message of the user that came before they chose the agent on the card.</summary>
        public int PickedTurn;
        /// <summary>Its chat before it was given to another agent while it waited. That one cannot open it.</summary>
        public LeftSession? Left;
        // A reference only. This never takes over the investigation or resolves a reminder.
        public string? InvestigationId;
        // Recorded on the source, so editing, sending or cancelling cannot undo the decision.
        public string? OptimizationKey;
        /// <summary>What was left of the countdown when it last began or was held. Null for awaiting-confirmation drafts or after launch.</summary>
        public TimeSpan? Countdown;
        /// <summary>When a buffered draft launches automatically, in UTC. Null while the countdown is held, and without one.</summary>
        public DateTime? DispatchAt;
        /// <summary>The countdown has run since it was last set to its full length.</summary>
        public bool CountdownBegun;
        /// <summary>The full length of its countdown.</summary>
        public TimeSpan Buffer;
        /// <summary>What <see cref="DispatchPolicy"/> knows about the draft as it is now, and the message of the user that the agent had then.</summary>
        public DispatchAssessment? Assessment;
        public int AssessedTurn;
        /// <summary>The message was changed after that.</summary>
        public bool Stale;
        /// <summary>The user sends it themselves. Only what they say after that takes this back.</summary>
        public bool Held;
        public int HeldTurn;
        /// <summary>The message of the user that the agent answered when it made the draft. See <see cref="MaySendDraft"/>.</summary>
        public int DraftedTurn;
        /// <summary>What the agent found. Only <see cref="FitOf"/> tells whether that still counts.</summary>
        public Recommendation? Recommended;
        /// <summary>Concise user-language summary / key points shown on the draft card.</summary>
        public string DraftNotes = "";
        /// <summary>How often Skyreach went on in its chat after a temporary error of the provider. It counts for the whole task.</summary>
        public int Recoveries;
        /// <summary>It waits a moment for the provider before it goes on in its chat. It keeps its place, its files and its chat meanwhile.</summary>
        public volatile AgentStep? Recovery;
        /// <summary>What its turns before the latest one used and wrote.</summary>
        public volatile TokenUse? Spent;
        public volatile string Drafted = "";
        public TokenUse? Used => Tokens ?? (Spent is { } spent ? Relay?.Tokens is { } more ? spent + more : spent : Relay?.Tokens);
        public string WrittenSoFar => Drafted.Length == 0 ? Relay?.Written ?? "" : Relay?.Written is { Length: > 0 } more ? Drafted + "\n\n" + more : Drafted;
        /// <summary>Its message is being written or was sent, so nothing about the request can change any more.</summary>
        public bool Composed;
        /// <summary>The files that it probably changes, with what that was worked out from.</summary>
        public (string Message, TaskRequirement[]? Requests, string[]? Files, object? Project, IReadOnlyCollection<string> Found)? Expected;
        /// <summary>The waiting task that has this request now, or "".</summary>
        public volatile string JoinedTo = "";
        public IAgentRelay? Relay;
        public AgentTask With(IEnumerable<Addition> added, IEnumerable<AgentTaskStep>? decisions)
        {
            Added.AddRange(added);
            Decisions.AddRange(decisions ?? []);
            return this;
        }
        public string State => Represented || Unfinished && !IsOpen ? "incomplete" : Ended ?? (IsDraft ? (DispatchAt is { } sendAt ? $"pending dispatch (sends at {sendAt:O})" : Countdown is { } left ? $"pending dispatch (countdown {(CountdownBegun ? "paused" : "starts after the reply")}, {Math.Ceiling(left.TotalSeconds)}s left)" : "awaiting confirmation") : ResumeAt is { } at ? $"waiting for usage limit reset (resumes at {at:O})" : After is { } first ? $"waiting for task {first}" : Ticket?.Blocker is { } blocker ? $"waiting for task {blocker.Id} to finish with the same files or desktop" : Integrates.Length > 0 ? IntegrationStep?.Text ?? "waiting to start" : Recovery is { } pause ? pause.Text : Note.Length > 0 ? Waiting(Note) : Followed || Relay is { OwnsRunningTask: true } or { RunsElsewhere: true } ? "working" : "waiting to start");
        public bool Works => Ended == null && !IsDraft && Relay is { OwnsRunningTask: true } or { RunsElsewhere: true };
        public bool CanSteer => Works && Relay!.CanSteer;
        /// <summary>In another app only the user can stop it. While it is being handed over, nobody knows yet.</summary>
        public bool CanStop => Ended == null && !Followed && (IsDraft || Here != null || After != null || ResumeAt != null || Relay is { OwnsRunningTask: true } || Relay is not { RunsElsewhere: true } && Delivery != Delivery.Sending);
    }

    private readonly Func<CodexAccount, CancellationToken, Task<ICodexAppServer>> _connect;
    private readonly TimeProvider _clock;
    private readonly IReadOnlyList<IOtherAgent> _others;
    /// <summary>See <see cref="CodexAppServerBackend.IsOpen"/>.</summary>
    internal Func<string, bool?>? IsOpen { get; init; }
    private readonly string _path, _interruptedPath;
    private string? _savedInterrupted;
    private readonly ProjectSummaries _summaries;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly List<AgentTask> _tasks = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CodexPool> _codex = new();
    private volatile bool _closing;
    private int _started;

    private sealed class CodexPool
    {
        public readonly SemaphoreSlim Using = new(1);
        public ICodexAppServer? Server;
        public Timer? Idle;
    }

    /// <summary>What the task that is being sent is about.</summary>
    public event Action<string, string>? Sending;
    /// <summary>A task may be waiting for the user: what it is about and what to do.</summary>
    public event Action<string, string>? NeedsUser;
    /// <summary>See <see cref="NextReport"/>.</summary>
    public event Action? ReportReady;
    public string? Conversation { get; set; }

    public AgentTasks()
        : this(async (account, token) => await CodexAppServer.StartAsync(token, forTasks: true, account: account), AppPaths.ConfigDirectory, TimeProvider.System,
            [.. ClaudeAccounts.All.Select(ClaudeTasks.Local), Antigravity.AntigravityTasks.Local(), Dsh.DshTasks.Local()])
    {
        IsOpen = CodexThreads.IsOpen;
        ConnectPc = async (account, host, token) => await CodexAppServer.StartAsync(token, host, forTasks: true, account: account);
    }

    internal AgentTasks(Func<CancellationToken, Task<ICodexAppServer>> connect, string directory, params IOtherAgent[] others) : this((_, token) => connect(token), directory, TimeProvider.System, others) { }

    internal AgentTasks(Func<CancellationToken, Task<ICodexAppServer>> connect, string directory, TimeProvider clock, params IOtherAgent[] others) : this((_, token) => connect(token), directory, clock, others) { }

    internal AgentTasks(Func<CodexAccount, CancellationToken, Task<ICodexAppServer>> connect, string directory, TimeProvider clock, params IOtherAgent[] others)
    {
        _clock = clock;
        Schedules = new(directory, clock);
        _worktrees = new(directory);
        _merges = new(directory);
        Schedules.Changed += () => Changed?.Invoke();
        _others = others;
        _connect = connect;
        _path = Path.Combine(directory, "agent-tasks.json");
        _pausePath = Path.Combine(directory, "paused-project-queues.json");
        _manualPauses = new(SavedFile.Read<Dictionary<string, string>>(_pausePath) ?? [], StringComparer.OrdinalIgnoreCase);
        _interruptedPath = Path.Combine(directory, "interrupted-tasks.json");
        _summaries = new(Path.Combine(directory, "project-summaries.json"));
    }

    private static bool IsCodex(string app) => CodexAccounts.IsCodex(app);
    private static bool IsClaude(string app) => ClaudeAccounts.IsClaude(app);
    private static CodexAccount RequireCodex(string app) => CodexAccounts.Of(app) ?? throw new AgentError(CodexAccounts.Missing(app));
    private static ClaudeAccount RequireClaude(string app) =>
        ClaudeAccounts.Of(app) is { } account && ClaudeAccounts.Exists(account) ? account : throw new AgentError(ClaudeAccounts.Missing(app));

    private volatile bool _denied;

    /// <summary>The user turned this on or off.</summary>
    public void Allow(bool allowed)
    {
        _denied = !allowed;
        if (!allowed)
        {
            Desktop = null;
            lock (_gate)
                foreach (var task in _tasks)
                {
                    task.Grant = null;
                    foreach (var request in task.Checking) request.Decide(false);
                    foreach (var command in task.Commands) command.Request.Decide(false);
                }
        }
    }

    private const string NoPc = "Desktop verification requires PC control and agent tasks enabled in Skyreach.";
    private volatile IDesktopControl? _desktop;
    public IDesktopControl? Desktop
    {
        get => _desktop;
        set
        {
            lock (_gate)
            {
                if (_desktop == value) return;
                _desktop = value;
                foreach (var task in _tasks)
                {
                    task.Prepared = null;
                    if (task.PcHost is { } host) host.Desktop = null;
                }
            }
        }
    }

    internal Func<CodexAccount, CodexMcpHost, CancellationToken, Task<ICodexAppServer>>? ConnectPc { get; init; }
    internal Func<string, bool, string>? InspectBuild { get; init; }

    private CodexAppServerBackend TaskBackend(AgentTask task)
    {
        var account = RequireCodex(task.App);
        var host = task.PcHost;
        if (host != null && ConnectPc == null) throw new AgentError(NoPc);
        return new CodexAppServerBackend(t => host == null ? _connect(account, t) : ConnectPc!(account, host, t))
        {
            Account = account, Patience = Patience, IsOpen = IsOpen, Run = task.Run, Unfit = model => Unfit(task, model),
            TaskTools = host,
            TrackBuilds = () => InspectBuild == null || !_approveSafe || task.Read || task.Followed
                ? null : new TemporaryBuilds(FolderOf(task), InspectBuild),
            ReviewTaskId = task.Id,
            ReviewCommand = task.Followed ? null : request => _ = AskCommandAsync(task, request)
        };
    }

    /// <summary>A task still runs or its result is not in Skyreach's chat yet. Chats that Skyreach only follows do not count.</summary>
    public bool HasOpenTasks { get { lock (_gate) return _tasks.Any(t => t is { Followed: false, Reported: false }); } }
    /// <summary>Skyreach runs a task itself now, so it ends when Skyreach does.</summary>
    public bool OwnsRunningTask { get { lock (_gate) return _tasks.Any(t => t is { Ended: null } && (t.Recovery != null || t.Relay is { OwnsRunningTask: true })); } }

    /// <summary>Go on waiting for the tasks from before Skyreach was closed.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var saved = (SavedFile.Read<List<Saved>>(_path) ?? []).Where(s => s.Development != null || s.IsDraft && s.InvestigationId != null || s.Outcome != null || s.Waits && s.QueueKey != null && _manualPauses.ContainsKey(s.QueueKey) || UtcNow - s.Created <= Forget).DistinctBy(s => s.Id).ToList();
        var prerequisites = saved.Where(s => s.After != null).Select(s => s.After).ToHashSet();
        prerequisites.UnionWith(Memory.Needs.Values);
        prerequisites.UnionWith(saved.Select(s => s.Shares));
        prerequisites.UnionWith(saved.Where(s => s.Outcome == null).Select(s => s.Awaited));
        prerequisites.UnionWith(saved.Where(s => (s.IsDraft || s.NewSession && s.Outcome == null) && s.InvestigationId != null).Select(s => s.InvestigationId));
        var history = SavedFile.Read<List<Interrupted>>(_interruptedPath) ?? [];
        var interrupted = history.Where(i => (prerequisites.Contains(i.Id) || i.Development is { Released: false, Claimed: true } && i.Ended is "failed" or Unverified || UtcNow - i.EndedAt <= Forget || i is { Ended: "completed", Attention: not null } || UtcNow - i.SettledAt <= ForgetSettled || i is { SettledAt: null, Dismissed: false } && ArchivedChecks(i.Work).Length > 0 || HasRetired(i.Work) || i.Work?.History.Any(h => h.Kind == Continued) == true || StandsForOpen(i, history)) && saved.All(s => s.Id != i.Id)).OrderBy(i => i.EndedAt).ToList();
        var past = interrupted.Select(i => new AgentTask(i.App, i.Id, i.Chat, i.ClientId ?? "", i.Created)
        {
            OptimizationKey = i.OptimizationKey, InvestigationId = i.InvestigationId, Development = i.Development, Sync = i.Sync, Repairs = i.Repairs ?? "", HoldMerge = i.HoldMerge, Work = i.Work, Dismissed = i.Dismissed, Attention = i.Attention, Waiting = i.Waiting, PublicRun = i.PublicRun, ResolvedBy = i.ResolvedBy, SupersededBy = i.SupersededBy, Reminder = i.Reminder, Evidence = i.Evidence, SettledAt = i.SettledAt, Done = i.Done, Result = i.Ended == "completed" ? i.Written : "",
            Pc = i.Pc, Read = i.Read, Place = i.Place, Summary = i.Summary, Title = i.Title, Folder = i.Folder, Message = i.Message, Written = i.Written, Tokens = i.Tokens, FinalUsage = i.Usage, Problem = i.Problem, Ended = i.Ended, EndedAt = i.EndedAt,
            Overrides = i.Overrides ?? new(), Actual = i.Actual, Delivery = i.Delivery, Reported = true, Past = true, Worked = i.Worked, InQueue = i.InQueue, Hidden = i.Hidden, Unread = i.Unread, Scheduled = i.Scheduled, OldChat = i.OldChat, MovedFrom = i.MovedFrom, MoveTold = true
        }.With([], i.Decisions)).ToList();
        var tasks = saved
            .Select(s => new AgentTask(s.App, s.Id, s.Chat, s.ClientId, s.Created)
            {
                Conversation = s.Conversation, Checkout = s.Checkout, LimitChange = s.LimitChange, LimitLocked = s.LimitLocked, Sync = s.Sync, Repairs = s.Repairs ?? "", Reached = s.Message == null && !s.IsDraft && !s.Waits && s.After == null || s.ResumeDelivered,
                Development = s.Development, QueueKey = s.QueueKey ?? (s.Waits && s.Place != null ? RepoWorktrees.RealPath(s.Place.Repo) : ""), Now = s.Development?.Now ?? false, Read = s.Read, Shares = s.Shares ?? "", Awaited = s.Awaited ?? "", Place = s.Place, Integrates = s.Integrates ?? "", HoldMerge = s.HoldMerge,
                Pc = s.Pc, RanHere = s.RanHere, Followed = s.Followed, Rejoined = s.ResumeAt == null && !s.IsDraft && !s.Waits, Summary = s.Summary, Title = s.Title, Folder = s.Folder, After = s.After, Message = s.Message ?? "", Run = s.Run, ModelNote = s.ModelNote ?? "", Overrides = s.Overrides ?? new(), Actual = s.Actual,
                // Stale countdown drafts never auto-fire after an app restart: there is no countdown, so they await explicit Send or Cancel.
                Selection = s.Selection ?? "", IsDraft = s.IsDraft, Held = s.IsDraft, DraftNotes = s.DraftNotes ?? "", InvestigationId = s.InvestigationId, OptimizationKey = s.OptimizationKey, Recommended = s.Recommended, PickedAgent = s.PickedAgent, NewSession = s.NewSession, Left = s.Left, Offer = s.Offer,
                Delivery = s.IsDraft ? Delivery.NotSent : s.ResumeAt != null ? (s.ResumeDelivered ? Delivery.Active : Delivery.NotSent) : s.After == null && !s.Waits ? Delivery.Sending : Delivery.Queued,
                Scheduled = s.Scheduled,
                ResumeAt = s.ResumeAt, ResumeCount = s.ResumeCount, ImmediateLimitRetries = s.ImmediateLimitRetries, ResumeDelivered = s.ResumeDelivered, IsPostResetRetry = s.IsPostResetRetry, Recoveries = s.Recoveries,
                Began = s.Began, Waited = s.Waited ?? TimeSpan.Zero, WaitsSince = s.WaitsSince, Worked = s.Worked, InQueue = s.InQueue, Hidden = s.Hidden,
                Problem = s.Problem, Written = s.Written, Tokens = s.Tokens, OldChat = s.OldChat, MovedFrom = s.MovedFrom, Hash = s.Hash ?? ""
            }.With((s.Added ?? []).Select(a => new Addition(a.Text ?? "", a.Summary) { State = a.State }), s.Decisions)).ToList();
        foreach (var task in tasks) task.SentBefore = task is { Rejoined: true, After: null };
        foreach (var task in tasks)
        {
            TakeResult(task);
            if (saved.First(s => s.Id == task.Id).Outcome is { } outcome)
            {
                (task.Ended, task.EndedAt, task.Delivery, task.Problem, task.Result, task.Rejoined) =
                    (outcome.Ended, outcome.At, outcome.Delivery, outcome.Problem, outcome.Result, false);
                (task.Attention, task.Waiting, task.Done, task.Work, task.PublicRun, task.Unread) =
                    (outcome.Attention, outcome.Waiting, outcome.Done, outcome.Work, outcome.PublicRun, outcome.Unread);
            }
        }
        foreach (var task in tasks.Where(t => t.Integrates.Length > 0)) (task.Problem, task.EndedAt, task.Delivery, task.Rejoined, task.Ended) = (ClosedIntegrating, UtcNow, Delivery.Active, false, "failed");
        // These never left. The ones that run already come first, so they keep their files.
        var held = saved.Where(s => s.Waits && s.Development?.Sending != true).Select(s => s.Id).ToHashSet();
        var directory = Path.GetDirectoryName(_path)!;
        var links = SavedFile.Read<List<TaskLink>>(Path.Combine(directory, "task-links.json")) ?? [];
        links.AddRange(SavedFile.Read<List<TaskLink>>(Path.Combine(directory, "task-links.local.json")) ?? []);
        lock (_gate)
        {
            _tasks.AddRange([.. past, .. tasks]);
            foreach (var (id, first) in saved.Select(s => (s.Id, s.Continues)).Concat(interrupted.Select(i => (i.Id, i.Continues))))
                if (first != null && first != id)
                    _tasks.First(t => t.Id == id).SetEarlier(_tasks.FirstOrDefault(t => t.Id == first));
            foreach (var (id, handed) in saved.Select(s => (s.Id, s.Handed)).Concat(interrupted.Select(i => (i.Id, i.Handed))))
                if (handed != null && handed != id)
                    _tasks.First(t => t.Id == id).Handed = _tasks.FirstOrDefault(t => t.Id == handed);
            foreach (var row in interrupted.Where(i => i.ResumesAction != null && i.Continues == null))
                past.First(t => t.Id == row.Id).ResumesAction = past.FirstOrDefault(t =>
                    t.Id == row.ResumesAction && t.Id != row.Id && (t.Id == row.Handed || t.App == row.App && (t.Chat == row.Chat || t.Chat == row.OldChat)) &&
                    t.EndedAt <= row.Created && (t.CanGoOn || HasContinuation(t) || t.ResolvedBy != null));
            if (RestoreActions(past, links)) SaveHistory();
            foreach (var task in past.Concat(tasks).Where(NeedsInspection))
            {
                // It left nothing, and later changes in the project cannot be its own.
                if (Memory.Left.GetValueOrDefault(task.Id) is { Length: 0 }) continue;
                task.Settling = true;
                Track(Task.Run(() => LookAtRestAsync(task)));
            }
        }
        foreach (var named in tasks.Where(t => t is { Ended: null, Development: { Git: true, Branch.Length: > 0 } }).DistinctBy(t => t.Development!.Key)) Track(LearnBranchAsync(named.Development!.Key, named.Folder));
        StartQuotaResumes();
        Schedules.Start(run => tasks.FirstOrDefault(t => t.Scheduled?.Run == run)?.Id);
        // A persisted result can precede the save that releases its dependents.
        // Missing and unverified prerequisites remain attached to their own rows.
        lock (_gate)
            foreach (var pending in tasks.Where(t => t.After != null && t.Ended == null))
                // An older version also held them because something was unverified. That goes along as context now.
                if (Newest(pending.After!) is { } prior && LetsGo(prior))
                {
                    pending.After = null;
                    if (!pending.IsDraft) held.Add(pending.Id);
                }
        var starting = tasks.Where(t => t is { After: null, ResumeAt: null, IsDraft: false, Ended: null }).OrderBy(t => held.Contains(t.Id)).ToList();
        // A chat that was already sent may still be writing. Restore its ownership before
        // recovering interrupted merges, then admit work that was only queued.
        Dictionary<AgentTask, WorkQueue<AgentTask>.Ticket> restored = [];
        foreach (var task in starting.Where(t => !held.Contains(t.Id) && !t.Followed))
            if (ClaimsOf(task, task.Place) is { Count: > 0 } claims) restored.Add(task, _queue.Enter(task, claims));
        foreach (var merge in _merges.All.Where(m => m.State == MergeState.Checking))
            _merges.Update(merge, m => m.At(MergeState.Queued));
        _restored = true;
        PumpMerges();
        foreach (var task in starting)
        {
            if (held.Contains(task.Id))
            {
                _ = RunAsync(task, stop => DeliverAsync(task, stop));
                continue;
            }
            task.Turn = restored.GetValueOrDefault(task);
            if ((task is { Development.Sending: true } || task.LimitChange != null) && (task.Chat.Length == 0 || (IsCodex(task.App) ? CodexAccounts.Of(task.App) == null : _others.FirstOrDefault(o => o.App == task.App) is not { } known || known is ClaudeTasks { AccountExists: false })))
            {
                _ = RunAsync(task, _ => Task.FromResult(new RelayResult(false, ClosedEarly, "", Unsure: true)));
                continue;
            }
            if (!IsCodex(task.App))
            {
                if (_others.FirstOrDefault(o => o.App == task.App) is { } other)
                    _ = RunAsync(task, async token =>
                    {
                        if (other is ClaudeTasks { AccountExists: false }) return new(false, ClaudeAccounts.Missing(task.App), "");
                        var relay = OtherRelay(task, other);
                        if ((await other.ChatsAsync(token)).FirstOrDefault(c => c.Id == task.Chat) is not { } chat) return new(false, Gone, "");
                        task.Title = chat.Title;
                        if (task.Development == null) task.Folder = _worktrees.ProjectOf(chat.Folder);
                        return task.Followed ? await relay.FollowAsync(chat, task.ClientId, token)
                            : await relay.RejoinAsync(chat, task.Id, task.ClientId, task.RanHere, token);
                    });
                else if (IsClaude(task.App))
                    _ = RunAsync(task, _ => Task.FromResult(new RelayResult(false, ClaudeAccounts.Missing(task.App), "")));
                continue;
            }
            if (CodexAccounts.Of(task.App) == null) continue;
            _ = RunAsync(task, async token =>
            {
                var relay = NewRelay(task);
                relay.RejoiningPc = task.Pc;
                Describe(task, await QueryAsync(task.App, "thread/read", new { threadId = task.Chat, includeTurns = false }, token));
                return task.Followed ? await relay.FollowAsync(task.Chat, task.ClientId, token)
                    : await relay.RejoinAsync(task.Chat, task.ClientId, task.RanHere, token);
            });
        }
        _mergeLoop = Task.Run(() => MergeLoopAsync(_shutdown.Token));
        _cleanup = Task.Run(() => CleanupLoopAsync(_shutdown.Token));
    }

    private async Task<RelayResult> DeliverAsync(AgentTask task, string message, CancellationToken token, bool recovering = false)
    {
        if (!recovering) await ChooseModelAsync(task, token);
        // A private Codex gateway requires the writer. Leave queued or externally owned chats alone.
        var privateWriter = task.Integrates.Length == 0 && (!IsCodex(task.App) ||
            ConnectPc != null && (task.Chat.Length == 0 || task.Now && IsOpen?.Invoke(task.Chat) == false));
        var lookup = privateWriter && !IsOwn(task.Folder) && AllowSideChats;
        var request = privateWriter && Desktop is ITaskControlSource && SupportsAccess(task.App) && task.Scheduled == null;
        var excerpts = privateWriter && !task.NewSession && task.Scheduled == null && !IsOwn(task.Folder)
            && task.Earlier is { Ended: not null, Reached: true } prior
            ? ProjectExcerpts(task.Folder, prior.Folder, prior.Summary, PreviousOutput(prior), prior.Created, prior.EndedAt) : null;
        if (!task.Pc && !lookup && !request && excerpts == null) return await DispatchAsync(task, message, token);
        await using var host = new CodexMcpHost(lifetime: Timeout.InfiniteTimeSpan);
        lock (_gate)
        {
            if (_closing || _denied) return new(false, TurnedOff, "");
            if (task.Pc)
            {
                if (Desktop == null || task.Prepared is not { } grant) return new(false, "This task's private access expired. Request a fresh scoped dispatch.", "");
                task.Prepared = null;
                if (grant.Attach(host) is { } busy) return new(false, busy.Text, "");
            }
            else if (request && Desktop != null) host.RequestAccess = (reason, stop) => RequestAccessAsync(task, host, reason, stop);
            host.History = excerpts;
            host.RequiresDesktop = task.Pc;
            if (lookup) host.Lookup = task.Lookup ??= NewLookup(task.App, task.Stop.Token);
            task.PcHost = host;
        }
        using var stop = token.Register(() => { lock (_gate) host.Desktop = null; });
        try
        {
            try { await host.StartAsync(); }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                if (task.Pc) return new(false, "Skyreach could not start the private PC tools for this task.", "");
                task.PcHost = null;
                return await DispatchAsync(task, message, token);
            }
            return await DispatchAsync(task, message, token);
        }
        finally
        {
            lock (_gate)
            {
                task.PcHost = null;
                host.Bind(null);
                host.Desktop = null;
            }
        }
    }

    private async Task<RelayResult> DispatchAsync(AgentTask task, string message, CancellationToken token)
    {
        // Account choice and message preparation can take time. Commit the start under
        // the same lock as Pause, and give back any resources if Pause won the race.
        while (task.ProjectKey.Length > 0 || task.LimitChange != null)
        {
            await CheckProjectAsync(task, token);
            lock (_gate)
            {
                if (_closing || _denied) return new(false, TurnedOff, "");
                if (!ManuallyPaused(task))
                {
                    // Persist the point after which a restart may only rejoin, never submit again.
                    var save = task.Development != null || task.Rechecking || task.LimitChange != null;
                    task.Rechecking = false;
                    if (task.Development is { } entry) task.Development = entry with { Sending = true };
                    if (save && !Save()) throw new AgentError("Could not save dispatch state. Nothing was sent.");
                    break;
                }
            }
            task.Turn?.Dispose();
            task.Turn = await AdmitAsync(task, token);
        }
        var isNew = task.Chat.Length == 0;
        var isSide = isNew && IsOwn(task.Folder);
        // Queued tasks may outlive the setting they were created with.
        if (isSide && !AllowSideChats) return new(false, SideDisabled, "");
        // The message goes to the project of the task, and the agent starts where the task works.
        var folder = FolderOf(task);
        if (!isSide && (isNew || !IsCodex(task.App)) && !Directory.Exists(folder)) return new(false, task.Place is { IsOwn: true } ? $"The worktree of this task, {folder}, no longer exists." : "The project's folder no longer exists.", "");
        if (!IsCodex(task.App))
        {
            if (_others.FirstOrDefault(o => o.App == task.App) is not { } other)
                return new(false, IsClaude(task.App) ? ClaudeAccounts.Missing(task.App) : "Skyreach does not support this app.", "");
            if (other is ClaudeTasks { AccountExists: false }) return new(false, ClaudeAccounts.Missing(task.App), "");
            if (isSide) LocalProjects.EnsureWorkspace(new(folder, ChatProject.ManagedName, other.Name));
            var relay = OtherRelay(task, other);
            relay.LookupHost = task.PcHost;
            if (task.Pc && relay.LookupHost?.Desktop is not TaskAccess { Closed: false })
                return new(false, "This provider could not attach private task controls.", "");
            if (isSide && task.Overrides.IsDefault) relay.ModelFallback = error => SideWithoutChoice(task, error);
            // Closing disposes only the relays it can see, and this one may have come after that.
            if (_closing) return await DropAsync(relay);
            if (isNew)
                return other.CannotStart(folder) is { } reason ? new(false, reason, "")
                    : await relay.StartAsync(folder, task.Title, task.Id, message, token);
            return (await other.ChatsAsync(token)).FirstOrDefault(c => c.Id == task.Chat) is { } chat
                ? await relay.SendAsync(chat, task.Id, message, task.Now, token) : new(false, Gone, "");
        }
        if (CodexAccounts.Of(task.App) == null) return new(false, CodexAccounts.Missing(task.App), "");
        CodexAppServerBackend? starter = null;
        string? projectId = null;
        if (isNew)
        {
            projectId = isSide
                ? await UseAsync(task.App, server => CodexProjects.EnsureAsync(server, new ChatProject(task.Folder, ChatProject.ManagedName, "Codex"), token), token)
                : (await ProjectsAsync(task.App, token)).FirstOrDefault(p => p.Folder.Equals(task.Folder, StringComparison.OrdinalIgnoreCase)).Id;
            string created;
            try { (created, starter) = await StartCodexAsync(task, folder, projectId, task.Title, token); }
            catch (Exception error) when (isSide && task.Overrides.IsDefault && task.Run != null && error is AgentError or CodexAppServerException { Refused: true })
            {
                // Nothing was sent yet.
                SideWithoutChoice(task, error);
                (created, starter) = await StartCodexAsync(task, folder, projectId, task.Title, token);
            }
            if (_closing) return await DropAsync(starter);
            task.Chat = created;
            Save();
        }
        var codex = NewRelay(task, starter);
        if (_closing) return await DropAsync(codex);
        var result = await codex.RelayAsync(task.Chat, message, task.ClientId, token, now: task.Now && !isNew);
        if (!isSide || !task.Overrides.IsDefault || token.IsCancellationRequested || !ModelRefused(task, result)) return result;
        // Codex takes any model for a new chat, and the first turn finds out. Nothing was done there, so the message goes to another chat, once.
        SideWithoutChoice(task, new AgentError(result.Error!));
        (var again, starter) = await StartCodexAsync(task, folder, projectId, task.Title, token);
        if (_closing) return await DropAsync(starter);
        lock (_gate) (task.Chat, task.ClientId, task.Delivery, task.RanHere) = (again, Guid.NewGuid().ToString(), Delivery.Sending, false);
        Save();
        var second = NewRelay(task, starter);
        await codex.DisposeAsync();
        return _closing ? await DropAsync(second) : await second.RelayAsync(again, message, task.ClientId, token);
    }

    private static async Task<RelayResult> DropAsync(IAgentRelay relay)
    {
        await relay.DisposeAsync();
        return new(false, "Stopped", "");
    }

    private async Task<ToolResult> CallAsync(string tool, JsonElement args, bool maySend, TaskCall? call, CancellationToken token)
    {
        string Field(string name) => args.Str(name).Trim();
        try
        {
            if (!maySend && tool is (AgentTools.Send or AgentTools.Steer or AgentTools.Order)) return new(OnlyReport, true);
            return tool switch
            {
                AgentTools.Find => await FindAsync(Field("app"), Field("project"), Field("search"), args.Bool("all"), token),
                AgentTools.ReadChat when !args.Bool("follow") => await ReadChatAsync(Field("chat"), args.Bool("full"), token),
                AgentTools.ReadChat when !maySend => new("This message is a report, not a request from the user. Follow a chat only when the user asks for it.", true),
                AgentTools.ReadChat => await FollowAsync(Field("chat"), token),
                AgentTools.ReadProject => await ReadProjectAsync(Field("project"), token),
                AgentTools.Create or AgentTools.Stop or AgentTools.Remember or AgentTools.Integrate or AgentTools.Grant when !maySend => new(OnlyReport, true),
                AgentTools.Grant => GrantAccess(Field("id"), args),
                AgentTools.Send when args.Prop("pc").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False or JsonValueKind.Null)
                    && TaskScope.Parse(args.Prop("pc")) == null => new(TaskScope.Invalid, true),
                AgentTools.Remember => await RememberAsync(Field("project"), Field("summary"), Field("language"), token),
                AgentTools.Create => await CreateAsync(Field("name"), Field("parent"), token),
                AgentTools.Send when Track(call, new Grouping(Current(Field("group_into")), Field("reason"), Field("acceptance"))) is var group => Reviewed(await SendAsync(Field("app"), Field("chat"), Field("project"), Field("message"), Field("when"), Field("summary"), Current(Field("after")), Current(Field("continues")), token, dispatch: Field("dispatch"), notes: Field("notes"), workload: Field("workload"), scope: TaskScope.Parse(args.Prop("pc")), overrides: new(Field("model"), Field("effort")), work: Field("work"), sameWork: Current(Field("same_work_as")), holdMerge: Field("merge") == AgentTools.MergeHold,
                    branch: Field("branch"), parallel: args.Bool("parallel"), before: Current(Field("before")), manual: args.Bool("manual"),
                    group: group, files: Field("files"), repairs: Current(Field("repairs")), assessment: DispatchAssessment.Parse(args.Prop("assessment"))), group),
                AgentTools.Order => Field("action") switch
                {
                    "track" or "untrack" => PublicEvent(Field("id"), Field("action") == "track"),
                    "pause_project" or "resume_project" => ManualQueue(Field("id"), Field("action") == "pause_project"),
                    "resume" when ResumeProject(Field("id"), args.Bool("verified_idle")) => new("Project resumed. No failed task was resent or accepted."),
                    "before" or "after" when MoveTask(Current(Field("id")), Current(Field("relative")), Field("action") == "after", args.Bool("optimize")) => Status(Current(Field("id"))),
                    "parallel" => await RunApartAsync(Current(Field("id")), token),
                    "before" or "after" when args.Bool("optimize") => new("Not moved. Only pending tasks of one project can move, prerequisites stay first, and optimizing never changes a position that the user chose.", true),
                    _ => new("Cannot change that queue. Check task_status for pending tasks in one project, prerequisites or an unresolved failure.", true)
                },
                AgentTools.Integrate => await MergeByHandAsync(Field("id"), Field("merge"), token) ?? Integrate(Field("id"), Field("verify"), Field("conflicts")),
                AgentTools.Steer => await SteerAsync(Field("id"), Field("message"), Field("summary"), Field("notes"), Field("dispatch"), Field("app"), new(Field("model"), Field("effort")), token, Field("acceptance"), Field("requirement"), Field("group_into"), Field("reason"), args.Bool("manual"), Field("files"), Field("repairs"), DispatchAssessment.Parse(args.Prop("assessment"))),
                AgentTools.Status => Status(Current(Field("id")), Field("list"), Field("search"), (int)Math.Clamp(args.Num("skip") ?? 0, 0, 10000)),
                AgentTools.Stop => await StopAsync(Field("id"), token),
                ScheduleTools.List or ScheduleTools.Save or ScheduleTools.Delete or ScheduleTools.Run => await ScheduleAsync(tool, args, maySend, token),
                _ => new("Unknown tool.", true)
            };
        }
        catch (CodexAppServerException error)
        {
            Log.Warning($"Agent tool {tool} failed: {error.Message}");
            return new($"Codex could not do this: {error.Message}", true);
        }
    }

    // Finding

    /// <summary>What is left of the Codex subscription. The details of earned resets would take Codex another request.</summary>
    public Task<JsonElement> CodexLimitsAsync(CancellationToken token) => CodexLimitsAsync(Codex, token);

    /// <summary>What is left of one Codex account's subscription ("codex" or "codex@id").</summary>
    public Task<JsonElement> CodexLimitsAsync(string app, CancellationToken token) => QueryAsync(app, "account/rateLimits/read", new { excludeResetCreditDetails = true }, token);

    private Task<JsonElement> QueryAsync(string method, object parameters, CancellationToken token) =>
        QueryAsync(Codex, method, parameters, token);

    private Task<JsonElement> QueryAsync(string app, string method, object parameters, CancellationToken token) =>
        UseAsync(app, server => server.CallAsync(method, parameters, token), token);

    private async Task<T> UseAsync<T>(string app, Func<ICodexAppServer, Task<T>> ask, CancellationToken token)
    {
        var account = RequireCodex(app);
        var pool = _codex.GetOrAdd(account.App, _ => new CodexPool());
        await pool.Using.WaitAsync(token);
        try
        {
            pool.Idle ??= new Timer(_ => _ = CloseIdleAsync(pool));
            for (var again = pool.Server != null; ; again = false)
            {
                pool.Server ??= await _connect(account, _shutdown.Token).WaitAsync(token);
                try { return await ask(pool.Server); }
                catch (CodexAppServerException error) when (!error.Refused)
                {
                    await DropServerAsync(pool);
                    // It may have ended since the last question.
                    if (!again) throw;
                }
            }
        }
        finally
        {
            if (!_closing) pool.Idle?.Change(IdleAfter, Timeout.InfiniteTimeSpan);
            pool.Using.Release();
        }
    }

    private static async Task DropServerAsync(CodexPool pool)
    {
        var server = pool.Server;
        pool.Server = null;
        if (server != null) await server.DisposeAsync();
    }

    private static async Task CloseIdleAsync(CodexPool pool)
    {
        if (!await pool.Using.WaitAsync(0)) return;
        try { await DropServerAsync(pool); }
        finally { pool.Using.Release(); }
    }

    private static string Clean(string folder) => folder.Length == 0 ? "" : Path.TrimEndingDirectorySeparator(folder);
    private const string SideAccountOnly = "Side chats follow the main chat's agent and account. Leave app out.";
    private static string ManagedFolder(string app) => IsCodex(app) ? LocalProjects.CodexFolder
        : app == Dsh.DshBackend.Id ? LocalProjects.DshFolder
        : app == "antigravity" ? LocalProjects.AntigravityFolder : LocalProjects.DefaultFolder;

    private static bool IsOwn(string folder) => LocalProjects.IsManaged(new ChatProject(folder, "", ""));

    private async Task<List<JsonElement>> ThreadsAsync(string app, string project, string search, int limit, CancellationToken token)
    {
        var query = new Dictionary<string, object> { ["limit"] = limit, ["sortKey"] = "updated_at" };
        if (project.Length > 0) query["cwd"] = project;
        if (search.Length > 0) query["searchTerm"] = search;
        var found = (await QueryAsync(app, "thread/list", query, token)).Items("data").ToList();
        foreach (var folder in project.Length > 0 ? _worktrees.FoldersOf(project) : [])
        {
            query["cwd"] = folder;
            found.AddRange((await QueryAsync(app, "thread/list", query, token)).Items("data"));
        }
        return found.Where(t => Clean(t.Str("cwd")) is { Length: > 0 } folder && !IsOwn(folder)).ToList();
    }

    private async Task<List<(string Id, string Name, string Folder, DateTime Active)>> ProjectsAsync(string app, CancellationToken token)
    {
        try
        {
            return (await QueryAsync(app, "project/list", new { limit = 200 }, token)).Items("data")
                .SelectMany(p => p.Items("roots").Select(r => (Id: p.Str("id"), Name: p.Str("name"), Folder: Clean(r.Str("path")),
                    Active: DateTime.UnixEpoch.AddSeconds(p.Num("recencyAt") ?? p.Num("updatedAt") ?? 0))))
                .Where(p => p.Folder.Length > 0 && !IsOwn(p.Folder) && _worktrees.Of(p.Folder) == null).ToList();
        }
        // Older versions of Codex have chats and folders only.
        catch (CodexAppServerException error) when (error.Refused) { return []; }
    }

    private async Task<List<(string Id, string Name, string Folder, DateTime Active)>> ProjectsAsync(CancellationToken token)
    {
        var all = new List<(string Id, string Name, string Folder, DateTime Active)>();
        foreach (var account in CodexAccounts.All)
        {
            try { all.AddRange(await ProjectsAsync(account.App, token)); }
            catch (Exception error) when ((!account.IsDefault || !Roster.Includes(account.App) || ChatApp == Dsh.DshBackend.Id) && error is CodexAppServerException or AgentError or IOException)
            {
                Log.Warning($"Could not list projects of {account.App} ({error.GetType().Name}).");
            }
        }
        return all;
    }

    private async Task<bool> KnownAsync(string folder, CancellationToken token) =>
        folder.Length > 0 && Path.IsPathFullyQualified(folder) && !IsOwn(folder) && Directory.Exists(folder) &&
        (Created(folder) || (await ProjectsAsync(token)).Any(p => p.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))
            || (await ChatsAsync("", folder, "", 1, token)).Count > 0);

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private static ToolResult Answer(object value) => new(JsonSerializer.Serialize(value, Compact));

    private static DateTime Updated(JsonElement thread) => DateTime.UnixEpoch.AddSeconds(thread.Num("updatedAt") ?? 0);
    private static string Ago(DateTime time) => (DateTime.UtcNow - time) switch
    {
        { TotalMinutes: < 60 } t => $"{Math.Max(0, (int)t.TotalMinutes)} min ago",
        { TotalHours: < 48 } t => $"{(int)t.TotalHours} h ago",
        var t => $"{(int)t.TotalDays} days ago"
    };

    /// <param name="inProject">The caller named the project, so it is not repeated.</param>
    private object Row(OtherChat chat, bool inProject)
    {
        List<string> tasks;
        lock (_gate) tasks = _tasks.Where(t => t.Ended == null && t.Chat == chat.Id).Select(t => t.Id).ToList();
        return new { id = chat.Id, app = chat.App, title = ShortTitle(chat.Title), project = inProject ? null : chat.Folder, active = Ago(chat.Active), running_tasks = tasks.Count > 0 ? tasks : null, read_only = chat.CannotContinue != null ? true : (bool?)null };
    }

    private async Task<List<OtherChat>> OtherChatsAsync(string app, string project, string search, CancellationToken token) =>
        (await Task.WhenAll(_others.Where(o => app.Length == 0 || o.App == app).Select(o => o.ChatsAsync(token)))).SelectMany(c => c).Select(c => c with { Folder = _worktrees.ProjectOf(c.Folder) })
            .Where(c => c.Folder.Length > 0 && !IsOwn(c.Folder) && (project.Length == 0 || c.Folder.Equals(project, StringComparison.OrdinalIgnoreCase))
                && (search.Length == 0 || c.Title.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

    private async Task<List<OtherChat>> ChatsAsync(string app, string project, string search, int limit, CancellationToken token)
    {
        var chats = IsCodex(app) ? [] : await OtherChatsAsync(app, project, search, token);
        if (app.Length == 0)
        {
            foreach (var account in CodexAccounts.All)
            {
                try
                {
                    chats = [.. chats, .. (await ThreadsAsync(account.App, project, search, limit, token))
                        .Select(t => new OtherChat(account.App, t.Str("id"), CodexThreads.Title(t), _worktrees.ProjectOf(Clean(t.Str("cwd"))), Updated(t)))];
                }
                catch (Exception error) when ((!account.IsDefault || !Roster.Includes(account.App) || ChatApp == Dsh.DshBackend.Id) && error is CodexAppServerException or AgentError or IOException)
                {
                    Log.Warning($"Could not list chats of {account.App} ({error.GetType().Name}).");
                }
            }
        }
        else if (IsCodex(app))
        {
            chats = [.. chats, .. (await ThreadsAsync(app, project, search, limit, token))
                .Select(t => new OtherChat(app, t.Str("id"), CodexThreads.Title(t), _worktrees.ProjectOf(Clean(t.Str("cwd"))), Updated(t)))];
        }
        return chats.OrderByDescending(c => c.Active).ToList();
    }

    /// <summary>The latest of Skyreach's own chats with one agent, for opening one of them. Tasks never see these.</summary>
    public async Task<IReadOnlyList<RecentChat>> OwnChatsAsync(string app, CancellationToken token)
    {
        if (IsCodex(app))
            return (await QueryAsync(app, "thread/list", new { limit = 50, cwd = LocalProjects.CodexFolder }, token)).Items("data").Where(CodexThreads.IsManaged)
                .Select(t => new RecentChat(CodexThreads.Title(t), t.Str("id"), false)).ToList();
        if (_others.FirstOrDefault(o => o.App == app) is not { } other) return [];
        if (other is Dsh.DshTasks dsh) return dsh.MainChats();
        return (await other.ChatsAsync(token)).Where(c => c.CannotContinue == null && IsOwn(c.Folder)).OrderByDescending(c => c.Active).Take(50).Select(c => new RecentChat(c.Title, c.Id, false)).ToList();
    }

    private ToolResult? WrongApp(string app)
    {
        if (app.Length == 0) return null;
        if (IsClaude(app))
            return _others.FirstOrDefault(o => o.App == app) is { } claude && (claude is not ClaudeTasks ct || ct.AccountExists) ? null : new(ClaudeAccounts.Missing(app), true);
        if (_others.Any(o => o.App == app)) return null;
        if (IsCodex(app)) return CodexAccounts.Of(app) != null ? null : new(CodexAccounts.Missing(app), true);
        return new($"App has to be one of: {string.Join(", ", CodexAccounts.All.Select(a => a.App).Concat(_others.Select(o => o.App)))}. Skyreach supports no other agents yet.", true);
    }

    public Func<IReadOnlyList<string>>? PendingProjectRules { get; set; }

    private async Task<ToolResult> FindAsync(string app, string project, string search, bool all, CancellationToken token)
    {
        if (WrongApp(app) is { } wrong) return wrong;
        var threads = await ChatsAsync(app, Clean(project), search, 100, token);
        var shown = all ? AllChats : ShownChats;
        if (project.Length > 0 || search.Length > 0)
            return Answer(new { chats = threads.Take(shown).Select(c => Row(c, project.Length > 0)), more = threads.Count > shown ? true : (bool?)null });
        var names = (app.Length == 0 ? await ProjectsAsync(token) : IsCodex(app) ? await ProjectsAsync(app, token) : []).DistinctBy(p => p.Folder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Folder, StringComparer.OrdinalIgnoreCase);
        var latest = threads.GroupBy(t => t.Folder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(t => t.Active), StringComparer.OrdinalIgnoreCase);
        var apps = threads.ToLookup(t => t.Folder, t => t.App, StringComparer.OrdinalIgnoreCase);
        foreach (var known in names.Values)
            if (known.Active > latest.GetValueOrDefault(known.Folder)) latest[known.Folder] = known.Active;
        // A deleted folder cannot take a task.
        var projects = latest.Where(p => Directory.Exists(p.Key)).OrderByDescending(p => p.Value).Select(p =>
            {
                var (folder, active) = p;
                var summary = _summaries.Get(folder);
                var name = names.GetValueOrDefault(folder).Name;
                return new
                {
                    folder, apps = apps[folder].Distinct(), name = name == Path.GetFileName(folder) ? null : name, summary = summary?.Summary, language = summary?.Language,
                    summary_outdated = summary?.Outdated == true ? true : (bool?)null,
                    active = Ago(active), inactive = DateTime.UtcNow - active > InactiveAfter ? true : (bool?)null
                };
            });
        return Answer(new { projects, pending_project_rules = PendingProjectRules?.Invoke() is { Count: > 0 } rules ? rules : null,
            latest_chats = threads.Take(shown).Select(c => Row(c, false)), more_chats = threads.Count > shown ? true : (bool?)null });
    }

    private async Task<(string App, JsonElement Thread)?> ThreadAsync(string id, CancellationToken token)
    {
        if (!Guid.TryParse(id, out _)) return null;
        foreach (var account in CodexAccounts.All)
        {
            try
            {
                var thread = (await QueryAsync(account.App, "thread/read", new { threadId = id, includeTurns = false }, token)).Prop("thread");
                if (thread.Str("id") == id && Clean(thread.Str("cwd")) is { Length: > 0 } folder && !IsOwn(folder))
                    return (account.App, thread);
            }
            catch (CodexAppServerException error) when (error.Refused || !account.IsDefault) { }
            catch (Exception error) when (!account.IsDefault && error is AgentError or IOException) { }
        }
        return null;
    }

    private async Task<(IOtherAgent Agent, OtherChat Chat)?> OtherChatAsync(string id, CancellationToken token, string app = "")
    {
        foreach (var other in _others)
        {
            if (app.Length > 0 && other.App != app) continue;
            if ((await other.ChatsAsync(token)).FirstOrDefault(c => c.Id == id) is { } chat && !IsOwn(chat.Folder)) return (other, chat);
        }
        return null;
    }

    private static readonly ToolResult UnknownChat = new("Unknown chat. Use an id from find_chats.", true);

    private async Task<List<JsonElement>> TurnsAsync(string app, string chat, int limit, CancellationToken token)
    {
        try
        {
            return (await QueryAsync(app, "thread/turns/list", new { threadId = chat, itemsView = "summary", limit, sortDirection = "desc" }, token)).Items("data").ToList();
        }
        catch (CodexAppServerException error) when (error.Refused) { return []; }
    }

    /// <summary>One page of a main chat of Skyreach with everything in it, newest turn first. For <see cref="PastChats"/>, which only reads.</summary>
    internal Task<JsonElement> OwnTurnsAsync(string app, string chat, string? cursor, CancellationToken token) =>
        QueryAsync(app, "thread/turns/list", new { threadId = chat, itemsView = "full", limit = 10, sortDirection = "desc", cursor }, token);

    /// <summary>The latest question and answer matter most. Of older messages, the start is enough to tell what they were about.</summary>
    private static IEnumerable<object> Messages(IReadOnlyList<ChatMessage> messages, bool full) => messages.Select((m, i) =>
        new { from = m.Author, text = Cut(m.Text, full ? 4000 : i < messages.Count - 2 ? 300 : 1200) });
    private static string Cut(string text, int length = 1200) => text.Length > length ? text[..length] + "…" : text;
    private static string ShortTitle(string title) => Cut(title, 60);

    private async Task<ToolResult> ReadChatAsync(string id, bool full, CancellationToken token)
    {
        if (await OtherChatAsync(id, token) is var (other, chat))
        {
            var history = await other.HistoryAsync(chat, token);
            var work = other.Busy(id) ? At(other.App, id, other) : null;
            return Answer(new
            {
                app = other.App, title = chat.Title, project = chat.Folder, active = Ago(chat.Active), working_now = work != null,
                can_steer = work?.CanSteer, can_stop = work?.CanStop, limits = work?.Limits,
                latest_turn = Shown(id, await other.LatestAsync(chat, token)),
                messages = Messages(history.TakeLast(6).ToList(), full)
            });
        }
        if (await ThreadAsync(id, token) is not var (codexApp, thread)) return UnknownChat;
        var turns = await TurnsAsync(codexApp, id, 3, token);
        var running = turns.Count > 0 && Running(id, turns[0]) ? At(codexApp, id, null) : null;
        return Answer(new
        {
            app = codexApp, title = CodexThreads.Title(thread), project = Clean(thread.Str("cwd")), active = Ago(Updated(thread)),
            working_now = running != null, can_steer = running?.CanSteer, can_stop = running?.CanStop, limits = running?.Limits,
            latest_turn = Shown(id, CodexTurn(id, turns)),
            messages = Messages(CodexThreads.History(turns.AsEnumerable().Reverse()).ToList(), full)
        });
    }

    // Following

    private bool Running(string chat, JsonElement turn) => CodexThreads.IsRunning(turn) && IsOpen?.Invoke(chat) != false;

    private ChatTurn? CodexTurn(string chat, List<JsonElement> turns)
    {
        if (turns.Count == 0) return null;
        var (turn, running) = (turns[0], Running(chat, turns[0]));
        var answer = CodexThreads.ReplyParts(turn.Items("items"), includeProgress: false).LastOrDefault() ?? "";
        return new(turn.Str("id"), running, CodexThreads.Asked(turn), answer,
            running ? null : CodexThreads.IsRunning(turn) ? AppClosed : CodexThreads.TurnError(turn) ?? CodexThreads.Unanswered(answer),
            Sent: string.Join(' ', turn.Items("items").Select(i => i.Str("clientId")).Where(i => i.Length > 0)));
    }

    private static string Ending(string? problem) => problem switch { null => "completed", "Stopped" or CodexAppServerBackend.ApprovalTimeout => "stopped", NoAnswer => Unverified, _ => "failed" };
    /// <summary>A long command looks the same as a request that Skyreach cannot see, so this is no reason to say that the user is needed.</summary>
    private static string Waiting(string note) => note == CodexAppServerBackend.NoProgress ? "working, but no progress for a while" : "may be waiting for the user";
    private static string? NeedsUserNow(string note) => note == CodexAppServerBackend.NoProgress ? null : Optional(note);
    private static string FirstText(params string[] texts) => texts.FirstOrDefault(t => t.Length > 0) ?? "";
    private static string? Optional(string text) => text.Length > 0 ? text : null;

    /// <summary>Skyreach's task for this turn, whether it sent the message or only follows. Call it inside the lock.</summary>
    private AgentTask? Tracked(string chat, ChatTurn turn) => _tasks.LastOrDefault(t => t.Chat == chat && !t.Reported
        && (t.ClientId == turn.Place || t.Ended == null && t.Relay is { OwnsRunningTask: true } && turn.Running
            || turn.Sent.Split(' ', StringSplitOptions.RemoveEmptyEntries) is var sent && (sent.Contains(t.Id) || sent.Contains(t.ClientId))));

    private object? Shown(string chat, ChatTurn? turn)
    {
        if (turn == null) return null;
        AgentTask? tracked;
        lock (_gate) tracked = Tracked(chat, turn);
        var note = turn.Note.Length > 0 ? turn.Note : tracked?.Note ?? "";
        return new
        {
            state = !turn.Running ? Ending(turn.Problem) : note.Length > 0 ? Waiting(note) : "working",
            problem = turn.Problem, needs_user = turn.Running ? NeedsUserNow(note) : null, note = turn.Running && note == CodexAppServerBackend.NoProgress ? note : null, tracked_as = tracked?.Id
        };
    }

    private async Task<ToolResult> FollowAsync(string id, CancellationToken token)
    {
        var found = await OtherChatAsync(id, token);
        ChatTurn? turn;
        string app, title, folder, cwd = "";
        if (found is var (other, chat)) (app, turn, title, folder) = (other.App, await other.LatestAsync(chat, token), chat.Title, _worktrees.ProjectOf(chat.Folder));
        else if (await ThreadAsync(id, token) is var (codexApp, thread))
            (app, turn, title, cwd, folder) = (codexApp, CodexTurn(id, await TurnsAsync(codexApp, id, 1, token)), CodexThreads.Title(thread), Clean(thread.Str("cwd")), _worktrees.ProjectOf(Clean(thread.Str("cwd"))));
        else return UnknownChat;

        ToolResult Following(AgentTask task, bool already) => Answer(new
        {
            following = true, already_tracked = already, id = task.Id, app = task.App, chat = task.Title, project = task.Folder,
            chat_id = task.Chat, state = task.State, can_steer = task.CanSteer, can_stop = task.CanStop, limits = Limits(task), needs_user = NeedsUserNow(task.Note), note = task.Note == CodexAppServerBackend.NoProgress ? task.Note : null, task = Cut(task.Message),
            next = "Skyreach brings the result to this chat when it ends. Tell the user that you follow it and what needs them, then end your turn."
        });

        AgentTask started;
        Action? run = null;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            var tracked = turn == null ? null : Tracked(id, turn);
            if (turn is not { Running: true })
            {
                // A task that Skyreach sent may be about to start.
                if (tracked == null && _tasks.LastOrDefault(t => t is { Ended: null, Followed: false, After: null, IsDraft: false } && t.Chat == id) is { } next) return Following(next, true);
                if (turn == null) return new("Nothing has been asked in this chat yet.", true);
                // This answer is the report.
                if (tracked != null) tracked.Reported = true;
            }
            else if (tracked is { Ended: null }) return Following(tracked, true);
            else if (_tasks.Count(t => t is { Ended: null, Followed: true }) >= MostRunning) return new($"Skyreach already follows {MostRunning} chats. Stop following one first.", true);
            started = new AgentTask(app, Guid.NewGuid().ToString("N")[..8], id, turn.Place, DateTime.UtcNow)
            {
                Conversation = Conversation,
                Title = title, Folder = folder, Message = turn.Message, Followed = true, Note = turn.Note,
                Place = _worktrees.Of(found?.Chat.Folder ?? cwd)?.Place
            };
            if (turn.Running)
            {
                if (found is { } at)
                {
                    var relay = OtherRelay(started, at.Agent);
                    run = () => _ = RunAsync(started, stop => relay.FollowAsync(at.Chat, turn.Place, stop));
                }
                else
                {
                    var relay = NewRelay(started);
                    run = () => _ = RunAsync(started, stop => relay.FollowAsync(id, turn.Place, stop));
                }
                Add(started);
            }
        }
        Save();
        if (run == null)
        {
            var cut = turn.Answer.Length > AgentReport.ResultLimit;
            return Answer(new
            {
                following = false, state = Ending(turn.Problem), problem = turn.Problem, chat = title, project = folder, task = Cut(turn.Message),
                result = cut ? turn.Answer[..AgentReport.ResultLimit] : turn.Answer, result_was_cut = cut,
                next = "It has already ended, so no report follows. Tell the user the result now."
            });
        }
        run();
        Changed?.Invoke();
        Log.Info($"Task {started.Id} follows a running turn in {started.App}");
        return Following(started, false);
    }

    /// <summary>Call it inside the lock.</summary>
    private void Add(AgentTask task)
    {
        _tasks.Add(task);
        // Never make running tasks, reminders or dependencies compete with recent results.
        foreach (var old in _tasks.Where(t => t.Reported && t.Ended != null && !t.IsOpen && !HasArchive(t) && !HasRetired(t.Work) && !HasContinuation(t) && !NeededByQueue(t)
                     && !HasProposal(t) && !Carries(t) && t.SettledAt == null && ActionOf(t) == null)
                 .GroupBy(t => t.Ended == "completed")
                 .SelectMany(group => group.OrderByDescending(t => t.EndedAt).Skip(80)).ToList())
            _tasks.Remove(old);
    }

    private async Task<ToolResult> ReadProjectAsync(string project, CancellationToken token)
    {
        var folder = Clean(project);
        if (!await KnownAsync(folder, token)) return new(UnknownProject, true);
        var chats = await ChatsAsync("", folder, "", 15, token);
        return Answer(new { folder, readme = ProjectSummaries.Readme(folder), chats = chats.Take(20).Select(c => c.Title) });
    }

    private async Task<ToolResult> RememberAsync(string project, string summary, string language, CancellationToken token)
    {
        var folder = Clean(project);
        if (summary.Length is 0 or > AgentTools.SummaryLimit) return new($"Write a summary of at most {AgentTools.SummaryLimit} characters.", true);
        if (language.Length is 0 or > AgentTools.LanguageLimit) return new("Name the language that the project mainly uses, such as English.", true);
        if (!await KnownAsync(folder, token)) return new(UnknownProject, true);
        _summaries.Save(folder, summary.ReplaceLineEndings(" "), language.ReplaceLineEndings(" "));
        return new("Saved.");
    }

    private async Task<ToolResult> CreateAsync(string name, string parent, CancellationToken token)
    {
        if (name.Length is 0 or > 64 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.') || name.EndsWith('.')
            || Reserved.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            return new("This is not a valid folder name.", true);
        await InitialDiscovery.WaitAsync(token);
        var roster = Roster;
        if (roster.Empty) return new(Skyreach.Core.Localization.Localizer.T(SetupNeeded), true);
        parent = Clean(parent);
        if (parent.Length == 0)
            parent = (await ProjectsAsync(token)).Select(p => p.Folder).Concat((await ChatsAsync("", "", "", 100, token)).Select(c => c.Folder))
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).Select(f => Path.GetDirectoryName(f) ?? "").Where(f => f.Length > 0)
                .GroupBy(f => f, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? "";
        if (parent.Length == 0) return new("Ask the user where to create it.", true);
        if (!Path.IsPathFullyQualified(parent) || parent.StartsWith(@"\\") || !Directory.Exists(parent)) return new("The parent has to be an existing folder on this PC.", true);
        var folder = Path.Combine(Path.GetFullPath(parent), name);
        if (await KnownAsync(folder, token)) return new($"This project already exists: {folder}", true);
        if (File.Exists(folder) || Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            return new($"{folder} already exists and is not empty. The user can add it in Codex, or choose another name.", true);
        try { Directory.CreateDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new($"Windows could not create {folder}.", true); }
        if (roster.Only is not { } only || IsCodex(only))
            await UseAsync(roster.Only ?? Codex, server => CodexProjects.EnsureAsync(server, new ChatProject(folder, name, "Codex"), token), token);
        lock (_gate) _created.Add(folder);
        Log.Info("Created a project folder for the user.");
        return new($"Created {folder}. It is empty. Use send_task with this project to start its first chat.");
    }

    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })];
    // An older Codex has no projects, so nothing there lists a folder without chats.
    private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);
    private bool Created(string folder) { lock (_gate) return _created.Contains(folder); }

    // Sending

    /// <summary>The connection that created the chat also runs it. An app that is open lists it after its next start.</summary>
    private async Task<(string Chat, CodexAppServerBackend Relay)> StartCodexAsync(AgentTask task, string folder, string? projectId, string title, CancellationToken token)
    {
        var starter = TaskBackend(task);
        Action<ModelUse> used = use => Used(task, use);
        starter.Used += used;
        try
        {
            var chat = await starter.StartThreadAsync(folder, projectId, title, token);
            starter.Used -= used; // NewRelay listens from here on.
            return (chat, starter);
        }
        catch
        {
            await starter.DisposeAsync();
            throw;
        }
    }

    private CodexAppServerBackend NewRelay(AgentTask task, CodexAppServerBackend? started = null)
    {
        var relay = started ?? TaskBackend(task);
        relay.Run = task.Run;
        relay.Used += use => Used(task, use);
        relay.TaskAnswer += answer => PromptUser(task, answer);
        relay.Notice += note =>
        {
            // Notices about the selected model, sandbox, etc. are not requests for input.
            if (note is "" or CodexAppServerBackend.NoProgress or CodexAppServerBackend.MayNeedApproval or CodexAppServerBackend.NeedsInput)
                Note(task, note);
        };
        relay.ResponseChanged += (activity, _) =>
        {
            Seen(task);
            if (activity == CodexAppServerBackend.PausedElsewhere) Note(task, activity);
            else if (task.Note == CodexAppServerBackend.PausedElsewhere) Note(task, "");
        };
        relay.RunsHere += () => { task.RanHere = true; Save(); };
        relay.Delivered += state => Delivered(task, state);
        task.Relay = relay;
        return relay;
    }

    private void Delivered(AgentTask task, Delivery state)
    {
        bool arrived;
        lock (_gate)
        {
            // Its message is in the chat now, so the saved copy goes.
            arrived = task.Ended == null && task.Delivery != Delivery.Active && state == Delivery.Active;
            if (task.Ended == null && task.Delivery != Delivery.Active) task.Delivery = state;
            task.Rejoined = false;
            // It still waits, so its beginning is yet to come.
            if (state == Delivery.Queued) task.SentBefore = false;
            if (arrived) task.LimitChange = null;
            if (arrived && task is { Followed: false, SentBefore: false })
            {
                task.Began = UtcNow;
                task.InQueue = UtcNow - (task.QueuedAt ?? task.StartedAt ?? task.Created);
            }
            if (Took(task))
            {
                task.Reached = true;
                TakeOver(task);
            }
        }
        if (arrived)
        {
            Save();
            if (!task.Answering && Roster.Only == null && !IsNamed(task))
                TaskNotice?.Invoke(new(task.Id, task.App, AppName(task.App), task.Label, TaskNoticeKind.Dispatched, Selection: ShownSelection(task)));
        }
        Changed?.Invoke();
    }

    /// <summary>Skyreach has found the turn of a task from before the last start.</summary>
    private void Seen(AgentTask task)
    {
        if (!task.Rejoined) return;
        task.Rejoined = false;
        Changed?.Invoke();
    }

    private void Note(AgentTask task, string note)
    {
        bool notify;
        lock (_gate)
        {
            if (_closing || task.Ended != null || task.Stop.IsCancellationRequested || note == task.Note) return;
            task.Note = note;
            // A wait can resolve while the chat is busy. Withdraw it, and give the next wait its own receipt.
            notify = note is ClaudeTasks.Waits or Antigravity.AntigravityTasks.Waits or Antigravity.AntigravityTasks.Blocked or CodexAppServerBackend.PausedElsewhere
                or CodexAppServerBackend.MayNeedApproval or CodexAppServerBackend.NeedsInput;
            task.StatePrompt = notify ? NewPrompt(task, Localization.Localizer.T(note)) : null;
            CountWait(task);
        }
        if (note.Length > 0) NeedsUser?.Invoke(task.Label, note);
        Changed?.Invoke();
        if (notify) ReportReady?.Invoke();
    }

    private IOtherRelay OtherRelay(AgentTask task, IOtherAgent other)
    {
        var relay = other.NewRelay();
        relay.ReadOnly = task.Read;
        relay.TurnResult += answer => PromptUser(task, answer);
        relay.Run = task.Run;
        relay.Used += use => Used(task, use);
        relay.Note += note =>
        {
            Seen(task);
            Note(task, note);
        };
        relay.RunsHere += () => { task.RanHere = true; Save(); };
        relay.Placed += (chat, place) => { (task.Chat, task.ClientId) = (chat, place); Save(); };
        relay.Delivered += state => Delivered(task, state);
        task.Relay = relay;
        return relay;
    }

    internal string AppName(string app) => app == TaskSchedule.Automatic ? Skyreach.Core.Localization.Localizer.T("Automatic")
        : _others.FirstOrDefault(o => o.App == app)?.Name
        ?? ClaudeAccounts.Of(app)?.Name
        ?? (app.StartsWith(ClaudeAccount.Prefix, StringComparison.Ordinal) ? $"{ClaudeCodeBackend.Name} ({app[ClaudeAccount.Prefix.Length..]})" : null)
        ?? CodexAccounts.Of(app)?.Name
        ?? (app.StartsWith(CodexAccount.Prefix, StringComparison.Ordinal) ? $"Codex ({app[CodexAccount.Prefix.Length..]})" : "Codex");

    private void Describe(AgentTask task, JsonElement read)
    {
        var thread = read.Prop("thread");
        task.Title = CodexThreads.Title(thread);
        // A named branch can have a different checkout. Keep the registered project for
        // duplicate detection, later continuations and the task list.
        if (task.Development == null) task.Folder = _worktrees.ProjectOf(Clean(thread.Str("cwd")));
    }

    /// <summary>What can be done about the work that runs in a chat, whoever started it.</summary>
    private sealed record Work(string App, string Chat, string? Task, bool CanSteer, bool CanStop, string? Limits, IReadOnlyList<string> Waiting);

    private Work At(string app, string chat, IOtherAgent? other)
    {
        lock (_gate)
        {
            var tasks = _tasks.Where(t => t.Ended == null && t.Chat == chat).ToList();
            var task = tasks.FirstOrDefault(t => t.Works && !t.Followed) ?? tasks.FirstOrDefault(t => t.Works);
            var canSteer = task?.CanSteer ?? other?.CanSteer(chat) == true;
            var canStop = task?.CanStop == true;
            return new(app, chat, task?.Id, canSteer, canStop, Limits(app, canSteer, canStop), tasks.Where(t => t != task && !t.Followed).Select(t => t.Id).ToList());
        }
    }

    private string? Limits(AgentTask task) => task is { Works: true } ? Limits(task.App, task.CanSteer, task.CanStop) : null;
    private string? Limits(string app, bool canSteer, bool canStop) => (canSteer, canStop) switch
    {
        (true, true) => null,
        (true, false) => $"Skyreach does not run this turn, so only the user can stop it, where {AppName(app)} runs it.",
        (false, true) => "This turn takes no further messages now.",
        _ => IsCodex(app) ? "Another app or a terminal runs this turn, with the permissions set there. It lets Skyreach only queue messages behind it. Only the user can stop it there."
            : $"This turn takes no messages from Skyreach now, and only the user can stop it, where {AppName(app)} runs it."
    };

    private static string Name(Delivery state) => state switch
    {
        Delivery.Sending => "sending", Delivery.Queued => "queued", Delivery.Active => "active",
        Delivery.NewTurn => "new_turn", Delivery.Unconfirmed => "unconfirmed", _ => "not_sent"
    };

    /// <summary>A busy chat got nothing. The agent decides what to do instead, so it gets every choice there is.</summary>
    private ToolResult Busy(Work work, string title, string folder)
    {
        List<string> choices = [];
        if (work.CanSteer)
            choices.Add((work.Task == null ? "read_chat with follow gives an id for steer_task" : $"steer_task with id {work.Task}") + ": adds this to the running work now. Best for a correction or change to that work.");
        if (work is { CanStop: true, Task: { } running }) choices.Add($"stop_task with id {running}, then send_task with the whole corrected task: when the running work is no longer wanted.");
        choices.Add("send_task to this chat with when \"queue\": starts after the current work. Until then it changes nothing there.");
        choices.Add("send_task with project for a new chat, or another chat, with when \"now\": runs beside it. Only for independent work that does not touch the same files.");
        return new(JsonSerializer.Serialize(new
        {
            delivery = Name(Delivery.NotSent), reason = BecameBusy + " Nothing was sent or queued.", app = work.App, chat = title, chat_id = work.Chat, project = folder,
            running_task = work.Task, waiting_tasks = work.Waiting.Count > 0 ? work.Waiting : null,
            can_steer = work.CanSteer, can_stop = work.CanStop, limits = work.Limits, choices, next = "Choose what fits the user's request yourself and do it now."
        }, Compact), true);
    }

    /// <summary>Call it inside the lock.</summary>
    private ToolResult? Refused(Request request)
    {
        var (chat, message) = (request.Chat, request.Message);
        var running = _tasks.Where(t => t is { Ended: null, Followed: false }).ToList();
        if (running.FirstOrDefault(t => IsFrom(t, request)) is { } same) return AlreadySent(same);
        if (chat.Length > 0 && _tasks.FirstOrDefault(t => t.Ended == null && t.Chat == chat && t.Added.Any(a => a.Text == message && a.State != Delivery.NotSent)) is { } has)
            return new($"This message was already added to task {has.Id}. It was not sent again. task_status shows how far it got.");
        // Parallel work that the user started has no limit and takes no place of the others.
        return running.Count(t => !RunsApart(t) && t.Checkout == null) >= MostRunning ? new($"{MostRunning} tasks are running. Wait for one to finish or stop one.", true) : null;
    }

    /// <summary>
    /// Nothing in a message shows whether it goes on with interrupted work or asks for something new, so only the agent can say it. This checks
    /// what Skyreach does know. The same work can go on in a new chat of the same project. Call it inside the lock.
    /// </summary>
    private ToolResult? CannotContinue(string id, string chat, string folder, out AgentTask? earlier)
    {
        earlier = null;
        if (id.Length == 0) return null;
        if (_tasks.FirstOrDefault(t => t.Id == id) is not { } task) return new("Unknown task in continues. Nothing was sent. Use an id from task_status or from the report, or leave continues out.", true);
        // It may have been continued before, and that was interrupted as well.
        while (Continuation(task) is { } next) task = next;
        if (chat.Length == 0 && !task.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))
            return new($"Task {id} belongs to another project. Nothing was sent. Use continues only with project \"{task.Folder}\" or chat \"{task.Chat}\", or leave it out.", true);
        if (chat.Length > 0 && chat != task.Chat) return new($"Task {id} belongs to another chat. Nothing was sent. Use continues only with chat \"{task.Chat}\", or leave it out.", true);
        if (task.Ended == null) return new($"Task {task.Id} has not ended, so there is nothing to continue. Nothing was sent. To change it, use steer_task, or send_task without continues.", true);
        // An explicitly linked answer without a footer can itself be continued.
        var action = task.CanGoOn ? task :
            task is { Ended: "completed", Delivery: Delivery.Active, IsOpen: false, Done: not true } ? ActionOf(task) : null;
        if (action != null)
        {
            if (chat.Length == 0 && (folder.Length == 0 || IsOwn(folder))) return new($"To resume this open action use chat {task.Chat} and continues {task.Id}. Nothing was sent.", true);
            if (WorkOf(action)?.Handling != null)
                return new($"Task {task.Id} already has a continuation in progress. Nothing was sent.", true);
            // Another agent has it now, so the old chat is no longer what keeps two of them apart.
            if (_tasks.FirstOrDefault(t => t.Ended == null && t.Handed == action) is { } other)
                return new($"Task {other.Id} already continues this work with {AppName(other.App)}. Nothing was sent. Use steer_task with that id to change it.", true);
            earlier = task;
            return null;
        }
        if (task.Ended is not ("failed" or "stopped" or Unverified)) return new($"Task {task.Id} was not interrupted: {task.Ended}. Nothing was sent. What the user wants now is new work, so leave continues out.", true);
        earlier = task;
        return null;
    }

    /// <summary>The task that goes on with this one. What a busy chat did not take does not count. Call it inside the lock.</summary>
    private AgentTask? Continuation(AgentTask task) => _tasks.LastOrDefault(t => t.Earlier == task && t.Problem != BecameBusy);
    private static IEnumerable<AgentTask> Before(AgentTask task)
    {
        for (var earlier = task.Earlier; earlier != null; earlier = earlier.Earlier) yield return earlier;
    }

    private async Task<ToolResult> SendAsync(string app, string chat, string project, string message, string when, string summary, string after, string continues, CancellationToken token, RunOf? scheduled = null, string dispatch = "", string notes = "", bool bypassDraft = false, string workload = "", ModelChoice? overrides = null, TaskScope? scope = null, string work = "", string sameWork = "", string? asked = null, bool holdMerge = false, string branch = "", bool parallel = false, string before = "", bool manual = false, Grouping? group = null, string files = "", string repairs = "", DispatchAssessment? assessment = null)
    {
        // What the caller named, before Skyreach chooses.
        asked ??= app;
        // The settings and the words of the user as they are at the time of the call.
        var (mode, said, userTurn) = (_confirmationMode, UserWords, UserTurn);
        summary = ClaudeSessions.Preview(summary);
        if (group is { Acceptance.Length: > AgentTools.NotesLimit }) return new("Shorten the acceptance criteria.", true);
        if (WrongApp(app) is { } wrong) return wrong;
        if (when is not ("" or AgentTools.Now or AgentTools.Queue)) return new($"when has to be \"{AgentTools.Now}\" or \"{AgentTools.Queue}\".", true);
        if (when == AgentTools.Queue && chat.Length == 0) return new($"Only an existing chat has something to wait for. Use when \"{AgentTools.Now}\" for a new chat.", true);
        if (dispatch is not ("" or AgentTools.DispatchImmediate or AgentTools.DispatchConfirm or AgentTools.DispatchBuffered))
            return new($"dispatch has to be \"{AgentTools.DispatchImmediate}\", \"{AgentTools.DispatchConfirm}\" or \"{AgentTools.DispatchBuffered}\".", true);
        if (notes.Length > AgentTools.NotesLimit) return new($"Write notes of at most {AgentTools.NotesLimit} characters.", true);
        if (work is not ("" or AgentTools.WorkEdit or AgentTools.WorkRead)) return new($"work has to be \"{AgentTools.WorkEdit}\" or \"{AgentTools.WorkRead}\".", true);
        if (after.Length > 0)
            lock (_gate)
                if (_tasks.FirstOrDefault(t => t.Id == after) is not { } first) return new("Unknown task in after. Use an id from task_status.", true);
                else if (first.Ended != null && _tasks.FirstOrDefault(t => t is { Ended: null, Followed: false } && t.Awaited == after && (t.Development?.Branch ?? "") == branch && Asks(t, message)
                    && (chat.Length > 0 ? t.Chat == chat : t.Folder.Equals(_worktrees.ProjectOf(Clean(project)), StringComparison.OrdinalIgnoreCase)
                        && (asked.Length == 0 || t.App == asked) && t.Read == (work == AgentTools.WorkRead))) is { } sent) return AlreadySent(sent);
                else if (first.Ended != null) return new($"Task {after} has already ended: {first.Ended}. Nothing was sent. If the user's condition is met, send this task without after.", true);
        // What waits for another task also waits for the chat it goes to. Nobody could decide about a busy chat then.
        var now = when != AgentTools.Queue && (after.Length == 0 || chat.Length == 0);
        var side = project.Equals(AgentTools.Side, StringComparison.OrdinalIgnoreCase);
        var pc = scope != null;
        if (pc && (_denied || Desktop == null)) return new(NoPc, true);
        if (pc && when == AgentTools.Queue) return new("Task access requires a free chat. Use when now.", true);
        if (side)
        {
            var active = ChatApp;
            if (!AllowSideChats) return new(SideDisabled, true);
            if (app.Length > 0 && app != active) return new(SideAccountOnly, true);
            if (WrongApp(active) is { } unavailable) return unavailable;
            (asked, app, project) = (active, active, ManagedFolder(active));
        }
        if (chat.Length > 0 == project.Length > 0) return new("Give either chat or project.", true);
        if (message.Length is 0 or > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        var folder = _worktrees.ProjectOf(Clean(project));
        Request request;
        lock (_gate)
        {
            chat = ChatNow(continues, chat);
            // A next step needs the files that the one before it leaves.
            var shares = sameWork.Length == 0 && branch.Length == 0 && chat.Length == 0 && _tasks.FirstOrDefault(t => t.Id == after || after.Length == 0 && t.Id == continues && t.CanGoOn) is { } prerequisite && prerequisite.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) ? prerequisite.Id : sameWork;
            request = new(asked, chat, folder, message, after, shares, work == AgentTools.WorkRead, branch);
            if ((Refused(request) ?? CannotContinue(continues, chat, folder, out _) ?? CannotShare(sameWork, chat, folder)) is { } refused) return refused;
            sameWork = shares;
        }
        if (await ReconcileAsync(continues, request, token) is { } there) return there;

        var id = Guid.NewGuid().ToString("N")[..8];
        var clientId = Guid.NewGuid().ToString();
        AgentTask task;
        var busy = false;
        var found = chat.Length > 0 ? await OtherChatAsync(chat, token, app) : null;
        if (found == null && chat.Length > 0 && continues.Length > 0 && NewestLocked(continues) is { } priorChat && IsClaude(priorChat.App) && WrongApp(priorChat.App) is { } missingChatAccount)
            return missingChatAccount;
        if (found != null && !Directory.Exists(found.Value.Chat.Folder) && _worktrees.Of(found.Value.Chat.Folder) is not { Snapshot: true }) return new("The folder of this chat no longer exists.", true);
        if (found?.Chat.CannotContinue is { } closed) return new(closed, true);
        var other = side ? _others.FirstOrDefault(o => o.App == app) : found?.Agent;
        var selection = asked.Length > 0 && chat.Length == 0 && !side && continues.Length == 0 ? YourChoice : "";
        var demand = FiveHourDemand(message, workload.Length > 0 ? workload : dispatch, scheduled == null ? null : Schedules.Find(scheduled.Schedule));
        // An addition can inherit the pending card's provider even if no
        // standalone proposal would have enough quota. Claim it under _gate.
        var tryGroupFirst = group is { Into.Length: > 0 } && !manual && !parallel && before.Length == 0 &&
            !pc && !side && chat.Length == 0 && app.Length == 0 && continues.Length == 0 && work != AgentTools.WorkRead;
        if (chat.Length == 0 && !side)
        {
            var automatic = app.Length == 0 && continues.Length == 0 && !tryGroupFirst;
            if (automatic)
            {
                await InitialDiscovery.WaitAsync(token);
                if (Roster.Empty) return new(Skyreach.Core.Localization.Localizer.T(SetupNeeded), true);
            }
            if (!await KnownAsync(folder, token)) return new(UnknownProject, true);
            if (automatic)
            {
                (app, selection) = await SelectAgentAsync(folder, demand, overrides, token);
                if (app.Length == 0) return new(selection, true);
            }
            else if (app.Length == 0 && !tryGroupFirst)
            {
                app = NewestLocked(continues)?.App ?? await LastAppAsync(folder, token);
                if (WrongApp(app) is { } unavailable) return unavailable;
            }
            other = _others.FirstOrDefault(o => o.App == app);
            if (other?.CannotStart(folder) is { } reason) return new(reason, true);
        }
        var answering = after.Length == 0 && scheduled == null;
        if (other != null)
        {
            busy = found != null && other.Busy(chat);
            task = new AgentTask(other.App, id, chat, "", UtcNow)
            {
                Conversation = Conversation,
                Title = found?.Chat.Title ?? ClaudeSessions.Preview(message), Folder = found is { } its ? _worktrees.ProjectOf(its.Chat.Folder) : folder, Place = _worktrees.Of(found?.Chat.Folder ?? "")?.Place, Message = message, Now = now, Summary = summary, After = Optional(after), Scheduled = scheduled,
                DraftNotes = notes
            };
        }
        else if (chat.Length > 0)
        {
            if (await ThreadAsync(chat, token) is not var (codexApp, thread)) return UnknownChat;
            busy = (await TurnsAsync(codexApp, chat, 1, token)).FirstOrDefault() is { ValueKind: JsonValueKind.Object } last && Running(chat, last);
            task = new AgentTask(codexApp, id, chat, clientId, UtcNow)
            {
                Conversation = Conversation,
                Title = CodexThreads.Title(thread), Folder = _worktrees.ProjectOf(Clean(thread.Str("cwd"))), Place = _worktrees.Of(Clean(thread.Str("cwd")))?.Place, Message = message, Now = now, Summary = summary, After = Optional(after), Scheduled = scheduled,
                DraftNotes = notes
            };
        }
        else task = new AgentTask(app, id, "", clientId, UtcNow)
        {
            Conversation = Conversation,
            Title = ClaudeSessions.Preview(message), Folder = folder, Message = message, Now = now, Summary = summary, After = Optional(after), Scheduled = scheduled,
            DraftNotes = notes
        };
        var lookup = side && work == AgentTools.WorkRead;
        var named = assessment is { TargetWords: { Length: > 0 } quote } && !side && (chat.Length > 0 ? DispatchPolicy.NamesChat(chat, task.Title, quote, said)
            : asked.Length > 0 && continues.Length == 0 && DispatchPolicy.NamesAgent(task.App, AppName(task.App), quote, said));
        var decision = DispatchPolicy.Decide(new(assessment, named, lookup, Held: dispatch == AgentTools.DispatchConfirm));
        var effectiveDispatch = ResolveDispatch(mode, decision, side || after.Length > 0 || continues.Length > 0, bypassDraft || scheduled != null);
        var isDraft = effectiveDispatch != AgentTools.DispatchImmediate;
        (task.IsDraft, task.Answering, task.Delivery) = (isDraft, answering && !isDraft, isDraft ? Delivery.NotSent : Delivery.Sending);
        (task.Assessment, task.AssessedTurn, task.DraftedTurn, task.Held, task.HeldTurn) = (assessment, userTurn, userTurn, dispatch == AgentTools.DispatchConfirm, userTurn);
        task.Buffer = DispatchPolicy.Countdown(decision.Tier, CountdownSeconds) ?? TimeSpan.Zero;
        if (scope != null)
            lock (_gate)
                if (PrepareAccess(task, scope, out task.Prepared) is { } error) return error;
        (task.Pc, task.Read, task.Shares, task.Awaited, task.HoldMerge) = (pc, work == AgentTools.WorkRead, sameWork, after, holdMerge);
        task.Selection = selection;
        var inProject = !IsOwn(task.Folder) && Directory.Exists(task.Folder);
        var projectEdit = !task.Read && inProject;
        if ((parallel || branch.Length > 0) && (!projectEdit || parallel && (chat.Length > 0 || branch.Length > 0 || continues.Length > 0 || sameWork.Length > 0)))
            return new("Choose a project edit. Parallel work needs an independent new chat without a named branch.", true);
        var repo = inProject ? await RepoWorktrees.FindAsync(task.Folder, token) : null;
        if (branch.Length > 0 && (repo == null || branch.StartsWith('-') || branch.Any(char.IsControl) || branch.Length > 240))
            return new("Give a local branch name in a Git project.", true);
        ToolResult? grouped = null;
        var key = inProject ? RepoWorktrees.RealPath(repo?.Common ?? task.Folder) : "";
        task.QueueKey = key;
        if (tryGroupFirst)
        {
            lock (_gate)
                if (Register(groupOnly: true) is { } error) return error;
            if (grouped == null)
            {
                (app, selection) = await SelectAgentAsync(folder, demand, overrides, token);
                if (app.Length == 0) return new(selection, true);
                other = _others.FirstOrDefault(o => o.App == app);
                if (other?.CannotStart(folder) is { } reason) return new(reason, true);
                (task.App, task.Selection, task.ClientId) = (app, selection, other == null ? clientId : "");
            }
        }
        if (grouped == null)
            lock (_gate)
                if (Register(groupOnly: false) is { } error) return error;

        ToolResult? Register(bool groupOnly)
        {
            if (_closing) return new("Skyreach is closing.", true);
            // Another call may have sent something since the first look.
            if (Refused(request) is { } refused) return refused;
            if (CannotContinue(continues, chat, task.Folder, out var earlier) is { } invalid) return invalid;
            task.SetEarlier(earlier);
            if (repairs.Length > 0)
            {
                if (FindBlocker(task, repairs, out var target) is { } no) return new($"{no} Nothing was sent. Correct repairs or leave it out.", true);
                if (target.StartsWith(CheckoutPrefix, StringComparison.Ordinal) && (parallel || holdMerge || sameWork.Length > 0 || after.Length > 0 || continues.Length > 0))
                    return new("Send a checkout repair separately, without parallel work or dependencies on the held task.", true);
                task.Repairs = target;
            }
            task.Overrides = Merge(task.Earlier?.Overrides ?? new(), overrides ?? new());
            if (chat.Length > 0 && after.Length == 0 && _tasks.Any(t => t.Chat == chat && t is { Pc: true, Ended: null, IsDraft: false, After: null, ResumeAt: null }))
                return new("A desktop verification task owns this chat. Wait for it to finish before sending another task.", true);
            busy |= chat.Length > 0 && _tasks.Any(t => t is { Ended: null, Followed: false, After: null, IsDraft: false } && t.Chat == chat);
            if (busy && pc && !now) return new("Desktop verification requires a free project chat.", true);
            if (after.Length > 0)
            {
                if (_tasks.FirstOrDefault(t => t.Id == after) is not { Ended: null })
                    return new($"Task {after} has just ended. Nothing was sent. Look at task_status, then send this task without after if the user's condition is met.", true);
                if (!isDraft) task.Delivery = Delivery.Queued;
            }
            if (effectiveDispatch == AgentTools.DispatchBuffered) SetCountdown(task);
            if (!busy || !now)
            {
                var shared = _tasks.FirstOrDefault(t => t.Id == sameWork);
                var inherited = earlier ?? shared;
                var separate = inherited?.Development == null && (task.Place?.IsOwn == true || inherited?.Place?.IsOwn == true);
                if (separate && branch.Length > 0 && branch != (task.Place ?? earlier?.Place ?? shared?.Place)?.Branch)
                    return new("The task already belongs to a different worktree.", true);
                if (projectEdit && !parallel && !separate &&
                    (repo != null || chat.Length == 0 || group is { Acceptance.Length: > 0 } || inherited?.Development != null))
                {
                    if ((!tryGroupFirst || groupOnly) && !manual && before.Length == 0 && group is { Into.Length: > 0 } && GroupTarget(task, key, branch, group) is { } target)
                    {
                        grouped = AppendRequirement(target, task, group, demand);
                        group.Sent = target;
                    }
                    else if (!groupOnly && Enqueue(task, key, repo != null, branch, before, manual, group?.Acceptance ?? "") is { } conflict) return conflict;
                }
                if (!groupOnly && grouped == null)
                {
                    if (task.Development is { } sized) task.Development = sized with { Demand = demand };
                    if (task.Development is { } queued && Expected(files) is { } expected) task.Development = queued with { Files = expected };
                    Add(task);
                    if (group != null) group.Sent = task;
                    if (group != null && task.IsDraft) Suggest(task, group);
                    // A place in the queue does not replace the countdown before it.
                    if (QueueBlocked(task) && task.Development is { } waiting) task.Development = waiting with { Queued = true };
                    if (task.Development != null && !Save())
                    {
                        _tasks.Remove(task);
                        return new("Could not save the project queue. Nothing was sent.", true);
                    }
                }
            }
            // The change now goes this way, so it is no longer missing.
            if (chat.Length > 0 && (!busy || !now) && !isDraft) foreach (var waiting in _tasks.Where(t => t.Chat == chat)) waiting.Added.RemoveAll(a => a.State == Delivery.NotSent);
            return null;
        }
        if (grouped != null)
        {
            Changed?.Invoke();
            return grouped;
        }
        if (busy && now)
        {
            Log.Info($"Nothing sent to a busy chat app={task.App} characters={message.Length}");
            return Busy(At(task.App, chat, other), task.Title, task.Folder);
        }
        if (task.Development == null) Save();
        else
        {
            if (branch.Length > 0) Track(LearnBranchAsync(key, task.Folder));
            LookAtFiles(task);
        }
        Log.Info($"Task {id} for another chat app={task.App} characters={message.Length} new={chat.Length == 0} busy={busy} when={(now ? AgentTools.Now : AgentTools.Queue)} dispatch={effectiveDispatch}{(mode == TaskConfirmation.Smart && !bypassDraft && scheduled == null ? $" reason={decision.Reason}" : "")}");
        Changed?.Invoke();
        if (after.Length > 0 && !isDraft)
            return new($"Task {id} waits until task {after} has ended. Not sent.\n" + Details(task));
        if (isDraft)
        {
            return DraftAnswer(task, decision.Why, mode);
        }
        if (scheduled != null)
        {
            // Nobody waits for an answer here. Whatever comes of it is reported.
            Schedules.Began(scheduled.Run, id);
            _ = RunAsync(task, stop => DeliverAsync(task, stop));
            return new($"Task {id} has started.");
        }
        return await LaunchAndSettleAsync(task, side, other, token);
    }

    /// <summary>What the agent hears about a draft whose card the user sees.</summary>
    private ToolResult DraftAnswer(AgentTask task, string why, string mode)
    {
        var then = task.After is { } after ? $"Once sent, it waits for task {after}. " : "";
        if (task.Countdown != null)
            return new($"Task {task.Id}: {task.Buffer.TotalSeconds:0}-second countdown. {why}. {CountdownRule} {then}\n" + Details(task));
        return new($"Task {task.Id}: draft awaiting confirmation. Nothing sent. {then}{(mode == TaskConfirmation.Smart ? why : "")}\n" + Details(task));
    }

    /// <summary>The automatic-eligible app that the project used last and that can start a chat there.</summary>
    private async Task<string> LastAppAsync(string folder, CancellationToken token)
    {
        await InitialDiscovery.WaitAsync(token);
        if (Roster.Only is { } only) return only;
        return (await ChatsAsync("", folder, "", 10, token)).Select(c => c.App)
            .FirstOrDefault(a => Roster.Includes(a) && _others.FirstOrDefault(o => o.App == a)?.CannotStart(folder) == null)
            ?? AutomaticApps().FirstOrDefault() ?? Codex;
    }

    /// <summary>What the agent needs to decide about this task and the ones beside it.</summary>
    private string Details(AgentTask task)
    {
        lock (_gate)
        {
            return JsonSerializer.Serialize(new
            {
                id = task.Id, pc = task.Pc ? true : (bool?)null, app = Roster.Only == task.App ? null : ShownApp(task), selection_reason = Optional(ShownSelection(task)), chat_id = task.PendingApp == null ? Optional(task.Chat) : null, state = task.State, delivery = Name(task.Delivery), is_draft = task.IsDraft ? true : (bool?)null,
                dispatch_at = task.DispatchAt is { } sendAt ? Time(new DateTimeOffset(sendAt, TimeSpan.Zero)) : null, notes = Optional(task.DraftNotes),
                can_steer = task.CanSteer, can_stop = task.CanStop,
                limits = Limits(task), waits = WaitsFor(task), read_only = task.Read ? true : (bool?)null, worktree = task.Place is { IsOwn: true } place ? new { folder = place.Top, branch = place.Branch } : null, copy = CopyInfo(task), moved = Moved(task), resume_at = task.ResumeAt is { } at ? Time(new DateTimeOffset(at, TimeSpan.Zero)) : null,
                model = Optional(task.Run?.Label ?? ""), requested = task.Overrides.IsDefault ? null : task.Overrides, actual = task.Actual, model_note = Optional(task.ModelNote)
            }, Compact);
        }
    }

    /// <summary>What a task that only reads can see.</summary>
    private static object? CopyInfo(AgentTask task) => task.Place is { Snapshot: true } copy ? new { commit = copy.Base, without = "staged, unstaged and untracked changes" } : null;

    private static string? Moved(AgentTask task) => task.MovedFrom is not { } title ? null
        : $"The chat \"{title}\" was long and had rested, so its agent would have read all of it again. Skyreach started a new chat for this instead and gave it a note about the old one.";

    private static string Short(string text) => text.Length > 200 ? text[..200] + "…" : text;

    /// <summary>How long a tool call waits to hear what became of a message.</summary>
    internal static TimeSpan SettleWait = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Wait a moment until it is known how far a task got. Returns the problem when it was not delivered, or perhaps not. Then this answer replaces
    /// the report. Everything else that ended meanwhile is still reported.
    /// </summary>
    private async Task<string?> SettleAsync(AgentTask task, Func<bool> settled, CancellationToken token)
    {
        var (raise, failed) = (false, (string?)null);
        var waited = false;
        try
        {
            for (var until = DateTime.UtcNow + SettleWait; task.Ended == null && !settled() && DateTime.UtcNow < until;) await Task.Delay(50, token);
            waited = true;
        }
        finally
        {
            lock (_gate)
            {
                task.Answering = false;
                if (task is { Ended: not null, Reported: false })
                {
                    if (waited && task.Delivery is Delivery.NotSent or Delivery.Unconfirmed) (failed, task.Reported) = (task.Problem ?? "", true);
                    else raise = true;
                }
            }
            if (failed != null) Save();
            if (raise) ReportReady?.Invoke();
        }
        return failed;
    }

    // Steering

    internal static TimeSpan SteerWait = TimeSpan.FromSeconds(5);

    /// <summary>Add a message to a task while it runs, or amend/dispatch a pre-dispatch draft. Nothing else happens to a running task when steering does not work: the agent decides what comes next.</summary>
    private async Task<ToolResult> SteerAsync(string id, string message, string summary, string notes, string dispatch, string app, ModelChoice overrides, CancellationToken token,
        string acceptance = "", string requirement = "", string into = "", string reason = "", bool byUser = false, string files = "", string repairs = "", DispatchAssessment? assessment = null)
    {
        AgentTask? task;
        bool unstarted;
        lock (_gate)
        {
            // The id of a request that was combined with another card means its part of that card.
            if (Holder(id) is { } holder) (id, requirement) = (holder.Id, FirstText(requirement, id));
            task = _tasks.FirstOrDefault(t => t.Id == id);
            unstarted = task != null && Unstarted(task);
        }
        if (task == null) return new("Unknown task. Use an id from task_status.", true);
        if (repairs.Length > 0)
        {
            if (LinkRepair(task, Current(repairs)) is { } no) return new($"{no} Nothing was changed.", true);
            if (message.Length + summary.Length + notes.Length + dispatch.Length + app.Length + acceptance.Length + into.Length + files.Length == 0 && overrides.IsDefault)
                return new((task.Repairs.Length == 0 ? "The link was removed.\n" : "Linked. Once this task has started, it alone shows what becomes of the blocked work.\n") + Details(task));
        }
        if (into.Length > 0)
        {
            if (message.Length + summary.Length + notes.Length + app.Length > 0 || !overrides.IsDefault || dispatch is not ("" or AgentTools.DispatchImmediate))
                return new("Nothing was changed. Edit the task first, then attach it in a call of its own.", true);
            if (dispatch.Length == 0 && Recommend(id, Current(into), reason, acceptance) is { } judged) return judged;
            return Attach(id, Current(into), reason, acceptance, dispatch == AgentTools.DispatchImmediate, byUser);
        }
        if (unstarted && await TryAmendAsync(task, message, summary, notes, dispatch, app, overrides, acceptance, requirement, files, token, assessment) is { } amended)
            return amended;
        if (app.Length > 0 && message.Length + summary.Length + notes.Length + dispatch.Length + acceptance.Length + files.Length == 0 && Reassign(task, app, overrides) is { } reassigned) return reassigned;
        if (!overrides.IsDefault) return new("Only tasks that have not started can change model or effort.", true);
        if (app.Length > 0) return new("Only a task that has not started can change its agent or account. Nothing was changed.", true);
        if (message.Length is 0 or > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        // It may have been sent only a moment ago.
        for (var until = DateTime.UtcNow + SteerWait; task is { Ended: null, Works: false } && DateTime.UtcNow < until;) await Task.Delay(100, token);
        if (task.Recovery != null)
            return new($"Task {id} waits a moment after a temporary error of its provider and then goes on in the same chat by itself. Nothing was added. Add it again once task_status shows that it works.\n" + Details(task), true);
        if (task is { Ended: null, Works: false })
            return new($"Task {id} has not started yet, so there is nothing to steer. Nothing was added. " +
                (task.CanStop ? "Stop it with stop_task and send the corrected task again.\n" : "Look at task_status again in a moment.\n") + Details(task), true);

        var added = new Addition(message, ClaudeSessions.Preview(summary));
        int promptNumber;
        lock (_gate)
        {
            promptNumber = task.PromptNumber;
            if (task.Added.FirstOrDefault(a => a.Text == message && a.State != Delivery.NotSent) is { } same)
                return new($"This message was already added to task {id}. Its delivery is {Name(same.State)}. It was not sent again.");
            // Listed before it is sent, so nothing is forgotten when this call is cut short.
            if (!task.CanSteer) added.State = Delivery.NotSent;
            // The user has to see that a change is not in effect. A new try replaces the last one.
            if (task.Ended == null)
            {
                task.Added.RemoveAll(a => a.Text == message);
                task.Added.Add(added);
            }
        }
        Changed?.Invoke();
        if (added.State != Delivery.NotSent)
        {
            void Report(Delivery state)
            {
                lock (_gate)
                {
                    added.State = state;
                    // A late receipt must not dismiss a question asked after this message.
                    if (task.PromptNumber == promptNumber && state is Delivery.Active or Delivery.NewTurn) task.Asked = null;
                    CountWait(task);
                }
                Changed?.Invoke();
            }
            try { await task.Relay!.SteerAsync(message, Report, token); }
            catch (Exception error) when (error is OperationCanceledException or IOException or AgentError or ClaudeError or ObjectDisposedException)
            {
                Log.Warning($"A message to task {id} has no receipt ({error.GetType().Name}).");
            }
        }
        Delivery state;
        lock (_gate)
        {
            // It may have left, and a receipt can still come.
            if (added.State == Delivery.Sending) added.State = Delivery.Unconfirmed;
            state = added.State;
        }
        Save();
        Changed?.Invoke();
        Log.Info($"Steering task {id} app={task.App} characters={message.Length} delivery={Name(state)}");
        var chat = $"task {id} (\"{task.Title}\")";
        return state switch
        {
            Delivery.Active => new($"Delivered to {chat}. The turn that is running has it. Skyreach brings the result to this chat later. Tell the user in one sentence, then end your turn.\n" + Steered()),
            Delivery.Queued => new($"{AppName(task.App)} accepted the message for {chat}. The running turn has not read it yet and takes it at its next step. " +
                "Tell the user that it is waiting there, not that it is in effect. Do not send it again.\n" + Steered()),
            Delivery.NewTurn => new($"The turn of {chat} had just ended, so the message started a new one in the same chat. Do not send it again. " +
                "The result of the task does not cover it. Call read_chat with follow to get the new turn's result too.\n" + Steered()),
            Delivery.Unconfirmed => new($"The message for {chat} was handed over, but nothing confirms that it arrived. Do not send it again, also not in another way. " +
                "task_status shows a late confirmation, and read_chat shows whether the chat has it. Tell the user that it is not certain.\n" + Steered(), true),
            _ when task.CanGoOn => new($"Task {id} has already ended: {task.Ended}. Nothing was added. To finish the same work after the user addressed the request, use send_task with chat {task.Chat} and continues {id}.", true),
            _ when task.Ended != null => new($"Task {id} has already ended: {task.Ended}. Nothing was added. If the change is still needed, use send_task with chat {task.Chat} and when \"{AgentTools.Now}\".", true),
            _ => new($"Nothing was added to {chat}, and nothing was queued. {Limits(task) ?? "Its turn may just be ending."} Choose what fits: " +
                (task.CanStop ? "stop_task and then the whole corrected task with send_task; " : "") +
                $"send_task with chat {task.Chat} and when \"{AgentTools.Queue}\", which has no effect until the running work has ended; or, only for independent work that does not touch " +
                $"the same files, send_task to another or a new chat with when \"{AgentTools.Now}\". Do not start a second chat that corrects files the running one still changes.\n" + Steered(), true)
        };

        string Steered() => JsonSerializer.Serialize(new { id, chat_id = task.Chat, message_delivery = Name(state), state = task.State, can_steer = task.CanSteer, can_stop = task.CanStop }, Compact);
    }

    private async Task RunAsync(AgentTask task, Func<CancellationToken, Task<RelayResult>> work)
    {
        try { await FinishAsync(task, work); }
        // The next one looks at how this one ended.
        finally
        {
            // Reserve pending merges before a writer hands off its checkout. A finished
            // worktree, on the other hand, must be free when the merge examines it.
            var writer = task is { Read: false, Place.IsOwn: false };
            try { if (writer) PumpMerges(); }
            finally { task.Turn?.Dispose(); }
            if (!writer && !task.Read) PumpMerges();
            if (task is { Ended: not null, Place: { Snapshot: true } copy }) Track(CleanCopyAsync(copy.Top));
        }
    }

    private async Task FinishAsync(AgentTask task, Func<CancellationToken, Task<RelayResult>> work)
    {
        RelayResult result;
        try { result = await Task.Run(() => work(task.Stop.Token)); }
        catch (OperationCanceledException) { result = new(false, "Stopped", "", Unsure: HandedOver()); }
        catch (Exception error)
        {
            Log.Warning($"Task {task.Id} failed ({error.GetType().Name}).");
            var known = error is CodexAppServerException or ClaudeError or AgentError;
            result = new(false, known ? error.Message : "Skyreach could not follow this task.", "", Unsure: !known && HandedOver());
        }
        // These agents get a message in one step that Skyreach cannot take back.
        bool HandedOver() => task is { Followed: false, Relay: not null } && !IsCodex(task.App) && task.Delivery != Delivery.Queued;
        // The saved ID lets the next start pick it up. What another card has now ends there.
        if (_closing || task.JoinedTo.Length > 0) return;
        if (await RestoreLimitAsync(task, result)) return;
        task.LimitChange = null;
        if (result.Message.Length > 0) task.Message = result.Message;
        if (IsCodex(task.App) && !task.Followed && result.Error?.Contains("blocked by policy", StringComparison.OrdinalIgnoreCase) == true)
            result = result with { Error = Localization.Localizer.T("Codex blocked the action by policy. There is no pending approval. Ask the Codex administrator to review the policy.") };
        var answer = result.Answer;
        if (!task.Followed && !task.Read && MergeOf(task) is { } request && RegressionLine().IsMatch(answer))
        {
            if (_merges.Update(request.Id, m => m with { Regression = RegressionState.Pending, RegressionKey = "", TestedRevision = "" }) == null)
                result = result with { Error = NotSaved };
            result = result with { Answer = answer = RegressionLine().Replace(answer, "") };
        }
        // It counts also when the rest of the answer does not.
        if (!task.Followed && TakeHold(ref answer) is { } hold)
        {
            result = result with { Answer = answer };
            if (!task.Read && MergeOf(task) is { } held) HoldMerge(held.Id, hold);
        }
        var done = false;
        ((task.Result, task.Say, task.Attention, task.Waiting), task.Problem) = (task.Followed ? (result.Answer, null, null, false) : TaskOutcome.Read(result.Answer, out done), result.Error);
        task.Done = done;
        var optimization = done && !task.Result.Contains(ItemPrefix, StringComparison.Ordinal) && task.Read && task.Scheduled == null ? TaskOutcome.TakeOptimization(task.Id, ref task.Result) : null;
        // Codex names a new chat while it works.
        if (IsCodex(task.App) && task.Chat.Length > 0) try { Describe(task, await QueryAsync(task.App, "thread/read", new { threadId = task.Chat, includeTurns = false }, _shutdown.Token)); }
        catch (Exception error) when (error is CodexAppServerException or AgentError or OperationCanceledException or ObjectDisposedException) { }
        if (_closing) return;
        if (result.Error != null) task.Written = TaskOutcome.Read(task.WrittenSoFar).Result;
        // The model call that was cut off may never be counted.
        if (task.Used is { } tokens) task.Tokens = result.Error != null ? tokens with { AtLeast = true } : tokens;
        if (task.Followed && result.Error is TooLong or CodexAppServerBackend.TimedOut) task.Problem = "Skyreach stopped following this after a long time. It may still be running.";
        else if (!task.Followed && result is { Sent: false, Unsure: true })
            task.Problem = "It is not certain whether the message was delivered. Look into the chat before anything is sent again. " + result.Error;
        else if (!task.Followed && !result.Sent && result.Error != "Stopped" && result.Error != BecameBusy) task.Problem = "The message was not delivered. " + result.Error;
        else if (result is { Sent: true, Unsure: true }) task.Problem = result.Error + " The message was still waiting there, so it may never have been read.";
        lock (_gate)
        {
            task.Note = "";
            task.Checkout = null;
            task.StatePrompt = null;
            task.Asked = null;
            CountWait(task, ended: true);
            if (result.Error != null) (task.Prompt, task.PromptAnswer) = (null, null);
        }
        if (await TryHoldForLimitResetAsync(task, result)) return;
        task.FinalUsage = task.Usage;
        var unsynced = await UnsyncedAsync(task, result);
        bool report, looks;
        List<AgentTask> next;
        lock (_gate)
        {
            // What was still in the queue when it was stopped has been taken back.
            var takenBack = result.Error == "Stopped" && task.Delivery == Delivery.Queued;
            task.Delivery = result.Unsure ? Delivery.Unconfirmed : result.Sent && !takenBack ? Delivery.Active : Delivery.NotSent;
            var ending = task.Followed && task.Stop.IsCancellationRequested ? "no longer followed" : Ending(result.Error);
            // Stopped by the user in this chat, who does not need a report about it. What ended by itself before that does need one.
            if (task.Stop.IsCancellationRequested && (task.Followed || ending != "completed" && result.Error != CodexAppServerBackend.NotStopped)) task.Reported = true;
            (task.EndedAt, task.Rejoined) = (UtcNow, false);
            task.Ended = ending;
            ReadChecks(task);
            if (task.Ended == "completed" && !task.Followed && TaskOutcome.ExplicitFailure(result.Answer) is { } failure)
            {
                task.Problem = task.Attention;
                task.Ended = failure;
            }
            LeaveSync(task, unsynced);
            task.Unread = task is { Ended: "completed", Integrates.Length: 0 } && TaskOutcome.HasOutput(result.Answer);
            task.Settling = task.Scheduled != null;
            TakeOver(task);
            SettleAction(task);
            if (optimization != null) PrepareOptimization(task, optimization);
            next = SettleFollowUps(task);
            // A later answer, failure, refusal or follow-up still needs its own report.
            if (task.PromptAnswer != null && (ending != "completed" || task.PromptAnswer != result.Answer || task.Next != null || task.ModelNote.Length > 0
                || task.Added.Any(a => a.State != Delivery.Active) || IsApart(task) || task.MovedFrom != null && !task.MoveTold))
                task.PromptAnswer = null;
            if (task.PromptAnswer != null && task.Prompt == null) task.Reported = true;
            report = task is { Reported: false, Answering: false };
            looks = NeedsInspection(task);
            task.Settling |= looks;
        }
        // Saved before the task is, so a restart finds the result.
        EndRun(task);
        if (task is { Scheduled: { } run, PromptAnswer: not null, Reported: true }) Schedules.Told([run.Run]);
        lock (_gate) task.Settling = looks;
        Log.Info($"Task {task.Id} {task.Ended} delivery={Name(task.Delivery)} minutes={(DateTime.UtcNow - task.Created).TotalMinutes:F1} characters={result.Answer.Length}");
        // Follow-ups in the same worktree are listed already, so this waits for them.
        await SettleMergeAsync(task);
        RetryRepaired(task);
        if (Save()) StartFollowUps(next);
        LookAtFiles(task);
        Changed?.Invoke();
        if (looks)
        {
            Task look;
            // Nothing of this may still run in the project once Skyreach has ended.
            lock (_gate)
            {
                look = _closing ? Task.CompletedTask : Task.Run(() => LookAtRestAsync(task));
                Track(look);
            }
            await look;
        }
        if (task.Relay is { } relay) await relay.DisposeAsync();
        if (report) ReportReady?.Invoke();
    }

    /// <summary>False when Skyreach is closing. The next start then goes on from what was saved before.</summary>
    private bool Save()
    {
        lock (_gate)
        {
            if (_closing) return false;
            if (!SaveHistory()) return false;
            var written = SavedFile.Write(_path, _tasks.Where(t => !t.Reported && t.Here == null && (t.LimitChange != null || t.Ended != null || t.Development != null || t.Chat.Length > 0 || !IsCodex(t.App) || t.After != null || t.ResumeAt != null || t.IsDraft || t.Ticket != null || t.WaitingForResume || t.Checkout != null || t.Rechecking || t.Integrates.Length > 0)).Select(t =>
                new Saved(t.Id, t.Chat, t.ClientId, t.Created, t.RanHere, t.App, t.Followed, t.Summary, t.Title == ClaudeSessions.Preview(t.Message) ? "" : t.Title, t.Folder, t.After, t.Ended == null && t.After == null && t.ResumeAt == null && !t.IsDraft && (t.Followed || t.Delivery is Delivery.Active or Delivery.NewTurn) ? null : Optional(t.Message),
                    t.Added.Count == 0 ? null : t.Added.Select(a => new SavedAddition(a.Summary, a.State, t.ResumeAt != null || t.LimitChange != null ? Optional(a.Text) : null)).ToList(), t.Run, t.ResumesAction?.Id ?? (t.LimitChange != null ? t.Earlier : Arrived(t))?.Id, t.Scheduled,
                    t.ResumeAt, t.ResumeCount, t.ImmediateLimitRetries, t.ResumeDelivered, t.IsPostResetRetry, t.ResumeAt != null ? t.Problem : null, t.ResumeAt != null ? t.Written : null, t.ResumeAt != null ? t.Tokens : null, t.Recoveries,
                    t.IsDraft, Optional(t.DraftNotes), t.OldChat, t.MovedFrom, Optional(t.Message.Length > 0 ? HashOf(t.Message) : t.Hash), Optional(t.Selection), t.Overrides.IsDefault ? null : t.Overrides, t.Actual, t.Pc,
                    t.Read, Optional(t.Shares), t.Place, t.Ticket != null || (t.Checkout != null || t.Rechecking || t.WaitingForResume) && t.Ended == null || t is { Development.Sending: false, Ended: null, IsDraft: false, After: null, ResumeAt: null },
                    Optional(t.Integrates), Optional(t.Awaited), Optional(t.ModelNote), t.HoldMerge, t.Development, OutcomeOf(t), Optional(t.Repairs),
                    t.Began, t.Waited > TimeSpan.Zero ? t.Waited : null, t.WaitsSince, OwnTime(t), t.InQueue, t.Hidden, t.Decisions.Count == 0 ? null : DecisionsOf(t), t.Development == null ? Optional(t.QueueKey) : null, t.InvestigationId, t.OptimizationKey, t.IsDraft ? t.Recommended : null, t.PickedAgent, t.NewSession, t.Conversation, t.Left, t.Sync, t.Handed?.Id, t.ResumeAt == null ? null : t.Offer, t.Checkout, t.LimitChange, t.LimitLocked)).ToList());
            if (written) WakeDevelopment();
            return written;
        }
    }

    // What never arrived is not saved.
    private static AgentTask? Arrived(AgentTask task) => Before(task).FirstOrDefault(t => t.Delivery != Delivery.NotSent);

    // Under _gate. Startup repairs only rewrite history, leaving queued work untouched.
    private bool SaveHistory()
    {
        var kept = _tasks.Where(IsKept).ToLookup(t => IsDone(Newest(t.Id)!));
        var settled = _tasks.Where(t => t.SettledAt != null).OrderByDescending(t => t.SettledAt).Take(KeptSettled).ToHashSet();
        bool Stands(AgentTask task) => Carries(task) || Front(task.Id) is { } front && Carries(front);
        var recent = kept[true].Where(t => t is { Ended: "completed", IsOpen: false, Dismissed: false, Hidden: false, SettledAt: null, Unfinished: false }
            && !HasArchive(t) && !IsShownElsewhere(t))
            .OrderByDescending(t => t.EndedAt).Take(KeptDone).ToHashSet();
        recent.UnionWith(kept[true].Where(HasProposal));
        var interrupted = kept[false].OrderByDescending(t => t.EndedAt).Where((t, i) => i < KeptInterrupted || HasArchive(t) || NeededByQueue(t) || Stands(t))
            .Concat(kept[true].OrderByDescending(t => t.EndedAt)
                .Where((t, i) => recent.Contains(t) || i < KeptDone || NeededByQueue(t) || Stands(t) || settled.Contains(t) || settled.Contains(Newest(t.Id)!) || HasArchive(t) || HasRetired(t.Work) || HasContinuation(t) || StaysOpen(t) || ActionOf(t) != null || StaysOpen(Newest(t.Id)!))).ToList();
        // They hardly ever change, and their texts can be long.
        if (string.Join(' ', interrupted.Select(t => $"{t.Id}:{t.Delivery}:{IsDone(Newest(t.Id)!)}:{StaysOpen(t)}:{t.ResolvedBy}:{t.SupersededBy}:{t.Done}:{t.ResumesAction?.Id}:{Arrived(t)?.Id}:{t.Work?.Revision}:{t.Dismissed}:{t.Hidden}:{t.Unread}:{t.Development?.Released}:{t.Repairs}:{t.Handed?.Id}")) is var ids && ids != _savedInterrupted)
        {
            if (!SavedFile.Write(_interruptedPath, interrupted.Select(t => new Interrupted(t.Id, t.App, t.Chat, t.Created, t.EndedAt!.Value, t.Ended!, t.Problem ?? "", t.Summary, t.Title, t.Folder,
                HasTexts(t) ? t.Message : "", HasTexts(t) ? Written(t.Written ?? "", t.Result) : "", Arrived(t)?.Id, t.Tokens, t.Scheduled, t.Delivery, Optional(t.ClientId), t.OldChat, t.MovedFrom, t.Overrides.IsDefault ? null : t.Overrides, t.Actual, t.Pc, t.Read, t.Place, StaysOpen(t) ? t.Attention : null, StaysOpen(t) && t.Waiting, t.ResolvedBy, t.SupersededBy, t.Done, t.ResumesAction?.Id, t.PublicRun, t.Reminder, t.Evidence, t.SettledAt, t.Work, t.Dismissed, t.Development, t.HoldMerge, Optional(t.Repairs), OwnTime(t), t.InQueue, t.Hidden, t.Decisions.Count == 0 ? null : DecisionsOf(t), t.OptimizationKey, t.InvestigationId, t.FinalUsage, t.Unread, t.Sync, t.Handed?.Id)).ToList())) return false;
            _savedInterrupted = ids;
        }
        return true;
        bool IsKept(AgentTask task)
        {
            return task is { Reported: true, EndedAt: not null } && NeededByQueue(task) || task is { Ended: "failed" or "stopped" or "completed" or Unverified, EndedAt: not null, Reported: true, Followed: false, Here: null } && (task.Chat.Length > 0 || CanRetry(task));
        }
        static bool StaysOpen(AgentTask task) => task is { IsOpen: true, Dismissed: false };
        bool HasTexts(AgentTask task) => recent.Contains(task) || IsAwaited(task) || HasContinuation(task) || HasRetired(task.Work) || HasArchive(task) || task.ResolvedBy != null || task.SupersededBy != null || !IsDone(Newest(task.Id)!) || StaysOpen(task);
        static bool IsDone(AgentTask newest) => newest is { Ended: "completed", Reported: true };
    }

    /// <param name="id">Only this task, with everything. Otherwise only what runs, waits or needs a decision, and how many others there are.</param>
    private ToolResult Status(string id, string list = "", string search = "", int skip = 0)
    {
        lock (_gate)
        {
            if (id.Length > 0 && _tasks.All(t => t.Id != id)) return new("Unknown task. Call task_status without id for the current ones, or with search for older ones.", true);
            if (id.Length == 0 && (list.Length > 0 || search.Length > 0)) return History(list, search, skip);
            return Answer(new
            {
                tasks = _tasks.Where(t => id.Length > 0 ? t.Id == id : t.Ended == null).Select(t => new
                {
                    id = t.Id, queue = QueueInfo(t), access_requested = t.AccessRequest != null ? true : (bool?)null, app = t.PendingApp ?? t.App, chat = t.Title, chat_id = t.PendingApp == null ? Optional(t.Chat) : null, earlier_chat_id = t.OldChat, project = t.Folder, state = t.State, delivery = t.Followed ? null : Name(t.Delivery),
                    read_only = t.Read ? true : (bool?)null, worktree = t.Place is { IsOwn: true } place ? new { folder = place.Top, branch = place.Branch } : null, copy = CopyInfo(t), integrates = Optional(t.Integrates),
                    selection_reason = Optional(ShownSelection(t)), last_progress = t.Ended is null or "completed" ? null : Optional(Tail(t.Written ?? "")), is_draft = t.IsDraft ? true : (bool?)null, investigation_id = t.InvestigationId, dispatch_at = t.DispatchAt is { } sendAt ? Time(new DateTimeOffset(sendAt, TimeSpan.Zero)) : null, notes = Optional(t.DraftNotes),
                    can_steer = t.CanSteer, can_stop = t.CanStop, limits = Limits(t), sent_by_skyreach = !t.Followed, schedule = t.Scheduled?.Schedule, continues = t.ResumesAction?.Id ?? t.Earlier?.Id, repairs = Optional(CheckoutTarget(t.Repairs)?.Id ?? t.Repairs), taken_over_by = Front(t.Id)?.Id, since = Ago(t.Created), summary = Optional(t.Summary), task = Short(t.Message),
                    resume_at = t.ResumeAt is { } at ? Time(new DateTimeOffset(at, TimeSpan.Zero)) : null, auto_resumes = t.ResumeCount > 0 ? t.ResumeCount : (int?)null, can_switch_to = OffersOf(t) is { Length: > 0 } offers ? offers : null,
                    added = t.Added.ToList() is { Count: > 0 } added ? added.Select(a => new { message = Short(FirstText(a.Text, a.Summary)), delivery = Name(a.State) }) : null,
                    step = Optional(StepOf(t)?.Text ?? ""), no_progress_minutes = StepOf(t)?.Stalled(DateTime.UtcNow) is { } quiet ? (int)quiet.TotalMinutes : (int?)null,
                    note = t.Note.Length > 0 ? t.Note : null, problem = t.Checkout?.Reason ?? t.Problem, blocks = BlockedTasks(t), work = WorkOf(t) is { } pending ? new
                    {
                        owner = pending.Owner, revision = pending.Revision.ToString(), handling = pending.Handling,
                        criteria = pending.Criteria.Select(c => new { number = c.Number, owner = c.Owner, check = c.Text, target = c.Target })
                    } : null, audit = id.Length > 0 ? t.Work?.History : null, dismissed = t.Dismissed ? true : (bool?)null,
                    attention = t.IsOpen && !t.Dismissed ? t.Attention : null, waits_for_outside = t.IsOpen && !t.Dismissed && t.Waiting ? true : (bool?)null, archived = ArchivedChecks(t.Work) is { Length: > 0 } old ? old.Select(c => c.Text) : null, result = t.Ended != null ? Optional(Latest(FirstText(t.Result, t.Written ?? ""))) : null, texts = t is { Past: true, Message: "", Result: "", Chat.Length: > 0 } && string.IsNullOrEmpty(t.Written) ? "Its request and result are only in its chat now. Use read_chat with chat_id." : null, merge = id.Length > 0 && MergeOf(t) is { State: not (MergeState.Working or MergeState.Nothing) } into ? new { state = into.State.ToString().ToLowerInvariant(), into = into.Target, reason = Optional(MergeText(into)) } : null, settled = id.Length > 0 && (t.ResolvedBy ?? t.SupersededBy) is { } by ? new { reminder = t.Reminder, by, evidence = t.Evidence } : null, model = Optional(t.Run?.Label ?? ""), requested = t.Overrides.IsDefault ? null : t.Overrides, actual = t.Actual, model_note = Optional(t.ModelNote)
                }), need_decision = id.Length == 0 && _tasks.Where(NeedsDecision).OrderByDescending(t => t.EndedAt).Select(Short).ToList() is { Count: > 0 } decide ? decide : null,
                merges = id.Length == 0 ? MergeStatus() : null, rest = id.Length == 0 ? Rest() : null
            });
        }
    }

    private static string Tail(string text) => text.Length > 200 ? "…" + text[^200..] : text;

    private async Task<ToolResult> StopAsync(string id, CancellationToken token)
    {
        AgentTask? task;
        lock (_gate) task = _tasks.FirstOrDefault(t => t.Id == id);
        if (task == null) return new("Unknown task.", true);
        if (task.JoinedTo.Length > 0) return new($"This request is a part of task {task.JoinedTo} now. Nothing was stopped. Edit that task, or stop all of it with its id.", true);
        if (task.Ended != null) return new($"This task already ended: {task.Ended}.");
        if (CancelDraft(task)) return new("Cancelled draft. Nothing was sent.");
        if (CancelFollowUp(task)) return new("Cancelled. Nothing was sent.");
        if (CancelWaitingResume(task)) return new("Cancelled auto-resume. The task will not continue automatically.");
        if (task.Here is { } here)
        {
            here.Stop();
            return new("Skyreach's chat is stopping it.");
        }
        if (task.Followed)
        {
            task.Reported = true;
            task.Stop.Cancel();
            Save();
            return new("Skyreach no longer follows this. The work in that chat goes on.");
        }
        if (task.Relay is { RunsElsewhere: true, OwnsRunningTask: false })
        {
            // An external writer can refuse cancellation, but Skyreach still owns the grant.
            lock (_gate)
                if (task.PcHost is { } host && (host.Desktop != null || host.RequestAccess != null || task.AccessRequest != null)) host.Desktop = null;
            return new($"{AppName(task.App)} runs this task. Only the user can stop it, in that chat in the app.", true);
        }
        lock (_gate) task.Answering = true;
        task.Stop.Cancel();
        var problem = await SettleAsync(task, () => false, token);
        if (task.Ended == null) return new("Skyreach is stopping it. task_status shows when it has ended.");
        if (task.Ended == "completed") return new("This task had just ended by itself. Skyreach brings its result to this chat.");
        if (task.Problem == CodexAppServerBackend.NotStopped)
        {
            lock (_gate) task.Reported = true;
            Save();
            return new(task.Problem + " Skyreach no longer waits for it. Call read_chat with follow to get its result.", true);
        }
        return task.Delivery == Delivery.Unconfirmed || problem != null
            ? new("It was just being handed over, so it is not certain that it stopped. Look into the chat with read_chat before you send anything there.", true)
            : new("Stopped it." + (task.Next == null ? "" : " " + task.Next));
    }

    // Reporting

    /// <summary>The oldest result that Skyreach's chat has not received. Stays until <see cref="Reported"/>.</summary>
    public AgentReport? NextReport()
    {
        lock (_gate)
            foreach (var t in _tasks)
            {
                if (t.Ended != null || t.Stop.IsCancellationRequested) continue;
                if (t.Commands.FirstOrDefault(c => !c.Shown && !c.Request.Answer.IsCompleted) is { } review) return review.Report;
                if (t.AccessRequest is { Told: false, Stop.IsCancellationRequested: false, Answer.Task.IsCompleted: false } access) return access.Report;
                if ((t.Prompt ?? t.StatePrompt) is { } prompt) return prompt;
            }
        AgentTask? task;
        var added = "";
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t is { Ended: not null, Reported: false, Answering: false, Settling: false });
            foreach (var addition in task?.Added ?? [])
                added += addition.State switch
                {
                    Delivery.Active => "\n\nAdded while it ran: ",
                    Delivery.NewTurn => "\n\nSent when it had just ended, so this result does not cover it: ",
                    Delivery.NotSent => null,
                    _ => "\n\nSent while it ran, but nothing confirms that it was read: "
                } is { } label ? label + FirstText(addition.Text, addition.Summary) : "";
        }
        return task == null ? NextQuestion() ?? PublicEventResult() : AgentReport.Create(task.Id, task.State, task.Title, task.Folder, task.Message + added, task.Result, task.Problem, task.Followed, task.Label, task.Next, Optional(task.ModelNote), AppName(task.App),
            task is { Followed: false, Ended: "failed" or "stopped" or Unverified, Delivery: not Delivery.NotSent } or { CanGoOn: true } ? task.Chat : "", About(task.Scheduled), Moved(task), task.Say, task.Chat, DisplayChoice(task), Apart(task), task.IsOpen ? task.Attention : null, task.Waiting,
            ended: task.EndedAt) with { Conversation = task.Conversation, Body = task.Result };
    }

    private const string PromptId = "prompt:";

    private AgentReport NewPrompt(AgentTask task, string say) =>
        AgentReport.Prompt($"{PromptId}{task.Id}:{++task.PromptNumber}", task.Id, AppName(task.App), task.Label, task.Title, task.Chat, task.Folder, task.Message, say);

    private void PromptUser(AgentTask task, string answer)
    {
        var say = answer.Contains("SKYREACH:", StringComparison.OrdinalIgnoreCase) ? TaskOutcome.Prompt(answer) : null;
        lock (_gate)
        {
            if (_closing || task.Stop.IsCancellationRequested || task.Ended != null) return;
            if (say != null && (task.PromptAnswer != answer || !AsksNow(task)))
                task.QuestionId = Guid.NewGuid().ToString("N");
            (task.Asked, task.AskedAfter) = (say, task.Relay?.Step?.Text ?? "");
            CountWait(task);
            if (task.PromptAnswer == answer) return;
            // A later final answer supersedes an undelivered request.
            (task.Prompt, task.PromptAnswer) = say == null ? (null, null) : (NewPrompt(task, say), answer);
        }
        Changed?.Invoke();
        if (say == null) return;
        Log.Info($"Task {task.Id} app={task.App} requested attention while running");
        ReportReady?.Invoke();
    }

    public void Reported(string id)
    {
        List<string> runs = [];
        if (id.StartsWith(PromptId, StringComparison.Ordinal))
        {
            lock (_gate)
                if (_tasks.SelectMany(t => t.Commands).FirstOrDefault(c => c.Report.Id == id) is { } review) review.Shown = true;
                else if (_tasks.FirstOrDefault(t => t.AccessRequest?.Report.Id == id)?.AccessRequest is { } access) access.Told = true;
                else if (_tasks.FirstOrDefault(t => t.StatePrompt?.Id == id) is { } waiting) waiting.StatePrompt = null;
                else if (_tasks.FirstOrDefault(t => t.Prompt?.Id == id) is { } task)
                {
                    task.Prompt = null;
                    if (task.Ended != null && task.PromptAnswer != null)
                    {
                        task.Reported = true;
                        if (task.Scheduled != null) runs.Add(task.Scheduled.Run);
                    }
                }
        }
        else if (id.StartsWith(EventPrefix, StringComparison.Ordinal)) AcknowledgeEvent(id);
        else if (id.StartsWith(QuestionId, StringComparison.Ordinal)) runs.AddRange(id[QuestionId.Length..].Split(','));
        else
        {
            lock (_gate)
                foreach (var task in _tasks.Where(t => t.Id == id))
                {
                    task.Reported = true;
                    if (task.Scheduled is { } scheduled) runs.Add(scheduled.Run);
                }
        }
        Save();
        if (runs.Count > 0) Schedules.Told(runs);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        List<IAgentRelay> relays;
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            Desktop = null;
            relays = _tasks.Where(t => t.Ended == null).Select(t => t.Relay).OfType<IAgentRelay>().ToList();
        }
        _shutdown.Cancel();
        // A catalog probe owns an ACP process in the managed project until it has closed its temporary session.
        if (_models.TryGetValue(Dsh.DshBackend.Id, out var dsh))
        {
            await dsh.Reading.WaitAsync();
            dsh.Reading.Release();
        }
        await _cleanup;
        await StopMergesAsync();
        Task lookups;
        lock (_gate) lookups = _lookups;
        await lookups;
        await Task.WhenAll(relays.Select(r => r.DisposeAsync().AsTask()));
        foreach (var pool in _codex.Values)
        {
            if (pool.Idle != null) await pool.Idle.DisposeAsync();
            await pool.Using.WaitAsync();
            await DropServerAsync(pool);
            pool.Using.Release();
        }
    }
}
