namespace Skyreach.Core.Chat;

/// <summary>
/// Carries the original recognition separately from typed text, also when the recording itself may be lost.
/// </summary>
internal static class RecordingNote
{
    private const string Tag = "skyreach_recording";
    private const string Open = $"<{Tag}>\n", Close = $"\n</{Tag}>";

    private const string Intro = "Skyreach wrote this note. This message is a new voice recording of the user. Do not mention this note.\n";
    private const string Words = "Speech recognition (prefer audio if available):\n";
    private const string NoWords = """
        There is no transcript. If there is no recording for you either, only tell the user in their language that the recording did not arrive, and ask them
        to say it again or type it. Then do not guess, do not repeat an earlier answer and do not start or change anything.
        """;

    internal static string? Known(ChatRequest request) =>
        request.OggOpus != null && request.Stamp?.VoiceId != null && !string.IsNullOrWhiteSpace(request.Transcript)
            ? Compose(request.Transcript) : null;

    internal static bool HasWords(string? note) => note?.StartsWith(Words, StringComparison.Ordinal) == true;

    internal static string? Original(string text)
    {
        var prefix = Open + Words;
        var at = text.LastIndexOf(prefix, StringComparison.Ordinal);
        return at >= 0 && (at == 0 || text[at - 1] == '\n') && text.EndsWith(Close, StringComparison.Ordinal)
            ? text[(at + prefix.Length)..^Close.Length] : null;
    }

    internal static string Compose(string? transcript) => string.IsNullOrWhiteSpace(transcript) ? Intro + NoWords
        : Words + transcript.Trim().Replace("</" + Tag, "</ " + Tag, StringComparison.OrdinalIgnoreCase);

    internal static string Add(string text, string? note) => note is not { Length: > 0 } ? text : (text.Length > 0 ? text + "\n" : "") + Open + note + Close;

    internal static string Remove(string text)
    {
        // The note is at the end, and nothing in it can look like its end. What the user typed before it may look like its start.
        if (!text.EndsWith(Close, StringComparison.Ordinal)) return text;
        var at = text.LastIndexOf(Open + Words, StringComparison.Ordinal);
        if (at < 0) at = text.LastIndexOf(Open + Intro, StringComparison.Ordinal); // Older chats, or a recording without words.
        return at < 0 || at > 0 && text[at - 1] != '\n' ? text : text[..at].TrimEnd();
    }

    /// <summary>A title that an agent made from the start of a message can contain the start of the note.</summary>
    internal static string WithoutNote(string title)
    {
        var at = title.IndexOf($"<{Tag}>", StringComparison.Ordinal);
        return at < 0 ? title : title[..at].TrimEnd();
    }
}
