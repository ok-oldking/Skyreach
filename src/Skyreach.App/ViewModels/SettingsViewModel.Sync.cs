using Avalonia.Threading;

namespace Skyreach.App.ViewModels;

/// <summary>
/// An open settings window follows what is changed elsewhere, such as by Skyreach's own chat or in the overlay. Without this, it would show old
/// values, and write one back with the next click.
/// </summary>
public sealed partial class SettingsViewModel
{
    private bool _detached;
    private string _shownReader = "", _shownInput = "";
    private (string?, string, string?, string, string?, string, string, string) _shownModels;
    private (string Folder, string Model, int Gpu, string Audio, string Text, long Seed) _shownAudioCpp;

    private (string?, string, string?, string, string?, string, string, string) SavedModels =>
        (S.CodexModel, S.CodexEffort, S.ClaudeModel, S.ClaudeEffort, S.AntigravityModel, S.AntigravityEffort, S.SideChatModel, S.SideChatEffort);
    private (string, string, int, string, string, long) SavedAudioCpp =>
        (S.AudiocppInstallation, S.AudiocppModelPath, S.AudiocppGpuIndex, S.AudiocppRefAudioPath, S.AudiocppPromptText, S.AudiocppSeed);

    private void OnStoreChanged() => Dispatcher.UIThread.Post(Sync);

    /// <summary>Only what differs is touched, so the user can go on typing and choosing. The CDK is left alone, because nothing else changes it.</summary>
    internal void Sync()
    {
        if (_detached || _loading) return;
        _loading = true;
        try
        {
            if (Language?.Value != S.Language)
            {
                Language = Languages.FirstOrDefault(l => l.Value == S.Language) ?? Languages[0];
                ShowLanguage();
            }
            StartWithWindows = _host.Platform.Desktop.StartWithSystem;
            AutoHide = S.AutoHide;
            CloseAction = Same(CloseAction, S.CloseAction, CloseActions);
            PetIdleMode = Same(PetIdleMode, S.PetIdleMode, PetIdleModes);
            PetIdleSeconds = S.PetIdleSeconds;
            var pet = PetFolder;
            if (SelectedPet is { } shown && !SameFolder(shown.Pet.Directory, pet)) SelectedPet = Pets.FirstOrDefault(p => SameFolder(p.Pet.Directory, pet)) ?? shown;
            CaptureCursor = S.CaptureCursor;
            CheckUpdates = S.CheckUpdates;
            if (HotkeyTalk != S.HotkeyTalk || HotkeyFreeMic != S.HotkeyFreeMic)
            {
                (HotkeyTalk, HotkeyFreeMic) = (S.HotkeyTalk, S.HotkeyFreeMic);
                HotkeyError = "";
            }

            if ((int)Math.Round(CompactAt * 1000) != S.CompactChatAt) CompactAt = S.CompactChatAt / 1000d;
            PcControl = S.PcControl;
            if (AgentTasks != S.AgentTasks)
            {
                AgentTasks = S.AgentTasks;
                ShowSchedules();
            }
            PreferQuota = S.PreferQuota;
            TaskConfirmation = Same(TaskConfirmation, S.TaskConfirmation, TaskConfirmations);
            TaskCountdownSeconds = S.TaskCountdownSeconds;
            if (_shownModels != SavedModels)
            {
                _shownModels = SavedModels;
                foreach (var picker in Pickers) picker.Show();
            }
            BuiltInGuide = S.BuiltInGuide;
            LearnPreferences = S.LearnPreferences;

            FreeMicHeadphones = S.FreeMicHeadphones;
            if ((int)Math.Round(FreeMicMinLevel) != S.FreeMicMinLevel) FreeMicMinLevel = S.FreeMicMinLevel;
            if (_shownInput != S.SttBackend) ShowInput();
            if (SpeechModel?.Value != S.SttModel)
            {
                SpeechModel = SpeechModelChoices.FirstOrDefault(c => c.Value == S.SttModel);
                if (SpeechModel == null) LoadSpeechModels();
            }
            if (SpeechSource?.Value != _host.SpeechDownloadSource) SpeechSource = SpeechSources.FirstOrDefault(c => c.Value == _host.SpeechDownloadSource);
            if (Microphone?.Value != S.SttInputDevice) Microphone = Microphones.FirstOrDefault(m => m.Value == S.SttInputDevice) ?? Microphones[0];

            if (WindowsVoice?.Value != _host.WindowsVoice?.Id) WindowsVoice = WindowsVoices.FirstOrDefault(v => v.Value == _host.WindowsVoice?.Id);
            if (KokoroSpeakerIndex != S.KokoroSpeaker) KokoroSpeakerIndex = S.KokoroSpeaker;
            if (_shownAudioCpp != SavedAudioCpp) ShowAudioCpp();
            if (_shownReader != _host.PlayingBackend) ShowReader();
        }
        finally { _loading = false; }
    }

    private void ShowAudioCpp()
    {
        var moved = AudioCppFolder != S.AudiocppInstallation || VoiceModel?.Path != S.AudiocppModelPath;
        _shownAudioCpp = SavedAudioCpp;
        AudioCppFolder = S.AudiocppInstallation;
        if (moved) LoadVoiceModels();
        Gpu = Gpus.FirstOrDefault(g => g.Value == S.AudiocppGpuIndex.ToString()) ?? Gpus.FirstOrDefault();
        ReferenceAudio = S.AudiocppRefAudioPath;
        ReferenceText = S.AudiocppPromptText;
        Seed = S.AudiocppSeed;
        RefreshVoiceStatus();
    }

    private static Choice? Same(Choice? shown, string saved, IReadOnlyList<Choice> choices) => shown?.Value == saved ? shown : choices.FirstOrDefault(c => c.Value == saved) ?? choices[0];
    private static bool SameFolder(string first, string second) => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
    private string PetFolder => S.PetPath.Length > 0 ? S.PetPath : Skyreach.Core.Pets.PetCatalog.DefaultPetDirectory;
}
