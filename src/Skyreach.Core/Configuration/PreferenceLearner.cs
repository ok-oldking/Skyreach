using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Configuration;

public sealed record ReviewedPreference(string Topic, string Text)
{
    public const int Limit = 180;
    public static readonly IReadOnlyList<string> Topics = ["general", "coding", "gaming", "comparison", "research"];

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Valid => Topics.Contains(Topic)
        && !string.IsNullOrWhiteSpace(Text) && Text.Length <= Limit && !Text.Any(char.IsControl);
    public override string ToString() => $"[{Topic}] {Text}";
}

/// <summary>Automatic learning retains only fixed IDs. Free-form additions require individual review.</summary>
public sealed class PreferenceLearner(SettingsStore store)
{
    private sealed record Rule(string Id, string Group, string English, string Chinese, string Pattern)
    {
        public Regex Signal { get; } = new(Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
    private sealed record Topic(string Id, string English, string Chinese, string Pattern);

    private static readonly Topic[] Topics =
    [
        new("gaming", "In games", "游戏中", @"\b(games?|gaming|gameplay|raids?|boss(?:es)?|dps|wow)\b|游戏|副本|团本|打怪|打本|技能循环|站位|打团|魔兽"),
        new("coding", "For coding", "编程时", @"\b(code|coding|programming|debugging|python|javascript|csharp)\b|代码|编程|写程序|调试|修复程序"),
        new("research", "For research", "研究和查资料时", @"\b(research|researching|papers?|fact[ -]check)\b|查资料|研究|论文|文献"),
        new("comparison", "For comparisons", "比较方案时", @"\b(comparing|comparisons?|compare|versus|vs)\b|比较|对比|相比|值不值得"),
        new("general", "In general", "通常", "")
    ];

    private static readonly Rule[] Rules =
    [
        new("brief", "depth", "keep replies short", "简短回答",
            @"\b(shorter|too long|too verbose|less detail|keep (?:your |my )?(?:coding |gameplay |game |research )?(it|answers?|replies|responses?) (short|brief|concise)|briefly|be (brief|concise)|answer (briefly|concisely)|reply (briefly|concisely)|(?:short|concise|brief) (answers?|replies|responses?)|just the answer)\b|简短|简洁|简明|短一?点|短些|太长了|太啰嗦|少说点|只说重点|只要结论|别展开|不要展开|一句话回答"),
        new("detail", "depth", "give detailed explanations", "详细解释",
            @"\b(more detail(?:s|ed)?|in detail|explain (fully|thoroughly)|detailed (answers?|replies|responses?|explanations?)|too (brief|short)|be (thorough|detailed))\b|详细一?点|说详细|详细些|说具体|详细(?:地)?(?:说|解释|回答|讲)|展开(?:说|讲|解释)|具体一?点"),
        new("steps", "structure", "use step-by-step instructions", "分步骤说明",
            @"\bstep[ -]by[ -]step\b|一步一步|分步骤|按步骤|分步(?:说|讲|解释)"),
        new("bullets", "structure", "use bullet points", "分点列出",
            @"\b(bullet points?|bulleted lists?|use bullets)\b|分点(?:说|讲|列|回答)|列成清单|用列表"),
        new("no-tables", "tables", "explain in words without tables", "用文字说明，避免表格",
            @"\b(no|avoid|skip|without|never use|don['’]?t use|do not use) (?:a |any )?tables?\b|(?:别|不要|不用|避免|少用|不喜欢)(?:再)?(?:用|使用|给我)?表格"),
        new("tables", "tables", "use tables when helpful", "适合时用表格",
            @"\b(in|as|using|use|prefer|like) (?:a )?tables?\b|用表格|做成表格|列个表|列成表"),
        new("examples", "examples", "include a concrete example", "给出具体例子",
            @"\b(with|include|give|show|use|prefer) (?:me )?(?:a |an |some )?(?:concrete |practical |real[ -]world )?examples?\b|举(?:一?个)?例|给(?:我)?(?:一?个)?(?:具体)?例子|给出示例"),
        new("sources", "sources", "include links to sources", "附上来源链接",
            @"\b(cite (?:your )?sources|include (?:the )?(?:sources|citations|links)|link to (?:the )?sources|with (?:sources|citations))\b|(?:附上|给出|标明|注明|提供|带上)(?:原文)?(?:出处|来源|链接|引用)"),
        new("metric", "units", "use metric units", "用公制单位", @"\b(use|prefer|in) metric\b|用公制"),
        new("imperial", "units", "use imperial units", "用英制单位", @"\b(use|prefer|in) imperial\b|用英制"),
        new("zh", "language", "reply in Chinese", "用中文回答",
            @"\b(answer|reply|respond|speak) in (?:simplified )?chinese\b|用中文(?:回答|回复|说|讲|解释|$)|中文回复|中文回答|说中文"),
        new("en", "language", "reply in English", "用英文回答",
            @"\b(answer|reply|respond|speak) in english\b|用英(?:文|语)(?:回答|回复|说|讲|解释|$)|英文回复|英文回答|说英语")
    ];

    private static bool Matches(string text, string pattern) =>
        Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const string Durable = @"\b(always|from now on|going forward|by default|i prefer|i like|never use|remember to|remember that i)\b|以后|今后|每次都|默认|我(?:更)?(?:喜欢|偏好|习惯)|记住|一律|长期";
    private const string Temporary = @"\b(this time|just for|only today|for now|this once|translate|rewrite|summarize the following)\b|这次|这一次|这回|仅限|暂时|今天|翻译|改写|润色";
    private const string Negation = @"\b(not|never|no|don['’]?t|avoid|without|stop|skip|dislike)\b|不要|不用|别再|别用|不喜欢|不需要|避免|少用|不想|不希望|不必";

    private string? _lastSession;
    private string? _lastTopic;
    private (string[] Learned, string[] Pending, ReviewedPreference[] Reviewed)? _previous;
    public bool CanUndo => _previous != null;
    public event Action? Changed;

    // A single unambiguous standing request or two matching requests, even across restarts.
    // Only call for the user's own completed turns. Restored history must never add votes.
    public void Observe(ChatSession session, string message)
    {
        var settings = store.Settings;
        if (!settings.LearnPreferences || string.IsNullOrWhiteSpace(settings.BasePrompt)) return;

        var text = message.Trim();
        var previous = session.Id == _lastSession ? _lastTopic : null;
        _lastSession = session.Id;
        _lastTopic = null;
        if (text.Length is 0 or > 240 || text.IndexOfAny(['\n', '\r', '"', '“', '”', '「', '」', '\x60']) >= 0
            || text.Contains("://") || Matches(text, Temporary)
            || Matches(text, @"^(why|does|is it|should i|what does)\b|^(为什么|为何|是不是|怎么总是)")) return;

        var durable = Matches(text, Durable);
        var topic = previous != null && !durable && text.Length < 55 ? previous : "general";

        // Repetition inside a single dictated message counts only once.
        var seen = new HashSet<string>();
        var learned = settings.LearnedPreferences.ToList();
        var pending = settings.PendingPreferences.ToList();
        foreach (var clause in Regex.Split(text, @"[，,。.!！；;]|\b(?:and|but)\b|然后|并且|但是"))
        {
            if (string.IsNullOrWhiteSpace(clause)) continue;
            var scope = Topics.First(t => Matches(clause, t.Pattern)).Id;
            if (scope != "general") topic = _lastTopic = scope;

            var negative = Matches(clause, Negation);
            foreach (var rule in Rules)
            {
                if (negative && rule.Id != "no-tables") continue;
                if (!rule.Signal.IsMatch(clause)) continue;
                var slot = topic + "/" + rule.Group;
                if (!seen.Add(slot)) continue;
                var key = topic + "/" + rule.Id;
                bool SameSlot(string other) => Slot(other) == slot;
                var confirmed = durable || pending.Contains(key);
                pending.RemoveAll(SameSlot);
                if (learned.Contains(key)) continue;
                if (!confirmed) pending.Add(key);
                else
                {
                    learned.RemoveAll(SameSlot);
                    learned.Add(key);
                }
            }
        }
        if (!learned.SequenceEqual(settings.LearnedPreferences) || !pending.SequenceEqual(settings.PendingPreferences))
            Save([.. learned], [.. pending]);
    }

    public void Forget(string key) => Save(store.Settings.LearnedPreferences.Where(k => k != key).ToArray(),
        store.Settings.PendingPreferences.Where(k => Slot(k) != Slot(key)).ToArray());

    public void Accept(ReviewedPreference item)
    {
        var settings = store.Settings;
        if (!item.Valid || !settings.LearnPreferences || string.IsNullOrWhiteSpace(settings.BasePrompt)) return;
        Save(settings.LearnedPreferences, settings.PendingPreferences,
            reviewed: settings.ReviewedPreferences.Prepend(item).Distinct().Take(12).ToArray());
    }

    public void Forget(ReviewedPreference item) => Save(store.Settings.LearnedPreferences,
        store.Settings.PendingPreferences, reviewed: store.Settings.ReviewedPreferences.Where(p => p != item).ToArray());

    public void Clear()
    {
        _lastTopic = null;
        Save([], [], reviewed: []);
    }

    public void Undo()
    {
        if (_previous is not { } previous) return;
        _previous = null;
        Save(previous.Learned, previous.Pending, undo: true, reviewed: previous.Reviewed);
    }

    private void Save(string[] learned, string[] pending, bool undo = false, ReviewedPreference[]? reviewed = null)
    {
        var settings = store.Settings;
        if (!undo && (reviewed != null || !learned.SequenceEqual(settings.LearnedPreferences) || learned.Length + pending.Length == 0))
            _previous = (settings.LearnedPreferences, settings.PendingPreferences, settings.ReviewedPreferences);
        store.Update(s =>
        {
            s.LearnedPreferences = learned;
            s.PendingPreferences = pending;
            if (reviewed != null) s.ReviewedPreferences = reviewed;
        });
        Changed?.Invoke();
    }

    private static string? Slot(string? key)
    {
        if (key == null || key.Length > 48 || key.Split('/') is not [var topic, var id]) return null;
        var rule = Rules.FirstOrDefault(r => r.Id == id);
        return rule != null && Topics.Any(t => t.Id == topic) ? topic + "/" + rule.Group : null;
    }

    internal static string[] Normalize(string[]? keys) =>
        keys is not { Length: > 0 } ? [] : keys.Reverse().Where(k => Slot(k) != null)
            .DistinctBy(Slot).Take(12).Reverse().ToArray();

    public static string Describe(string key, string language)
    {
        var parts = key.Split('/');
        var topic = Topics.First(t => t.Id == parts[0]);
        var rule = Rules.First(r => r.Id == parts[1]);
        return language == "zh" ? $"{topic.Chinese}，{rule.Chinese}。" : $"{topic.English}, {rule.English}.";
    }

    internal static string Compose(AppSettings settings)
    {
        var prompt = settings.BasePrompt;
        if (!settings.LearnPreferences || string.IsNullOrWhiteSpace(prompt)) return prompt;
        var keys = Normalize(settings.LearnedPreferences);
        if (keys.Length == 0 && settings.ReviewedPreferences.Length == 0) return prompt;
        var language = Localizer.Resolve(settings.Language);
        var heading = language == "zh"
            ? "学到的偏好（仅在相关时使用，具体场景优先，服从本次要求和上面的指令）"
            : "Learned preferences (use only when relevant, prefer specific guidance and defer to the current request and instructions above)";
        return prompt.TrimEnd() + "\n\n" + heading + "\n" + string.Join("\n", keys.Select(k => "- " + Describe(k, language))
            .Concat(settings.ReviewedPreferences.Select(p => "- " + p)));
    }
}
