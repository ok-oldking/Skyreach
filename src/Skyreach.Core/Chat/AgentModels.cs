using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>What the user chose for the tasks in one app. "" leaves it to the app. A model is a tier, which follows new versions, or the ID of one that stays.</summary>
public sealed record ModelChoice(string Model = "", string Effort = "")
{
    public bool IsDefault => Model.Length == 0 && Effort.Length == 0;
}

/// <summary>A model that an agent offers now.</summary>
/// <param name="Efforts">The thinking levels it takes, from low to high. Empty when it has none to choose.</param>
/// <param name="DefaultEffort">The level it uses when none is named, if the catalog tells.</param>
/// <param name="Variants">Each level is a model of its own with this ID, so one has to be chosen, unless there is a default.</param>
public sealed record AgentModel(string Id, string Name, IReadOnlyList<string> Efforts, IReadOnlyDictionary<string, string>? Variants = null,
    string DefaultEffort = "")
{
    public bool NeedsEffort => Variants != null && DefaultEffort.Length == 0;
}

/// <summary>The models of one agent, as its own catalog lists them.</summary>
/// <param name="Tiers">The newest model of each tier. One that the catalog does not have is missing here.</param>
/// <param name="AnyEfforts">The levels that can be chosen without a model.</param>
public sealed partial record AgentModels(IReadOnlyList<AgentModel> Models, IReadOnlyDictionary<string, AgentModel> Tiers, IReadOnlyList<string> AnyEfforts)
{
    public bool DefaultAvailable { get; init; } = true;
    public const string Flagship = "flagship", Balanced = "balanced", Economy = "economy";
    public static readonly IReadOnlyList<string> TierNames = [Flagship, Balanced, Economy];
    private const string TierPrefix = "tier:";
    public static string OfTier(string tier) => TierPrefix + tier;
    /// <summary>The tier that a saved choice stands for, or null for the ID of a model.</summary>
    public static string? Tier(string model) => model.StartsWith(TierPrefix, StringComparison.Ordinal) ? model[TierPrefix.Length..] : null;

    public AgentModel? Find(string model) => Tier(model) is { } tier ? Tiers.GetValueOrDefault(tier) : Models.FirstOrDefault(m => m.Id == model);
    /// <summary>The levels that fit a saved model, or null when the catalog does not have it.</summary>
    public IReadOnlyList<string>? Efforts(string model) => model.Length == 0 ? AnyEfforts : Find(model)?.Efforts;

    public static string SideEffort(AgentModel model, string preferred) =>
        model.Efforts.Contains(preferred) ? preferred :
        model.Efforts.Contains("medium") ? "medium" :
        model.Efforts.Contains(model.DefaultEffort) ? model.DefaultEffort : model.Efforts.FirstOrDefault() ?? "";

    private static readonly string[] Order = ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];
    private static List<string> Common(IEnumerable<IReadOnlyList<string>> all) =>
        all.Where(e => e.Count > 0).Aggregate((List<string>?)null, (kept, next) => kept == null ? [.. next] : kept.Where(next.Contains).ToList()) ?? [];

    /// <summary>The rows of the picker for the main chat: the agent's own choice, the tiers and each model.</summary>
    internal List<ModelOption> Options(ModelChoice choice)
    {
        static ModelOption Option(string id, AgentModel? model) => new(id, model?.Name ?? "",
            ThinkingLevels: model is { Efforts.Count: > 0 } ? [new("", ""), .. model.Efforts.Select(e => new ThinkingOption(e, ""))] : null, Available: model != null);
        var options = new List<ModelOption> { new("", "") };
        options.AddRange(TierNames.Select(t => Option(OfTier(t), Tiers.GetValueOrDefault(t))));
        options.AddRange(Models.Select(m => Option(m.Id, m)));
        if (options.All(o => o.Id != choice.Model)) options.Add(new(choice.Model, choice.Model, Available: false));
        return options;
    }

    /// <summary>What a task gets. Throws when the choice does not work now. Nothing else is ever used in its place.</summary>
    internal ModelRun Resolve(ModelChoice choice, string app)
    {
        const string settings = " Nothing was sent, and Skyreach used no other model instead. The user can change this in Skyreach's settings under Chat.";
        AgentModel? model = null;
        if (choice.Model.Length > 0)
            model = Find(choice.Model) ?? throw new AgentError(Tier(choice.Model) is { } tier
                ? $"{app} lists no model that Skyreach knows as its {tier} tier." + settings
                : $"{app} does not list the chosen model {choice.Model}." + settings);
        var efforts = model?.Efforts ?? AnyEfforts;
        if (choice.Effort.Length > 0 && !efforts.Contains(choice.Effort))
            throw new AgentError((model == null ? $"{app} takes the thinking level {choice.Effort} only together with a model that has it."
                : $"{model.Name} in {app} does not have the thinking level {choice.Effort}.") + settings);
        if (model?.Variants is not { } variants)
            return new(model?.Id ?? "", model?.Id ?? "", model?.Name ?? "", choice.Effort, efforts);
        var level = choice.Effort.Length > 0 || Tier(choice.Model) == null ? choice.Effort : model.DefaultEffort;
        if (level.Length == 0) throw new AgentError($"{model.Name} in {app} needs a thinking level." + settings);
        return new(variants[level], variants[level], $"{model.Name} ({level})", "", []);
    }

    // Codex

    /// <summary>
    /// Codex names no tiers, so these product lines are Skyreach's own knowledge. New versions of a line are found by themselves. A line with a new
    /// name has to be added here.
    /// </summary>
    private static readonly (string Tier, string Line)[] CodexLines = [(Flagship, "astra"), (Balanced, "sol"), (Economy, "luna")];
    [GeneratedRegex(@"^gpt-(\d+(?:\.\d+)*)-([a-z]+)$")] private static partial Regex CodexId();

    /// <summary>Read the whole list from a Codex app server.</summary>
    internal static async Task<AgentModels> ReadCodexAsync(Func<string, object, Task<JsonElement>> call)
    {
        var listed = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var page = await call("model/list", new { cursor });
            listed.AddRange(page.Items("data"));
            cursor = page.Str("nextCursor");
        } while (cursor.Length > 0);
        return listed.Count > 0 ? Codex(listed) : throw new AgentError("Codex did not tell which models it offers. Update it or sign in again.");
    }

    internal static AgentModels Codex(IEnumerable<JsonElement> listed)
    {
        var models = listed.Where(m => !m.Bool("hidden")).Select(m => (Id: m.Str("model", m.Str("id")), Name: m.Str("displayName"), Item: m)).Where(m => m.Id.Length > 0)
            .Select(m => new AgentModel(m.Id, m.Name.Length > 0 ? m.Name : m.Id,
                m.Item.Items("supportedReasoningEfforts").Select(e => e.Str("reasoningEffort")).Where(e => e.Length > 0).ToList(),
                DefaultEffort: m.Item.Str("defaultReasoningEffort"))).DistinctBy(m => m.Id).ToList();
        var tiers = new Dictionary<string, AgentModel>();
        foreach (var (tier, line) in CodexLines)
            if (models.Select(m => (Model: m, Match: CodexId().Match(m.Id))).Where(m => m.Match.Success && m.Match.Groups[2].Value == line)
                .OrderByDescending(m => Version(m.Match.Groups[1].Value)).FirstOrDefault().Model is { } newest) tiers[tier] = newest;
        return new(models, tiers, Common(models.Select(m => m.Efforts)));
    }

    private static Version Version(string text) => System.Version.TryParse(text.Contains('.') ? text : text + ".0", out var version) ? version : new();

    // Claude Code

    /// <summary>Claude Code keeps these names on the newest version of each line that the account can use.</summary>
    private static readonly (string Tier, string Line)[] ClaudeLines = [(Flagship, "fable"), (Balanced, "opus"), (Economy, "sonnet")];

    internal static AgentModels Claude(IEnumerable<JsonElement> listed)
    {
        var tiers = new Dictionary<string, AgentModel>();
        var models = new List<AgentModel>();
        foreach (var item in listed)
        {
            // The first row stands for no choice at all.
            if (item.Str("value") is not { Length: > 0 } value || value == "default") continue;
            // Without the resolved name, the row is only a name whose model changes, so it cannot be one that stays.
            var id = item.Str("resolvedModel");
            if (id.Length == 0 && !value.StartsWith("claude-", StringComparison.Ordinal)) continue;
            var model = new AgentModel(id.Length > 0 ? id : value, item.Str("displayName", id), item.Items("supportedEffortLevels").Select(e => e.GetString() ?? "").Where(e => e.Length > 0).ToList());
            foreach (var (tier, line) in ClaudeLines)
                if (value == line) tiers[tier] = model;
            if (models.All(m => m.Id != model.Id)) models.Add(model);
        }
        return new(models, tiers, Common(models.Select(m => m.Efforts)));
    }

    // Antigravity

    // Skyreach tiers. The first variant listed for each family is its usual level.
    private static readonly (string Tier, string Line)[] AntigravityLines = [(Flagship, "carbon"), (Balanced, "neon"), (Economy, "helium")];
    [GeneratedRegex(@"^gemini-(?:(\d+(?:\.\d+)*)-)?([a-z]+)$")] private static partial Regex GeminiId();
    [GeneratedRegex(@"^(.+) \((Low|Medium|High|XHigh|Max)\)$")] private static partial Regex LevelInName();

    /// <param name="output">What "agy models" prints: an ID and a name in each line. A level is part of both.</param>
    internal static AgentModels Antigravity(string output)
    {
        var listed = output.Split('\n').Select(l => l.Trim().Split('\t')).Where(p => p.Length == 2 && p.All(t => t.Length > 0)).Select(p => (Id: p[0], Name: p[1]));
        var usual = new Dictionary<string, string>();
        var models = new List<AgentModel>();
        foreach (var group in listed.Select(m =>
            {
                var match = LevelInName().Match(m.Name);
                var level = match.Success ? match.Groups[2].Value.ToLowerInvariant() : "";
                return level.Length > 0 && m.Id.EndsWith("-" + level, StringComparison.Ordinal)
                    ? (Id: m.Id[..^(level.Length + 1)], Name: match.Groups[1].Value, Level: level, Full: m.Id) : (m.Id, m.Name, Level: "", Full: m.Id);
            }).GroupBy(m => (m.Id, m.Name)))
        {
            var levels = group.Where(m => m.Level.Length > 0).DistinctBy(m => m.Level).ToDictionary(m => m.Level, m => m.Full);
            models.Add(new(group.Key.Id, group.Key.Name, levels.Keys.OrderBy(l => Array.IndexOf(Order, l)).ToList(), Variants: levels.Count > 0 ? levels : null));
            usual[group.Key.Id] = group.First().Level;
        }
        var tiers = new Dictionary<string, AgentModel>();
        foreach (var (tier, line) in AntigravityLines)
            if (models.Select(m => (Model: m, Match: GeminiId().Match(m.Id))).Where(m => m.Match.Success && m.Match.Groups[2].Value == line)
                .OrderByDescending(m => Version(m.Match.Groups[1].Value)).FirstOrDefault().Model is { } newest) tiers[tier] = newest with { DefaultEffort = usual[newest.Id] };
        return new(models, tiers, []);
    }
}

/// <summary>What a task has to run on.</summary>
/// <param name="Model">What the agent is asked for, or "" to leave the model alone.</param>
/// <param name="Id">What the agent then says that it uses.</param>
/// <param name="Efforts">The levels that the model takes.</param>
internal sealed record ModelRun(string Model, string Id, string Name, string Effort, IReadOnlyList<string> Efforts)
{
    [System.Text.Json.Serialization.JsonIgnore] public string Label => Name.Length == 0 ? $"thinking level {Effort}" : Effort.Length == 0 ? Name : $"{Name} · {Effort}";
}

/// <summary>What a task really runs on, as the agent says. "" is unknown.</summary>
/// <param name="Kept">Why the choice could not be applied, or "".</param>
internal sealed record ModelUse(string Model, string Effort = "", string Kept = "");
