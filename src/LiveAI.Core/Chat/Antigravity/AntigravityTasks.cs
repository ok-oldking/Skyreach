using System.Collections.Concurrent;
using System.Diagnostics;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat.Antigravity;

/// <summary>The user's Antigravity conversations. Antigravity runs every task with the permissions the user set there.</summary>
internal sealed class AntigravityTasks(AntigravityStore store, AntigravityBridge bridge, Func<bool>? runs = null) : IOtherAgent
{
    internal const string Waits = "Open this chat in Antigravity. It may be waiting for your approval.";
    internal const string NoAnswer = "Antigravity ended the task without an answer.";
    internal const string Closed = "Antigravity was closed before the task finished.";
    internal static TimeSpan Poll = TimeSpan.FromSeconds(1), GoneAfter = TimeSpan.FromSeconds(20), ArrivesWithin = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();
    private readonly Func<bool> _runs = runs ?? (() =>
    {
        var found = Process.GetProcessesByName("Antigravity");
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    });

    public static AntigravityTasks Local()
    {
        var store = AntigravityStore.Local();
        return new(store, new AntigravityBridge(store.Config));
    }

    public string App => AntigravityStore.App;
    public string Name => "Antigravity";
    public IOtherRelay NewRelay() => new Relay(this);
    public void Allow(bool allowed)
    {
        if (store.Installed) _ = Task.Run(() => bridge.SwitchAsync(allowed));
    }

    public string? CannotStart(string folder) => !store.Installed ? "Antigravity is not installed."
        : store.Project(folder) == null ? "Antigravity has no project for this folder. The user can open the folder in Antigravity once, or choose another app." : null;

    public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => ReadAsync(store.List, [], token);
    public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => ReadAsync(() => store.History(chat.Id), [], token);
    public bool Busy(string id)
    {
        try { return store.Busy(id) || _turns.TryGetValue(id, out var turn) && turn.CurrentCount == 0; }
        catch (IOException) { return false; }
    }

    public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => ReadAsync<ChatTurn?>(() =>
    {
        var busy = store.Busy(chat.Id);
        var now = store.Latest(chat.Id);
        if (now.Arrived is not { } step) return null;
        var problem = Finished(now, busy) ? Problem(now) : _runs() ? busy ? null : NoAnswer : Closed;
        var running = !Finished(now, busy) && problem == null;
        return new(Place(step), running, now.Message, now.Answer, problem, running && now.WaitsForUser ? Waits : "");
    }, null, token);

    private static string Place(long step) => (step - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static bool Finished(AntigravityStore.Progress now, bool busy) => now.Ended && (now.Over || !busy);
    private static string? Problem(AntigravityStore.Progress now) => now.Stopped ? "Stopped" : now.Answer.Length == 0 ? NoAnswer : null;

    private static Task<T> ReadAsync<T>(Func<T> read, T missing, CancellationToken token) => Task.Run(() =>
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not read Antigravity's conversations ({error.Message}).");
            return missing;
        }
    }, token);

    private sealed class Relay(AntigravityTasks owner) : IOtherRelay
    {
        private readonly CancellationTokenSource _disposed = new();
        private volatile bool _follows;
        public bool OwnsRunningTask => false;
        public bool FollowsDesktop => _follows;
        public event Action? RunsHere { add { } remove { } }
        public event Action<string>? Note;
        public event Action<string, string>? Placed;

        public async Task<RelayResult> SendAsync(OtherChat chat, string task, string message, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            var turn = owner._turns.GetOrAdd(chat.Id, _ => new(1));
            await turn.WaitAsync(stop.Token);
            try
            {
                // A message in the middle of a turn would change what the user asked for there.
                while (owner.Read(s => (bool?)s.Busy(chat.Id)) != false) await Task.Delay(Poll, stop.Token);
                var before = owner.Read(s => (long?)s.LastStep(chat.Id)) ?? throw new AgentError("LiveAI could not read this chat.");
                Placed?.Invoke(chat.Id, before.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await owner.Send(chat.Id, message, stop.Token);
                return await FollowAsync(chat.Id, before, stop.Token);
            }
            finally { turn.Release(); }
        }

        public async Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            var id = await owner.Start(folder, title, message, stop.Token);
            Placed?.Invoke(id, "-1");
            return await FollowAsync(id, -1, stop.Token);
        }

        public async Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            return long.TryParse(place, out var before) ? await FollowAsync(chat.Id, before, stop.Token) : new(false, "LiveAI was closed first.", "");
        }

        public async Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            return long.TryParse(place, out var before) && owner.Read(s => s.Read(chat.Id, before))?.Arrived != null
                ? await FollowAsync(chat.Id, before, stop.Token) : new(false, AgentTasks.TurnGone, "");
        }

        private volatile string _chat = "";

        /// <summary>Antigravity adds a message to the turn that is running.</summary>
        public async Task<Steered> SteerAsync(string message, CancellationToken token)
        {
            var chat = _chat;
            // In an idle chat it would start a new turn, which nobody follows.
            if (chat.Length == 0 || owner.Read(s => (bool?)s.Busy(chat)) != true) return Steered.No;
            try
            {
                await owner.Send(chat, message, token);
                return Steered.Yes;
            }
            catch (AgentError error) { return error.Message == AntigravityBridge.Unsure ? Steered.Unsure : Steered.No; }
        }

        private async Task<RelayResult> FollowAsync(string id, long before, CancellationToken token)
        {
            _chat = id;
            _follows = true;
            var (started, gone, ended) = (DateTime.UtcNow, DateTime.MaxValue, 0);
            while (DateTime.UtcNow - started < AgentTasks.Patience)
            {
                var now = owner.Read(s => s.Read(id, before));
                Note?.Invoke(now?.WaitsForUser == true ? Waits : "");
                if (now?.Arrived == null && DateTime.UtcNow - started > ArrivesWithin) return new(false, AntigravityBridge.Unsure, "");
                // Between two steps a turn looks finished for a moment, so ask twice.
                ended = now != null && owner.Read(s => (bool?)s.Busy(id)) is { } busy && Finished(now, busy) ? ended + 1 : 0;
                if (ended >= 2) return new(true, Problem(now!), now!.Answer, now.Message);
                if (owner._runs()) gone = DateTime.MaxValue;
                else if (gone == DateTime.MaxValue) gone = DateTime.UtcNow + GoneAfter;
                else if (DateTime.UtcNow > gone) return new(now?.Arrived != null, Closed, now?.Answer ?? "", now?.Message ?? "");
                await Task.Delay(Poll, token);
            }
            return new(true, AgentTasks.TooLong, "");
        }

        public ValueTask DisposeAsync()
        {
            _disposed.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    private T? Read<T>(Func<AntigravityStore, T> read)
    {
        try { return read(store); }
        // The database can be locked, or not be there yet.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return default; }
    }

    private Task Send(string id, string message, CancellationToken token) => bridge.SendAsync(id, message, token);
    private Task<string> Start(string folder, string title, string message, CancellationToken token) =>
        bridge.StartAsync(store.Project(folder) ?? throw new AgentError(CannotStart(folder)!), title, message, token);
}
