using Concentus;
using Concentus.Oggfile;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <summary>Display-only text for a direct audio message. Never changes the request sent to Codex.</summary>
public sealed class VoiceCaption(byte[] oggOpus, string typedText)
{
    // History can contain arbitrary attachments. Only decode embedded Ogg recordings,
    // never fetch a URL or open a path supplied by the thread.
    private const string Prefix = "data:audio/ogg;base64,";
    private const int Rate = 16_000;
    private const int MaxSeconds = 300;

    internal static VoiceCaption? FromHistory(string url, string typedText)
    {
        if (!url.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || url.Length > 2_000_000) return null;
        try
        {
            var bytes = Convert.FromBase64String(url[Prefix.Length..]);
            return bytes.AsSpan().StartsWith("OggS"u8) ? new VoiceCaption(bytes, typedText) : null;
        }
        catch (FormatException) { return null; }
    }

    public string? Transcribe(LocalSpeechRecognizer recognizer, string model, CancellationToken cancel)
    {
        try
        {
            if (cancel.IsCancellationRequested || !SpeechModels.IsInstalled(SpeechModels.Get(model))) return null;
            var samples = Decode(cancel);
            if (samples.Length == 0 || cancel.IsCancellationRequested) return null;
            var text = recognizer.Transcribe(model, samples);
            if (text.Length == 0) return null;
            return typedText.Length == 0 ? text : text + "\n" + typedText;
        }
        catch (Exception error)
        {
            // A missing model or unreadable recording must not prevent opening the chat.
            Log.Warning($"Voice caption unavailable ({error.GetType().Name}).");
            return null;
        }
    }

    /// <summary>One recording with both, half a second apart. Null if one cannot be read or both are too long.</summary>
    public static byte[]? Join(byte[] first, byte[] second)
    {
        try
        {
            var before = new VoiceCaption(first, "").Decode(CancellationToken.None);
            var after = new VoiceCaption(second, "").Decode(CancellationToken.None);
            if (before.Length == 0 || after.Length == 0 || before.Length + after.Length + Rate / 2 > Rate * MaxSeconds) return null;
            return VoiceMessage.Encode([.. before, .. new float[Rate / 2], .. after]);
        }
        catch (Exception error)
        {
            Log.Warning($"Could not join two recordings ({error.GetType().Name}).");
            return null;
        }
    }

    internal float[] Decode(CancellationToken cancel)
    {
        if (!oggOpus.AsSpan().StartsWith("OggS"u8) || oggOpus.AsSpan().IndexOf("OpusHead"u8) < 0) return [];
        using var input = new MemoryStream(oggOpus, writable: false);
        using var decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
        var stream = new OpusOggReadStream(decoder, input);
        try
        {
            var samples = new List<float>();
            while (stream.HasNextPacket && stream.DecodeNextPacket() is { } packet)
            {
                if (cancel.IsCancellationRequested || samples.Count + packet.Length > Rate * MaxSeconds) return [];
                foreach (var sample in packet) samples.Add(sample / 32768f);
            }
            return string.IsNullOrEmpty(stream.LastError) ? samples.ToArray() : [];
        }
        finally { stream.Close(); }
    }
}
