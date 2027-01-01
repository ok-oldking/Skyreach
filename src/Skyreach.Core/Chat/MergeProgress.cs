using System.Text;
using System.Text.RegularExpressions;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>When a running program last printed something, or began when it has printed nothing yet. In UTC.</summary>
public sealed record AgentTaskOutput(DateTime At, bool Any);

/// <summary>
/// What Skyreach does for a merge, or for several that are checked together, and the end of what the check prints meanwhile. It is only for the user to look at, so it is
/// kept in memory and nothing depends on it. Lines come from any thread.
/// </summary>
internal sealed partial class MergeProgress(TimeProvider clock)
{
    internal const int KeptLines = 12, KeptErrors = 4, KeptStages = 8, KeptTests = 10, LongestLine = 200;
    private sealed record Stage(int Number, string Text, string[] Parts, DateTime Started, DateTime? Ended = null, bool? Passed = null);

    private readonly Lock _gate = new();
    private readonly List<Stage> _stages = [];
    private readonly List<string> _lines = [], _errors = [], _failed = [];
    private string _retry = "";
    private DateTime? _heard;
    private bool _runs;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The same stages for a check that follows, such as of one merge after several did not pass together. What the last one printed is not a part of it.</summary>
    public MergeProgress Next()
    {
        var next = new MergeProgress(clock);
        lock (_gate) next._stages.AddRange(_stages);
        return next;
    }

    /// <summary>The next thing that really begins now. The one before it is over.</summary>
    /// <param name="runs">A program runs that can print something.</param>
    public void Begin(bool runs, string text, params string[] parts)
    {
        lock (_gate)
        {
            End();
            (_heard, _runs) = (null, runs);
            if (runs) _failed.Clear();
            _stages.Add(new(_stages.Count == 0 ? 1 : _stages[^1].Number + 1, text, parts, Now));
            if (_stages.Count > KeptStages) _stages.RemoveAt(0);
        }
    }

    /// <summary>Nothing goes on any more.</summary>
    /// <param name="passed">What came of a check, or null when it was none or was cut short.</param>
    public void End(bool? passed = null)
    {
        lock (_gate)
        {
            _runs = false;
            if (_stages is [.., { Ended: null } last]) _stages[^1] = last with { Ended = Now, Passed = passed };
        }
    }

    /// <summary>The check goes on although it has failed. That and its errors stay readable, however much the next try prints.</summary>
    public void Retry(string text, params string[] parts)
    {
        lock (_gate)
        {
            _retry = Localizer.T(text, [.. parts]) + (_failed.Count > 0 ? " " + Localizer.T("Failed tests: {0}", string.Join(", ", _failed)) : "");
            _lines.Clear();
        }
    }

    public void Print(string line)
    {
        line = CheckOutput.Clean(line);
        lock (_gate)
        {
            if (!_runs) return;
            _heard = Now;
            if (!line.Any(char.IsLetterOrDigit)) return;
            if (RepoWorktrees.FailedTests(line) is { Length: > 0 } test && _failed.Count < KeptTests && !_failed.Contains(test)) _failed.Add(test);
            if (line.Length > LongestLine) line = line[..(char.IsHighSurrogate(line[LongestLine - 1]) ? LongestLine - 1 : LongestLine)] + "…";
            if (_lines is [.., var last] && last == line) return;
            Add(_lines, line, KeptLines);
            if (Problem().IsMatch(line) && !_errors.Contains(line)) Add(_errors, line, KeptErrors);
        }
    }

    private static void Add(List<string> list, string line, int most)
    {
        list.Add(line);
        if (list.Count > most) list.RemoveAt(0);
    }

    [GeneratedRegex(@"^\s*(?:Failed\s+\S|npm ERR!)|(?:^|[\s:])(?:error|fatal)(?:\s+\w+\d+)?\s*:", RegexOptions.IgnoreCase)] private static partial Regex Problem();

    private static string Told(Stage stage)
    {
        var text = Localizer.T(stage.Text, [.. stage.Parts]);
        return stage.Passed is { } passed ? Localizer.T(passed ? "{0} · passed" : "{0} · failed", text) : text;
    }

    /// <summary>What goes on now, for the list of tasks. Null when nothing does.</summary>
    public AgentStep? Step
    {
        get { lock (_gate) return _stages is [.., { Ended: null } now] ? new(Told(now), _heard ?? now.Started) : null; }
    }

    public IReadOnlyList<AgentTaskStep> Steps
    {
        get { lock (_gate) return _stages.Select(s => new AgentTaskStep("merge-" + s.Number, Told(s), s.Started, s.Ended, s.Ended == null)).ToList(); }
    }

    /// <summary>Null while no program runs.</summary>
    public AgentTaskOutput? Output
    {
        get { lock (_gate) return _runs && _stages is [.., var now] ? new(_heard ?? now.Started, _heard != null) : null; }
    }

    /// <summary>The last lines, and before them the errors that are no longer among them. Markdown, or "" when nothing was printed.</summary>
    public string Text
    {
        get
        {
            lock (_gate)
            {
                return string.Join("\n\n", new[] { _retry, Titled("Earlier errors:", _errors.Except(_lines)), Titled(_runs ? "Latest output:" : "Last output:", _lines) }.Where(t => t.Length > 0));
                static string Titled(string title, IEnumerable<string> lines) => string.Join('\n', lines) is { Length: > 0 } text ? Localizer.T(title) + "\n\n" + CheckOutput.Block(text) : "";
            }
        }
    }
}

/// <summary>What a project's own check prints can hold colors, and also a password from its settings. Neither is for the user's screen, a file or a chat.</summary>
internal static partial class CheckOutput
{
    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)?|[@-Z\\-_])")] private static partial Regex Colors();
    // A name keeps its place, so that the line still tells what it is about.
    [GeneratedRegex("""((?:passw(?:or)?d|passphrase|pwd|secret|token|credentials?|(?:api|access|account|private)[ _-]?key|cdk|密码|口令)[\w-]*["']?\s*[:=：]\s*)(?:"[^"]*"|'[^']*'|[^\s"',;]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex Named();
    [GeneratedRegex(@"\b(Bearer|Basic)\s+[\w.~+/=-]{8,}", RegexOptions.IgnoreCase)] private static partial Regex Header();
    [GeneratedRegex(@"(://[^\s/:@]*:)[^\s/@]+(?=@)")] private static partial Regex InAddress();
    [GeneratedRegex(@"\b(?:sk-|gh[pousr]_|github_pat_|glpat-|xox[abprs]-|AKIA|AIza)[\w-]{12,}|\beyJ[\w-]{8,}\.[\w-]+(?:\.[\w-]*)?|(?<![\w+/])(?=(?:[A-Za-z+/_]*\d){4})[\w+/]{40,}={0,2}")]
    private static partial Regex Known();

    /// <summary>Takes out what looks like a password or key.</summary>
    public static string Hide(string text) => Known().Replace(InAddress().Replace(Named().Replace(Header().Replace(text, "$1 …"), "$1…"), "$1…"), "…");

    /// <summary>One line without colors, control characters and secrets.</summary>
    public static string Clean(string line)
    {
        line = Colors().Replace(line, "");
        if (line.Any(c => char.IsControl(c))) line = string.Concat(line.Select(c => c == '\t' ? ' ' : c).Where(c => !char.IsControl(c)));
        return Hide(line.TrimEnd());
    }

    public static string Block(string text) => "```\n" + text.Replace("```", "'''") + "\n```";

    /// <summary>All of what a program prints, and each line as soon as it is complete. A line without an end is not kept in full for <paramref name="line"/>.</summary>
    public static async Task<string> ReadAsync(StreamReader from, Action<string>? line, CancellationToken token)
    {
        if (line == null) return await from.ReadToEndAsync(token);
        const int longest = 4000;
        StringBuilder all = new(), part = new();
        var buffer = new char[4096];
        while (await from.ReadAsync(buffer, token) is > 0 and var count)
        {
            all.Append(buffer, 0, count);
            for (var i = 0; i < count; i++)
                if (buffer[i] is '\n' or '\r') Flush();
                else if (part.Length < longest) part.Append(buffer[i]);
        }
        Flush();
        return all.ToString();

        void Flush()
        {
            if (part.Length == 0) return;
            line(part.ToString());
            part.Clear();
        }
    }
}
