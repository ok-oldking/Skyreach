using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The server that reads aloud with the speech API of OpenAI.</summary>
public sealed partial class SettingsViewModel
{
    public bool UseRemoteVoice { get => _host.SelectedReader == "remote"; set { if (value) SelectReader("remote"); } }

    [ObservableProperty] private string _remoteUrl = "";
    /// <summary>Only what the user types now. A saved key is never shown again.</summary>
    [ObservableProperty] private string _remoteKey = "";
    [ObservableProperty] private string _remoteKeyHint = "";
    [ObservableProperty] private bool _hasRemoteKey;
    [ObservableProperty] private string _remoteModel = "";
    [ObservableProperty] private string _remoteVoice = "";
    [ObservableProperty] private string _remoteAlignModel = "";

    private (string, string, string, string) SavedRemote => (S.RemoteTtsUrl, S.RemoteTtsModel, S.RemoteTtsVoice, S.RemoteTtsAlignModel);
    private (string, string, string, string) _shownRemote;

    private void ShowRemote()
    {
        var loading = _loading;
        _loading = true;
        try
        {
            // The chat chose another server. What is still in the box was typed for the one before.
            if (_shownRemote.Item1 != S.RemoteTtsUrl) RemoteKey = "";
            _shownRemote = SavedRemote;
            (RemoteUrl, RemoteModel, RemoteVoice, RemoteAlignModel) = SavedRemote;
            ShowRemoteKey();
        }
        finally { _loading = loading; }
    }

    private void ShowRemoteKey()
    {
        HasRemoteKey = S.RemoteTtsKey.Length > 0;
        RemoteKeyHint = HasRemoteKey ? T("Saved. Type a new one to replace it.") : T("Only if the server needs one");
    }

    private void RefreshRemote()
    {
        var (ok, message) = AppHost.RemoteStatus(S);
        VoiceStatusOk = ok;
        if (_testingVoice) return;
        VoiceStatus = !ok ? T(message) : S.RemoteTtsAlignModel.Length > 0 ? T("Ready · subtitles follow the measured times") : T("Ready · subtitles follow an estimate, because the server reports no times");
    }

    private void SaveRemote(Action<Skyreach.Core.Configuration.AppSettings> change)
    {
        if (_loading) return;
        VoicePlayed = false;
        Save(change);
        _shownRemote = SavedRemote;
        if (UseRemoteVoice) RefreshVoiceStatus();
    }

    partial void OnRemoteUrlChanged(string value)
    {
        SaveRemote(s =>
        {
            s.RemoteTtsUrl = value.Trim();
            // A key belongs to one server. The one in the box was typed for this address, maybe before it.
            if (RemoteKey.Trim().Length > 0) s.RemoteTtsKey = RemoteSpeech.ProtectKey(RemoteKey, value) ?? "";
        });
        ShowRemoteKey();
    }

    partial void OnRemoteKeyChanged(string value)
    {
        // Emptying the box is no wish to forget the saved key.
        if (_loading || value.Trim().Length == 0) return;
        SaveRemote(s => s.RemoteTtsKey = RemoteSpeech.ProtectKey(value, s.RemoteTtsUrl) ?? "");
        ShowRemoteKey();
    }

    [RelayCommand]
    private void RemoveRemoteKey()
    {
        RemoteKey = "";
        SaveRemote(s => s.RemoteTtsKey = "");
        ShowRemoteKey();
    }

    partial void OnRemoteModelChanged(string value) => SaveRemote(s => s.RemoteTtsModel = value.Trim());
    partial void OnRemoteVoiceChanged(string value) => SaveRemote(s => s.RemoteTtsVoice = value.Trim());
    partial void OnRemoteAlignModelChanged(string value) => SaveRemote(s => s.RemoteTtsAlignModel = value.Trim());
}
