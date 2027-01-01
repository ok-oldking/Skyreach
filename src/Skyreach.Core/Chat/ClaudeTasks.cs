using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// The user's Claude Code chats. A closed chat is resumed in a hidden process. A chat that is open somewhere gets the
/// message through Claude Code's own messages between sessions, and Skyreach reads the answer from its transcript.
/// </summary>
internal sealed class ClaudeTasks : IOtherAgent
{
    private readonly ClaudeSessions _sessions;
    private readonly Func<string?> _find;
    private readonly ClaudeAccount _account;
    private readonly ClaudeCodeBackend.RunClaude _run;
    private readonly Deliver _deliver;

    public ClaudeTasks(ClaudeSessions sessions, Func<string?> find, ClaudeCodeBackend.RunClaude? run = null, Deliver? deliver = null, ClaudeAccount? account = null)
    {
        _sessions = sessions;
        _find = find;
        _account = account ?? new("", ClaudeCodeBackend.Name, sessions.ConfigDirectory);
        _run = run ?? ClaudeCli.RunAsync;
        _deliver = deliver ?? ((exe, pipe, message, arrived, token) => ClaudeCli.DeliverAsync(exe, pipe, message, arrived, token, _account));
        ReadModels = (exe, token) => ClaudeCli.ModelsAsync(exe, token, _account);
    }

    public static ClaudeTasks Local(ClaudeAccount account) => new(ClaudeSessions.Local(account), ClaudeCli.Find, account: account);

    public string App => _account.App;
    public string Name => _account.Name;
    internal bool AccountExists => ClaudeAccounts.Exists(_account);
    public string? CannotStart(string folder) => !AccountExists ? ClaudeAccounts.Missing(App) : Installed ? null : ClaudeCli.Missing;
    private OtherChat Chat(ClaudeSession session) => new(App, session.Id, session.Title, session.Project.Id, session.Modified);
    async Task<List<OtherChat>> IOtherAgent.ChatsAsync(CancellationToken token) => (await ListAsync(token)).Select(Chat).ToList();
    async Task<IReadOnlyList<ChatMessage>> IOtherAgent.HistoryAsync(OtherChat chat, CancellationToken token) =>
        await GetAsync(chat.Id, token) is { } session ? await HistoryAsync(session, token) : [];
    IOtherRelay IOtherAgent.NewRelay() => NewRelay();
    async Task<ChatTurn?> IOtherAgent.LatestAsync(OtherChat chat, CancellationToken token)
    {
        if (await GetAsync(chat.Id, token) is not { } session) return null;
        var now = await Task.Run(ClaudeFollower.Latest(session).Read, token);
        if (!now.Arrived) return null;
        var live = _sessions.Live(chat.Id);
        var result = Outcome(now, live) ?? (live == null ? new(true, Closed, now.Answer) : live.Idle ? new(true, AgentTasks.NoAnswer, now.Answer) : null);
        return new(now.Place, result == null, now.Message, now.Answer, result?.Error, result == null && live?.Status == "waiting" ? Waits : "", now.Sent);
    }

    async Task<(bool Known, ChatTurn? Turn)> IOtherAgent.FindAsync(OtherChat chat, string task, string place, string message, CancellationToken token)
    {
        if (await GetAsync(chat.Id, token) is not { } session) return (false, null);
        var reader = Relay.At(place) is { } from ? ClaudeFollower.After(session, from) : new ClaudeFollower(session, Marker(task), 0);
        var now = await Task.Run(reader.Read, token);
        // Someone else may have written there since.
        if (!now.Arrived || Relay.At(place) != null && message.Length > 0 && HandoverNote.Remove(now.Message).ReplaceLineEndings("\n").Trim() != message.ReplaceLineEndings("\n").Trim()) return (!Busy(chat.Id), null);
        var live = _sessions.Live(chat.Id);
        var ended = Outcome(now, live) ?? (live is null or { Idle: true } ? new(true, live == null ? Closed : AgentTasks.NoAnswer, now.Answer) : null);
        return (true, new(place, ended == null, now.Message, now.Answer, ended?.Error));
    }

    /// <summary>How the turn ended, or null while it goes on.</summary>
    private static RelayResult? Outcome(ClaudeFollower.Progress now, ClaudeLive? live) =>
        now.Interrupted ? new(true, "Stopped", now.Answer, now.Message)
        : now.Ended && (now.Over || live is null or { Idle: true }) ? new(true, now.Failed ? now.Limit ?? ClaudeCli.Failed : now.Answer.Length == 0 ? AgentTasks.NoAnswer : null, now.Answer, now.Message) : null;

    /// <summary>Hand a message to an open chat. Returns what went wrong, or null.</summary>
    internal delegate Task<string?> Deliver(string exe, string pipe, string message, Func<bool> arrived, CancellationToken token);

    internal const string Held = "Claude Code did not pass on the message. The chat may skip permission checks, and then it takes no messages from other apps. Close it in Claude Code and send the task again, or paste the task there.";
    internal const string NotSent = "Skyreach could not hand it to Claude Code. The chat got nothing, so you can send the task again.";
    internal const string Unconfirmed = "Claude Code took the message, but it did not show up in the chat. Look into the chat before you send the task again. A chat that skips permission checks takes no messages from other apps while it is open.";
    internal const string Waits = "Look at this chat in Claude Code. It may be waiting for your approval.";
    internal const string Closed = "The chat was closed in Claude Code before the task finished.";
    internal static TimeSpan Poll = TimeSpan.FromSeconds(1), GoneAfter = TimeSpan.FromSeconds(20), ListFor = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A task runs without approvals, but Claude Code still refuses what its rules forbid or leave to the user. The result says so, and
    /// Skyreach does not look for a way around it.
    /// </summary>
    internal static string RefusedNote(IReadOnlyList<string> tools) => tools.Count == 0 ? "" :
        $"\n\n[Skyreach: Claude Code did not run {tools.Count} action(s) because of permissions: " +
        string.Join(", ", tools.GroupBy(t => t).Select(g => $"{g.Key} ×{g.Count()}")) + ". " +
        "The task ran without approvals, so a rule in the settings of Claude Code or of the organization refused them, or they are too critical " +
        "for Claude Code to do unasked. Tell the user, and how to go on: change that rule, or continue the chat in a terminal with " +
        "\"claude --resume\" and approve there. Do not try to get around it.]";

    // Two processes writing one transcript would lose messages.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();
    private readonly SemaphoreSlim _listing = new(1);
    private List<ClaudeSession> _list = [];
    private DateTime _listed;

    public bool Installed => _find() != null;
    /// <summary>Tests replace it.</summary>
    internal Func<string, CancellationToken, Task<AgentModels>> ReadModels { get; init; }
    public Task<AgentModels> ModelsAsync(CancellationToken token) => !AccountExists ? throw new ClaudeError(ClaudeAccounts.Missing(App)) : ReadModels(Exe(), token);
    internal const string KeepsModel = "The chat is open in Claude Code, which runs it with the model and thinking level set there. Skyreach can only set them in new and closed chats. " +
        "To use the choice, close the chat there first, or use a new chat.";

    public async Task<List<ClaudeSession>> ListAsync(CancellationToken token)
    {
        await _listing.WaitAsync(token);
        try
        {
            if (!AccountExists) return _list = [];
            if (DateTime.UtcNow - _listed < ListFor) return _list;
            _list = Installed ? await Task.Run(() => _sessions.List(token).Where(s => !s.Scripted).ToList(), token) : [];
            _listed = DateTime.UtcNow;
            return _list;
        }
        finally { _listing.Release(); }
    }

    public async Task<ClaudeSession?> GetAsync(string id, CancellationToken token) => (await ListAsync(token)).FirstOrDefault(s => s.Id == id);
    async Task<ChatRest?> IOtherAgent.RestAsync(OtherChat chat, CancellationToken token)
    {
        // Reading a long chat takes a moment, and nothing expires sooner than this.
        if (DateTime.UtcNow - chat.Active.ToUniversalTime() < CacheLife.ClaudeShort || await GetAsync(chat.Id, token) is not { } session) return null;
        var (_, context, lasts) = await Task.Run(() => ClaudeSessions.Last(session, token), token);
        return new(context, session.Modified.ToUniversalTime(), lasts);
    }
    public Task<IReadOnlyList<ChatMessage>> HistoryAsync(ClaudeSession session, CancellationToken token) =>
        Task.Run(() => ClaudeSessions.History(session, token), token);
    internal ClaudeLive? Open(string id) => _sessions.Live(id);
    public bool CanSteer(string id) => Takes(_sessions.Live(id));
    /// <summary>A chat without an address runs in a script, which takes no messages.</summary>
    private static bool Takes(ClaudeLive? live) => live is { Pipe.Length: > 0, Idle: false, Status.Length: > 0 };
    public bool Busy(string id) => _sessions.Busy(id) || _turns.TryGetValue(id, out var turn) && turn.CurrentCount == 0;

    public Relay NewRelay() => new(this);

    private static string Marker(string task) => $"[Skyreach task {task}:";
    internal static string MarkedTask(string text)
    {
        const string start = "[Skyreach task ";
        var at = text.IndexOf(start, StringComparison.Ordinal);
        var end = at < 0 ? -1 : text.IndexOf(':', at);
        return end < 0 || end - at > 40 ? "" : text[(at + start.Length)..end];
    }
    internal static string Unmarked(string text) => text.IndexOf("[Skyreach task ", StringComparison.Ordinal) is > 0 and var at ? HandoverNote.Remove(text[..at].Trim()) : text;
    private static string Mark(string message, string task) =>
        $"{message}\n\n{Marker(task)} the user sent this through Skyreach. Answer here in this chat. Skyreach reads the answer here, so do not send a message back.]";

    internal sealed class Relay(ClaudeTasks owner) : IOtherRelay
    {
        private volatile bool _owns, _follows;
        public bool OwnsRunningTask => _owns;
        public bool RunsElsewhere => _follows;
        public event Action? RunsHere;
        public event Action<string>? TurnResult;
        /// <summary>The user may have to do something in Claude, or "" once that is over.</summary>
        public event Action<string>? Note;
        public event Action<string, string>? Placed;
        public event Action<Delivery>? Delivered;
        public CodexMcpHost? LookupHost { get; set; }
        public ModelRun? Run { get; set; }
        public event Action<ModelUse>? Used;
        public bool CanSteer => _owns ? _input is { Open: true } : _session is { } session && Takes(owner.Sessions.Live(session.Id));

        async Task<RelayResult> IOtherRelay.SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token) =>
            await owner.GetAsync(chat.Id, token) is { } session ? await SendAsync(session, task, message, now, token) : new(false, AgentTasks.Gone, "");

        async Task<RelayResult> IOtherRelay.StartAsync(string folder, string title, string task, string message, CancellationToken token)
        {
            var id = Guid.NewGuid().ToString();
            Placed?.Invoke(id, From + "0");
            return await StartAsync(id, folder, title, message, token);
        }

        async Task<RelayResult> IOtherRelay.RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token) =>
            await owner.GetAsync(chat.Id, token) is { } session ? await RejoinAsync(session, task, place, ranHere, token) : new(false, AgentTasks.Gone, "");

        async Task<RelayResult> IOtherRelay.FollowAsync(OtherChat chat, string place, CancellationToken token) =>
            await owner.GetAsync(chat.Id, token) is not { } session ? new(false, AgentTasks.Gone, "") : await TrackAsync(async stop =>
            {
                var reader = ClaudeFollower.Turn(session, place);
                return (await Task.Run(reader.Read, stop)).Arrived ? await FollowAsync(session, reader, stop) : new(false, AgentTasks.TurnGone, "");
            }, token);

        /// <summary>Marks a place that is a position in the transcript.</summary>
        private const string From = "@";
        internal static long? At(string place) => place.StartsWith(From, StringComparison.Ordinal) && long.TryParse(place[From.Length..], out var from) ? from : null;
        private readonly CancellationTokenSource _disposed = new();
        private Task _running = Task.CompletedTask;

        public Task<RelayResult> StartAsync(string id, string folder, string title, string message, CancellationToken token) =>
            TrackAsync(stop => WorkAsync(id, folder, message, title, stop), token);

        public Task<RelayResult> SendAsync(ClaudeSession session, string task, string message, bool now, CancellationToken token) =>
            TrackAsync(stop => InTurnAsync(session, task, message, now, stop), token);

        private async Task<RelayResult> TrackAsync(Func<CancellationToken, Task<RelayResult>> work, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            var result = work(stop.Token);
            _running = result;
            var ended = await result;
            if ((_input?.Tokens ?? _reader?.Tokens) is { } tokens && _chat is { } chat) _tokens = await Task.Run(() => tokens.WithAgents(owner.Sessions.AgentsFolder(chat)), CancellationToken.None);
            return ended;
        }

        private async Task<RelayResult> InTurnAsync(ClaudeSession session, string task, string message, bool now, CancellationToken token)
        {
            if (!owner.AccountExists) return new(false, ClaudeAccounts.Missing(owner.App), "");
            var turn = owner._turns.GetOrAdd(session.Id, _ => new(1));
            var waited = !turn.Wait(0, token);
            if (waited)
            {
                if (now) return new(false, AgentTasks.BecameBusy, "");
                Delivered?.Invoke(Delivery.Queued);
                await turn.WaitAsync(token);
            }
            try
            {
                while (true)
                {
                    // Most programs would not see what Skyreach adds to a chat that they have open.
                    var live = owner.Sessions.Live(session.Id);
                    var free = live == null || live.Rereads && (live.Idle || live.Status.Length == 0);
                    // A busy chat would take the message into its running turn, which is only right when the agent steers it.
                    // Without an address, the chat runs in a script. It takes its next message once that has ended.
                    if (!free && (live!.Pipe.Length == 0 || !live.Idle && live.Status.Length > 0))
                    {
                        if (now) return new(false, AgentTasks.BecameBusy, "");
                        Delivered?.Invoke(Delivery.Queued);
                        waited = true;
                        await Task.Delay(Poll, token);
                        continue;
                    }
                    // Between two steps a chat can look idle for a moment, so look twice.
                    if (waited && live != null)
                    {
                        waited = false;
                        await Task.Delay(Poll, token);
                        continue;
                    }
                    if (free)
                    {
                        // The message has no mark then, so its place in the transcript tells what was asked after a restart.
                        Placed?.Invoke(session.Id, From + new FileInfo(session.File).Length);
                        return await WorkAsync(session.Id, session.Project.Id, message, null, token);
                    }
                    if (LookupHost?.RequiresDesktop == true)
                        return new(false, "Another app owns this Claude chat. Private controls need a free chat.", "");
                    if (Run != null) Used?.Invoke(await Task.Run(() => ClaudeSessions.LastUse(session, token), token) with { Kept = KeepsModel });
                    Delivered?.Invoke(Delivery.Sending);
                    var from = new FileInfo(session.File).Length;
                    var reader = new ClaudeFollower(session, Marker(task), from);
                    var problem = await owner._deliver(Exe(), live!.Pipe, Mark(message, task), () => reader.Read().Arrived, token);
                    // It was closed meanwhile, so it can be resumed. Nothing writes to its transcript any more, so what is missing there never arrived.
                    var open = owner.Sessions.Live(session.Id) != null;
                    if (reader.Read().Arrived) return await FollowAsync(session, reader, token);
                    if (open) return new(problem == Unconfirmed, problem ?? Held, "", Unsure: problem == Unconfirmed);
                    await Task.Delay(Poll, token);
                }
            }
            finally { turn.Release(); }
        }

        private string Exe() => owner.Exe();

        private async Task<RelayResult> WorkAsync(string id, string folder, string message, string? newTitle, CancellationToken token)
        {
            _chat = id;
            var (sent, answer) = (false, "");
            if (!owner.AccountExists) return new(false, ClaudeAccounts.Missing(owner.App), "");
            var info = ClaudeCli.WorkCommand(Exe(), folder, id, newTitle, Run, owner._account);
            Log.Info($"{owner.Name} task new={newTitle != null} model={Run?.Label ?? "default"}");
            var input = _input = new ClaudeInput { Reused = newTitle == null, TurnResult = text => TurnResult?.Invoke(text) };
            if (LookupHost is { } host)
            {
                info.ArgumentList.Add("--mcp-config");
                info.ArgumentList.Add(host.ClaudeConfig());
                info.ArgumentList.Add("--append-system-prompt");
                info.ArgumentList.Add(host.Instructions(null));
                if (host.RequiresDesktop || host.RequestAccess != null)
                {
                    info.ArgumentList.Add("--system-prompt-snapshot");
                    info.ArgumentList.Add("off");
                    if (host.RequiresDesktop) info.ArgumentList.Add("--strict-mcp-config");
                    info.ArgumentList.Add("--disallowedTools");
                    info.ArgumentList.Add(string.Join(",", ClaudeCodeBackend.WithoutControllers(owner.Sessions, task: true)));
                }
                host.BindProcess(info);
            }
            _owns = true;
            RunsHere?.Invoke();
            try
            {
                await owner._run(info, new ChatRequest(id, message, []) { More = input }, id, () =>
                {
                    sent = true;
                    Delivered?.Invoke(Delivery.Active);
                }, text => answer = text, token);
                return new(true, answer.Trim().Length == 0 ? AgentTasks.NoAnswer : null, answer + RefusedNote(input.Refused));
            }
            catch (OperationCanceledException) { return new(sent, "Stopped", answer); }
            catch (Exception error) when (error is ClaudeError or IOException or JsonException or System.ComponentModel.Win32Exception)
            {
                var failure = (error as ClaudeError)?.Failure;
                Log.Warning($"{owner.Name} task failed ({error.GetType().Name})." + (failure == null ? "" : $" cause={failure.Cause} temporary={failure.Temporary} settled={failure.Settled} untouched={failure.Untouched}"));
                var reason = failure is { Temporary: true } ? failure.Message : error is ClaudeError ? (error.Message == ClaudeCli.SignedOut ? ClaudeAccounts.SignedOut(owner._account) : error.Message) : ClaudeCli.Failed;
                return new(sent, reason, answer, Failure: failure);
            }
            finally
            {
                if (input.Model.Length > 0) Used?.Invoke(new(input.Model));
                input.Settle();
                _owns = false;
            }
        }

        private volatile ClaudeInput? _input;
        private volatile ClaudeSession? _session;
        internal static TimeSpan DeliversWithin = TimeSpan.FromSeconds(20);

        /// <summary>How long to wait for a receipt, and for the running turn to take a message that is queued.</summary>
        internal static TimeSpan ReceiptWithin = TimeSpan.FromSeconds(5), TakenWithin = TimeSpan.FromSeconds(2);

        public async Task SteerAsync(string message, Action<Delivery> report, CancellationToken token)
        {
            if (_owns)
            {
                if (_input?.TryAdd(message, report) is not { } added)
                {
                    report(Delivery.NotSent);
                    return;
                }
                for (var start = DateTime.UtcNow; added.State is Delivery.Sending or Delivery.Queued; await Task.Delay(50, token))
                    if (DateTime.UtcNow - start >= (added.State == Delivery.Queued ? TakenWithin : ReceiptWithin)) break;
                // The process may have it. A receipt can still come and then counts.
                if (added.State == Delivery.Sending) added.Set(Delivery.Unconfirmed);
                return;
            }
            if (_session is not { } session || owner.Sessions.Live(session.Id) is not { } live || !Takes(live))
            {
                report(Delivery.NotSent);
                return;
            }
            // Its own mark tells when it is there. The task goes on under the first one.
            var mark = Guid.NewGuid().ToString("N")[..8];
            var reader = new ClaudeFollower(session, Marker(mark), new FileInfo(session.File).Length);
            var delivery = owner._deliver(owner.Exe(), live.Pipe, Mark(message, mark), () => reader.Read().Arrived, _disposed.Token);
            try { await delivery.WaitAsync(DeliversWithin, token); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                report(Delivery.Unconfirmed);
                _ = WatchAsync(reader, report, TimeSpan.MaxValue, _disposed.Token);
                return;
            }
            if (!reader.Read().Arrived)
            {
                var missed = await delivery is NotSent or Held;
                report(missed ? Delivery.NotSent : Delivery.Unconfirmed);
                if (!missed) _ = WatchAsync(reader, report, TimeSpan.MaxValue, _disposed.Token);
                return;
            }
            report(Delivery.Queued);
            if (!await WatchAsync(reader, report, TakenWithin, _disposed.Token)) _ = WatchAsync(reader, report, TimeSpan.MaxValue, _disposed.Token);
        }

        /// <summary>Wait until the chat takes a message. Whether the task's turn got it or a new one shows in the transcript.</summary>
        private async Task<bool> WatchAsync(ClaudeFollower reader, Action<Delivery> report, TimeSpan patience, CancellationToken token)
        {
            try
            {
                for (var start = DateTime.UtcNow; DateTime.UtcNow - start < patience; await Task.Delay(Poll, token))
                {
                    if (!reader.Read().Taken) continue;
                    report(_reader?.Read().Over == true ? Delivery.NewTurn : Delivery.Active);
                    return true;
                }
            }
            catch (OperationCanceledException) { }
            return false;
        }

        private volatile ClaudeFollower? _reader;
        private volatile string _seen = "";
        public string Written => _input?.Written ?? _seen;
        public AgentStep? Step => (_input?.Steps ?? _reader?.Steps)?.Now;
        public IReadOnlyList<AgentTaskStep> Steps => (_input?.Steps ?? _reader?.Steps)?.Latest ?? [];
        private volatile string? _chat;
        private volatile TokenUse? _tokens;
        public ApiUsage? Usage => _input?.Usage.Latest;
        public TokenUse? Tokens => _tokens ?? (_input?.Tokens ?? _reader?.Tokens)?.Use;

        private async Task<RelayResult> FollowAsync(ClaudeSession session, ClaudeFollower reader, CancellationToken token)
        {
            _session = session;
            _chat = session.Id;
            _reader = reader;
            _follows = true;
            var giveUp = DateTime.UtcNow + AgentTasks.Patience;
            var gone = DateTime.MaxValue;
            var ended = 0;
            while (DateTime.UtcNow < giveUp)
            {
                var live = owner.Sessions.Live(session.Id);
                var now = reader.Read();
                _seen = reader.Written;
                Delivered?.Invoke(now.Taken ? Delivery.Active : Delivery.Queued);
                var result = Outcome(now, live);
                var final = result == null && now is { Ended: true, FinalText: true, Failed: false, Interrupted: false, Taken: true };
                // Prefer the actual request over a simultaneous generic waiting indication.
                Note?.Invoke(result == null && live?.Status == "waiting" && !(final && TaskOutcome.Prompt(now.Answer) != null) ? Waits : "");
                if (final) TurnResult?.Invoke(now.Answer);
                // The transcript can be a moment ahead of the status, and the other way round.
                ended = result != null ? ended + 1 : 0;
                if (result != null && (ended >= 2 || now.Interrupted || now.Over)) return result;
                if (live is { Idle: false }) gone = DateTime.MaxValue;
                else if (gone == DateTime.MaxValue) gone = DateTime.UtcNow + GoneAfter; // Claude may be restarting it.
                else if (DateTime.UtcNow > gone) return new(true, live == null ? Closed : AgentTasks.NoAnswer, now.Answer, now.Message, Unsure: !now.Taken);
                await Task.Delay(Poll, token);
            }
            return new(true, AgentTasks.TooLong, reader.Read().Answer);
        }

        /// <summary>Find a task sent before Skyreach was restarted and wait for its answer.</summary>
        public Task<RelayResult> RejoinAsync(ClaudeSession session, string task, string place, bool ranHere, CancellationToken token) => TrackAsync(async stop =>
        {
            if (ranHere)
            {
                if (At(place) is not { } from) return new(true, AgentTasks.ClosedEarly, "");
                var interrupted = ClaudeFollower.After(session, from);
                var now = await Task.Run(interrupted.Read, stop);
                _seen = interrupted.Written;
                (_chat, _reader) = (session.Id, interrupted);
                // Claude Code writes the message down before it works on it.
                if (!now.Arrived) return new(false, AgentTasks.ClosedFirst, "");
                // It may have been done before. What it had left running in the background ended with it, so its last answer is not final then.
                if (now is { Ended: true, Interrupted: false } && Outcome(now, null) is { } ended) return ended is { Error: null } && interrupted.LeftWork ? ended with { Error = AgentTasks.NoAnswer } : ended;
                return new(true, AgentTasks.ClosedEarly, "", now.Message);
            }
            var reader = new ClaudeFollower(session, Marker(task), 0);
            return (await Task.Run(reader.Read, stop)).Arrived ? await FollowAsync(session, reader, stop) : new(false, AgentTasks.ClosedFirst, "");
        }, token);

        public async ValueTask DisposeAsync()
        {
            _disposed.Cancel();
            // Its hidden process has to be gone before Skyreach is.
            try { await _running; }
            catch (Exception error) when (error is OperationCanceledException or ClaudeError or IOException) { }
        }
    }

    private ClaudeSessions Sessions => _sessions;
    private string Exe() => _find() ?? throw new ClaudeError(ClaudeCli.Missing);
}

/// <summary>
/// Reads one turn in a transcript that another process is writing. A turn is what the user asked for with everything that
/// belongs to it: messages typed before it ended, and what Claude does when its background work reports back.
/// </summary>
internal sealed class ClaudeFollower
{
    /// <param name="Arrived">The chat has the message, though it may still wait there.</param>
    /// <param name="Over">The next turn has started, so this one changes no more.</param>
    /// <param name="Taken">A turn has the message.</param>
    /// <param name="Limit">What Claude Code said when it failed because a limit is used up.</param>
    internal sealed record Progress(bool Arrived, bool Ended, bool Failed, bool Interrupted, string Answer, string Message,
        bool Over = false, string Place = "", string Sent = "", bool Taken = false, string? Limit = null, bool FinalText = false);
    private static readonly Progress Nothing = new(false, false, false, false, "", "");
    private readonly Lock _gate = new();
    private readonly LineReader _file;
    private readonly string _marker, _place;
    private readonly bool _latest;
    private bool _first;
    private Progress _now = Nothing, _before = Nothing;
    private bool _delivered;
    private string _written = "";
    /// <summary>All messages of the turn so far. The answer is only the last one.</summary>
    public string Written { get { lock (_gate) return _written; } }
    /// <summary>The turn started something in the background, which can bring another answer.</summary>
    public bool LeftWork { get; private set; }
    public ClaudeTokens Tokens { get; } = new(saved: true);
    public AgentSteps Steps { get; } = new();

    private ClaudeFollower(ClaudeSession session, string marker, string place, bool latest, long position) =>
        (_file, _marker, _place, _latest) = (new(session.File, position), marker, place, latest);
    /// <summary>The turn that got Skyreach's message.</summary>
    public ClaudeFollower(ClaudeSession session, string marker, long position) : this(session, marker, "", false, position) { }
    /// <summary>The turn that starts with this row.</summary>
    public static ClaudeFollower Turn(ClaudeSession session, string place) => new(session, "", place, false, 0);
    /// <summary>The first turn after this position.</summary>
    public static ClaudeFollower After(ClaudeSession session, long position) => new(session, "", "", false, position) { _first = true };
    /// <summary>Whatever turn is the last one.</summary>
    public static ClaudeFollower Latest(ClaudeSession session) => new(session, "", "", true, 0);

    public Progress Read()
    {
        lock (_gate)
        {
            _file.Read(Accept);
            return _now with { Taken = _delivered };
        }
    }

    private void Accept(string line)
    {
        if (_now.Over) return;
        var ours = _marker.Length > 0 && line.Contains(_marker, StringComparison.Ordinal);
        if (!ours && !_delivered && !_latest && !_first && (_place.Length == 0 || !line.Contains(_place, StringComparison.Ordinal))) return;
        JsonElement row;
        try { row = JsonSerializer.Deserialize<JsonElement>(line); }
        catch (JsonException) { return; }
        if (row.ValueKind != JsonValueKind.Object || row.Bool("isSidechain")) return;
        var type = row.Str("type");
        if (_marker.Length > 0 && !_delivered)
        {
            if (!ours || type is not ("queue-operation" or "user" or "attachment")) return;
            _now = _now with { Arrived = true };
            // A busy chat queues it first. Text that it writes until then answers something else.
            if (type == "queue-operation") return;
            _delivered = true;
            _now = _now with { Message = ClaudeTasks.Unmarked(row.Prop("origin").Str("body")) };
            return;
        }
        if (type is "user" or "attachment" && ClaudeTasks.MarkedTask(line) is { Length: > 0 } sent) _now = _now with { Sent = _now.Sent + " " + sent };
        if (_delivered && !_latest) Steps.Claude(row);
        if (type == "user") AcceptUser(row);
        else if (type == "assistant" && _delivered)
        {
            LeftWork |= row.Prop("message").Prop("content").Items().Any(p => p.Prop("input").Bool("run_in_background"));
            var text = ClaudeSessions.VisibleText(row);
            var reason = row.Prop("message").Str("stop_reason");
            // Reading the latest turn goes through the whole chat, and nobody asks for this then.
            if (!_latest && text.Length > 0) _written = _written.Length == 0 ? text : _written + "\n\n" + text;
            if (!_latest) Tokens.Accept(row);
            _now = _now with
            {
                Answer = text.Length > 0 ? text : _now.Answer, Failed = row.Bool("isApiErrorMessage"),
                FinalText = text.Length > 0 && reason is "end_turn" or "stop_sequence",
                Limit = row.Bool("isApiErrorMessage") ? ClaudeCli.LimitIn(row) : null,
                Ended = reason is "end_turn" or "stop_sequence" or "max_tokens" or "refusal" || row.Bool("isApiErrorMessage")
            };
        }
    }

    private void AcceptUser(JsonElement row)
    {
        var content = row.Prop("message").Prop("content");
        var text = ClaudeSessions.VisibleText(row);
        if (text.StartsWith("[Request interrupted by user", StringComparison.Ordinal))
        {
            if (_delivered) _now = _now with { Interrupted = true };
            return;
        }
        if (text.StartsWith("<local-command-", StringComparison.Ordinal))
        {
            // The command before it, such as /model, was for Claude Code itself.
            if (_latest && _now.Message.StartsWith("<command-", StringComparison.Ordinal)) (_now, _delivered) = (_before, _before.Arrived);
            return;
        }
        var peer = row.Prop("origin").Str("kind") == "peer";
        var asks = peer || !row.Bool("isMeta") && !row.Bool("isCompactSummary") && !text.StartsWith("<task-notification", StringComparison.Ordinal)
            && !content.Items().Any(p => p.Str("type") == "tool_result") && (text.Length > 0 || content.Items().Any(p => p.Str("type") == "image"));
        var message = peer ? ClaudeTasks.Unmarked(row.Prop("origin").Str("body")) : text;
        var place = row.Str("uuid");
        if (!_delivered)
        {
            if (!asks || place.Length == 0 || !_latest && !_first && place != _place) return;
            (_delivered, _now) = (true, new(true, false, false, false, "", message, Place: place, Sent: _now.Sent));
        }
        else if (!asks) _now = _now with { Ended = false };
        else if (!_now.Ended && !_now.Interrupted) _now = _now with { Message = _marker.Length > 0 || _first ? _now.Message : message };
        else if (_latest)
        {
            var sent = ClaudeTasks.MarkedTask(row.Prop("origin").Str("body"));
            (_before, _now) = (_now, new(true, false, false, false, "", message, Place: place, Sent: sent));
        }
        else _now = _now with { Over = true };
    }
}
