namespace Skyreach.Core.Chat;

/// <summary>
/// Goes along with a recording to an agent that may not get it, so that a lost recording never looks like an empty message. The history hides it again.
/// </summary>
internal static class RecordingNote
{
    private const string Tag = "skyreach_recording";
    private const string Open = $"<{Tag}>\n", Close = $"\n</{Tag}>";

    private const string Intro = "Skyreach wrote this note. This message is a new voice recording of the user. Do not mention this note.\n";
    private const string Words = """
        If you can hear the recording, go by it, because the transcript below can contain mistakes. If there is no recording for you, the transcript is
        what the user said: also give it to show_transcript, and answer it like any other message. Transcript made on this PC:
        """;
    private const string NoWords = """
        There is no transcript. If there is no recording for you either, only tell the user in their language that the recording did not arrive, and ask them
        to say it again or type it. Then do not guess, do not repeat an earlier answer and do not start or change anything.
        """;

    internal static string Compose(string? transcript) => Intro + (string.IsNullOrWhiteSpace(transcript) ? NoWords
        : Words + "\n" + transcript.Trim().Replace("</" + Tag, "</ " + Tag, StringComparison.OrdinalIgnoreCase));

    internal static string Add(string text, string? note) => note is not { Length: > 0 } ? text : (text.Length > 0 ? text + "\n" : "") + Open + note + Close;

    internal static string Remove(string text)
    {
        // The note is at the end, and nothing in it can look like its end. What the user typed before it may look like its start.
        var at = text.EndsWith(Close, StringComparison.Ordinal) ? text.LastIndexOf(Open + Intro, StringComparison.Ordinal) : -1;
        return at < 0 || at > 0 && text[at - 1] != '\n' ? text : text[..at].TrimEnd();
    }

    /// <summary>A title that an agent made from the start of a message can contain the start of the note.</summary>
    internal static string WithoutNote(string title)
    {
        var at = title.IndexOf($"<{Tag}>", StringComparison.Ordinal);
        return at < 0 ? title : title[..at].TrimEnd();
    }
}
