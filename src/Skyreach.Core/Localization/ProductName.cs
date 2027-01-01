using System.Text.RegularExpressions;

namespace Skyreach.Core.Localization;

/// <summary>Presentation only. Never rewrite user input, storage, provider identifiers or a format argument.</summary>
public static partial class ProductName
{
    public const string Default = "Skyreach";
    private sealed record Identity(string Name, string[] Former);
    private static volatile Identity _identity = new(Default, []);
    public static string Current => _identity.Name;

    public static void Set(string name, IEnumerable<string> previous)
    {
        var former = previous.Where(p => p != Default && p != name && p.Length > 0).OrderByDescending(p => p.Length).ToArray();
        if (name == Current && former.SequenceEqual(_identity.Former)) return;
        _identity = new(name, former);
        Localizer.Instance.Refresh();
    }

    [GeneratedRegex(@"(?<![a-zA-Z0-9_./\\@-])Skyreach(?![a-zA-Z0-9_/\\-]|\.[a-zA-Z0-9]| Client\b)")]
    private static partial Regex Brand();

    public static string Label(string text, bool format = false)
    {
        var name = Current;
        if (name == Default || !text.Contains(Default, StringComparison.Ordinal)) return text;
        if (format) name = name.Replace("{", "{{").Replace("}", "}}");
        return Brand().Replace(text, _ => name);
    }

    [GeneratedRegex("""(?m)^[ \t]*(?:>|[$/]|PS |(?:git|dotnet|cd|cmd|pwsh|powershell|npm|python|run|command|approve|执行命令|命令|批准|you said|user said|你说|用户说|原话)[：: ]).*$|```[\s\S]*?(?:```|\z)|`[^`\n]*(?:`|$)|https?://[^\s]+|(?:project |repository |repo |项目|仓库)Skyreach|Skyreach(?: project| repository| repo| 项目| 仓库)|(?:[A-Za-z]:[\\/]|[.\\/])[^\s]*Skyreach\S*|“[^”]*”|「[^」]*」|『[^』]*』|"[^"\n]*"|(?<!\w)'[^'\n]*'""", RegexOptions.IgnoreCase)]
    private static partial Regex Protected();

    [GeneratedRegex(@"(?:\bI am |\bI'm |\bI’m |\bMy name is |\bThis is |我是|我叫|我的名字是|这里是)$", RegexOptions.IgnoreCase)]
    private static partial Regex Self();

    public static string Assistant(string text)
    {
        var identity = _identity;
        if (identity.Former.Length == 0 && (identity.Name == Default || !text.Contains(Default, StringComparison.Ordinal))) return text;
        if (!text.Contains(Default, StringComparison.Ordinal) && !identity.Former.Any(p => text.Contains(p, StringComparison.Ordinal))) return text;
        string Prose(string value)
        {
            var output = new System.Text.StringBuilder();
            var start = 0;
            for (var i = 0; i < value.Length; i++)
            {
                var span = value.AsSpan(i);
                if (identity.Name.Contains(Default, StringComparison.Ordinal) && span.StartsWith(identity.Name, StringComparison.Ordinal))
                {
                    i += identity.Name.Length - 1;
                    continue;
                }
                var length = 0;
                if (span.StartsWith(Default, StringComparison.Ordinal) && Brand().Match(value, i) is { Success: true } match && match.Index == i)
                    length = Default.Length;
                else if (identity.Former.Length > 0)
                    foreach (var old in identity.Former)
                        if (span.StartsWith(old, StringComparison.Ordinal) && Self().IsMatch(value.AsSpan(Math.Max(0, i - 20), Math.Min(i, 20))) &&
                            (span.Length == old.Length || !char.IsAsciiLetterOrDigit(span[old.Length]))) { length = old.Length; break; }
                if (length == 0) continue;
                output.Append(value, start, i - start).Append(identity.Name);
                start = i + length;
                i = start - 1;
            }
            return output.Append(value.AsSpan(start)).ToString();
        }
        var result = new System.Text.StringBuilder();
        var at = 0;
        foreach (Match m in Protected().Matches(text))
        {
            result.Append(Prose(text[at..m.Index])).Append(m.Value);
            at = m.Index + m.Length;
        }
        return result.Append(Prose(text[at..])).ToString();
    }
}
