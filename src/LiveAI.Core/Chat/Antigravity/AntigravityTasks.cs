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
    internal static TimeSpan Poll = TimeSpan.FromSeconds(1), GoneAfter = TimeSpan.FromSeconds(20), ArrivesWithin = TimeSpan.FromSeconds(30), TakenWithin = TimeSpan.FromSeconds(3);
    /// <summary>How long work in the background may still lead to another answer. A server that the agent started never ends.</summary>
    internal static TimeSpan BackgroundWithin = TimeSpan.FromMinutes(1);
    internal const string Leftover = "[LiveAI: something that this chat started, such as a command, is still running in the background.]";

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
        return new(store, new AntigravityBridge(store.Config, owns: AppPaths.ConfigDirectory == AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName)));
    }

    public string App => AntigravityStore.App;
    public string Name => "Antigravity";
    public IOtherRelay NewRelay() => new Relay(this);
    internal const string NoModels = "LiveAI found no list of models in Antigravity's conversations. Start a conversation in Antigravity once and try again.";
    public Task<AgentModels> ModelsAsync(CancellationToken token) => Task.Run(() => store.Models() ?? throw new AgentError(NoModels), token);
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

    /// <summary>Antigravity adds a message to the turn that is running, whoever started it.</summary>
    public bool CanSteer(string id) => Read(s => (bool?)s.Busy(id)) == true;

    public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => ReadAsync<ChatTurn?>(() =>
    {
        var activity = store.Now(chat.Id);
        var busy = activity.Working || activity.Background && DateTime.UtcNow - activity.Changed < BackgroundWithin;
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
        public event Action<Delivery>? Delivered;
        public ModelRun? Run { get; set; }
        public event Action<ModelUse>? Used;
        public bool CanSteer => _chat is { Length: > 0 } chat && owner.CanSteer(chat);

        public async Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            var turn = owner._turns.GetOrAdd(chat.Id, _ => new(1));
            if (!turn.Wait(0, stop.Token))
            {
                if (now) return new(false, AgentTasks.BecameBusy, "");
                Delivered?.Invoke(Delivery.Queued);
                await turn.WaitAsync(stop.Token);
            }
            try
            {
                // In the middle of a turn, a message joins that turn. That is only right when the agent steers it.
                var pause = new Pause();
                if (now)
                {
                    if (owner.CanSteer(chat.Id)) return new(false, AgentTasks.BecameBusy, "");
                }
                else
                    while (!pause.Over(owner.Read(s => s.Now(chat.Id))))
                    {
                        Delivered?.Invoke(Delivery.Queued);
                        await Task.Delay(Poll, stop.Token);
                    }
                var before = owner.Read(s => (long?)s.LastStep(chat.Id)) ?? throw new AgentError("LiveAI could not read this chat.");
                Delivered?.Invoke(Delivery.Sending);
                Placed?.Invoke(chat.Id, before.ToString(System.Globalization.CultureInfo.InvariantCulture));
                try { await owner.Send(chat.Id, message, stop.Token, Run?.Model ?? ""); }
                catch (AgentError error) when (error.Message == AntigravityBridge.Unsure) { return new(false, error.Message, "", Unsure: true); }
                return await FollowAsync(chat.Id, before, stop.Token);
            }
            finally { turn.Release(); }
        }

        public async Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            string id;
            try { id = await owner.Start(folder, title, message, stop.Token, Run?.Model ?? ""); }
            catch (AgentError error) when (error.Message == AntigravityBridge.Unsure) { return new(false, error.Message, "", Unsure: true); }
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

        private long _before;
        internal static TimeSpan DeliversWithin = TimeSpan.FromSeconds(16);

        public async Task SteerAsync(string message, Action<Delivery> report, CancellationToken token)
        {
            var chat = _chat;
            // In an idle chat it would start a new turn, which nobody follows.
            if (chat.Length == 0 || !owner.CanSteer(chat) || owner.Read(s => (long?)s.LastStep(chat)) is not { } last)
            {
                report(Delivery.NotSent);
                return;
            }
            // Not stopped with the caller: the sidecar may already have the message.
            var sending = owner.Send(chat, message, _disposed.Token);
            try { await sending.WaitAsync(DeliversWithin, token); }
            catch (AgentError error)
            {
                report(error.Message == AntigravityBridge.Unsure ? Delivery.Unconfirmed : Delivery.NotSent);
                return;
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                report(Delivery.Unconfirmed);
                _ = LateAsync();
                return;
            }
            // Antigravity accepted it. The turn has it once it is one of its steps.
            report(Delivery.Queued);
            if (!await WatchAsync(TakenWithin)) _ = WatchAsync(TimeSpan.MaxValue);

            async Task LateAsync()
            {
                try { await sending; }
                catch (AgentError error)
                {
                    if (error.Message != AntigravityBridge.Unsure) report(Delivery.NotSent);
                    return;
                }
                catch (OperationCanceledException) { return; }
                report(Delivery.Queued);
                await WatchAsync(TimeSpan.MaxValue);
            }

            async Task<bool> WatchAsync(TimeSpan patience)
            {
                try
                {
                    for (var start = DateTime.UtcNow; DateTime.UtcNow - start < patience; await Task.Delay(Poll, _disposed.Token))
                    {
                        if (owner.Read(s => s.Read(chat, last))?.Arrived == null) continue;
                        report(owner.Read(s => s.Read(chat, _before))?.Over == true ? Delivery.NewTurn : Delivery.Active);
                        return true;
                    }
                }
                catch (OperationCanceledException) { }
                return false;
            }
        }

        private async Task<RelayResult> FollowAsync(string id, long before, CancellationToken token)
        {
            _before = before;
            _chat = id;
            _follows = true;
            var (started, gone, ended) = (DateTime.UtcNow, DateTime.MaxValue, 0);
            var pause = new Pause();
            while (DateTime.UtcNow - started < AgentTasks.Patience)
            {
                var now = owner.Read(s => s.Read(id, before));
                Note?.Invoke(now?.WaitsForUser == true ? Waits : "");
                if (now?.Arrived != null) Delivered?.Invoke(Delivery.Active);
                else if (DateTime.UtcNow - started > ArrivesWithin) return new(false, AntigravityBridge.Unsure, "", Unsure: true);
                // Between two steps a turn looks finished for a moment, so ask twice.
                var activity = owner.Read(s => s.Now(id));
                var over = pause.Over(activity);
                ended = now != null && activity != null && Finished(now, !over) ? ended + 1 : 0;
                if (ended >= 2 && Run is { Id.Length: > 0 }) Used?.Invoke(new(owner.Read(s => s.UsedModel(id)) ?? ""));
                if (ended >= 2) return new(true, Problem(now!), activity!.Background && !now!.Over && now.Answer.Length > 0
                    ? now.Answer + "\n\n" + Leftover : now!.Answer, now.Message);
                if (owner._runs()) gone = DateTime.MaxValue;
                else if (gone == DateTime.MaxValue) gone = DateTime.UtcNow + GoneAfter;
                else if (DateTime.UtcNow > gone) return new(now?.Arrived != null, Closed, now?.Answer ?? "", now?.Message ?? "", Unsure: now?.Arrived == null);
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

    /// <summary>Tells when a chat has stopped working. Something left in the background holds it up only for a while.</summary>
    private sealed class Pause
    {
        private DateTime? _since;

        public bool Over(AntigravityStore.Activity? now)
        {
            if (now is not { Working: false }) { _since = null; return false; }
            _since ??= DateTime.UtcNow;
            return !now.Background || DateTime.UtcNow - _since >= BackgroundWithin;
        }
    }

    private T? Read<T>(Func<AntigravityStore, T> read)
    {
        try { return read(store); }
        // The database can be locked, or not be there yet.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return default; }
    }

    private Task Send(string id, string message, CancellationToken token, string model = "") => bridge.SendAsync(id, message, token, model);
    private Task<string> Start(string folder, string title, string message, CancellationToken token, string model) =>
        bridge.StartAsync(store.Project(folder) ?? throw new AgentError(CannotStart(folder)!), title, message, token, model);
}
