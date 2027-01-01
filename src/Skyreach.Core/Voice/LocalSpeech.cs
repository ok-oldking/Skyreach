using System.Diagnostics;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using SherpaOnnx;

namespace Skyreach.Core.Voice;

/// <summary>Turns 16 kHz mono samples into text with a downloaded sherpa-onnx model; one recognizer per model, kept loaded.
/// Decoding runs side by side, so captioning an old recording never holds up dictation.</summary>
public sealed class LocalSpeechRecognizer : IDisposable
{
    private readonly LeasedCache<OfflineRecognizer> _recognizers = new();
    /// <summary>Tests read an installed model without using the user's settings folder.</summary>
    internal string? ModelFolder { get; init; }

    /// <summary>Load a model ahead of time, so the first dictation does not wait for it.</summary>
    public void Preload(string modelKey)
    {
        var model = SpeechModels.Get(modelKey);
        if (!SpeechModels.IsInstalled(model)) return;
        try { _recognizers.Use(model.Key, () => Load(model), _ => true); }
        catch (Exception error) { Log.Error("Could not load the speech recognition model", error); }
    }

    /// <summary>Release the recognizer before its model is deleted or downloaded again. A decode in progress finishes first.</summary>
    public void Unload(string modelKey) => _recognizers.Remove(modelKey);

    public string Transcribe(string modelKey, float[] samples)
    {
        var model = SpeechModels.Get(modelKey);
        return _recognizers.Use(model.Key, () => Load(model), recognizer =>
            SpeechText.JoinSpelledLetters(SpeechParts.Transcribe(samples, part =>
            {
                using var stream = recognizer.CreateStream();
                stream.AcceptWaveform(16_000, part);
                recognizer.Decode(stream);
                return stream.Result.Text;
            })));
    }

    private OfflineRecognizer Load(SpeechModel model)
    {
        if (ModelFolder == null && !SpeechModels.IsInstalled(model))
            throw new FileNotFoundException($"The speech model {model.Label} has not been downloaded");
        var started = Stopwatch.StartNew();
        var folder = ModelFolder ?? SpeechModels.Directory(model);
        string File(string prefix) => Path.Combine(folder, model.ModelFile(prefix));
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16_000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Tokens = File("tokens.txt");
        config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount, 1, 4);
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        switch (model.Kind)
        {
            case SpeechModelKind.Paraformer:
                config.ModelConfig.Paraformer.Model = File("model.");
                break;
            case SpeechModelKind.NemoCtc:
                config.ModelConfig.NeMoCtc.Model = File("model.");
                break;
            case SpeechModelKind.ZipformerTransducer:
            case SpeechModelKind.NemoTransducer:
                config.ModelConfig.Transducer.Encoder = File("encoder");
                config.ModelConfig.Transducer.Decoder = File("decoder");
                config.ModelConfig.Transducer.Joiner = File("joiner");
                if (model.Kind == SpeechModelKind.NemoTransducer) config.ModelConfig.ModelType = "nemo_transducer";
                break;
        }
        config.DecodingMethod = "greedy_search";
        var recognizer = new OfflineRecognizer(config);
        Log.Info($"Loaded speech model {model.Key} in {started.ElapsedMilliseconds} ms");
        return recognizer;
    }

    public void Dispose() => _recognizers.Dispose();
}

public sealed record DictationResult(bool Success, string Message, string Text = "", byte[]? OggOpus = null);

/// <summary>Capture locally and use the input mode selected at the start of each recording.</summary>
public sealed class LocalDictation
{
    /// <summary>A little audio after the key is released, so the last word is not cut off.</summary>
    private static readonly TimeSpan ReleaseTail = TimeSpan.FromMilliseconds(250);

    private readonly IMicrophone _microphone;
    private readonly LocalSpeechRecognizer _recognizer;
    private readonly Lock _gate = new();
    private (IMicrophoneRecording Recording, string? Model)? _active;
    private int _session;

    public LocalDictation(IMicrophone microphone, LocalSpeechRecognizer recognizer)
    {
        _microphone = microphone;
        _recognizer = recognizer;
    }

    /// <summary>How loud the recording is right now, in dB, or NaN while nothing is recorded.</summary>
    public double Level { get { lock (_gate) return _active?.Recording.Level ?? double.NaN; } }

    public bool IsRecording { get { lock (_gate) return _active != null; } }

    public event Action<bool, string>? Started;            // success, message
    public event Action<DictationResult>? Finished;
    internal const string Cancelled = "Dictation cancelled";

    public IReadOnlyList<string> InputDevices()
    {
        try { return _microphone.InputDevices(); }
        catch (Exception error) { Log.Error("Could not list microphones", error); return []; }
    }

    public void Preload(string modelKey) =>
        Task.Run(() => _recognizer.Preload(modelKey));

    public void Unload(string modelKey) => _recognizer.Unload(modelKey);

    /// <param name="modelKey">Local model key, or null for direct Codex audio.</param>
    public void Start(string? modelKey, string deviceName)
    {
        int session;
        lock (_gate) session = ++_session;
        Task.Run(() =>
        {
            try
            {
                if (modelKey != null && !SpeechModels.IsInstalled(SpeechModels.Get(modelKey)))
                    throw new FileNotFoundException("Download the speech model in Settings, Recording first");
                var recording = _microphone.Start(deviceName);
                lock (_gate)
                {
                    if (session != _session) { recording.Dispose(); return; }
                    _active = (recording, modelKey);
                    Log.Info($"Microphone ready mode={modelKey ?? "codex"} device={recording.DeviceName}");
                    Started?.Invoke(true, "The microphone is listening");
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (session != _session) return;
                    Log.Error("Could not start the microphone", error);
                    Started?.Invoke(false, error is FileNotFoundException ? error.Message : $"Could not start the microphone: {error.Message}");
                }
            }
        });
    }

    public void Stop(bool cancel)
    {
        (IMicrophoneRecording Recording, string? Model)? active;
        lock (_gate)
        {
            _session++;
            active = _active;
            _active = null;
        }
        var cancelled = new DictationResult(true, Cancelled);
        if (active is not { } capture)
        {
            if (cancel) Finished?.Invoke(cancelled);
            return;
        }
        Task.Run(async () =>
        {
            try
            {
                float[] samples;
                using (capture.Recording)
                {
                    if (!cancel) await Task.Delay(ReleaseTail);
                    samples = capture.Recording.Stop();
                }
                if (cancel) { Finished?.Invoke(cancelled); return; }
                if (samples.Length == 0) { Finished?.Invoke(new(false, "The microphone captured no audio")); return; }
                if (capture.Model == null)
                {
                    var audio = VoiceMessage.Encode(samples);
                    Finished?.Invoke(audio == null ? new(false, "The microphone was silent")
                        : new(true, "Voice message", OggOpus: audio));
                    return;
                }
                var started = Stopwatch.StartNew();
                var text = _recognizer.Transcribe(capture.Model, samples);
                Log.Info($"Local dictation finished model={capture.Model} chars={text.Length} " +
                         $"duration_s={samples.Length / 16_000.0:F1} latency_ms={started.ElapsedMilliseconds}");
                Finished?.Invoke(new(true, "Recognized", text));
            }
            catch (Exception error)
            {
                Log.Error("Voice input failed", error);
                Finished?.Invoke(new(false, $"Speech recognition failed: {error.Message}"));
            }
        });
    }
}
