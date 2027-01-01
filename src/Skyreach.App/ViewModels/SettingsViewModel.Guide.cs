using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Guide;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One change of AGENTS.md. Only the newest one can be undone, and then the one before it.</summary>
public sealed record GuideChangeItem(string Title, IReadOnlyList<string> Lines, bool CanUndo, IRelayCommand Undo);

public sealed partial class PreferenceRow : ObservableObject
{
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _text = "";
    public GuideSection Section { get; init; }
    public bool Automatic { get; init; }
    public required IRelayCommand Remove { get; init; }
}

public sealed record SuggestionItem(string Field, string Old, string Value, string Reason, IRelayCommand Accept, IRelayCommand Dismiss);

internal sealed record PreferenceDraft(string Text, GuideProfile Profile, string Name, string Role, (GuideNote Note, bool Enabled, bool Automatic)[] Rows);

public sealed partial class SettingsViewModel
{
    private const int ShownChanges = 15;
    private string _guideBase = "";
    private GuideProfile _profile = new();
    private readonly List<PreferenceRow> _rows = [];
    private bool _taking;
    public IEnumerable<PreferenceRow> ManualNotes => _rows.Where(r => !r.Automatic);
    public IEnumerable<PreferenceRow> AutomaticNotes => _rows.Where(r => r.Automatic);
    public bool HasAutomaticNotes => AutomaticNotes.Any();
    [ObservableProperty] private IReadOnlyList<SuggestionItem> _suggestions = [];
    [ObservableProperty] private string _dailyChanges = "";
    [ObservableProperty] private string _softwareName = "";
    [ObservableProperty] private string _mainPersona = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveGuideCommand), nameof(DiscardGuideCommand))]
    [NotifyPropertyChangedFor(nameof(ShowGuideBar), nameof(GuideBarText))]
    private bool _guideEdited;
    /// <summary>The bar below the page is there while something can be saved or there is news about it.</summary>
    public bool ShowGuideBar => GuideEdited || GuideStatus.Length > 0;
    public string GuideBarText => GuideStatus.Length > 0 ? GuideStatus : T("You have unsaved changes.");

    partial void OnSoftwareNameChanged(string value) => Edited();
    partial void OnMainPersonaChanged(string value) => Edited();
    private void Edited()
    {
        if (_taking) return;
        GuideEdited = true;
        // What was saved before is no news any more.
        if (GuideStatus == T(GuideSaved)) GuideStatus = "";
    }

    private const string GuideSaved = "Saved. It applies from your next message.";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowGuideBar), nameof(GuideBarText))] private string _guideStatus = "";
    [ObservableProperty] private string _reviewStatus = "";
    [ObservableProperty] private bool _builtInGuide;
    [ObservableProperty] private bool _learnPreferences;
    [ObservableProperty] private IReadOnlyList<GuideChangeItem> _guideChanges = [];
    public string GuidePath => _host.Guide.Path;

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
        if (!_host.Store.SaveNow()) GuideStatus = T("Could not save changes.");
    }

    /// <summary>The user opened the page, and may have edited the file elsewhere.</summary>
    public void OpenGuidePage() => _host.Guide.Reload();

    private void LoadGuide()
    {
        var loading = _loading;
        _loading = true;
        (BuiltInGuide, LearnPreferences) = (S.BuiltInGuide, S.LearnPreferences);
        _loading = loading;
        if (!_forSetup && _host.PreferenceDraft is { } draft)
        {
            TakeGuide(draft);
            _host.PreferenceDraft = null;
        }
        ShowGuide();
    }

    private void OnGuideChanged(bool deliver) => ShowGuide();

    private void ShowGuide()
    {
        // Never replace an unsaved draft after an external edit.
        if (!GuideEdited) TakeGuide();
        OnPropertyChanged(nameof(GuideBarText));
        GuideStatus = _host.Guide.Failed ? T("Skyreach could not read or write AGENTS.md. Check whether another program has it open.") : "";
        ReviewStatus = !S.LearnPreferences ? T("Learning is off. Enabled preferences still apply.") : _host.Guide.LastReview switch
        {
            ({ } time, var result) => T("Last daily review: {0}. {1}", time.ToLocalTime().ToString("g"), T(result)),
            _ => T("New messages are reviewed locally while idle.")
        };
        DailyChanges = _host.Guide.Card is { Changed: true } card
            ? string.Join("\n", card.Added.Select(a => "+ " + a).Concat(card.Removed.Select(r => "− " + r))) : "";
        Suggestions = _host.Guide.Suggestions.Select(p => new SuggestionItem(
            T(p.Field switch { "name" => "Software name", "role" => "Main chat persona", _ => "Preference" }),
            T("Before: {0}", p.Old.Length == 0 ? "—" : p.Old), T("After: {0}", p.Value), T(p.Reason),
            new RelayCommand(() => Decide(p, true)), new RelayCommand(() => Decide(p, false)))).ToList();
        GuideChanges = _host.Guide.History.Take(ShownChanges).Select((change, i) => new GuideChangeItem(
            T("{0} · {1}", change.Time.ToLocalTime().ToString("g"), T(change.Source switch
            {
                UserGuide.FromChat => "Noted in the chat",
                UserGuide.FromReview => "Daily review",
                UserGuide.FromUpgrade => "Taken over from the earlier version",
                UserGuide.FromExpiry => "Old recent work removed",
                _ => "Your edit"
            })),
            [.. change.OwnTextChanged ? [T("Your instructions, identity or enabled preferences changed.")] : Array.Empty<string>(), .. change.Added.Select(a => "+ " + a), .. change.Removed.Select(r => "− " + r)],
            i == 0, UndoGuideCommand)).ToList();
    }

    private void Decide(GuideProposal proposal, bool accept)
    {
        if (GuideEdited) { GuideStatus = T("Save or discard your edits first."); return; }
        if (!_host.Guide.Decide(proposal, accept)) GuideStatus = T("Nothing saved. Check for conflicting changes or invalid values.");
    }

    private void TakeGuide(PreferenceDraft? draft = null)
    {
        _taking = true;
        var guide = _host.Guide;
        _guideBase = draft?.Text ?? guide.Text;
        _profile = draft?.Profile ?? guide.Profile;
        SoftwareName = draft?.Name ?? _profile.Name;
        MainPersona = draft?.Role ?? _profile.Persona;
        _rows.Clear();
        foreach (var (note, enabled, automatic) in draft?.Rows ?? guide.Notes.Select(n => (n, guide.Enabled(n), guide.Automatic(n))).ToArray())
            AddRow(note, enabled, automatic);
        RowsChanged();
        _taking = false;
        GuideEdited = draft != null;
    }

    private void AddRow(GuideNote note, bool enabled, bool automatic)
    {
        PreferenceRow row = null!;
        row = new()
        {
            Section = note.Section, Text = note.Text, Enabled = enabled, Automatic = automatic,
            Remove = new RelayCommand(() => { _rows.Remove(row); RowsChanged(); })
        };
        row.PropertyChanged += (_, _) => Edited();
        _rows.Add(row);
    }

    private void RowsChanged()
    {
        OnPropertyChanged(nameof(ManualNotes));
        OnPropertyChanged(nameof(AutomaticNotes));
        OnPropertyChanged(nameof(HasAutomaticNotes));
        Edited();
    }

    [RelayCommand]
    private void AddPreference()
    {
        AddRow(new(GuideSection.Preferences, ""), true, false);
        RowsChanged();
    }

    [RelayCommand]
    private void ResetName() => SoftwareName = Core.Localization.ProductName.Default;

    private PreferenceDraft Draft() => new(_guideBase, _profile, SoftwareName ?? "", MainPersona ?? "",
        _rows.Select(r => (new GuideNote(r.Section, r.Text?.Trim() ?? ""), r.Enabled, r.Automatic)).ToArray());

    [RelayCommand(CanExecute = nameof(GuideEdited))]
    private void SaveGuide()
    {
        var draft = Draft();
        if (_host.Guide.SaveProfile(_guideBase, _profile, draft.Name, draft.Role, draft.Rows.Select(r => (r.Note, r.Enabled)).ToArray()))
        {
            GuideEdited = false;
            ShowGuide();
            GuideStatus = T(GuideSaved);
        }
        else GuideStatus = T("Nothing saved. Check for conflicting changes or invalid values.");
    }

    [RelayCommand(CanExecute = nameof(GuideEdited))]
    private void DiscardGuide()
    {
        TakeGuide();
        ShowGuide();
    }

    [RelayCommand]
    private void UndoGuide()
    {
        if (GuideEdited) GuideStatus = T("Save or discard your edits first.");
        else _host.Guide.Undo();
    }

    [RelayCommand]
    private void OpenGuideFile()
    {
        _host.Guide.Reload();
        _host.Platform.Desktop.RevealFile(GuidePath);
    }
}
