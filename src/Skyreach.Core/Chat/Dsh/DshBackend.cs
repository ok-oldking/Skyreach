using System.Threading.Channels;
using Skyreach.Core.Configuration;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat.Dsh;

internal sealed class DshWorkspace(SettingsStore store) : ManagedWorkspace(store, "AGENTS.md")
{
    public override string Folder => LocalProjects.DshFolder;
}

internal sealed class DshBackend(DshStore store, string folder, DshCli.Connect connect, Func<string?> find) :
    ILocalChatBackend, IVoiceCorrections, IToolChat, IModelChoiceChat
{
    internal const string Id = "dsh";
    internal DshBackend() : this(DshStore.Local(), LocalProjects.DshFolder, DshCli.StartAsync, DshCli.Find) { }

    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private Task? _worker;
    private CancellationTokenSource? _turn;
    private string? _session, _chat;
    private volatile ModelChoice? _choice;
    private AgentModels? _models;
    private string _modelError = "";
    private string _current = "";

    public string ProviderId => Id;
    public string DisplayName(string providerId) => DshCli.Name;
    public ChatProject SkyreachProject() => new(folder, ChatProject.ManagedName, DshCli.Name);
    public bool IsConnecting { get; private set; } = true;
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
    public event Action<string>? Operating;
    public event Action<string>? Progress;
    public event Action<string, string>? VoiceCorrected;
    public event Action<string>? Notice;
    // ACP has no equivalent of Skyreach's presentation-specific ignore tool.
    public event Action? UtteranceIgnored { add { } remove { } }

    private CodexMcpHost? _host;
    private IDesktopControl? _desktop;
    private IAgentTools? _agents;
    public IDesktopControl? Desktop
    {
        get => _desktop;
        set { lock (_gate) { _desktop = value; if (value == null && _host != null) _host.Desktop = null; } }
    }
    public IAgentTools? Agents
    {
        get => _agents;
        set { lock (_gate) { _agents = value; if (value == null && _host != null) _host.Agents = null; } }
    }
    public ISnapshotTools? Snapshots { get; set; }
    public IHistoryTools? History { get; set; }
    public IAppTools? App { get; set; }

    public void Start()
    {
        _worker ??= Task.Run(WorkAsync);
        RequestReconnect();
    }

    private void Enqueue(Func<Task> action) => _queue.Writer.TryWrite(action);

    private async Task WorkAsync()
    {
        await foreach (var action in _queue.Reader.ReadAllAsync())
        {
            if (_shutdown.IsCancellationRequested) break;
            try { await action(); }
            catch (Exception error) { OpeningFailed?.Invoke(DshCli.Error(error)); }
        }
    }

    public void RequestReconnect() => Enqueue(async () =>
    {
        try
        {
            var target = _session == null ? RestoreChat : _chat;
            _models = null;
            _modelError = "";
            ConnectionChanged?.Invoke(false);
            if (find() == null) throw new AgentError(DshCli.Missing);
            Directory.CreateDirectory(folder);
            await using (await connect(folder, true, false, _shutdown.Token)) { }
            var saved = string.IsNullOrEmpty(target) ? null : Main(target);
            Show(saved);
            if (!string.IsNullOrEmpty(target) && saved == null) Notice?.Invoke(DshCli.Gone);
        }
        finally { IsConnecting = false; }
    });

    private DshStore.Chat? Main(string id) => store.Read(id) is { Main: true, ReadOnly: true } chat && chat.Folder == folder ? chat : null;

    private void Show(DshStore.Chat? chat)
    {
        if (_session != null) SessionChanged?.Invoke(null);
        _session = Guid.NewGuid().ToString("N");
        _chat = chat?.Id;
        _current = "";
        var label = $"{DshCli.Name} · {ChatProject.ManagedName}";
        ConnectionChanged?.Invoke(true);
        StatusChanged?.Invoke(label);
        SessionChanged?.Invoke(new(_session, Id, chat?.History() ?? [], label, chat?.Title, SkyreachProject()));
        if (chat != null) ChatOpened?.Invoke(chat.Id);
        ShowModel();
    }

    public void OpenChat(string providerId) => Enqueue(() =>
    {
        if (providerId == Id) Show(null);
        return Task.CompletedTask;
    });

    public void RequestRecentChats(string sessionId) => Enqueue(() =>
    {
        var list = store.List(true).Where(c => c.Folder == folder).Take(50)
            .Select(c => new RecentChat(c.Title, c.Id, c.Id == _chat)).ToList();
        RecentChatsLoaded?.Invoke(sessionId, list, list.Count == 0 ? "No earlier chats" : "");
        return Task.CompletedTask;
    });

    public void OpenRecentChat(string sessionId, RecentChat chat) => Enqueue(() =>
    {
        if (_session == sessionId) Show(Main(chat.Target) ?? throw new AgentError(DshCli.Gone));
        return Task.CompletedTask;
    });

    public void Choose(ModelChoice? choice)
    {
        _choice = choice;
        Enqueue(() => { _current = ""; ShowModel(); return Task.CompletedTask; });
    }

    public void RequestSelectModel(string sessionId, string modelId, string thinkingId)
    {
        if (_session != sessionId) return;
        Choose(new(modelId, thinkingId));
        ModelSelected?.Invoke(true, "");
    }

    public void RequestModelOptions(string sessionId) => Enqueue(async () =>
    {
        if (_session != sessionId) return;
        try
        {
            _models = Agents is AgentTasks tasks
                ? await tasks.ModelsAsync(Id, true, _shutdown.Token)
                : await DshCli.ModelsAsync(connect, folder, _shutdown.Token);
            _modelError = "";
        }
        catch (Exception error)
        {
            _models = null;
            _modelError = DshCli.Error(error);
        }
        ShowModel();
    });

    private void ShowModel()
    {
        var choice = _choice ?? new();
        if (_session == null) return;
        var options = _models?.Options(choice) ?? [];
        options.RemoveAll(o => !o.Available || o.Id.Length == 0 && _models?.DefaultAvailable == false);
        var unavailable = _models != null && (options.All(o => o.Id != choice.Model)
            || choice.Effort.Length > 0 && _models.Efforts(choice.Model)?.Contains(choice.Effort) != true);
        ModelStateChanged?.Invoke(_session, new(options, choice.Model, choice.Effort, Current: unavailable ? "" : _current)
            { LoadError = unavailable ? DshCli.Model : _modelError });
    }

    public void RequestSend(ChatRequest request)
    {
        lock (_gate)
        {
            if (_turn != null)
            {
                SendFinished?.Invoke(false, request.Text, AgentTasks.BecameBusy);
                return;
            }
            var turn = _turn = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            Enqueue(() => SendAsync(request, turn));
        }
    }

    public void RequestStopReply()
    {
        lock (_gate) _turn?.Cancel();
    }

    private async Task SendAsync(ChatRequest request, CancellationTokenSource stop)
    {
        var turn = new DshTurn(connect);
        var reply = new CodexReply(LocalVoiceUpdated);
        string? failure = null;
        DshStore.Chat? chat = null;
        SemaphoreSlim? held = null;
        var voice = request.Stamp?.VoiceId;
        var original = request.OggOpus == null ? request.Text : request.Transcript?.Trim();
        var entry = new DshStore.Entry(Guid.NewGuid().ToString("N"), "", DateTime.UtcNow,
            new(request.Report ? ChatMessage.ReportRole : "user", request.OggOpus != null ? ChatRequest.VoicePrompt(request.Text, original) : request.DisplayText)
            {
                IsVoice = request.IsVoice,
                Attachments = request.Attachments.Select(a => a.ForStorage()).ToList()
            });
        string? correction = null;
        void Correct(string words)
        {
            if (voice == null || string.IsNullOrWhiteSpace(words) || words.Any(char.IsControl) || words == original ||
                Interlocked.CompareExchange(ref correction, words, null) != null) return;
            var text = request.OggOpus == null ? words : ChatRequest.VoicePrompt(request.Text, words);
            entry = entry with { Input = entry.Input.Correct(text).ForStorage() };
            VoiceCorrected?.Invoke(voice, words);
        }
        var visible = "";
        void Publish(string text)
        {
            if (visible == text) return;
            visible = text;
            var message = reply.Update(text, streaming: true);
            ResponseChanged?.Invoke("", message.Text);
            ResponseHtmlChanged?.Invoke(message.Html, []);
        }
        // Hide the private line even when it arrives first or straddles several chunks.
        string Visible(string text, bool final)
        {
            if (voice == null || !text.Contains('#')) return text;
            var prefix = "#" + voice + " ";
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var hidden = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].AsSpan().TrimStart();
                if (line.IsEmpty) continue;
                if (line.StartsWith(prefix))
                {
                    if (final && line.Length <= 16000 + prefix.Length) Correct(line[prefix.Length..].Trim().ToString());
                }
                else if (final || i != lines.Length - 1 || !prefix.AsSpan().StartsWith(line, StringComparison.Ordinal)) continue;
                lines[i] = "";
                hidden = true;
            }
            if (!hidden) return text;
            var result = string.Join('\n', lines).TrimStart('\n');
            return final ? result.TrimEnd('\n') : result;
        }
        try
        {
            if (_session != request.SessionId) throw new AgentError("The chat changed. Check the conversation before retrying.");
            if (_chat != null)
            {
                Hold(_chat);
                chat = Main(_chat) ?? throw new AgentError(DshCli.Gone);
                if (chat.Entries.LastOrDefault() is { Confirmed: false }) throw new AgentError(DshCli.Ended);
            }
            await using var host = new CodexMcpHost(lifetime: Timeout.InfiniteTimeSpan)
            {
                Snapshots = Snapshots, History = History, App = App, IsReport = request.Report,
                VoiceFix = voice == null ? null : Correct
            };
            lock (_gate)
            {
                _host = host;
                host.Desktop = Desktop;
                host.Agents = Agents;
            }
            host.Operating += title => Operating?.Invoke(title);
            await host.StartAsync();
            turn.Opened = id =>
            {
                if (chat == null)
                {
                    Hold(id);
                    if (store.Read(id) != null) throw new AgentError(DshCli.Gone);
                    var title = voice == null ? request.Title.Trim() : "";
                    chat = new(id, folder, true, true, title.Length > 80 ? title[..80] : title, []);
                }
                chat.Entries.Add(entry);
                store.Save(chat);
            };
            turn.Accepted = () =>
            {
                if (_chat == null)
                {
                    _chat = chat!.Id;
                    ChatOpened?.Invoke(_chat);
                    ConversationTitleChanged?.Invoke(_chat, chat.Title);
                }
                SendFinished?.Invoke(true, request.Text, "");
                ResponseChanged?.Invoke("Waiting for the reply…", "");
            };
            turn.Output = text => Publish(Visible(text, final: false));
            turn.Progress = text => Progress?.Invoke(text);
            turn.Used = use => _current = use.Model;
            var prompt = voice == null ? OpeningPrompt : OpeningPrompt + "\n\n" + CodexPresentation.CorrectionRule + " " +
                "If needed and certain, include the full corrected utterance in fix on your first Skyreach call, " +
                "or without tools append a final paragraph: #ID corrected words. Never make a separate call.";
            var answer = Visible(await turn.RunAsync(folder, _chat, true, false, request, _choice, host, prompt, stop.Token), final: true);
            if (string.IsNullOrWhiteSpace(answer)) throw new AgentError("DeepSeek Harness ended without a final text answer.");
            Publish(answer);
            chat!.Entries[^1] = entry with { Confirmed = true, Answer = answer, Error = null };
            store.Save(chat);
        }
        catch (Exception error)
        {
            failure = DshCli.Error(error);
            if (chat?.Entries.LastOrDefault()?.Place == entry.Place)
            {
                if (!turn.Confirmed && (failure == DshCli.Auth || turn.Cancelled)) chat.Entries.RemoveAt(chat.Entries.Count - 1);
                else chat.Entries[^1] = entry with { Confirmed = turn.Confirmed, Answer = visible, Error = failure };
                try { store.Save(chat); } catch (AgentError e) { failure = e.Message; }
            }
        }
        finally
        {
            held?.Release();
            lock (_gate) { _turn = null; _host = null; }
            stop.Dispose();
        }
        if (!turn.Confirmed) SendFinished?.Invoke(false, request.Text, failure ?? DshCli.Failed);
        else
        {
            reply.Finish();
            ResponseFinished?.Invoke(failure == null, failure ?? "");
        }
        ShowModel();

        void Hold(string id)
        {
            var gate = store.Gate(id);
            if (!gate.Wait(0, stop.Token)) throw new AgentError(AgentTasks.BecameBusy);
            held = gate;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        if (_worker != null) await _worker;
        _turn?.Dispose();
        _shutdown.Dispose();
    }
}
