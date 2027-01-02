using System.Text.RegularExpressions;

namespace Skyreach.Core.Localization;

/// <summary>
/// Turns an error into something the user can act on, in the language of the app. Agents and Windows send errors in English,
/// and many of them name no next step.
/// </summary>
public static partial class UserErrors
{
    /// <summary>With the name of the agent, because several can work at the same time and each has limits of its own.</summary>
    internal const string LimitReached = "{0} has reached its usage limit. Wait until it resets, or choose another model or agent.";
    internal static readonly (Regex Pattern, string Text)[] Known =
    [
        (Flagged(), "The provider refused this message, because it may break its usage policy. Say it differently and send it again."),
        (Limit(), LimitReached),
        (SignIn(), "You are not signed in. Sign in to Codex Desktop or with \"codex login\", then choose Reconnect in Settings → Chat."),
        (TooLong(), "This chat became too long for the model, so Skyreach goes on in a new session. Send your message again."),
        (NoModel(), "This model is not available for your account. Choose another one."),
        (Network(), "The connection was interrupted. Check your network, then send it again."),
        (Overloaded(), "The provider is busy at the moment. Try again in a minute."),
        (NoServer(), "Codex could not start or has stopped. Choose Reconnect in Settings → Chat. If that does not help, update the Codex CLI or Codex Desktop."),
        (Recognition(), "Could not turn your speech into text. Try again, or choose another speech model in Settings → Recording."),
        (NoSpeechModel(), "Download the speech model in Settings, Recording first"),
        (Voice(), "The local voice failed. Test it in Settings → Reading aloud, or choose another voice there."),
        (CodexVoice(), "Codex could not read this aloud. Try again, or choose another voice in Settings → Reading aloud."),
        (Download(), "The download failed. Check your network, or choose another source and try again."),
        (Microphone(), "Could not start the microphone. Check that it is connected, that no other app holds it, and that Windows allows apps to use it."),
    ];

    /// <summary>What Skyreach puts before an error to say how far a message got.</summary>
    private static readonly string[] Openings =
    [
        "Skyreach tried to resume after the usage limit reset, but it was still reached.",
        "The message was not delivered.",
        "It is not certain whether the message was delivered. Look into the chat before anything is sent again.",
        "Codex could not do this:",
        "Antigravity refused the message.",
        Chat.AgentTasks.RecoverGaveUp,
        Chat.AgentTasks.RecoverInterrupted,
        Chat.AgentTasks.RecoverUnsafe
    ];
    /// <summary>What <see cref="Voice.RemoteSpeech"/> puts before its errors.</summary>
    private const string RemoteVoice = "Remote voice: ";
    private const string WaitedThere = "The message was still waiting there, so it may never have been read.";

    [GeneratedRegex("invalid prompt|flagged|usage policy|content policy|safety reasons|cyber_policy", RegexOptions.IgnoreCase)] private static partial Regex Flagged();
    [GeneratedRegex("(usage|session|weekly|daily|hourly|hour) limit|hit your (\\S+ )?limit|rate.?limit|quota|resource.?exhausted|out of (\\S+ )?(usage|credits)|credit balance is too low|too many requests|\\b429\\b", RegexOptions.IgnoreCase)] private static partial Regex Limit();
    [GeneratedRegex("unauthori[sz]ed|not (logged|signed) in|\\b401\\b|token (has )?expired|log ?in again|sign ?in again|refresh token", RegexOptions.IgnoreCase)] private static partial Regex SignIn();
    [GeneratedRegex("context (window|length)|maximum context|too many tokens|context_length_exceeded|(prompt|conversation) is too long|input token count", RegexOptions.IgnoreCase)] private static partial Regex TooLong();
    [GeneratedRegex("model .{0,80}(not (supported|available|found)|does not exist)|unsupported model", RegexOptions.IgnoreCase)] private static partial Regex NoModel();
    [GeneratedRegex("stream (disconnected|closed|error)|error sending request|connection (lost|reset|refused|closed|failed)|network (error|is unreachable)|dns error|proxy", RegexOptions.IgnoreCase)] private static partial Regex Network();
    [GeneratedRegex("overloaded|at capacity|server_error|internal server error|service unavailable|\\b50[0234]\\b", RegexOptions.IgnoreCase)] private static partial Regex Overloaded();
    [GeneratedRegex("Codex app server", RegexOptions.IgnoreCase)] private static partial Regex NoServer();
    [GeneratedRegex("^Speech recognition failed")] private static partial Regex Recognition();
    [GeneratedRegex("^The speech model .* has not been downloaded")] private static partial Regex NoSpeechModel();
    [GeneratedRegex("^(audio\\.cpp|GPT-SoVITS( could not read this)?:|Kokoro:|Could not load Kokoro)")] private static partial Regex Voice();
    [GeneratedRegex("^(The Codex voice session|Codex did not open a voice chat|Codex answered the reply|The call |The voice service)")] private static partial Regex CodexVoice();
    [GeneratedRegex("^(Could not download |The download )|failed its SHA-256 check")] private static partial Regex Download();
    [GeneratedRegex("^Could not start the microphone:", RegexOptions.IgnoreCase)] private static partial Regex Microphone();

    /// <summary>The text for the user. What nobody has translated keeps its own words, so that it can still be looked up.</summary>
    /// <param name="agent">The name of the agent that the error comes from, or "" when it is not from one or not known.</param>
    /// <param name="single">There is no other account to switch to.</param>
    public static string Explain(string message, string agent = "", bool single = false)
    {
        message = message.Trim();
        if (message.Length == 0) return message;
        var translated = Localizer.T(message);
        // What is in the catalog is a text of Skyreach, in every language.
        if (translated != message || HasChinese(message) || ChineseCatalog.Strings.ContainsKey(message)) return translated;
        if (Chat.ClaudeAccounts.IsMissingError(message) || Chat.ClaudeAccounts.IsSignedOutError(message)
            || message.StartsWith("The Codex account ", StringComparison.Ordinal)) return message;
        if (Chat.TurnFailure.CauseIn(message) is { } cause) return Localizer.T(Chat.TurnFailure.Text, cause);
        if (message.IndexOf(RemoteVoice, StringComparison.Ordinal) is >= 0 and var at)
            return message.Contains("the key was refused", StringComparison.Ordinal) ? Localizer.T("The voice server refused the API key. Check it in Settings → Reading aloud.")
                : Localizer.T("The voice server could not read this. Check it in Settings → Reading aloud. It said: {0}", message[(at + RemoteVoice.Length)..]);
        // What Git said stays as it is. It can name a network or a sign-in that has nothing to do with the agent.
        foreach (var opening in new[] { Chat.AgentTasks.SyncHold, Chat.AgentTasks.SyncOpen })
            if (message.StartsWith(opening, StringComparison.Ordinal)) return Localizer.T(opening) + message[opening.Length..];
        foreach (var opening in Openings)
            if (message.StartsWith(opening, StringComparison.Ordinal))
                return (Localizer.T(opening) + " " + Explain(message[opening.Length..], agent, single)).Trim();
        if (message.EndsWith(WaitedThere, StringComparison.Ordinal))
            return Explain(message[..^WaitedThere.Length], agent, single) + " " + Localizer.T(WaitedThere);
        foreach (var (pattern, text) in Known)
            if (pattern.IsMatch(message))
                return text == LimitReached && single ? Localizer.T("Usage limit reached. Wait until it resets.")
                    : text == LimitReached ? Localizer.T(text, agent.Length > 0 ? agent : Named(message) ?? Localizer.T("The agent")) : Localizer.T(text);
        return Localizer.Instance.Language == "en" || IsOwn(message) ? message : Localizer.T("Something went wrong. Try again. The error was: {0}", message);
    }

    /// <summary>An agent has used up its limit, and did not fail in another way.</summary>
    public static bool IsLimit(string message) => Limit().IsMatch(message) && !Flagged().IsMatch(message);
    /// <summary>No further message fits into the chat.</summary>
    public static bool IsTooLong(string message) => TooLong().IsMatch(message) && !IsLimit(message) && !Flagged().IsMatch(message);
    private static string? Named(string message) => new[] { "Codex", "Claude Code", "Antigravity" }.FirstOrDefault(name => message.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Skyreach's own sentence that waits for a translation. It is no foreign error.</summary>
    private static bool IsOwn(string message) => message.StartsWith("Skyreach ", StringComparison.Ordinal);
    private static bool HasChinese(string message) => message.Any(c => c is >= '\u4e00' and <= '\u9fff');
}
