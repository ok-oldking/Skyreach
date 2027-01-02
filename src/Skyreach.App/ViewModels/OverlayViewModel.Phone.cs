using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Phone;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// The open chat as a paired phone sees and uses it. Text and audio have independent lifetimes.
/// </summary>
public sealed partial class OverlayViewModel
{
    /// <summary>What the main chat writes, for a voice on a phone. The second one is true at the end.</summary>
    internal event Action<string, bool>? PhoneReply;
    internal event Action? PhoneNextReply;
    internal event Action<string>? PhoneCodexReply;

    private readonly List<PhoneSpeech> _connectedPhones = [];
    private PhoneSpeech? _phoneAudio;
    private bool _releasing, _suspendSavedMic;
    internal string AudioEpoch { get; private set; } = Guid.NewGuid().ToString("N");
    public bool PcAudio => _host.PcAudio;
    public bool HasPhoneAudioControl => _connectedPhones.Count != 0;
    public VirtualMicPanel MicPanel => _host.MicPanel;
    internal PhoneSpeech? AudioOwner => _phoneAudio;
    internal bool HasPendingCapture => !UserIsQuiet;
    internal void ResumeFreeMic()
    {
        if (!MissingSpeechModel && !FreeMicOn) StartFreeMic();
    }

    internal void ReleaseForMic(PhoneSpeech phone)
    {
        _nextPhone = null;
        BeginRelease(phone);
    }

    internal void RestoreBeforeMic(PhoneSpeech previous, bool free) => ChangeRoute(() =>
    {
        if (!_connectedPhones.Contains(previous)) return;
        RouteAudio(previous);
        if (free) previous.SetFreeMic(true);
    });

    public bool CanSwitchAudio => !_releasing && ShownPhone is { SupportsRelease: true };
    private PhoneSpeech? _nextPhone;
    internal PhoneSpeech? ShownPhone => _phoneAudio ?? MicPanel.SourcePhone ?? _connectedPhones.FirstOrDefault();
    internal IReadOnlyList<PhoneSpeech> ConnectedPhones => _connectedPhones;
    public bool SwitchingAudio => _releasing;
    public string PlaybackLabel => _releasing ? T("Switching…") : MicPanel.Requested && ReadingOnPhone ? T("iPhone playback") :
        PcAudio || PhoneOnPc ? T("PC playback") : T("Phone mic + audio");
    public string AudioStatus => _releasing ? T("Switching…") : !PcAudio ? PhoneOnPc ? T("{0} → PC", _phoneAudio?.Kind ?? T("Phone")) : T("Phone audio") :
        MicPanel.Requested ? MicPanel.InputLabel + " · " + PlaybackLabel : T("Computer audio");
    public bool CanUseMic => !MicPanel.Waiting || IsDictating;
    internal bool RecordingNow => IsDictating || _phoneAudio?.Recording == true;

    private int _routeChanges;
    /// <summary>The route is between two states that no phone may act on.</summary>
    internal bool RouteChanging => _routeChanges > 0;

    /// <summary>
    /// A phone only learns of the result. It closes its microphone as soon as the PC seems to have the audio, and iOS does not let it open
    /// the microphone again in the background.
    /// </summary>
    internal T ChangeRoute<T>(Func<T> change)
    {
        _routeChanges++;
        try { return change(); }
        finally
        {
            if (--_routeChanges == 0)
                foreach (var phone in _connectedPhones.ToArray()) phone.NotifyAudio();
        }
    }

    internal void ChangeRoute(Action change) => ChangeRoute(() => { change(); return true; });

    internal void SelectAudio(PhoneSpeech? target) => ChangeRoute(() => MoveAudio(target));

    private void MoveAudio(PhoneSpeech? target)
    {
        if (_releasing) return;
        if (target == _phoneAudio)
        {
            // The phone keeps its audio, but no longer waits to become a virtual microphone.
            if (target != null && (MicPanel.Requested || MicPanel.Active))
            {
                LeaveVirtual(target);
                ShowAudio();
            }
            return;
        }
        if (target is { SupportsRelease: false } ||
            target != null && !_connectedPhones.Contains(target)) return;
        if (MicPanel.Busy && !RecordingNow)
        {
            ShowError("Waiting for the current recording to finish…");
            return;
        }
        if (MicPanel.Requested || MicPanel.Active) LeaveVirtual(target);
        if (_phoneAudio == null)
        {
            if (target != null) ChooseAudio(target, "phone");
            return;
        }
        if (!_phoneAudio.SupportsRelease) return;
        _nextPhone = target;
        ChooseAudio(_phoneAudio, "pc");
    }

    private void LeaveVirtual(PhoneSpeech? target)
    {
        _host.Store.Update(s =>
        {
            s.AudioChoices.SuspendVirtual();
            s.AudioChoices.Owner = target == null ? "pc" : "phone";
            s.AudioChoices.Device = (target ?? _phoneAudio)?.Device;
        });
        MicPanel.ClearVirtual();
    }

    /// <summary>The phone is already releasing its audio. Leave it on the PC afterwards.</summary>
    internal void ReleaseToPc() => _nextPhone = null;

    // As the virtual microphone it only plays. The PC still has the audio and reads through it.
    internal string Owner(PhoneSpeech phone) => _phoneAudio == null ? MicPanel.Speaker == phone ? "phone" : "pc" :
        _phoneAudio != phone ? "other" : _releasing ? "releasing" : "phone";

    internal void PhonePresence(PhoneSpeech phone, bool connected)
    {
        MicPanel.Presence(phone, connected);
        if (connected)
        {
            _connectedPhones.Add(phone);
            PollDevices();
            var saved = Settings.AudioChoices;
            if (phone.SyncChoices && phone.Selected) ApplySavedAudio(phone, reconnecting: true);
            else if (_connectedPhones.Count == 1 && !phone.ChosePc && !MicPanel.Active &&
                     saved.Virtual != true && (saved.Owner == null || !phone.SyncChoices && saved.Device == null && saved.Virtual == null)) RouteWhenQuiet(phone);
            else ShowAudio();
        }
        else
        {
            _connectedPhones.Remove(phone);
            if (_nextPhone == phone) _nextPhone = null;
            if (_phoneAudio == phone) RouteAudio(_nextPhone);
            else ShowAudio();
        }
    }

    // A hello can arrive halfway through dictation. Only this live connection may
    // take priority afterwards, and a newer manual route supersedes its claim.
    private void RouteWhenQuiet(PhoneSpeech phone)
    {
        if (!HasPendingCapture) { RouteAudio(phone); return; }
        ShowAudio();
        var peer = phone.Connection;
        var epoch = AudioEpoch;
        DispatcherTimer.Run(() =>
        {
            if (_host.IsClosing || phone.Connection != peer || AudioEpoch != epoch ||
                MicPanel.Active || MicPanel.Requested || Settings.AudioChoices is { Owner: "pc", Virtual: false }) return false;
            if (HasPendingCapture) return true;
            RouteAudio(phone);
            return false;
        }, TimeSpan.FromMilliseconds(150));
    }

    internal string? ChooseAudio(PhoneSpeech phone, string action)
    {
        if (!_connectedPhones.Contains(phone)) return "unavailable";
        if (action == "mic.retry" && phone.SyncChoices && phone.Selected)
        {
            ApplySavedAudio(phone);
            return null;
        }
        if (action.StartsWith("mic.", StringComparison.Ordinal)) return MicPanel.Control(phone, action);
        if (action == "released" && _releasing && _phoneAudio == phone)
        {
            FinishRelease(phone);
            return null;
        }
        if (MicPanel.Active || _releasing) return "busy";
        if (action == "phone" && _phoneAudio == null)
        {
            SaveRoute(phone, "phone");
            phone.ChosePc = false;
            RouteAudio(phone);
            return null;
        }
        if (action != "pc" || _phoneAudio != phone) return "conflict";
        SaveRoute(_nextPhone ?? phone, _nextPhone == null ? "pc" : "phone");
        BeginRelease(phone);
        return null;
    }

    private void BeginRelease(PhoneSpeech phone)
    {
        // Keep PC capture and playback off until the client has stopped its tracks.
        phone.ChosePc = _releasing = true;
        AudioEpoch = Guid.NewGuid().ToString("N");
        phone.EnableAudio(false);
        ShowAudio();
        var epoch = AudioEpoch;
        DispatcherTimer.RunOnce(() =>
        {
            if (_host.IsClosing || !_releasing || _phoneAudio != phone || AudioEpoch != epoch) return;
            Log.Warning("The phone did not confirm that it released the audio. The switch goes on without it.");
            FinishRelease(phone);
        }, ReleaseLimit);
    }

    /// <summary>A phone that never answers must not block the microphone mode and every device for good.</summary>
    internal TimeSpan ReleaseLimit = TimeSpan.FromSeconds(10);

    private void FinishRelease(PhoneSpeech phone)
    {
        RouteAudio(_nextPhone);
        MicPanel.Advance();
        if (_phoneAudio == null && phone.SyncChoices && phone.Selected) ApplySavedAudio(phone);
    }

    private void RouteAudio(PhoneSpeech? next) => ChangeRoute(() => TakeRoute(next));

    private void TakeRoute(PhoneSpeech? next)
    {
        _holding = false;
        _remoteTalk = null;
        _releasing = false;
        _nextPhone = null;
        if (next != null) next.ChosePc = false;
        AudioEpoch = Guid.NewGuid().ToString("N");
        _phoneAudio?.EnableAudio(false);
        StopPlayback(announce: false);
        _phoneAudio = next;
        if (next != null)
        {
            _suspendSavedMic = true;
            StopFreeMic();
            CancelTalking();
            if (Dictation == DictationPhase.Finishing) CancelDictation("");
        }
        _host.SetAudioOwner(next);
        _host.Platform.Hotkeys.SetTalkBlocked(FreeMicOn);
        next?.EnableAudio(true);
        if (next is { SyncChoices: true, Selected: true } && Settings.AudioChoices is { Owner: "phone", Free: true, Virtual: not true, FreeOnVirtual: false })
            next.SetFreeMic(true);
        ShowAudio();
    }

    private void ShowAudio()
    {
        MicPanel.RouteReading();
        RefreshScene();
        MicPanel.Refresh();
        OnPropertyChanged(nameof(PcAudio));
        OnPropertyChanged(nameof(ReadAloudTip));
        OnPropertyChanged(nameof(FreeMicTip));
        OnPropertyChanged(nameof(FreeMicSelected));
        OnPropertyChanged(nameof(CanUseMic));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(HasPhoneAudioControl));
        OnPropertyChanged(nameof(CanSwitchAudio));
        OnPropertyChanged(nameof(SwitchingAudio));
        OnPropertyChanged(nameof(PlaybackLabel));
        OnPropertyChanged(nameof(AudioStatus));
        foreach (var phone in _connectedPhones) phone.NotifyAudio();
    }
    /// <summary>The newest reply was stopped.</summary>
    internal event Action? PhoneReplyDropped;
    /// <summary>A message of a phone that was accepted never reached the agent.</summary>
    internal event Action<PhoneOrigin, string>? PhoneMessageLost;

    /// <summary>The question on the screen came from this phone.</summary>
    private PhoneOrigin? _phoneQuestion;

    private bool LosePhoneMessage(ChatRequest? request)
    {
        if (request?.Origin is not { } origin) return false;
        PhoneMessageLost?.Invoke(origin, "agent_error");
        return true;
    }

    private void NotePhoneQuestion(PhoneOrigin? origin)
    {
        _phoneQuestion = origin;
        Desk?.NoteQuestion(origin);
    }

    /// <summary>Like a message from the box or from speech here. Returns an error code of the phone protocol, or null.</summary>
    internal string? SendFromPhone(PhoneOrigin origin, string text, byte[]? audio = null, string? heard = null, bool freeMic = false,
        string? transcript = null)
    {
        text = text.Trim();
        if (InSetup) return "unavailable";
        if (Session is not { } tab || _stopping || FollowUp != null) return "busy";
        if (text.Length == 0 && audio == null) return "bad_message";
        if (audio != null && !_host.UsesDirectAudio) return "unavailable";
        if (origin.Input == "typed" && audio == null && _host.Agents.AnswerCommand(text) is { } decision)
        {
            SetStatus(decision);
            return null;
        }
        Log.Info($"Send requested by a phone tab={tab.Id} characters={text.Length}");
        var request = new ChatRequest(tab.Id, text, [], audio, freeMic)
        {
            Origin = origin, Heard = heard, Transcript = transcript, Stamp = Submission(text, origin.Input == "voice" || audio != null, freeMic)
        };
        if (HandleGuideEdit(request)) return null;
        if (!IsReplyPending) StartReply(request);
        else if (origin.Input == "voice") _ = SteerAsync(request);
        else
        {
            FollowUp = request;
            InterruptReply();
        }
        return null;
    }

    internal PhoneDesk? Desk { get; private set; }
    internal PhoneDesk CreateDesk() => Desk ??= new PhoneDesk(this, _host);

    /// <summary>Translates between the overlay and the phone protocol.</summary>
    internal sealed partial class PhoneDesk : IPhoneDesk
    {
        private const int Shown = 30, MostCharacters = 200_000;
        private static readonly TimeSpan UsageLasts = TimeSpan.FromMinutes(10);
        private readonly OverlayViewModel _vm;
        private readonly AppHost _host;
        // Keep the positional cursor for paging and deltas. Event identity follows the message itself.
        private string _epoch = NewEpoch();
        private sealed class MessageEvent(PhoneOrigin? origin = null)
        {
            public readonly string Id = Guid.NewGuid().ToString("N");
            public readonly string At = PhoneTime.Text(DateTime.UtcNow);
            public readonly PhoneOrigin? Origin = origin;
        }
        private readonly ConditionalWeakTable<ChatMessage, MessageEvent> _events = new();
        private MessageEvent _question = new(), _reply = new();
        private readonly Dictionary<string, AgentModels> _models = [];
        private DateTime _usageRead, _tasksRead;
        private IReadOnlyList<(string, JsonObject)> _tasks = [];
        private bool _tasksChanged = true;

        public PhoneDesk(OverlayViewModel vm, AppHost host)
        {
            (_vm, _host) = (vm, host);
            vm.History.CollectionChanged += (_, change) =>
            {
                if (change.Action == NotifyCollectionChangedAction.Replace)
                {
                    // Caption corrections replace the immutable message in place.
                    if (change.OldItems?[0] is ChatMessage old && change.NewItems?[0] is ChatMessage next &&
                        old.Role == next.Role && _events.TryGetValue(old, out var previous))
                        _events.GetValue(next, _ => previous);
                }
                else if (change.Action != NotifyCollectionChangedAction.Add || change.NewStartingIndex != vm.History.Count - 1)
                {
                    _epoch = NewEpoch();
                    if (change.Action == NotifyCollectionChangedAction.Reset) NoteQuestion(null);
                }
            };
            host.Agents.Changed += () => _tasksChanged = true;
            host.Agents.AccountsChanged += () =>
            {
                if (_usageRead == default) return;
                _usageRead = default;
                Refresh();
            };
            // A decision can leave the overlay before the command's continuation raises Changed.
            vm.PendingChanged += (_, _) => _tasksChanged = true;
        }

        private static string NewEpoch() => Guid.NewGuid().ToString("N")[..8];
        internal void NoteQuestion(PhoneOrigin? origin) => (_question, _reply) = (new(origin), new());

        internal void RestoreExchange(ChatMessage? question, ChatMessage? reply)
        {
            MessageEvent Restore(ChatMessage? message) => message == null ? new() : _events.GetValue(message, static _ => new());
            (_question, _reply) = (Restore(question), Restore(reply));
        }

        internal void Archive(ChatMessage? question, ChatMessage? reply)
        {
            if (question != null) _events.Add(question, _question);
            if (reply != null) _events.Add(reply, _reply);
            NoteQuestion(null);
        }

        /// <summary>A phone has connected: read what is only read when somebody looks.</summary>
        public void Refresh()
        {
            _tasksChanged = true;
            foreach (var provider in ChatProviders.All.Where(p => !_vm.SingleAgent || p.App == _host.Provider.App)) _ = ReadModelsAsync(provider.App);
            ReadUsage();
        }

        private void ReadUsage()
        {
            if (DateTime.UtcNow - _usageRead < UsageLasts) return;
            _usageRead = DateTime.UtcNow;
            _vm.LookAtUsageCommand.Execute(_vm.SingleAgent && _vm.ChatUsage is { } main ? new[] { main } : _vm.UsageAgents);
        }

        private async Task ReadModelsAsync(string app)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try { _models[app] = await Task.Run(() => _host.Agents.ModelsAsync(app, false, limit.Token), limit.Token); }
            // An agent that is not installed has none.
            catch (Exception error)
            {
                if (app == ChatProviders.DeepSeekHarness.App) _models.Remove(app);
                Log.Debug($"The models of {app} could not be read for a phone ({error.GetType().Name})");
            }
        }

        // ---- Messages

        private string Id(int index) => $"{_epoch}-{index}";

        private PhoneMessage Message(int index, ChatMessage message, MessageEvent? current = null, string status = "complete")
        {
            var identity = current ?? _events.GetValue(message, static _ => new());
            var json = new JsonObject { ["role"] = message.IsUser ? "user" : message.IsReport ? "report" : message.IsDivider ? "divider" : "assistant",
                ["at"] = identity.At, ["eventId"] = identity.Id };
            if (message.IsUser && identity.Origin is { } origin)
            {
                json["input"] = origin.Input;
                if (origin.ClientId != null) json["clientId"] = origin.ClientId;
            }
            if (message.IsUser)
            {
                var voice = message.IsVoice || identity.Origin?.Input == "voice";
                json["isVoice"] = voice;
                if (voice) json["input"] = "voice";
            }
            if (message.Task is { } task) json["report"] = Report(_host.Agents.ReviewedReport(task));
            var text = message.Text.Length == 0 && message.Attachments.Count > 0 ? Attachment.Names(message.Attachments) : message.IsReply && !message.IsApproval ? Core.Localization.ProductName.Assistant(message.Text) : message.Text;
            return new(Id(index), text.Length > MostCharacters ? text[..MostCharacters] + "…" : text, status, json);
        }

        private JsonObject Report(TaskReport report) => new()
        {
            ["id"] = report.Id, ["title"] = report.Title,
            ["stage"] = report.IsHere ? "working" : report.IsPrompt ? "needsUser" : report.IsUnresolved ? "unresolved" : report.IsDone ? "completed" : report.IsStopped ? "stopped" : report.IsIncomplete || report.IsUnverified ? "unverified" : "failed",
            ["agent"] = report.App == _vm.OnlyAccountName ? "" : report.App, ["project"] = report.Project, ["owner"] = report.Work?.Owner, ["disposition"] = report.Disposition, ["reviewedBy"] = report.ReviewedBy,
            ["detail"] = report.Problem.Length > 0 ? _vm.Explain(report.Problem, report.App) : report.Disposition == "archived" ? ReviewedLabel(report) : report.VisibleAttention ?? ""
        };

        /// <summary>The conversation from an index on, with the question and the reply that are not part of the history yet.</summary>
        private List<PhoneMessage> Messages(int from, int to)
        {
            var list = new List<PhoneMessage>();
            var count = _vm.History.Count;
            for (var i = Math.Max(0, from); i < Math.Min(count, to); i++) list.Add(Message(i, _vm.History[i]));
            if (to <= count) return list;
            if (_vm.HasPrompt)
                list.Add(Message(count++, _vm.CurrentQuestion(), _question));
            if (_vm.ReplyText.Length > 0)
                list.Add(Message(count, new ChatMessage("assistant", _vm.ReplyText) { IsApproval = _vm.IsApprovalReply }, _reply, _vm.IsReplyPending ? "streaming" : _vm._continueStopped ? "stopped" : _vm.CanContinue ? "interrupted" : "complete"));
            return list;
        }

        public string? ReplyId => _vm.ReplyText.Length == 0 ? null : Id(_vm.History.Count + (_vm.HasPrompt ? 1 : 0));

        /// <summary>As many of the last ones as fit into one message to the phone.</summary>
        private static List<PhoneMessage> Fitting(List<PhoneMessage> messages)
        {
            var (first, characters) = (messages.Count, 0);
            while (first > 0 && (characters += messages[first - 1].Text.Length) <= MostCharacters + 1 || first == messages.Count && first > 0) first--;
            return messages[first..];
        }

        public PhoneView Look()
        {
            ReadUsage();
            var start = Math.Max(0, _vm.History.Count - Shown);
            var all = Messages(start, int.MaxValue);
            var messages = Fitting(all);
            return new(messages, start > 0 || messages.Count < all.Count, Tasks(), Agents(), Turn(), Notice())
            {
                Projects = Projects(),
                TopOrder = [.. _vm.ActiveTasks.Select(t => t.Id)]
            };
        }

        public (IReadOnlyList<PhoneMessage> Messages, bool HasMore)? History(string beforeId, int limit)
        {
            if (!beforeId.StartsWith(_epoch + "-", StringComparison.Ordinal) || !int.TryParse(beforeId[(_epoch.Length + 1)..], out var before) || before < 0 || before > _vm.History.Count) return null;
            var start = Math.Max(0, before - limit);
            var messages = Fitting(Messages(start, before));
            return (messages, before - messages.Count > 0);
        }

        // ---- Tasks

        internal void TasksChanged() => _tasksChanged = true;

        private IReadOnlyList<(string, JsonObject)> Tasks()
        {
            // What a task writes raises no event.
            if (!_tasksChanged && DateTime.UtcNow - _tasksRead < TimeSpan.FromSeconds(1)) return _tasks;
            (_tasksChanged, _tasksRead) = (false, DateTime.UtcNow);
            var top = _vm.ActiveTasks.Select(t => t.Id).ToHashSet();
            var items = _vm.Tasks.ToDictionary(t => t.Id);
            List<(string, JsonObject)> rows = [];
            foreach (var task in _vm._taskSnapshot)
            {
                if (rows.Count >= 200 && !top.Contains(task.Id)) continue;
                if (!items.TryGetValue(task.Id, out var item)) continue;
                // Progress can change between board refreshes.
                var current = task.Stage == AgentTaskStage.Working ? task with { Step = _host.Agents.StepOf(task.Id) } : task;
                rows.Add((task.Id, TaskOf(current, item)));
            }
            // The main chat lookup is a temporary card outside the agent scheduler.
            if (_vm._searchCard is { } search && _vm._searchStarted is { } started)
                rows.Add((search.Id, new JsonObject
                {
                    ["id"] = search.Id, ["title"] = search.Summary, ["stage"] = "working", ["tab"] = "running",
                    ["agent"] = "", ["project"] = "", ["step"] = search.State, ["detail"] = "", ["needsUser"] = false,
                    ["startedAt"] = PhoneTime.Text(started), ["actions"] = new JsonArray(), ["pendingActions"] = new JsonArray(),
                    ["hasBegun"] = true, ["topReport"] = false, ["lookup"] = true
                }));
            return _tasks = rows;
        }

        private JsonObject TaskOf(AgentTaskView task, TaskItem item)
        {
            var actions = new JsonArray();
            if (item.CanSend) actions.Add("send");
            if (item.CanRun) { actions.Add("run"); actions.Add("skip"); }
            if (item.CanRetry) actions.Add("retry");
            if (item.CanStop) actions.Add("stop");
            if (item.CanDismiss) actions.Add("dismiss");
            var json = new JsonObject
            {
                ["id"] = task.Id, ["title"] = task.Summary.Length > 0 ? task.Summary : task.Title, ["stage"] = StageOf(task), ["agent"] = task.App == _host.Agents.Roster.Only ? "" : task.AppName, ["project"] = task.Project,
                ["owner"] = task.Work?.Owner, ["handling"] = task.Work?.Handling, ["needsUser"] = item.NeedsUser,
                ["step"] = task.Step?.Text ?? "", ["detail"] = item.Detail, ["startedAt"] = PhoneTime.Text(task.Since), ["actions"] = actions
            };
            if (task.Ended is { } ended) json["endedAt"] = PhoneTime.Text(ended);
            if (task.DispatchAt is { } at) json["dispatchAt"] = PhoneTime.Text(at);
            AddBoard(json, task, item);
            return json;
        }

        internal static string StageOf(AgentTaskView task) => task.Stage switch
        {
            AgentTaskStage.Unconfirmed => task.Ended == null ? "needsUser" : "unverified",
            AgentTaskStage.Unfinished => "unverified",
            AgentTaskStage.NoLongerFollowed => "stopped",
            var stage => char.ToLowerInvariant(stage.ToString()[0]) + stage.ToString()[1..]
        };

        public JsonObject? TaskDetail(string id)
        {
            static string Cut(string text, int length) => text.Length > length ? text[..length] + "…" : text;
            JsonObject Detail(string request, string text, bool result) => new() { ["taskId"] = id, ["request"] = Cut(request, 50_000), ["text"] = Cut(text, MostCharacters), ["isResult"] = result };
            if ((_vm.ReadTask ?? _host.Agents.Read)(id) is { } content) return Detail(content.Request, content.Text, content.IsResult);
            // Skyreach may no longer have it, but the report in the conversation says it all.
            var report = _vm.History.Select(m => m.Task).Append(_vm.PromptTask).LastOrDefault(t => t?.Id == id);
            return report == null ? null : Detail(report.Request, report.Result, (report.IsDone || report.IsIncomplete || report.IsUnresolved) && report.Result.Length > 0);
        }

        public string? TaskAction(string id, string action)
        {
            if (action == "markRead")
            {
                if (Current(id) == null) return "not_found";
                return Changed(_host.Agents.TryMarkResultRead(id));
            }
            if (_vm.Tasks.FirstOrDefault(t => t.Id == id) is not { } task) return "not_found";
            var (allowed, command) = action switch
            {
                "send" => (task.CanSend, (IRelayCommand<TaskItem>)_vm.SendDraftCommand),
                "run" => (task.CanRun, _vm.RunLateTaskCommand),
                "skip" => (task.CanRun, _vm.SkipLateTaskCommand),
                "retry" => (task.CanRetry, _vm.RetryTaskCommand),
                "stop" => (task.CanStop, _vm.StopTaskCommand),
                "dismiss" => (task.CanDismiss, _vm.DismissTaskCommand),
                _ => (false, _vm.DismissTaskCommand)
            };
            if (!allowed) return "conflict";
            command.Execute(task);
            _tasksChanged = true;
            return null;
        }

        public void ClearTasks(IReadOnlyList<string> ids)
        {
            // An older phone takes a blocker for finished. Clearing the history must not hide it.
            _vm.DismissAll(_vm.Tasks.Where(t => t is { CanDismiss: true, IsBlocker: false } && ids.Contains(t.Id)));
            _tasksChanged = true;
        }

        // ---- Agents

        private JsonObject Agents()
        {
            var agents = new JsonArray();
            foreach (var provider in ChatProviders.All.Where(p => !_vm.SingleAgent || p.App == _host.Provider.App))
            {
                var choice = provider.SavedModel?.Invoke(_host.Settings) ?? new();
                var list = _models.GetValueOrDefault(provider.App);
                var models = new JsonArray();
                void Add(string id, string name, IReadOnlyList<string> efforts)
                {
                    if (models.All(m => (string?)m!["id"] != id)) models.Add(new JsonObject { ["id"] = id, ["name"] = name, ["efforts"] = new JsonArray(efforts.Select(e => (JsonNode)JsonValue.Create(e)).ToArray()) });
                }
                var dsh = provider == ChatProviders.DeepSeekHarness;
                if (!dsh || list?.DefaultAvailable == true) Add("", T("Default"), list?.AnyEfforts ?? []);
                if (list != null)
                {
                    foreach (var tier in AgentModels.TierNames)
                        if (list.Tiers.TryGetValue(tier, out var model)) Add(AgentModels.OfTier(tier), AgentModelPicker.Title(new ModelOption(AgentModels.OfTier(tier), model.Name)), model.Efforts);
                    foreach (var model in list.Models) Add(model.Id, model.Name, model.Efforts);
                }
                if (!dsh && choice.Model.Length > 0) Add(choice.Model, AgentModels.Tier(choice.Model) is { } chosenTier ? AgentModelPicker.TierName(chosenTier) : choice.Model, choice.Effort.Length > 0 ? [choice.Effort] : []);
                var now = DateTime.UtcNow;
                var limits = (_vm.UsageOf(provider.App)?.Limits?.Limits ?? []).Where(l => l.Resets == null || l.Resets > now).Select(l =>
                {
                    var json = new JsonObject { ["label"] = string.Join(" · ", new[] { l.Group, Window(l.Minutes) }.Where(p => p.Length > 0)), ["usedPercent"] = (int)Math.Clamp(Math.Round(100 - l.Left), 0, 100) };
                    if (l.Resets is { } resets) json["resetsAt"] = PhoneTime.Text(resets);
                    return (JsonNode)json;
                });
                agents.Add(new JsonObject { ["id"] = IdOf(provider), ["name"] = provider.Name, ["models"] = models, ["limits"] = new JsonArray(limits.ToArray()) });
            }
            var chosen = _host.ChatModel;
            var selection = new JsonObject { ["agentId"] = IdOf(_host.Provider), ["modelId"] = chosen.Model };
            if (chosen.Effort.Length > 0) selection["effort"] = chosen.Effort;
            return new() { ["agents"] = agents, ["selection"] = selection, ["assistantName"] = ProductName.Current };
        }

        private static string IdOf(ChatProvider provider) => provider.Id;

        public string? Select(string agent, string model, string? effort)
        {
            if (ChatProviders.All.FirstOrDefault(p => IdOf(p) == agent) is not { } provider) return "not_found";
            var (list, level) = (_models.GetValueOrDefault(provider.App), effort ?? "");
            var saved = provider.SavedModel?.Invoke(_host.Settings) ?? new();
            // Only what the agent offers, or what is chosen already.
            if (saved != new ModelChoice(model, level) && (model.Length > 0 || level.Length > 0))
            {
                if (list == null) return "unavailable";
                if (list.Efforts(model) is not { } efforts) return "not_found";
                if (level.Length == 0 && list.Find(model)?.NeedsEffort == true) level = efforts.Contains("medium") ? "medium" : efforts[0];
                if (level.Length > 0 && !efforts.Contains(level)) return "not_found";
            }
            if (provider != _host.Provider && !_host.SwitchProvider(provider)) return "busy";
            _host.ChooseChatModel(new(model, level));
            return null;
        }

        // ---- The reply

        private JsonObject Turn()
        {
            var state = _vm._stopping ? "stopping" : !_vm.IsReplyPending ? "idle" : _vm.ReplyActivity == T("Sending…") ? "sending" : _vm.ReplyText.Length == 0 && _vm.ReplyActivity == T("Waiting for the reply…") ? "waiting" : "working";
            return new() { ["state"] = state, ["detail"] = state == "idle" ? "" : _vm.ReplyActivity };
        }

        public string? StopReply()
        {
            if (!_vm.IsReplyPending && !_vm.WorksInBackground) return "conflict";
            _vm.Stop();
            return null;
        }

        private (string Id, string Text, string Level, bool CanContinue) _notice = ("", "", "", false);
        private string _dismissed = "";

        private JsonObject Notice()
        {
            var (text, level, canContinue) = _vm.ChatNotice.Length > 0 ? (_vm.ChatNotice, _vm.CanContinue ? "warning" : "info", _vm.CanContinue)
                : _vm is { StatusIsError: true, Status.Length: > 0 } ? (_vm.Status, "error", false)
                : _vm is { IsConnected: false, ConnectionStatus.Length: > 0 } && _vm.HasStarted ? (_vm.ConnectionStatus, "warning", false) : ("", "", false);
            if (text != _dismissed) _dismissed = "";
            if (text.Length == 0 || _dismissed.Length > 0)
            {
                _notice = ("", "", "", false);
                return [];
            }
            if ((_notice.Text, _notice.Level, _notice.CanContinue) != (text, level, canContinue)) _notice = (NewEpoch(), text, level, canContinue);
            return new() { ["notice"] = new JsonObject { ["id"] = _notice.Id, ["text"] = text, ["level"] = level, ["canContinue"] = canContinue } };
        }

        public string? DismissNotice(string noticeId)
        {
            if (_notice.Id != noticeId || noticeId.Length == 0) return "conflict";
            if (_notice.Text == _vm.ChatNotice) _vm.DismissNoticeCommand.Execute(null);
            // An error stays on this PC until something else happens here.
            else _dismissed = _notice.Text;
            return null;
        }

        public string? Continue(string noticeId)
        {
            if (_notice.Id != noticeId || !_notice.CanContinue || !_vm.CanContinue || _vm.IsReplyPending || _vm._stopping || _vm.Session == null) return "conflict";
            _vm.ContinueReplyCommand.Execute(null);
            return null;
        }

        public string? Send(PhoneOrigin origin, string text) => _vm.SendFromPhone(origin, text);
        public IPhoneSpeech CreateSpeech(string device) => new PhoneSpeech(device, _host, _vm, this);
    }
}
