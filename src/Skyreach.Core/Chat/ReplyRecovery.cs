using System.Text.Json;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>What became of the message that was open when Skyreach last closed.</summary>
public enum RecoveredReply
{
    /// <summary>The reply is still being written, or the message still waits in Codex's queue. Skyreach follows it.</summary>
    Following,
    /// <summary>The reply ended without Skyreach. The history shows it.</summary>
    Finished,
    /// <summary>The reply was cut off. Only the user can continue it.</summary>
    Interrupted,
    /// <summary>Codex never got the message.</summary>
    Missing
}

/// <summary>
/// The message in Skyreach's own chat whose reply has not ended yet, saved so that the next start can find it.
/// It holds no text. <paramref name="RanHere"/> means that Skyreach's own app server ran the reply, so it ended with Skyreach.
/// <paramref name="Cut"/> means that the reply is known to have stopped halfway.
/// </summary>
internal sealed record OpenReply(string Thread, string ClientId, bool RanHere = false, bool Cut = false, bool Report = false);

/// <summary>The message behind the Continue button.</summary>
internal static class ContinueMessage
{
    internal const string Open = "\n<skyreach_continue>\n", Close = "\n</skyreach_continue>";

    public static string Text => Localizer.T("Continue the interrupted reply") + Open + """
        The user pressed Continue in Skyreach. The reply before this message was cut off when the app that ran it closed.
        First check what was already done, without changing anything: files, commands, and messages or tasks that were sent.
        A step without a recorded result may still have taken effect. Never repeat such a step unless your check shows that it
        did not happen, or that repeating it does no harm. If you cannot tell, ask the user first.
        Then finish only what is left of the user's request, in the language the user used. If nothing is left, say so.
        """ + Close;
}
