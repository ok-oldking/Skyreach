using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

/// <summary>
/// Skyreach's main chat with the Claude Code command line. Each message runs in a process of its own, which continues the saved chat, works
/// without approvals, and gets Skyreach's tools. A process that still has work in the background gets the next messages too, because that work ends
/// with it. It only uses chats in Skyreach's own folder.
/// </summary>
public sealed class ClaudeCodeBackend : ILocalChatBackend, IVoiceCorrections, IModelChoiceChat, ISteeringChat, IRecoveringChat, IEarlySpeechChat, IInterimReplyChat, IToolChat,
    IProactiveChat, IReviewingChat, ICompactingChat, IBackgroundWorkChat, IClaudeListener, IContextCompactionSource, IApiUsageSource
{
    public const string Id = "claude-code";
    internal const string Name = "Claude Code";
    public const string Busy = "Claude Code is busy in this chat. Wait for the reply to finish.";
    internal const string Changed = "The chat changed. Check the conversation before retrying.";
    internal const string Gone = "Claude Code no longer has this chat.";
    internal const string ModelsUnread = "Could not check the chosen model with Claude Code, so nothing was sent. Try again, or choose Default under Model.";
    internal const string ModelGone = "Claude Code does not offer the chosen model now, so nothing was sent. Choose another one under Model.";
    internal const string OtherModel = "Claude Code answered with another model than the chosen one.";
    internal const string CannotWrite = "Skyreach could not prepare the instructions for Claude Code, so nothing was sent.";
    internal const string NotToldTools = "Skyreach's tools did not start, so this chat works without them.";

    /// <summary>For a task: see <see cref="ClaudeTasks"/>.</summary>
    internal delegate Task RunClaude(ProcessStartInfo command, ChatRequest request, string id, Action sent, Action<string> update, CancellationToken token);
    internal delegate Task RunTurn(ProcessStartInfo command, string first, ClaudeInput more, Func<JsonElement, bool> accept, CancellationToken token);

    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly ClaudeSessions _sessions;
    private readonly ClaudeAccount? _account;
    private readonly Func<string?> _find;
    private readonly RunTurn _run;
    private readonly string _folder;
    private Task? _worker;
    private volatile string? _sessionId;
    // The saved chat, or null for a draft. Only the worker uses these.
    private string? _conversation;
    private string _title = "";

    public ClaudeCodeBackend() : this(ClaudeSessions.Local(), ClaudeCli.Find) { }
    public ClaudeCodeBackend(ClaudeAccount account) : this(ClaudeSessions.Local(account), ClaudeCli.Find, account: account) { }
    internal ClaudeCodeBackend(ClaudeSessions sessions, Func<string?> find, RunTurn? run = null, string? folder = null, ClaudeAccount? account = null)
    {
        (_sessions, _account, _find, _run, _folder, _compaction) = (sessions, account, find, run ?? ClaudeCli.FollowAsync, folder ?? LocalProjects.DefaultFolder, new(_gate, () => _turn != null, _shutdown.Token));
        ReadModels = (exe, token) => ClaudeCli.ModelsAsync(exe, token, _account);
    }

    private string AccountName => _account?.Name ?? Name;
    public string ProviderId => Id;
    public string DisplayName(string providerId) => AccountName;
    public ChatProject SkyreachProject() => new(_folder, ChatProject.ManagedName, AccountName);
    public bool IsConnecting { get; private set; } = true;
    /// <summary>A reply runs in a child process, so it never outlives Skyreach.</summary>
    public bool OwnsRunningTask { get { lock (_gate) return _turn is { Follows: false } || _live is { Works: true }; } }
    public string? OpeningPrompt { get; set; }
    public string RestoreChat { get; set; } = "";

    public event Action<string>? ChatOpened;
    public event Action<string, bool>? LocalVoiceUpdated;
    public event Action<string, ModelPickerState>? ModelStateChanged;
    public event Action<bool, string>? ModelSelected;
    public event Action<string>? StatusChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<ChatSession?>? SessionChanged;
    public event Action<string>? OpeningFailed;
    public event Action<bool, string, string>? SendFinished;
    public event Action<string, string>? ResponseChanged;
    public event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    public event Action<bool, string>? ResponseFinished;
    public event Action<string, string>? ConversationTitleChanged;
    public event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;

    public void Start()
    {
        _worker ??= Task.Run(RunAsync);
        RequestReconnect();
    }

    private void Enqueue(Func<Task> work) => _queue.Writer.TryWrite(work);

    private async Task RunAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try { await work(); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                catch (Exception error) { OpeningFailed?.Invoke(ErrorText(error)); }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private string ErrorText(Exception error)
    {
        if (error is ClaudeError) return error.Message == ClaudeCli.SignedOut ? ClaudeAccounts.SignedOut(_account) : error.Message;
        Log.Warning($"{AccountName} request failed ({error.GetType().Name}).");
        return ClaudeCli.Failed;
    }

    // Connection and navigation

    private List<ClaudeSession> List() => _sessions.List(_folder, _shutdown.Token);

    /// <summary>Reopens the open chat, or at start <see cref="RestoreChat"/>. A chat outside Skyreach's folder is never opened.</summary>
    public void RequestReconnect() => Enqueue(async () =>
    {
        try { await ReconnectAsync(); }
        finally { IsConnecting = false; }
    });

    private async Task ReconnectAsync()
    {
        var first = _sessionId == null;
        ClearSession();
        ConnectionChanged?.Invoke(false);
        StatusChanged?.Invoke($"Connecting to {AccountName}…");
        if (_find() == null) throw new ClaudeError(ClaudeCli.Missing);
        if (_account != null && !ClaudeAccounts.Exists(_account)) throw new ClaudeError(ClaudeAccounts.Missing(_account.App));
        if (first && !_readOpen && RecoveryFile != null)
            _open = SavedFile.Read<OpenReply>(RecoveryFile) is { Thread.Length: > 0, ClientId.Length: > 0 } saved ? saved : null;
        _readOpen = true;
        var chats = List();
        ClaudeSession? Saved(string? id) => string.IsNullOrEmpty(id) ? null : chats.FirstOrDefault(c => c.Id == id);
        // The chat of the open message can be newer than the saved one, such as a copy made just before a crash.
        var chat = Saved(_open?.Thread) ?? Saved(_conversation ?? (first ? RestoreChat : null));
        var left = await LeaveAsync(chat?.Id);
        if (_open is { } open) await ReopenAsync(chat, open);
        else Show(chat);
        if (left) BackgroundStopped?.Invoke();
        if (_choice is { IsDefault: false } && _list == null) PreloadModels();
    }

    private void ClearSession()
    {
        _sessionId = null;
        SessionChanged?.Invoke(null);
    }

    private void Show(ClaudeSession? chat, ClaudeTranscript? transcript = null)
    {
        // Direct navigation keeps the old chat until the replacement is ready.
        var history = chat == null ? [] : (transcript ?? ClaudeTranscript.Read(chat.File, _shutdown.Token)).History();
        var (use, context, lasts) = chat == null ? (new(""), 0, CacheLife.Claude) : ClaudeSessions.Last(chat, _shutdown.Token);
        Directory.CreateDirectory(_folder);
        if (_sessionId != null) ClearSession();
        (_conversation, _title, _used) = (chat?.Id, chat?.Title ?? "", use.Model);
        (_context, LastUsed, CacheLasts) = (context, chat?.Modified.ToUniversalTime(), lasts);
        var session = _sessionId = Guid.NewGuid().ToString("N");
        var project = SkyreachProject();
        var label = $"{AccountName} · {project.Name}";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(session, Id, history, label, chat?.Title, project) { IsNew = chat == null });
        ShowModel();
        if (chat != null) ChatOpened?.Invoke(chat.Id);
    }

    public void RequestRecentChats(string sessionId) => Enqueue(() =>
    {
        try
        {
            var chats = List().Take(50).Select(s => new RecentChat(s.Title, s.Id, s.Id == _conversation)).ToList();
            RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "No earlier chats" : "");
        }
        catch (Exception error) when (error is not OperationCanceledException) { RecentChatsLoaded?.Invoke(sessionId, [], ErrorText(error)); }
        return Task.CompletedTask;
    });

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(async () =>
    {
        if (_sessionId != sessionId) return;
        var chosen = List().FirstOrDefault(s => s.Id == chat.Target) ?? throw new ClaudeError(Changed);
        var left = await LeaveAsync(chosen.Id);
        Show(chosen);
        SetOpen(null);
        if (left) BackgroundStopped?.Invoke();
    });

    /// <summary>A new chat is only a draft. Claude Code knows it from its first message on.</summary>
    public void OpenChat(string providerId) => Enqueue(async () =>
    {
        var left = await LeaveAsync(null);
        Show(null);
        SetOpen(null);
        if (left) BackgroundStopped?.Invoke();
    });

    // Models

    // Null when the user never chose. The settings keep it.
    private volatile ModelChoice? _choice;
    private volatile AgentModels? _list;
    private string _used = "";
    private DateTime _listed;
    private static readonly TimeSpan ListFor = TimeSpan.FromHours(1);
    internal Func<string, CancellationToken, Task<AgentModels>> ReadModels { get; init; } = ClaudeCli.ModelsAsync;

    /// <summary>A reply that is running goes on as it is. The next message gets the choice.</summary>
    public void Choose(ModelChoice? choice)
    {
        if (choice == _choice) return;
        _choice = choice;
        if (_sessionId != null) Enqueue(() =>
        {
            ShowModel();
            return Task.CompletedTask;
        });
    }

    /// <summary>The same as <see cref="Choose"/>, for a caller that keeps no settings.</summary>
    public void RequestSelectModel(string sessionId, string modelId, string thinkingId)
    {
        Choose(new(modelId, thinkingId));
        ModelSelected?.Invoke(true, "");
    }

    public void RequestModelOptions(string sessionId) => Enqueue(async () =>
    {
        try
        {
            await ModelsAsync(TimeSpan.Zero, _shutdown.Token);
            if (sessionId == _sessionId) ShowModel();
        }
        catch (Exception error) when (error is not OperationCanceledException) { ModelSelected?.Invoke(false, ErrorText(error)); }
    });

    /// <summary>Asking takes a few seconds, so a message uses a list that is not too old.</summary>
    private async Task<AgentModels> ModelsAsync(TimeSpan maxAge, CancellationToken token)
    {
        if (_list is { } known && DateTime.UtcNow - _listed < maxAge) return known;
        var list = await ReadModels(_find() ?? throw new ClaudeError(ClaudeCli.Missing), token);
        _listed = DateTime.UtcNow;
        return _list = list;
    }

    private void PreloadModels() => Enqueue(async () =>
    {
        try
        {
            await ModelsAsync(ListFor, _shutdown.Token);
            ShowModel();
        }
        catch (ClaudeError) { } // The next message tells.
    });

    private void ShowModel()
    {
        if (_sessionId is not { } session) return;
        var choice = _choice ?? new();
        var current = _list?.Find(choice.Model.Length > 0 ? choice.Model : _used)?.Name ?? (choice.Model.Length > 0 ? "" : _used);
        ModelStateChanged?.Invoke(session, new ModelPickerState(_list?.Options(choice) ?? [], choice.Model, choice.Effort, Current: current));
    }

    /// <summary>What the next message runs on. Nothing is ever sent with another model than the chosen one.</summary>
    private async Task<ModelRun?> ModelRunAsync(CancellationToken token)
    {
        if (_choice is not { IsDefault: false } choice) return null;
        AgentModels models;
        try { models = await ModelsAsync(ListFor, token); }
        catch (ClaudeError error)
        {
            Log.Warning($"Could not check the model chosen for Skyreach's chat: {error.Message}");
            throw new ClaudeError(error.Message == ClaudeCli.Missing || ClaudeAccounts.IsMissingError(error.Message) || ClaudeAccounts.IsSignedOutError(error.Message)
                ? (error.Message == ClaudeCli.SignedOut ? ClaudeAccounts.SignedOut(_account) : error.Message) : ModelsUnread);
        }
        if (choice.Model.Length > 0 && models.Find(choice.Model) == null) throw new ClaudeError(ModelGone);
        if (choice.Effort.Length > 0 && models.Efforts(choice.Model)?.Contains(choice.Effort) != true) throw new ClaudeError(CodexAppServerBackend.LevelUnfit);
        return models.Resolve(choice, AccountName);
    }

    // Tools

    private volatile IDesktopControl? _desktop;
    private volatile IAgentTools? _agents;
    private volatile CodexMcpHost? _attached;
    public IDesktopControl? Desktop
    {
        get => _desktop;
        set
        {
            _desktop = value;
            if (value == null && _attached is { } host) host.Desktop = null;
        }
    }
    public IAgentTools? Agents
    {
        get => _agents;
        set
        {
            _agents = value;
            if (value == null && _attached is { } host) host.Agents = null;
        }
    }
    public ISnapshotTools? Snapshots { get; set; }
    public IHistoryTools? History { get; set; }
    public IAppTools? App { get; set; }
    public event Action<string>? Operating;
    public event Action<string>? Progress;
    public event Action<string, string>? VoiceCorrected;
    public event Action<string>? Notice;
    public event Action? UtteranceIgnored;
    public Func<string>? ProactiveState { get; set; }
    public Func<string, string?>? WatchProblem { get; set; }
    public event Action<string, string>? ProactiveRequested;
    public IWindowObserver CreateObserver(string folder) => new ClaudeObserver { Account = _account };
    public IPrivateModel CreatePrivateModel(string folder) => new ClaudeObserver { Account = _account };

    private CodexMcpHost? _output;

    private async Task<CodexMcpHost?> ToolsAsync()
    {
        if (_output != null) return _output;
        // Each process gets its own key, so the server itself needs no end.
        var host = new CodexMcpHost(presentation: true, Timeout.InfiniteTimeSpan);
        try
        {
            await host.StartAsync();
            return _output = host;
        }
        catch (Exception error) when (!_shutdown.IsCancellationRequested)
        {
            Log.Warning($"Skyreach's tools are unavailable ({error.GetType().Name}). Using ordinary replies.");
            await host.DisposeAsync();
            return null;
        }
    }

    private void Attach(CodexMcpHost? host)
    {
        _attached = host;
        if (host == null) return;
        host.ProactiveState = () => ProactiveState?.Invoke();
        host.WatchProblem = window => WatchProblem?.Invoke(window);
        Offer(host);
        host.Operating += OnOperating;
    }

    /// <summary>What the user allows now.</summary>
    private void Offer(CodexMcpHost host)
    {
        host.Desktop = Desktop;
        if (Desktop == null) host.Desktop = null; // Taken away meanwhile.
        host.Agents = Agents;
        if (Agents == null) host.Agents = null;
        host.Snapshots = Snapshots;
        host.History = History;
        host.App = App;
    }

    private void Detach()
    {
        if (_attached is not { } host) return;
        host.Bind(null);
        host.Operating -= OnOperating;
        _attached = null;
    }

    private void OnOperating(string title) => Operating?.Invoke(title);

    /// <summary>Skyreach's own PC control replaces the others that the user has in Claude Code, only in this chat.</summary>
    private IReadOnlyCollection<string> WithoutTools() => _attached?.Desktop == null ? [] : WithoutControllers(_sessions);

    internal static IReadOnlyCollection<string> WithoutControllers(ClaudeSessions sessions, bool task = false) =>
        sessions.ServersThatControlThePc(task).Concat(["ok-use", "computer-use"]).Distinct()
            .Select(s => "mcp__" + string.Concat(s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'))).Append("Skill(ok-use)").ToList();

    // Recovery: the reply that was open when Skyreach closed

    /// <summary>Where the message with an open reply is saved. Null turns recovery off.</summary>
    public string? RecoveryFile { get; init; }
    public event Action<string, RecoveredReply, ChatMessage?>? ReplyRecovered;
    internal static TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private OpenReply? _open;
    private bool _readOpen;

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

    public void ForgetInterrupted() => Enqueue(() =>
    {
        if (_open is { Cut: true }) SetOpen(null);
        return Task.CompletedTask;
    });

    private void Report(RecoveredReply state)
    {
        Log.Info($"Reply from before: {state}");
        if (_sessionId is { } session) ReplyRecovered?.Invoke(session, state, null);
    }

    private async Task ReopenAsync(ClaudeSession? chat, OpenReply open)
    {
        var transcript = chat?.Id == open.Thread ? ClaudeTranscript.Read(chat.File, _shutdown.Token) : null;
        var state = transcript == null ? RecoveredReply.Missing : transcript.Find(open.ClientId, running: _sessions.Busy(open.Thread));
        Turn? following = null;
        if (state == RecoveredReply.Following)
            // From here on, a new message has to wait.
            lock (_gate) _turn = following = new(CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token), null, follows: true);
        Show(chat, transcript);
        switch (state)
        {
            case RecoveredReply.Following:
                await FollowAsync(chat!, open, following!);
                break;
            case RecoveredReply.Interrupted:
                SetOpen(open with { Cut = true });
                Report(RecoveredReply.Interrupted);
                break;
            default:
                SetOpen(null);
                // The result of a task is brought back by AgentTasks until Claude has it.
                if (state == RecoveredReply.Finished || state == RecoveredReply.Missing && !open.Report && !open.Cut) Report(state.Value);
                break;
        }
    }

    /// <summary>The old process outlived Skyreach for a moment. Nothing tells what it writes, except its transcript.</summary>
    private async Task FollowAsync(ClaudeSession chat, OpenReply open, Turn turn)
    {
        Report(RecoveredReply.Following);
        string? error = null;
        using (turn.Stop)
            try
            {
                while (_sessions.Busy(chat.Id)) await Task.Delay(PollInterval, turn.Stop.Token);
                var transcript = ClaudeTranscript.Read(chat.File, turn.Stop.Token);
                if (transcript.History().LastOrDefault() is { IsReply: true } reply)
                {
                    Display(reply);
                    if (CodexReply.ForSpeech(reply.Text) is { Length: > 0 } speech) LocalVoiceUpdated?.Invoke(speech, true);
                }
                if (transcript.Find(open.ClientId, running: false) == RecoveredReply.Interrupted) error = ClaudeCli.Failed;
            }
            catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested) { error = "Stopped"; }
            finally { lock (_gate) _turn = null; }
        SetOpen(error == ClaudeCli.Failed ? open with { Cut = true } : null);
        ResponseFinished?.Invoke(error == null, error ?? "");
        if (_open != null) Report(RecoveredReply.Interrupted);
    }

    // Sending

    /// <summary>A message and its reply.</summary>
    private sealed class Turn(CancellationTokenSource stop, ClaudeInput? input, bool follows = false)
    {
        public readonly CancellationTokenSource Stop = stop;
        /// <summary>Skyreach only follows a reply that it cannot add to.</summary>
        public readonly bool Follows = follows;
        /// <summary>Takes messages that join the reply. Null while it cannot take any.</summary>
        public volatile ClaudeInput? Input = input;
        public volatile bool Sent;
        public bool Over;
        /// <summary>The open reply from before this message.</summary>
        public OpenReply? Before;
        public readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private Turn? _turn;

    public void RequestSend(ChatRequest request)
    {
        lock (_gate)
        {
            if (_turn != null)
            {
                SendFinished?.Invoke(false, request.Text, Busy);
                return;
            }
            var turn = _turn = new(CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token), new());
            Enqueue(async () =>
            {
                using (turn.Stop) await SendAsync(request, turn);
            });
        }
    }

    public void RequestStopReply()
    {
        lock (_gate)
        {
            _turn?.Stop.Cancel();
            _live?.Stop.Cancel();
            _compaction.Stop();
        }
    }

    // The length of the chat

    private readonly CompactionRun _compaction;
    private volatile int _context;
    // An older Claude Code does not know the option.
    private bool _ownLimit;
    public int ContextTokens => _context;
    public DateTime? LastUsed { get; private set; }
    public TimeSpan CacheLasts { get; private set; } = CacheLife.Claude;
    public int CompactAt { get; set; } = ChatLength.Default;
    public bool HasWorked => _scope.HasWorked;

    /// <summary>True when <see cref="ClaudeCodeBackend.CompactAsync"/> can run: the chat is closed, there is no open reply, and the account folder exists.</summary>
    public Task<bool> CompactAsync() => _compaction.StartAsync(_queue.Writer.TryWrite, async token =>
    {
        if (_conversation is not { } chat || _open != null || _account != null && !ClaudeAccounts.Exists(_account) || _find() is not { } exe) return false;
        if (_live is { } live)
        {
            if (live.Works) return await CompactLiveAsync(live, token);
            await LeaveAsync(null);
        }
        // Another program that has it open would not see the summary.
        if (_sessions.Live(chat) != null || List().All(s => s.Id != chat)) return false;
        var run = await ModelRunAsync(token);
        var (done, after) = (false, 0);
        Attach(await ToolsAsync());
        try
        {
            // With the same tools and instructions as a message, so that Claude Code reads the chat from its cache.
            await WithCommandAsync(exe, chat, null, null, run, async command =>
            {
                var input = new ClaudeInput();
                await _run(command, ClaudeCli.Input(new ChatRequest("", "/compact", [])), input, row =>
                {
                    if (row.Str("subtype") == "compact_boundary") (done, after) = (true, ClaudeTurn.ContextOf(row) ?? 0);
                    if (row.Str("type") != "result") return false;
                    done &= !row.Bool("is_error");
                    input.Close();
                    return true;
                }, token);
            }, token);
        }
        finally { Detach(); }
        if (done) _context = after;
        return done;
    });

    // The answer that is written now. Only the reader of the process uses these while one runs, and the worker prepares them before.
    private CodexPresentation? _presentation;
    private ReplyScope _scope = new(freeMic: false);
    private CodexReply? _reply;
    private readonly List<string> _written = [];
    private ModelRun? _wanted;
    private bool _canSpeakEarly;
    private bool _answered;

    public event Action<string, bool>? SpeechLineReady;
    public bool SeparatesEarlyMessages => _presentation != null;
    public bool ShowsEarlyMessage => _presentation?.IsPreview == true;
    public event Action<ChatMessage>? InterimReply;
    public event Action<ChatRequest>? AnswerRestarted;

    private async Task SendAsync(ChatRequest request, Turn turn)
    {
        turn.Before = _open;
        (_problem, _answeredWith) = ("", "");
        try
        {
            if (request.SessionId != _sessionId || request.OggOpus != null) throw new ClaudeError(Changed);
            if (request.Continues && _open is not { Cut: true }) throw new ClaudeError(CodexAppServerBackend.NothingToContinue);
            await RunAsync(request, turn, () =>
            {
                if (turn.Sent) return;
                turn.Sent = true;
                SendFinished?.Invoke(true, request.Text, "");
                ResponseChanged?.Invoke("Waiting for the reply…", "");
            });
            EndTurn(request, turn, null);
        }
        catch (OperationCanceledException) { EndTurn(request, turn, "Stopped"); }
        catch (Exception error)
        {
            var failure = ErrorText(error);
            // No word from Claude Code itself: something ended the process.
            var cut = error is ClaudeError && failure == ClaudeCli.Failed && _problem.Length == 0 && turn.Sent;
            EndTurn(request, turn, error is ClaudeError && failure == ClaudeCli.Failed && _problem.Length > 0 ? Short(_problem) : failure, cut);
        }
    }

    private static string Short(string problem) => problem.Length > 300 ? problem[..299] + "…" : problem;

    // What Claude Code said about the end of the last process.
    private string _problem = "";

    /// <summary>The reply is over. Its process can go on. This comes from the worker, or from the reader of a process that has work in the background.</summary>
    /// <param name="cut">Something ended the reply, and nobody knows why.</param>
    private void EndTurn(ChatRequest? request, Turn turn, string? failure, bool cut = false)
    {
        lock (_gate)
        {
            if (turn.Over) return;
            (turn.Over, turn.Input) = (true, null);
        }
        if (failure == null)
        {
            if (_wanted is { Id.Length: > 0 } wanted && !_answeredWith.StartsWith(wanted.Id, StringComparison.Ordinal) && !wanted.Id.StartsWith(_answeredWith, StringComparison.Ordinal))
            {
                Log.Warning($"Claude Code answered with model={_answeredWith} instead of model={wanted.Id}.");
                Notice?.Invoke(OtherModel);
            }
            if (_answeredWith.Length > 0) _used = _answeredWith;
        }
        (_presentation, _reply) = (null, null);
        if (!_shutdown.IsCancellationRequested) SetOpen(!turn.Sent ? turn.Before : cut && _open is { } open ? open with { Cut = true } : null);
        lock (_gate) _turn = null;
        if (!turn.Sent) SendFinished?.Invoke(false, request?.Text ?? "", failure ?? ClaudeCli.Failed);
        else ResponseFinished?.Invoke(failure == null, failure ?? "");
        ShowModel();
        // It was cut off just now, or the message meant to continue it was not sent.
        if (_open is { Cut: true } && !_shutdown.IsCancellationRequested) Report(RecoveredReply.Interrupted);
        turn.Ended.TrySetResult();
    }

    private string _answeredWith = "";

    /// <summary>What a process told about the chat so far.</summary>
    private void Note(ClaudeTurn? reader)
    {
        if (reader == null) return;
        if (reader.Context > 0) _context = reader.Context;
        if (reader.CacheLasts is { } lasts) CacheLasts = lasts;
        (_answeredWith, _problem) = (reader.Model, reader.Problem);
    }

    private async Task RunAsync(ChatRequest request, Turn turn, Action sent)
    {
        var token = turn.Stop.Token;
        token.ThrowIfCancellationRequested();
        var exe = _find() ?? throw new ClaudeError(ClaudeCli.Missing);
        if (_account != null && !ClaudeAccounts.Exists(_account)) throw new ClaudeError(ClaudeAccounts.Missing(_account.App));
        _wanted = await ModelRunAsync(token);
        if (_live is { } still)
        {
            if (await JoinAsync(request, turn, still, sent)) return;
            // It is about to end. Only then can another process continue the chat.
            await LeaveAsync(null);
            token.ThrowIfCancellationRequested();
        }
        var id = _conversation ?? Guid.NewGuid().ToString();
        string? copy = null;
        if (_conversation != null)
        {
            if (!List().Any(s => s.Id == id)) throw new ClaudeError(Gone);
            if (_sessions.Live(id) is { } live)
            {
                if (!live.Idle) throw new ClaudeError(Busy);
                // A program that would not see what Skyreach adds to the chat it has open would overwrite it with its own next message.
                if (!live.Rereads) copy = Guid.NewGuid().ToString();
            }
        }
        var title = _title.Length > 0 ? _title : ClaudeSessions.Preview(request.Title);
        Attach(await ToolsAsync());
        var process = new Live(copy ?? id, _wanted, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
        lock (_gate)
        {
            if (token.IsCancellationRequested) process.Stop.Cancel();
            _live = process;
        }
        var newTitle = _conversation == null ? title : null;
        process.Ended = HoldAsync(process, () => WithCommandAsync(exe, id, newTitle, copy, process.Run, async command =>
        {
            var chat = process.Chat;
            var message = Guid.NewGuid().ToString();
            // A second try needs an open input. Messages that were added before it are told that they did not join.
            var input = turn.Input is { Open: true } first ? first : new();
            turn.Input = process.Input = input;
            var reader = process.Reader = new ClaudeTurn(chat, this, message);
            process.Started = () =>
            {
                // From here on the chat exists, even if the reply is stopped.
                if (copy != null)
                {
                    Log.Info("Another program has the chat open. Skyreach continues in a copy of it.");
                    Notice?.Invoke(CodexAppServerBackend.Copied);
                }
                if (_conversation != chat)
                {
                    _conversation = chat;
                    ChatOpened?.Invoke(chat);
                }
                if (_title.Length == 0) ConversationTitleChanged?.Invoke(request.SessionId, _title = title);
                sent();
            };
            _scope = new(request.FreeMic);
            Expect(request);
            process.Replying = true;
            // Saved first. After a crash, the ID tells whether Claude Code got the message.
            SetOpen(new OpenReply(chat, message, RanHere: true, Report: request.Report));
            Log.Info($"Claude Code reply new={command.ArgumentList.Contains("--name")} copy={copy != null} model={process.Run?.Label ?? "default"} tools={_attached != null}");
            await _run(command, ClaudeCli.Input(request, message), input, reader.Accept, process.Stop.Token);
        }, process.Stop.Token));
        await Task.WhenAny(turn.Ended.Task, process.Ended);
        if (!turn.Over && process.Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    // A process that goes on after its reply, because something runs in the background

    /// <summary>One process of Claude Code. Its reader changes the state.</summary>
    private sealed class Live(string chat, ModelRun? run, CancellationTokenSource stop)
    {
        public readonly string Chat = chat;
        public readonly CancellationTokenSource Stop = stop;
        public ModelRun? Run = run;
        public volatile ClaudeInput? Input;
        public volatile ClaudeTurn? Reader;
        public Action? Started;
        /// <summary>Never fails. See <see cref="Error"/>.</summary>
        public Task Ended = Task.CompletedTask;
        public volatile Exception? Error;
        /// <summary>It writes the reply to a message. <see cref="Own"/>: it writes by itself. <see cref="Expects"/>: it will probably do so in a moment.</summary>
        public volatile bool Replying, Own, Expects;
        public volatile bool Interrupted, Leaving;
        public volatile TaskCompletionSource<bool>? Compacting;
        public int Compactions;
        /// <summary>Its answer is complete, and it still waits for the end of the process.</summary>
        public Turn? Answered;
        /// <summary>Whatever happens makes an earlier plan to close it void.</summary>
        public int Moves;
        /// <summary>What the overlay was told.</summary>
        public bool Shown;
        /// <summary>Ending the process now would lose something other than a reply.</summary>
        public bool Works => Reader is { Background: > 0 } || Own || Expects;
    }

    private volatile Live? _live;
    /// <summary>How long a process without work waits for another message, or for Claude's word about what has just ended.</summary>
    internal static TimeSpan Linger = TimeSpan.FromSeconds(5);
    internal static TimeSpan InterruptWithin = TimeSpan.FromSeconds(10);

    public bool WorksInBackground { get { lock (_gate) return _live is { Works: true }; } }
    public event Action? BackgroundChanged;
    public event Action? BackgroundStopped;
    public event Action<ChatMessage, string>? LateAnswer;

    private void ShowBackground(Live live)
    {
        lock (_gate)
        {
            var works = live.Works && _live == live;
            if (live.Shown == works) return;
            live.Shown = works;
        }
        BackgroundChanged?.Invoke();
    }

    private async Task HoldAsync(Live live, Func<Task> run)
    {
        try { await run(); }
        catch (Exception error) { live.Error = error; }
        Detach();
        Note(live.Reader);
        bool lost;
        lock (_gate)
        {
            lost = live.Works && !live.Leaving && !_shutdown.IsCancellationRequested;
            if (_live == live) _live = null;
            // Otherwise this can come from within the cancelling.
            if (!live.Stop.IsCancellationRequested) live.Stop.Dispose();
        }
        live.Compacting?.TrySetResult(false);
        ShowBackground(live);
        if (!lost) return;
        Log.Info("The work of Claude Code in the background ended with its process.");
        BackgroundStopped?.Invoke();
    }

    /// <summary>End the process, unless it belongs to the chat that stays open. True when that ended work in the background.</summary>
    private async Task<bool> LeaveAsync(string? stays)
    {
        if (_live is not { } live || live.Chat == stays) return false;
        bool works;
        lock (_gate)
        {
            works = live.Works;
            if (_live == live)
            {
                live.Leaving = true;
                if (works) live.Stop.Cancel();
                else live.Input?.Close();
            }
        }
        await live.Ended;
        return works;
    }

    /// <summary>Give the message to the process that still runs. False when that takes no more, and then it certainly does not have it.</summary>
    private async Task<bool> JoinAsync(ChatRequest request, Turn turn, Live live, Action sent)
    {
        var id = Guid.NewGuid().ToString();
        if (live.Input is not { Open: true } input) return false;
        // Nothing can join a message that Claude does not have yet.
        var early = turn.Input;
        turn.Input = null;
        early?.Settle();
        SetOpen(new OpenReply(live.Chat, id, RanHere: true, Report: request.Report));
        ClaudeInput.Message? message;
        lock (_gate)
        {
            live.Moves++;
            if ((live.Run?.Model, live.Run?.Effort) != (_wanted?.Model, _wanted?.Effort))
            {
                input.TryControl(new { subtype = "set_model", model = _wanted is { Model.Length: > 0 } run ? run.Model : "default" });
                input.TryControl(new { subtype = "apply_flag_settings", settings = new { effortLevel = _wanted is { Effort.Length: > 0 } level ? level.Effort : null } });
                live.Run = _wanted;
            }
            message = input.TryAdd(id, request, state =>
            {
                if (state is Delivery.Queued or Delivery.Active) sent();
                if (state == Delivery.Active) Begin(live, turn, request);
            });
        }
        if (message == null) return false;
        if (_attached is { } tools) Offer(tools);
        Log.Info($"Claude Code reply in the process with work in the background, model={_wanted?.Label ?? "default"}");
        await Task.WhenAny(turn.Ended.Task, live.Ended);
        if (turn.Over) return true;
        if (message.State == Delivery.NotSent && live.Error is not OperationCanceledException) return false;
        if (live.Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        throw new ClaudeError(ClaudeCli.Failed);
    }

    /// <summary>What comes from here on answers this message. Until now it was something else.</summary>
    private void Begin(Live live, Turn turn, ChatRequest request)
    {
        if (live.Own) FinishOwn(live);
        live.Reader!.Restart();
        _scope = new(request.FreeMic);
        Expect(request);
        lock (_gate)
        {
            live.Moves++;
            (live.Replying, live.Expects, live.Interrupted) = (true, false, false);
            if (!turn.Over) turn.Input = live.Input;
        }
        ShowBackground(live);
    }

    /// <summary>Claude writes by itself. Nothing of it is shown before it is complete, because the user may already have sent the next message.</summary>
    private void BeginOwn(Live live)
    {
        (live.Own, live.Expects) = (true, false);
        _scope = new(freeMic: false);
        Expect(null);
        ShowBackground(live);
    }

    private ChatMessage? _late;
    private string _lateSpeech = "";

    private void FinishOwn(Live live, string problem = "")
    {
        if (problem.Length == 0) FinishAnswer();
        (_presentation, _reply, live.Own) = (null, null, false);
        var (late, speech) = (_late, _lateSpeech);
        (_late, _lateSpeech) = (null, "");
        Note(live.Reader);
        if (late == null && problem.Length > 0) late = new ChatMessage("assistant", Short(problem));
        if (late == null) return;
        Log.Info("Claude Code answered by itself about its work in the background.");
        LateAnswer?.Invoke(late, speech);
    }

    /// <summary>The process has nothing to write now. Without work in the background, it ends after a moment.</summary>
    private void Rest(Live live)
    {
        ShowBackground(live);
        int moves;
        lock (_gate) moves = ++live.Moves;
        if (live.Reader is { Background: > 0 }) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(Linger);
            lock (_gate)
            {
                if (_live != live || live.Moves != moves) return;
                live.Expects = false;
                live.Input?.Close();
            }
            ShowBackground(live);
        });
    }

    public bool TryInterruptReply()
    {
        Turn turn;
        lock (_gate)
        {
            if (_turn is not { Over: false } running || _live is not { Replying: true, Reader.Background: > 0 } live || live.Input?.TryControl(new { subtype = "interrupt" }) != true) return false;
            (live.Interrupted, turn) = (true, running);
        }
        _ = Task.Run(async () =>
        {
            await Task.WhenAny(turn.Ended.Task, Task.Delay(InterruptWithin));
            lock (_gate) if (!turn.Over && _turn == turn) _live?.Stop.Cancel();
        });
        return true;
    }

    /// <summary>Another process cannot shorten a chat that one has open.</summary>
    private async Task<bool> CompactLiveAsync(Live live, CancellationToken token)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (live.Own || live.Expects || live.Compacting != null || live.Input == null) return false;
            live.Moves++;
            if (live.Input.TryAdd("/compact", state =>
            {
                if (state == Delivery.Active) (live.Compactions, live.Compacting) = (live.Reader!.Compactions, done);
                else if (state is Delivery.NotSent or Delivery.Unconfirmed) done.TrySetResult(false);
            }) == null) return false;
        }
        return await done.Task.WaitAsync(token);
    }

    /// <summary>Runs one process of the chat with the tools and instructions of now.</summary>
    private async Task WithCommandAsync(string exe, string id, string? newTitle, string? copy, ModelRun? model, Func<ProcessStartInfo, Task> run, CancellationToken token)
    {
        var tools = _attached;
        Directory.CreateDirectory(_folder);
        var instructions = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.md");
        try
        {
            var text = tools?.Instructions(OpeningPrompt, AccountName) ?? OpeningPrompt?.Trim() ?? "";
            try { if (text.Length > 0) await File.WriteAllTextAsync(instructions, text, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new ClaudeError(CannotWrite); }
            ProcessStartInfo Command()
            {
                var command = ClaudeCli.ChatCommand(exe, _folder, id, newTitle, copy, model, tools?.ClaudeConfig() ?? "", text.Length > 0 ? instructions : "", WithoutTools(),
                    _ownLimit ? 0 : ChatLength.ClaudeLimit(CompactAt), _account);
                tools?.BindProcess(command);
                return command;
            }
            try { await run(Command()); }
            // It ended before it read the message. Without the option, it may still be new enough for everything else.
            catch (ClaudeError error) when (error.Message == ClaudeCli.TooOld && !_ownLimit)
            {
                _ownLimit = true;
                Log.Info("This Claude Code has no option for the length of a chat.");
                await run(Command());
            }
        }
        finally
        {
            try { File.Delete(instructions); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not delete a temporary file ({error.GetType().Name})."); }
        }
    }

    /// <summary>Start with an empty answer to a message.</summary>
    /// <param name="request">Null for an answer to no message. It is only collected.</param>
    private void Expect(ChatRequest? request)
    {
        var own = request == null;
        Action<string, bool> voice = own ? (text, final) => { if (final) _lateSpeech = text; } : (text, final) => LocalVoiceUpdated?.Invoke(text, final);
        _canSpeakEarly = !own;
        _answered = false;
        _written.Clear();
        (_presentation, _reply) = (null, null);
        if (_attached is not { PresentationEnabled: true } tools)
        {
            _reply = new CodexReply(voice);
            return;
        }
        tools.CanIgnore = request is { FreeMic: true };
        // An answer to no message may do what the message before it could.
        if (request != null) tools.IsReport = request.Report;
        _presentation = new CodexPresentation(own ? reply => _late = reply : Display, voice, value => { if (!own) Progress?.Invoke(value); }, value => Notice?.Invoke(value), null,
            line => { _canSpeakEarly = false; if (!own) SpeechLineReady?.Invoke(line, true); },
            (tool, value) => ProactiveRequested?.Invoke(tool, value), () => UtteranceIgnored?.Invoke(), _scope, message => { if (!own) InterimReply?.Invoke(message); },
            (id, words) => VoiceCorrected?.Invoke(id, words));
    }

    /// <summary>
    /// Add a message to the reply that is running. False when it certainly did not join. Without a receipt it counts as added, because
    /// sending it again could do the work twice.
    /// </summary>
    public async Task<bool> SteerAsync(ChatRequest request)
    {
        if (request.SessionId != _sessionId || request.OggOpus != null) return false;
        var told = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The receipts come in order with the rows of the reply.
        var id = Guid.NewGuid().ToString();
        ClaudeInput.Message? message;
        // Together with the check that the reply still takes messages: see Completed.
        lock (_gate) message = _turn?.Input?.TryAdd(id, request, state =>
        {
            if (state == Delivery.NotSent) told.TrySetResult(false);
            else if (state == Delivery.Unconfirmed)
            {
                Log.Warning("Claude Code did not confirm a message that was added to the reply.");
                told.TrySetResult(true);
            }
            else if (!told.Task.IsCompleted)
            {
                // The answer before may be complete, although its turn has not ended.
                if (_answered) FinishAnswer(last: false);
                _live?.Reader?.Restart();
                AnswerRestarted?.Invoke(request);
                _scope.Join(request.FreeMic);
                Expect(request);
                if (_open is { } open) SetOpen(open with { ClientId = id, Report = false });
                // The user has spoken, so the chat may act again.
                if (_attached is { } tools) tools.IsReport = false;
                told.TrySetResult(true);
            }
            else if (state == Delivery.Active) _live?.Reader?.Taken();
        });
        if (message == null) return false;
        var added = await told.Task;
        Log.Info($"Added a message to the running Claude Code reply: {added}");
        return added;
    }

    // What the turn reports

    public event Action<string, ApiUsage, string?>? UsageReported;
    void IClaudeListener.ReportUsage(string chat, ApiUsage usage, string? key) => UsageReported?.Invoke(chat, usage, key);
    public event Action<string>? ContextCompacted;
    void IClaudeListener.Compacted(string chat) => ContextCompacted?.Invoke(chat);

    void IClaudeListener.Started(JsonElement init)
    {
        var server = init.Items("mcp_servers").FirstOrDefault(s => s.Str("name") == "skyreach").Str("status");
        if (_attached != null && server is ("" or "failed" or "disabled" or "needs-auth"))
        {
            Log.Warning($"Claude Code did not connect to Skyreach's tools ({server}).");
            Notice?.Invoke(NotToldTools);
        }
        if (_live is not { } live) return;
        live.Started?.Invoke();
        live.Started = null;
    }

    private bool WritesByItself => _live is { Own: true };

    void IClaudeListener.Writing(string markdown)
    {
        if (WritesByItself) return;
        if (_presentation != null) _presentation.Preview(markdown);
        else Publish(markdown, streaming: true);
    }

    void IClaudeListener.Early(string markdown, bool begun)
    {
        if (WritesByItself) return;
        if (_canSpeakEarly && !begun && !_scope.KeepsEarlyTextSilent && CodexReply.ForSpeech(markdown) is { Length: > 0 } speech) SpeechLineReady?.Invoke(speech, false);
        if (_presentation != null)
        {
            _presentation.Preview(markdown, complete: true);
            return;
        }
        Publish(markdown, streaming: true);
        _written.Add(markdown);
    }

    void IClaudeListener.Answer(string markdown)
    {
        _canSpeakEarly = false;
        _answered = true;
        if (_presentation != null)
        {
            _written.Add(markdown);
            _presentation.Update(string.Join("\n\n", _written));
            return;
        }
        Publish(markdown, streaming: false);
        _written.Add(markdown);
    }

    void IClaudeListener.Completed()
    {
        if (_live is not { Input: { } input } live) return;
        if (live.Compacting is { } compacting)
        {
            Note(live.Reader);
            live.Compacting = null;
            Rest(live);
            compacting.TrySetResult(live.Reader!.Compactions > live.Compactions);
            return;
        }
        if (!live.Replying)
        {
            if (live.Own) FinishOwn(live);
            Rest(live);
            return;
        }
        Turn? turn;
        lock (_gate)
        {
            turn = _turn;
            // From here on, a message waits for the end of the process, or begins a reply of its own when there is work in the background.
            // One that was written before still gets its answer.
            input.Finish();
            if (input.Waiting) return;
            if (turn != null) turn.Input = null;
        }
        FinishAnswer();
        EndReply(live, turn, null);
    }

    /// <summary>With work in the background, the reply is over before its process is.</summary>
    private void EndReply(Live live, Turn? turn, string? failure)
    {
        live.Replying = false;
        if (live.Input is not { Lingers: true })
        {
            live.Answered = turn;
            return;
        }
        Note(live.Reader);
        if (turn != null) EndTurn(null, turn, failure);
        Rest(live);
    }

    void IClaudeListener.Failed(string problem)
    {
        if (_live is not { } live) return;
        if (live.Compacting is { } compacting)
        {
            live.Compacting = null;
            Rest(live);
            compacting.TrySetResult(false);
        }
        else if (live.Replying)
        {
            Turn? turn;
            lock (_gate) turn = _turn;
            EndReply(live, turn, live.Interrupted ? "Stopped" : problem.Length > 0 ? Short(problem) : ClaudeCli.Failed);
        }
        else
        {
            if (live.Own) FinishOwn(live, problem.Length > 0 ? problem : ClaudeCli.Failed);
            Rest(live);
        }
    }

    void IClaudeListener.BackgroundChanged()
    {
        if (_live is not { Input: { } input, Reader: { } reader } live) return;
        if (reader.Background > 0)
        {
            input.Lingers = true;
            live.Expects = false;
        }
        // Claude is told that something has ended, and usually says something about it.
        else if (live is { Replying: false, Own: false, Compacting: null })
        {
            live.Expects = true;
            Rest(live);
        }
        ShowBackground(live);
    }

    void IClaudeListener.Begins()
    {
        lock (_gate) if (_live is { } live) live.Moves++;
    }

    void IClaudeListener.Resumed()
    {
        if (_live is not { Replying: false, Compacting: null } live) return;
        if (live.Answered is { } turn)
        {
            live.Answered = null;
            Note(live.Reader);
            EndTurn(null, turn, null);
        }
        BeginOwn(live);
    }

    private void FinishAnswer(bool last = true)
    {
        _presentation?.Finish(last);
        _reply?.Finish();
        _answered = false;
    }

    void IClaudeListener.Worked(string callId) => _scope.Work(callId);

    void IClaudeListener.Output(string callId, string tool, string text) => _presentation?.Accept(callId, tool, text);

    private void Publish(string markdown, bool streaming)
    {
        if (_reply != null) Display(_reply.Update(string.Join("\n\n", _written.Append(markdown)), streaming));
    }

    private void Display(ChatMessage reply)
    {
        ResponseChanged?.Invoke("", reply.Text);
        ResponseHtmlChanged?.Invoke(reply.Html, []);
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        if (_worker != null) await _worker;
        // It ends with the token. Nothing of it may outlive Skyreach.
        if (_live is { } live) await live.Ended;
        if (_output != null) await _output.DisposeAsync();
        _shutdown.Dispose();
    }
}
