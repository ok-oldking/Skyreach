using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    // Keep the board intact for the scheduler and the paired phone. Only the
    // desktop presenter swaps its contents. A countdown takes the place of the
    // other cards as well, but it is no confirmation: it opens and focuses nothing.
    private readonly List<object> _permissions = [];
    private readonly Dictionary<AgentReport, Control> _commands = new(ReferenceEqualityComparer.Instance);
    private object? _pin;
    // One collection for all drafts, so that a card stays as it is when its countdown becomes a question.
    private readonly ObservableCollection<TaskItem> _drafts = [];
    /// <summary>What is shown in place of the list, or null.</summary>
    private IEnumerable<TaskItem>? _inPlace;
    internal event Action<bool, bool>? PromptChanging;
    internal event Action? PermissionHostClosed;
    internal void ClosePermissionHost() => PermissionHostClosed?.Invoke();
    public bool HasPinnedPrompt => _pin != null;
    public bool HasPermission => _pin is Avalonia.Controls.Control or AgentReport;
    public Control? PermissionPanel => _pin is AgentReport request ? _commands.GetValueOrDefault(request) : _pin as Control;
    internal AgentReport? PinnedApproval => _pin as AgentReport;
    public IEnumerable<TaskItem> PresentedTasks => _inPlace ?? VisibleTasks;
    public bool ShowTaskRows => !HasPermission && (_inPlace != null || !EmptyTab);
    public bool ShowResumes => _inPlace == null && PausedProjects.Count > 0;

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
        // Each countdown can end at any moment, so the user sees all of them.
        List<TaskItem> drafts = next is TaskItem draft ? [draft] : next == null && IsExpanded ? [.. ActiveTasks.Where(t => t is { IsPendingDispatch: true, CanSend: true })] : [];
        var (asks, same) = (!ReferenceEquals(next, _pin), drafts.SequenceEqual(_drafts));
        if (!asks && same) return;
        // A card that is there already keeps its focus and its open menus.
        if (!same || drafts.Count == 0) PromptChanging?.Invoke(_inPlace != null, next != null || drafts.Count > 0);
        var hadPermission = HasPermission;
        _pin = next;
        if (drafts.Count > 0) Arrange(_drafts, drafts);
        _inPlace = HasPermission ? [] : drafts.Count > 0 ? _drafts : null;
        if (next is AgentReport report) _host.Agents.Reported(report.Id);
        OnPropertyChanged(nameof(PermissionPanel));
        OnPropertyChanged(nameof(HasPermission));
        OnPropertyChanged(nameof(PresentedTasks));
        // Nothing shows it any more.
        if (drafts.Count == 0) _drafts.Clear();
        OnPropertyChanged(nameof(HasPinnedPrompt));
        OnPropertyChanged(nameof(ShowTasks));
        OnPropertyChanged(nameof(ShowTaskRows));
        OnPropertyChanged(nameof(ShowResumes));
        if (asks && next != null) RevealRequested?.Invoke();
        if (hadPermission && !HasPermission) TryReportLater(ReportRetry);
    }
}
