using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    private readonly HashSet<string> _searches = [];
    private DateTime? _searchStarted;
    private bool _delegatedSearch;
    private TaskItem? _searchCard;

    internal void SearchChanged(string id, bool started, DateTime now)
    {
        if (!IsReplyPending) return;
        if (started)
        {
            _searches.Add(id);
            _searchStarted ??= now;
        }
        else _searches.Remove(id);
        OnPropertyChanged(nameof(Activity));
        UpdateSearch(now);
    }

    private void EndSearch()
    {
        _searches.Clear();
        _searchStarted = null;
        _delegatedSearch = false;
        UpdateSearch(default);
    }

    internal void UpdateSearch(DateTime now)
    {
        var show = !_delegatedSearch && _searches.Count > 0 && now - _searchStarted >= TimeSpan.FromSeconds(10);
        if (show == (_searchCard != null)) return;
        var title = string.IsNullOrWhiteSpace(Prompt) ? T("Looking up information…") : Shorten(Prompt.ReplaceLineEndings(" "));
        var state = T("Main chat") + " · " + T("Looking up information…");
        _searchCard = show ? new TaskItem("main-search")
        {
            Summary = title, Metadata = state, MetadataWithoutAgent = state, State = state,
            IsRunning = true, IsWorking = true, Mark = TaskMark.Checking, CanStop = true, HasBegun = true,
            StopLabel = T("Stop this reply"), AccessibleName = T("Running") + " · " + title + " · " + state
        } : null;
        OnPropertyChanged(nameof(Activity));
        Arrange();
        OnPropertyChanged(nameof(HasTasks));
    }
}
