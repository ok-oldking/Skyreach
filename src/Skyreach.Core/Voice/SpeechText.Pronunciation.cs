using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Voice;

public static partial class SpeechText
{
    // Match whole protected spans first. In particular, never match a version inside
    // an address, a percent escape, or the tail of a longer dotted number.
    [GeneratedRegex("""
        (?<fence> `{3} [\s\S]*? (?:`{3}|\z) )
      | (?<code> `+ [^`\r\n]+ `+ )
      | (?<url> <? (?i:https?://|ftp://|www\.) [^\s<>，。！？、；]+ >? )
      | (?<skip> %[A-Za-z_][A-Za-z0-9_]*% | (?<![0-9.]) [0-9]+ (?:\.[0-9]+){3,}
               | = [ ]* ["'] [#vV0-9.％%]+ ["']
               | (?i:color|colour|颜色) [ ]* [：:]? [ ]* \#[0-9a-fA-F]{3,8}\b )
      | (?<end> [。！？\r\n] | [.!?](?=\s|$) )
      | (?<plan> Codex[ ]+\(pro\) )
      | (?<separator> [ ]+·[ ]+ )
      | (?<![A-Za-z0-9_./\\-])
        (?:
            (?<project> OK-[A-Za-z]+ | GPT-[0-9]+ | [A-Za-z]+-[A-Za-z]+(?=[ ]+(?:\#[0-9]|[vV]?[0-9]+\.[0-9]+\.[0-9]+)) )
            (?![A-Za-z0-9_/-]|\.[A-Za-z0-9])
          | (?<![\#&]) \# (?<issue>[0-9]+) (?![A-Za-z0-9_/-]|\.[0-9]|年)
          | (?<version> [vV][0-9]+(?:\.[0-9]+){1,3} | [0-9]{1,3}\.[0-9]+\.[0-9]+ )
            (?![A-Za-z0-9_/%％]|\.[A-Za-z0-9])
          | (?<percent>[0-9]{1,9}(?:\.[0-9]+)?) [\t ]* [%％]
            (?![A-Za-z_%] | [\t ]* (?: [0-9(] | [A-Za-z]\b | [A-Za-z_]\w*% ))
          | (?<date>[0-9]{4}-[0-9]{2}-[0-9]{2}) (?![A-Za-z0-9_/-])
          | (?=[0-2]) (?<=(?:^|[。！？\n]|时间|时刻|于|(?i:\b(?:at|time|clock))) [：: ]*)
            (?<clock>(?:[01][0-9]|2[0-3]):[0-5][0-9]) (?![A-Za-z0-9_:])
          | (?<count>[0-9]+/[0-9]+) (?=[ ]*(?:通过|passed\b))
          | (?<measure>[0-9]+(?:\.[0-9]+)?) [ ]* (?<unit>FPS|ms) (?![A-Za-z0-9_])
          | (?<arrow>[0-9]+(?:[ ]*→[ ]*[0-9]+)+) (?![0-9]|\.[0-9])
        )
      | (?<foreign>[぀-ヿ가-힯])
      | (?<chinese>[一-鿿㐀-䶿，、；：]+)
      | (?<english>[A-Z]?[a-z]{2,}[A-Za-z]*)
      """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex SpeechTokens();

    internal static bool HasSpokenLabel(string label) => SpeechTokens().Matches(label).Any(m =>
        m.Groups["issue"].Success || m.Groups["version"].Success || m.Groups["project"].Success);

    // The Codex voice can read prose directly. Share the spoken forms without
    // applying the local models' more aggressive punctuation and aside removal.
    internal static string Pronounce(string text, string? language = null)
    {
        // Some readers receive Markdown directly, before the chat renderer.
        if (text.Contains("](", StringComparison.Ordinal) || text.Contains("~~~", StringComparison.Ordinal))
            text = CodexReply.ForSpeech(text) ?? text;
        var fallback = (language ?? Localizer.Instance.Language).StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var output = new StringBuilder(text.Length);
        var tokens = new List<Match>();
        var start = 0;
        bool chinese = false, english = false, foreign = false;
        foreach (Match match in SpeechTokens().Matches(text))
        {
            var groups = match.Groups;
            if (groups["end"].Success)
            {
                chinese |= match.Value[0] is '。' or '！' or '？';
                FinishSentence();
            }
            else if (groups["foreign"].Success) foreign = true;
            else if (groups["chinese"].Success) chinese = true;
            else if (groups["english"].Success) english = true;
            else if (!groups["skip"].Success) tokens.Add(match);
        }
        FinishSentence();
        return output.Append(text, start, text.Length - start).ToString();

        void FinishSentence()
        {
            // A Latin project identifier by itself says nothing about the language.
            var zh = chinese || (!english && fallback);
            Match? previous = null;
            foreach (var token in tokens)
            {
                var between = text.AsSpan(start, token.Index - start);
                // Local models remove spaces before Han characters. Keep adjacent
                // groups of spoken digits distinct even after that cleanup.
                if (zh && !foreign && previous != null && between.IsWhiteSpace()
                    && (previous.Groups["version"].Success || previous.Groups["percent"].Success)
                    && (token.Groups["issue"].Success || token.Groups["version"].Success))
                    output.Append('，');
                else output.Append(between);
                output.Append(SpokenForm(token, zh, foreign, text));
                start = token.Index + token.Length;
                previous = token;
            }
            tokens.Clear();
            chinese = english = foreign = false;
        }
    }

    private static string SpokenForm(Match token, bool zh, bool foreign, string text)
    {
        var groups = token.Groups;
        var value = token.Value;
        if (groups["url"].Success || groups["fence"].Success) return "";
        if (groups["code"].Success) return value.Contains("://") ? "" : value.Trim('`');
        if (foreign) return value;
        if (groups["plan"].Success) return "Codex pro";
        if (groups["separator"].Success) return zh ? "，" : ", ";
        if (groups["project"].Success) return value.Replace('-', ' ');
        if (groups["issue"].Success)
        {
            var digits = groups["issue"].Value;
            if (!zh) return "number " + digits;
            var suffix = text.AsSpan(token.Index + token.Length).TrimStart().StartsWith("号") ? "" : "号";
            return ChineseDigits(digits) + suffix;
        }
        if (groups["version"].Success)
        {
            var parts = value.TrimStart('v', 'V').Split('.');
            return zh ? string.Join("点", parts.Select(ChineseDigits)) : string.Join(" point ", parts.Select(EnglishComponent));
        }
        if (groups["percent"].Success)
        {
            var parts = groups["percent"].Value.Split('.');
            if (zh) return "百分之" + ChineseNumber(int.Parse(parts[0])) + (parts.Length > 1 ? "点" + ChineseDigits(parts[1]) : "");
            return EnglishComponent(parts[0]) + (parts.Length > 1 ? " point " + EnglishDigits(parts[1]) : "") + " percent";
        }
        if (groups["date"].Success && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return zh ? $"{ChineseDigits(value[..4])}年{date.Month}月{date.Day}日" : date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        if (groups["clock"].Success)
        {
            var hours = int.Parse(value[..2]);
            var minutes = int.Parse(value[3..]);
            if (zh) return $"{hours}点" + (minutes == 0 ? "整" : (minutes < 10 ? "零" : "") + minutes + "分");
            return EnglishNumber(hours) + (minutes == 0 ? " hundred" : (minutes < 10 ? " oh " : " ") + EnglishNumber(minutes));
        }
        if (groups["count"].Success)
        {
            var parts = value.Split('/');
            return zh ? $"{parts[1]}项中{parts[0]}项" : $"{parts[0]} out of {parts[1]}";
        }
        if (groups["unit"].Success)
        {
            var fps = groups["unit"].Value == "FPS";
            var measure = groups["measure"].Value;
            if (zh) return measure + (fps ? "帧每秒" : "毫秒");
            var unit = fps ? " frame" : " millisecond";
            return measure + unit + (measure == "1" ? "" : "s") + (fps ? " per second" : "");
        }
        if (groups["arrow"].Success) return Regex.Replace(value, " *→ *", zh ? "到" : " to ");
        return value;
    }

    private static string ChineseDigits(string digits) => string.Concat(digits.Select(c => "零一二三四五六七八九"[c - '0']));

    private static string ChineseNumber(int number, bool leading = true)
    {
        if (number < 10) return ChineseDigits(number.ToString());
        var (scale, unit) = number switch
        {
            >= 100_000_000 => (100_000_000, "亿"), >= 10_000 => (10_000, "万"),
            >= 1000 => (1000, "千"), >= 100 => (100, "百"), _ => (10, "十")
        };
        var rest = number % scale;
        var prefix = leading && number < 20 ? "" : ChineseNumber(number / scale);
        return prefix + unit + (rest == 0 ? "" : (rest < scale / 10 ? "零" : "") + ChineseNumber(rest, false));
    }

    private static string EnglishDigits(string digits) => string.Join(" ", digits.Select(c => EnglishNumber(c - '0')));

    private static string EnglishComponent(string digits) =>
        digits.StartsWith('0') || digits.Length > 9 ? EnglishDigits(digits) : EnglishNumber(int.Parse(digits));

    private static readonly string[] SmallNumbers = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
        "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
    private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    private static string EnglishNumber(int number)
    {
        if (number < 20) return SmallNumbers[number];
        if (number < 100) return Tens[number / 10] + (number % 10 == 0 ? "" : "-" + SmallNumbers[number % 10]);
        var (scale, unit) = number switch
        {
            >= 1_000_000 => (1_000_000, " million"), >= 1000 => (1000, " thousand"), _ => (100, " hundred")
        };
        return EnglishNumber(number / scale) + unit + (number % scale == 0 ? "" : " " + EnglishNumber(number % scale));
    }
}
