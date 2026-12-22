using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>
/// The user's Claude Code chats. A closed chat is resumed in a hidden process. A chat that is open somewhere gets the
/// message through Claude Code's own messages between sessions, and LiveAI reads the answer from its transcript.
/// </summary>
internal sealed class ClaudeTasks(ClaudeSessions sessions, Func<string?> find, ClaudeCodeBackend.RunClaude? run = null, ClaudeTasks.Deliver? deliver = null) : IOtherAgent
{
    public string App => "claude";
    public string Name => "Claude Code";
    public string? CannotStart(string folder) => Installed ? null : ClaudeCli.Missing;
    private OtherChat Chat(ClaudeSession session) => new(App, session.Id, session.Title, session.Project.Id, session.Modified);
    async Task<List<OtherChat>> IOtherAgent.ChatsAsync(CancellationToken token) => (await ListAsync(token)).Select(Chat).ToList();
    async Task<IReadOnlyList<ChatMessage>> IOtherAgent.HistoryAsync(OtherChat chat, CancellationToken token) =>
        await GetAsync(chat.Id, token) is { } session ? await HistoryAsync(session, token) : [];
    IOtherRelay IOtherAgent.NewRelay() => NewRelay();

    /// <summary>Hand a message to an open chat. Returns what went wrong, or null.</summary>
    internal delegate Task<string?> Deliver(string exe, string pipe, string message, Func<bool> arrived, CancellationToken token);

    internal const string Held = "Claude Code did not pass on the message. The chat may skip permission checks, and then it takes no messages from other apps. Close it in Claude and send the task again, or paste the task there.";
    internal const string Waits = "Open this chat in Claude. It may be waiting for your approval.";
    internal const string Closed = "The chat was closed in Claude before the task finished.";
    internal const string Interrupted = "The task was interrupted in Claude.";
    internal static TimeSpan Poll = TimeSpan.FromSeconds(1), GoneAfter = TimeSpan.FromSeconds(20), ListFor = TimeSpan.FromSeconds(5);

    private readonly ClaudeCodeBackend.RunClaude _run = run ?? ClaudeCli.RunAsync;
    private readonly Deliver _deliver = deliver ?? ClaudeCli.DeliverAsync;
    // Two processes writing one transcript would lose messages.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();
    private readonly SemaphoreSlim _listing = new(1);
    private List<ClaudeSession> _list = [];
    private DateTime _listed;

    public bool Installed => find() != null;

    public async Task<List<ClaudeSession>> ListAsync(CancellationToken token)
    {
        await _listing.WaitAsync(token);
        try
        {
            if (DateTime.UtcNow - _listed < ListFor) return _list;
            _list = Installed ? await Task.Run(() => sessions.List(token).Where(s => !s.Scripted).ToList(), token) : [];
            _listed = DateTime.UtcNow;
            return _list;
        }
        finally { _listing.Release(); }
    }

    public async Task<ClaudeSession?> GetAsync(string id, CancellationToken token) => (await ListAsync(token)).FirstOrDefault(s => s.Id == id);
    public Task<IReadOnlyList<ChatMessage>> HistoryAsync(ClaudeSession session, CancellationToken token) =>
        Task.Run(() => ClaudeSessions.History(session, token), token);
    public bool Busy(string id) => sessions.Busy(id) || _turns.TryGetValue(id, out var turn) && turn.CurrentCount == 0;

    public Relay NewRelay() => new(this);

    private static string Marker(string task) => $"[LiveAI task {task}:";
    private static string Mark(string message, string task) =>
        $"{message}\n\n{Marker(task)} the user sent this through LiveAI. Answer here in this chat. LiveAI reads the answer here, so do not send a message back.]";

    internal sealed class Relay(ClaudeTasks owner) : IOtherRelay
    {
        private volatile bool _owns, _follows;
        public bool OwnsRunningTask => _owns;
        public bool FollowsDesktop => _follows;
        public event Action? RunsHere;
        /// <summary>The user may have to do something in Claude, or "" once that is over.</summary>
        public event Action<string>? Note;
        public event Action<string, string>? Placed;

        async Task<RelayResult> IOtherRelay.SendAsync(OtherChat chat, string task, string message, CancellationToken token) =>
            await owner.GetAsync(chat.Id, token) is { } session ? await SendAsync(session, task, message, token) : new(false, AgentTasks.Gone, "");

        async Task<RelayResult> IOtherRelay.StartAsync(string folder, string title, string task, string message, CancellationToken token)
        {
            var id = Guid.NewGuid().ToString();
            Placed?.Invoke(id, "");
            // It starts with the permissions of the project's latest chat, or the user's default.
            var latest = (await owner.ListAsync(token)).FirstOrDefault(s => s.Project.Id.Equals(folder, StringComparison.OrdinalIgnoreCase));
            return await StartAsync(id, folder, title, latest == null ? "" : owner.Sessions.Mode(latest, token), message, token);
        }

        async Task<RelayResult> IOtherRelay.RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token) =>
            await owner.GetAsync(chat.Id, token) is { } session ? await RejoinAsync(session, task, ranHere, token) : new(false, AgentTasks.Gone, "");

        private readonly CancellationTokenSource _disposed = new();
        private Task _running = Task.CompletedTask;

        public Task<RelayResult> StartAsync(string id, string folder, string title, string mode, string message, CancellationToken token) =>
            TrackAsync(stop => WorkAsync(id, folder, message, mode, title, stop), token);

        public Task<RelayResult> SendAsync(ClaudeSession session, string task, string message, CancellationToken token) =>
            TrackAsync(stop => InTurnAsync(session, task, message, stop), token);

        private async Task<RelayResult> TrackAsync(Func<CancellationToken, Task<RelayResult>> work, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            var result = work(stop.Token);
            _running = result;
            return await result;
        }

        private async Task<RelayResult> InTurnAsync(ClaudeSession session, string task, string message, CancellationToken token)
        {
            var turn = owner._turns.GetOrAdd(session.Id, _ => new(1));
            await turn.WaitAsync(token);
            try
            {
                while (true)
                {
                    if (owner.Sessions.Live(session.Id) is not { } live)
                        return await WorkAsync(session.Id, session.Project.Id, message, owner.Sessions.Mode(session, token), null, token);
                    // Without an address, the chat runs in a script. It takes its next message once that has ended.
                    if (live.Pipe.Length > 0)
                    {
                        var from = new FileInfo(session.File).Length;
                        var reader = new ClaudeFollower(session, Marker(task), from);
                        var problem = await owner._deliver(Exe(), live.Pipe, Mark(message, task), () => reader.Read().Arrived, token);
                        if (reader.Read().Arrived) return await FollowAsync(session, reader, token);
                        // It was closed meanwhile, so it can be resumed.
                        if (owner.Sessions.Live(session.Id) != null) return new(false, problem ?? Held, "");
                    }
                    await Task.Delay(Poll, token);
                }
            }
            finally { turn.Release(); }
        }

        private string Exe() => owner.FindExe() ?? throw new ClaudeError(ClaudeCli.Missing);

        private async Task<RelayResult> WorkAsync(string id, string folder, string message, string mode, string? newTitle, CancellationToken token)
        {
            var (sent, answer) = (false, "");
            var info = ClaudeCli.WorkCommand(Exe(), folder, id, mode, newTitle);
            _owns = true;
            RunsHere?.Invoke();
            try
            {
                await owner._run(info, new ChatRequest(id, message, []), id, () => sent = true, text => answer = text, token);
                return new(true, null, answer);
            }
            catch (OperationCanceledException) { return new(sent, "Stopped", answer); }
            catch (Exception error) when (error is ClaudeError or IOException or JsonException or System.ComponentModel.Win32Exception)
            {
                Log.Warning($"Claude Code task failed ({error.GetType().Name}).");
                return new(sent, error is ClaudeError ? error.Message : ClaudeCli.Failed, answer);
            }
            finally { _owns = false; }
        }

        private async Task<RelayResult> FollowAsync(ClaudeSession session, ClaudeFollower reader, CancellationToken token)
        {
            _follows = true;
            var giveUp = DateTime.UtcNow + AgentTasks.Patience;
            var gone = DateTime.MaxValue;
            var ended = 0;
            while (DateTime.UtcNow < giveUp)
            {
                var live = owner.Sessions.Live(session.Id);
                var now = reader.Read();
                Note?.Invoke(live?.Status == "waiting" ? Waits : "");
                if (now.Interrupted) return new(true, "Stopped", now.Answer, now.Message);
                // The transcript can be a moment ahead of the status, and the other way round.
                ended = now.Ended && (live == null || live.Status == "idle") ? ended + 1 : 0;
                if (ended >= 2) return new(true, now.Failed ? ClaudeCli.Failed : null, now.Answer, now.Message);
                if (live != null) gone = DateTime.MaxValue;
                else if (gone == DateTime.MaxValue) gone = DateTime.UtcNow + GoneAfter; // Claude may be restarting it.
                else if (DateTime.UtcNow > gone) return new(true, Closed, now.Answer, now.Message);
                await Task.Delay(Poll, token);
            }
            return new(true, "The task took too long.", reader.Read().Answer);
        }

        /// <summary>Find a task sent before LiveAI was restarted and wait for its answer.</summary>
        public Task<RelayResult> RejoinAsync(ClaudeSession session, string task, bool ranHere, CancellationToken token) => TrackAsync(async stop =>
        {
            if (ranHere) return new(true, AgentTasks.ClosedEarly, "");
            var reader = new ClaudeFollower(session, Marker(task), 0);
            return (await Task.Run(reader.Read, stop)).Arrived ? await FollowAsync(session, reader, stop) : new(false, "LiveAI was closed first.", "");
        }, token);

        public async ValueTask DisposeAsync()
        {
            _disposed.Cancel();
            // Its hidden process has to be gone before LiveAI is.
            try { await _running; }
            catch (Exception error) when (error is OperationCanceledException or ClaudeError or IOException) { }
        }
    }

    private ClaudeSessions Sessions => sessions;
    private string? FindExe() => find();
}

/// <summary>Reads what happened to one message in a transcript that another process is writing.</summary>
internal sealed class ClaudeFollower(ClaudeSession session, string marker, long position)
{
    internal sealed record Progress(bool Arrived, bool Ended, bool Failed, bool Interrupted, string Answer, string Message);
    private readonly Lock _gate = new();
    private Progress _now = new(false, false, false, false, "", "");
    private bool _delivered;

    public Progress Read()
    {
        lock (_gate)
        {
            try
            {
                using var file = new FileStream(session.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                file.Seek(position, SeekOrigin.Begin);
                var line = new MemoryStream();
                var buffer = new byte[64 * 1024];
                for (int read; (read = file.Read(buffer)) > 0;)
                    for (var start = 0; start < read;)
                    {
                        var end = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                        line.Write(buffer, start, (end < 0 ? read : end) - start);
                        if (end < 0) break; // The rest is not written yet, or comes with the next block.
                        position += line.Length + 1;
                        Accept(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length));
                        line.SetLength(0);
                        start = end + 1;
                    }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return _now;
        }
    }

    private void Accept(string line)
    {
        var ours = line.Contains(marker, StringComparison.Ordinal);
        if (!ours && !_delivered) return;
        JsonElement row;
        try { row = JsonSerializer.Deserialize<JsonElement>(line); }
        catch (JsonException) { return; }
        if (row.Bool("isSidechain")) return;
        var type = row.Str("type");
        if (ours && (type is "queue-operation" or "user" or "attachment"))
        {
            _now = _now with { Arrived = true };
            // A busy chat queues it first. Text that it writes until then answers something else.
            if (type == "queue-operation" || _delivered) return;
            _delivered = true;
            var body = row.Prop("origin").Str("body");
            var at = body.IndexOf(marker, StringComparison.Ordinal);
            _now = _now with { Message = at > 0 ? body[..at].Trim() : "" };
            return;
        }
        if (!_delivered) return;
        var content = row.Prop("message").Prop("content");
        if (type == "assistant")
        {
            var text = string.Join("\n", content.Items().Where(p => p.Str("type") == "text").Select(p => p.Str("text"))).Trim();
            var reason = row.Prop("message").Str("stop_reason");
            _now = _now with
            {
                Answer = text.Length > 0 ? text : _now.Answer, Failed = row.Bool("isApiErrorMessage"),
                Ended = reason is "end_turn" or "stop_sequence" or "max_tokens" or "refusal" || row.Bool("isApiErrorMessage")
            };
        }
        else if (type == "user")
            _now = _now with { Ended = false, Interrupted = (content.ValueKind == JsonValueKind.Undefined ? "" : content.GetRawText()).Contains("[Request interrupted by user", StringComparison.Ordinal) };
    }
}
