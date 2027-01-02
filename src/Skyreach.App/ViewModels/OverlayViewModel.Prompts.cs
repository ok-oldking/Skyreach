using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

/// <summary>One request for a permission, as an entry of the task list. It keeps its own panel and buttons, whatever comes or goes beside it.</summary>
public sealed class PermissionRow(Control panel, AgentReport? report = null)
{
    public Control Panel => panel;
    /// <summary>The command or the access request of a task, or null for one that Skyreach itself asks.</summary>
    internal AgentReport? Report => report;
    internal bool IsTold;
}

public sealed partial class OverlayViewModel
{
    private readonly List<PermissionRow> _permissions = [];
    /// <summary>What waited for an answer, and with the countdowns, when the list was last arranged.</summary>
    private List<object> _questions = [], _pending = [];
    private bool _hadPermission;

    /// <summary>What the list shows from top to bottom: the requests for a permission in the order in which they came, and then <see cref="VisibleTasks"/>.</summary>
    public ObservableCollection<object> ListRows { get; } = [];
    public bool ShowTaskRows => ListRows.Count > 0;
    /// <summary>Something waits for an answer of the user. A countdown goes on by itself, so it is no question.</summary>
    public bool HasPinnedPrompt => _questions.Count > 0;
    internal object? FirstQuestion => _questions.FirstOrDefault();
    public bool HasPermission => _permissions.Count > 0;
    /// <summary>The requests of tasks that are on screen.</summary>
    internal IEnumerable<AgentReport> ShownRequests => _permissions.Select(p => p.Report).OfType<AgentReport>();

    /// <summary>The first new entry that waits for the user, or null when one was settled, and whether it is a question.</summary>
    internal event Action<object?, bool>? PendingChanged;
    internal event Action? PermissionHostClosed;
    internal void ClosePermissionHost() => PermissionHostClosed?.Invoke();

    internal void AddPermission(Control panel)
    {
        _permissions.Add(new(panel));
        UpdateRows();
    }

    internal void RemovePermission(Control panel)
    {
        _permissions.RemoveAll(p => p.Panel == panel);
        UpdateRows();
    }

    internal bool Shows(Control panel) => _permissions.Any(p => p.Panel == panel);

    private void RefreshPermissions()
    {
        var pending = _host.Agents.PendingPermissions();
        _permissions.RemoveAll(p => p.Report is { } old && !pending.Any(r => ReferenceEquals(r, old)));
        foreach (var report in pending)
        {
            if (ShownRequests.Any(r => ReferenceEquals(r, report))) continue;
            _permissions.Add(new(Services.McpApproval.CommandPanel(this, report), report));
            if (report.ReviewFinished is { } done) _ = WithdrawAsync(done);
        }
        UpdateRows();

        async Task WithdrawAsync(Task done)
        {
            try { await done.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            finally { Dispatcher.UIThread.Post(RefreshPermissions); }
        }
    }

    private void UpdateRows()
    {
        Arrange(ListRows, [.. _permissions, .. VisibleTasks]);
        List<object> questions = [.. _permissions, .. VisibleTasks.Where(t => t is { IsDraft: true, CanSend: true })];
        List<object> pending = [.. questions, .. VisibleTasks.Where(t => t is { IsPendingDispatch: true, CanSend: true })];
        var came = pending.FirstOrDefault(p => !_pending.Contains(p));
        var (asks, settled) = (questions.Any(q => !_questions.Contains(q)), _questions.Any(q => !questions.Contains(q)));
        var hadPermission = _hadPermission;
        (_questions, _pending, _hadPermission) = (questions, pending, HasPermission);
        OnPropertyChanged(nameof(ShowTaskRows));
        if (asks || settled || hadPermission != HasPermission)
        {
            OnPropertyChanged(nameof(HasPinnedPrompt));
            OnPropertyChanged(nameof(HasPermission));
            OnPropertyChanged(nameof(ShowTasks));
        }
        // A card that is there already keeps its focus, also when its countdown has become a question.
        if (came != null || settled) PendingChanged?.Invoke(came, came != null && questions.Contains(came));
        foreach (var row in _permissions.Where(p => p is { Report: not null, IsTold: false }).ToArray())
        {
            row.IsTold = true;
            _host.Agents.Reported(row.Report!.Id);
        }
        if (asks) RevealRequested?.Invoke();
        if (hadPermission && !HasPermission) TryReportLater(ReportRetry);
    }
}
