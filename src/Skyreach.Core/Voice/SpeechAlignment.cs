using System.Globalization;
using System.Text.Json;

namespace Skyreach.Core.Voice;

/// <summary>Asks audio.cpp when each word of a text is said in its audio (POST /v1/audio/alignments, with a model such as Qwen3 Forced Aligner).</summary>
internal static class SpeechAlignment
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static async Task<IReadOnlyList<SpokenWord>> AlignAsync(Func<HttpContent, CancellationToken, Task<HttpResponseMessage>> post, string model, string text, float[] audio, int rate, CancellationToken ct, string? language = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        text = SpeechText.PrepareForTts(text, language);
        var file = new ByteArrayContent(Wav.Encode(audio, rate));
        file.Headers.ContentType = new("audio/wav");
        using var form = new MultipartFormDataContent { { new StringContent(model), "model" }, { new StringContent(Language(text)), "language" }, { new StringContent(text), "text" }, { file, "file", "speech.wav" } };
        try
        {
            using var response = await post(form, limit.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"the server answered HTTP {(int)response.StatusCode}");
            await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
            using var answer = await JsonDocument.ParseAsync(body, cancellationToken: limit.Token);
            return Read(answer.RootElement, rate);
        }
        catch (JsonException error) { throw new InvalidDataException("the server answered in an unknown way", error); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"it took longer than {Limit.TotalSeconds:0} seconds"); }
    }

    internal static IReadOnlyList<SpokenWord> Read(JsonElement answer, int rate)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array) throw new InvalidDataException("the server sent no times");
        double Time(JsonElement word, string name) => word.TryGetProperty(name, out var seconds) && seconds.TryGetDouble(out var value) ? value
            : word.TryGetProperty(name + "_sample", out var sample) && sample.TryGetDouble(out value) ? value / rate : throw new InvalidDataException("the server sent a word without a time");
        try { return words.EnumerateArray().Select(w => new SpokenWord(w.GetProperty("word").GetString() ?? "", Time(w, "start"), Time(w, "end"))).ToList(); }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException) { throw new InvalidDataException("the server sent times in an unknown way", error); }
    }

    /// <summary>The aligner has to know how to split the text into words. A Chinese text can contain English ones.</summary>
    internal static string Language(string text) => text.Any(c => c is >= '\u3040' and <= '\u30ff') ? "Japanese" : text.Any(c => c is >= '\uac00' and <= '\ud7a3') ? "Korean"
        : text.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.OtherLetter && c >= 0x2E80) ? "Chinese" : "English";
}
