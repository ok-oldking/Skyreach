using System.Diagnostics;
using System.Text.Json.Nodes;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>
/// The conversation with one phone, as docs/protocol.md of the client describes it. It outlives a lost connection for a while, so that the phone can go on where it was.
/// Everything here runs on the thread of the app.
/// </summary>
internal sealed class PhoneSession : IDisposable
{
    private const int MostEvents = 1000, HeartbeatMs = 15_000, MostBadFrames = 3;
    internal static readonly TimeSpan Remembers = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan KeepsEvents = TimeSpan.FromMinutes(5);
    private readonly IPhoneDesk _desk;
    private readonly IPhoneSpeech _speech;
    private readonly Action<Action> _post;
    private readonly Func<DateTime> _now;
    private readonly string _hostName;
    private readonly string _stream = Guid.NewGuid().ToString("N");
    private long _seq;
    private readonly Queue<(long Seq, DateTime At, string Text)> _events = [];
    // The answers, so that a message that is sent again gets the same one and is not carried out twice.
    private readonly Dictionary<string, (DateTime At, string Type, JsonObject? Data)> _done = [];
    private PhoneView? _shown;
    private string _voice = "", _spoken = "", _options = "";
    private IPhonePeer? _peer;
    private PhoneFrames _frames = new();
    private bool _greeted;
    // The phone can show queues and drafts, and reads "board.changed". An older one gets the tasks alone, as before.
    private bool _board;
    private int _badFrames;
    private DateTime _heard;
    private double _tokens = Burst;
    private long _refilled = Stopwatch.GetTimestamp();
    private const double Burst = 40, PerSecond = 10;

    public string Device { get; }
    public bool IsConnected => _peer != null;
    /// <summary>When the last connection was lost.</summary>
    public DateTime Left { get; private set; }
    public event Action? ConnectionChanged;

    /// <param name="post">Runs something on the thread of the app.</param>
    public PhoneSession(string device, string hostName, IPhoneDesk desk, Action<Action> post, Func<DateTime>? now = null)
    {
        (Device, _hostName, _desk, _post, _now) = (device, hostName, desk, post, now ?? (() => DateTime.UtcNow));
        Left = _now();
        _speech = desk.CreateSpeech(device);
        _speech.Changed += Update;
    }

    private IPhonePeer? _candidate;
    private DateTime _candidateUntil;

    private void DropCandidate()
    {
        var peer = _candidate;
        _candidate = null;
        peer?.Dispose();
    }

    // A verified DTLS channel may still be on cellular. Keep the current session until
    // the client has checked the nominated pair, round-tripped a ping and sent hello.
    public void Attach(IPhonePeer peer)
    {
        DropCandidate();
        if (_peer == null) { Activate(peer); return; }
        _candidate = peer;
        _candidateUntil = _now().AddSeconds(15);
        var frames = new PhoneFrames();
        peer.Closed += () => _post(() => { if (_candidate == peer) DropCandidate(); });
        peer.Received += frame => _post(() =>
        {
            if (_candidate != peer) return;
            JsonObject? message;
            try { message = frames.Add(frame); }
            catch (InvalidDataException) { DropCandidate(); return; }
            if (message == null) return;
            var id = message.Text("id");
            if (message.Number("v") != 1 || id is not { Length: > 0 and <= 64 }) { DropCandidate(); return; }
            if (message.Text("type") == "ping")
            {
                peer.Send(Envelope("pong", null, id));
                return;
            }
            if (message.Text("type") != "hello" || message["data"] is not JsonObject data || data.Text("deviceId") != Device)
            {
                DropCandidate();
                return;
            }
            _candidate = null;
            Activate(peer);
            Greet(id, data);
        });
    }

    private void Activate(IPhonePeer peer)
    {
        if (_peer != null) Detach("replaced");
        (_peer, _frames, _greeted, _badFrames, _heard) = (peer, new(), false, 0, _now());
        peer.Received += frame => _post(() => { if (_peer == peer) OnFrame(frame); });
        peer.Closed += () => _post(() => { if (_peer == peer) Detach(null); });
        ConnectionChanged?.Invoke();
    }

    /// <summary>End the connection.</summary>
    /// <param name="reason">What the phone is told, or null when it is gone already.</param>
    public void Detach(string? reason)
    {
        if (_peer is not { } peer) return;
        if (reason != null) Send("bye", new() { ["reason"] = reason });
        _peer = null;
        _speech.Peer = null;
        Left = _now();
        peer.Dispose();
        ConnectionChanged?.Invoke();
    }

    /// <summary>Several times a second while a phone is connected.</summary>
    public void Tick()
    {
        if (_candidate != null && _now() >= _candidateUntil) DropCandidate();
        if (_peer == null) return;
        if (_now() - _heard > TimeSpan.FromMilliseconds(3 * HeartbeatMs)) { Detach("restart"); return; }
        Update();
    }

    // ---- What the phone sees

    private JsonObject Options => new() { ["readAloud"] = _speech.ReadAloud, ["autoScreenshots"] = false, ["freeMic"] = _speech.FreeMicOn, ["audioOwner"] = _speech.AudioOwner, ["virtualPending"] = _speech.VirtualPending, ["virtualError"] = _speech.VirtualError, ["virtualMic"] = _speech.VirtualMicRequested, ["audioEpoch"] = _speech.AudioEpoch, ["reader"] = _speech.Reader, ["audioChoices"] = _speech.AudioChoices?.DeepClone(), ["scenes"] = _speech.Scenes?.DeepClone() };

    /// <summary>Tell what has changed since the last time.</summary>
    private void Update()
    {
        // Before the greeting it is not known what the phone has.
        if (_greeted && _peer != null) Compare();
    }

    private void Compare()
    {
        var view = _desk.Look();
        if (_shown is not { } before) { _shown = view; Remember(); return; }
        _shown = view;
        if (!TellMessages(before, view))
        {
            Remember();
            Event("snapshot", Snapshot());
            return;
        }
        if (!JsonNode.DeepEquals(before.Turn, view.Turn)) Event("turn.changed", view.Turn);
        foreach (var (id, _) in before.Tasks.Where(t => view.Tasks.All(n => n.Id != t.Id))) Event("task.removed", new() { ["taskId"] = id });
        foreach (var (id, task) in view.Tasks)
            if (!JsonNode.DeepEquals(before.Tasks.FirstOrDefault(t => t.Id == id).Task, task)) Event("task.changed", new() { ["task"] = TaskForPeer(task) });
        // A phone adds a new task at the end. Tell the order whenever that is not where it belongs.
        if (_board && (!JsonNode.DeepEquals(before.Projects, view.Projects) || !KeepsOrder(before, view) || !before.TopOrder.SequenceEqual(view.TopOrder)))
            Event("board.changed", new()
            {
                ["projects"] = view.Projects.DeepClone(), ["order"] = Ids(view.Tasks.Select(t => t.Id)), ["topOrder"] = Ids(view.TopOrder)
            });
        if (!JsonNode.DeepEquals(before.Agents, view.Agents)) Event("agents.changed", view.Agents);
        if (!JsonNode.DeepEquals(before.Notice, view.Notice)) Event("notice.changed", view.Notice);
        if (_options != Options.ToJsonString()) Event("options.changed", Options);
        if (_voice != _speech.Voice.ToJsonString()) Event("voice.changed", _speech.Voice);
        if (_spoken != _speech.Speech.ToJsonString()) Event("speech.changed", _speech.Speech);
        Remember();
    }

    private static JsonArray Ids(IEnumerable<string> ids) => new(ids.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());

    private static bool KeepsOrder(PhoneView before, PhoneView view)
    {
        var (old, now) = (before.Tasks.Select(t => t.Id).ToList(), view.Tasks.Select(t => t.Id).ToList());
        return old.Intersect(now).Concat(now.Except(old)).SequenceEqual(now);
    }

    private void Remember() => (_options, _voice, _spoken) = (Options.ToJsonString(), _speech.Voice.ToJsonString(), _speech.Speech.ToJsonString());

    /// <returns>False when the conversation is another one, or lost something in the middle.</returns>
    private bool TellMessages(PhoneView before, PhoneView view)
    {
        var known = before.Messages.ToDictionary(m => m.Id);
        // The oldest ones only leave the part that is watched here. The phone keeps them.
        var last = before.Messages.LastOrDefault();
        if (last != null && view.Messages.All(m => m.Id != last.Id)) return false;
        var stay = before.Messages.SkipWhile(m => view.Messages.All(n => n.Id != m.Id)).Select(m => m.Id).ToList();
        if (!view.Messages.Take(stay.Count).Select(m => m.Id).SequenceEqual(stay)) return false;
        foreach (var message in view.Messages)
        {
            if (!known.TryGetValue(message.Id, out var old) || !old.SameKind(message) || old.Status != "streaming" && old != message && (old.Text != message.Text || old.Status != message.Status))
            {
                Event("message.added", new() { ["message"] = message.ToJson() });
                continue;
            }
            var goesOn = message.Text.StartsWith(old.Text, StringComparison.Ordinal);
            if (message.Status != old.Status)
            {
                var ended = new JsonObject { ["messageId"] = message.Id, ["status"] = message.Status };
                if (message.Text != old.Text) ended["text"] = message.Text;
                Event("reply.ended", ended);
            }
            else if (message.Text.Length > old.Text.Length && goesOn) Event("reply.delta", new() { ["messageId"] = message.Id, ["text"] = message.Text[old.Text.Length..] });
            // An earlier part of the reply was written again.
            else if (!goesOn) Event("message.added", new() { ["message"] = message.ToJson() });
        }
        return true;
    }

    private JsonNode TaskForPeer(JsonObject task)
    {
        var copy = task.DeepClone().AsObject();
        if (!_board) copy.Remove("handoffChoices");
        return copy;
    }

    private JsonObject Snapshot()
    {
        var view = _shown!;
        var json = new JsonObject
        {
            ["messages"] = new JsonArray(view.Messages.Select(m => (JsonNode)m.ToJson()).ToArray()), ["hasMore"] = view.HasMore,
            ["tasks"] = new JsonArray(view.Tasks.Select(t => TaskForPeer(t.Task)).ToArray()), ["projects"] = view.Projects.DeepClone(),
            ["options"] = Options, ["turn"] = view.Turn.DeepClone(), ["voice"] = _speech.Voice, ["speech"] = _speech.Speech
        };
        if (_board) json["topOrder"] = Ids(view.TopOrder);
        foreach (var part in new[] { view.Agents, view.Notice })
            foreach (var (name, value) in part) json[name] = value?.DeepClone();
        return json;
    }

    private void Event(string type, JsonObject data)
    {
        _seq++;
        var text = Envelope(type, data, seq: _seq);
        var now = _now();
        _events.Enqueue((_seq, now, text));
        while (_events.Count > MostEvents || _events.Count > 0 && now - _events.Peek().At > KeepsEvents) _events.Dequeue();
        if (_greeted) Write(text);
    }

    // ---- Sending

    private string Envelope(string type, JsonObject? data, string? replyTo = null, long? seq = null)
    {
        var json = new JsonObject { ["v"] = 1, ["id"] = Guid.NewGuid().ToString("N"), ["type"] = type, ["at"] = PhoneTime.Text(_now()) };
        if (seq != null) json["seq"] = seq;
        if (replyTo != null) json["replyTo"] = replyTo;
        if (data != null) json["data"] = data.Parent == null ? data : data.DeepClone();
        var text = json.ToJsonString(PhoneJson.Options);
        // The caller may use it again.
        json.Remove("data");
        return text;
    }

    private void Send(string type, JsonObject? data = null, string? replyTo = null) => Write(Envelope(type, data, replyTo));

    private void Write(string text)
    {
        if (_peer is not { } peer) return;
        if (PhoneFrames.Split(text) is not { } frames)
        {
            Log.Warning("Phone access: a message for the phone is too long");
            return;
        }
        foreach (var frame in frames) peer.Send(frame);
    }

    /// <summary>A message that was accepted did not reach the agent after all.</summary>
    public void TellFailed(string clientId, string code)
    {
        if (!_greeted || _peer == null) return;
        Compare();
        Event("message.failed", new() { ["clientId"] = clientId, ["code"] = code });
    }

    // ---- Receiving

    private void OnFrame(string frame)
    {
        _heard = _now();
        JsonObject? json;
        try { json = _frames.Add(frame); }
        catch (InvalidDataException error)
        {
            Log.Warning($"Phone access: a frame could not be read ({error.Message})");
            Bad(null);
            return;
        }
        if (json == null) return;
        var (id, type) = (json.Text("id"), json.Text("type"));
        if (json.Number("v") != 1) { Send("error", new() { ["code"] = "unsupported_version" }, id); Detach(null); return; }
        if (id is not { Length: > 0 and <= 64 } || type == null || json["data"] is not (null or JsonObject)) { Bad(id); return; }
        var data = json["data"] as JsonObject ?? [];
        if (type == "hello") { Greet(id, data); return; }
        if (!_greeted) { Bad(id); return; }
        if (type == "ping") { Send("pong", replyTo: id); return; }
        if (type == "sync.request") { Compare(); SendSnapshot(); return; }
        Forget();
        if (_done.TryGetValue(id, out var done)) { Send(done.Type, (JsonObject?)done.Data?.DeepClone(), id); return; }
        if (!Allow()) { Send("error", new() { ["code"] = "rate_limited" }, id); return; }
        (string Type, JsonObject? Data) answer;
        try { answer = Carry(type, id, data); }
        catch (Exception error)
        {
            Log.Error($"Phone access: {type.Length switch { > 20 => "a message", _ => type }} could not be carried out", error);
            answer = Error("internal");
        }
        // The answer to a change of the board comes after the change, or after what made it impossible.
        if (type is "queue.pause" or "queue.move" or "draft.select" or "task.handoff") Update();
        _done[id] = (_now(), answer.Type, (JsonObject?)answer.Data?.DeepClone());
        Send(answer.Type, answer.Data, id);
        Update();
    }

    private void Bad(string? id)
    {
        Send("error", new() { ["code"] = "bad_message" }, id);
        if (++_badFrames >= MostBadFrames) Detach(null);
    }

    private void Forget()
    {
        var limit = _now() - Remembers;
        foreach (var id in _done.Where(d => d.Value.At < limit).Select(d => d.Key).ToList()) _done.Remove(id);
    }

    private bool Allow()
    {
        var elapsed = Stopwatch.GetElapsedTime(_refilled).TotalSeconds;
        _refilled = Stopwatch.GetTimestamp();
        _tokens = Math.Min(Burst, _tokens + elapsed * PerSecond);
        if (_tokens < 1) return false;
        _tokens--;
        return true;
    }

    private void Greet(string id, JsonObject data)
    {
        if (_greeted) { Bad(id); return; }
        // The connection already proved who it is. A phone that calls itself otherwise is confused.
        if (data.Text("deviceId") != Device) { Send("error", new() { ["code"] = "unauthorized" }, id); Detach(null); return; }
        var last = data.Number("lastSeq");
        var knows = data.Text("stream") == _stream && last is { } seq && seq <= _seq && (seq == _seq || _events.Count > 0 && _events.Peek().Seq <= seq + 1);
        var board = data.Flag("board") == true;
        // The replay for a pre-board connection lacks ordered lists.
        if (_board != board)
        {
            knows = false;
            _events.Clear();
            _board = board;
        }
        _speech.SupportsRelease = data.Text("app") == "skyreach-client/2";
        var virtualMic = data.Text("app") == "skyreach-client/2" &&
            data.Text("platform") == "iOS" && data.Flag("virtualMic2") == true;
        _speech.SupportsVirtualMic = virtualMic;
        _speech.Identify(data.Text("platform"), data.Text("deviceName"), knows);
        _speech.NegotiateAudio(data.Text("app") == "skyreach-client/2" ? data["audioChoices"] as JsonObject : null);
        _speech.Peer = _peer;
        // What has happened since becomes events, so the phone only gets what it missed.
        Compare();
        var capabilities = new JsonArray("wifiHandoff");
        if (_board) foreach (var name in new[] { "queuePause", "queueMove", "draftAssignment", "taskMarkRead", "taskVerify", "taskTopOrder", "taskHandoff" }) capabilities.Add(name);
        if (_speech.Scenes != null) { capabilities.Add("scenes"); capabilities.Add("audioPick"); }
        if (_speech.AudioChoices != null) capabilities.Add("audioChoices");
        if (virtualMic) capabilities.Add("virtualMic2");
        if (_speech.AudioEpoch.Length > 0 && data.Text("app") == "skyreach-client/2") capabilities.Add("audioRoute");
        if (_speech.CanListen) { capabilities.Add("voice"); capabilities.Add("voicePreparation"); }
        if (_speech.CanFreeMic) capabilities.Add("freeMic");
        if (_speech.CanRead) capabilities.Add("readAloud");
        if (data.Text("platform") == "iOS") capabilities.Add("voiceProcessing");
        Send("welcome", new()
        {
            ["stream"] = _stream, ["seq"] = _seq, ["hostName"] = _hostName, ["resumed"] = knows, ["capabilities"] = capabilities, ["heartbeatMs"] = HeartbeatMs
        }, id);
        if (knows) foreach (var (number, _, text) in _events) { if (number > last) Write(text); }
        _greeted = true;
        if (!knows) SendSnapshot();
    }

    /// <summary>It is no event of its own, but has the number of the last one.</summary>
    private void SendSnapshot() => Write(Envelope("snapshot", Snapshot(), seq: _seq));

    private static (string, JsonObject?) Error(string code) => ("error", new() { ["code"] = code });
    private static (string, JsonObject?) Result(string? problem) => problem == null ? ("ack", null) : Error(problem);

    private (string, JsonObject?) Carry(string type, string id, JsonObject data)
    {
        if (type is ("options.set" or "voice.start" or "speech.stop") && data.Text("audioEpoch") is { } epoch && epoch != _speech.AudioEpoch)
            return Error("conflict");
        switch (type)
        {
            case "message.send":
                if (data.Text("text") is not { } text || string.IsNullOrWhiteSpace(text)) return Error("bad_message");
                return text.Length > 100_000 ? Error("too_large") : Result(_desk.Send(new(Device, id, data.Text("input") ?? "typed"), text));
            case "reply.stop": return Result(_desk.StopReply());
            case "reply.continue": return data.Text("noticeId") is { } offer ? Result(_desk.Continue(offer)) : Error("bad_message");
            case "notice.dismiss": return data.Text("noticeId") is { } notice ? Result(_desk.DismissNotice(notice)) : Error("bad_message");
            case "history.get":
                if (data.Text("beforeId") is not { } before) return Error("bad_message");
                return _desk.History(before, (int)Math.Clamp(data.Number("limit") ?? 30, 1, 50)) is { } page
                    ? ("history.page", new() { ["messages"] = new JsonArray(page.Messages.Select(m => (JsonNode)m.ToJson()).ToArray()), ["hasMore"] = page.HasMore }) : Error("not_found");
            case "task.get": return data.Text("taskId") is not { } wanted ? Error("bad_message") : _desk.TaskDetail(wanted) is { } detail ? ("task.detail", detail) : Error("not_found");
            case "task.action":
                if (data.Text("action") == "markRead")
                {
                    if (!_board) return Error("unavailable");
                    if (data.Text("taskId") is not { Length: > 0 } resultId) return Error("bad_message");
                    // Only acknowledge a result fetched in this paired session. A fetch alone never reads it.
                    if (!_done.Values.Any(d => d.Type == "task.detail" && d.Data?.Text("taskId") == resultId && d.Data.Flag("isResult") == true))
                        return Error("conflict");
                    return Result(_desk.TaskAction(resultId, "markRead"));
                }
                if (data.Text("action") == "verify")
                    return !_board ? Error("unavailable") : data.Text("taskId") is { Length: > 0 } blocker ? Result(_desk.TaskAction(blocker, "verify")) : Error("bad_message");
                return (data.Text("taskId"), data.Text("action")) is ({ } task, "send" or "run" or "skip" or "retry" or "stop" or "dismiss")
                    ? Result(_desk.TaskAction(task, data.Text("action")!)) : Error("bad_message");
            case "queue.pause" or "queue.move" or "draft.select" or "task.handoff" when !_board: return Error("unavailable");
            case "task.handoff":
                return (data.Text("taskId"), data.Text("choiceId")) is ({ Length: > 0 } held, { Length: > 0 } choice)
                    ? Result(_desk.HandOffTask(held, choice)) : Error("bad_message");
            case "queue.pause":
                return (data.Text("projectKey"), data.Flag("paused")) is ({ } queue, { } paused) ? Result(_desk.PauseQueue(queue, paused)) : Error("bad_message");
            case "queue.move":
                return (data.Text("projectKey"), data.Text("taskId"), data.Text("relative"), data.Flag("after")) is ({ } line, { } moved, { } neighbor, { } after)
                    ? Result(_desk.MoveTask(line, moved, neighbor, after)) : Error("bad_message");
            case "draft.select":
                return (data.Text("taskId"), data.Text("field"), data.Text("value")) is ({ } draft, "hold" or "agentId" or "accountId" or "modelId" or "effort", { } value)
                    ? Result(_desk.SelectDraft(draft, data.Text("field")!, value)) : Error("bad_message");
            case "tasks.clear":
                if (data["taskIds"] is not JsonArray { Count: <= 500 } ids) return Error("bad_message");
                _desk.ClearTasks(ids.Select(i => i is JsonValue value && value.TryGetValue<string>(out var one) ? one : "").ToList());
                return Result(null);
            case "agent.select":
                return (data.Text("agentId"), data.Text("modelId")) is ({ } agent, { } model) ? Result(_desk.Select(agent, model, data.Text("effort"))) : Error("bad_message");
            case "options.set":
                if (data["phoneState"] is JsonObject state) _speech.ReportState(PhoneState.Read(state));
                if (data["scene"] is JsonObject actionData)
                    return data.Text("audioEpoch") == null ? Error("conflict") : Result(_speech.SceneAction(actionData));
                if (data["audioChoices"] is JsonObject edits)
                    return Result(_speech.ApplyAudio(edits));
                if (data.Text("preparingTurn") is { Length: > 0 and <= 64 } turn)
                {
                    if (data.Text("audioEpoch") == null || _speech.AudioOwner != "phone") return Error("conflict");
                    return Result(_speech.Prepare(turn));
                }
                if (data.Flag("processingActive") is { } processing)
                {
                    if (data.Text("audioEpoch") == null || _speech.AudioOwner != "phone") return Error("conflict");
                    _speech.ReportProcessing(processing);
                    return Result(null);
                }
                if (data.Text("readerId") is { } reader)
                    return data.Text("audioEpoch") == null ? Error("conflict") : Result(_speech.SelectReader(reader));
                if (data.Flag("preview") == true)
                    return data.Text("audioEpoch") == null ? Error("conflict") : Result(_speech.PreviewReader());
                if (data.Text("audioOwner") is { } action)
                {
                    if (data.Text("audioEpoch") == null) return Error("conflict");
                    return Result(_speech.SwitchAudio(action));
                }
                if (_speech.AudioOwner != "phone" && (data.Flag("readAloud") == true || data.Flag("freeMic") == true)) return Error("unavailable");
                if (data.Flag("autoScreenshots") == true || (data.Flag("readAloud") == true && !_speech.CanRead)) return Error("unavailable");
                if (data.Flag("freeMic") is { } free && _speech.SetFreeMic(free) is { } problem) return Error(problem);
                if (data.Flag("readAloud") is { } read)
                {
                    _speech.ReadAloud = read;
                }
                return Result(null);
            case "voice.start": return data.Text("turnId") is { Length: > 0 and <= 64 } start ? Result(_speech.Start(start)) : Error("bad_message");
            case "voice.stop": return data.Text("turnId") is { } stop ? Result(_speech.Stop(stop, data.Flag("commit") == true)) : Error("bad_message");
            case "speech.stop": _speech.StopReading(); return Result(null);
            default: return Error("bad_message");
        }
    }

    public void Dispose()
    {
        DropCandidate();
        Detach("shutdown");
        _speech.Changed -= Update;
        _speech.Dispose();
    }
}

internal static class PhoneTime
{
    public static string Text(DateTime time) => time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
