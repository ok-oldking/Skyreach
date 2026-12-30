using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>
/// Skyreach's main chat with Antigravity's command line program (agy). One "agy acp" process stays ready for the open chat, because it needs
/// seconds to start. It works without approvals, and gets Skyreach's tools. Skyreach only uses chats in its own folder.
/// </summary>
public sealed class AntigravityBackend : ILocalChatBackend, IVoiceCorrections, IModelChoiceChat, ISteeringChat, IRecoveringChat, IAudioChat, IEarlySpeechChat, IInterimReplyChat, IToolChat,
    IProactiveChat, IReviewingChat, ICompactingChat, IAntigravityListener
{
    public const string Id = "antigravity";
    internal const string Name = "Antigravity";
    public const string Busy = "Antigravity is busy in this chat. Wait for the reply to finish.";
    internal const string Missing = "Antigravity's command line program (agy) is not installed. Install it as https://antigravity.google/docs/getting-started describes, sign in with \"agy login\", then reconnect.";
    internal const string SignedOut = "Antigravity's command line program (agy) is not signed in. Sign in with \"agy login\", then reconnect.";
    internal const string TooOld = "The installed Antigravity command line program (agy) does not start for Skyreach. Update it with \"agy update\", then reconnect.";
    internal const string Failed = "Antigravity could not finish the reply.";
    internal const string NoAnswer = "Antigravity ended the reply without an answer.";
    internal const string Changed = "The chat changed. Check the conversation before retrying.";
    internal const string Gone = "Antigravity no longer has this chat.";
    internal const string ModelsUnread = "Could not check the chosen model with Antigravity, so nothing was sent. Try again, or choose Default under Model.";
    internal const string ModelGone = "Antigravity does not offer the chosen model now, so nothing was sent. Choose another one under Model.";
    internal const string Deaf = "This Antigravity model cannot hear recordings. Choose a Gemini model or switch to Sherpa in Settings → Recording.";
    internal const string BadRecording = "Antigravity could not read the recording. Skyreach goes on in a new session. Please say it again.";
    internal const string RefusedAction = "Antigravity did not run something, because a rule in its settings asks for your approval. Change that rule, or continue this chat in a terminal with agy.";

    internal delegate Task<IAcp> Connect(string folder, CancellationToken token);

    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly IAntigravityChats _chats;
    private readonly Func<string?> _find;
    private readonly Connect _connect;
    private readonly string _folder;
    private Task? _worker;
    private volatile string? _sessionId;
    // The saved chat, or null for a draft. Only the worker uses these.
    private string? _conversation;
    private string _title = "";

    public AntigravityBackend() : this(AntigravityChats.Local(), AntigravityCli.Find, AntigravityCli.StartAsync) { }
    internal AntigravityBackend(IAntigravityChats chats, Func<string?> find, Connect connect, string? folder = null) =>
        (_chats, _find, _connect, _folder, _compaction) = (chats, find, connect, folder ?? LocalProjects.AntigravityFolder, new(_gate, () => _turn != null, _shutdown.Token));

    public string ProviderId => Id;
    public string DisplayName(string providerId) => Name;
    public ChatProject SkyreachProject() => new(_folder, ChatProject.ManagedName, Name);
    public bool IsConnecting { get; private set; } = true;
    /// <summary>A reply runs in a child process, so it never outlives Skyreach.</summary>
    public bool OwnsRunningTask { get { lock (_gate) return _turn != null; } }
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
    public event Action<string, string>? VoicePromptUpdated;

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
                CloseWhenIdle();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private static string ErrorText(Exception error)
    {
        switch (error)
        {
            case AgentError:
                return error.Message switch
                {
                    AntigravityCli.Missing => Missing,
                    AntigravityCli.SignedOut => SignedOut,
                    AntigravityCli.TooOld => TooOld,
                    var other => other
                };
            case AcpException { Message.Length: > 0 }:
                return Short(error.Message);
            default:
                Log.Warning($"Antigravity request failed ({error.GetType().Name}).");
                return Failed;
        }
    }

    private static string Short(string text) => text.Length > 300 ? text[..299] + "…" : text;

    // The process

    /// <summary>A running "agy acp", and how the chat was last opened in it.</summary>
    private sealed class Link(IAcp agent)
    {
        public readonly IAcp Agent = agent;
        /// <summary>The host whose tools it got, and which ones. It reads them only once. Null before the first chat.</summary>
        public string? Tools;
        public CodexMcpHost? Host;
        public string Key = "", Chat = "", Instructions = "", Model = "";
        /// <summary>What Antigravity's own settings choose. It forgets the model of a chat when its process ends.</summary>
        public string Default = "";
        /// <summary>The last step it knows of the chat. Another program may have gone on with it since.</summary>
        public long? Step;
        /// <summary>It goes on with its own copy of a chat that it had open before.</summary>
        public readonly HashSet<string> Opened = [];
        public volatile bool Refused;
    }

    private Link? _link;
    private volatile Action<JsonElement>? _updates;
    /// <summary>An idle process keeps 200 MB. After this, the next message has to start one again.</summary>
    internal static TimeSpan IdleFor = TimeSpan.FromMinutes(10);
    /// <summary>A new process asks Google before it answers, and now and then that hangs. Then another process is quicker than waiting.</summary>
    internal static TimeSpan StartsWithin = TimeSpan.FromSeconds(15);
    internal static TimeSpan AnswersWithin = TimeSpan.FromSeconds(45), StopsWithin = TimeSpan.FromSeconds(5), SettlesWithin = TimeSpan.FromSeconds(3), TakenWithin = TimeSpan.FromSeconds(8);
    /// <summary>Antigravity refuses a wrong message at once, and does not tell when it takes one.</summary>
    internal static TimeSpan RefusesWithin = TimeSpan.FromMilliseconds(300);
    private long _uses;

    private void CloseWhenIdle()
    {
        var use = ++_uses;
        if (_link == null) return;
        _ = Task.Delay(IdleFor, _shutdown.Token).ContinueWith(_ => Enqueue(async () =>
        {
            if (use == _uses) await CloseLinkAsync();
        }), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private async Task CloseLinkAsync()
    {
        var link = _link;
        _link = null;
        if (link != null) await link.Agent.DisposeAsync();
    }

    private async Task<Link> LinkAsync(CancellationToken token)
    {
        if (_link is { Agent.HasEnded: true }) await CloseLinkAsync();
        if (_link != null) return _link;
        if (_find() == null) throw new AgentError(Missing);
        Directory.CreateDirectory(_folder);
        var link = new Link(await _connect(_folder, token));
        link.Agent.Updated += update => _updates?.Invoke(update);
        link.Agent.Refused += _ => link.Refused = true;
        return _link = link;
    }

    /// <summary>A process that does not answer is ended, with a <see cref="TimeoutException"/>.</summary>
    private async Task<JsonElement> CallAsync(Link link, string method, object parameters, CancellationToken token, TimeSpan? within = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(within ?? AnswersWithin);
        try { return await link.Agent.CallAsync(method, parameters, limit.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Log.Warning($"Antigravity did not answer {method}.");
            await CloseLinkAsync();
            throw new TimeoutException();
        }
    }

    /// <summary>A conversation is still marked as running for a moment after a turn has ended.</summary>
    private async Task<bool> IsBusyAsync(string chat, CancellationToken token)
    {
        for (var tries = 0; _chats.Busy(chat); tries++)
        {
            if (tries == 8) return true;
            await Task.Delay(SettlesWithin / 8, token);
        }
        return false;
    }

    private static string ToolsOf(CodexMcpHost? host) =>
        host == null ? "" : $"{host.Url} {host.Desktop != null} {host.Agents != null} {host.Snapshots != null} {host.App != null}";

    private const string ToolHint = """
        The tools of the skyreach server have names that begin with mcp_skyreach_, such as mcp_skyreach_speak. If you do not see them, use
        call_mcp_tool with ServerName "skyreach", the ToolName, and Arguments, which are {"text": "..."} for the presentation tools above. Do
        not read schema files of these first, because the user is waiting.
        Skyreach ends each message with a skyreach_message tag for its own use. Ignore it, and never mention it.
        """;

    private string Instructions() => _attached is { } tools ? tools.Instructions(OpeningPrompt, Name) + "\n\n" + ToolHint : OpeningPrompt?.Trim() ?? "";

    /// <summary>
    /// Have the process open a chat with the tools and instructions of now. A new one when <paramref name="chat"/> is null. Opening changes
    /// nothing in the chat, so a process that hangs or that ended since the last message is replaced once.
    /// </summary>
    /// <param name="load">Set to get the history too. It is called before each try.</param>
    private async Task<Link> OpenAsync(string? chat, Action? load, CancellationToken token)
    {
        var warm = _link != null;
        try { return await TryOpenAsync(chat, load, StartsWithin, token); }
        catch (Exception error) when (error is TimeoutException || error is IOException && warm)
        {
            await CloseLinkAsync();
            return await TryOpenAsync(chat, load, AnswersWithin, token);
        }
    }

    private async Task<Link> TryOpenAsync(string? chat, Action? load, TimeSpan within, CancellationToken token)
    {
        var (tools, instructions) = (ToolsOf(_attached), Instructions());
        if (_link is { Agent.HasEnded: false } same && chat != null && same.Chat == chat && same.Tools == tools && same.Host == _attached
            && same.Step is { } known && _chats.LastStep(chat) == known)
        {
            if (load == null && same.Instructions == instructions) return same;
        }
        else
        {
            if (chat != null && await IsBusyAsync(chat, token)) throw new AgentError(Busy);
            if (_link is { } old && (old.Tools != null && (old.Tools != tools || old.Host != _attached) || chat != null && old.Opened.Contains(chat))) await CloseLinkAsync();
        }
        var link = await LinkAsync(token);
        if (link.Tools == null)
        {
            (link.Tools, link.Host) = (tools, _attached);
            link.Key = _attached?.AdmitSession() ?? "";
        }
        link.Chat = "";
        var parameters = new Dictionary<string, object>
        {
            ["cwd"] = _folder,
            ["mcpServers"] = _attached == null ? Array.Empty<object>()
                : new object[] { new { type = "http", name = "skyreach", url = _attached.Url, headers = new[] { new { name = "Authorization", value = "Bearer " + link.Key } } } },
            ["_meta"] = new { antigravity = new { systemPrompt = new { append = instructions }, eagerMcpServers = _attached == null ? [] : new[] { "skyreach" } } }
        };
        if (chat != null) parameters["sessionId"] = chat;
        load?.Invoke();
        var opened = await CallAsync(link, chat == null ? "session/new" : load != null ? "session/load" : "session/resume", parameters, token, within);
        if (chat == null && !Guid.TryParse(opened.Str("sessionId"), out _)) throw new AgentError(Failed);
        (link.Chat, link.Instructions, link.Model) = (chat ?? opened.Str("sessionId"), instructions, opened.Prop("models").Str("currentModelId"));
        if (link.Default.Length == 0) link.Default = link.Model;
        link.Step = _chats.LastStep(link.Chat);
        link.Opened.Add(link.Chat);
        return link;
    }

    // Connection and navigation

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
        StatusChanged?.Invoke("Connecting to Antigravity…");
        // The user may have updated it or signed in since.
        await CloseLinkAsync();
        if (_find() == null) throw new AgentError(Missing);
        if (first && !_readOpen && RecoveryFile != null)
            _open = SavedFile.Read<OpenReply>(RecoveryFile) is { Thread.Length: > 0, ClientId.Length: > 0 } saved ? saved : null;
        _readOpen = true;
        var chats = _chats.List(_folder);
        OtherChat? Saved(string? id) => string.IsNullOrEmpty(id) ? null : chats.FirstOrDefault(c => c.Id == id);
        var chat = Saved(_open?.Thread) ?? Saved(_conversation ?? (first ? RestoreChat : null));
        var transcript = await ShowAsync(chat);
        if (_open is { } open) Reopen(chat, transcript, open);
        if (_choice is { IsDefault: false } && _list == null) PreloadModels();
    }

    private void ClearSession()
    {
        _sessionId = null;
        SessionChanged?.Invoke(null);
    }

    private async Task<AntigravityTranscript> ShowAsync(OtherChat? chat)
    {
        // Direct navigation keeps the old chat until the replacement is ready.
        var transcript = new AntigravityTranscript();
        _context = 0;
        LastUsed = chat?.Active.ToUniversalTime();
        if (chat != null)
        {
            Attach(await ToolsAsync());
            try { _used = (await OpenAsync(chat.Id, load: () =>
            {
                transcript = new();
                _updates = update => { Measure(update); transcript.Accept(update); };
            }, _shutdown.Token)).Model; }
            finally
            {
                _updates = null;
                Detach();
            }
        }
        else _used = "";
        Directory.CreateDirectory(_folder);
        if (_sessionId != null) ClearSession();
        (_conversation, _title) = (chat?.Id, chat?.Title ?? "");
        var session = _sessionId = Guid.NewGuid().ToString("N");
        var project = SkyreachProject();
        var label = $"{Name} · {project.Name}";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new ChatSession(session, Id, transcript.History(), label, chat?.Title, project) { Said = transcript.Said() });
        ShowModel();
        if (chat != null) ChatOpened?.Invoke(chat.Id);
        else WarmUp();
        return transcript;
    }

    /// <summary>The first answer of a new process takes seconds, so ask something before the user sends a message.</summary>
    private void WarmUp() => Enqueue(async () =>
    {
        if (_link != null) return;
        try { await CallAsync(await LinkAsync(_shutdown.Token), "session/list", new { cwd = _folder }, _shutdown.Token, StartsWithin); }
        catch (AcpException) { } // The process is ready all the same.
        catch (TimeoutException) { } // The first message starts another one.
    });

    public void RequestRecentChats(string sessionId) => Enqueue(() =>
    {
        var chats = _chats.List(_folder).Take(50).Select(s => new RecentChat(s.Title, s.Id, s.Id == _conversation)).ToList();
        RecentChatsLoaded?.Invoke(sessionId, chats, chats.Count == 0 ? "No earlier chats" : "");
        return Task.CompletedTask;
    });

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(async () =>
    {
        if (_sessionId != sessionId) return;
        await ShowAsync(_chats.List(_folder).FirstOrDefault(s => s.Id == chat.Target) ?? throw new AgentError(Changed));
        SetOpen(null);
    });

    /// <summary>A new chat is only a draft. Antigravity knows it from its first message on.</summary>
    public void OpenChat(string providerId) => Enqueue(async () =>
    {
        await ShowAsync(null);
        SetOpen(null);
    });

    // Models

    // Null when the user never chose. The settings keep it.
    private volatile ModelChoice? _choice;
    private volatile AgentModels? _list;
    private string _used = "";
    private DateTime _listed;
    private static readonly TimeSpan ListFor = TimeSpan.FromHours(1);
    internal Func<CancellationToken, Task<AgentModels>> ReadModels { get; init; } = AntigravityCli.ModelsAsync;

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
        var list = await ReadModels(token);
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
        catch (AgentError) { } // The next message tells.
    });

    /// <summary>Each level of a model is a model of its own here. Without one, take the level that the settings would choose.</summary>
    private static ModelChoice WithLevel(ModelChoice choice, AgentModels? list) =>
        choice.Effort.Length == 0 && list?.Find(choice.Model) is { NeedsEffort: true, Efforts: var efforts } ? choice with { Effort = efforts.Contains("medium") ? "medium" : efforts[0] } : choice;

    private void ShowModel()
    {
        if (_sessionId is not { } session) return;
        var choice = WithLevel(_choice ?? new(), _list);
        var chosen = choice.Model.Length > 0;
        var current = (chosen ? _list?.Find(choice.Model) : _list?.Models.FirstOrDefault(m => m.Id == _used || m.Variants?.Values.Contains(_used) == true))?.Name ?? (chosen ? "" : _used);
        var options = _list?.Options(choice).Select(o => _list.Find(o.Id) is { NeedsEffort: true } ? o with { ThinkingLevels = o.Levels.Where(l => l.Id.Length > 0).ToList() } : o).ToList();
        ModelStateChanged?.Invoke(session, new ModelPickerState(options ?? [], choice.Model, choice.Effort, Current: current));
    }

    /// <summary>What the next message runs on. Nothing is ever sent with another model than the chosen one.</summary>
    private async Task<ModelRun?> ModelRunAsync(CancellationToken token)
    {
        if (_choice is not { IsDefault: false } choice) return null;
        AgentModels models;
        try { models = await ModelsAsync(ListFor, token); }
        catch (AgentError error)
        {
            Log.Warning($"Could not check the model chosen for Skyreach's chat: {error.Message}");
            throw new AgentError(error.Message is AntigravityCli.Missing or AntigravityCli.SignedOut ? error.Message : ModelsUnread);
        }
        if (choice.Model.Length > 0 && models.Find(choice.Model) == null) throw new AgentError(ModelGone);
        choice = WithLevel(choice, models);
        if (choice.Effort.Length > 0 && models.Efforts(choice.Model)?.Contains(choice.Effort) != true) throw new AgentError(CodexAppServerBackend.LevelUnfit);
        return models.Resolve(choice, Name);
    }

    /// <summary>The other models in Antigravity answer that they got no sound, or make something up.</summary>
    private static bool Hears(string model) => model.StartsWith("gemini", StringComparison.Ordinal);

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
    public IWindowObserver CreateObserver(string folder) => new AntigravityObserver();
    public IPrivateModel CreatePrivateModel(string folder) => new AntigravityObserver();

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

    // Recovery: the reply that was open when Skyreach closed

    /// <summary>Where the message with an open reply is saved. Null turns recovery off.</summary>
    public string? RecoveryFile { get; init; }
    public event Action<string, RecoveredReply, ChatMessage?>? ReplyRecovered;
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

    /// <summary>The process ended with Skyreach, so the reply is either complete or cut off.</summary>
    private void Reopen(OtherChat? chat, AntigravityTranscript transcript, OpenReply open)
    {
        var state = chat?.Id != open.Thread ? RecoveredReply.Missing : transcript.Find(open.ClientId, answered: _chats.Answered(open.Thread));
        if (state == RecoveredReply.Interrupted) SetOpen(open with { Cut = true });
        else SetOpen(null);
        // The result of a task is brought back by AgentTasks until Antigravity has it.
        if (state is RecoveredReply.Interrupted or RecoveredReply.Finished || state == RecoveredReply.Missing && !open.Report && !open.Cut) Report(state.Value);
    }

    // Sending

    /// <summary>
    /// The reply that is running. A message sent meanwhile joins it: Antigravity then answers the request before it at once, and the newest
    /// one when everything is done.
    /// </summary>
    private sealed class Turn(CancellationTokenSource stop)
    {
        public readonly CancellationTokenSource Stop = stop;
        /// <summary>Set while messages can join.</summary>
        public Link? Link;
        public readonly List<Task<JsonElement>> Prompts = [];
        /// <summary>The request that made Antigravity take messages which an error had left behind, and the step of that error.</summary>
        public Task<JsonElement>? Wake;
        public long Failure = -1;
        public bool HasRecording;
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
            var turn = _turn = new(CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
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
    public int ContextTokens => _context;
    public DateTime? LastUsed { get; private set; }
    public TimeSpan CacheLasts => CacheLife.Antigravity;
    /// <summary>
    /// Only between replies. Antigravity has a setting that shortens a chat in the middle of one, but then it forgets the question that it should answer.
    /// </summary>
    public int CompactAt { get; set; } = ChatLength.Default;
    public bool HasWorked => _scope.HasWorked;

    private void Measure(JsonElement update)
    {
        if (update.Str("sessionUpdate") == "usage_update" && update.Num("used") is > 0 and var used) _context = (int)used;
    }

    public Task<bool> CompactAsync() => _compaction.StartAsync(_queue.Writer.TryWrite, async token =>
    {
        if (_conversation is not { } chat || _open != null || _link is not { Agent.HasEnded: false } open || open.Chat != chat) return false;
        Attach(await ToolsAsync());
        try
        {
            // The same process, with the same tools and instructions as for the last message.
            var link = await OpenAsync(chat, load: null, token);
            // It reports the size of the work itself. Only the next reply tells how long the chat is now.
            _context = 0;
            _updates = null;
            var ended = "";
            try
            {
                ended = (await CallAsync(link, "session/prompt", new { sessionId = chat, prompt = new[] { new { type = "text", text = AntigravityTranscript.Compact } } }, token, ChatLength.Patience)).Str("stopReason");
            }
            // Nobody knows how far it got, so the next message starts another process.
            catch (OperationCanceledException) { await CloseLinkAsync(); }
            // What Skyreach did itself is no reason to open the chat again.
            link.Step = _chats.LastStep(chat);
            return ended == "end_turn";
        }
        finally
        {
            _updates = null;
            Detach();
        }
    });

    /// <summary>Hold it for everything that changes the answer: updates come from the reader of the process, added messages from anywhere.</summary>
    private readonly Lock _answer = new();
    private AntigravityTurn? _reader;
    private CodexPresentation? _presentation;
    private ReplyScope _scope = new(freeMic: false);
    private CodexReply? _reply;
    private readonly List<string> _written = [];
    private Action? _started;
    private bool _canSpeakEarly;
    private bool _answered;

    public event Action<string, bool>? SpeechLineReady;
    public bool SeparatesEarlyMessages => _presentation != null;
    public bool ShowsEarlyMessage => _presentation?.IsPreview == true;
    public event Action<ChatMessage>? InterimReply;
    public event Action<ChatRequest>? AnswerRestarted;

    private async Task SendAsync(ChatRequest request, Turn turn)
    {
        var sent = false;
        string? failure = null;
        var before = _open;
        var cut = false;
        try
        {
            if (request.SessionId != _sessionId) throw new AgentError(Changed);
            if (request.Continues && _open is not { Cut: true }) throw new AgentError(CodexAppServerBackend.NothingToContinue);
            await RunAsync(request, turn, () =>
            {
                sent = true;
                SendFinished?.Invoke(true, request.Text, "");
                ResponseChanged?.Invoke("Waiting for the reply…", "");
            });
        }
        catch (OperationCanceledException) { failure = "Stopped"; }
        catch (Exception error)
        {
            failure = ErrorText(error);
            // No word from Antigravity itself: something ended the process.
            cut = sent && error is IOException;
        }
        _updates = null;
        Detach();
        lock (_answer) (_presentation, _reply, _reader, _started) = (null, null, null, null);
        if (_link is { } link)
        {
            if (link.Refused && sent) Notice?.Invoke(RefusedAction);
            link.Refused = false;
        }
        if (!_shutdown.IsCancellationRequested) SetOpen(!sent ? before : cut && _open is { } open ? open with { Cut = true } : null);
        lock (_gate) _turn = null;
        if (!sent) SendFinished?.Invoke(false, request.Text, failure ?? Failed);
        else ResponseFinished?.Invoke(failure == null, failure ?? "");
        ShowModel();
        // It was cut off just now, or the message meant to continue it was not sent.
        if (_open is { Cut: true } && !_shutdown.IsCancellationRequested) Report(RecoveredReply.Interrupted);
    }

    /// <summary>What Skyreach adds is kept apart from the user's own words, and hidden again in the history: see <see cref="AntigravityTranscript"/>.</summary>
    private static List<object> Input(ChatRequest request, string id, bool joined)
    {
        static object Text(string text) => new { type = "text", text };
        var parts = new List<object>();
        if (request.Handover is { Length: > 0 } handover) parts.Add(Text(ClaudeCli.Note(ClaudeCli.HandoverNote, handover)));
        if (request.Heard is { Length: > 0 } heard) parts.Add(Text(ClaudeCli.Note(ClaudeCli.HeardNote, heard)));
        if (request.Snapshots is { Length: > 0 } snapshots) parts.Add(Text(ClaudeCli.Note(ClaudeCli.SnapshotsNote, snapshots)));
        if (request.FreeMic) parts.Add(Text(ClaudeCli.OpenMicrophone));
        foreach (var picture in request.Pictures) parts.Add(new { type = "image", mimeType = "image/webp", data = Convert.ToBase64String(picture) });
        if (request.OggOpus is { } recording) parts.Add(new { type = "audio", mimeType = "audio/ogg", data = Convert.ToBase64String(VoiceMessage.WithoutEmptyEnd(recording)) });
        if (RecordingNote.Add(request.AgentMessage, RecordingNote.Known(request)) is { Length: > 0 } message) parts.Add(Text(message));
        parts.Add(Text(AntigravityTranscript.Mark(id, request.OggOpus != null, joined)));
        return parts;
    }

    private async Task RunAsync(ChatRequest request, Turn turn, Action sent)
    {
        var token = turn.Stop.Token;
        token.ThrowIfCancellationRequested();
        var wanted = await ModelRunAsync(token);
        if (request.OggOpus != null && wanted is { Id.Length: > 0 } && !Hears(wanted.Id)) throw new AgentError(Deaf);
        if (_conversation is { } saved && _link?.Chat != saved && _chats.List(_folder).All(c => c.Id != saved)) throw new AgentError(Gone);
        Attach(await ToolsAsync());
        var warm = _link != null;
        var link = await OpenAsync(_conversation, load: null, token);
        var model = wanted is { Model.Length: > 0 } ? wanted.Model : link.Default;
        if (model.Length > 0 && model != link.Model)
        {
            // Antigravity refuses a model that it does not have, so nothing runs on another one.
            try { await CallAsync(link, "session/set_model", new { sessionId = link.Chat, modelId = model }, token); }
            catch (AcpException) { throw new AgentError(ModelGone); }
            link.Model = model;
        }
        if (request.OggOpus != null && (!link.Agent.TakesAudio || !Hears(link.Model))) throw new AgentError(Deaf);
        token.ThrowIfCancellationRequested();
        _used = link.Model;
        var title = _title.Length > 0 ? _title : ClaudeSessions.Preview(request.Title);
        var chat = link.Chat;
        var message = Guid.NewGuid().ToString();
        // Saved first. After a crash, the ID tells whether Antigravity got the message.
        SetOpen(new OpenReply(chat, message, RanHere: true, Report: request.Report));
        _attached?.Bind(link.Key);
        lock (_answer)
        {
            _reader = new AntigravityTurn(this);
            _started = () =>
            {
                // From here on the chat exists, even if the reply is stopped.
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
        }
        _updates = update =>
        {
            Measure(update);
            lock (_answer) _reader?.Accept(update);
        };
        Log.Info($"Antigravity reply new={_conversation == null} warm={warm} model={wanted?.Label ?? "default"} audio={request.OggOpus != null} tools={_attached != null}");
        Task<JsonElement> prompt;
        lock (_gate)
        {
            prompt = link.Agent.CallAsync("session/prompt", new { sessionId = chat, prompt = Input(request, message, joined: false) }, CancellationToken.None);
            turn.Prompts.Add(prompt);
            turn.Failure = link.Step ?? -1;
            turn.HasRecording = request.OggOpus != null;
        }
        await Task.WhenAny(prompt, Task.Delay(RefusesWithin, CancellationToken.None));
        if (prompt.IsFaulted) await prompt;
        lock (_answer) TellSent();
        lock (_gate) turn.Link = link;
        try
        {
            var result = await FinishAsync(turn, link, token);
            lock (_answer)
            {
                var reader = _reader!;
                _reader = null; // A late receipt changes nothing any more.
                reader.End(result);
                if (reader.Problem is { Length: > 0 } problem)
                {
                    Log.Warning("Antigravity ended the reply with an error of its own.");
                    throw new AgentError(turn.HasRecording && problem.Contains("code 400") ? BadRecording : Short(problem));
                }
                FinishAnswer();
                switch (result.Str("stopReason"))
                {
                    case "cancelled": throw new OperationCanceledException();
                    case "refusal": throw new AgentError("Antigravity refused to go on with this reply.");
                    case "max_tokens" or "max_turn_requests": throw new AgentError("Antigravity stopped, because the reply reached a limit.");
                }
                if (reader.Empty) throw new AgentError(NoAnswer);
            }
        }
        finally
        {
            lock (_gate) turn.Link = null;
            link.Step = _chats.LastStep(chat);
        }
    }

    private async Task<JsonElement> FinishAsync(Turn turn, Link link, CancellationToken token)
    {
        while (true)
        {
            Task<JsonElement> newest;
            bool joined;
            lock (_gate) (newest, joined) = (turn.Prompts[^1], turn.Prompts.Count > 1);
            try
            {
                if (joined && await AntigravityQueue.StrandedAsync(newest, () => _chats.Failed(link.Chat), turn.Failure, token) is { } failure)
                {
                    WakeUp(turn, link, newest, failure);
                    continue;
                }
                await newest.WaitAsync(token);
                lock (_gate)
                {
                    if (newest != turn.Prompts[^1]) continue;
                    turn.Link = null; // Nothing joins from here on.
                    return newest.Result;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (!_shutdown.IsCancellationRequested) await StopAsync(turn, link);
                throw;
            }
            catch (AcpException) when (newest != turn.Wake)
            {
                // Only the message that was added is refused. The turn goes on.
                lock (_gate)
                {
                    if (turn.Prompts.Count == 1) throw;
                    turn.Prompts.Remove(newest);
                }
            }
        }
    }

    /// <summary>An error ended the work before Antigravity took the message that was added last.</summary>
    private void WakeUp(Turn turn, Link link, Task newest, long failure)
    {
        string problem;
        lock (_answer) problem = _reader?.TakeProblem() ?? "";
        lock (_gate)
        {
            // Another message came just now, which has the same effect.
            if (newest != turn.Prompts[^1] || newest.IsCompleted) return;
            if (newest == turn.Wake) throw new AgentError(problem.Length > 0 ? Short(problem) : Failed);
            Log.Warning("An error ended Antigravity's work before it took an added message. Asking it to go on.");
            turn.Failure = failure;
            turn.Prompts.Add(turn.Wake = link.Agent.CallAsync("session/prompt",
                new { sessionId = link.Chat, prompt = new[] { new { type = "text", text = AntigravityQueue.Wake } } }, CancellationToken.None));
        }
    }

    /// <summary>Ask first, so that Antigravity also ends what the turn is running. If it does not, its process ends.</summary>
    private async Task StopAsync(Turn turn, Link link)
    {
        Task newest;
        lock (_gate) (newest, turn.Link) = (turn.Prompts[^1], null);
        // The tools end at once.
        _attached?.Bind(null);
        try
        {
            await link.Agent.NotifyAsync("session/cancel", new { sessionId = link.Chat });
            await newest.WaitAsync(StopsWithin);
        }
        catch (Exception error) when (error is IOException or TimeoutException or AcpException or AgentError)
        {
            Log.Warning($"Antigravity did not confirm the stop ({error.GetType().Name}).");
            await CloseLinkAsync();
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
        var typed = request.Text;
        _presentation = new CodexPresentation(Display, LocalVoiceUpdated, value => Progress?.Invoke(value), value => Notice?.Invoke(value),
            request.OggOpus == null || !string.IsNullOrWhiteSpace(request.Transcript) ? null
                : transcript => VoicePromptUpdated?.Invoke(request.SessionId, ChatRequest.VoicePrompt(typed, transcript)),
            line => { _canSpeakEarly = false; SpeechLineReady?.Invoke(line, true); },
            (tool, value) => ProactiveRequested?.Invoke(tool, value), () => UtteranceIgnored?.Invoke(), _scope, message => InterimReply?.Invoke(message),
            (id, words) => VoiceCorrected?.Invoke(id, words));
    }

    /// <summary>
    /// Add a message to the reply that is running. False when it certainly did not join. Without a receipt it counts as added, because
    /// sending it again could do the work twice.
    /// </summary>
    public async Task<bool> SteerAsync(ChatRequest request)
    {
        Task<JsonElement> before, added;
        var id = Guid.NewGuid().ToString();
        lock (_gate)
        {
            if (_turn is not { Link: { } link } turn || request.SessionId != _sessionId || turn.Prompts[^1].IsCompleted) return false;
            if (request.OggOpus != null && !Hears(link.Model)) return false;
            before = turn.Prompts[^1];
            turn.HasRecording |= request.OggOpus != null;
            turn.Prompts.Add(added = link.Agent.CallAsync("session/prompt", new { sessionId = link.Chat, prompt = Input(request, id, joined: true) }, CancellationToken.None));
        }
        var settled = SettleAsync();
        // The receipt can still come, and then the answer starts over.
        var joined = await Task.WhenAny(settled, Task.Delay(TakenWithin)) != settled || await settled;
        Log.Info($"Added a message to the running Antigravity reply: {joined}, receipt: {settled.IsCompleted}");
        return joined;

        async Task<bool> SettleAsync()
        {
            try
            {
                await Task.WhenAny(before, added);
                if (added.IsFaulted) await added;
                await before;
            }
            catch (AcpException) when (added.IsFaulted) { return false; }
            catch (Exception error) when (error is IOException or AcpException or AgentError) { return true; }
            lock (_answer)
            {
                // The turn may have ended meanwhile.
                if (_reader is not { } reader) return true;
                reader.Restart(_presentation?.HasPresented == true);
                if (_answered) FinishAnswer(last: false);
                AnswerRestarted?.Invoke(request);
                _scope.Join(request.FreeMic);
                Expect(request);
                if (_open is { } open) SetOpen(open with { ClientId = id, Report = false });
                // The user has spoken, so the chat may act again.
                if (_attached is { } tools) tools.IsReport = false;
            }
            return true;
        }
    }

    // What the turn reports. All of it comes with _answer held.

    void IAntigravityListener.Started() => TellSent();

    private void TellSent()
    {
        var started = _started;
        _started = null;
        started?.Invoke();
    }

    void IAntigravityListener.Named(string title)
    {
        title = MessageStamp.Remove(RecordingNote.WithoutNote(title));
        if (title.Length == 0 || title == _title || _sessionId is not { } session) return;
        ConversationTitleChanged?.Invoke(session, _title = title);
    }

    void IAntigravityListener.Writing(string markdown)
    {
        if (_presentation != null) _presentation.Preview(markdown);
        else Publish(markdown, streaming: true);
    }

    void IAntigravityListener.Early(string markdown)
    {
        if (_canSpeakEarly && !_scope.HasBegun && _presentation?.HasPresented != true && !_scope.KeepsEarlyTextSilent && CodexReply.ForSpeech(markdown) is { Length: > 0 } speech) SpeechLineReady?.Invoke(speech, false);
        if (_presentation != null)
        {
            _presentation.Preview(markdown, complete: true);
            return;
        }
        Publish(markdown, streaming: true);
        _written.Add(markdown);
    }

    void IAntigravityListener.Answer(string markdown)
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

    private void FinishAnswer(bool last = true)
    {
        _presentation?.Finish(last);
        _reply?.Finish();
        _answered = false;
    }

    void IAntigravityListener.Worked(string callId) => _scope.Work(callId);

    void IAntigravityListener.Output(string callId, string tool, string text) => _presentation?.Accept(callId, tool, text);

    private void Publish(string markdown, bool streaming)
    {
        if (_reply != null) Display(_reply.Update(string.Join("\n\n", _written.Append(markdown)), streaming));
    }

    private void Display(ChatMessage reply)
    {
        ResponseChanged?.Invoke("", reply.Text);
        ResponseHtmlChanged?.Invoke(reply.Html, []);
    }

    private int _disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        if (_worker != null) await _worker;
        await CloseLinkAsync();
        if (_output != null) await _output.DisposeAsync();
        _shutdown.Dispose();
    }
}
