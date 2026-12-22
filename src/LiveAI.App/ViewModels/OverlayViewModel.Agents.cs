using Avalonia.Threading;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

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
        _host.Agents.NeedsUser += (title, note) => Post(() => AnnounceProactive(T("{0} may need you: {1}", Shorten(title), T(note)), error: true));
        _host.Agents.ReportReady += () => Post(DeliverReport);
    }

    private static string Shorten(string title) => title.Length > 40 ? title[..40] + "…" : title;

    /// <summary>Wait for a moment when a new question interrupts neither the user nor a reply.</summary>
    internal void DeliverReport()
    {
        if (_sendingReport != null || _host.Agents.NextReport() is not { } report) return;
        if (Session is not { } session || IsBusy || _stopping || UserIsTalking || FollowUp != null || ProactiveChoices.Count > 0
            || _afterReply.Count > 0 || AwaitingVoice)
        {
            TryReportLater(ReportRetry);
            return;
        }
        Log.Info($"Bringing back the result of task {report.Id}");
        _sendingReport = report;
        RevealRequested?.Invoke();
        StartReply(new ChatRequest(session.Id, report.Text, []) { Report = true });
    }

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
            _host.Agents.Reported(report.Id);
            if (!success && !_stopping) ShowError(T("Could not bring back a result: {0}", AgentReport.Visible(report.Text)), 8_000);
        }
        // There may be another one, or this one again.
        TryReportLater(success ? ReportRetry : ReportRetry * 10);
    }
}
