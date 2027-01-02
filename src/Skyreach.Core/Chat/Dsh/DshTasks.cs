namespace Skyreach.Core.Chat.Dsh;

internal sealed class DshTasks(DshStore store, DshCli.Connect connect, Func<string?> find) : IOtherAgent
{
    internal static DshTasks Local() => new(DshStore.Local(), DshCli.StartAsync, DshCli.Find);
    public string App => DshBackend.Id;
    public string Name => DshCli.Name;
    public string? CannotStart(string folder) => find() == null ? DshCli.Missing : null;
    public bool CanSteer(string id) => false;
    public bool Busy(string id) => store.Gate(id).CurrentCount == 0;
    public IOtherRelay NewRelay() => new Relay(this);
    public Task<AgentModels> ModelsAsync(CancellationToken token) => DshCli.ModelsAsync(connect, LocalProjects.DshFolder, token);
    public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatRest?>(null);

    public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.Run(() =>
        store.List(false).Select(c => new OtherChat(App, c.Id, c.Title, c.Folder, c.Active.ToLocalTime())).ToList(), token);

    internal IReadOnlyList<RecentChat> MainChats() =>
        store.List(true).Where(c => c.Folder == LocalProjects.DshFolder).Take(50).Select(c => new RecentChat(c.Title, c.Id, false)).ToList();

    public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) =>
        Task.Run<IReadOnlyList<ChatMessage>>(() => Read(chat).History(), token);

    private DshStore.Chat Read(OtherChat chat) => chat.App == App && store.Read(chat.Id) is { Main: false } saved
        && saved.Folder == chat.Folder ? saved : throw new AgentError(DshCli.Gone);

    private ChatTurn? Describe(string id, DshStore.Entry? entry) => entry == null ? null :
        new(entry.Place, Busy(id), entry.Input.Text, entry.Answer, Busy(id) ? null : entry.Error, Sent: entry.Confirmed ? entry.Task : "");

    public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) =>
        Task.FromResult(Describe(chat.Id, Read(chat).Entries.LastOrDefault()));

    public Task<(bool Known, ChatTurn? Turn)> FindAsync(OtherChat chat, string task, string place, string message, CancellationToken token)
    {
        var entry = Read(chat).Entries.LastOrDefault(e => e.Task == task && e.Place == place);
        return Task.FromResult((entry?.Confirmed == true, Describe(chat.Id, entry)));
    }

    private sealed class Relay(DshTasks owner) : IOtherRelay
    {
        private readonly CancellationTokenSource _stop = new();
        private DshTurn? _turn;
        private Task<RelayResult>? _running;
        private volatile string _written = "";
        public string Written => _written;
        public AgentStep? Step => _turn?.Steps.Now;
        public IReadOnlyList<AgentTaskStep> Steps => _turn?.Steps.Latest ?? [];
        public TokenUse? Tokens => _turn?.Tokens;
        public bool OwnsRunningTask => _running is { IsCompleted: false };
        public bool RunsElsewhere => false;
        public bool CanSteer => false;
        public ModelRun? Run { get; set; }
        public bool ReadOnly { get; set; }
        public CodexMcpHost? LookupHost { get; set; }
        public event Action<ModelUse>? Used;
        public event Action? RunsHere;
        public event Action<string>? Note;
        public event Action<string, string>? Placed;
        public event Action<Delivery>? Delivered;

        public Task SteerAsync(string message, Action<Delivery> report, CancellationToken token)
        {
            report(Delivery.NotSent);
            return Task.CompletedTask;
        }

        public Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token) =>
            _running = WorkAsync(null, folder, title, task, message, false, token);

        public Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token) =>
            _running = WorkAsync(chat, chat.Folder, chat.Title, task, message, now, token);

        private async Task<RelayResult> WorkAsync(OtherChat? chat, string folder, string title, string task, string message, bool now, CancellationToken token)
        {
            // A relay owns exactly one turn. Never reuse a previous delivery receipt.
            if (Interlocked.CompareExchange(ref _turn, new DshTurn(owner.Connection), null) != null)
                return new(false, AgentTasks.BecameBusy, "");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
            var store = owner.Storage;
            DshStore.Chat? saved = null;
            SemaphoreSlim? held = null;
            var entry = new DshStore.Entry(Guid.NewGuid().ToString("N"), task, DateTime.UtcNow, new("user", HandoverNote.Remove(message)));
            try
            {
                if (!Directory.Exists(folder)) throw new AgentError(DshCli.Gone);
                if (chat != null)
                {
                    var gate = store.Gate(chat.Id);
                    if (!gate.Wait(0, stop.Token))
                    {
                        if (now) return new(false, AgentTasks.BecameBusy, "");
                        Delivered?.Invoke(Delivery.Queued);
                        await gate.WaitAsync(stop.Token);
                    }
                    held = gate;
                    saved = owner.Read(chat);
                    // ACP resume retains the session's sandbox. Never reuse a writable session for a read-only task.
                    if (saved.ReadOnly != ReadOnly) return new(false, "Start a new DeepSeek Harness chat to change file permissions.", "");
                    if (saved.Entries.LastOrDefault() is { Confirmed: false, Error: not (DshCli.Auth or "Stopped") })
                        return new(false, DshCli.Ended, "");
                }
                Delivered?.Invoke(Delivery.Sending);
                _turn.Opened = id =>
                {
                    if (saved == null)
                    {
                        var gate = store.Gate(id);
                        if (!gate.Wait(0)) throw new AgentError(AgentTasks.BecameBusy);
                        held = gate;
                        if (store.Read(id) != null) throw new AgentError(DshCli.Gone);
                        saved = new(id, folder, false, ReadOnly, title, []);
                    }
                    saved.Entries.Add(entry);
                    store.Save(saved);
                    Placed?.Invoke(id, entry.Place);
                    RunsHere?.Invoke();
                };
                _turn.Accepted = () => Delivered?.Invoke(Delivery.Active);
                _turn.Output = text => _written = text;
                _turn.Used = use => Used?.Invoke(use);
                var answer = await _turn.RunAsync(folder, chat?.Id, ReadOnly, true, new("", message, []),
                    Run == null ? null : new(Run.Model, Run.Effort), LookupHost, null, stop.Token);
                Finish(answer, null);
                return new(true, null, answer);
            }
            catch (Exception error)
            {
                var problem = DshCli.Error(error);
                var unsure = _turn.Submitted && !_turn.Confirmed && !_turn.Cancelled && problem != DshCli.Auth;
                if (problem == DshCli.Refused) Note?.Invoke(problem);
                if (saved?.Entries.LastOrDefault()?.Place == entry.Place)
                {
                    try { Finish(Written, unsure ? DshCli.Ended : problem); }
                    catch (AgentError failure) { problem = failure.Message; }
                }
                Delivered?.Invoke(_turn.Confirmed ? Delivery.Active : unsure ? Delivery.Unconfirmed : Delivery.NotSent);
                return new(_turn.Confirmed, problem, Written, Unsure: unsure);
            }
            finally { held?.Release(); }

            void Finish(string answer, string? problem)
            {
                saved!.Entries[^1] = entry with { Confirmed = _turn.Confirmed, Answer = answer, Error = problem };
                store.Save(saved);
            }
        }

        // Our ACP child cannot survive Skyreach. Read the exact recorded result, never replay a prompt.
        public Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token) =>
            ResultAsync(owner.Read(chat).Entries.LastOrDefault(e => e.Task == task && e.Place == place));

        public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) =>
            ResultAsync(owner.Read(chat).Entries.LastOrDefault(e => e.Place == place));

        private Task<RelayResult> ResultAsync(DshStore.Entry? entry)
        {
            _written = entry?.Answer ?? "";
            return Task.FromResult(entry is { Confirmed: true } ? new RelayResult(true, entry.Error, Written)
                : new(false, entry?.Error ?? DshCli.Ended, Written, Unsure: true));
        }

        private TaskCompletionSource? _disposed;

        public async ValueTask DisposeAsync()
        {
            // The end of the task and the end of Skyreach can both come here. The second one waits for the first.
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _disposed, done, null) is { } first)
            {
                await first.Task;
                return;
            }
            try
            {
                _stop.Cancel();
                if (_running != null) await _running;
                _stop.Dispose();
            }
            finally { done.SetResult(); }
        }
    }

    private DshStore Storage => store;
    private DshCli.Connect Connection => connect;
}
