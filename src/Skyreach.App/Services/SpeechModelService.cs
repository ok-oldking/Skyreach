using Avalonia.Threading;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Voice;

namespace Skyreach.App.Services;

/// <summary>Downloads, deletes and lists the speech models, for the settings window and for Skyreach's own chat. Called on the UI thread.</summary>
public sealed class SpeechModelService(AppHost host)
{
    /// <summary>What a user can choose, for speech recognition and for reading.</summary>
    public IReadOnlyList<SpeechModel> All => [.. SpeechModels.Choices(host.Settings.SttModel), KokoroSpeech.Model, .. Programs(), .. AudioCppCatalog.Voices.Select(v => v.Download), GsvCatalog.Model];
    public SpeechModel? Find(string key) => All.Concat(SpeechModels.All).FirstOrDefault(m => m.Key == key.Trim());

    /// <summary>The audio.cpp program that fits, and the installed one if that is another.</summary>
    private IEnumerable<SpeechModel> Programs() => new[] { Fit?.Build, AudioCppCatalog.Installed }.OfType<AudioCppBuild>().Distinct().Select(b => b.Download);

    /// <summary>What fits the graphics cards of this PC. Null until <see cref="FindFitAsync"/> has looked.</summary>
    public AudioCppFit? Fit { get; private set; }
    /// <summary>The cards that can run GSV-TTS-Lite, the best one first.</summary>
    public IReadOnlyList<string> GsvCards { get; private set; } = [];
    /// <summary>Replaced in tests, which have other cards.</summary>
    internal Func<Task<IReadOnlyList<NvidiaCard>>> NvidiaCards = NvidiaCard.ListAsync;

    public async Task<AudioCppFit> FindFitAsync()
    {
        var nvidia = NvidiaCards();
        var cards = await Task.Run(host.Platform.Desktop.GraphicsCards);
        var fit = AudioCppCatalog.Choose(cards, await nvidia);
        GsvCards = GsvCatalog.Cards(await nvidia).Select(c => c.Name).ToList();
        if (Fit?.Build != fit.Build) Log.Info($"audio.cpp {fit.Build.Label} fits the graphics cards: {string.Join(", ", cards.Select(c => $"{c.Name} (Vulkan {c.Vulkan?.ToString() ?? "none"}{(c.IsReal ? "" : ", virtual")})"))}");
        return Fit = fit;
    }

    /// <summary>The voice model for audio.cpp to show: the chosen one, else one that is there, else one that suits this PC.</summary>
    public AudioCppVoice ShownVoice => AudioCppCatalog.Voice(host.Settings.AudiocppModel) ?? AudioCppCatalog.Voices.FirstOrDefault(v => SpeechModels.IsInstalled(v.Download))
        ?? Fit?.Suggested ?? AudioCppCatalog.Qwen;

    public static bool Reads(SpeechModel model) => SpeechModels.Reads(model);
    /// <summary>The value of the playing_backend setting that reads with it.</summary>
    public static string ReaderOf(SpeechModel model) => model.Kind switch { SpeechModelKind.Kokoro => "sherpa", SpeechModelKind.Gsv => "gsv", _ => "audiocpp" };
    public SpeechModelDownload DownloadOf(SpeechModel model) => model.Kind switch
    {
        SpeechModelKind.Kokoro => host.KokoroDownload,
        SpeechModelKind.AudioCppProgram => host.AudioCppDownload,
        SpeechModelKind.AudioCppVoice => host.AudioCppVoiceDownload,
        SpeechModelKind.AudioCppAligner => host.AudioCppAlignerDownload,
        SpeechModelKind.Gsv => host.GsvDownload,
        _ => host.SpeechDownload
    };
    public bool IsDownloading(SpeechModel model) => DownloadOf(model) is { IsRunning: true } download && download.ModelKey == model.Key;
    /// <summary>It is the one that is chosen for its purpose, whether that is on or not.</summary>
    public bool IsSelected(SpeechModel model) => !Reads(model) ? model.Key == host.Settings.SttModel
        : host.PlayingBackend == ReaderOf(model) && (model.Kind != SpeechModelKind.AudioCppVoice || model.Key == host.Settings.AudiocppModel);
    /// <summary>Deleting it would take away what Skyreach uses now.</summary>
    public bool InUse(SpeechModel model) => IsSelected(model) && (Reads(model) || !host.UsesDirectAudio);

    /// <summary>Start a download. Returns false when another one is running. The model in use stays in use.</summary>
    /// <param name="installed">Called on a worker thread once the model is ready.</param>
    public bool Download(SpeechModel model, Action? installed = null)
    {
        var download = DownloadOf(model);
        if (download.IsRunning) return false;
        // An installed one is replaced, and its files must not be open then.
        if (!Reads(model)) host.Dictation.Unload(model.Key);
        download.Start(model, host.SpeechDownloadSource, () =>
        {
            if (host.Settings.SttModel == model.Key) host.PreloadSpeech();
            if (ReaderOf(model) == "audiocpp" && Reads(model)) Dispatcher.UIThread.Invoke(() => UseAudioCppAsync(model)).GetAwaiter().GetResult();
            if (model.Kind == SpeechModelKind.Gsv) Dispatcher.UIThread.Invoke(() => { if (host.PlayingBackend == "gsv") host.ApplyReader(); });
            installed?.Invoke();
        });
        return true;
    }

    private async Task UseAudioCppAsync(SpeechModel model)
    {
        if (AudioCppCatalog.Builds.FirstOrDefault(b => b.Download == model) is { } build)
        {
            await host.StopAudioCppAsync();
            await Task.Run(() => AudioCppCatalog.DeleteOthers(build));
        }
        if (host.PlayingBackend == "audiocpp") host.ApplyReader();
    }

    /// <summary>Returns false when Windows did not let go of the files.</summary>
    public async Task<bool> DeleteAsync(SpeechModel model)
    {
        var stops = InUse(model) && ReaderOf(model) is "audiocpp" or "gsv";
        try
        {
            if (!Reads(model)) host.Dictation.Unload(model.Key);
            if (stops) await (model.Kind == SpeechModelKind.Gsv ? host.StopGsvAsync() : host.StopAudioCppAsync());
            await Task.Run(() =>
            {
                SpeechModels.Delete(model);
                // What a cancelled download left behind is large.
                if (model.Kind == SpeechModelKind.Gsv && Directory.Exists(GsvCatalog.Staging)) Directory.Delete(GsvCatalog.Staging, recursive: true);
            });
            Log.Info($"Deleted speech model {model.Key}");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not delete the speech model", error);
            return false;
        }
        finally { if (stops) host.ApplyReader(); }
    }
}
