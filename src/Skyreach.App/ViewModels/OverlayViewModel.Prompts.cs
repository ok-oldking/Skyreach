using Avalonia.Controls;
using Avalonia.Threading;
using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    // Keep the board intact for the scheduler and the paired phone. Only the
    // desktop presenter swaps its contents. A countdown is not a confirmation.
    private readonly List<object> _permissions = [];
    private readonly Dictionary<AgentReport, Control> _commands = new(ReferenceEqualityComparer.Instance);
    private object? _pin;
    internal event Action<bool, bool>? PromptChanging;
    internal event Action? PermissionHostClosed;
    internal void ClosePermissionHost() => PermissionHostClosed?.Invoke();
    public bool HasPinnedPrompt => _pin != null;
    public bool HasPermission => _pin is Avalonia.Controls.Control or AgentReport;
    public Control? PermissionPanel => _pin is AgentReport request ? _commands.GetValueOrDefault(request) : _pin as Control;
    internal AgentReport? PinnedApproval => _pin as AgentReport;
    public IEnumerable<TaskItem> PresentedTasks => _pin is TaskItem draft ? [draft] : HasPermission ? [] : VisibleTasks;
    public bool ShowTaskRows => !HasPermission && (_pin is TaskItem || !EmptyTab);
    public bool ShowResumes => !HasPinnedPrompt && PausedProjects.Count > 0;

    internal void AddPermission(Control panel)
    {
        _permissions.Add(panel);
        SelectPrompt();
    }

    internal void RemovePermission(Control panel)
    {
        _permissions.Remove(panel);
        SelectPrompt();
    }

    private void RefreshPermissions()
    {
        var pending = _host.Agents.PendingPermissions();
        foreach (var old in _commands.Keys.Where(r => !pending.Any(p => ReferenceEquals(p, r))).ToArray())
        {
            _commands.Remove(old);
            _permissions.Remove(old);
        }
        foreach (var report in pending)
        {
            if (_commands.ContainsKey(report)) continue;
            _commands.Add(report, Services.McpApproval.CommandPanel(this, report));
            _permissions.Add(report);
            if (report.ReviewFinished is { } done) _ = WithdrawAsync(done);
        }
        SelectPrompt();

        async Task WithdrawAsync(Task done)
        {
            try { await done.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            finally { Dispatcher.UIThread.Post(RefreshPermissions); }
        }
    }

    private void SelectPrompt()
    {
        // A queued permission never inherits the buttons or focus of its predecessor.
        object? next = _permissions.FirstOrDefault() ?? ActiveTasks.FirstOrDefault(t => t.IsDraft && t.CanSend);
        if (ReferenceEquals(next, _pin)) return;
        PromptChanging?.Invoke(_pin != null, next != null);
        var hadPermission = HasPermission;
        _pin = next;
        if (next is AgentReport report) _host.Agents.Reported(report.Id);
        OnPropertyChanged(nameof(PermissionPanel));
        OnPropertyChanged(nameof(HasPermission));
        OnPropertyChanged(nameof(PresentedTasks));
        OnPropertyChanged(nameof(HasPinnedPrompt));
        OnPropertyChanged(nameof(ShowTasks));
        OnPropertyChanged(nameof(ShowTaskRows));
        OnPropertyChanged(nameof(ShowResumes));
        if (next != null) RevealRequested?.Invoke();
        if (hadPermission && !HasPermission) TryReportLater(ReportRetry);
    }
}
