using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Download, choose and delete audio.cpp and its voice models.</summary>
public sealed partial class SettingsViewModel
{
    private SpeechModelService Files => _host.SpeechModelFiles;
    private AudioCppVoice ShownVoice => VoiceModel is { } choice ? AudioCppCatalog.Voice(choice.Value)! : Files.ShownVoice;

    /// <summary>The graphics card, and the version of audio.cpp for it.</summary>
    [ObservableProperty] private string _programText = "";
    [ObservableProperty] private string _programStatus = "";
    [ObservableProperty] private string _driverHint = "";
    [ObservableProperty] private bool _canDownloadProgram;
    [ObservableProperty] private bool _canDeleteProgram;
    [ObservableProperty] private bool _isDownloadingProgram;
    [ObservableProperty] private bool _isUnpackingProgram;
    [ObservableProperty] private double _programDownloadPercent;

    [ObservableProperty] private IReadOnlyList<Choice> _voiceModels = [];
    [ObservableProperty] private Choice? _voiceModel;
    [ObservableProperty] private string _voiceModelNote = "";
    [ObservableProperty] private string _voiceModelStatus = "";
    [ObservableProperty] private bool _canDownloadVoice;
    [ObservableProperty] private bool _canDeleteVoice;
    [ObservableProperty] private bool _isDownloadingVoice;
    [ObservableProperty] private double _voiceDownloadPercent;
    /// <summary>The aligner, for subtitles that follow the voice exactly. On the processor it would slow the voice down.</summary>
    [ObservableProperty] private bool _offersAligner;
    [ObservableProperty] private string _alignerStatus = "";
    [ObservableProperty] private bool _canDownloadAligner;
    [ObservableProperty] private bool _canDeleteAligner;
    [ObservableProperty] private bool _isDownloadingAligner;
    [ObservableProperty] private double _alignerDownloadPercent;
    /// <summary>The model copies the voice of a sample. Otherwise it has its own voices.</summary>
    [ObservableProperty] private bool _copiesSample;
    [ObservableProperty] private bool _usesSampleText;
    [ObservableProperty] private bool _needsSample;
    [ObservableProperty] private IReadOnlyList<Choice> _voiceSpeakers = [];
    [ObservableProperty] private Choice? _voiceSpeaker;
    [ObservableProperty] private IReadOnlyList<Choice> _gpus = [];
    [ObservableProperty] private Choice? _gpu;
    /// <summary>One sample for every engine that copies a voice.</summary>
    [ObservableProperty] private string _referenceAudio = "";
    [ObservableProperty] private string _referenceText = "";
    [ObservableProperty] private decimal _seed;

    private bool _lookedForCards;
    /// <summary>Windows did not let go of the program or of a model.</summary>
    private bool _programKept, _voiceKept, _alignerKept;

    /// <summary>Only once audio.cpp is shown, because it starts a program.</summary>
    private async Task FindGraphicsCardsAsync()
    {
        _lookedForCards = true;
        await Files.FindFitAsync();
        if (_detached) return;
        ShowGptSovits();
        ShowAudioCpp();
    }

    private void ShowAudioCpp()
    {
        var loading = _loading;
        // Replacing the lists clears what is selected for a moment.
        _loading = true;
        try
        {
            _shownAudioCpp = SavedAudioCpp;
            VoiceModels = AudioCppCatalog.Voices.Select(v => new Choice(v.Key,
                $"{(SpeechModels.IsInstalled(v.Download) ? "✓ " : "")}{v.Download.Label} · {(v.CopiesSample ? T("Clones reference audio") : T("Does not clone reference audio"))}", Needs(v))).ToList();
            VoiceModel = VoiceModels.First(c => c.Value == Files.ShownVoice.Key);
            var gpus = (Files.Fit?.Cards ?? []).Select(name => new Choice(name, name)).Prepend(new("", T("Automatic"))).ToList();
            if (gpus.All(g => g.Value != S.AudiocppGpu)) gpus.Add(new(S.AudiocppGpu, Files.Fit == null ? S.AudiocppGpu : T("{0} (not connected)", S.AudiocppGpu)));
            Gpus = gpus;
            Gpu = gpus.First(g => g.Value == S.AudiocppGpu);
            (ReferenceAudio, ReferenceText) = (S.VoiceSamplePath, S.VoiceSampleText);
            Seed = S.AudiocppSeed;
            ShowSpeakers();
        }
        finally { _loading = loading; }
        RefreshVoiceStatus();
    }

    private static string Needs(AudioCppVoice voice) => voice.Measured is { } measured
        ? T("{0} GB disk · {1} GB peak VRAM · {2}× real time", voice.DiskLabel, measured.MemoryLabel, measured.SpeedLabel)
        : T("{0} GB disk · VRAM and speed not measured", voice.DiskLabel);

    private void ShowSpeakers()
    {
        var loading = _loading;
        _loading = true;
        try
        {
            var voice = ShownVoice;
            CopiesSample = voice.CopiesSample;
            UsesSampleText = voice.UsesSampleText;
            NeedsSample = CopiesSample && !voice.RequiresSample && ReferenceAudio.Length == 0;
            VoiceModelNote = T(voice.Note);
            VoiceSpeakers = voice.Speakers.Select(s => new Choice(s.Id, $"{s.Name} · {(s.IsFemale ? T("Female") : T("Male"))} · {T(s.Language)}")).ToList();
            VoiceSpeaker = VoiceSpeakers.FirstOrDefault(c => c.Value == voice.Speaker(S.AudiocppSpeakerOf(voice.Key))?.Id);
        }
        finally { _loading = loading; }
    }

    private void RefreshAudioCpp()
    {
        if (!_lookedForCards) _ = FindGraphicsCardsAsync();
        var (fit, installed) = (Files.Fit, AudioCppCatalog.Installed);
        var download = _host.AudioCppDownload;
        IsDownloadingProgram = download.IsRunning;
        IsUnpackingProgram = download is { IsRunning: true, Progress.Unpacking: true };
        ProgramDownloadPercent = (download.Progress?.Fraction ?? 0) * 100;
        CanDownloadProgram = !IsDownloadingProgram && fit != null && installed != fit.Build;
        CanDeleteProgram = !IsDownloadingProgram && installed != null;
        ProgramText = fit == null ? T("Looking for the graphics card…")
            : fit.Cards.Count == 0 ? T("No suitable graphics card · version for the processor") : T("{0} · version for {1}", fit.Cards[0], fit.Build.Label);
        DriverHint = fit is { OldDriver: true } ? T("With a newer NVIDIA driver, Skyreach can offer a faster version.") : "";
        ProgramStatus = IsUnpackingProgram ? T("Unpacking {0}…", "audio.cpp")
            : IsDownloadingProgram ? DownloadText("audio.cpp", download.Progress!)
            : _programKept ? T("The files are still in use. Try again in a moment.")
            : CanDownloadProgram && download.Error.Length > 0 ? UserErrors.Explain(download.Error)
            : installed == null ? fit == null ? "" : T("Not downloaded yet ({0} from GitHub).", fit.Build.Download.SizeLabel)
            : CanDownloadProgram ? T("The version for {0} is installed. The one above fits this PC better ({1} from GitHub).", installed.Label, fit!.Build.Download.SizeLabel)
            : T("Ready. Stored in {0}", SpeechModels.Directory(installed.Download));

        var voice = ShownVoice;
        var voiceDownload = _host.AudioCppVoiceDownload;
        var voiceInstalled = SpeechModels.IsInstalled(voice.Download);
        IsDownloadingVoice = voiceDownload.IsRunning;
        VoiceDownloadPercent = (voiceDownload.Progress?.Fraction ?? 0) * 100;
        CanDownloadVoice = !IsDownloadingVoice && !voiceInstalled;
        CanDeleteVoice = !IsDownloadingVoice && voiceInstalled;
        VoiceModelStatus = IsDownloadingVoice ? DownloadText(Files.Find(voiceDownload.ModelKey!)!.Label, voiceDownload.Progress!)
            : _voiceKept ? T("The files are still in use. Try again in a moment.")
            : voiceInstalled ? T("Ready. Stored in {0}", SpeechModels.Directory(voice.Download))
            : voiceDownload.ModelKey == voice.Key && voiceDownload.Error.Length > 0 ? UserErrors.Explain(voiceDownload.Error)
            : T("Not downloaded yet ({0}).", voice.Download.SizeLabel);

        var aligner = _host.AudioCppAlignerDownload;
        var alignerInstalled = SpeechModels.IsInstalled(AudioCppCatalog.Aligner);
        IsDownloadingAligner = aligner.IsRunning;
        AlignerDownloadPercent = (aligner.Progress?.Fraction ?? 0) * 100;
        CanDownloadAligner = !IsDownloadingAligner && !alignerInstalled;
        CanDeleteAligner = !IsDownloadingAligner && alignerInstalled;
        OffersAligner = (installed ?? fit?.Build) is { Backend: not "cpu" } || IsDownloadingAligner || alignerInstalled;
        AlignerStatus = IsDownloadingAligner ? DownloadText(AudioCppCatalog.Aligner.Label, aligner.Progress!)
            : _alignerKept ? T("The files are still in use. Try again in a moment.")
            : alignerInstalled ? T("Ready. Stored in {0}", SpeechModels.Directory(AudioCppCatalog.Aligner))
            : aligner.Error.Length > 0 ? UserErrors.Explain(aligner.Error)
            : T("Not downloaded yet ({0}).", AudioCppCatalog.Aligner.SizeLabel);

        var sampleError = voice.SampleError(S.VoiceSamplePath, S.VoiceSampleText);
        VoiceStatusOk = installed != null && voiceInstalled && sampleError == null;
        // What is shown as ready has to read the next reply too, also when the chat downloaded it.
        if (VoiceStatusOk && S.AudiocppModel.Length == 0) ChooseShownVoice();
        if (!_testingVoice) VoiceStatus = installed == null || !voiceInstalled ? T("Download audio.cpp and a voice model to use this voice.")
            : sampleError != null ? T(sampleError) : T("Ready · {0} backend", installed.Label);
    }

    private void OnAudioCppDownloadChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_detached || !UseAudioCpp) return;
        // The end of a download changes the marks in the list, and may choose the model.
        if (IsDownloadingProgram && !_host.AudioCppDownload.IsRunning || IsDownloadingVoice && !_host.AudioCppVoiceDownload.IsRunning) ShowAudioCpp();
        else RefreshVoiceStatus();
    });

    [RelayCommand]
    private void DownloadProgram()
    {
        _programKept = false;
        if (Files.Fit is { } fit) Files.Download(fit.Build.Download);
    }
    [RelayCommand] private void CancelProgramDownload() => _host.AudioCppDownload.Cancel();
    [RelayCommand]
    private async Task DeleteProgramAsync()
    {
        if (AudioCppCatalog.Installed is not { } build) return;
        StopVoiceTest();
        _programKept = !await Files.DeleteAsync(build.Download);
        if (!_detached) RefreshVoiceStatus();
    }

    [RelayCommand]
    private void DownloadVoice()
    {
        _voiceKept = false;
        ChooseShownVoice();
        Files.Download(ShownVoice.Download);
    }
    [RelayCommand] private void CancelVoiceDownload() => _host.AudioCppVoiceDownload.Cancel();
    [RelayCommand]
    private async Task DeleteVoiceAsync()
    {
        StopVoiceTest();
        _voiceKept = !await Files.DeleteAsync(ShownVoice.Download);
        if (!_detached) ShowAudioCpp();
    }

    [RelayCommand]
    private void DownloadAligner()
    {
        _alignerKept = false;
        Files.Download(AudioCppCatalog.Aligner);
    }
    [RelayCommand] private void CancelAlignerDownload() => _host.AudioCppAlignerDownload.Cancel();
    [RelayCommand]
    private async Task DeleteAlignerAsync()
    {
        StopVoiceTest();
        _alignerKept = !await Files.DeleteAsync(AudioCppCatalog.Aligner);
        if (!_detached) RefreshVoiceStatus();
    }

    /// <summary>A model that was only suggested so far becomes the user's choice when they use it.</summary>
    private void ChooseShownVoice()
    {
        if (S.AudiocppModel != ShownVoice.Key) Save(s => s.AudiocppModel = ShownVoice.Key);
    }

    partial void OnVoiceModelChanged(Choice? value)
    {
        if (_loading || value is null) return;
        VoicePlayed = _voiceKept = false;
        Save(s => s.AudiocppModel = value.Value);
        ShowSpeakers();
        RefreshVoiceStatus();
    }
    partial void OnVoiceSpeakerChanged(Choice? value)
    {
        if (_loading || value is null) return;
        VoicePlayed = false;
        Save(s => s.ChooseAudiocppSpeaker(ShownVoice.Key, value.Value));
    }
    partial void OnGpuChanged(Choice? value) { if (value is not null) Save(s => s.AudiocppGpu = value.Value); }
    partial void OnReferenceAudioChanged(string value)
    {
        NeedsSample = CopiesSample && !ShownVoice.RequiresSample && value.Length == 0;
        SaveSample(s => s.VoiceSamplePath = Plain(value));
    }
    partial void OnReferenceTextChanged(string value) => SaveSample(s => s.VoiceSampleText = value);
    private void SaveSample(Action<Skyreach.Core.Configuration.AppSettings> change)
    {
        if (_loading) return;
        VoicePlayed = false;
        Save(change);
        // Both engines show it already.
        (_shownAudioCpp, _shownGptSovits) = (SavedAudioCpp, SavedGptSovits);
        if (UseGptSovits || UseAudioCpp) RefreshVoiceStatus();
    }
    partial void OnSeedChanged(decimal value) => Save(s => s.AudiocppSeed = (long)value);
}
