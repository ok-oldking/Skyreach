using System.Text;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Guide;

public enum GuideSection { Preferences, Projects, Names, Recent }

/// <summary>One lasting fact about the user, on one line.</summary>
public sealed record GuideNote(GuideSection Section, string Text)
{
    public const int Limit = 300;

    /// <summary>The same words count as the same note, whatever the spacing, case and closing punctuation.</summary>
    internal static string Key(string text) => Regex.Replace(text, @"\s+", " ").Trim(' ', '.', '。', '-').ToLowerInvariant();
}

/// <summary>
/// The user's AGENTS.md. Skyreach keeps its notes between two markers. Everything outside them belongs to the user and is never changed.
/// </summary>
public sealed partial class GuideDocument
{
    private const string Start = "<!-- skyreach:learned -->", End = "<!-- /skyreach:learned -->";
    private static readonly (GuideSection Section, string Id, string English, string Chinese)[] Sections =
    [
        (GuideSection.Preferences, "preferences", "Preferences", "偏好"),
        (GuideSection.Projects, "projects", "Projects and workflows", "项目与工作方式"),
        (GuideSection.Names, "names", "Names and terms", "名称与术语"),
        (GuideSection.Recent, "recent", "Recent work", "近期工作")
    ];
    private static readonly string[] Titles = ["# Skyreach user guide", "# Skyreach 用户指南"];

    public static IReadOnlyList<string> SectionIds { get; } = Sections.Select(s => s.Id).ToList();
    public static GuideSection? Section(string id) => Sections.Where(s => s.Id == id).Select(s => (GuideSection?)s.Section).FirstOrDefault();
    public static string Id(GuideSection section) => Sections.First(s => s.Section == section).Id;

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)] private static partial Regex Comment();

    public string Before { get; private init; } = "";
    public string After { get; private init; } = "";
    public IReadOnlyList<GuideNote> Notes { get; private init; } = [];

    public GuideDocument With(IEnumerable<GuideNote> notes) => new() { Before = Before, After = After, Notes = notes.ToList() };

    /// <summary>The user's own part of this text, with the notes of another.</summary>
    public GuideDocument WithOwnOf(GuideDocument other) => new() { Before = other.Before, After = other.After, Notes = Notes };

    internal GuideDocument WithOwn(string before, string after) => new() { Before = before, After = after, Notes = Notes };

    public bool SameOwn(GuideDocument other) => Before.Trim() == other.Before.Trim() && After.Trim() == other.After.Trim();

    /// <summary>What the user wrote, without comments. "" when there are only headings.</summary>
    public string Own
    {
        get
        {
            var text = Comment().Replace(Before.TrimEnd() + "\n\n" + After.TrimStart(), "");
            var lines = text.Split('\n').Where(l => !Titles.Contains(l.Trim())).ToList();
            return lines.All(l => string.IsNullOrWhiteSpace(l) || l.TrimStart().StartsWith('#')) ? ""
                : Regex.Replace(string.Join('\n', lines), @"\n{3,}", "\n\n").Trim();
        }
    }

    public static GuideDocument Parse(string text)
    {
        text = text.TrimStart('\uFEFF').ReplaceLineEndings("\n");
        var start = text.IndexOf(Start, StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf(End, start, StringComparison.Ordinal);
        // With one of the markers gone, nobody can tell whose text it is. Then all of it is the user's.
        if (end < 0) return new() { Before = text.Replace(Start, "").Replace(End, "") };
        var notes = new List<GuideNote>();
        var section = GuideSection.Preferences;
        foreach (var line in Comment().Replace(text[(start + Start.Length)..end], "").Split('\n').Select(l => l.Trim()))
        {
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                var name = line.TrimStart('#').Trim();
                section = Sections.Where(s => name.Equals(s.English, StringComparison.OrdinalIgnoreCase) || name == s.Chinese)
                    .Select(s => s.Section).FirstOrDefault(section);
                continue;
            }
            // A line that the user wrote there without a bullet is a note too.
            var note = Regex.Replace(line, @"^[-*]\s+", "").Trim();
            if (note.Length > 0) notes.Add(new(section, note));
        }
        return new() { Before = text[..start], After = text[(end + End.Length)..], Notes = notes };
    }

    /// <summary>The notes under their headings, or "".</summary>
    public string Learned(string language)
    {
        var text = new StringBuilder();
        foreach (var section in Sections)
        {
            var notes = Notes.Where(n => n.Section == section.Section).ToList();
            if (notes.Count == 0) continue;
            text.Append("\n### ").Append(language == "zh" ? section.Chinese : section.English).Append("\n\n");
            foreach (var note in notes) text.Append("- ").Append(note.Text).Append('\n');
        }
        return text.ToString().Trim();
    }

    public string Render(string language)
    {
        var zh = language == "zh";
        var learned = Learned(language);
        return Before.TrimEnd() + (Before.Trim().Length > 0 ? "\n\n" : "") + Start + "\n"
            + (zh ? "## Skyreach 学到的内容\n\n<!-- 由 Skyreach 维护。你可以直接修改或删除，它不会改动你写的条目。 -->\n"
                  : "## Learned by Skyreach\n\n<!-- Skyreach maintains this part. You can edit or delete anything here. It leaves lines that you wrote alone. -->\n")
            + (learned.Length > 0 ? "\n" + learned + "\n" : "") + End + "\n" + (After.Trim().Length > 0 ? "\n" + After.Trim() + "\n" : "");
    }

    public static GuideDocument New(string language, string own = "")
    {
        var zh = language == "zh";
        return new()
        {
            Before = (zh ? Titles[1] : Titles[0]) + "\n\n"
                + (zh ? "<!-- Codex、Claude Code、Antigravity 和 DeepSeek Harness 在 Skyreach 主对话中共用这个文件。 -->\n\n## 我的说明\n\n<!-- 在下面写任何长期有效的要求。Skyreach 不会改动这一部分。 -->\n"
                      : "<!-- Codex, Claude Code, Antigravity and DeepSeek Harness share this file in Skyreach's main chat. -->\n\n## My instructions\n\n<!-- Write anything below that should always apply. Skyreach never changes this part. -->\n")
                + (own.Trim().Length > 0 ? "\n" + own.Trim().ReplaceLineEndings("\n") + "\n" : "")
        };
    }
}
