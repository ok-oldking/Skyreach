using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Tells the user that a task may delete what it made itself, once for each approval. It asks nothing and is not read aloud.</summary>
public sealed partial class OverlayViewModel
{
    private readonly Queue<TaskNotice> _cleanups = [];
    private readonly HashSet<string> _toldCleanups = [];

    private void OnCleanupApproved(TaskNotice notice, DateTime now)
    {
        if (!_toldCleanups.Add(notice.Cleanup.Key)) return;
        _cleanups.Enqueue(notice);
        ShowNextCleanup(now);
    }

    /// <summary>One after the other, so that none replaces a message that the user still reads.</summary>
    private bool ShowNextCleanup(DateTime now)
    {
        if (_cleanups.Count == 0 || _taskNoticeId != null && now < _taskNoticeUntil) return false;
        var notice = _cleanups.Dequeue();
        var message = FormatCleanup(notice);
        // The list has no entry that says the same, so this has an ID of its own and also shows above the full list.
        (_taskNoticeId, _taskNoticeText, _taskNoticeKind, _taskNoticeUntil) = ("cleanup:" + notice.Cleanup.Key, message, notice.Kind, now + NoticeTime);
        if (!CanContinue) ChatNotice = message;
        else SetStatus(message);
        _announceUntil = now + NoticeTime;
        RevealRequested?.Invoke();
        if (!IsBusy) AutoHideRequested?.Invoke(10_000);
        return true;
    }

    internal static string FormatCleanup(TaskNotice notice) =>
        T("Skyreach approved one cleanup for “{0}” ({1}): deleting “{2}”, which the task made itself. This does not mean that it is already deleted.",
            Shorten(notice.Label), notice.Cleanup.Project, notice.Cleanup.Item);
}
