using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>
/// The user's Antigravity conversations. Skyreach runs each task with Antigravity's command line program (agy), without approvals. It can
/// go on only with conversations of that program. Those of the app can be read, and followed while the app works on them.
/// </summary>
internal sealed class AntigravityTasks(AntigravityStore store, AntigravityStore app, AntigravityTasks.Connect connect, Func<string?> find, Func<string, bool>? runs = null) : IOtherAgent
{
    internal delegate Task<IAcp> Connect(string folder, CancellationToken token);

    internal const string Waits = "Look at this chat in Antigravity. It may be waiting for your approval.";
    internal const string Blocked = "Antigravity reported an error while the task is still open. Check the chat in Antigravity.";
    internal const string Closed = "Antigravity was closed before the task finished.";
    internal const string Unsure = "Antigravity did not confirm the message. Look into the chat before you send the task again.";
    internal const string OfApp = "This chat belongs to the Antigravity app. Skyreach works with Antigravity's command line program, which cannot open it, so nothing was sent. " +
        "Start a new chat in the project with send_task and put what matters from this one into the message, or the user can import a copy with /resume in agy.";
    internal static TimeSpan Poll = TimeSpan.FromSeconds(1), GoneAfter = TimeSpan.FromSeconds(20), ArrivesWithin = TimeSpan.FromSeconds(30);
    internal static TimeSpan TakenWithin = TimeSpan.FromSeconds(5), StopsWithin = TimeSpan.FromSeconds(5), SavesWithin = TimeSpan.FromSeconds(3);
    /// <summary>How long work in the background may still lead to another answer. A server that the agent started never ends.</summary>
    internal static TimeSpan BackgroundWithin = TimeSpan.FromMinutes(1);
    internal const string Leftover = "[Skyreach: something that this chat started, such as a command, is still running in the background.]";

    // Two processes writing one conversation would lose messages.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();
    private readonly Func<string, bool> _runs = runs ?? (name =>
    {
        var found = Process.GetProcessesByName(name);
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    });

    public static AntigravityTasks Local()
    {
        var root = AntigravityStore.LocalFolder;
        if (AppPaths.ConfigDirectory == AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName)) _ = Task.Run(() => TurnOffSidecar(root));
        return new(AntigravityStore.OfCli(root), AntigravityStore.OfApp(root), AntigravityCli.StartForTaskAsync, AntigravityCli.Find);
    }

    /// <summary>
    /// Versions of Skyreach before the command line program had the app run a small program of theirs, which nothing answers any more. Turn
    /// that one switch off, and keep everything else in the user's settings.
    /// </summary>
    internal static void TurnOffSidecar(string root)
    {
        var path = Path.Combine(root, "config", "config.json");
        try
        {
            if (!File.Exists(path) || System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) is not System.Text.Json.Nodes.JsonObject settings
                || settings["sidecars"]?["skyreach"] is not System.Text.Json.Nodes.JsonObject own || own["enabled"]?.GetValue<bool>() != true) return;
            own["enabled"] = false;
            var draft = path + ".skyreach";
            File.WriteAllText(draft, settings.ToJsonString(new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(draft, path, overwrite: true);
            Log.Info("Turned off the Antigravity sidecar of an earlier Skyreach");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log.Warning($"Could not turn off the Antigravity sidecar of an earlier Skyreach ({error.GetType().Name}).");
        }
    }

    public string App => AntigravityStore.App;
    public string Name => "Antigravity";
    public IOtherRelay NewRelay() => new Relay(this);
    /// <summary>Tests replace it.</summary>
    internal Func<CancellationToken, Task<AgentModels>> ReadModels { get; init; } = AntigravityCli.ModelsAsync;
    public Task<AgentModels> ModelsAsync(CancellationToken token) => ReadModels(token);
    public string? CannotStart(string folder) => find() == null ? AntigravityCli.Missing : null;

    public async Task<List<OtherChat>> ChatsAsync(CancellationToken token) =>
        [.. await ReadAsync(store.List, [], token), .. (await ReadAsync(app.List, [], token)).Select(c => c with { CannotContinue = OfApp })];

    private AntigravityStore StoreOf(string id) => store.Has(id) ? store : app;
    private bool Runs(AntigravityStore of) => _runs(of == store ? "agy" : "Antigravity");
    public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => ReadAsync(() => StoreOf(chat.Id).History(chat.Id), [], token);

    public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) =>
        ReadAsync<ChatRest?>(() => new(StoreOf(chat.Id).Context(chat.Id), chat.Active.ToUniversalTime(), CacheLife.Antigravity), null, token);

    /// <summary>A program that was killed leaves its conversation marked as running.</summary>
    private bool Working(string id) => StoreOf(id) is var of && Read(of, s => (bool?)s.Busy(id)) == true && Runs(of);
    public bool Busy(string id) => _turns.TryGetValue(id, out var turn) && turn.CurrentCount == 0 || Working(id);

    /// <summary>Only the process that runs a turn can add to it. The task of Skyreach's own process answers this itself.</summary>
    public bool CanSteer(string id) => false;

    public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => ReadAsync<ChatTurn?>(() =>
    {
        var of = StoreOf(chat.Id);
        var activity = of.Now(chat.Id);
        var busy = activity.Working || activity.Background && DateTime.UtcNow - activity.Changed < BackgroundWithin;
        var now = of.Latest(chat.Id);
        if (now.Arrived is not { } step) return null;
        var problem = Finished(now, busy) ? Problem(now) : Runs(of) ? busy ? null : AgentTasks.NoAnswer : Closed;
        var running = !Finished(now, busy) && problem == null;
        return new(Place(step - 1), running, now.Message, now.Answer, problem, running && now.WaitsForUser ? Waits : "");
    }, null, token);

    public Task<(bool Known, ChatTurn? Turn)> FindAsync(OtherChat chat, string task, string place, string message, CancellationToken token) => ReadAsync<(bool, ChatTurn?)>(() =>
    {
        // It never got as far as sending it.
        if (!long.TryParse(place, out var before)) return (true, null);
        var now = StoreOf(chat.Id).Read(chat.Id, before);
        // Someone else may have written there since.
        var ours = now.Arrived != null && (message.Length == 0 || now.Message.ReplaceLineEndings("\n").Trim() == message.ReplaceLineEndings("\n").Trim());
        if (!ours) return (!Busy(chat.Id), null);
        var running = !Finished(now, Busy(chat.Id)) && Busy(chat.Id);
        return (true, new(place, running, now.Message, now.Answer, running ? null : now.Ended ? Problem(now) : Closed));
    }, (false, null), token);

    private static string Place(long step) => step.ToString(CultureInfo.InvariantCulture);
    private static bool Finished(AntigravityStore.Progress now, bool busy) => now.Ended && (now.Over || !busy);
    private static string? Problem(AntigravityStore.Progress now) => now.Stopped ? "Stopped" : Failure(now) ?? (now.Final ? null : AgentTasks.NoAnswer);
    private static string? Failure(AntigravityStore.Progress? now) => now?.Failure is not { } reason ? null : reason.Length > 0 ? reason : AntigravityBackend.Failed;

    private static Task<T> ReadAsync<T>(Func<T> read, T missing, CancellationToken token) => Task.Run(() =>
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not read Antigravity's conversations ({error.Message}).");
            return missing;
        }
    }, token);

    private static T? Read<T>(AntigravityStore of, Func<AntigravityStore, T> read)
    {
        try { return read(of); }
        // The database can be locked, or not be there yet.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return default; }
    }

    /// <summary>The user's rules still refuse something, or ask about it. The result says so, and Skyreach does not look for a way around it.</summary>
    internal static string RefusedNote(IReadOnlyList<string> kinds) => kinds.Count == 0 ? "" :
        $"\n\n[Skyreach: Antigravity did not run {kinds.Count} action(s) because of permissions: " + string.Join(", ", kinds.GroupBy(k => k).Select(g => $"{g.Key} ×{g.Count()}")) + ". " +
        "The task ran without approvals, so a rule in Antigravity's settings or of the organization asked for one. Tell the user, and how to go on: change that rule, or " +
        "continue the chat in a terminal with agy and approve there. Do not try to get around it.]";

    private sealed class Relay(AntigravityTasks owner) : IOtherRelay
    {
        private readonly CancellationTokenSource _disposed = new();
        private readonly Lock _gate = new();
        private Task _running = Task.CompletedTask;
        private volatile bool _owns, _follows;
        public bool OwnsRunningTask => _owns;
        public bool RunsElsewhere => _follows;
        public event Action? RunsHere;
        public event Action<string>? Note;
        public event Action<string>? TurnResult;
        public event Action<string, string>? Placed;
        public event Action<Delivery>? Delivered;
        public ModelRun? Run { get; set; }
        public CodexMcpHost? LookupHost { get; set; }
        public Action<Exception>? ModelFallback { get; set; }
        public event Action<ModelUse>? Used;

        // The turn that Skyreach runs. A message sent during a turn joins it. Antigravity then answers the request before it at once, and the
        // newest one when everything is done.
        private IAcp? _agent;
        private string _session = "";
        private readonly List<Task<JsonElement>> _prompts = [];
        // The request that made Antigravity take messages which an error had left behind, and the step of that error.
        private Task<JsonElement>? _wake;
        private long _failure;
        private readonly List<(string Id, string Text)> _texts = [];
        private readonly List<string> _refused = [];
        private int _worked;
        private bool _started;

        public bool CanSteer { get { lock (_gate) return _agent != null && _started; } }

        private async Task<RelayResult> TrackAsync(Func<CancellationToken, Task<RelayResult>> work, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _disposed.Token);
            var result = work(stop.Token);
            _running = result;
            return await result;
        }

        public Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token) => TrackAsync(async stop =>
        {
            if ((chat.CannotContinue ?? owner.CannotStart(chat.Folder)) is { } reason) return new(false, reason, "");
            var turn = owner._turns.GetOrAdd(chat.Id, _ => new(1));
            if (!turn.Wait(0, stop))
            {
                if (now) return new(false, AgentTasks.BecameBusy, "");
                Delivered?.Invoke(Delivery.Queued);
                await turn.WaitAsync(stop);
            }
            try
            {
                // Someone else works in it. Between two steps it can look idle for a moment, so look twice.
                for (var quiet = 0; quiet < 2;)
                {
                    if (!owner.Working(chat.Id))
                    {
                        if (quiet++ == 0 && now) break;
                        await Task.Delay(Poll, stop);
                        continue;
                    }
                    if (now) return new(false, AgentTasks.BecameBusy, "");
                    quiet = 0;
                    Delivered?.Invoke(Delivery.Queued);
                    await Task.Delay(Poll, stop);
                }
                var before = Read(owner.Store, s => (long?)s.LastStep(chat.Id)) ?? throw new AgentError("Skyreach could not read this chat.");
                Delivered?.Invoke(Delivery.Sending);
                return await WorkAsync(chat.Folder, chat.Id, before, message, stop);
            }
            finally { turn.Release(); }
        }, token);

        public Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token) =>
            TrackAsync(stop => WorkAsync(folder, null, -1, message, stop), token);

        private async Task<RelayResult> WorkAsync(string folder, string? chat, long before, string message, CancellationToken token)
        {
            IAcp? agent = null;
            SemaphoreSlim? ours = null;
            try
            {
                agent = await owner.Start(folder, token);
                agent.Updated += Update;
                agent.Refused += kind => { lock (_gate) _refused.Add(kind); };
                var key = LookupHost?.AdmitSession();
                var parameters = new Dictionary<string, object> { ["cwd"] = folder, ["mcpServers"] = Array.Empty<object>() };
                if (LookupHost != null)
                {
                    parameters["mcpServers"] = new[] { new { type = "http", name = "skyreach", url = LookupHost.Url,
                        headers = new[] { new { name = "Authorization", value = "Bearer " + key } } } };
                    parameters["_meta"] = new { antigravity = new { systemPrompt = new { append = ProjectLookup.Instructions }, eagerMcpServers = new[] { "skyreach" } } };
                }
                if (chat != null) parameters["sessionId"] = chat;
                var opened = await agent.CallAsync(chat == null ? "session/new" : "session/resume", parameters, token);
                if (chat == null)
                {
                    var created = opened.Str("sessionId");
                    if (!Guid.TryParse(created, out _)) throw new AgentError("Antigravity did not start a chat.");
                    chat = created;
                    ours = owner._turns.GetOrAdd(chat, _ => new(1));
                    if (!ours.Wait(0, token)) ours = null;
                }
                if (LookupHost?.Lookup is { } lookup)
                {
                    lookup.ReportedModel = () => Run?.Id ?? opened.Prop("models").Str("currentModelId");
                    LookupHost.Bind(key);
                }
                if (Run is { Model.Length: > 0 } run)
                {
                    try { await agent.CallAsync("session/set_model", new { sessionId = chat, modelId = run.Model }, token); }
                    catch (AcpException error) when (ModelFallback != null)
                    {
                        ModelFallback(error);
                        Run = null;
                    }
                }
                token.ThrowIfCancellationRequested();
                Placed?.Invoke(chat, Place(before));
                _owns = true;
                RunsHere?.Invoke();
                Log.Info($"Antigravity task new={before < 0} model={Run?.Label ?? "default"}");
                lock (_gate)
                {
                    (_agent, _session, _failure) = (agent, chat, before);
                    _prompts.Add(Prompt(message));
                }
                var result = await FinishAsync(before, token);
                // Nobody knows what the answer to a joined message covers, so the conversation is asked then.
                if (_counted == null) Count(owner.Store, chat, before, null, _agents);
                Used?.Invoke(new(Read(owner.Store, s => s.UsedModel(chat)) ?? ""));
                return result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(Started, "Stopped", Answer()); }
            catch (AcpException error)
            {
                var reason = error.Message.Length > 300 ? error.Message[..300] : error.Message;
                return new(Started, Started ? reason : "Antigravity refused the message. " + reason, Answer());
            }
            catch (AgentError error) { return new(Started, error.Message, Answer()); }
            // Without any sign from it, nobody knows whether it had the message.
            catch (IOException) { return Started ? new(true, AntigravityCli.Ended, Answer()) : new(false, _owns ? Unsure : AntigravityCli.Ended, "", Unsure: _owns); }
            finally
            {
                lock (_gate) _agent = null;
                if (token.IsCancellationRequested || _tookTooLong) agent?.EndAll();
                if (agent != null) await agent.DisposeAsync();
                _owns = false;
                ours?.Release();
            }
        }

        private volatile TokenUse? _tokens, _counted;
        private volatile bool _agents, _tookTooLong;
        private readonly AgentSteps _steps = new();
        public AgentStep? Step => _steps.Now;
        public TokenUse? Tokens => _counted ?? _tokens;

        private void Count(AntigravityStore of, string id, long after, long? before, bool agents)
        {
            if (Read(of, s => s.Tokens(id, after, before)) is { } use) _counted = agents ? use with { AtLeast = true } : use;
            // What came last while it worked may be about a part of the turn only.
            else if (_tokens is { } live) _counted = live with { AtLeast = true };
        }

        private bool Started { get { lock (_gate) return _started; } }

        /// <summary>Call it inside the lock.</summary>
        private Task<JsonElement> Prompt(string message) => _agent!.CallAsync("session/prompt",
            new { sessionId = _session, prompt = new[] { new { type = "text", text = message } } }, CancellationToken.None);

        private async Task<RelayResult> FinishAsync(long before, CancellationToken token)
        {
            var giveUp = Task.Delay(AgentTasks.Patience, token);
            while (true)
            {
                Task<JsonElement> newest;
                bool joined;
                lock (_gate) (newest, joined) = (_prompts[^1], _prompts.Count > 1);
                JsonElement ended;
                try
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var stranded = joined ? AntigravityQueue.StrandedAsync(newest, () => Read(owner.Store, s => s.Failed(_session)), _failure, waiting.Token) : null;
                    var first = stranded == null ? await Task.WhenAny(newest, giveUp) : await Task.WhenAny(newest, giveUp, stranded);
                    waiting.Cancel();
                    if (first == stranded)
                    {
                        if (await stranded is { } failure && !WakeUp(newest, failure)) return new(true, TakeWarning() ?? Failure(Read(owner.Store, s => s.Latest(_session))) ?? AntigravityBackend.Failed, Answer());
                        continue;
                    }
                    if (first == giveUp)
                    {
                        _tookTooLong = true;
                        await StopAsync(newest);
                        token.ThrowIfCancellationRequested();
                        return new(true, AgentTasks.TooLong, Answer());
                    }
                    ended = await newest;
                }
                catch (AcpException) when (newest != _wake)
                {
                    // Only the message that was added is refused. The turn goes on.
                    lock (_gate)
                    {
                        if (_prompts.Count == 1) throw;
                        _prompts.Remove(newest);
                    }
                    continue;
                }
                lock (_gate)
                {
                    if (newest != _prompts[^1]) continue;
                    _agent = null; // Nothing joins from here on.
                    if (!joined && TokenUse.OfAntigravity(ended.Prop("usage")) is { } use) _counted = _agents ? use with { AtLeast = true } : use;
                    Begin();
                }
                // That the request ended says nothing about the work: an error ends it in the same way, also after a lot of work. The conversation tells them apart.
                var saved = await SavedEndAsync(before, token);
                var warning = saved is { Final: true } ? null : TakeWarning();
                var answer = saved is { Final: true } && !Answered ? saved.Answer : Answer();
                var problem = ended.Str("stopReason") == "cancelled" ? "Stopped" : Failure(saved) ?? warning ?? ended.Str("stopReason") switch
                {
                    "refusal" => "Antigravity refused to go on with this task.",
                    "max_tokens" or "max_turn_requests" => "Antigravity stopped, because the task reached a limit.",
                    _ => saved is { Final: true } || Answered ? null : AgentTasks.NoAnswer
                };
                lock (_gate) return new(true, problem, answer + RefusedNote(_refused));
            }
        }

        /// <summary>
        /// What the conversation says about the end of this turn, or null. Antigravity can save it a moment after it ends the request, which only matters
        /// when what it wrote does not look like an answer.
        /// </summary>
        private async Task<AntigravityStore.Progress?> SavedEndAsync(long before, CancellationToken token)
        {
            bool doubtful;
            lock (_gate) doubtful = !Answered || _texts.Count > 0 && AntigravityTurn.Warned(_texts[^1].Text) != null;
            for (var until = DateTime.UtcNow + SavesWithin; ; await Task.Delay(100, token))
            {
                var now = Read(owner.Store, s => s.Latest(_session));
                if (now?.Arrived > before && (now.Final || now.Failure != null)) return now;
                if (!doubtful || DateTime.UtcNow >= until) return null;
            }
        }

        /// <summary>It wrote something after its last tool.</summary>
        private bool Answered { get { lock (_gate) return _texts.Skip(_worked).Any(t => t.Text.Trim().Length > 0); } }

        /// <summary>An error ended the work before Antigravity took the message that was added last. False when it was asked to go on already.</summary>
        private bool WakeUp(Task newest, long failure)
        {
            lock (_gate)
            {
                // Another message came just now, which has the same effect.
                if (newest != _prompts[^1] || newest.IsCompleted) return true;
                if (newest == _wake) return false;
                Log.Warning("An error ended an Antigravity task before it took an added message. Asking it to go on.");
                _failure = failure;
                // What it wrote about the error is no answer.
                if (_texts.Count > _worked && _texts[^1].Text.TrimStart().StartsWith('⚠')) _texts.RemoveAt(_texts.Count - 1);
                _prompts.Add(_wake = Prompt(AntigravityQueue.Wake));
                return true;
            }
        }

        /// <summary>Ask first, so that Antigravity also ends what the turn is running. After that, its process ends anyway.</summary>
        private async Task StopAsync(Task newest)
        {
            try
            {
                await _agent!.NotifyAsync("session/cancel", new { sessionId = _session });
                await newest.WaitAsync(StopsWithin);
            }
            catch (Exception error) when (error is IOException or TimeoutException or AcpException or AgentError) { Log.Warning($"Antigravity did not confirm the stop ({error.GetType().Name})."); }
        }

        private void Update(JsonElement update)
        {
            lock (_gate)
            {
                if (_prompts.Count == 0) return;
                _steps.Antigravity(update);
                switch (update.Str("sessionUpdate"))
                {
                    case "agent_message_chunk":
                        Begin();
                        var (id, text) = (update.Str("messageId"), update.Prop("content").Str("text"));
                        if (_texts.Count > _worked && _texts[^1].Id == id) _texts[^1] = (id, _texts[^1].Text + text);
                        else _texts.Add((id, text));
                        break;
                    case "agent_thought_chunk" or "tool_call" or "plan":
                        Begin();
                        // What it wrote before it worked on is no answer.
                        if (update.Str("sessionUpdate") == "tool_call") _worked = _texts.Count;
                        // Its tokens are in a conversation of its own.
                        if (update.Str("name").Contains("subagent", StringComparison.Ordinal)) _agents = true;
                        break;
                    case "usage_update" when TokenUse.OfAntigravity(update.Prop("_meta").Prop("antigravity").Prop("turnUsage")) is { } use:
                        _tokens = use;
                        break;
                }
            }
        }

        /// <summary>Antigravity works on the message. Call it inside the lock.</summary>
        private void Begin()
        {
            if (_started) return;
            _started = true;
            Delivered?.Invoke(Delivery.Active);
        }

        private volatile string _seen = "";
        public string Written
        {
            get { lock (_gate) return _texts.Count == 0 ? _seen : string.Join("\n\n", _texts.Select(t => t.Text.Trim()).Where(t => t.Length > 0)); }
        }

        /// <summary>What Antigravity wrote last, if that is only about an error. It is no part of the answer.</summary>
        private string? TakeWarning()
        {
            lock (_gate)
            {
                if (_texts.Count == 0 || AntigravityTurn.Warned(_texts[^1].Text) is not { } warning) return null;
                _texts.RemoveAt(_texts.Count - 1);
                return warning;
            }
        }

        private string Answer()
        {
            lock (_gate)
            {
                var answer = _texts.Skip(_worked).Select(t => t.Text.Trim()).Where(t => t.Length > 0).ToList();
                return answer.Count > 0 ? string.Join("\n\n", answer) : _texts.Select(t => t.Text.Trim()).LastOrDefault(t => t.Length > 0) ?? "";
            }
        }

        public async Task SteerAsync(string message, Action<Delivery> report, CancellationToken token)
        {
            Task<JsonElement> before, sent;
            lock (_gate)
            {
                // In an idle chat it would start a new turn.
                if (_agent == null || !_started || _prompts[^1].IsCompleted)
                {
                    report(Delivery.NotSent);
                    return;
                }
                before = _prompts[^1];
                _prompts.Add(sent = Prompt(message));
            }
            var taken = SettleAsync();
            try { await taken.WaitAsync(TakenWithin, token); }
            // The receipt can still come, and then it counts.
            catch (Exception error) when (error is TimeoutException or OperationCanceledException) { report(Delivery.Unconfirmed); }

            async Task SettleAsync()
            {
                try
                {
                    await Task.WhenAny(before, sent);
                    if (sent.IsFaulted) await sent;
                    // The turn hands over to the message, or had just ended. The task goes on until the message is answered in both cases.
                    await before;
                    report(Delivery.Active);
                }
                catch (AcpException) { report(Delivery.NotSent); }
                catch (Exception error) when (error is IOException or AgentError) { report(Delivery.Unconfirmed); }
            }
        }

        public Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token) => TrackAsync(async stop =>
        {
            if (!long.TryParse(place, out var before)) return new(false, AgentTasks.ClosedFirst, "");
            if (!ranHere) return await FollowAsync(chat.Id, before, stop);
            // The process ended with Skyreach, but it may have been done before.
            var now = await Task.Run(() => Read(owner.StoreOf(chat.Id), s => s.Read(chat.Id, before)), stop);
            _seen = now?.Written ?? "";
            if (now?.Arrived != null) CountSaved(owner.StoreOf(chat.Id), chat.Id, before, now);
            if (now is { Arrived: not null, Ended: true, Stopped: false } && (now.Final || now.Failure != null)) return new(true, Failure(now), now.Answer, now.Message);
            // What is not there now never arrived: nothing runs any more that could still write it.
            if (now is { Arrived: null }) return new(false, AgentTasks.ClosedFirst, "");
            return now == null ? new(false, AgentTasks.ClosedEarly, "", Unsure: true) : new(true, AgentTasks.ClosedEarly, "", now.Message);
        }, token);

        public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) => TrackAsync(async stop =>
            long.TryParse(place, out var before) && Read(owner.StoreOf(chat.Id), s => s.Read(chat.Id, before))?.Arrived != null
                ? await FollowAsync(chat.Id, before, stop) : new(false, AgentTasks.TurnGone, ""), token);

        private void CountSaved(AntigravityStore of, string id, long before, AntigravityStore.Progress turn) =>
            Count(of, id, before, turn.Next, Read(of, s => s.HasAgents(id)));

        /// <summary>Read along while the app or a terminal runs the turn.</summary>
        private async Task<RelayResult> FollowAsync(string id, long before, CancellationToken token)
        {
            _follows = true;
            var of = owner.StoreOf(id);
            var (started, gone, ended) = (DateTime.UtcNow, DateTime.MaxValue, 0);
            var pause = new Pause();
            long? waiting = null;
            var failed = false;
            while (DateTime.UtcNow - started < AgentTasks.Patience)
            {
                var now = Read(of, s => s.Read(id, before));
                if (now != null) _seen = now.Written;
                if (now?.Arrived != null) Delivered?.Invoke(Delivery.Active);
                else if (DateTime.UtcNow - started > ArrivesWithin) return new(false, Unsure, "", Unsure: true);
                // Between two steps a turn looks finished for a moment, so ask twice.
                var activity = Read(of, s => s.Now(id));
                var over = pause.Over(activity);
                if (now != null && activity != null)
                {
                    if (waiting != null && now.WaitingStep != null && waiting != now.WaitingStep) Note?.Invoke("");
                    waiting = now.WaitingStep;
                    // A terminal error can be saved just before idle. Let the completion report handle that case.
                    var error = !over && !now.Over && now.Failure != null;
                    Note?.Invoke(now.WaitsForUser && !now.Over ? Waits : error && failed ? Blocked : "");
                    failed = error;
                    if (!over && now is { Final: true, Over: false, WaitsForUser: false }) TurnResult?.Invoke(now.Answer);
                }
                ended = now != null && activity != null && Finished(now, !over) ? ended + 1 : 0;
                if (ended >= 2 && _counted == null) CountSaved(of, id, before, now!);
                if (ended >= 2) return new(true, Problem(now!), activity!.Background && !now!.Over && now.Answer.Length > 0
                    ? now.Answer + "\n\n" + Leftover : now!.Answer, now.Message);
                if (owner.Runs(of)) gone = DateTime.MaxValue;
                else if (gone == DateTime.MaxValue) gone = DateTime.UtcNow + GoneAfter;
                else if (DateTime.UtcNow > gone) return new(now?.Arrived != null, Closed, now?.Answer ?? "", now?.Message ?? "", Unsure: now?.Arrived == null);
                await Task.Delay(Poll, token);
            }
            return new(true, AgentTasks.TooLong, "");
        }

        public async ValueTask DisposeAsync()
        {
            _disposed.Cancel();
            // Its process has to be gone before Skyreach is.
            try { await _running; }
            catch (Exception error) when (error is OperationCanceledException or AgentError or IOException) { }
        }
    }

    /// <summary>Tells when a chat has stopped working. Something left in the background holds it up only for a while.</summary>
    private sealed class Pause
    {
        private DateTime? _since;

        public bool Over(AntigravityStore.Activity? now)
        {
            if (now is not { Working: false, Background: true })
            {
                _since = null;
                return now is { Working: false };
            }
            _since ??= DateTime.UtcNow;
            return DateTime.UtcNow - _since >= BackgroundWithin;
        }
    }

    private AntigravityStore Store => store;
    private Task<IAcp> Start(string folder, CancellationToken token) => connect(folder, token);
}
