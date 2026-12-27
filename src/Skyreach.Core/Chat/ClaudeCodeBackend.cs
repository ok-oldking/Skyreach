using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

/// <summary>
/// Skyreach's main chat with the Claude Code command line. Each message runs in a process of its own, which continues the saved chat, works
/// without approvals, and gets Skyreach's tools. It only uses chats in Skyreach's own folder.
/// </summary>
public sealed class ClaudeCodeBackend : ILocalChatBackend, IModelChoiceChat, ISteeringChat, IRecoveringChat, IEarlySpeechChat, IInterimReplyChat, IToolChat,
    IProactiveChat, IReviewingChat, ICompactingChat, IClaudeListener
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
    private readonly Func<string?> _find;
    private readonly RunTurn _run;
    private readonly string _folder;
    private Task? _worker;
    private volatile string? _sessionId;
    // The saved chat, or null for a draft. Only the worker uses these.
    private string? _conversation;
    private string _title = "";

    public ClaudeCodeBackend() : this(ClaudeSessions.Local(), ClaudeCli.Find) { }
    internal ClaudeCodeBackend(ClaudeSessions sessions, Func<string?> find, RunTurn? run = null, string? folder = null) =>
        (_sessions, _find, _run, _folder, _compaction) = (sessions, find, run ?? ClaudeCli.FollowAsync, folder ?? LocalProjects.DefaultFolder, new(_gate, () => _turn != null, _shutdown.Token));

    public string ProviderId => Id;
    public string DisplayName(string providerId) => Name;
    public ChatProject SkyreachProject() => new(_folder, ChatProject.ManagedName, Name);
    public bool IsConnecting { get; private set; } = true;
    /// <summary>A reply runs in a child process, so it never outlives Skyreach.</summary>
    public bool OwnsRunningTask { get { lock (_gate) return _turn is { Follows: false }; } }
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

    private static string ErrorText(Exception error)
    {
        if (error is ClaudeError) return error.Message;
        Log.Warning($"Claude Code request failed ({error.GetType().Name}).");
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
        StatusChanged?.Invoke("Connecting to Claude Code…");
        if (_find() == null) throw new ClaudeError(ClaudeCli.Missing);
        if (first && !_readOpen && RecoveryFile != null)
            _open = SavedFile.Read<OpenReply>(RecoveryFile) is { Thread.Length: > 0, ClientId.Length: > 0 } saved ? saved : null;
        _readOpen = true;
        var chats = List();
        ClaudeSession? Saved(string? id) => string.IsNullOrEmpty(id) ? null : chats.FirstOrDefault(c => c.Id == id);
        // The chat of the open message can be newer than the saved one, such as a copy made just before a crash.
        var chat = Saved(_open?.Thread) ?? Saved(_conversation ?? (first ? RestoreChat : null));
        if (_open is { } open) await ReopenAsync(chat, open);
        else Show(chat);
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
        var label = $"{Name} · {project.Name}";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(session, Id, history, label, chat?.Title, project));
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

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(() =>
    {
        if (_sessionId != sessionId) return Task.CompletedTask;
        Show(List().FirstOrDefault(s => s.Id == chat.Target) ?? throw new ClaudeError(Changed));
        SetOpen(null);
        return Task.CompletedTask;
    });

    /// <summary>A new chat is only a draft. Claude Code knows it from its first message on.</summary>
    public void OpenChat(string providerId) => Enqueue(() =>
    {
        Show(null);
        SetOpen(null);
        return Task.CompletedTask;
    });

    // Models

    // Null when the user never chose. The settings keep it.
    public string InitiatingModel => _reader?.Model is { Length: > 0 } current ? current : _wanted?.Id ?? _used;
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
            throw new ClaudeError(error.Message == ClaudeCli.Missing ? error.Message : ModelsUnread);
        }
        if (choice.Model.Length > 0 && models.Find(choice.Model) == null) throw new ClaudeError(ModelGone);
        if (choice.Effort.Length > 0 && models.Efforts(choice.Model)?.Contains(choice.Effort) != true) throw new ClaudeError(CodexAppServerBackend.LevelUnfit);
        return models.Resolve(choice, Name);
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
    public event Action<string>? Notice;
    public event Action? UtteranceIgnored;
    public Func<string>? ProactiveState { get; set; }
    public Func<string, string?>? WatchProblem { get; set; }
    public event Action<string, string>? ProactiveRequested;
    public IWindowObserver CreateObserver(string folder) => new ClaudeObserver();
    public IPrivateModel CreatePrivateModel(string folder) => new ClaudeObserver();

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
        host.Desktop = Desktop;
        if (Desktop == null) host.Desktop = null; // Taken away meanwhile.
        host.Agents = Agents;
        if (Agents == null) host.Agents = null;
        host.Snapshots = Snapshots;
        host.History = History;
        host.App = App;
        host.Operating += OnOperating;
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
    private IReadOnlyCollection<string> WithoutTools() => _attached?.Desktop == null ? []
        : _sessions.ServersThatControlThePc().Concat(["ok-use", "computer-use"]).Distinct()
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
            lock (_gate) _turn = following = new(CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token), null, Follows: true);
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

    /// <param name="Input">Takes further messages, except when Skyreach only follows a reply.</param>
    private sealed record Turn(CancellationTokenSource Stop, ClaudeInput? Input, bool Follows = false);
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

    public Task<bool> CompactAsync() => _compaction.StartAsync(_queue.Writer.TryWrite, async token =>
    {
        if (_conversation is not { } chat || _open != null || _find() is not { } exe) return false;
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

    // The turn that is running. The reader of its process and the worker never run at the same time.
    private ClaudeTurn? _reader;
    private CodexPresentation? _presentation;
    private ReplyScope _scope = new(freeMic: false);
    private CodexReply? _reply;
    private readonly List<string> _written = [];
    private ModelRun? _wanted;
    private Action? _started;
    private bool _canSpeakEarly;
    private bool _answered;

    public event Action<string, bool>? SpeechLineReady;
    public bool SeparatesEarlyMessages => _presentation != null;
    public bool ShowsEarlyMessage => _presentation?.IsPreview == true;
    public event Action<ChatMessage>? InterimReply;
    public event Action? AnswerRestarted;

    private async Task SendAsync(ChatRequest request, Turn turn)
    {
        var sent = false;
        string? failure = null;
        var before = _open;
        var cut = false;
        try
        {
            if (request.SessionId != _sessionId || request.OggOpus != null) throw new ClaudeError(Changed);
            if (request.Continues && _open is not { Cut: true }) throw new ClaudeError(CodexAppServerBackend.NothingToContinue);
            await RunAsync(request, turn, () =>
            {
                sent = true;
                SendFinished?.Invoke(true, request.Text, "");
                ResponseChanged?.Invoke("Waiting for the reply…", "");
            });
            if (_reader is { } reader && _wanted is { Id.Length: > 0 } wanted && !reader.Model.StartsWith(wanted.Id, StringComparison.Ordinal)
                && !wanted.Id.StartsWith(reader.Model, StringComparison.Ordinal))
            {
                Log.Warning($"Claude Code answered with model={reader.Model} instead of model={wanted.Id}.");
                Notice?.Invoke(OtherModel);
            }
            if (_reader?.Model is { Length: > 0 } used) _used = used;
        }
        catch (OperationCanceledException) { failure = "Stopped"; }
        catch (Exception error)
        {
            failure = ErrorText(error);
            if (error is ClaudeError && failure == ClaudeCli.Failed)
            {
                if (_reader?.Problem is { Length: > 0 } problem) failure = problem.Length > 300 ? problem[..299] + "…" : problem;
                // No word from Claude Code itself: something ended the process.
                else cut = sent;
            }
        }
        Detach();
        if (_reader is { Context: > 0 } read) _context = read.Context;
        if (_reader?.CacheLasts is { } lasts) CacheLasts = lasts;
        (_presentation, _reply, _reader, _started) = (null, null, null, null);
        if (!_shutdown.IsCancellationRequested) SetOpen(!sent ? before : cut && _open is { } open ? open with { Cut = true } : null);
        lock (_gate) _turn = null;
        if (!sent) SendFinished?.Invoke(false, request.Text, failure ?? ClaudeCli.Failed);
        else ResponseFinished?.Invoke(failure == null, failure ?? "");
        ShowModel();
        // It was cut off just now, or the message meant to continue it was not sent.
        if (_open is { Cut: true } && !_shutdown.IsCancellationRequested) Report(RecoveredReply.Interrupted);
    }

    private async Task RunAsync(ChatRequest request, Turn turn, Action sent)
    {
        var token = turn.Stop.Token;
        token.ThrowIfCancellationRequested();
        var exe = _find() ?? throw new ClaudeError(ClaudeCli.Missing);
        _wanted = await ModelRunAsync(token);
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
        await WithCommandAsync(exe, id, _conversation == null ? title : null, copy, _wanted, async command =>
        {
            var chat = copy ?? id;
            var message = Guid.NewGuid().ToString();
            var reader = _reader = new ClaudeTurn(chat, this, message);
            _started = () =>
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
            // Saved first. After a crash, the ID tells whether Claude Code got the message.
            SetOpen(new OpenReply(chat, message, RanHere: true, Report: request.Report));
            Log.Info($"Claude Code reply new={command.ArgumentList.Contains("--name")} copy={copy != null} model={_wanted?.Label ?? "default"} tools={_attached != null}");
            await _run(command, ClaudeCli.Input(request, message), turn.Input!, reader.Accept, token);
        }, token);
    }

    /// <summary>Runs one process of the chat with the tools and instructions of now.</summary>
    private async Task WithCommandAsync(string exe, string id, string? newTitle, string? copy, ModelRun? model, Func<ProcessStartInfo, Task> run, CancellationToken token)
    {
        var tools = _attached;
        Directory.CreateDirectory(_folder);
        var instructions = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.md");
        try
        {
            var text = tools?.Instructions(OpeningPrompt, Name) ?? OpeningPrompt?.Trim() ?? "";
            try { if (text.Length > 0) await File.WriteAllTextAsync(instructions, text, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new ClaudeError(CannotWrite); }
            ProcessStartInfo Command()
            {
                var command = ClaudeCli.ChatCommand(exe, _folder, id, newTitle, copy, model, tools?.ClaudeConfig() ?? "", text.Length > 0 ? instructions : "", WithoutTools(),
                    _ownLimit ? 0 : ChatLength.ClaudeLimit(CompactAt));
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
    private void Expect(ChatRequest request)
    {
        _canSpeakEarly = true;
        _answered = false;
        _written.Clear();
        (_presentation, _reply) = (null, null);
        if (_attached is not { PresentationEnabled: true } tools)
        {
            _reply = new CodexReply(LocalVoiceUpdated);
            return;
        }
        (tools.CanIgnore, tools.IsReport) = (request.FreeMic, request.Report);
        _presentation = new CodexPresentation(Display, LocalVoiceUpdated, value => Progress?.Invoke(value), value => Notice?.Invoke(value), null,
            line => { _canSpeakEarly = false; SpeechLineReady?.Invoke(line, true); },
            (tool, value) => ProactiveRequested?.Invoke(tool, value), () => UtteranceIgnored?.Invoke(), _scope, message => InterimReply?.Invoke(message));
    }

    /// <summary>
    /// Add a message to the reply that is running. False when it certainly did not join. Without a receipt it counts as added, because
    /// sending it again could do the work twice.
    /// </summary>
    public async Task<bool> SteerAsync(ChatRequest request)
    {
        Turn? turn;
        lock (_gate) turn = _turn;
        if (turn?.Input is not { } input || request.SessionId != _sessionId || request.OggOpus != null) return false;
        var told = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The receipts come in order with the rows of the reply.
        var id = Guid.NewGuid().ToString();
        var message = input.TryAdd(id, request, state =>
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
                _reader?.Restart();
                AnswerRestarted?.Invoke();
                _scope.Join(request.FreeMic);
                Expect(request);
                if (_open is { } open) SetOpen(open with { ClientId = id, Report = false });
                // The user has spoken, so the chat may act again.
                if (_attached is { } tools) tools.IsReport = false;
                told.TrySetResult(true);
            }
        });
        if (message == null) return false;
        var added = await told.Task;
        Log.Info($"Added a message to the running Claude Code reply: {added}");
        return added;
    }

    // What the turn reports

    void IClaudeListener.Started(JsonElement init)
    {
        var server = init.Items("mcp_servers").FirstOrDefault(s => s.Str("name") == "skyreach").Str("status");
        if (_attached != null && server is ("" or "failed" or "disabled" or "needs-auth"))
        {
            Log.Warning($"Claude Code did not connect to Skyreach's tools ({server}).");
            Notice?.Invoke(NotToldTools);
        }
        _started?.Invoke();
        _started = null;
    }

    void IClaudeListener.Writing(string markdown)
    {
        if (_presentation != null) _presentation.Preview(markdown);
        else Publish(markdown, streaming: true);
    }

    void IClaudeListener.Early(string markdown)
    {
        if (_canSpeakEarly && !_scope.KeepsEarlyTextSilent && CodexReply.ForSpeech(markdown) is { Length: > 0 } speech) SpeechLineReady?.Invoke(speech, false);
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
        // From here on, a message waits for the end of the process. One that was written before still gets its answer.
        ClaudeInput? input;
        lock (_gate) input = _turn?.Input;
        input?.Close();
        if (input is not { Waiting: true }) FinishAnswer();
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
        if (_output != null) await _output.DisposeAsync();
        _shutdown.Dispose();
    }
}
