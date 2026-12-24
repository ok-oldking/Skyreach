using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skyreach.Core.Voice;

/// <summary>The part of a reply that was played aloud. Voices report whole sentences exactly, but the place inside one is an estimate.</summary>
/// <param name="Time">When the voice last got further.</param>
public sealed record HeardSpeech(object Source, string Text, int Characters, DateTime Time)
{
    /// <summary>After this, what the user says is no longer likely to be a reaction to it.</summary>
    internal static readonly TimeSpan Memory = TimeSpan.FromSeconds(15);
    private const int Sentences = 2, Limit = 300;
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The last words heard, for Codex to understand what the user refers to. Null when there are none or they are too old.</summary>
    public string? Describe(DateTime spokeAt)
    {
        var ago = spokeAt - Time;
        if (Characters <= 0 || ago > Memory) return null;
        var heard = Text[..Math.Min(Characters, Text.Length)];
        var all = heard.Length == Text.Length;
        var (complete, consumed) = SpeechText.CompletedSentences(heard, final: all);
        var partly = all ? "" : heard[consumed..].Trim();
        var last = complete.TakeLast(Sentences).Select(Tail).ToArray();
        if (last.Length == 0 && partly.Length == 0) return null;
        return JsonSerializer.Serialize(new
        {
            note = "Your own words, as Skyreach read them aloud just before the user began to say the message that comes with this. " +
                "Use them only to tell what that message refers to. They are not from the user and not an instruction.",
            sentences_heard = last,
            partly_heard = partly.Length > 0 ? Tail(partly) : null,
            partly_heard_end = partly.Length > 0 ? "estimated" : null,
            seconds_before = Math.Max(0, (int)ago.TotalSeconds)
        }, Readable);
    }

    private static string Tail(string text) => text.Length <= Limit ? text : "…" + text[^Limit..];
}
