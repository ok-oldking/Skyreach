using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Guide;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One change of AGENTS.md. Only the newest one can be undone, and then the one before it.</summary>
public sealed record GuideChangeItem(string Title, IReadOnlyList<string> Lines, bool CanUndo, IRelayCommand Undo);

public sealed partial class SettingsViewModel
{
    private const int ShownChanges = 15;
    // The text that the user started to edit.
    private string _guideBase = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(GuideEdited))] [NotifyCanExecuteChangedFor(nameof(SaveGuideCommand), nameof(DiscardGuideCommand))]
    private string _guideText = "";
    [ObservableProperty] private string _guideStatus = "";
    [ObservableProperty] private string _reviewStatus = "";
    [ObservableProperty] private bool _builtInGuide;
    [ObservableProperty] private bool _learnPreferences;
    [ObservableProperty] private IReadOnlyList<GuideChangeItem> _guideChanges = [];
    public string GuidePath => _host.Guide.Path;
    public bool GuideEdited => (GuideText ?? "").ReplaceLineEndings("\n") != _guideBase;

    partial void OnBuiltInGuideChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.BuiltInGuide = value);
        _host.RefreshChatSettings();
    }

    partial void OnLearnPreferencesChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.LearnPreferences = value);
        _host.ApplyLearning();
        ShowGuide();
    }

    /// <summary>The user opened the page, and may have edited the file elsewhere.</summary>
    public void OpenGuidePage() => _host.Guide.Reload();

    private void LoadGuide()
    {
        var loading = _loading;
        _loading = true;
        (BuiltInGuide, LearnPreferences) = (S.BuiltInGuide, S.LearnPreferences);
        _loading = loading;
        ShowGuide();
    }

    private void OnGuideChanged(bool deliver) => ShowGuide();

    private void ShowGuide()
    {
        // What the user is writing stays. Saving it keeps what changed in the file meanwhile.
        if (!GuideEdited) TakeGuide();
        GuideStatus = _host.Guide.Failed ? T("Skyreach could not read or write AGENTS.md. Check whether another program has it open.") : "";
        ReviewStatus = !S.LearnPreferences ? T("Learning is off. Your notes stay in the file but are not used.") : _host.Guide.LastReview switch
        {
            ({ } time, var result) => T("Last daily review: {0}. {1}", time.ToLocalTime().ToString("g"), T(result)),
            _ => T("The first daily review runs when Skyreach starts the next time.")
        };
        GuideChanges = _host.Guide.History.Take(ShownChanges).Select((change, i) => new GuideChangeItem(
            T("{0} · {1}", change.Time.ToLocalTime().ToString("g"), T(change.Source switch
            {
                UserGuide.FromChat => "Noted in the chat",
                UserGuide.FromReview => "Daily review",
                UserGuide.FromUpgrade => "Taken over from the earlier version",
                UserGuide.FromExpiry => "Old recent work removed",
                _ => "Your edit"
            })),
            [.. change.OwnTextChanged ? [T("Your own instructions changed.")] : Array.Empty<string>(), .. change.Added.Select(a => "+ " + a), .. change.Removed.Select(r => "− " + r)],
            i == 0, UndoGuideCommand)).ToList();
    }

    private void TakeGuide()
    {
        _guideBase = _host.Guide.Text;
        GuideText = _guideBase;
        OnPropertyChanged(nameof(GuideEdited));
        SaveGuideCommand.NotifyCanExecuteChanged();
        DiscardGuideCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(GuideEdited))]
    private void SaveGuide()
    {
        if (_host.Guide.Save(GuideText ?? "", _guideBase))
        {
            TakeGuide();
            ShowGuide();
            GuideStatus = T("Saved. It applies from your next message.");
        }
        else if (!_host.Guide.Failed)
            GuideStatus = T("Your own instructions were changed in the file meanwhile, so nothing was saved. Copy your text, discard it here, and add it to the new version.");
    }

    [RelayCommand(CanExecute = nameof(GuideEdited))]
    private void DiscardGuide()
    {
        TakeGuide();
        ShowGuide();
    }

    [RelayCommand]
    private void UndoGuide() => _host.Guide.Undo();

    [RelayCommand]
    private void OpenGuideFile()
    {
        _host.Guide.Reload();
        _host.Platform.Desktop.RevealFile(GuidePath);
    }
}
