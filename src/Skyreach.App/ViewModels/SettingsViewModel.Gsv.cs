using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Download, set up and delete GSV-TTS-Lite.</summary>
public sealed partial class SettingsViewModel
{
    public bool UseGsv { get => _host.PlayingBackend == "gsv"; set { if (value) SelectReader("gsv"); } }
    public string GsvDescription => T("Copies a voice with GPT-SoVITS v2ProPlus. For NVIDIA cards. {0} download.", GsvCatalog.Model.SizeLabel);

    [ObservableProperty] private string _gsvStatus = "";
    /// <summary>Where the installed parts really came from.</summary>
    [ObservableProperty] private string _gsvOrigin = "";
    [ObservableProperty] private bool _canDownloadGsv;
    [ObservableProperty] private bool _canDeleteGsv;
    [ObservableProperty] private bool _isDownloadingGsv;
    [ObservableProperty] private bool _isUnpackingGsv;
    [ObservableProperty] private double _gsvDownloadPercent;
    [ObservableProperty] private IReadOnlyList<Choice> _gsvPythonSources = [];
    [ObservableProperty] private Choice? _gsvPythonSource;
    [ObservableProperty] private IReadOnlyList<Choice> _gsvPackageSources = [];
    [ObservableProperty] private Choice? _gsvPackageSource;
    [ObservableProperty] private IReadOnlyList<Choice> _gsvTorchSources = [];
    [ObservableProperty] private Choice? _gsvTorchSource;
    [ObservableProperty] private IReadOnlyList<Choice> _gsvGpus = [];
    [ObservableProperty] private Choice? _gsvGpu;
    [ObservableProperty] private string _gsvReferenceAudio = "";
    [ObservableProperty] private string _gsvReferenceText = "";

    /// <summary>What the user entered. It is saved, and used, once both files fit together.</summary>
    [ObservableProperty] private string _gsvGptWeights = "";
    [ObservableProperty] private string _gsvSovitsWeights = "";
    [ObservableProperty] private string _gsvWeightsStatus = "";
    [ObservableProperty] private bool _hasGsvWeights;

    private (string, string)? _shownWeights;
    private bool _gsvKept;
    private (string, string, string, string, string, string, string, string, string) _shownGsv;
    private (string, string, string, string, string, string, string, string, string) SavedGsv => (S.GsvGptPath, S.GsvSovitsPath, S.GsvRefAudioPath, S.GsvPromptText, S.GsvGpu, S.GsvPythonSource, S.GsvPackageSource, S.GsvTorchSource, Instance.Language);

    private void ShowGsv()
    {
        var loading = _loading;
        // Replacing the lists clears what is selected for a moment.
        _loading = true;
        try
        {
            _shownGsv = SavedGsv;
            var sources = _host.GsvSources;
            IReadOnlyList<Choice> List(GsvPart part) => GsvCatalog.SourcesOf(part).Select(s => new Choice(s.Key, T(s.Label))).ToList();
            GsvPythonSource = (GsvPythonSources = List(GsvPart.Python)).First(c => c.Value == sources.Python);
            GsvPackageSource = (GsvPackageSources = List(GsvPart.Packages)).First(c => c.Value == sources.Packages);
            GsvTorchSource = (GsvTorchSources = List(GsvPart.PyTorch)).First(c => c.Value == sources.PyTorch);
            var gpus = Files.GsvCards.Select(name => new Choice(name, name)).Prepend(new("", T("Automatic"))).ToList();
            if (gpus.All(g => g.Value != S.GsvGpu)) gpus.Add(new(S.GsvGpu, Files.Fit == null ? S.GsvGpu : T("{0} (not connected)", S.GsvGpu)));
            GsvGpu = (GsvGpus = gpus).First(g => g.Value == S.GsvGpu);
            (GsvReferenceAudio, GsvReferenceText) = (S.GsvRefAudioPath, S.GsvPromptText);
            // Half of a new pair stays until the saved one changes.
            if (_shownWeights != (S.GsvGptPath, S.GsvSovitsPath))
            {
                _shownWeights = (S.GsvGptPath, S.GsvSovitsPath);
                (GsvGptWeights, GsvSovitsWeights) = (S.GsvGptPath, S.GsvSovitsPath);
            }
            ShowGsvWeights();
            OnPropertyChanged(nameof(GsvDescription));
        }
        finally { _loading = loading; }
    }

    private void RefreshGsv()
    {
        if (!_lookedForCards) _ = FindGraphicsCardsAsync();
        var (download, installed) = (_host.GsvDownload, GsvCatalog.Installed);
        var suitable = Files.GsvCards.Count > 0;
        IsDownloadingGsv = download.IsRunning;
        IsUnpackingGsv = download is { IsRunning: true, Progress.Unpacking: true };
        GsvDownloadPercent = (download.Progress?.Fraction ?? 0) * 100;
        CanDownloadGsv = !IsDownloadingGsv && !installed && suitable;
        CanDeleteGsv = !IsDownloadingGsv && (installed || Directory.Exists(GsvCatalog.Staging));
        GsvStatus = IsDownloadingGsv ? GsvProgress(download.Progress!)
            : _gsvKept ? T("The files are still in use. Try again in a moment.")
            : installed ? T("Ready. Stored in {0}", GsvCatalog.Folder)
            : Files.Fit == null ? T("Looking for the graphics card…")
            : !suitable ? T("GSV-TTS-Lite needs an NVIDIA graphics card from GTX 16 or RTX 20 on, with driver {0} or newer.", GsvCatalog.LeastDriver)
            : download.Error.Length > 0 ? UserErrors.Explain(download.Error)
            : T("Not downloaded yet ({0}). Installing needs {1} GB of free disk space.", GsvCatalog.Model.SizeLabel, GsvCatalog.SpaceToInstall >> 30);
        GsvOrigin = installed ? string.Join(" · ", GsvCatalog.InstalledFrom().Select(p => T("{0} from {1}", PartName(p.Part), string.Join(", ", p.Labels.Select(l => T(l)))))) : "";

        var (ok, message) = AppHost.GsvStatus(S);
        VoiceStatusOk = ok;
        if (!_testingVoice) VoiceStatus = ok ? T("Ready · {0} backend", "CUDA 12.8") : T(message);
    }

    private static string PartName(GsvPart part) => part switch { GsvPart.Packages => T("Packages"), GsvPart.Model => T("Voice model"), _ => part.ToString() };

    private static string GsvProgress(SpeechDownloadProgress p) => p.Unpacking ? T(p.Step)
        : !Enum.TryParse<GsvPart>(p.Step, out var part) ? T("Starting the download…")
        : T("Downloading {0} from {1}: {2:F0} of {3:F0} MiB", PartName(part), T(GsvCatalog.LabelOf(part, p.Source)), p.Downloaded / 1048576d, p.Total / 1048576d);

    private void OnGsvDownloadChanged() => Dispatcher.UIThread.Post(() => { if (!_detached && UseGsv) RefreshVoiceStatus(); });

    [RelayCommand]
    private void DownloadGsv()
    {
        _gsvKept = false;
        Files.Download(GsvCatalog.Model);
    }
    [RelayCommand] private void CancelGsvDownload() => _host.GsvDownload.Cancel();
    [RelayCommand]
    private async Task DeleteGsvAsync()
    {
        StopVoiceTest();
        _gsvKept = !await Files.DeleteAsync(GsvCatalog.Model);
        if (!_detached) RefreshVoiceStatus();
    }

    private void SaveGsv(Action<Skyreach.Core.Configuration.AppSettings> change)
    {
        if (_loading) return;
        VoicePlayed = false;
        Save(change);
        _shownGsv = SavedGsv;
        if (UseGsv) RefreshVoiceStatus();
    }

    /// <summary>A path as Explorer copies it has quotes.</summary>
    private static string Plain(string path) => path.Trim().Trim('"').Trim();

    private void ShowGsvWeights()
    {
        var (gpt, sovits) = (Plain(GsvGptWeights), Plain(GsvSovitsWeights));
        HasGsvWeights = gpt.Length > 0 || sovits.Length > 0;
        GsvWeightsStatus = GsvSettings.WeightsProblem(gpt, sovits) is { } problem ? T(problem)
            : HasGsvWeights ? T("Reads with this voice.") : T("Reads with the model that comes with GSV-TTS-Lite.");
    }

    private void SaveGsvWeights()
    {
        if (_loading) return;
        ShowGsvWeights();
        var pair = (Plain(GsvGptWeights), Plain(GsvSovitsWeights));
        if (pair == (S.GsvGptPath, S.GsvSovitsPath) || GsvSettings.WeightsProblem(pair.Item1, pair.Item2) != null) return;
        _shownWeights = pair;
        SaveGsv(s => (s.GsvGptPath, s.GsvSovitsPath) = pair);
    }

    [RelayCommand]
    private void UseOwnGsvWeights()
    {
        GsvGptWeights = "";
        GsvSovitsWeights = "";
    }

    partial void OnGsvGptWeightsChanged(string value) => SaveGsvWeights();
    partial void OnGsvSovitsWeightsChanged(string value) => SaveGsvWeights();
    partial void OnGsvReferenceAudioChanged(string value) => SaveGsv(s => s.GsvRefAudioPath = value.Trim());
    partial void OnGsvReferenceTextChanged(string value) => SaveGsv(s => s.GsvPromptText = value);
    partial void OnGsvGpuChanged(Choice? value) { if (value is not null) SaveGsv(s => s.GsvGpu = value.Value); }
    partial void OnGsvPythonSourceChanged(Choice? value) { if (value is not null) SaveGsv(s => s.GsvPythonSource = value.Value); }
    partial void OnGsvPackageSourceChanged(Choice? value) { if (value is not null) SaveGsv(s => s.GsvPackageSource = value.Value); }
    partial void OnGsvTorchSourceChanged(Choice? value) { if (value is not null) SaveGsv(s => s.GsvTorchSource = value.Value); }
}
