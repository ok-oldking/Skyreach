using Skyreach.Core.Diagnostics;
using Skyreach.Core.Voice;

namespace Skyreach.App.Services;

/// <summary>Downloads, deletes and lists the speech models, for the settings window and for Skyreach's own chat. Called on the UI thread.</summary>
public sealed class SpeechModelService(AppHost host)
{
    /// <summary>What a user can choose, for speech recognition and for reading.</summary>
    public IReadOnlyList<SpeechModel> All => [.. SpeechModels.Choices(host.Settings.SttModel), KokoroSpeech.Model];
    public SpeechModel? Find(string key) => SpeechModels.All.Append(KokoroSpeech.Model).FirstOrDefault(m => m.Key == key.Trim());

    public static bool Reads(SpeechModel model) => model.Kind == SpeechModelKind.Kokoro;
    public SpeechModelDownload DownloadOf(SpeechModel model) => Reads(model) ? host.KokoroDownload : host.SpeechDownload;
    public bool IsDownloading(SpeechModel model) => DownloadOf(model) is { IsRunning: true } download && download.ModelKey == model.Key;
    /// <summary>Deleting it would take away what Skyreach uses now.</summary>
    public bool InUse(SpeechModel model) => Reads(model) ? host.PlayingBackend == "sherpa" : model.Key == host.Settings.SttModel && !host.UsesDirectAudio;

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
            installed?.Invoke();
        });
        return true;
    }

    /// <summary>Returns false when Windows did not let go of the files.</summary>
    public bool Delete(SpeechModel model)
    {
        try
        {
            if (!Reads(model)) host.Dictation.Unload(model.Key);
            SpeechModels.Delete(model);
            Log.Info($"Deleted speech model {model.Key}");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not delete the speech model", error);
            return false;
        }
    }
}
