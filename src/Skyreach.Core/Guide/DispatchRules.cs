using System.Text.RegularExpressions;

namespace Skyreach.Core.Guide;

/// <summary>
/// Finds rules about when Skyreach sends a task: countdowns, automatic sending and confirmation before that. The app decides this itself (see
/// <see cref="Chat.DispatchPolicy"/>), so a copy in the user's AGENTS.md would only contradict it. Everything else there stays word for word.
/// </summary>
internal static partial class DispatchRules
{
    private const string Near = @"[^.。!！?？;；\n]{0,40}?", Sends = @"(?:\bsen[dt]\w*|\bdispatch\w*|\blaunch\w*|发送|派发|派单|发出)", Task = @"(?:\btasks?\b|任务)",
        AtOnce = @"(?:\bimmediate(?:ly)?\b|\bright away\b|\bat once\b|\bwithout (?:asking|confirm\w*|waiting)|立即|立刻|马上|直接|直发|(?:无需|不用|不必)确认)",
        Confirms = @"(?:\b(?:re)?confirm\w*|\bapprov\w*|\bmanual\w*|确认|手动|批准)", Time = @"\d+\s*(?:-\s*)?(?:s\b|sec\w*|minutes?\b|秒|分钟)";

    [GeneratedRegex(@"\bcount(?:s|ing)?[ -]?downs?\b|倒计时", RegexOptions.IgnoreCase)] private static partial Regex Countdown();
    [GeneratedRegex(@"\bdispatch\w*|\bsen[dt]\w*|\bqueued?\b|\bdrafts?\b|派发|派单|发送|排队|草稿|skyreach", RegexOptions.IgnoreCase)] private static partial Regex Sending();
    [GeneratedRegex(Task, RegexOptions.IgnoreCase)] private static partial Regex About();
    [GeneratedRegex(@"\bauto(?:matic(?:ally)?)?[ -]?(?:send|dispatch|launch)\w*|自动(?:发送|派发|派单|发出)", RegexOptions.IgnoreCase)] private static partial Regex Automatic();
    // The task itself is what is sent, and not something that a task sends.
    [GeneratedRegex(Sends + @"[^.。!！?？;；\n]{0,20}?" + Task + "|" + Task + Near + Sends + @"|\bdispatch(?:es|ed|ing)?\b|派单", RegexOptions.IgnoreCase)] private static partial Regex SendsTask();
    [GeneratedRegex(Sends + Near + AtOnce + "|" + AtOnce + Near + Sends + "|" + Confirms + Near + @"(?:\bbefore\b|\bthen\b|\bprior\b|前|后|再)" + Near + Sends + "|" + Sends + Near + @"(?:\bafter\b|\bonly\b|\bneeds?\b|前|后|需)" + Near + Confirms
        + "|" + Time + Near + Sends + "|" + Sends + Near + Time, RegexOptions.IgnoreCase)] private static partial Regex Timing();
    [GeneratedRegex(@"^\s*(?:(?:pause|restart|reset|start|resume|stop|cancel)\s+(?:it|them)\b|(?:it|they|others?|otherwise|everything else|only then)\b|其余|其他|否则|用户一开口)", RegexOptions.IgnoreCase)] private static partial Regex GoesOn();
    [GeneratedRegex(@"(?<=[.!?])\s+|(?<=[。！？])")] private static partial Regex Sentences();
    [GeneratedRegex(@"\b(?=[0-9a-f]*\d)[0-9a-f]{7,8}\b")] private static partial Regex TaskId();
    [GeneratedRegex(@"^(\s*(?:[-*]\s+|\d+[.)]\s+)?)(.*)$")] private static partial Regex Line();

    /// <summary>One sentence by itself is such a rule.</summary>
    private static bool States(string sentence) => About().IsMatch(sentence) && Countdown().IsMatch(sentence) && Sending().IsMatch(sentence)
        || SendsTask().IsMatch(sentence) && (Countdown().IsMatch(sentence) || Automatic().IsMatch(sentence) || Timing().IsMatch(sentence));

    /// <summary>The text has such a rule in it, maybe beside something else.</summary>
    public static bool In(string text) => Without(text) != text;

    /// <summary>A handoff about work on the countdown names its task and is no rule.</summary>
    public static bool In(GuideNote note) => !(note.Section == GuideSection.Recent && TaskId().IsMatch(note.Text)) && In(note.Text);

    /// <summary>One line without the sentences that are such rules, or "" when nothing else was in it.</summary>
    public static string Without(string line)
    {
        var sentences = Sentences().Split(line);
        // "Keep dispatch voice-controlled. The countdown is 20 seconds." says only together what it is about.
        if (!States(line) && !sentences.Any(States) && !(About().IsMatch(line) && Countdown().IsMatch(line) && Sending().IsMatch(line))) return line;
        var together = SendsTask().IsMatch(line);
        List<string> kept = [];
        var removed = false;
        foreach (var sentence in sentences)
        {
            removed = States(sentence) || together && (Countdown().IsMatch(sentence) || Automatic().IsMatch(sentence)) || removed && GoesOn().IsMatch(sentence);
            if (!removed) kept.Add(sentence);
        }
        if (kept.Count == sentences.Length) return line;
        // What only introduced the rule says nothing without it.
        if (kept.All(s => SendsTask().IsMatch(s) && s.Length < 60)) return "";
        return string.Join(line.Contains('。') ? "" : " ", kept.Select(s => s.Trim())).Trim();
    }

    /// <summary>What the user wrote, line by line. Code, headings and all other lines stay as they are.</summary>
    public static string WithoutIn(string text)
    {
        var code = false;
        List<string> lines = [];
        foreach (var line in text.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) code = !code;
            var parts = Line().Match(line);
            var rest = parts.Groups[2].Value;
            if (code || rest.Length == 0 || rest.StartsWith('#') || rest.StartsWith("<!--", StringComparison.Ordinal) || rest.StartsWith("```", StringComparison.Ordinal) || Without(rest) is var kept && kept == rest) lines.Add(line);
            else if (kept.Length > 0) lines.Add(parts.Groups[1].Value + kept);
        }
        return string.Join('\n', lines);
    }

    public static GuideDocument Without(GuideDocument document) => document
        .WithOwn(WithoutIn(document.Before), WithoutIn(document.After))
        .With(document.Notes.Select(n => In(n) ? n with { Text = Without(n.Text) } : n).Where(n => n.Text.Length > 0));
}
