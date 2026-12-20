using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public sealed partial class SettingsViewModel
{
    [ObservableProperty] private string _promptText = "";
    [ObservableProperty] private string _promptStatus = "";

    private void LoadPrompt()
    {
        var loading = _loading;
        _loading = true;
        PromptText = S.Instructions;
        _loading = loading;
        UpdatePromptStatus();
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
