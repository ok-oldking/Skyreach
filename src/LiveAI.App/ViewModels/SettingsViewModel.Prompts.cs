using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.Core.Configuration;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public sealed record PreferenceItem(string Text, IRelayCommand Forget);

public sealed partial class SettingsViewModel
{
    [ObservableProperty] private string _promptText = "";
    [ObservableProperty] private string _promptStatus = "";

    [ObservableProperty] private bool _learnPreferences;
    [ObservableProperty] private IReadOnlyList<PreferenceItem> _learnedItems = [];
    [ObservableProperty] private bool _canClearPreferences;
    [ObservableProperty] private bool _canUndoPreferenceChange;

    private void RefreshPreferences()
    {
        LearnedItems = S.LearnedPreferences.Select(key => new PreferenceItem(
            PreferenceLearner.Describe(key, Instance.Language),
            new RelayCommand(() => _host.Preferences.Forget(key))))
            .Concat(S.ReviewedPreferences.Select(item => new PreferenceItem(item.ToString(),
                new RelayCommand(() => _host.Preferences.Forget(item))))).ToList();
        CanClearPreferences = LearnedItems.Count > 0 || S.PendingPreferences.Length > 0;
        CanUndoPreferenceChange = _host.Preferences.CanUndo;
        UpdatePromptStatus();
    }

    partial void OnLearnPreferencesChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.LearnPreferences = value);
        _host.RefreshChatSettings();
        UpdatePromptStatus();
    }

    [RelayCommand]
    private void ClearPreferences() => _host.Preferences.Clear();

    [RelayCommand]
    private void UndoPreferenceChange() => _host.Preferences.Undo();

    private void LoadPrompt()
    {
        var loading = _loading;
        _loading = true;
        PromptText = S.BasePrompt;
        LearnPreferences = S.LearnPreferences;
        _loading = loading;
        RefreshPreferences();
    }

    partial void OnPromptTextChanged(string value)
    {
        if (_loading) return;
        Save(s => s.Prompt = value ?? "");
        PromptStatus = T("Saving…");
    }

    [RelayCommand]
    private void ResetPrompt()
    {
        Save(s => s.Prompt = null);
        LoadPrompt();
        SyncPrompt();
    }

    [RelayCommand]
    private void SyncPrompt()
    {
        _host.Store.SaveNow();
        _host.RefreshChatSettings(syncNow: true);
        UpdatePromptStatus();
    }

    private void OnWebPromptStatusChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(UpdatePromptStatus);

    private void UpdatePromptStatus()
    {
        if (_host.Chat is Core.Chat.ChatBrowser browser)
        {
            PromptStatus = T(browser.ProjectSyncStatus);
            return;
        }
        PromptStatus = _host.PromptSyncFailed
            ? T("Could not sync the prompt. Check the LiveAI project’s AGENTS.md file.")
            : T("Synced to the local LiveAI project.");
    }
}
