using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// Read the execution agent’s final status separately from the user-facing body.
/// </summary>
internal static partial class TaskOutcome
{
    private const int Longest = 300;

    /// <param name="label">What the user asked for, in the language they speak with Skyreach.</param>
    /// <param name="investigation">Only an unscheduled read can offer an optimization for confirmation.</param>
    public static string Request(string label, string? investigation = null) => $"""
        Skyreach added this to the message. {AgentTools.LongWaits}
        Write the final answer directly for the user, including evidence, limitations and any failure or external state.{Offer(investigation)}
        End with one extra line in the language of "{label.ReplaceLineEndings(" ")}":
        SKYREACH: done | <short spoken conclusion>
        Use done only for completed, checked work. Use failed for failure, unverified for incomplete checks,
        waiting for an external result or attention for a question only the user can answer.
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

    [GeneratedRegex(@"^[ \t>*_`]*SKYREACH:[ \t]*(done|waiting|attention|incomplete|failed|unverified)[ \t]*\|[ \t]*(.*?)[ \t*_`\r]*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex Line();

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

    private static readonly HashSet<string> BareStatus = ["done", "alldone", "completed", "complete", "finished", "success", "successful", "ok", "okay", "taskdone", "taskcompleted", "taskcomplete",
        "taskfinished", "完成", "已完成", "完成了", "任务完成", "任务已完成", "已处理", "已处理完成", "好的"];

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>The answer holds something to read, and not only that the task is over. The status lines for Skyreach and a sentence that repeats them are no output.</summary>
    internal static bool HasOutput(string answer)
    {
        var said = Line().Matches(answer).Select(m => Letters(m.Groups[2].Value)).ToHashSet();
        var body = Letters(string.Join("\n", Line().Replace(answer, "").Split('\n').Where(l => !l.TrimStart().StartsWith("SKYREACH-", StringComparison.Ordinal))));
        return body.Length > 0 && !said.Contains(body) && !BareStatus.Contains(body);
    }

    [GeneratedRegex(@"\.\w{1,12}[:#]\d+\b")] private static partial Regex SourceLocation();

    // Only for the top list. The report, speech and persisted unread state are independent of this estimate.
    internal static bool HasDetails(string result, string? spoken)
    {
        var summary = Letters(spoken ?? "");
        var lines = 0;
        var length = 0;
        foreach (var raw in result.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty || line.StartsWith("SKYREACH-") || line.StartsWith("SKYREACH:") || line.TrimStart('#').StartsWith(" ")) continue;
            var words = Letters(line.ToString());
            if (words.Length == 0 || BareStatus.Contains(words) || summary.Contains(words, StringComparison.Ordinal)) continue;
            // A specific reference or a linked deliverable can be useful even in one short finding.
            if (line.Contains("](", StringComparison.Ordinal) || line.Contains("://", StringComparison.Ordinal) ||
                SourceLocation().IsMatch(line)) return true;
            // Count compact CJK text more heavily. Several findings need less text than a single paragraph.
            length += words.Sum(c => c >= '\u2e80' ? 3 : 1);
            lines++;
            if (length >= 120 || lines >= 2 && length >= 48) return true;
        }
        return false;
    }

    internal static string? ExplicitFailure(string answer)
    {
        var lines = Line().Matches(answer);
        if (lines.Count == 0) return null;
        return lines[^1].Groups[1].Value.ToLowerInvariant() switch
        {
            "failed" => "failed",
            "unverified" => AgentTasks.Unverified,
            _ => null
        };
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
