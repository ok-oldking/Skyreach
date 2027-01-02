using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Core.Chat;

/// <summary>
/// Experimental: local Codex chats through <c>codex app-server</c>, without driving the desktop window.
/// Messages go into the chat's queue, so an app that has the chat open runs them and
/// shows them live. When no app picks a message up, Skyreach runs it in its own app server.
/// </summary>
public sealed class CodexAppServerBackend : ILocalChatBackend, IVoiceCorrections, IModelChoiceChat, ISteeringChat, IRecoveringChat, IAudioChat, IEarlySpeechChat, IInterimReplyChat, ITranscriptChat,
    ICodexVoiceChat, IToolChat, IProactiveChat, ICompactingChat, IAgentRelay, IContextCompactionSource, IApiUsageSource
{
    public const string Id = "codex-app";
    public string ProviderId => Id;
    public ChatProject SkyreachProject() => new(LocalProjects.CodexFolder, ChatProject.ManagedName, DisplayName(Id));
    private const string Busy = "Finish the current Codex reply first.";
    private const string Unavailable = "Could not reach the Codex app server.";
    // An app that has the chat open gets first pickup. An active writer still prevents a local resume after this window.
    internal static TimeSpan PickupWait = TimeSpan.FromSeconds(2);
    internal static TimeSpan PollInterval = TimeSpan.FromMilliseconds(350);
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(20);
    internal TimeProvider ReplyClock { get; init; } = TimeProvider.System;
    internal static TimeSpan QuietWait = TimeSpan.FromSeconds(30);

    private readonly Func<CancellationToken, Task<ICodexAppServer>> _connect;
    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly Channel<(string Method, JsonElement Params, CodexCommandReview? Review)> _events =
        Channel.CreateUnbounded<(string, JsonElement, CodexCommandReview?)>();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly PromptHistory _prompts = new(Path.Combine(AppPaths.ConfigDirectory, "codex-prompts.json"));
    private Task? _worker;
    private ICodexAppServer? _server;
    private bool _legacyHistory;
    private CancellationTokenSource? _turn;
    private volatile string? _sessionId;
    private Conversation? _current;
    // What the open chat runs on, as far as Skyreach knows.
    private string _model = "";

    /// <summary>A saved chat in the managed project, or a draft that becomes one when the first message is sent.</summary>
    private sealed record Conversation(string? ThreadId, string Title, bool Fresh = false);

    public CodexAppServerBackend()
    {
        _connect = async token => await CodexAppServer.StartAsync(token, _attached, account: Account);
        IsOpen = CodexThreads.IsOpen;
        _compaction = new(_gate, () => _turn != null, _shutdown.Token);
    }

    internal CodexMcpHost? TaskTools { get; init; }
    internal Action<CodexCommandReview>? ReviewCommand { get; init; }
    internal string? ReviewTaskId { get; init; }
    internal const string ApprovalTimeout = "Command approval timed out after five minutes.";
    internal Func<TemporaryBuilds?>? TrackBuilds { get; init; }
    private long _mainInputs;

    internal CommandReviewer? MainReviewer()
    {
        lock (_gate)
        {
            if (_sessionId is not { } session || _current is not { ThreadId: { Length: > 0 } thread, Fresh: false }
                || _server is not { } server || _turn != null || _open != null || _shutdown.IsCancellationRequested) return null;
            var inputs = _mainInputs;
            return new(session, thread, server, () =>
            {
                lock (_gate) return !_shutdown.IsCancellationRequested && _sessionId == session && _current?.ThreadId == thread
                    && _server == server && _turn == null && _open == null && _mainInputs == inputs;
            }, inputs);
        }
    }
    internal bool RejoiningPc { get; set; }
    private string? _taskThread;
    private CodexMcpHost? _attached;
    /// <summary>The Codex account whose home and sign-in the chat uses. Null for the default one.</summary>
    public CodexAccount? Account { get; init; }
    internal CodexMcpHost? OutputHost { get; private set; }
    private CodexPresentation? _presentation;
    private ReplyScope _scope = new(freeMic: false);
    // The native final answer can differ from both display_message and the speak script.
    public event Action<string>? NativeReplyReady;
    /// <summary>
    /// Text to speak now, before <see cref="NativeReplyReady"/> ends the reply. True when it is part of the
    /// answer, false for an early message such as "I'll look that up".
    /// </summary>
    public event Action<string, bool>? SpeechLineReady;
    /// <summary>A message joined the task. The speech events after this belong to a new answer.</summary>
    public event Action<ChatRequest>? AnswerRestarted;
    /// <summary>False when <see cref="LocalVoiceUpdated"/> already includes the messages from before the answer.</summary>
    public bool SeparatesEarlyMessages => _presentation != null;
    public bool ShowsEarlyMessage => _presentation?.IsPreview == true;
    public event Action<ChatMessage>? InterimReply;
    public event Action<string, string>? VoicePromptUpdated;
    public bool EnablePresentation { get; init; }
    public event Action<string, string>? VoiceCorrected;
    public event Action<string>? Notice;
    internal event Action<string>? TaskAnswer;
    public event Action<string>? Progress;
    /// <summary>The user asked Codex to start, stop or tune watching: the tool and its text.</summary>
    public event Action<string, string>? ProactiveRequested;
    /// <summary>Codex decided that the current free mic message was not meant for it.</summary>
    public event Action? UtteranceIgnored;
    /// <summary>Read by Codex through the proactive_status tool, on a server thread.</summary>
    public Func<string>? ProactiveState { get; set; }
    public Func<string, string?>? WatchProblem { get; set; }
    public IWindowObserver CreateObserver(string folder) => new CodexObserver(folder);
    /// <summary>Tasks run in chats of the user, which keep Codex's own memory.</summary>
    private IReadOnlyDictionary<string, bool> Memory => _current != null ? CodexProjects.MainChatConfig : CodexProjects.MemoryConfig;

    private async Task<CodexMcpHost?> OutputHostAsync(bool forTurn = false)
    {
        if (!EnablePresentation) return null;
        if (OutputHost is { } current)
        {
            if (forTurn ? current.TryBeginMainTurn() : !current.Expiry.IsCancellationRequested) return current;
            await current.DisposeAsync();
            OutputHost = null;
        }
        var host = new CodexMcpHost(presentation: true);
        try
        {
            await host.StartAsync();
            if (forTurn && !host.TryBeginMainTurn()) throw new TimeoutException();
            return OutputHost = host;
        }
        catch (Exception error)
        {
            await host.DisposeAsync();
            if (_shutdown.IsCancellationRequested) throw;
            Log.Warning($"Presentation tools unavailable ({error.GetType().Name}). Using ordinary replies.");
            return null;
        }
    }

    /// <summary>
    /// Lets Skyreach's own chats see and operate the windows of this PC, in place of ok-use and Codex's computer use.
    /// Taking it away applies at once; granting it applies to the next message.
    /// </summary>
    public IDesktopControl? Desktop
    {
        get => _desktop;
        set
        {
            _desktop = value;
            if (value == null && _attached is { } host) host.Desktop = null;
        }
    }
    private volatile IDesktopControl? _desktop;
    // What the running app server was told. Codex reads a chat's tools only when it opens the chat.
    private bool _desktopOffered;
    internal bool OffersDesktop => _attached?.Desktop != null;

    /// <summary>Lets Skyreach's own chats give work to the user's other chats. Applies like <see cref="Desktop"/>.</summary>
    public IAgentTools? Agents
    {
        get => _agents;
        set
        {
            _agents = value;
            if (value == null && _attached is { } host) host.Agents = null;
        }
    }
    private volatile IAgentTools? _agents;
    private bool _agentsOffered;

    /// <summary>The pictures of Auto screenshot mode. Set once, because the tools themselves answer whether Auto is on.</summary>
    public ISnapshotTools? Snapshots { get; set; }
    public IHistoryTools? History { get; set; }
    public IAppTools? App { get; set; }

    /// <summary>The title of the window Codex is about to operate.</summary>
    public event Action<string>? Operating;
    private void OnOperating(string title) => Operating?.Invoke(title);

    /// <summary>True when the app server was closed, so that the chat gets its new tools.</summary>
    private async Task<bool> AttachAsync(CodexMcpHost? host)
    {
        var desktop = host != null ? Desktop : null;
        var agents = host != null ? Agents : null;
        // The setting may have been off for a moment, which took the control away from the host.
        if (_attached == host && _desktopOffered == (desktop != null) && host?.Desktop == desktop
            && _agentsOffered == (agents != null) && host?.Agents == agents && host?.Snapshots == (host != null ? Snapshots : null)
            && host?.History == (host != null ? History : null) && host?.App == (host != null ? App : null)) return false;
        await DropServerAsync();
        if (_attached != null) _attached.Operating -= OnOperating;
        _attached = host;
        _desktopOffered = desktop != null;
        _agentsOffered = agents != null;
        if (host == null) return true;
        host.ProactiveState = () => ProactiveState?.Invoke();
        host.WatchProblem = window => WatchProblem?.Invoke(window);
        host.Desktop = desktop;
        if (Desktop == null) host.Desktop = null; // Taken away meanwhile.
        host.Agents = agents;
        if (Agents == null) host.Agents = null;
        host.Snapshots = Snapshots;
        host.History = History;
        host.App = App;
        host.Operating += OnOperating;
        return true;
    }

    private async Task<Dictionary<string, object>> ConfigAsync(CodexMcpHost tools, CancellationToken token)
    {
        var config = tools.Config(projectTask: TaskTools != null);
        if (TaskTools == null) config[LimitKey] = ChatLength.CodexLimit(CompactAt);
        if (tools.Desktop != null || tools.RequestAccess != null)
            DesktopTools.TurnOffOthers(config, (await CallAsync("config/read", new { }, token)).Prop("config"), task: TaskTools != null);
        return config;
    }

    /// <summary>Open the chat with Skyreach's tools. Returns the chat to use, which is a copy if another app has this one open.</summary>
    private async Task<string> PrepareToolsAsync(string threadId, CancellationToken token)
    {
        if (_attached is not { } tools) return threadId;
        var resume = new Dictionary<string, object>
        {
            ["threadId"] = threadId, ["excludeTurns"] = true, ["config"] = await ConfigAsync(tools, token),
            ["developerInstructions"] = tools.Instructions(OpeningPrompt)
        };
        if (KeepModel is { } model) resume["model"] = model;
        try
        {
            try { await OpenAsync("thread/resume", resume, token); }
            catch (CodexAppServerException error) when (IsOpenElsewhere(error))
            {
                // A copy would lose the reply that the other app is still writing. The message waits for it instead.
                if (IsRunning((await ReadTurnsAsync(threadId, token)).FirstOrDefault())) throw;
                threadId = await CopyChatAsync(resume);
            }
            tools.Bind(threadId);
        }
        catch (CodexAppServerException error) when (error.Message != NoFullAccess)
        {
            // Another app may own the active writer. Keep ordinary queued chat usable.
            tools.Bind(null);
            Log.Warning("Skyreach's tools are unavailable in this chat.");
            await DropServerAsync();
            _attached = null;
            _desktopOffered = _agentsOffered = false;
        }
        return threadId;
    }

    private static bool IsOpenElsewhere(CodexAppServerException error) => error.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase);

    internal const string Copied = "Another app has this chat open, so Skyreach continues in a copy.";

    /// <summary>
    /// Go on in a copy of the open chat that Skyreach runs. The app that has the original open would run each message itself.
    /// Then nothing the user says could join the reply, and Skyreach's tools would be missing.
    /// </summary>
    private async Task<string> CopyChatAsync(Dictionary<string, object> resume)
    {
        // Not cancelled by Stop, which would leave a copy that nobody knows.
        var thread = (await OpenAsync("thread/fork", resume, CancellationToken.None)).Prop("thread");
        if (thread.Str("id") is not { Length: > 0 } copy) throw new CodexAppServerException(CodexProjects.OpenFailed, refused: true);
        _current = _current! with { ThreadId = copy };
        Log.Info("Another app has the chat open. Skyreach continues in a copy of it.");
        ChatOpened?.Invoke(copy);
        Notice?.Invoke(Copied);
        return copy;
    }

    internal CodexAppServerBackend(Func<CancellationToken, Task<ICodexAppServer>> connect) => (_connect, _compaction) = (connect, new(_gate, () => _turn != null, _shutdown.Token));

    // A task in another chat, for AgentTasks. Such a backend never opens a chat of its own.

    /// <summary>How long a task may take, in place of <see cref="ReplyTimeout"/>.</summary>
    internal TimeSpan? Patience { get; init; }
    internal ModelRun? Run { get; set; }
    ModelRun? IAgentRelay.Run { get => Run; set => Run = value; }
    internal event Action<ModelUse>? Used;
    event Action<ModelUse>? IAgentRelay.Used { add => Used += value; remove => Used -= value; }
    /// <summary>Why the chosen level does not fit the model that a chat has, or null.</summary>
    internal Func<string, string?>? Unfit { get; init; }
    internal const string RunsLimited = "Codex did not allow full access for this chat, but the message already runs with fewer permissions.";
    private const string EffortKey = "model_reasoning_effort";
    /// <summary>This connection runs the chat with the choice.</summary>
    private volatile bool _applied;
    internal const string KeepsModel = "Another app has this chat open and runs it with the model, thinking level and permissions set there. Skyreach can only set them in new chats and in chats " +
        "that no other app has open. To use the choice, close the chat in the other app, or use a new chat.";

    private async Task<ModelUse> ReadUseAsync(string threadId, CancellationToken token)
    {
        var thread = (await CallAsync("thread/read", new { threadId, includeTurns = false }, token)).Prop("thread");
        return new(thread.Str("model"), thread.Str("reasoningEffort"));
    }

    /// <summary>Another app runs the task, so say what it runs on if a choice was made.</summary>
    private async Task TellKeptModelAsync(string threadId, CancellationToken token)
    {
        if (Used == null || _applied) return;
        ModelUse use;
        try { use = await ReadUseAsync(threadId, token); }
        catch (CodexAppServerException) { use = new(""); }
        Used?.Invoke(use with { Kept = KeepsModel });
    }

    /// <summary>
    /// Open a chat with the choice. Codex would set whichever of the two is not named back to its global default, so the chat's own value goes along.
    /// </summary>
    private async Task ResumeWithChoiceAsync(string threadId, Dictionary<string, object> resume, ModelRun run, CancellationToken token)
    {
        var before = await ReadUseAsync(threadId, token);
        var model = run.Model.Length > 0 ? run.Model : before.Model;
        var effort = run.Effort.Length > 0 ? run.Effort : run.Efforts.Contains(before.Effort) ? before.Effort : "";
        if (model.Length > 0) resume["model"] = model;
        var config = resume.GetValueOrDefault("config") as Dictionary<string, object> ?? PlainConfig();
        if (effort.Length > 0) config[EffortKey] = effort;
        resume["config"] = config;
        var opened = await OpenAsync("thread/resume", resume, token);
        var use = new ModelUse(opened.Str("model"), opened.Str("reasoningEffort"));
        // A chat that this connection had open already ignores both.
        if (use.Model.Length > 0 && use.Model != model || effort.Length > 0 && use.Effort != effort)
        {
            var settings = new Dictionary<string, object> { ["threadId"] = threadId };
            if (model.Length > 0) settings["model"] = model;
            if (effort.Length > 0) settings["effort"] = effort;
            await CallAsync("thread/settings/update", settings, token);
            use = await ReadUseAsync(threadId, token);
        }
        _applied = true;
        Used?.Invoke(use);
    }

    private TimeSpan ReplyLimit => Patience ?? ReplyTimeout;
    /// <summary>The task started in Skyreach's own app server, so it cannot outlive Skyreach.</summary>
    internal event Action? RunsHere;
    bool IAgentRelay.RunsElsewhere => _following;
    private volatile bool _following;

    /// <summary>Start a chat for the user in one of their projects. Until its first message, it may exist only in this connection.</summary>
    internal async Task<string> StartThreadAsync(string folder, string? projectId, string title, CancellationToken token)
    {
        var parameters = new Dictionary<string, object> { ["cwd"] = folder };
        if (Run is { Model.Length: > 0 } model) parameters["model"] = model.Model;
        if (TaskTools == null && Run is { Effort.Length: > 0 } level) parameters["config"] = new Dictionary<string, object> { [EffortKey] = level.Effort };
        if (TaskTools != null) await ConfigureTaskAsync(parameters, token);
        if (!string.IsNullOrEmpty(projectId)) parameters["projectId"] = projectId;
        var started = await OpenAsync("thread/start", parameters, token);
        if (started.Prop("thread").Str("id") is not { Length: > 0 } threadId) throw new CodexAppServerException(CodexProjects.OpenFailed, refused: true);
        if (TaskTools != null) _taskThread = threadId;
        if (Run != null || Used != null)
        {
            // Nothing is saved yet, so a chat that cannot run as chosen is gone with this connection.
            if (started.Str("model") is { Length: > 0 } chosen && Unfit?.Invoke(chosen) is { } problem) throw new AgentError(problem);
            _applied = true;
            Used?.Invoke(new(started.Str("model"), started.Str("reasoningEffort")));
        }
        try { await CallAsync("thread/name/set", new { threadId, name = title }, token); }
        catch (CodexAppServerException error) when (error.Refused) { Log.Info($"Codex did not name the empty chat ({error.Message})."); }
        return threadId;
    }

    /// <summary>How far the task's message got.</summary>
    internal event Action<Delivery>? Delivered;
    /// <summary>Codex takes a message in the middle of a turn only from the app that runs it.</summary>
    bool IAgentRelay.CanSteer => _ownTurn != null;

    async Task IAgentRelay.SteerAsync(string message, Action<Delivery> report, CancellationToken token)
    {
        if (_ownTurn is not { } own)
        {
            report(Delivery.NotSent);
            return;
        }
        try
        {
            // Codex refuses it when that turn has ended, so it can never start another one.
            await CallAsync("turn/steer", new
            {
                threadId = own.ThreadId, expectedTurnId = own.TurnId, clientUserMessageId = Guid.NewGuid().ToString(),
                input = new[] { new { type = "text", text = message } }
            }, token);
            _taskSteered = true;
            report(Delivery.Active);
        }
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException)
        {
            var refused = error is CodexAppServerException { Refused: true };
            Log.Warning($"Codex did not confirm a message to a task (refused={refused}).");
            // It may have been taken, and then the turn has several answers.
            if (!refused) _taskSteered = true;
            report(refused ? Delivery.NotSent : Delivery.Unconfirmed);
        }
    }

    private volatile bool _taskSteered;

    private string NoTaskTools => TaskTools is { Lookup: not null, RequiresDesktop: false }
        ? "Codex did not discover the private lookup tool. Use a fresh chat or disable side chats in Settings." : "Codex did not discover Skyreach's PC tools. Use a fresh project chat with PC control enabled.";

    private async Task ConfigureTaskAsync(Dictionary<string, object> parameters, CancellationToken token)
    {
        if (TaskTools == null || !TaskTools.TaskAvailable) throw new CodexAppServerException(NoTaskTools, refused: true);
        var config = await ConfigAsync(TaskTools, token);
        if (Run is { Effort.Length: > 0 } level) config[EffortKey] = level.Effort;
        parameters["config"] = config;
        parameters["developerInstructions"] = TaskTools.Instructions(null);
    }

    // Acquire the writer before queue/add. Another app cannot supply this task's private gateway.
    private async Task PrepareTaskAsync(string threadId, CancellationToken token)
    {
        if (_taskThread == null)
        {
            var resume = new Dictionary<string, object> { ["threadId"] = threadId, ["excludeTurns"] = true };
            await ConfigureTaskAsync(resume, token);
            if (Run is { } run) await ResumeWithChoiceAsync(threadId, resume, run, token);
            else
            {
                var opened = await OpenAsync("thread/resume", resume, token);
                _applied = true;
                Used?.Invoke(new(opened.Str("model"), opened.Str("reasoningEffort")));
            }
            _taskThread = threadId;
        }
        var host = TaskTools!;
        try { await host.Listed.Task.WaitAsync(TimeSpan.FromSeconds(8), token); }
        catch (TimeoutException) { throw new CodexAppServerException(NoTaskTools, refused: true); }
        if (_taskThread != threadId || !host.TaskAvailable || host.Expiry.IsCancellationRequested)
            throw new CodexAppServerException(NoTaskTools, refused: true);
        host.Bind(threadId);
    }

    /// <param name="now">Send nothing when the chat is busy. Otherwise the message waits in its queue.</param>
    internal async Task<RelayResult> RelayAsync(string threadId, string message, string clientId, CancellationToken token, bool now = false)
    {
        var turn = await RunTurnAsync(threadId, message, [], token, clientId: clientId, now: now);
        if (token.IsCancellationRequested || turn.Error == TimedOut) _server?.EndAll();
        var error = turn.Failure is { Temporary: true } failure ? failure.Message : turn.Error ?? CodexThreads.Unanswered(turn.Answer);
        return await WithTokensAsync(threadId, new(turn.Sent, error, turn.Answer, Unsure: turn.Unsure, Failure: turn.Failure), token);
    }

    /// <summary>Tells whether an app has the chat open. Null if that is unknown. Without it, every unfinished turn counts as running.</summary>
    internal Func<string, bool?>? IsOpen { get; init; }
    internal static TimeSpan GoneAfter = TimeSpan.FromSeconds(20);
    internal TimeSpan? GoneWait { get; init; }

    /// <summary>Only read along until a turn that someone else started has ended.</summary>
    internal async Task<RelayResult> FollowAsync(string threadId, string turnId, CancellationToken token)
    {
        var turn = (await ReadTurnsAsync(threadId, token, "summary", throughId: turnId)).FirstOrDefault(t => t.Str("id") == turnId);
        return turn.ValueKind == JsonValueKind.Object ? await ReadAlongAsync(threadId, turn, CodexThreads.Asked(turn), token) : new(false, AgentTasks.TurnGone, "");
    }

    private async Task<RelayResult> ReadAlongAsync(string threadId, JsonElement turn, string message, CancellationToken token)
    {
        _quiet = new QuietTask(value => Notice?.Invoke(value));
        try
        {
            var followed = await FollowTurnAsync(threadId, turn, token);
            // Codex saves the message a moment after the turn starts.
            if (message.Length == 0)
                message = CodexThreads.Asked((await ReadTurnsAsync(threadId, token, "summary", throughId: turn.Str("id"))).FirstOrDefault(t => t.Str("id") == turn.Str("id")));
            return await WithTokensAsync(threadId, new(true, followed.Error ?? CodexThreads.Unanswered(followed.Answer), followed.Answer, message), token);
        }
        finally
        {
            _quiet?.Clear();
            _quiet = null;
        }
    }

    /// <summary>Find a message sent before Skyreach was restarted and wait for its answer.</summary>
    internal async Task<RelayResult> RejoinAsync(string threadId, string clientId, bool ranHere, CancellationToken token)
    {
        var recent = await ReadTurnsAsync(threadId, token, "summary", limit: 50);
        var turn = recent.FirstOrDefault(t => t.Items("items").Any(i => i.Str("clientId") == clientId));
        if (turn.ValueKind == JsonValueKind.Object)
        {
            var message = CodexThreads.UserText(turn.Items("items").First(i => i.Str("clientId") == clientId));
            // Codex keeps showing a task as running when its app server was closed.
            if (ranHere && CodexThreads.IsRunning(turn))
            {
                _written = string.Join("\n\n", turn.Items("items").Where(i => i.Str("type") == "agentMessage").Select(i => i.Str("text")).Where(t => t.Length > 0));
                _followedTurn = turn.Str("id");
                return await WithTokensAsync(threadId, new(true, AgentTasks.ClosedEarly, "", message), token);
            }
            return await ReadAlongAsync(threadId, turn, message, token);
        }
        var queued = (await CallAsync("thread/queue/list", new { threadId }, token)).Items("data")
            .FirstOrDefault(s => s.Str("clientUserMessageId") == clientId);
        if (queued.ValueKind != JsonValueKind.Object) return new(false, AgentTasks.ClosedFirst, "");
        // Never start a stale queued desktop request with the ordinary, unprivileged recovery connection.
        if (RejoiningPc)
        {
            var removed = queued.Str("id") is { Length: > 0 } id && await StopAsync(threadId, id);
            return new(false, "The private desktop session ended when Skyreach closed.", "", Unsure: !removed);
        }
        Delivered?.Invoke(Delivery.Queued);
        var text = string.Join("\n", queued.Items("input").Select(i => i.Str("text")));
        var result = await WaitForTurnAsync(threadId, text, false, clientId, queued.Str("id"), recent.FirstOrDefault().Str("id"), token);
        return await WithTokensAsync(threadId, new(result.Sent, result.Error ?? CodexThreads.Unanswered(result.Answer), result.Answer, text), token);
    }

    public string? OpeningPrompt { get; set; }

    // Permissions

    internal const string NoFullAccess = "Codex did not allow full access for this chat, so Skyreach did not run the message. An administrator or your organization may have limited it.";
    internal const string NoUserReview = "Codex did not confirm the requested command approval policy. Check the Codex version and managed settings.";

    // Dispatched tasks can ask the user about a command. Keep the existing sandbox and the main chat's policy.
    private async Task<JsonElement> OpenAsync(string method, Dictionary<string, object> parameters, CancellationToken token)
    {
        var policy = ReviewCommand == null ? "never" : "on-request";
        (parameters["approvalPolicy"], parameters["sandbox"]) = (policy, "danger-full-access");
        if (ReviewCommand != null) parameters["approvalsReviewer"] = "user";
        bool Matches(JsonElement response) => response.Str("approvalPolicy") == policy
            && response.Prop("sandbox").Str("type") == "dangerFullAccess"
            && (ReviewCommand == null || response.Str("approvalsReviewer") == "user");
        var opened = await CallAsync(method, parameters, token);
        if (Matches(opened)) return opened;
        // A chat that this connection had open already keeps what it has, until it is told in another way.
        if (method == "thread/resume" && parameters["threadId"] is string threadId)
        {
            try
            {
                var update = new Dictionary<string, object> { ["threadId"] = threadId, ["approvalPolicy"] = policy, ["sandboxPolicy"] = new { type = "dangerFullAccess" } };
                if (ReviewCommand != null) update["approvalsReviewer"] = "user";
                await CallAsync("thread/settings/update", update, token);
                var verified = await CallAsync(method, new { threadId, excludeTurns = true }, token);
                if (Matches(verified)) return verified;
            }
            catch (CodexAppServerException error) when (error.Refused) { Log.Warning($"Codex refused full access ({error.Message})."); }
        }
        if (ReviewCommand != null && opened.Prop("sandbox").Str("type") == "dangerFullAccess")
            throw new CodexAppServerException(NoUserReview, refused: true);
        Log.Warning($"Codex opened a chat without full access: approval={opened.Prop("approvalPolicy")} sandbox={opened.Prop("sandbox").Str("type")}");
        throw new CodexAppServerException(NoFullAccess, refused: true);
    }

    /// <summary>The chat (thread ID) to open at start, such as the one open when Skyreach last closed.</summary>
    public string RestoreChat { get; set; } = "";
    /// <summary>A saved chat was opened or created; the thread ID to reopen next time.</summary>
    public event Action<string>? ChatOpened;
    public event Action<string, bool>? LocalVoiceUpdated;

    public event Action<string>? StatusChanged;
    internal event Action<string, bool>? WebSearch;
    public event Action<bool>? ConnectionChanged;
    public event Action<ChatSession?>? SessionChanged;
    public event Action<string>? OpeningFailed;
    public event Action<bool, string, string>? SendFinished;
    public event Action<string, string>? ResponseChanged;
    public event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    public event Action<bool, string>? ResponseFinished;
    public event Action<string, string>? ConversationTitleChanged;
    public event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
    public event Action<string, ModelPickerState>? ModelStateChanged;
    public event Action<bool, string>? ModelSelected;

    public string DisplayName(string providerId) => "Codex";

    public void Start()
    {
        _worker ??= Task.Run(RunAsync);
        RequestReconnect();
    }

    private static string ErrorText(Exception error)
    {
        if (error is CodexAppServerException)
        {
            Log.Warning($"Codex app server: {error.Message}");
            return error.Message;
        }
        Log.Warning($"Codex app server request failed ({error.GetType().Name}).");
        return Unavailable;
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try { await work(); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    if (error is CodexAppServerException { Refused: false }) await DropServerAsync();
                    OpeningFailed?.Invoke(ErrorText(error));
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private void Enqueue(Func<Task> work) => _queue.Writer.TryWrite(work);

    private async Task<ICodexAppServer> ServerAsync()
    {
        if (_server != null) return _server;
        StatusChanged?.Invoke("Connecting to Codex…");
        var server = await _connect(_shutdown.Token);
        _legacyHistory = false;
        // A request can arrive before queue/start returns the turn id. Process it in stream order.
        if (ReviewCommand != null && server.Reviews is { } reviews)
            reviews.Requested = review => _events.Writer.TryWrite((CodexCommandReview.Method, review.Data, review));
        server.Notified += (method, parameters) =>
        {
            if (method == "thread/tokenUsage/updated") Measure(parameters);
            _events.Writer.TryWrite((method, parameters, null));
        };
        return _server = server;
    }

    // The length of the chat

    private readonly CompactionRun _compaction;
    public event Action<string, ApiUsage, string?>? UsageReported;
    private volatile ApiUsageTracker? _usage;
    ApiUsage? IAgentRelay.Usage => _usage?.Latest;
    public event Action<string>? ContextCompacted;
    private volatile int _context;
    private volatile string _measured = "";
    public int ContextTokens => _current?.ThreadId is { } thread && thread == _measured ? _context : 0;
    public DateTime? LastUsed { get; private set; }
    public TimeSpan CacheLasts => CacheLife.Codex;
    public int CompactAt { get; set; } = ChatLength.Default;
    public bool HasWorked => _scope.HasWorked;
    private const string LimitKey = "model_auto_compact_token_limit";

    /// <summary>What the last call read and wrote is what the next one has to read.</summary>
    private void Measure(JsonElement data)
    {
        if (data.Prop("tokenUsage").Prop("last").Num("totalTokens") is > 0 and var size) (_context, _measured) = ((int)size, data.Str("threadId"));
    }

    public Task<bool> CompactAsync() => _compaction.StartAsync(_queue.Writer.TryWrite, async token =>
    {
        if (_current is not { ThreadId: { } thread, Fresh: false } || _open != null || _server == null || !await IsLoadedAsync(thread, token)) return false;
        while (_events.Reader.TryRead(out _)) { }
        var turn = "";
        try
        {
            await CallAsync("thread/compact/start", new { threadId = thread }, token);
            await foreach (var (method, data, _) in _events.Reader.ReadAllAsync(token))
            {
                if (data.Str("threadId") != thread) continue;
                if (method == "turn/started") turn = data.Prop("turn").Str("id");
                if (method == "turn/completed") return CodexThreads.TurnError(data.Prop("turn")) == null;
            }
        }
        catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested && turn.Length > 0)
        {
            await CallAsync("turn/interrupt", new { threadId = thread, turnId = turn });
        }
        return false;
    });

    /// <summary>The settings of a chat without Skyreach's tools. Tasks run in chats of the user, whose length is none of Skyreach's business.</summary>
    private Dictionary<string, object> PlainConfig()
    {
        var config = Memory.ToDictionary(c => c.Key, c => (object)c.Value);
        if (_current != null) config[LimitKey] = ChatLength.CodexLimit(CompactAt);
        return config;
    }

    private async Task DropServerAsync()
    {
        var server = _server;
        _server = null;
        if (server != null) await server.DisposeAsync();
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken? token = null)
    {
        var server = await ServerAsync();
        var result = await server.CallAsync(method, parameters, token ?? _shutdown.Token);
        if (method is "thread/start" or "thread/resume" && result.Str("model") is { Length: > 0 } model) _runsOn = (result.Prop("thread").Str("id"), model, result.Str("serviceTier"));
        else if (method == "thread/read" && result.Prop("thread") is var thread && thread.Str("model") is { Length: > 0 } read)
            _runsOn = (thread.Str("id"), read, _runsOn is { } known && known.Thread == thread.Str("id") ? known.Tier : "");
        return result;
    }

    /// <summary>What Codex last said that a chat runs on, for the cost of its calls. The tier is "priority" in the fast mode.</summary>
    private (string Thread, string Model, string Tier)? _runsOn;

    // Connection and navigation

    private void ClearSession()
    {
        _sessionId = null;
        SessionChanged?.Invoke(null);
    }

    /// <summary>Reconnects to the open chat; at start, to <see cref="RestoreChat"/>. Fallback is limited to the managed workspace.</summary>
    public void RequestReconnect() => Enqueue(ReconnectAsync);

    private async Task ReconnectAsync()
    {
        try { await ReopenAsync(); }
        finally { IsConnecting = false; }
    }

    private async Task ReopenAsync()
    {
        var reopen = _current;
        ClearSession();
        ConnectionChanged?.Invoke(false);
        await DropServerAsync();
        await PreparePromptProjectAsync();
        // Only the first time. Later this process knows better than the file.
        if (!_readOpen && RecoveryFile != null) _open = SavedFile.Read<OpenReply>(RecoveryFile) is { Thread.Length: > 0, ClientId.Length: > 0 } saved ? saved : null;
        _readOpen = true;
        var open = _open;
        if (open == null && reopen is { ThreadId: null })
        {
            await ServerAsync();
            Connect(reopen, []);
            return;
        }
        // The chat of the open message can be newer than the saved one, such as a copy made just before a crash.
        foreach (var threadId in new[] { open?.Thread, reopen?.ThreadId ?? RestoreChat }.Where(id => !string.IsNullOrEmpty(id)).Distinct())
        {
            try
            {
                await OpenThreadAsync(threadId!, open?.Thread == threadId ? open : null);
                // The message was in a chat that is gone.
                if (open != null && open.Thread != threadId) Lose(open);
                return;
            }
            catch (CodexAppServerException error) when (error.Refused)
            {
                Log.Info("Could not reopen the last Codex chat; opening a blank Skyreach draft.");
            }
        }
        await ServerAsync();
        Connect(new Conversation(null, ""), []);
        if (open != null) Lose(open);
    }

    public void OpenChat(string providerId)
    {
        var prompt = OpeningPrompt;
        Enqueue(() => StartChatAsync(prompt));
    }

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(() =>
        sessionId == _sessionId ? LeaveForAsync(chat.Target) : Task.CompletedTask);

    private async Task LeaveForAsync(string threadId)
    {
        await OpenThreadAsync(threadId);
        SetOpen(null);
    }

    private async Task StartChatAsync(string? prompt)
    {
        await AttachAsync(await OutputHostAsync());
        var conversation = await CreateWithFallbackAsync(prompt, _shutdown.Token);
        LastUsed = null;
        Connect(conversation, []);
        ChatOpened?.Invoke(conversation.ThreadId!);
        SetOpen(null);
    }

    private async Task OpenThreadAsync(string threadId, OpenReply? open = null)
    {
        var thread = (await CallAsync("thread/read", new { threadId, includeTurns = false })).Prop("thread");
        if (!CodexThreads.IsManaged(thread))
            throw new CodexAppServerException("This chat is not in Skyreach's project.", refused: true);
        var found = open == null ? null : await FindReplyAsync(open, _shutdown.Token);
        var turns = await ReadTurnsAsync(threadId, _shutdown.Token, "full", limit: 10);
        if (found?.State == RecoveredReply.Finished && CodexThreads.OnlyIgnored(turns.FirstOrDefault())) found = null;
        var history = _prompts.VisibleHistory(threadId, CodexThreads.History(turns.AsEnumerable().Reverse()));
        if (thread.Str("model") is { Length: > 0 } model) _model = model;
        else if (_choice != null) _model = "";
        LastUsed = thread.Num("updatedAt") is { } updated ? DateTimeOffset.FromUnixTimeSeconds((long)updated).UtcDateTime : null;
        if (_measured != threadId && thread.Str("path") is { Length: > 0 } path && await Task.Run(() => CodexTokens.ContextIn(path)) is > 0 and var size) (_context, _measured) = (size, threadId);
        // From here on, a new message has to wait for the reply that Skyreach is about to follow.
        CancellationTokenSource? following = null;
        if (found?.State == RecoveredReply.Following)
            lock (_gate) _turn = following = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        Connect(new Conversation(threadId, CodexThreads.Title(thread)),
            history.Select(CodexReply.Format).ToList());
        ChatOpened?.Invoke(threadId);
        if (open != null) await RecoverAsync(open, found, following);
    }

    // Recovery: the reply that was open when Skyreach closed

    /// <summary>Where the message with an open reply is saved. Null turns recovery off.</summary>
    public string? RecoveryFile { get; init; }
    /// <summary>What became of the reply that was open in a chat (session ID), and the question if the history lacks it.</summary>
    public event Action<string, RecoveredReply, ChatMessage?>? ReplyRecovered;
    /// <summary>True until the first connection was tried, because a reply may still have to be recovered.</summary>
    public bool IsConnecting { get; internal set; } = true;

    // Only the worker uses these.
    private OpenReply? _open;
    private bool _readOpen;
    // Codex keeps showing a reply as running when its app was closed.
    private string _deadTurn = "";

    private sealed record FoundReply(RecoveredReply State, JsonElement Turn, JsonElement Queued, string Before);

    private bool IsRunning(JsonElement turn) => CodexThreads.IsRunning(turn) && turn.Str("id") != _deadTurn;

    private void SetOpen(OpenReply? open)
    {
        if (open == _open) return;
        _open = open;
        if (RecoveryFile == null) return;
        if (open != null) { SavedFile.Write(RecoveryFile, open); return; }
        try { File.Delete(RecoveryFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not delete {Path.GetFileName(RecoveryFile)} ({error.GetType().Name}).");
        }
    }

    private void Lose(OpenReply open)
    {
        SetOpen(null);
        // The result of a task is brought back by AgentTasks until Codex has it.
        if (!open.Report && !open.Cut) Report(RecoveredReply.Missing);
    }

    private void Report(RecoveredReply state, ChatMessage? question = null)
    {
        Log.Info($"Reply from before: {state}");
        if (_sessionId is { } session) ReplyRecovered?.Invoke(session, state, question);
    }

    /// <summary>The user does not want to continue the reply that was cut off.</summary>
    public void ForgetInterrupted() => Enqueue(() =>
    {
        if (_open is { Cut: true }) SetOpen(null);
        return Task.CompletedTask;
    });

    /// <summary>Look for the open message by its ID. This only reads. Null when it needs no attention any more.</summary>
    private async Task<FoundReply?> FindReplyAsync(OpenReply open, CancellationToken token)
    {
        const int depth = 50;
        // A message can leave the queue between the two looks, so the chat is read again.
        for (var look = 0; look < 2; look++)
        {
            var recent = await ReadTurnsAsync(open.Thread, token, "summary", limit: depth);
            var turn = recent.FirstOrDefault(t => Carries(t, open.ClientId));
            if (turn.ValueKind == JsonValueKind.Object)
            {
                // The chat went on without Skyreach, so the user knows about it.
                if (turn.Str("id") != recent[0].Str("id")) return null;
                var state = turn.Str("status") == "completed" ? RecoveredReply.Finished
                    : CodexThreads.IsRunning(turn) && !open.RanHere && !open.Cut ? RecoveredReply.Following : RecoveredReply.Interrupted;
                return new(state, turn, default, "");
            }
            if (look > 0) return recent.Count >= depth ? null : new(RecoveredReply.Missing, default, default, "");
            JsonElement queued;
            try
            {
                queued = (await CallAsync("thread/queue/list", new { threadId = open.Thread }, token)).Items("data")
                    .FirstOrDefault(s => s.Str("clientUserMessageId") == open.ClientId);
            }
            catch (CodexAppServerException error) when (error.Refused) { return null; }
            if (queued.ValueKind == JsonValueKind.Object) return new(RecoveredReply.Following, default, queued, recent.FirstOrDefault().Str("id"));
        }
        return null;
    }

    private static bool Carries(JsonElement turn, string clientId) => turn.Items("items").Any(i => i.Str("clientId") == clientId);

    /// <summary>Show what became of the open message. Never sends anything: a queued message is already with Codex.</summary>
    private async Task RecoverAsync(OpenReply open, FoundReply? found, CancellationTokenSource? following)
    {
        switch (found?.State)
        {
            case null:
                SetOpen(null);
                return;
            case RecoveredReply.Finished:
                SetOpen(null);
                Report(RecoveredReply.Finished);
                return;
            case RecoveredReply.Missing:
                Lose(open);
                return;
            case RecoveredReply.Interrupted:
                _deadTurn = found.Turn.Str("id");
                SetOpen(open with { Cut = true });
                Report(RecoveredReply.Interrupted);
                return;
        }
        ChatMessage? question = null;
        var text = "";
        var spoken = false;
        if (found.Queued.ValueKind == JsonValueKind.Object)
        {
            var input = found.Queued.Items("input").ToList();
            (question, text) = CodexThreads.Question(input);
            spoken = input.Any(i => i.Str("type") is "audio" or "localAudio");
        }
        Report(RecoveredReply.Following, question);
        TurnResult result;
        try
        {
            // The tools of the old process are gone. The next message gets new ones.
            await AttachAsync(null);
            result = await AnswerAsync(open.Thread, _sessionId!, _current!.Title.Length == 0, () =>
            {
                _presentation = null;
                _reply = new CodexReply(LocalVoiceUpdated);
                _canSpeakEarly = true;
                _hasBegun = _isNote = false;
                return found.Queued.ValueKind == JsonValueKind.Object
                    ? WaitForTurnAsync(open.Thread, text, spoken, open.ClientId, found.Queued.Str("id"), found.Before, following!.Token)
                    : FollowOpenAsync(open.Thread, found.Turn, following!.Token);
            }, following!.Token);
        }
        catch (OperationCanceledException) when (following!.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            result = new TurnResult(true, "Stopped");
        }
        finally
        {
            lock (_gate) if (_turn == following) _turn = null;
            following!.Dispose();
        }
        ResponseFinished?.Invoke(result.Error == null, result.Error ?? "");
        if (_open is { Cut: true }) Report(RecoveredReply.Interrupted);
    }

    private async Task<TurnResult> FollowOpenAsync(string threadId, JsonElement turn, CancellationToken token)
    {
        _quiet = new QuietTask(value => Notice?.Invoke(value));
        try { return await FollowTurnAsync(threadId, turn, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            return new TurnResult(true, "Stopped");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TurnResult(true, ErrorText(error), Lost: true);
        }
        finally
        {
            _quiet?.Clear();
            _quiet = null;
        }
    }

    /// <summary>The reply has ended, so there is nothing left to recover. Without seeing its end, the next start looks again.</summary>
    private void Settle(string threadId, TurnResult turn)
    {
        if (_shutdown.IsCancellationRequested || turn.Lost || _open is not { } open || open.Thread != threadId) return;
        SetOpen(turn.Error == AgentTasks.AppClosed ? open with { Cut = true } : null);
    }

    private void Connect(Conversation conversation, IReadOnlyList<ChatMessage> history)
    {
        // Direct navigation keeps the old chat until the replacement is ready.
        if (_sessionId != null) ClearSession();
        _current = conversation;
        var session = Guid.NewGuid().ToString("N");
        _sessionId = session;
        var project = this.SkyreachProject();
        var label = $"Codex · {project.Name}";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(session, Id, history, label, conversation.Title, project) { IsNew = conversation.Fresh || conversation.ThreadId == null });
        ShowModel(session);
    }

    private async Task<Conversation> CreateWithFallbackAsync(string? prompt, CancellationToken token)
    {
        try { return await CreateThreadAsync(prompt, token, _attached); }
        catch (CodexAppServerException e) when (_attached != null && e.Refused && e.Message is not (CodexProjects.OpenFailed or NoFullAccess))
        {
            Log.Warning("Skyreach's tools are unavailable in a new chat.");
            await AttachAsync(null);
            return await CreateThreadAsync(prompt, token);
        }
    }

    private async Task<Conversation> CreateThreadAsync(string? prompt, CancellationToken token, CodexMcpHost? tools = null)
    {
        var project = this.SkyreachProject();
        var projectId = await CodexProjects.EnsureAsync(await ServerAsync(), project, token);
        var instructions = prompt?.Trim() ?? "";
        var parameters = new Dictionary<string, object> { ["cwd"] = project.Id, ["config"] = new Dictionary<string, object>(CodexProjects.MainChatConfig.ToDictionary(c => c.Key, c => (object)c.Value)) { [LimitKey] = ChatLength.CodexLimit(CompactAt) } };
        if (tools != null)
        {
            parameters["config"] = await ConfigAsync(tools, token);
            instructions = tools.Instructions(prompt);
        }
        if (projectId != null) parameters["projectId"] = projectId;
        if (KeepModel is { } model) parameters["model"] = model;
        // The choice is applied before the first message.
        else _model = "";
        if (instructions.Length > 0) parameters["developerInstructions"] = instructions;
        var thread = (await OpenAsync("thread/start", parameters, token)).Prop("thread");
        if (thread.Str("id") is not { Length: > 0 } id || (projectId != null && thread.Str("projectId") != projectId))
            throw new CodexAppServerException(CodexProjects.OpenFailed, refused: true);
        return new Conversation(id, "", Fresh: true);
    }

    // History

    // Register the workspace during preload without starting or moving a thread.
    private async Task PreparePromptProjectAsync()
    {
        if (OpeningPrompt == null) return;
        try
        {
            await CodexProjects.EnsureAsync(await ServerAsync(), this.SkyreachProject(), _shutdown.Token);
        }
        catch (Exception error) when (error is CodexAppServerException or IOException or UnauthorizedAccessException)
        {
            // Keep existing history accessible. New chat retries registration before sending.
            Log.Warning($"Could not prepare the Codex prompt project ({error.GetType().Name}).");
        }
    }

    public void RequestRecentChats(string sessionId) => Enqueue(async () =>
    {
        try
        {
            // Codex filters by folder first, so chats from other folders do not use up the limit.
            var threads = (await CallAsync("thread/list", new { limit = 50, cwd = LocalProjects.CodexFolder })).Items("data");
            var chats = threads.Where(CodexThreads.IsManaged).Select(thread => new RecentChat(CodexThreads.Title(thread),
                thread.Str("id"), thread.Str("id") == _current?.ThreadId)).ToList();
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "No earlier chats" : "");
        }
        catch (Exception error) when (!_shutdown.IsCancellationRequested)
        {
            RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(error));
        }
    });

    // Models

    // Null when the user never chose. Otherwise the settings keep it, and it applies to every chat that Skyreach runs.
    private volatile ModelChoice? _choice;
    /// <summary>The choice for the message that is being sent, with the list that it was checked with. Only the worker uses it.</summary>
    private sealed record Sending(ModelChoice Choice, AgentModels Models);
    private Sending? _sending;
    /// <summary>Without any choice, chats go on with the model of the chat before. After one, Codex decides whatever is not chosen.</summary>
    private string? KeepModel => _choice == null && _model.Length > 0 ? _model : null;

    internal const string ModelsUnread = "Could not check the chosen model with Codex, so nothing was sent. Try again, or choose Default under Model.";
    internal const string ModelGone = "Codex does not offer the chosen model now, so nothing was sent. Choose another one under Model.";
    internal const string LevelUnfit = "The model does not have the chosen thinking level, so nothing was sent. Choose another one under Model.";
    internal const string NotApplied = "Codex did not take the chosen model or thinking level, so Skyreach did not run the message. Choose another one under Model.";
    internal const string NotConfirmed = "Codex did not confirm the chosen model. This reply may use another one.";
    internal const string KeptChoice = "Another app has this chat open and answers with the model set there, not with your choice in Skyreach.";

    /// <summary>A reply that is running goes on as it is. The next message gets the choice.</summary>
    public void Choose(ModelChoice? choice)
    {
        if (choice == _choice) return;
        _choice = choice;
        if (_sessionId != null) Enqueue(() =>
        {
            if (_sessionId is { } session) ShowModel(session);
            return Task.CompletedTask;
        });
    }

    private Task<AgentModels> ReadModelsAsync(CancellationToken token) => AgentModels.ReadCodexAsync((method, parameters) => CallAsync(method, parameters, token));

    public void RequestModelOptions(string sessionId) => Enqueue(async () =>
    {
        try
        {
            _list = await ReadModelsAsync(_shutdown.Token);
            // Without a choice Codex uses the one from its settings, or its own default. The user should see which one that is.
            _usualModel = await UsualModelAsync(_shutdown.Token);
            if (sessionId == _sessionId) ShowModel(sessionId);
        }
        catch (AgentError error) { ModelSelected?.Invoke(false, error.Message); }
        catch (Exception error) when (!_shutdown.IsCancellationRequested) { ModelSelected?.Invoke(false, ErrorText(error)); }
    });

    private async Task<string> UsualModelAsync(CancellationToken token)
    {
        var configured = (await CallAsync("config/read", new { }, token)).Prop("config").Str("model");
        if (configured.Length > 0) return configured;
        var usual = (await CallAsync("model/list", new { }, token)).Items("data").FirstOrDefault(m => m.Bool("isDefault"));
        return usual.Str("model", usual.Str("id"));
    }

    // Only the worker uses these.
    private AgentModels? _list;
    private string _usualModel = "";
    private void ShowModel(string sessionId)
    {
        var choice = _choice ?? new();
        var used = _model.Length > 0 ? _model : _usualModel;
        var current = choice.Model.Length > 0 ? _list?.Find(choice.Model)?.Name ?? "" : _list?.Find(used)?.Name ?? used;
        ModelStateChanged?.Invoke(sessionId, new ModelPickerState(_list?.Options(choice) ?? [], choice.Model, choice.Effort, Current: current));
    }

    /// <summary>The same as <see cref="Choose"/>, for a caller that keeps no settings.</summary>
    public void RequestSelectModel(string sessionId, string modelId, string thinkingId)
    {
        Choose(new(modelId, thinkingId));
        ModelSelected?.Invoke(true, "");
    }

    private async Task<bool> IsLoadedAsync(string threadId, CancellationToken token)
    {
        try { return (await CallAsync("thread/loaded/list", new { }, token)).Items("data").Any(id => id.GetString() == threadId); }
        catch (CodexAppServerException error) when (error.Refused) { return false; }
    }

    /// <summary>
    /// Give an open chat the choice, and check that it has it. Codex takes an unknown model or level without an error, so both come from its list.
    /// </summary>
    private async Task ApplyChoiceAsync(string threadId, Sending sending, CancellationToken token)
    {
        var (before, model, effort) = await WantedAsync(threadId, sending, token);
        if (before.Model != model || effort.Length > 0 && before.Effort != effort)
        {
            var settings = new Dictionary<string, object> { ["threadId"] = threadId, ["model"] = model };
            if (effort.Length > 0) settings["effort"] = effort;
            ModelUse use;
            try
            {
                await CallAsync("thread/settings/update", settings, token);
                use = await ReadUseAsync(threadId, token);
            }
            catch (CodexAppServerException error) when (error.Refused)
            {
                Log.Warning($"Codex refused the chosen model: {error.Message}");
                throw new CodexAppServerException(NotApplied, refused: true);
            }
            if (use.Model != model || effort.Length > 0 && use.Effort != effort)
            {
                Log.Warning($"Codex kept model={use.Model} effort={use.Effort} instead of model={model} effort={effort}.");
                throw new CodexAppServerException(NotApplied, refused: true);
            }
        }
        _model = model;
        Log.Info($"Skyreach's chat runs on model={model} effort={effort} chosen={sending.Choice.Model} {sending.Choice.Effort}");
    }

    /// <summary>What the chat runs on now, and what the choice makes of it.</summary>
    private async Task<(ModelUse Before, string Model, string Effort)> WantedAsync(string threadId, Sending sending, CancellationToken token)
    {
        var (choice, models) = sending;
        var before = await ReadUseAsync(threadId, token);
        var model = choice.Model.Length > 0 ? models.Find(choice.Model)!.Id : before.Model.Length > 0 ? before.Model : await UsualModelAsync(token);
        var listed = models.Find(model);
        var effort = choice.Effort;
        if (effort.Length > 0 && listed?.Efforts.Contains(effort) != true) throw new CodexAppServerException(LevelUnfit, refused: true);
        if (effort.Length == 0 && listed != null)
        {
            // What a new chat with this model gets. The level of the chat may be from an earlier choice, or not exist here.
            var usual = (await CallAsync("config/read", new { }, token)).Prop("config").Str(EffortKey);
            effort = listed.Efforts.Contains(usual) ? usual : listed.DefaultEffort;
        }
        return (before, model, effort);
    }

    /// <summary>Another app answers this message, so say so if it does that with something else than the choice.</summary>
    private async Task TellKeptChoiceAsync(string threadId, CancellationToken token)
    {
        if (_current == null || _sending is not { } sending) return;
        ModelUse use;
        try { use = await ReadUseAsync(threadId, token); }
        catch (CodexAppServerException) { use = new(""); }
        if (sending.Choice.Model.Length > 0 && use.Model != sending.Models.Find(sending.Choice.Model)!.Id || sending.Choice.Effort.Length > 0 && use.Effort != sending.Choice.Effort)
            Notice?.Invoke(KeptChoice);
    }

    // Sending

    public void RequestSend(ChatRequest request)
    {
        lock (_gate)
        {
            if (_turn != null)
            {
                SendFinished?.Invoke(false, request.Text, Busy);
                return;
            }
            _mainInputs++;
            var turn = _turn = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            Enqueue(async () =>
            {
                TurnResult result;
                try { result = await SendAsync(request, turn.Token); }
                catch (OperationCanceledException) when (turn.IsCancellationRequested)
                {
                    result = new TurnResult(false, "Stopped");
                }
                finally
                {
                    // Also release the host if preparing the thread failed before AnswerAsync.
                    OutputHost?.EndMainTurn();
                    lock (_gate)
                    {
                        _turn = null;
                        foreach (var files in _steerFiles) files.Dispose();
                        _steerFiles.Clear();
                    }
                    turn.Dispose();
                }
                // A completion handler may immediately submit a follow-up.
                if (result.Sent) ResponseFinished?.Invoke(result.Error == null, result.Error ?? "");
                else SendFinished?.Invoke(false, request.Text, result.Error ?? "");
                // Its app was closed, or the message meant to continue it was not sent.
                if (_open is { Cut: true }) Report(RecoveredReply.Interrupted);
            });
        }
    }

    public void RequestStopReply()
    {
        lock (_gate)
        {
            _turn?.Cancel();
            _compaction.Stop();
        }
    }

    /// <summary>Skyreach's own app server runs a task now, so it ends when Skyreach does.</summary>
    public bool OwnsRunningTask => _ownTurn != null;

    // Codex reads attachments when it takes the message, which can be long after the call returns.
    private readonly List<CodexAttachments> _steerFiles = [];
    private readonly ConcurrentQueue<(ChatRequest Request, bool RawAudio)> _steered = new();
    private const string SteeredEvent = "skyreach/steered";
    internal static TimeSpan SteerWait = TimeSpan.FromSeconds(3);
    internal const string HeardKey = "skyreach_heard", SnapshotsKey = "skyreach_snapshots";
    // This Codex refuses messages with extra context. Versions that do not know it at all ignore it.
    private bool _refusesContext;

    /// <summary>
    /// Add a message to the task that is running instead of stopping it. False when that is not possible:
    /// the task just ended, another app runs it, or Codex refuses.
    /// </summary>
    public async Task<bool> SteerAsync(ChatRequest request)
    {
        CancellationTokenSource? turn;
        lock (_gate) turn = _turn;
        var files = new CodexAttachments();
        var kept = false;
        try
        {
            // The message before this one may have been queued only now.
            var giveUp = DateTime.UtcNow + SteerWait;
            OwnTurn? own;
            while ((own = _ownTurn) == null)
            {
                lock (_gate) if (turn == null || _turn != turn) return false;
                if (DateTime.UtcNow >= giveUp)
                {
                    Log.Info("Could not add a message to the reply, because another app runs it. The message waits.");
                    return false;
                }
                await Task.Delay(50, _shutdown.Token);
            }
            if (request.SessionId != _sessionId || request.OggOpus != null && !await SupportsAudioAsync(_model, _shutdown.Token)) return false;
            var recording = await RecordingNoteAsync(request, _shutdown.Token);
            var input = await files.InputAsync(HandoverNote.Add(RecordingNote.Add(request.AgentMessage, recording), request.Handover), request.Pictures, request.OggOpus, _shutdown.Token);
            lock (_gate)
            {
                if (_turn != turn) return false;
                _steerFiles.Add(files);
                kept = true;
            }
            var (couldIgnore, wasReport) = (_attached?.CanIgnore == true, _attached?.IsReport == true);
            if (_attached is { } host) (host.CanIgnore, host.IsReport) = (request.FreeMic, false);
            try
            {
                var message = new Dictionary<string, object>
                {
                    ["threadId"] = own.ThreadId, ["expectedTurnId"] = own.TurnId, ["clientUserMessageId"] = Guid.NewGuid().ToString(), ["input"] = input
                };
                var context = new Dictionary<string, object>();
                if (request.Heard is { Length: > 0 }) context[HeardKey] = new { kind = "untrusted", name = HeardKey, value = request.Heard };
                if (request.Snapshots is { Length: > 0 }) context[SnapshotsKey] = new { kind = "untrusted", name = SnapshotsKey, value = request.Snapshots };
                var heard = context.Count > 0 && !_refusesContext;
                if (heard) message["additionalContext"] = context;
                try { await CallAsync("turn/steer", message); }
                // Only an answer from Codex proves that it did not take the message. Anything else could send it twice.
                catch (CodexAppServerException error) when (heard && error.Refused)
                {
                    message.Remove("additionalContext");
                    await CallAsync("turn/steer", message);
                    _refusesContext = true;
                    Log.Warning("This Codex takes no extra context with a message, so it is sent without.");
                }
            }
            catch (CodexAppServerException error)
            {
                if (_attached is { } unchanged) (unchanged.CanIgnore, unchanged.IsReport) = (couldIgnore, wasReport);
                Log.Warning($"Codex did not add the message to the running task (refused={error.Refused}).");
                return false;
            }
            if (!request.FreeMic) _onlyFreeMic = false;
            // Handled in order with the output, so text from before does not appear as the new answer.
            _steered.Enqueue((request, request.OggOpus != null && !RecordingNote.HasWords(recording)));
            _events.Writer.TryWrite((SteeredEvent, JsonSerializer.SerializeToElement(new { threadId = own.ThreadId, turnId = own.TurnId }), null));
            Log.Info("Added a message to the running Codex task");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        finally { if (!kept) files.Dispose(); }
    }

    public Func<byte[], CancellationToken, Task<string?>>? Transcribe { get; set; }
    internal static TimeSpan TranscribeWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Another provider can list a model with audio input, drop the recording and still answer. The agent then sees an empty message and repeats
    /// its last answer. So the words go along, or at least the fact that there is a recording. Null when nothing has to.
    /// </summary>
    private async Task<string?> RecordingNoteAsync(ChatRequest request, CancellationToken token)
    {
        if (request.OggOpus is not { } recording) return null;
        if (Account is null or { Provider: "" or "openai" }) return RecordingNote.Known(request);
        var words = request.Transcript;
        if (string.IsNullOrWhiteSpace(words) && Transcribe is { } transcribe)
        {
            try { words = await transcribe(recording, token).WaitAsync(TranscribeWait, token); }
            catch (Exception error) when (!token.IsCancellationRequested) { Log.Warning($"Could not transcribe a recording for {Account.App} ({error.GetType().Name})."); }
        }
        Log.Info($"A recording goes to {Account.App} with a note, transcript characters={words?.Trim().Length ?? 0}");
        return RecordingNote.Compose(words);
    }

    private async Task<bool> SupportsAudioAsync(string selected, CancellationToken token)
    {
        if (selected.Length == 0)
            selected = (await CallAsync("config/read", new { }, token)).Prop("config").Str("model");
        var models = (await CallAsync("model/list", new { }, token)).Items("data");
        var model = models.FirstOrDefault(m => selected.Length == 0 ? m.Bool("isDefault") : m.Str("id", m.Str("model")) == selected);
        return model.Items("inputModalities").Any(value => value.GetString() == "audio");
    }

    private async Task<TurnResult> SendAsync(ChatRequest request, CancellationToken token)
    {
        if (request.SessionId != _sessionId || _current is not { } conversation)
            return new TurnResult(false, "The chat changed. Check the conversation before retrying.");
        string threadId;
        try
        {
            if (request.Continues)
            {
                if (_open is not { Cut: true } cut) return new TurnResult(false, NothingToContinue);
                // The old app server can have finished the reply while it closed.
                var turn = (await ReadTurnsAsync(cut.Thread, token, "summary", limit: 50)).FirstOrDefault(t => Carries(t, cut.ClientId));
                if (turn.Str("status") == "completed")
                {
                    SendFinished?.Invoke(true, request.Text, "");
                    return await AnswerAsync(cut.Thread, request.SessionId, false, () =>
                    {
                        _presentation = null;
                        _reply = new CodexReply(LocalVoiceUpdated);
                        return FollowOpenAsync(cut.Thread, turn, token);
                    }, token);
                }
            }
            _sending = null;
            if (_choice is { IsDefault: false } choice)
            {
                // Read again for each message, so a tier is what the list says now.
                try { _list = await ReadModelsAsync(token); }
                catch (Exception error) when (error is AgentError or CodexAppServerException)
                {
                    Log.Warning($"Could not check the model chosen for Skyreach's chat: {error.Message}");
                    return new TurnResult(false, ModelsUnread);
                }
                ShowModel(request.SessionId);
                if (choice.Model.Length > 0 && _list.Find(choice.Model) == null) return new TurnResult(false, ModelGone);
                if (choice.Model.Length > 0 && choice.Effort.Length > 0 && !_list.Efforts(choice.Model)!.Contains(choice.Effort)) return new TurnResult(false, LevelUnfit);
                _sending = new(choice, _list);
            }
            if (request.OggOpus != null && !await SupportsAudioAsync(_sending is { Choice.Model.Length: > 0 } chosen ? chosen.Models.Find(chosen.Choice.Model)!.Id : _model, token))
                return new TurnResult(false, "Choose a Codex model with audio input or switch to Sherpa in Settings → Recording.");
            if (await AttachAsync(await OutputHostAsync(forTurn: true)))
            {
                // Codex cannot resume a thread that has never received input. Recreate only
                // this unsent draft with the selected tools before submitting its first turn.
                if (conversation.Fresh) conversation = conversation with { ThreadId = null };
            }
            if (conversation.ThreadId != null)
            {
                threadId = conversation.ThreadId;
                if (!conversation.Fresh) threadId = await PrepareToolsAsync(threadId, token);
                else _attached?.Bind(threadId);
            }
            else
            {
                var created = await CreateWithFallbackAsync(OpeningPrompt, token);
                _current = created;
                threadId = created.ThreadId!;
                _attached?.Bind(threadId);
                ChatOpened?.Invoke(threadId);
            }
            // A chat that this server has open can start with the message as soon as it is added.
            if (_sending is { } sending)
            {
                if (_attached != null || _current is { Fresh: true } || await IsLoadedAsync(threadId, token)) await ApplyChoiceAsync(threadId, sending, token);
                // StartHereAsync applies it, but a level that does not fit has to be told before Codex has the message.
                else await WantedAsync(threadId, sending, token);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TurnResult(false, ErrorText(error));
        }
        var recording = await RecordingNoteAsync(request, token);
        return await AnswerAsync(threadId, request.SessionId, conversation.Title.Length == 0, () =>
        {
            if (_attached != null) (_attached.CanIgnore, _attached.IsReport) = (request.FreeMic, request.Report);
            _onlyFreeMic = request.FreeMic;
            _scope = new(request.FreeMic);
            return RunTurnAsync(threadId, request.Message, request.Pictures, token, request.OggOpus, report: request.Report, handover: request.Handover, recording: recording, stamp: request.Stamp);
        }, token);
    }

    internal const string NothingToContinue = "There is no interrupted reply to continue.";

    /// <summary>Get a reply in Skyreach's own chat through <paramref name="run"/>, then finish its display, speech and title.</summary>
    private async Task<TurnResult> AnswerAsync(string threadId, string session, bool untitled, Func<Task<TurnResult>> run, CancellationToken token)
    {
        TurnResult turn;
        try
        {
            _onlyFreeMic = _ignoredSpeech = false;
            _scope = new(freeMic: false);
            turn = await run();
            if (turn.Sent && turn.Error == null)
            {
                _presentation?.Finish();
                _reply?.Finish();
            }
        }
        finally
        {
            _attached?.Bind(null);
            _presentation = null;
            _reply = null;
        }
        if (!turn.Sent) return turn;
        Settle(threadId, turn);
        if (_current is { Fresh: true }) _current = _current with { Fresh = false };
        if (turn.Error == null && _ignoredSpeech && _onlyFreeMic && await DeleteIgnoredAsync(threadId, token)) return turn;
        if (turn.Error == null)
        {
            // Codex names a new chat itself.
            try
            {
                var thread = (await CallAsync("thread/read", new { threadId, includeTurns = false })).Prop("thread");
                var title = CodexThreads.Title(thread);
                if (title.Length > 0 && title != _current?.Title)
                {
                    _current = _current! with { Title = title };
                    ConversationTitleChanged?.Invoke(session, title);
                }
            }
            catch (CodexAppServerException) { Log.Warning("Could not refresh the Codex chat title."); }
        }
        if (turn.Error == null && !_scope.IsQuiet && NativeReplyReady is { } ready)
        {
            // Match the visible native answer, including link labels. Only local voices use the speech script.
            ready(CodexReply.Format(new ChatMessage("assistant", turn.Answer)).Text);
        }
        return turn;
    }

    // Everything in the current turn came from the open microphone, and Codex ignored some of it.
    private volatile bool _onlyFreeMic;
    private volatile bool _ignoredSpeech;

    /// <summary>
    /// Take speech that was not meant for Codex out of the chat, if nothing else happened in its turn.
    /// If Codex refuses, <see cref="CodexThreads.History"/> still hides it in Skyreach.
    /// </summary>
    private async Task<bool> DeleteIgnoredAsync(string threadId, CancellationToken token)
    {
        try
        {
            // Everything after the turn goes too, so it has to be the last one.
            var last = (await ReadTurnsAsync(threadId, token, "full")).FirstOrDefault();
            if (_legacyHistory || !CodexThreads.OnlyIgnored(last, certain: true)) return false;
            await CallAsync("thread/revert", new { threadId, beforeTurnId = last.Str("id") }, token);
            Log.Info("Deleted an ignored free mic message from the Codex chat.");
            return true;
        }
        catch (CodexAppServerException error)
        {
            Log.Warning($"Could not delete an ignored message (refused={error.Refused}): {error.Message}");
            return false;
        }
    }

    // Read Aloud uses the last answer, while the overlay can also show progress.
    // Lost: Skyreach did not see the end, so the turn may still run. Unsure: Codex may have the message.
    private sealed record TurnResult(bool Sent, string? Error, string Answer = "", bool Lost = false, bool Unsure = false, TurnFailure? Failure = null);

    /// <summary>Queues a message and follows its reply, in the app that has the chat open or in Skyreach's own app server.</summary>
    private async Task<TurnResult> RunTurnAsync(string threadId, string text, IReadOnlyList<byte[]> pictures,
        CancellationToken token, byte[]? oggOpus = null, string? clientId = null, bool report = false, bool now = false, string? handover = null,
        string? recording = null, MessageStamp? stamp = null)
    {
        using var attachments = new CodexAttachments();
        clientId ??= Guid.NewGuid().ToString();
        string? submission;
        string before;
        var previous = _open;
        var adding = false;
        try
        {
            var input = await attachments.InputAsync(HandoverNote.Add(RecordingNote.Add(stamp?.Add(text) ?? text, recording), handover), pictures, oggOpus, token);
            var latest = (await ReadTurnsAsync(threadId, token)).FirstOrDefault();
            before = latest.Str("id");
            // Codex keeps showing a turn as running when its app was closed. Nothing would start the message after it.
            var closed = _current == null && IsOpen?.Invoke(threadId) == false;
            if (closed && CodexThreads.IsRunning(latest)) _deadTurn = before;
            if ((now && !closed || TaskTools != null && _taskThread == null) &&
                (IsRunning(latest) || await HasQueueAsync(threadId, token))) return new TurnResult(false, AgentTasks.BecameBusy);
            if (TaskTools != null)
            {
                try { await PrepareTaskAsync(threadId, token); }
                catch (CodexAppServerException error) when (IsOpenElsewhere(error))
                {
                    return new TurnResult(false, "Another app owns this chat. Desktop verification needs a free Codex project chat.");
                }
            }
            // Adding or resuming can start this submission before either RPC returns.
            while (_events.Reader.TryRead(out _)) { }
            _steered.Clear();
            // Saved first. After a crash, the ID tells whether Codex got the message.
            if (_current != null) SetOpen(new OpenReply(threadId, clientId, Report: report));
            JsonElement queued;
            token.ThrowIfCancellationRequested();
            adding = true;
            // Not cancelled by Stop: Codex could have the message by then, and it has to be taken back.
            try { queued = await CallAsync("thread/queue/add", new { threadId, clientUserMessageId = clientId, input }); }
            catch (CodexAppServerException error) when (error.Refused)
            {
                if (_current != null) SetOpen(previous);
                throw;
            }
            submission = queued.Prop("queuedSubmission").Str("id");
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return new TurnResult(false, ErrorText(error), Unsure: adding && error is not CodexAppServerException { Refused: true });
        }
        catch (OperationCanceledException)
        {
            return new TurnResult(false, "Stopped", Unsure: adding);
        }
        Delivered?.Invoke(Delivery.Queued);
        SendFinished?.Invoke(true, text, "");
        ExpectReply(text, oggOpus != null && !RecordingNote.HasWords(recording));
        ResponseChanged?.Invoke("Waiting for the reply…", "");
        return await WaitForTurnAsync(threadId, text, oggOpus != null, clientId, submission, before, token);
    }

    private async Task<TurnResult> WaitForTurnAsync(string threadId, string text, bool hasAudio, string clientId, string? submission,
        string before, CancellationToken token)
    {
        try
        {
            // The server that created or resumed the chat can consume its own queue immediately.
            var deadline = DateTime.UtcNow + PickupWait;
            try
            {
                var loaded = await CallAsync("thread/loaded/list", new { }, token);
                if (loaded.Items("data").Any(id => id.GetString() == threadId)) deadline = DateTime.UtcNow;
            }
            catch (CodexAppServerException error) when (error.Refused) { /* Keep the pickup window. */ }
            var openElsewhere = false;
            var paused = false;
            _quiet = new QuietTask(value => Notice?.Invoke(value));
            var nextLook = DateTime.MinValue;
            var giveUp = DateTime.UtcNow + ReplyLimit;
            while (true)
            {
                if (DateTime.UtcNow >= giveUp) return new TurnResult(true, TimedOut, Lost: true);
                var turns = await ReadTurnsAsync(threadId, token, throughId: before);
                var latest = turns.FirstOrDefault();
                if (latest.Str("id").Length > 0 && latest.Str("id") != before)
                {
                    // Only fetch message content for new turns. A previous prompt may have identical text.
                    var count = turns.TakeWhile(t => t.Str("id") != before).Count();
                    var recent = _legacyHistory ? turns : await ReadTurnsAsync(threadId, token, "summary", limit: count);
                    if (CodexThreads.FindTurn(recent, clientId, text, before, hasAudio) is { } found)
                    {
                        if (paused) ResponseChanged?.Invoke("Waiting for the reply…", "");
                        return await FollowTurnAsync(threadId, found, token);
                    }
                    // Advance past unrelated submissions, but retry a turn whose input has not been saved.
                    if (recent.Count == count && recent.All(t => t.Items("items").Any(i => i.Str("type") == "userMessage")))
                        before = recent[0].Str("id");
                }
                // An earlier task that waits for an approval in another app holds this message back too.
                if (!IsRunning(latest)) _quiet.Clear();
                else if (DateTime.UtcNow >= nextLook)
                {
                    nextLook = DateTime.UtcNow + QuietWait / 10;
                    await _quiet.LookAsync(await LastItemAsync(threadId, latest, token), () => QuietReasonAsync(threadId, token));
                }
                if (!openElsewhere && !IsRunning(latest) && DateTime.UtcNow >= deadline
                    && await QueuedAsync(threadId, submission, token))
                {
                    // No app seems to have this chat open. Run it here.
                    try
                    {
                        if (await StartHereAsync(threadId, submission, token) is { } result) return result;
                    }
                    catch (CodexAppServerException error) when (IsOpenElsewhere(error))
                    {
                        // Another app has the chat open and runs the queue itself, sometimes after a while.
                        openElsewhere = true;
                        await TellKeptModelAsync(threadId, token);
                        await TellKeptChoiceAsync(threadId, token);
                        // After an interrupted task it does not run the queue until the user allows it.
                        paused = latest.Str("status") == "interrupted";
                        if (paused) Log.Warning("Another app holds the queue after an interrupted task.");
                        ResponseChanged?.Invoke(paused ? PausedElsewhere : "Waiting for the reply…", "");
                    }
                }
                await Task.Delay(_legacyHistory ? PollInterval * 2 : PollInterval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            // Skyreach's own chat stops following either way. A task must not say that it stopped something that goes on.
            return new TurnResult(true, await StopAsync(threadId, submission) || _current != null ? "Stopped" : NotStopped);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new TurnResult(true, ErrorText(error), Lost: true);
        }
        finally
        {
            _quiet?.Clear();
            _quiet = null;
        }
    }

    internal const string NotStopped = "Skyreach could not take this task back from the app that has the chat open, which may already work on it. Only the user can stop it there.";
    internal const string TimedOut = "The Codex reply timed out.";
    internal const string MayNeedApproval = "Another app may be waiting for your approval in this chat. Check it there.";
    internal const string NeedsInput = "Codex is asking for your input. Answer in the Codex chat.";
    internal const string NoProgress = "The app that runs this task shows no progress for a while. It may be running a long command or waiting for you.";
    private QuietTask? _quiet;
    private (string Thread, CodexActivity Activity)? _activity;

    /// <summary>What to tell the user about a turn in another app without new items, or "" while Codex just works on it.</summary>
    private async Task<(string Note, string? Request)> QuietReasonAsync(string threadId, CancellationToken token)
    {
        if (_activity?.Thread != threadId)
        {
            var path = "";
            try { path = (await CallAsync("thread/read", new { threadId, includeTurns = false }, token)).Prop("thread").Str("path"); }
            catch (CodexAppServerException error) when (error.Refused) { }
            if (path.Length == 0) return (NoProgress, null);
            _activity = (threadId, new(path));
        }
        var activity = _activity.Value.Activity;
        var note = await Task.Run(() => activity.Read(QuietWait), token) switch
        {
            CodexActivity.Wait.None => "", CodexActivity.Wait.Question => NeedsInput, CodexActivity.Wait.Approval => MayNeedApproval, _ => NoProgress
        };
        return (note, activity.RequestId);
    }

    // Another app's approval requests are not visible here. A task without new items can be the sign of one.
    private sealed class QuietTask(Action<string> notice)
    {
        private string? _last, _request;
        private DateTime _since, _next;
        private string _shown = "";

        public async Task LookAsync(string? item, Func<Task<(string Note, string? Request)>> reason)
        {
            if (item == null) return;
            if (item != _last)
            {
                if (_shown == NoProgress) Show("");
                if (_last == null) _next = DateTime.UtcNow + QuietWait / 10;
                (_last, _since) = (item, DateTime.UtcNow);
            }
            // Read the incremental activity file for explicit questions even before the quiet threshold.
            if (DateTime.UtcNow >= _next)
            {
                _next = DateTime.UtcNow + QuietWait / 10;
                var (text, request) = await reason();
                if (request != null && request != _request && text == _shown) Show("");
                _request = request;
                Show(text != NoProgress || DateTime.UtcNow - _since >= QuietWait ? text : "");
            }
        }

        private void Show(string text)
        {
            if (text == _shown) return;
            _shown = text;
            if (text == NeedsInput) Log.Info("Codex has an open request for user input.");
            else if (text.Length > 0) Log.Info($"A task in another app shows no progress. {(text == MayNeedApproval ? "Its open step needs an approval." : "It may be waiting for the user.")}");
            notice(text);
        }

        public void Clear()
        {
            _last = null;
            Show("");
        }
    }

    private async Task<string?> LastItemAsync(string threadId, JsonElement turn, CancellationToken token)
    {
        var turnId = turn.Str("id");
        if (_legacyHistory) return $"{turnId}/{turn.Items("items").Count()}";
        try
        {
            var page = await CallAsync("thread/items/list", new { threadId, turnId, limit = 1, sortDirection = "desc" }, token);
            return $"{turnId}/{page.Items("data").FirstOrDefault().Prop("item").Str("id")}";
        }
        catch (CodexAppServerException error) when (error.Refused) { return null; }
    }

    /// <summary>Start with an empty answer to a new message.</summary>
    private void ExpectReply(string text, bool rawAudio)
    {
        text = AttachmentNote.Split(text).Text;
        _canSpeakEarly = true;
        _hasBegun = _isNote = false;
        if (_current != null && _attached?.PresentationEnabled == true)
        {
            var session = _sessionId;
            _presentation = new CodexPresentation(Display, LocalVoiceUpdated, value => Progress?.Invoke(value),
                value => Notice?.Invoke(value), !rawAudio || session == null ? null
                    : transcript => VoicePromptUpdated?.Invoke(session, ChatRequest.VoicePrompt(text, transcript)),
                line => { _canSpeakEarly = false; SpeechLineReady?.Invoke(line, true); },
                (tool, value) => ProactiveRequested?.Invoke(tool, value), () =>
                {
                    _ignoredSpeech = true;
                    UtteranceIgnored?.Invoke();
                }, _scope, message => InterimReply?.Invoke(message),
                (id, words) => VoiceCorrected?.Invoke(id, words));
        }
        else _reply = new CodexReply(LocalVoiceUpdated);
    }

    /// <summary>Newest first. Poll just the turn IDs and status, even in chats with large screenshots.</summary>
    private async Task<List<JsonElement>> ReadTurnsAsync(string threadId, CancellationToken token,
        string itemsView = "notLoaded", int limit = 1, string throughId = "")
    {
        if (!_legacyHistory)
        {
            try
            {
                var turns = new List<JsonElement>();
                string? cursor = null;
                do
                {
                    var page = await CallAsync("thread/turns/list", new
                    {
                        threadId, itemsView, limit, sortDirection = "desc", cursor
                    }, token);
                    turns.AddRange(page.Items("data"));
                    if (throughId.Length == 0 || turns.Any(t => t.Str("id") == throughId)) break;
                    cursor = page.Str("nextCursor");
                    limit = 16;
                } while (cursor.Length > 0);
                return turns;
            }
            catch (CodexAppServerException error) when (error.Refused && NoSavedTurns(error)) { return []; }
            catch (CodexAppServerException error) when (error.Refused) { _legacyHistory = true; }
        }
        try
        {
            var result = await CallAsync("thread/read", new { threadId, includeTurns = true }, token);
            var all = result.Prop("thread").Items("turns").Reverse();
            return (throughId.Length == 0 ? all.Take(limit) : all).ToList();
        }
        catch (CodexAppServerException error) when (error.Refused && NoSavedTurns(error)) { return []; }
    }

    private static bool NoSavedTurns(CodexAppServerException error) =>
        error.Message.Contains("list_turns", StringComparison.OrdinalIgnoreCase)
        || error.Message.Contains("not materialized", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> HasQueueAsync(string threadId, CancellationToken token)
    {
        try { return (await CallAsync("thread/queue/list", new { threadId }, token)).Items("data").Any(); }
        catch (CodexAppServerException error) when (error.Refused && TaskTools == null) { return false; }
    }

    private async Task<bool> QueuedAsync(string threadId, string? submission, CancellationToken token)
    {
        var list = await CallAsync("thread/queue/list", new { threadId }, token);
        return list.Items("data").Any(s => s.Str("id") == submission);
    }

    private async Task<TurnResult?> StartHereAsync(string threadId, string? submission, CancellationToken token)
    {
        var resume = new Dictionary<string, object> { ["threadId"] = threadId, ["excludeTurns"] = true };
        if (KeepModel is { } kept) resume["model"] = kept;
        resume["config"] = PlainConfig();
        // A preference may have changed since the last turn, including in a restored chat.
        if (_current != null && OpeningPrompt is { } prompt)
            resume["developerInstructions"] = prompt.Trim();
        if (_attached == null && TaskTools == null)
        {
            if (_current != null && _sending is { } next)
            {
                // Codex can start the waiting message while it opens the chat, so the choice goes along.
                var (_, model, effort) = await WantedAsync(threadId, next, token);
                resume["model"] = model;
                if (effort.Length > 0)
                    resume["config"] = new Dictionary<string, object>(PlainConfig()) { [EffortKey] = effort };
            }
            try
            {
                if (Run is { } run) await ResumeWithChoiceAsync(threadId, resume, run, token);
                else
                {
                    var opened = await OpenAsync("thread/resume", resume, token);
                    _applied = true;
                    Used?.Invoke(new(opened.Str("model"), opened.Str("reasoningEffort")));
                }
            }
            // Codex already has the message, so take it back.
            catch (CodexAppServerException error) when (error.Message is NoFullAccess or NoUserReview)
            {
                if (await StopAsync(threadId, submission)) return new TurnResult(true, error.Message);
                Notice?.Invoke(RunsLimited);
                return null;
            }
            if (_current != null && _sending is { } sending)
                try { await ApplyChoiceAsync(threadId, sending, token); }
                catch (CodexAppServerException error)
                {
                    // Codex already has the message, so take it back before it runs on something else.
                    if (await StopAsync(threadId, submission)) return new TurnResult(true, ErrorText(error));
                    Notice?.Invoke(NotConfirmed);
                    return null;
                }
        }
        JsonElement started;
        try { started = await CallAsync("thread/queue/start", new { threadId, queuedSubmissionId = submission }, token); }
        catch (CodexAppServerException error) when (error.Refused)
        {
            // Either this server or another app already consumed the queue. Match the saved turn.
            return null;
        }
        return await StreamTurnAsync(threadId, started.Prop("turn").Str("id"), token);
    }

    internal const string PausedElsewhere = "The app that has this chat open paused it. Resume the chat there to send your message.";

    private async Task<TurnResult> StreamTurnAsync(string threadId, string turnId, CancellationToken token, bool savedMic = false)
    {
        var mic = savedMic || _onlyFreeMic;
        if (turnId.Length > 0) _ownTurn = new(threadId, turnId);
        _following = false;
        var tokens = new CodexTokens();
        if (_runsOn is { } runs && runs.Thread == threadId) tokens.Cost.Set(runs.Model, runs.Tier);
        var usage = _usage = new ApiUsageTracker(complete: _tokens == null && turnId.Length > 0);
        _tokens = tokens;
        Delivered?.Invoke(Delivery.Active);
        if (_open is { RanHere: false } open && open.Thread == threadId) SetOpen(open with { RanHere = true });
        RunsHere?.Invoke();
        // Items from before a message was added to the task belong to the answer before it.
        var started = new HashSet<string>();
        var earlier = new HashSet<string>();
        var replies = new Dictionary<string, string>();
        var completed = new HashSet<string>();
        var commentary = new HashSet<string>();
        var finals = new HashSet<string>();
        var previews = new Dictionary<string, string>();
        var order = new List<string>();
        var withheld = new HashSet<string>();
        var micIgnoreAttempt = false;
        var approvalCancelledTurn = false;
        using var builds = TrackBuilds?.Invoke();
        var working = new HashSet<string>();
        var delegated = false;
        var begun = false;
        // Only main chat can renew its idle timer. A dispatched task keeps its fixed limit.
        using var deadline = _current != null && Patience == null ? new CancellationTokenSource(AgentTasks.Patience, ReplyClock) : null;
        using var idle = new CancellationTokenSource(ReplyLimit, ReplyClock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token, deadline?.Token ?? default);
        try
        {
            await foreach (var (method, data, review) in _events.Reader.ReadAllAsync(timeout.Token))
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (review != null)
                {
                    if (review.Thread == threadId && review.Turn == turnId && ReviewCommand != null && !timeout.IsCancellationRequested)
                    {
                        if (!delegated && working.All(id => id == review.Data.Str("itemId"))) review.Builds = builds;
                        var cancels = review.CancelsTurn;
                        review.OnTimeout = () =>
                        {
                            if (cancels) Volatile.Write(ref approvalCancelledTurn, true);
                            Log.Warning($"Task {ReviewTaskId} Codex command review: timed out after five minutes ({(cancels ? "cancel turn" : "decline command")}).");
                        };
                        ReviewCommand(review);
                    }
                    else review.Decide(false);
                    continue;
                }
                if (data.Str("threadId") != threadId) continue;
                var eventTurn = data.Str("turnId", data.Prop("turn").Str("id"));
                if (turnId.Length > 0 && eventTurn.Length > 0 && eventTurn != turnId) continue;
                _steps.Seen();
                if (method is "item/started" or "item/completed" && data.Prop("item") is var any && any.Str("type") is not ("" or "userMessage"))
                {
                    begun = true;
                    if (eventTurn == turnId && any.Str("type") == "webSearch")
                        WebSearch?.Invoke(any.Str("id"), method == "item/started");
                    if (eventTurn == turnId) builds?.Observe(any, method == "item/completed");
                    // A completed delegation call does not establish that the agent it started has stopped.
                    delegated |= any.Str("type") is "collabAgentToolCall" or "subAgentActivity";
                    if (method == "item/completed" && any.Str("status") != "inProgress") working.Remove(any.Str("id"));
                    else if (CodexThreads.IsWork(any)) working.Add(any.Str("id"));
                }
                if (data.Str("itemId", data.Prop("item").Str("id")) is { Length: > 0 } itemId)
                {
                    if (earlier.Contains(itemId))
                    {
                        // A correction names its own bubble even if another message has since joined.
                        var previous = data.Prop("item");
                        if (method == "item/completed" && CodexPresentation.IsCorrection(previous.Str("tool"), previous.Prop("arguments")))
                            _presentation?.Receive(previous);
                        continue;
                    }
                    started.Add(itemId);
                    if (deadline != null && turnId.Length > 0 && eventTurn == turnId && method.StartsWith("item/", StringComparison.Ordinal))
                        idle.CancelAfter(ReplyTimeout);
                }
                if (method is "item/started" or "item/completed")
                {
                    var updated = data.Prop("item");
                    micIgnoreAttempt |= mic && CodexPresentation.IsIgnoreAttempt(updated);
                    NoteWork(updated, data, method == "item/completed", DateTime.UtcNow);
                    NoteOrder(updated);
                    tokens.Item(updated);
                }
                switch (method)
                {
                    // Opening a chat can repeat the count of its last turn, before this one has an ID.
                    case "thread/tokenUsage/updated" when turnId.Length > 0 && eventTurn == turnId:
                        tokens.Report(data.Prop("tokenUsage"));
                        var reading = usage.Codex(data.Prop("tokenUsage"), turnId);
                        UsageReported?.Invoke(threadId, reading, null);
                        break;
                    case "thread/settings/updated" when data.Prop("threadSettings") is var settings:
                        tokens.Cost.Set(settings.Str("model"), settings.Str("serviceTier"));
                        break;
                    case "model/rerouted":
                        tokens.Cost.Set(data.Str("toModel"), tokens.Cost.Tier);
                        break;
                    case "turn/started":
                        turnId = eventTurn;
                        _ownTurn = new(threadId, turnId);
                        break;
                    case SteeredEvent when _steered.TryDequeue(out var steered):
                        earlier.UnionWith(started);
                        order.Clear();
                        withheld.Clear();
                        mic = steered.Request.FreeMic;
                        micIgnoreAttempt = false;
                        AnswerRestarted?.Invoke(steered.Request);
                        _scope.Join(steered.Request.FreeMic);
                        ExpectReply(steered.Request.Text, steered.RawAudio);
                        break;
                    case "item/started" when data.Prop("item").Str("phase") == "commentary":
                        commentary.Add(data.Prop("item").Str("id"));
                        break;
                    case "item/completed" when data.Prop("item").Str("type") == "mcpToolCall":
                        _presentation?.Receive(data.Prop("item"));
                        break;
                    case "item/completed" when data.Prop("item").Str("type") == "contextCompaction":
                    case "thread/compacted":
                        var compactId = data.Prop("item").Str("id");
                        var key = eventTurn == turnId && eventTurn.Length > 0 && compactId.Length > 0 ? eventTurn + "/" + compactId : "";
                        if (usage.Compact(key) is { } compacted) UsageReported?.Invoke(threadId, compacted, key);
                        ContextCompacted?.Invoke(threadId);
                        break;
                    case "item/agentMessage/delta":
                        var item = data.Str("itemId");
                        if (completed.Contains(item)) break;
                        if (_presentation != null && commentary.Contains(item))
                        {
                            previews[item] = previews.GetValueOrDefault(item, "") + data.Str("delta");
                            if (!micIgnoreAttempt || !CodexThreads.IsIgnoreMarker(previews[item], streaming: true))
                                _presentation.Preview(previews[item]);
                            break;
                        }
                        if (!replies.ContainsKey(item)) order.Add(item);
                        replies[item] = replies.GetValueOrDefault(item, "") + data.Str("delta");
                        if (micIgnoreAttempt && CodexThreads.IsIgnoreMarker(replies[item], streaming: true))
                        {
                            withheld.Add(item);
                            break;
                        }
                        withheld.Remove(item);
                        Publish(string.Join("\n\n", order.Where(id => !withheld.Contains(id)).Select(id => replies[id])), streaming: true);
                        break;
                    case "item/completed" when data.Prop("item").Str("type") == "agentMessage":
                        var done = data.Prop("item");
                        var doneId = done.Str("id");
                        if (!completed.Add(doneId)) break;
                        withheld.Remove(doneId);
                        if (micIgnoreAttempt && CodexThreads.IsIgnoreMarker(done.Str("text")))
                        {
                            replies.Remove(doneId);
                            order.Remove(doneId);
                            break;
                        }
                        if (done.Str("phase") == "commentary") commentary.Add(doneId);
                        else if (done.Str("phase") == "final_answer")
                        {
                            finals.Add(doneId);
                            TaskAnswer?.Invoke(done.Str("text"));
                        }
                        if (commentary.Contains(doneId)) SpeakEarly(done.Str("text"));
                        else _canSpeakEarly = false;
                        if (_presentation != null && commentary.Contains(doneId))
                        {
                            replies.Remove(doneId);
                            order.Remove(doneId);
                            _presentation.Preview(done.Str("text"), complete: true);
                            break;
                        }
                        if (!replies.ContainsKey(doneId)) order.Add(doneId);
                        replies[doneId] = done.Str("text");
                        Publish(string.Join("\n\n", order.Where(id => !withheld.Contains(id)).Select(id => replies[id])));
                        break;
                    case "error" when data.Bool("willRetry"):
                        _steps.CodexRetries(data.Prop("error"));
                        break;
                    case "turn/completed":
                        _ownTurn = null;
                        _steps.Finish();
                        var failure = CodexThreads.Failure(data.Prop("turn"), working.Count == 0 && !delegated, !begun && replies.Count == 0);
                        var turnError = CodexThreads.TurnError(data.Prop("turn"));
                        if (data.Prop("turn").Str("status") == "interrupted" && Volatile.Read(ref approvalCancelledTurn) && !token.IsCancellationRequested)
                            turnError = ApprovalTimeout;
                        // An answer that was ready before a message was added is a response of its own.
                        if (_taskSteered && order.Where(finals.Contains).ToList() is { Count: > 1 } several)
                            return new TurnResult(true, turnError, string.Join("\n\n", several.Select(id => replies[id])), Failure: failure);
                        var answer = order.LastOrDefault(id => !withheld.Contains(id) && !commentary.Contains(id) && !string.IsNullOrWhiteSpace(replies[id]));
                        return new TurnResult(true, turnError, answer == null ? "" : replies[answer], Failure: failure);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _ownTurn = null;
            return new TurnResult(true, TimedOut, Lost: true);
        }
        finally { _server?.Reviews?.Close(); }
        return new TurnResult(true, Unavailable, Lost: true);
    }

    private bool _readItems;
    private sealed record OwnTurn(string ThreadId, string TurnId);
    private volatile OwnTurn? _ownTurn;
    private CodexReply? _reply;

    // Summaries omit commentary. Read persisted items once, then ask only for additions.
    private async Task<string> AppendRepliesAsync(string threadId, string turnId, string lastItem,
        Dictionary<string, JsonElement> replies, CancellationToken token)
    {
        // What was there before Skyreach looked happened at an unknown time, unless Codex tells it.
        DateTime? seen = _readItems ? DateTime.UtcNow : null;
        _readItems = true;
        // One that still runs is read again, because only then its end shows.
        var unfinished = false;
        object? cursor = lastItem.Length == 0 ? null : new { type = "item", itemId = lastItem };
        do
        {
            var page = await CallAsync("thread/items/list", new { threadId, turnId, cursor, sortDirection = "asc" }, token);
            foreach (var entry in page.Items("data"))
            {
                var item = entry.Prop("item");
                var id = item.Str("id");
                unfinished |= item.Str("status") == "inProgress";
                if (!unfinished) lastItem = id;
                NoteWork(item, entry, seen: seen);
                NoteOrder(item);
                _presentation?.Receive(item);
                if (item.Str("type") is "agentMessage" or "userMessage" || CodexPresentation.IsIgnoreAttempt(item)) replies[id] = item;
            }
            cursor = page.Str("nextCursor") is { Length: > 0 } next ? next : null;
        } while (cursor != null);
        return lastItem;
    }

    private async Task<TurnResult> FollowTurnAsync(string threadId, JsonElement turn, CancellationToken token)
    {
        var turnId = turn.Str("id");
        var replies = new Dictionary<string, JsonElement>();
        // Skip the prompt and its images, already received in the summary.
        var prompt = turn.Items("items").FirstOrDefault(i => i.Str("type") == "userMessage");
        var lastItem = prompt.Str("id");
        if (lastItem.Length > 0) replies[lastItem] = prompt;
        var useItems = !_legacyHistory;
        var shown = "";
        var preview = "";
        var said = "";
        var deadline = DateTime.UtcNow + ReplyLimit;
        var gone = DateTime.MaxValue;
        await TellKeptModelAsync(threadId, token);
        _followedTurn = turnId;
        _following = true;
        _readItems = false;
        Delivered?.Invoke(Delivery.Active);
        while (true)
        {
            // A locally auto-started turn also appears in history. Its notifications carry
            // live text well before the first agent message is persisted.
            while (_events.Reader.TryRead(out var notification))
            {
                notification.Review?.Decide(false);
                if (notification.Method == "turn/started" && notification.Params.Str("threadId") == threadId
                    && notification.Params.Prop("turn").Str("id") == turnId)
                {
                    // Skyreach runs it after all, and answers approval requests itself.
                    _quiet?.Clear();
                    return await StreamTurnAsync(threadId, turnId, token, savedMic: CodexThreads.IsMicInput(prompt));
                }
            }

            if (useItems)
            {
                try { lastItem = await AppendRepliesAsync(threadId, turnId, lastItem, replies, token); }
                catch (CodexAppServerException error) when (error.Refused)
                {
                    // Older servers may support turn pages but reject item anchors.
                    useItems = false;
                    var page = await ReadTurnsAsync(threadId, token, "full", throughId: turnId);
                    turn = page.FirstOrDefault(t => t.Str("id") == turnId, turn);
                }
            }
            if (!useItems)
                foreach (var item in turn.Items("items"))
                {
                    NoteOrder(item);
                    if (_presentation == null)
                    {
                        _steps.Codex(item);
                        continue;
                    }
                    NoteWork(item);
                    _presentation.Receive(item);
                }
            var messages = useItems ? replies.Values : turn.Items("items");
            var reply = string.Join("\n\n", CodexThreads.ReplyParts(messages, includeProgress: _presentation == null));
            if (reply != shown)
            {
                shown = reply;
                Publish(reply);
                if (TaskAnswer != null && CodexThreads.IsRunning(turn)
                    && messages.LastOrDefault(m => m.Str("type") == "agentMessage").Str("phase") == "final_answer")
                    TaskAnswer(CodexThreads.ReplyParts(messages, includeProgress: false).LastOrDefault() ?? "");
            }
            // A poll can bring the early message and the answer together. Then only the answer is worth hearing.
            if (CodexThreads.ReplyParts(messages, includeProgress: false).Any()) _canSpeakEarly = false;
            else if (CodexThreads.ReplyParts(messages, includeProgress: true).LastOrDefault() is { } latest && latest != said) SpeakEarly(said = latest);
            if (_presentation != null && CodexThreads.ReplyParts(messages, includeProgress: true).LastOrDefault() is { } early
                && reply.Length == 0 && early != preview)
                _presentation.Preview(preview = early, complete: true);
            if (!CodexThreads.IsRunning(turn))
            {
                var answer = CodexThreads.ReplyParts(messages, includeProgress: false).LastOrDefault();
                return new TurnResult(true, CodexThreads.TurnError(turn), answer ?? "");
            }
            // Codex never finishes a turn whose app was closed. The app may only be restarting.
            if (IsOpen?.Invoke(threadId) != false) gone = DateTime.MaxValue;
            else if (gone == DateTime.MaxValue) gone = DateTime.UtcNow + (GoneWait ?? GoneAfter);
            else if (DateTime.UtcNow > gone)
            {
                _deadTurn = turnId;
                return new TurnResult(true, AgentTasks.AppClosed, CodexThreads.ReplyParts(messages, includeProgress: false).LastOrDefault() ?? "");
            }
            if (_quiet is { } quiet)
                await quiet.LookAsync($"{turnId}/{(useItems ? $"{lastItem}/{_steps.Now?.Progress.Ticks}" : turn.Items("items").Count())}", () => QuietReasonAsync(threadId, token));
            if (DateTime.UtcNow >= deadline) return new TurnResult(true, TimedOut, Lost: true);
            await Task.Delay(useItems ? PollInterval : PollInterval * 2, token);
            var recent = await ReadTurnsAsync(threadId, token, useItems ? "notLoaded" : "full", throughId: turnId);
            turn = recent.FirstOrDefault(t => t.Str("id") == turnId, turn);
        }
    }

    private readonly AgentSteps _steps = new();
    AgentStep? IAgentRelay.Step => _steps.Now;
    IReadOnlyList<AgentTaskStep> IAgentRelay.Steps => _steps.Latest;

    private void NoteWork(JsonElement item, JsonElement times = default, bool? done = null, DateTime? seen = null)
    {
        _steps.Codex(item, times, done, seen);
        if (CodexThreads.IsWork(item)) _scope.Work(item.Str("id"));
    }

    // Whether Codex has used a tool since the user's latest message, and whether its latest text came after that.
    private bool _hasBegun, _isNote;

    /// <summary>Takes the items in their order. A poll can bring a text together with the work that follows it.</summary>
    private void NoteOrder(JsonElement item)
    {
        if (item.Str("type") == "userMessage") _hasBegun = false;
        else if (CodexThreads.IsWork(item)) _hasBegun = true;
        else if (item.Str("type") == "agentMessage" && item.Str("text").Trim().Length > 0) _isNote = _hasBegun;
    }

    // Messages are spoken until the answer or the work starts.
    private bool _canSpeakEarly;
    private void SpeakEarly(string markdown)
    {
        if (!_canSpeakEarly || _isNote || _scope.KeepsEarlyTextSilent || CodexReply.ForSpeech(markdown) is not { Length: > 0 } speech) return;
        SpeechLineReady?.Invoke(speech, false);
    }

    private void Publish(string markdown, bool streaming = false)
    {
        if (markdown.Length == 0) return;
        _written = markdown;
        if (_presentation != null) _presentation.Update(markdown);
        else if (_reply != null) Display(_reply.Update(markdown, streaming));
    }

    private volatile string _written = "";
    string IAgentRelay.Written => _written;

    private volatile CodexTokens? _tokens;
    private volatile TokenUse? _savedTokens;
    private volatile string _followedTurn = "";
    TokenUse? IAgentRelay.Tokens => _savedTokens ?? _tokens?.Use;

    /// <summary>No events tell the tokens of a turn that another app ran, or that was over before Skyreach looked. Codex keeps them with the chat.</summary>
    private async Task<RelayResult> WithTokensAsync(string threadId, RelayResult result, CancellationToken token)
    {
        if (_tokens?.Use != null || _followedTurn is not { Length: > 0 } turn) return result;
        try
        {
            if ((await CallAsync("thread/read", new { threadId, includeTurns = false }, token)).Prop("thread").Str("path") is { Length: > 0 } path)
                _savedTokens = await Task.Run(() => CodexTokens.FromFile(path, turn), token);
        }
        // The result matters more than its count.
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException) { Log.Warning($"Could not count the tokens of a Codex task ({error.GetType().Name})."); }
        return result;
    }

    private void Display(ChatMessage reply)
    {
        ResponseChanged?.Invoke("", reply.Text);
        ResponseHtmlChanged?.Invoke(reply.Html, []);
    }

    /// <summary>False when the message had already started in another app.</summary>
    private async Task<bool> StopAsync(string threadId, string? submission)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_ownTurn is { } own && own.ThreadId == threadId)
                await CallAsync("turn/interrupt", new { threadId, turnId = own.TurnId }, limit.Token);
            else if (submission != null)
                // Only a message that has not started can be withdrawn. Another app finishes one it started.
                return (await CallAsync("thread/queue/delete", new { threadId, queuedSubmissionId = submission }, limit.Token)).Prop("deleted").ValueKind != JsonValueKind.False;
            return true;
        }
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException)
        {
            Log.Warning($"Could not stop the Codex turn ({error.GetType().Name}).");
            // A turn of Skyreach's own server ends with that server.
            return _ownTurn != null;
        }
        finally { _ownTurn = null; }
    }

    private TaskCompletionSource? _disposed;

    public async ValueTask DisposeAsync()
    {
        // A task that ends while Skyreach closes is disposed from both sides. The second one waits, so nothing is left when it returns.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _disposed, done, null) is { } first)
        {
            await first.Task;
            return;
        }
        try
        {
            // A task that is cut off, because Skyreach closes. Its background commands would go on alone.
            if (_current == null && _ownTurn != null) _server?.EndAll();
            _shutdown.Cancel();
            _queue.Writer.TryComplete();
            if (_worker != null)
            {
                try { await _worker; }
                catch (OperationCanceledException) { }
            }
            await DropServerAsync();
            if (OutputHost != null) await OutputHost.DisposeAsync();
            _shutdown.Dispose();
        }
        finally { done.SetResult(); }
    }
}

/// <summary>How a message to another chat ended. <paramref name="Message"/> is only filled in after a restart.</summary>
/// <param name="Unsure">Nobody knows whether the message arrived, so it must not be sent again without a look.</param>
/// <param name="Failure">What the provider's error tells for certain. Only for a turn that Skyreach ran itself.</param>
internal sealed record RelayResult(bool Sent, string? Error, string Answer, string Message = "", bool Unsure = false, TurnFailure? Failure = null);

/// <summary>Reads app-server thread JSON.</summary>
internal static class CodexThreads
{
    public static string Title(JsonElement thread)
    {
        var title = FullTitle(thread);
        return thread.Str("name").Length == 0 && title.Length > 60 ? title[..57] + "…" : title;
    }

    public static string FullTitle(JsonElement thread) =>
        MessageStamp.Remove(AttachmentNote.WithoutNote(RecordingNote.WithoutNote(HandoverNote.WithoutNote(
            thread.Str("name") is { Length: > 0 } name ? name : thread.Str("preview"))))).ReplaceLineEndings(" ").Trim();

    /// <summary>Skyreach only lists and opens the chats of its own project.</summary>
    public static bool IsManaged(JsonElement thread) => LocalProjects.IsCodexFolder(thread.Str("cwd"));

    public static List<ChatMessage> History(IEnumerable<JsonElement> turns, bool captions = true)
    {
        var messages = new List<ChatMessage>();
        foreach (var turn in turns)
        {
            var items = turn.Items("items").ToList();
            var ignored = Ignored(items);
            var edits = CodexPresentation.Transcripts(items).Select(CodexPresentation.Addressed).OfType<(string Id, string Words)>().ToList();
            if (ignored.Count > 0 && ignored.Count == items.Count(i => i.Str("type") == "userMessage")) continue;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Str("type") != "userMessage" || ignored.Contains(i)) continue;
                var message = Question(item.Items("content"), edits, items.Skip(i + 1).TakeWhile(x => x.Str("type") != "userMessage"), captions).Message;
                if (message.Text.Length > 0 || message.Attachments.Count > 0) messages.Add(message);
            }
            var reply = CodexPresentation.SavedDisplay(turn) ?? ReplyText(turn);
            // An answer that was cut off before its text was written may already have been heard.
            if (reply.Length == 0) reply = CodexPresentation.SavedSpeech(turn);
            if (reply.Length > 0) messages.Add(new ChatMessage("assistant", reply));
        }
        return messages;
    }

    /// <summary>The places of the messages that Codex dropped as not meant for it.</summary>
    /// <param name="certain">Do not take a text at the end for a comment on ignored speech when fewer calls than messages say so.</param>
    private static HashSet<int> Ignored(List<JsonElement> items, bool certain = false)
    {
        var ignored = new HashSet<int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (!CodexPresentation.IsIgnore(items[i])) continue;
            // The call is about the latest message. A second call can be about one that came right before it.
            for (var at = i - 1; at >= 0; at--)
            {
                if (items[at].Str("type") == "userMessage" ? ignored.Add(at) : !IsQuiet(items[at])) break;
            }
        }
        // One call can cover several messages. Without any reply, the rest of the speech got none either.
        // A text after the last call is only about the ignored speech, unless something typed can be what it answers.
        if (ignored.Count > 0 && (NothingDone(items) || !certain && !items.Any(IsWork)
            && items.FindLastIndex(CodexPresentation.IsIgnore) > items.FindLastIndex(i => i.Str("type") == "userMessage")
            && items.Where(i => i.Str("type") == "userMessage").All(HasAudio)))
            for (var i = 0; i < items.Count; i++)
                if (items[i].Str("type") == "userMessage" && HasAudio(items[i])) ignored.Add(i);
        return ignored;
    }

    private static bool IsQuiet(JsonElement item) => item.Str("type") is "reasoning" or "contextCompaction" || item.Str("type") == "mcpToolCall"
        && item.Str("server") == "skyreach" && CodexPresentation.IsQuiet(item.Str("tool"));

    /// <summary>Codex does something for the user, other than to write.</summary>
    public static bool IsWork(JsonElement item) => item.Str("type") is not ("" or "userMessage" or "agentMessage") && !IsQuiet(item);

    private static bool NothingDone(List<JsonElement> items) =>
        items.All(i => i.Str("type") == "userMessage" || IsQuiet(i) || i.Str("type") == "agentMessage" && i.Str("text").Trim().Length == 0);

    /// <summary>A finished turn that holds nothing but ignored free mic messages.</summary>
    public static bool OnlyIgnored(JsonElement turn, bool certain = false)
    {
        var items = turn.Items("items").ToList();
        if (turn.Str("id").Length == 0 || turn.Str("status") != "completed" || Ignored(items, certain) is not { Count: > 0 } ignored) return false;
        return NothingDone(items) || ignored.Count == items.Count(i => i.Str("type") == "userMessage")
            && items.All(i => i.Str("type") is "userMessage" or "agentMessage" || IsQuiet(i));
    }

    private static bool HasAudio(JsonElement item) =>
        item.Items("content").Any(c => c.Str("type") is "audio" or "localAudio");

    internal static bool IsMicInput(JsonElement item)
    {
        var text = item.Items("content").FirstOrDefault(c => c.Str("type") == "text").Str("text");
        return MessageStamp.ReadInput(text) switch
        {
            MessageInput.Mic => true,
            null => HasAudio(item),
            _ => false
        };
    }

    public static string UserText(JsonElement item) => UserWords(item.Items("content"));

    internal static string UserWords(IEnumerable<JsonElement> content) => Input(content).Text;

    private static (string Text, string? Id, bool Spoken, bool Voice, string? Original) Input(IEnumerable<JsonElement> content)
    {
        var raw = HandoverNote.Remove(string.Join("\n", content.Where(c => c.Str("type") == "text").Select(c => c.Str("text"))).Trim());
        var id = MessageStamp.ReadVoiceId(raw);
        var audio = content.Any(c => c.Str("type") is "audio" or "localAudio");
        // A relay may retain the recognition but drop the audio. A typed example of a note is user text.
        var original = audio || id != null ? RecordingNote.Original(raw) : null;
        var spoken = audio || original != null;
        var voice = spoken || MessageStamp.ReadInput(raw) is MessageInput.Voice or MessageInput.Mic;
        return (MessageStamp.Remove(spoken ? RecordingNote.Remove(raw) : raw), id, spoken, voice, original);
    }

    internal static (ChatMessage Message, string Text) Question(IEnumerable<JsonElement> content,
        IReadOnlyList<(string Id, string Words)>? edits = null, IEnumerable<JsonElement>? following = null, bool captions = true)
    {
        var (text, id, spoken, voice, original) = Input(content);
        var message = AgentReport.Message(text);
        var edit = id == null ? null : edits?.FirstOrDefault(e => e.Id == id && e.Words != (spoken ? original : message.Text)).Words;
        if (!spoken) return ((message.IsUser && voice ? message with { IsVoice = true } : message).Correct(edit), text);
        // Unaddressed tool output is only a first transcript for audio without recognized words.
        var transcript = edit ?? original ?? CodexPresentation.SavedTranscript(following ?? []);
        var audio = content.FirstOrDefault(c => c.Str("type") == "audio");
        return (message.Spoken(transcript, original) with
        {
            PendingCaption = captions && transcript == null ? VoiceCaption.FromHistory(audio.Str("url"), message.Text) : null
        }, text);
    }

    /// <summary>All of the turn's messages to the user, including progress notes.</summary>
    public static string ReplyText(JsonElement turn, bool includeProgress = true) =>
        string.Join("\n\n", ReplyParts(turn.Items("items"), includeProgress));

    public static IEnumerable<string> ReplyParts(IEnumerable<JsonElement> items, bool includeProgress)
    {
        var mic = false;
        var ignoreAttempt = false;
        foreach (var item in items)
        {
            if (item.Str("type") == "userMessage")
            {
                mic = IsMicInput(item);
                ignoreAttempt = false;
            }
            else if (mic && CodexPresentation.IsIgnoreAttempt(item)) ignoreAttempt = true;
            else if (item.Str("type") == "agentMessage" && (includeProgress || item.Str("phase") != "commentary"))
            {
                var text = item.Str("text").Trim();
                if (text.Length > 0 && (!ignoreAttempt || !IsIgnoreMarker(text))) yield return text;
            }
        }
    }

    // Hold a possible marker until a later delta or the completed message establishes what it is.
    internal static bool IsIgnoreMarker(string text, bool streaming = false) => streaming
        ? CodexPresentation.IgnoreTool.AsSpan().StartsWith(text.AsSpan().Trim(), StringComparison.Ordinal)
        : text.AsSpan().Trim().SequenceEqual(CodexPresentation.IgnoreTool);

    /// <summary>The turn that carries Skyreach's message: by its client ID, else a later turn with the same text.</summary>
    public static JsonElement? FindTurn(IReadOnlyList<JsonElement> turns, string clientId, string text, string before, bool hasAudio = false)
    {
        foreach (var turn in turns)
            if (turn.Items("items").Any(i => i.Str("type") == "userMessage" && i.Str("clientId") == clientId))
                return turn;
        var expected = text.ReplaceLineEndings("\n").Trim();
        foreach (var turn in turns.TakeWhile(t => t.Str("id") != before))
            if (turn.Items("items").Any(item => item.Str("type") == "userMessage" && item.Str("clientId").Length == 0 &&
                    HasAudio(item) == hasAudio && UserText(item).ReplaceLineEndings("\n") == expected))
                return turn;
        return null;
    }

    /// <summary>What the user asked for in this turn.</summary>
    public static string Asked(JsonElement turn) =>
        turn.Items("items").FirstOrDefault(i => i.Str("type") == "userMessage") is { ValueKind: JsonValueKind.Object } first ? UserText(first) : "";

    /// <summary>
    /// Whether an app has this chat open. Codex locks a file for as long as it does, and Skyreach only looks at the lock.
    /// Null if this Codex keeps no such files. Chat IDs are unique, so each account's home is looked at.
    /// </summary>
    public static bool? IsOpen(string threadId)
    {
        bool? open = null;
        foreach (var account in CodexAccounts.All)
            switch (IsLocked(Path.Combine(account.Home, "thread-writer-locks"), threadId))
            {
                case true: return true;
                case false: open = false; break;
            }
        return open;
    }

    internal static bool? IsLocked(string folder, string threadId)
    {
        if (!Directory.Exists(folder)) return null;
        try
        {
            using var file = new FileStream(Path.Combine(folder, threadId + ".lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            file.ReadByte();
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException error) when ((error.HResult & 0xFFFF) == 33) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Whether the turn is still being answered. A turn that another app is running reads as
    /// "interrupted" without a completion time until it finishes.
    /// </summary>
    public static bool IsRunning(JsonElement turn) => turn.Str("status") switch
    {
        "inProgress" => true,
        "interrupted" => turn.Prop("completedAt").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined,
        _ => false
    };

    /// <summary>A turn that only ended is no work that was finished.</summary>
    public static string? Unanswered(string answer) => answer.Trim().Length == 0 ? AgentTasks.NoAnswer : null;

    public static string? TurnError(JsonElement turn) => turn.Str("status") switch
    {
        "completed" => null,
        "interrupted" => "Stopped",
        _ => turn.Prop("error").Str("message", "Codex could not finish the reply.")
    };

    /// <summary>The kind that Codex gives an error, with the HTTP status when it names one.</summary>
    public static (string Kind, int? Status) ErrorKind(JsonElement error)
    {
        var info = error.Prop("codexErrorInfo");
        if (info.ValueKind == JsonValueKind.String) return (info.GetString()!, null);
        if (info.ValueKind != JsonValueKind.Object || info.EnumerateObject().FirstOrDefault() is not { Value.ValueKind: JsonValueKind.Object } only) return ("", null);
        return (only.Name, only.Value.Num("httpStatusCode") is { } status ? (int)status : null);
    }

    /// <summary>Codex has made its own retries when it ends a turn with one of these. Everything that it does not classify stays an ordinary error.</summary>
    public static TurnFailure? Failure(JsonElement turn, bool settled, bool untouched)
    {
        if (turn.Str("status") != "failed") return null;
        if (turn.Items("items").Any(item => item.Str("status") == "inProgress" || item.Str("type") is "collabAgentToolCall" or "subAgentActivity"))
            settled = false;
        var error = turn.Prop("error");
        var (kind, status) = ErrorKind(error);
        var message = error.Str("message");
        var temporary = !Localization.UserErrors.IsLimit(message) && !message.Contains("blocked by policy", StringComparison.OrdinalIgnoreCase)
            && (status == null || TurnFailure.IsTemporary(status.Value))
            && (kind is "serverOverloaded" or "internalServerError" or "httpConnectionFailed" or "responseStreamConnectionFailed" or "responseStreamDisconnected"
                || kind == "responseTooManyFailedAttempts" && status != null);
        return new(temporary, TurnFailure.Describe(kind, status), settled, untouched);
    }
}
