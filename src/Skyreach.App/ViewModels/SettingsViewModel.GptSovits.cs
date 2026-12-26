using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Choose the GPT-SoVITS that is on this PC, the weights of a voice and what it runs on.</summary>
public sealed partial class SettingsViewModel
{
    public bool UseGptSovits { get => _host.PlayingBackend == "gsv"; set { if (value) SelectReader("gsv"); } }

    /// <summary>What the user entered. It is saved, and used, once GPT-SoVITS is there.</summary>
    [ObservableProperty] private string _gptSovitsFolder = "";
    [ObservableProperty] private string _gptSovitsFolderStatus = "";
    [ObservableProperty] private IReadOnlyList<Choice> _gptSovitsDevices = [];
    [ObservableProperty] private Choice? _gptSovitsDevice;

    /// <summary>These are saved, and used, once both files fit together.</summary>
    [ObservableProperty] private string _gptWeights = "";
    [ObservableProperty] private string _sovitsWeights = "";
    [ObservableProperty] private string _weightsStatus = "";
    [ObservableProperty] private bool _hasWeights;

    private string? _shownFolder;
    private (string, string)? _shownWeights;
    private (string, string, string, string, string, string, string) _shownGptSovits;
    private (string, string, string, string, string, string, string) SavedGptSovits => (S.GsvFolder, S.GsvGptPath, S.GsvSovitsPath, S.VoiceSamplePath, S.VoiceSampleText, S.GsvGpu, Instance.Language);

    private void ShowGptSovits()
    {
        var loading = _loading;
        // Replacing the list clears what is selected for a moment.
        _loading = true;
        try
        {
            _shownGptSovits = SavedGptSovits;
            var devices = Files.NvidiaNames.Select(name => new Choice(name, name)).Prepend(new("", T("Automatic"))).Append(new(GptSovitsSettings.Processor, T("Processor (slow)"))).ToList();
            if (devices.All(d => d.Value != S.GsvGpu)) devices.Add(new(S.GsvGpu, Files.Fit == null ? S.GsvGpu : T("{0} (not connected)", S.GsvGpu)));
            GptSovitsDevice = (GptSovitsDevices = devices).First(d => d.Value == S.GsvGpu);
            (ReferenceAudio, ReferenceText) = (S.VoiceSamplePath, S.VoiceSampleText);
            // What cannot be used yet stays until the saved one changes.
            if (_shownFolder != S.GsvFolder) GptSovitsFolder = _shownFolder = S.GsvFolder;
            if (_shownWeights != (S.GsvGptPath, S.GsvSovitsPath))
            {
                _shownWeights = (S.GsvGptPath, S.GsvSovitsPath);
                (GptWeights, SovitsWeights) = (S.GsvGptPath, S.GsvSovitsPath);
            }
            ShowFolder();
            ShowWeights();
        }
        finally { _loading = loading; }
    }

    private void RefreshGptSovits()
    {
        if (!_lookedForCards) _ = FindGraphicsCardsAsync();
        ShowFolder();
        var (ok, message) = AppHost.GptSovitsStatus(S);
        VoiceStatusOk = ok;
        if (!_testingVoice) VoiceStatus = ok ? T("Ready. Test the voice to hear it.") : T(message);
    }

    private void SaveGptSovits(Action<Skyreach.Core.Configuration.AppSettings> change)
    {
        if (_loading) return;
        VoicePlayed = false;
        Save(change);
        _shownGptSovits = SavedGptSovits;
        if (UseGptSovits) RefreshVoiceStatus();
    }

    /// <summary>A path as Explorer copies it has quotes.</summary>
    private static string Plain(string path) => path.Trim().Trim('"').Trim();

    private void ShowFolder() => GptSovitsFolderStatus = GptSovitsSettings.FolderProblem(Plain(GptSovitsFolder)) is { } problem ? T(problem) : T("Reads with this GPT-SoVITS. Skyreach changes nothing in its folder.");

    partial void OnGptSovitsFolderChanged(string value)
    {
        if (_loading) return;
        ShowFolder();
        var folder = Plain(value);
        if (folder == S.GsvFolder || folder.Length > 0 && GptSovitsSettings.FolderProblem(folder) != null) return;
        _shownFolder = folder;
        SaveGptSovits(s => s.GsvFolder = folder);
    }

    private void ShowWeights()
    {
        var (gpt, sovits) = (Plain(GptWeights), Plain(SovitsWeights));
        HasWeights = gpt.Length > 0 || sovits.Length > 0;
        WeightsStatus = GptSovitsSettings.WeightsProblem(gpt, sovits) is { } problem ? T(problem)
            : HasWeights ? T("Reads with this voice.") : T("Reads with the model that comes with GPT-SoVITS.");
    }

    private void SaveWeights()
    {
        if (_loading) return;
        ShowWeights();
        var pair = (Plain(GptWeights), Plain(SovitsWeights));
        if (pair == (S.GsvGptPath, S.GsvSovitsPath) || GptSovitsSettings.WeightsProblem(pair.Item1, pair.Item2) != null) return;
        _shownWeights = pair;
        SaveGptSovits(s => (s.GsvGptPath, s.GsvSovitsPath) = pair);
    }

    [RelayCommand]
    private void UseDefaultWeights()
    {
        GptWeights = "";
        SovitsWeights = "";
    }

    partial void OnGptWeightsChanged(string value) => SaveWeights();
    partial void OnSovitsWeightsChanged(string value) => SaveWeights();
    partial void OnGptSovitsDeviceChanged(Choice? value) { if (value is not null) SaveGptSovits(s => s.GsvGpu = value.Value); }
}
