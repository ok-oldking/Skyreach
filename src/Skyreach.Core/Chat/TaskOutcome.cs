using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// The agent of a task ends its answer with one line for Skyreach: whether all is well, and a sentence for the user. With it, Skyreach tells the user about
/// a simple result itself. Without it, or when something needs attention, the agent of Skyreach's chat reads the result first.
/// </summary>
internal static partial class TaskOutcome
{
    private const int Longest = 300;

    /// <param name="label">What the user asked for, in the language they speak with Skyreach.</param>
    public static string Request(string label) => $"""
        Skyreach added this to the message. {AgentTools.LongWaits}
        End your final answer with one extra line in exactly this form. Skyreach reads it to the user and takes it off the answer:
        SKYREACH: done | <one short sentence with the outcome, to be spoken, in the language of "{label.ReplaceLineEndings(" ")}">
        Write attention instead of done if anything failed, is not finished or was not checked, if an action was refused, or if the user has to decide, do or know more than that sentence.
        """;

    [GeneratedRegex(@"^[ \t>*_`]*SKYREACH:[ \t]*(done|attention)[ \t]*\|[ \t]*(.*?)[ \t*_`\r]*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex Line();

    /// <summary>
    /// The answer without the line, and the sentence for the user, which is null when the result is not simple. Attention is the sentence of an agent that said that something
    /// is still open, "" when it did not say what, and null otherwise.
    /// </summary>
    public static (string Result, string? Say, string? Attention) Read(string answer)
    {
        if (Line().Matches(answer) is not { Count: > 0 } lines) return (answer, null, null);
        var last = lines[^1];
        var after = answer[(last.Index + last.Length)..];
        var said = last.Groups[2].Value.Trim();
        var result = (answer[..last.Index].TrimEnd() + (after.Trim().Length > 0 ? "\n\n" + after.Trim() : "")).Trim();
        // What follows was added by Skyreach, such as that an action was refused.
        var simple = after.Trim().Length == 0 && last.Groups[1].Value.Equals("done", StringComparison.OrdinalIgnoreCase)
            && said.Length is > 0 and <= Longest && said[0] != '<' && said[^1] is not ('?' or '？');
        var open = !last.Groups[1].Value.Equals("attention", StringComparison.OrdinalIgnoreCase) ? null : said.Length == 0 || said[0] == '<' ? "" : Cut(said);
        return (result.Length > 0 ? result : said, simple ? said : null, open);
    }

    private static string Cut(string text)
    {
        if (text.Length <= Longest) return text;
        return text[..(char.IsHighSurrogate(text[Longest - 1]) ? Longest - 1 : Longest)] + "…";
    }
}
