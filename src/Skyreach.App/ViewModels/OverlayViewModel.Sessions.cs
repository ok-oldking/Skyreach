using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// The user has one conversation. Behind it, Skyreach shortens the session of the agent in a pause, and goes on in a new session when another agent
/// takes over, when a session cannot go on, or when it is long and has rested. The messages stay on the screen.
/// </summary>
public sealed partial class OverlayViewModel
{
    /// <summary>The conversation on the screen comes from a session before the open one.</summary>
    /// <param name="provider">The agent that it ran with.</param>
    /// <param name="chat">Its session, to go back to it, or "".</param>
    private sealed class Handover(string provider, string chat)
    {
        public readonly string Provider = provider, Chat = chat;
        /// <summary>What the agent gets with the next message. Null until it is needed.</summary>
        public string? Note;
        /// <summary>The line in the conversation is there.</summary>
        public bool Marked;
        /// <summary>The agent has the note.</summary>
        public bool Delivered;
        /// <summary>The message that the session before could not take.</summary>
        public ChatRequest? Resend;
    }

    private Handover? _handover;
    // The agent was asked for a new session. Until it is there, messages wait.
    private bool _moving;
    private bool _askedAgain;
    // Another new session would not help if this one has never answered.
    private bool _sessionAnswers;
    private ChatRequest? _lastRequest;
    private DateTime? _lastReply;
    private readonly CompactionPlan _plan = new();
    private bool _compacting, _compactionTried;

    // Which sessions the conversation went through

    /// <summary>What belongs to one conversation, whichever agent, model or account ran it.</summary>
    internal ConversationLedger Lines { get; }
    internal ConversationHistory Past { get; }
    /// <summary>The conversation on the screen, or null while no session of it has an ID.</summary>
    private string? _line;
    private DateTimeOffset? _unnamedHuman;

    private ChatRequest ForDelivery(ChatRequest request, bool retry = false, MessageStamp? joining = null)
    {
        if (request.Stamp is not { } stamp) return request;
        // A retry into a fresh session keeps its original gap, even if the previous server accepted it first.
        if (retry) return request with { Stamp = stamp with { Fresh = true } };
        var line = Lines.Get(_line);
        var part = line?.Parts.FirstOrDefault(p => p.App == _host.Provider.App && p.Chat == _chatId);
        var previous = _unnamedHuman ?? line?.LastHuman;
        // Steering can start before SendFinished reaches the UI. A successful join implies that turn arrived.
        // If it fails, Hand calculates the gap again when the queued message actually goes out.
        if (joining != null && (previous == null || joining.Sent > previous))
            return request with { Stamp = stamp with { Previous = joining.Sent, Fresh = _compacting } };
        var fresh = _compacting || (_unnamedHuman == null && part?.NeedsDate != false);
        return request with { Stamp = stamp with { Previous = previous, Fresh = fresh } };
    }

    private void NoteDelivery(ChatRequest? request)
    {
        if (_chatId.Length > 0) Lines.Use(_host.Provider.App, _chatId, request?.Stamp?.Sent);
        else if (request?.Stamp is { } stamp && (_unnamedHuman == null || stamp.Sent > _unnamedHuman)) _unnamedHuman = stamp.Sent;
    }

    private void ShowLine(string? line)
    {
        _host.Guide.ContextChanged();
        _line = line;
        _host.Agents.Conversation = line;
        RestoreResults();
        RefreshGuideCard();
        Control.ShowMcp(line);
        ReturnInterrupted();
        Past.Show(line, _host.Provider.App, _chatId);
    }

    /// <summary>The open session has its ID now.</summary>
    private void NameLine() => ShowLine(Lines.Open(_line, _host.Provider.App, _chatId,
        _handover is not { } from ? "copied" : from.Provider == _host.Provider.Id ? "new_session" : "switched", used: Session?.History is { Count: > 0 },
        trackCompactions: Session?.IsNew == true && _host.Chat is IApiUsageSource));

    private string Note(IReadOnlyList<ChatMessage> messages) =>
        HandoverNote.Compose(messages, [], _host.Chat is IToolChat ? Lines.Get(_line)?.Parts.LastOrDefault(p => p.Used)?.Number ?? 0 : 0);

    /// <summary>The other agent can take a while to open a session, or cannot open one at all. Skyreach may be closed before that.</summary>
    private void KeepForSwitch()
    {
        if (_handover is { } from && from.Provider != _host.Provider.Id && HasConversation) SaveConversation("", Conversation());
    }

    private void SaveConversation(string chat, IReadOnlyList<ChatMessage> messages) => new SavedConversation(_host.Provider.Id, chat, messages) { Line = _line ?? "" }.Save();

    // Another agent takes over

    /// <summary>Another agent runs the main chat from now on, or takes it back.</summary>
    public void SelectAgent(ChatProvider provider)
    {
        if (!_host.SwitchProvider(provider)) ShowError("Wait until the reply and your message are finished, then change the agent.");
    }

    // For an empty conversation, whether the user had one open that they started on purpose.
    private bool _staysEmpty;

    private void OnChatChanging()
    {
        _staysEmpty = Session != null;
        if (_quotaResend is { } retry)
        {
            // The question is already on screen. Only earlier messages belong in the handover.
            _handover = new(_host.Provider.Id, _chatId) { Resend = retry };
            LeaveSession();
            _moving = true;
            return;
        }
        if (!HasConversation)
        {
            _handover = null;
            OnChatSessionChanged(null);
            return;
        }
        if (_handover is not { Marked: false }) _handover = new(_host.Provider.Id, _chatId);
        _handover.Note = null;
        LeaveSession();
    }

    /// <summary>The chat that an agent opens when it takes over. Null for the one that it had last.</summary>
    private string? ChatToOpen(ChatProvider provider) =>
        _handover is { } from ? from.Provider == provider.Id ? from.Chat : "" : _staysEmpty ? "" : null;

    /// <summary>The session is closed, and the conversation stays.</summary>
    private void LeaveSession()
    {
        EndScheduledRun("The chat was closed before the reply ended.", certain: false);
        OnChatLeft();
        ClearAlert();
        StopPlayback(announce: false);
        _stopping = AwaitingSend = _ignored = _moving = false;
        _steeredFrom = null;
        CanContinue = false;
        ChatNotice = "";
        ModelState = ModelPickerState.Empty;
        ModelLabel = T("Model");
        Session = null;
        OnPropertyChanged(nameof(HasModelPicker));
        SetStatus("");
    }

    // A new session of the same agent

    /// <param name="resend">The message on the screen, if the session before did nothing for it.</param>
    private void MoveOn(ChatRequest? resend)
    {
        Log.Info($"The conversation goes on in a new session, resend={resend != null}");
        var messages = resend == null ? Conversation() : History.ToList();
        _handover = new(_host.Provider.Id, "") { Resend = resend, Note = resend == null ? null : Note(messages) };
        (_moving, _askedAgain, _sessionAnswers) = (true, false, false);
        SaveConversation("", messages);
        _host.RefreshChatSettings();
        _host.Chat.OpenChat(_host.Chat.ProviderId);
    }

    /// <summary>All that is on the screen, oldest first.</summary>
    private List<ChatMessage> Conversation()
    {
        var messages = History.ToList();
        if (HasPrompt) messages.Add(CurrentQuestion());
        if (HasAnswer) messages.Add(new ChatMessage("assistant", ReplyText, ReplyHtml));
        return messages;
    }

    /// <summary>The first message in a new session gets the note along.</summary>
    private ChatRequest WithHandover(ChatRequest request)
    {
        if (_handover is not { } from)
        {
            if (request.Stamp != null && (_compacting || Lines.Get(_line)?.Parts.LastOrDefault() is { NeedsDate: true, Compacted: not null } part
                && part.Chat == _chatId && part.App == _host.Provider.App))
                return request with { Handover = HandoverNote.AfterCompaction(Conversation()) ?? request.Handover };
            return request;
        }
        if (from.Delivered)
        {
            _handover = null;
            return request;
        }
        from.Note ??= Note(Conversation());
        return request with { Handover = from.Note };
    }

    /// <summary>Show where the conversation goes on. Before the first message there is nothing to see.</summary>
    private void MarkHandover()
    {
        if (_handover is not { Marked: false } from) return;
        from.Marked = true;
        if (History.Count > 0)
            History.Add(new ChatMessage(ChatMessage.DividerRole, from.Provider == _host.Provider.Id ? T("Continued in a new session") : T("Continued with {0}", _host.ChatName)));
    }

    private void OnHandoverDelivered()
    {
        if (_handover is not { } from) return;
        from.Delivered = true;
        SaveEarlierMessages();
    }

    /// <summary>The new session has its first message, and its ID can come before or after that.</summary>
    private void SaveEarlierMessages()
    {
        if (_handover is not { Delivered: true } || _chatId.Length == 0) return;
        var last = History.ToList().FindLastIndex(m => m.IsDivider);
        if (last >= 0) SaveConversation(_chatId, History.Take(last + 1).ToList());
    }

    /// <param name="ignored">The agent did not take the message as one, and Codex even deletes it. So the next one brings the note again.</param>
    private void SettleHandover(bool ignored)
    {
        if (_handover is not { Delivered: true } from) return;
        if (!ignored)
        {
            _handover = null;
            return;
        }
        (from.Delivered, from.Marked) = (false, false);
        if (History.LastOrDefault() is { IsDivider: true }) History.RemoveAt(History.Count - 1);
    }

    /// <summary>A session came or went while the conversation belongs to one before it. True when nothing else has to happen.</summary>
    private bool TakeOver(ChatSession? session)
    {
        if (_handover is not { } from) return false;
        if (session == null)
        {
            // While the same agent opens a new session, the old one stays until the new one is there.
            if (!_moving && Session != null) LeaveSession();
            return true;
        }
        if (session.History is { Count: > 0 })
        {
            if (!_moving && from.Provider == _host.Provider.Id && from.Chat.Length > 0)
            {
                // The user went back before saying anything.
                _handover = null;
                SavedConversation.DropPending();
                // What is above the last line of an earlier change is not in this session.
                if (History.ToList().FindLastIndex(m => m.IsDivider) is >= 0 and var last) SaveConversation(from.Chat, History.Take(last + 1).ToList());
                Accept(session);
                _sessionAnswers = true;
                return true;
            }
            if (!_askedAgain)
            {
                // It reopened a chat of its own, for example one with a reply that was cut off.
                (_askedAgain, _moving) = (true, true);
                _host.Chat.OpenChat(_host.Chat.ProviderId);
                return true;
            }
            if (from.Resend != null && Session == null)
            {
                OnMoveFailed();
                ShowError("The chat could not be opened.");
                return true;
            }
            _handover = null;
            _moving = false;
            StopPlayback(announce: false);
            ClearConversation();
            return false;
        }
        Accept(session);
        if (from.Resend is { } again)
        {
            from.Resend = null;
            from.Note ??= Note(History.ToList());
            MarkHandover();
            Hand(WithNews(WithHandover(again with { SessionId = session.Id })), retry: true);
            CaptionQuestion(again);
        }
        else
        {
            if (from.Provider != _host.Provider.Id) SaveConversation("", Conversation());
            Avalonia.Threading.Dispatcher.UIThread.Post(SendWaiting);
        }
        return true;
    }

    private bool _keepsSpeech;

    /// <summary>Put a new session under the conversation. What was said for the one before goes to this one.</summary>
    private void Accept(ChatSession session)
    {
        OnChatLeft();
        ResetLength();
        _moving = false;
        var before = Session?.Id;
        _keepsSpeech = before != null;
        Session = session;
        _keepsSpeech = false;
        if (_dictationTabId != null && _dictationTabId == before) _dictationTabId = session.Id;
        var waiting = _afterReply.ToList();
        _afterReply.Clear();
        foreach (var request in waiting) _afterReply.Enqueue(request with { SessionId = session.Id });
        ModelLoadError = "";
        OnPropertyChanged(nameof(HasModelPicker));
    }

    private void ResetLength()
    {
        _plan.Reset();
        (_lastReply, _compactionTried, _sessionAnswers) = (null, false, false);
    }

    /// <summary>The agent could not open a new session, so the one before goes on.</summary>
    private void OnMoveFailed()
    {
        if (!_moving) return;
        _moving = false;
        var unsent = _handover?.Resend;
        if (Session == null && _handover is { } switched)
        {
            // A replacement provider failed to start. Keep the conversation for reconnect,
            // but put the request back in the draft so reconnect cannot also send it.
            switched.Resend = null;
            if (unsent != null)
            {
                Prompt = "";
                PromptAttachments = [];
                SaveConversation("", History.ToList());
            }
        }
        else
        {
            _handover = null;
            SavedConversation.DropPending();
        }
        if (unsent != null)
        {
            IsReplyPending = false;
            ReplyActivity = "";
            EndScheduledRun("The chat could not be opened.", sent: false);
            if (AgentReport.Visible(unsent.Text) != unsent.Text) TryReportLater(ReportRetry);
            else KeepAsDraft(unsent);
        }
        var waiting = _afterReply.ToList();
        _afterReply.Clear();
        foreach (var request in waiting.Where(r => !r.Report)) KeepAsDraft(request);
        if (waiting.Any(r => r.Report)) TryReportLater(ReportRetry);
    }

    // When a session cannot go on

    /// <summary>The message did not reach the agent. True when it goes to a new session instead.</summary>
    private bool RetryInNewSession(ChatRequest? request, string message)
    {
        if (request is null or { Continues: true } || _stopping || _moving || !CanMoveOn(message)) return false;
        MoveOn(request);
        ReplyActivity = T("Sending…");
        return true;
    }

    private bool CanMoveOn(string message) => _sessionAnswers && Session != null && HasConversation && ChatProblem.EndsSession(message);

    /// <summary>The agent had the message, and the reply ended with an error. True when the message goes to a new session, so nobody has to see it.</summary>
    private bool LeaveBrokenSession(string message)
    {
        if (_stopping || _moving || !CanMoveOn(message)) return false;
        // Whatever the agent did must not be done twice.
        var again = !ChatProblem.IsBadRecording(message) && !HasAnswer && _steeredFrom == null && _host.Chat is ICompactingChat { HasWorked: false };
        if (again && RetryInNewSession(_lastRequest, message)) return true;
        MoveOn(null);
        return false;
    }

    // The length of a session

    /// <summary>Once a second.</summary>
    internal void TickSession(DateTime now)
    {
        if (Session == null || !IsConnected || InSetup || _compacting || _handover != null || CanContinue || !IsSettled) return;
        if (_host.Chat is not ICompactingChat chat)
        {
            TickGuide(now - (_lastReply ?? DateTime.MinValue));
            return;
        }
        var quiet = now - (_lastReply ?? chat.LastUsed ?? now);
        if (quiet >= chat.CacheLasts)
        {
            // The agent would read all of it again at the full price, also for shortening it.
            // A new session would end what runs in the background.
            if (!WorksInBackground && HasConversation && _sessionAnswers && chat.ContextTokens >= ChatLength.WorthNewSession) MoveOn(null);
        }
        else if (quiet >= ChatLength.Pause && _lastReply != null && !_compactionTried && _plan.IsDue(chat.ContextTokens, Settings.CompactChatAt))
            _ = CompactAsync(chat);
        if (!_moving && !_compacting)
        {
            var last = _lastReply ?? chat.LastUsed ?? Lines.Get(_line)?.Parts.LastOrDefault()?.To;
            TickGuide(last.HasValue ? now - last.Value : TimeSpan.MaxValue);
        }
    }

    /// <summary>Nobody has to know about it. A message that is sent meanwhile only takes some seconds longer.</summary>
    private async Task CompactAsync(ICompactingChat chat)
    {
        _host.Guide.ContextChanged();
        _compacting = _compactionTried = true;
        var before = chat.ContextTokens;
        var done = false;
        try { done = await chat.CompactAsync(); }
        catch (Exception error) { Log.Warning($"Could not shorten the chat ({error.GetType().Name})."); }
        if (chat != _host.Chat) return;
        _compacting = false;
        if (done)
        {
            _plan.Done(chat.ContextTokens);
            _chatUsage = null;
            Lines.Compact(_host.Provider.App, _chatId);
        }
        Log.Info($"Shortened the chat between replies: {done}, tokens before={before} after={chat.ContextTokens}");
    }

    // After a restart

    private void RestoreConversation(ChatSession session)
    {
        if (session.History is { Count: > 0 } || SavedConversation.Read() is not { IsPending: true } saved || saved.Provider != _host.Provider.Id || saved.Messages.Count == 0) return;
        ShowMessages(saved.Messages);
        ShowLine(Lines.Get(saved.Line)?.Id);
        _handover = new(saved.Provider, "");
    }

    /// <summary>The open chat went on with a conversation, whose messages belong above its own.</summary>
    private void ShowEarlierMessages()
    {
        if (_handover != null || !HasConversation || History.Any(m => m.IsDivider) || SavedConversation.Read() is not { IsPending: false } saved
            || saved.Provider != _host.Provider.Id || saved.Chat != _chatId) return;
        var earlier = CompactRestoredReportReplies(saved.Messages);
        for (var i = 0; i < earlier.Count; i++) History.Insert(i, earlier[i]);
        HistoryChanged?.Invoke();
    }
}
