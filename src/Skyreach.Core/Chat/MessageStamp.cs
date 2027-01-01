using System.Globalization;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

internal enum MessageInput { Typed, Voice, Mic }

/// <summary>Local time at submission. The previous accepted message is known when the queue drains.</summary>
internal sealed partial record MessageStamp(DateTimeOffset Sent, MessageInput Input)
{
    internal const string Instructions = "Skyreach prefixes user messages with [local time, optional +Nm since the previous user message, optional input]. " +
        "Date and UTC offset appear when needed. No input label means typed, voice means deliberate speech, mic means open microphone and may be unrelated. Never mention or repeat this prefix.";

    // A reply may cover several messages, even within the same minute. Retries keep the same ID.
    private static int _next = Random.Shared.Next(90_000_000);
    private readonly string _id = (10_000_000 + Interlocked.Increment(ref _next) % 90_000_000).ToString(CultureInfo.InvariantCulture);
    internal string? VoiceId => Input == MessageInput.Typed ? null : _id;

    internal DateTimeOffset? Previous { get; init; }
    internal bool Fresh { get; init; }

    internal string Tag
    {
        get
        {
            var full = Fresh || Previous is not { } last || Sent.Date != last.Date || Sent.Offset != last.Offset;
            var when = Sent.ToString(full ? "yyyy-MM-dd HH:mm zzz" : "HH:mm", CultureInfo.InvariantCulture);
            var gap = Previous is { } before && (Sent - before).TotalMinutes is >= 5 and var minutes
                ? FormattableString.Invariant($" +{(long)minutes}m") : "";
            var source = Input switch { MessageInput.Mic => " mic", MessageInput.Voice => " voice", _ => "" };
            return $"[{when}{gap}{source}{(VoiceId == null ? "" : " #" + VoiceId)}]";
        }
    }

    // U+2063 (invisible separator) distinguishes our prefix from literal timestamps in old and new chats.
    // Remove exactly one, even when the user's first words are another copy of the tag.
    internal string Add(string text) => Tag + "\u2063" + (text.Length == 0 ? "" : " " + text);

    [GeneratedRegex(@"^\[(?:[0-9]{4}-[0-9]{2}-[0-9]{2} )?[0-9]{2}:[0-9]{2}(?: [+-][0-9]{2}:[0-9]{2})?(?: \+[0-9]+m)?(?: (?<input>voice|mic)(?: #(?<id>[0-9]{8}))?)?\]\u2063 ?")]
    private static partial Regex Prefix();

    internal static string? ReadVoiceId(string text) => Prefix().Match(text).Groups["id"] is { Success: true } id ? id.Value : null;
    internal static MessageInput? ReadInput(string text) => Prefix().Match(text) is { Success: true } stamp ? stamp.Groups["input"].Value switch
    {
        "mic" => MessageInput.Mic,
        "voice" => MessageInput.Voice,
        _ => MessageInput.Typed
    } : null;

    internal static string Remove(string text) => Prefix().Replace(text, "", 1);
}
