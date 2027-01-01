using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// The agent of a task ends its answer with one line for Skyreach: whether all is well, something outside still runs or the user is needed, and a sentence for the user. With it, Skyreach tells the user about
/// a simple result itself. Without it, or when something needs attention, the agent of Skyreach's chat reads the result first.
/// </summary>
internal static partial class TaskOutcome
{
    private const int Longest = 300;

    /// <param name="label">What the user asked for, in the language they speak with Skyreach.</param>
    /// <param name="investigation">Only an unscheduled read can offer an optimization for confirmation.</param>
    public static string Request(string label, string? investigation = null) => $"""
        Skyreach added this to the message. {AgentTools.LongWaits}
        End your final answer with one extra line in exactly this form. Skyreach reads it to the user and takes it off the answer:
        SKYREACH: done | <one short sentence with the outcome, to be spoken, in the language of "{label.ReplaceLineEndings(" ")}">
        Write done when the work is finished and checked, also when it only takes effect after a restart or reload, when only an optional check in real use is left, or when the user should know something about it. Add that to the line as a second short sentence, and to the answer above it, where the user can find it later.
        A finished investigation is done even if the suggested change is not implemented. Put recommendations and unrelated observations in the answer.{Offer(investigation)}
        For remaining work add one line per separate acceptance check before any WAIT or RESOLVED lines and the footer:
        SKYREACH-ITEM user | <one concrete decision, login or action only the user can take now>
        Use agent instead for unfinished engineering, external for a dependency, optional for non-blocking verification (only optional items can accompany done). Write in the user's language. For an external item settled entirely by one public GitHub check append " | " and its URL as below. Do not repeat items already tracked.
        Write waiting instead of done if your own work succeeded and only something outside this chat still runs, such as a build server, and the user has nothing to decide or do about it now. Say what still runs and what to check afterwards.
        Without ITEM lines, only when public GitHub results would settle the entire wait, name each of them on a line of its own, immediately before any SKYREACH-RESOLVED line and the waiting footer. Skyreach checks them and closes the wait when all are there:
        SKYREACH-WAIT https://github.com/OWNER/REPO/actions/runs/ID for a run that has to succeed, SKYREACH-WAIT https://github.com/OWNER/REPO/pull/NUMBER for a pull request that has to be merged, or SKYREACH-WAIT https://github.com/OWNER/REPO/releases/tag/TAG | NUMBER for a release that has to be public with at least that many files.
        Omit all of them for private repositories, uncertain targets, or when anything else remains to be done after them, such as a merge, a tag or another check.
        Write attention if required work failed, is not finished, was not checked, was refused, or needs the user to decide or act. A separate problem outside the request belongs in the answer only. Name only what is open. It stays on the user's list until it is resolved.
        """;

    private const string Optimize = "SKYREACH-OPTIMIZE ";

    private static string Offer(string? id) => id == null ? "" : "\n" + $"""
        Only for a completed investigation with concrete, unimplemented optimizations, combine them into one proposal for user review. Omit it for speculation, routine findings, work already handled or when the user declined. Immediately above the done footer, after any other records, write exactly one line in the user's language (max 300 characters per field, no pipes, commands, permissions or approvals):
        {Optimize}{id} | <specific change and scope> | <how to verify it and the expected result>
        """;

    internal sealed record Optimization(string Scope, string Verification);

    // Only read the final record of an explicit done answer. Prose and quoted examples are never requests.
    internal static Optimization? TakeOptimization(string id, ref string report)
    {
        var at = report.LastIndexOf('\n') + 1;
        if (at == 0 || report.Length - at > 660 || !report.AsSpan(at).StartsWith(Optimize, StringComparison.Ordinal)
            || report.AsSpan(0, at).Contains(Optimize, StringComparison.Ordinal) || Line().IsMatch(report)) return null;
        var fields = report[at..].Split('|', StringSplitOptions.TrimEntries);
        if (fields is not [var key, var scope, var verification] || key != Optimize + id ||
            !Valid(scope) || !Valid(verification) || scope == verification) return null;
        report = report[..at].TrimEnd();
        return new(scope, verification);

        static bool Valid(string value) => value.Length is >= 4 and <= 300 && value.Any(char.IsLetter)
            && !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
            && value.IndexOfAny(['<', '>', '`']) < 0 && !value.Contains("SKYREACH:", StringComparison.OrdinalIgnoreCase)
            && !value.Contains(Optimize, StringComparison.OrdinalIgnoreCase)
            && value.ToLowerInvariant() is not ("none" or "unknown" or "todo" or "暂无建议" or "暂无方案");
    }

    [GeneratedRegex(@"^[ \t>*_`]*SKYREACH:[ \t]*(done|waiting|attention|incomplete)[ \t]*\|[ \t]*(.*?)[ \t*_`\r]*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex Line();

    /// <summary>
    /// The answer without the line, and the sentence for the user, which is null when the result is not simple. Attention is the sentence of an agent that said that something
    /// is still open, "" when it did not say what, and null otherwise. Waiting is true when that is only something outside that still runs, and nothing the user is needed for.
    /// </summary>
    public static (string Result, string? Say, string? Attention, bool Waiting) Read(string answer) => Read(answer, out _);

    // A long but clear done footer still confirms completion even when unsuitable for speech.
    public static (string Result, string? Say, string? Attention, bool Waiting) Read(string answer, out bool done)
    {
        done = false;
        if (Line().Matches(answer) is not { Count: > 0 } lines) return (answer, null, null, false);
        var last = lines[^1];
        var after = answer[(last.Index + last.Length)..];
        var said = last.Groups[2].Value.Trim();
        var result = (answer[..last.Index].TrimEnd() + (after.Trim().Length > 0 ? "\n\n" + after.Trim() : "")).Trim();
        bool Is(string word) => last.Groups[1].Value.Equals(word, StringComparison.OrdinalIgnoreCase);
        // What follows was added by Skyreach, such as that an action was refused.
        var clear = after.Trim().Length == 0 && said.Length > 0 && said[0] != '<' && said[^1] is not ('?' or '？');
        done = clear && Is("done");
        var simple = done && said.Length <= Longest;
        var open = Is("done") ? null : said.Length == 0 || said[0] == '<' ? "" : Cut(said);
        return (result.Length > 0 ? result : said, simple ? said : null, open, clear && Is("waiting"));
    }

    // Only relay a complete, explicit attention line verbatim while the task is still running.
    public static string? Prompt(string answer)
    {
        if (Line().Matches(answer) is not { Count: > 0 } lines) return null;
        var last = lines[^1];
        // Structured reports are routed once after the criteria are available.
        if (answer.Contains("SKYREACH-ITEM ", StringComparison.Ordinal) || answer.Contains("SKYREACH-RESOLVED ", StringComparison.Ordinal)) return null;
        var text = last.Groups[2].Value.Trim();
        return last.Groups[1].Value.Equals("attention", StringComparison.OrdinalIgnoreCase)
            && answer.AsSpan(last.Index + last.Length).Trim().IsEmpty && text.Length is > 0 and <= Longest && text[0] != '<' ? text : null;
    }

    private static string Cut(string text)
    {
        if (text.Length <= Longest) return text;
        return text[..(char.IsHighSurrogate(text[Longest - 1]) ? Longest - 1 : Longest)] + "…";
    }
}
