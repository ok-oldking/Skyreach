using Avalonia.Threading;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Brings the results of tasks in other chats back into the open chat.</summary>
public sealed partial class OverlayViewModel
{
    private static readonly TimeSpan ReportRetry = TimeSpan.FromSeconds(2);
    private const int ReportAttempts = 3;
    // The question on the screen is not something the user said now, such as the result of a task.
    private bool _isReport;
    private AgentReport? _sendingReport;
    private int _reportFailures;
    private bool _reportWaits;

    private void WireAgentTasks()
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        _host.Agents.Sending += title => Post(() =>
        {
            if (!_stopping && !_ignored && IsReplyPending) ReplyActivity = T("Sending a task to {0}…", Shorten(title));
        });
        // With a chat, DeliverReport reveals the prompt once it can speak without interrupting.
        _host.Agents.NeedsUser += (_, _) => Post(() => { if (Session == null) OnTaskNeedsUser(); });
        _host.Agents.TaskNotice += notice => Post(() => OnTaskNotice(notice));
        _host.Agents.Changed += () => Post(RefreshTasks);
        _host.Agents.ReportReady += () => Post(DeliverReport);
    }

    private string? _taskNoticeId;
    private string? _taskNoticeText;
    private TaskNoticeKind _taskNoticeKind;
    private DateTime _taskNoticeUntil;
    /// <summary>In the full view the entry of the task already says the same, for as long as it is true.</summary>
    public bool ShowChatNotice => ChatNotice.Length > 0 && !(IsExpanded && ChatNotice == _taskNoticeText && Tasks.Any(t => t.Id == _taskNoticeId));

    /// <summary>Shows a brief local notice (and optional speech) for auto-resume events without invoking the main chat model.</summary>
    internal void OnTaskNotice(TaskNotice notice)
    {
        var now = DateTime.UtcNow;
        var message = FormatTaskNotice(notice, now);
        RefreshTasks();
        (_taskNoticeId, _taskNoticeText, _taskNoticeKind, _taskNoticeUntil) = (notice.TaskId, message, notice.Kind, now + NoticeTime);
        if (!CanContinue) ChatNotice = message;
        else SetStatus(message);
        _announceUntil = now + NoticeTime;
        RevealRequested?.Invoke();
        if (!IsBusy && !UserIsTalking)
        {
            if (_host.PlayingBackend == "codex" && _host.Chat is ICodexVoiceChat) _host.Voice.ReadCodexHint(message);
            else if (_host.UsesLocalVoice) _host.Voice.Announce(message);
        }
        if (!IsBusy) AutoHideRequested?.Invoke(10_000);
    }

    private static readonly TimeSpan NoticeTime = TimeSpan.FromSeconds(10);

    /// <summary>That a task waits for its limit is news until it no longer does. That one was sent or goes on is only news for a moment.</summary>
    internal void ExpireTaskNotice(DateTime now)
    {
        if (_taskNoticeId is not { } id || now < _taskNoticeUntil) return;
        if (_taskNoticeKind != TaskNoticeKind.WaitingForReset || Tasks.FirstOrDefault(t => t.Id == id) is not { IsWaitingForReset: true }) ClearTaskNotice(id);
    }

    private void ClearTaskNotice(string taskId)
    {
        if (_taskNoticeId != taskId) return;
        if (ChatNotice == _taskNoticeText) ChatNotice = "";
        _taskNoticeId = _taskNoticeText = null;
    }

    internal static string FormatTaskNotice(TaskNotice notice, DateTime now)
    {
        var label = Shorten(notice.Label);
        if (notice.Kind == TaskNoticeKind.Dispatched)
            return T("Sent “{0}” to {1}. {2}", label, notice.AppName, notice.Selection);
        if (notice.Kind == TaskNoticeKind.Resumed)
            return T("Resumed “{0}” in {1} after the usage limit reset.", label, notice.AppName);
        var at = notice.ResumeAt is { } resumeAt ? When(new DateTimeOffset(resumeAt, TimeSpan.Zero), now) : T("soon");
        var left = notice.ResumeAt is { } target && target > now ? Countdown(target - now) : T("< 1m");
        return T(notice.Retry > 0
            ? "{0} is still at its usage limit on “{1}”. Will retry automatically at {2} (in {3}) unless you cancel."
            : "{0} hit its usage limit on “{1}”. Will resume automatically at {2} (in {3}) unless you cancel.",
            notice.AppName, label, at, left);
    }

    private static string Shorten(string title) => title.Length > 40 ? title[..40] + "…" : title;

    /// <summary>Wait for a moment when a new question interrupts neither the user nor a reply.</summary>
    internal void DeliverReport()
    {
        if (_sendingReport != null || _host.Agents.NextReport() is not { } report)
        {
            _gathering = null;
            return;
        }
        if (Session == null || IsBusy || _stopping || UserIsTalking || FollowUp != null
            || _afterReply.Count > 0 || AwaitingVoice)
        {
            TryReportLater(ReportRetry);
            return;
        }
        // Changes often come together, such as when an account runs out. They cost one reply then.
        if (report.Say == null && DateTime.UtcNow - (_gathering ??= DateTime.UtcNow) < GatherTime)
        {
            TryReportLater(GatherTime);
            return;
        }
        _gathering = null;
        Deliver(report);
    }

    internal static TimeSpan GatherTime = TimeSpan.FromSeconds(2);
    private DateTime? _gathering;

    internal void Deliver(AgentReport report)
    {
        if (report.Say is { } say)
        {
            Tell(report, say);
            return;
        }
        Log.Info($"Bringing back the result of task {report.Id}");
        _sendingReport = report;
        RevealRequested?.Invoke();
        StartReply(new ChatRequest(Session!.Id, report.Text, []) { Report = true });
    }

    /// <summary>Show and read a simple result without asking the agent, which would have to read the whole chat for one sentence.</summary>
    private void Tell(AgentReport report, string say)
    {
        Log.Info($"Telling the result of task {report.Id} without the agent");
        RevealRequested?.Invoke();
        ClosePanels();
        InterruptObservation();
        _steeredFrom = null;
        NextReply();
        ShowQuestion(new ChatRequest(_chatId, report.Text, []) { Report = true }, answered: true);
        if (report.ReviewFinished != null && PromptTask is { } task)
            PromptTask = task with { CommandPrompt = report };
        ReplyText = report.CommandReview ?? say;
        ReplyHtml = report.CommandReviewHtml;
        // Codex reads replies from its own chat, and this one is not there.
        if (_readCodexReply) _host.Voice.ReadCodexHint(say);
        else if (_readLocalReply) _host.Voice.Update(say, final: true);
        _readLocalReply = _readCodexReply = false;
        // The agent of this chat has not seen it. It goes along with the next message.
        if (report.News.Length > 0) _host.Agents.Keep(report);
        _host.Agents.Reported(report.Id);
        if (!IsReading) AutoHideRequested?.Invoke(8_000);
        TryReportLater(ReportRetry);
    }

    public Action<AgentReport, bool> DecideCommand => (report, allow) =>
        SetStatus(_host.Agents.AnswerCommand(report, allow));

    private ChatRequest WithNews(ChatRequest request)
    {
        var news = new[] { InterruptedNote(request), _host.Agents.News(fromUser: !request.Report && !request.Continues) }.OfType<string>().ToList();
        return news.Count == 0 ? request : request with { Handover = string.Join("\n\n", news.Prepend(request.Handover).Where(t => t is { Length: > 0 })) };
    }

    /// <summary>The agent has the message, and what went along with it.</summary>
    private void OnNewsDelivered() => _host.Agents.NewsTold();

    private void TryReportLater(TimeSpan delay)
    {
        if (_reportWaits) return;
        _reportWaits = true;
        DispatcherTimer.RunOnce(() =>
        {
            _reportWaits = false;
            DeliverReport();
        }, delay);
    }

    private void OnReportSent(bool success)
    {
        if (_sendingReport is not { } report) return;
        _sendingReport = null;
        if (success || _stopping || ++_reportFailures >= ReportAttempts)
        {
            _reportFailures = 0;
            if (!success && !_stopping) _host.Agents.Keep(report);
            _host.Agents.Reported(report.Id);
            if (!success && !_stopping) ShowError(T("Could not bring back a result: {0}", AgentReport.Visible(report.Text)), 8_000, explain: false);
        }
        // There may be another one, or this one again.
        TryReportLater(success ? ReportRetry : ReportRetry * 10);
    }
}
