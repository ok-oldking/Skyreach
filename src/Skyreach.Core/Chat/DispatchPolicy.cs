using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>How a task leaves Skyreach, from the most careful way to the fastest one.</summary>
public enum DispatchTier
{
    /// <summary>Only the user sends it. There is no countdown.</summary>
    Manual,
    /// <summary>A long countdown, because more details would clearly help.</summary>
    Extended,
    /// <summary>The usual countdown.</summary>
    Standard,
    Immediate
}

public enum DispatchReason { Proposal, NotAssessed, Risky, Unclear, EssentialsMissing, Held, DetailsHelp, Clear, NamedTarget, Lookup }

/// <summary>What the agent of Skyreach's chat found out about a request. These are facts. What follows from them is decided in <see cref="DispatchPolicy"/>.</summary>
/// <param name="TargetWords">The user's own words that name the agent, account or chat, or "".</param>
internal sealed record DispatchAssessment(bool Risky, bool Unclear, string Requirements, bool VeryClear, string TargetWords)
{
    internal const string Complete = "complete", DetailsHelp = "details_help", EssentialsMissing = "essentials_missing";

    internal static readonly object Schema = new
    {
        type = "object",
        description = "Facts about this request as it is written now. The amount of work is none of them. Skyreach decides when it starts.",
        properties = new
        {
            risk = new { type = "string", @enum = new[] { "safe", "risky" }, description = "risky: starting it could do harm that is hard to undo, such as deleting data, publishing, spending money or contacting others." },
            intent = new { type = "string", @enum = new[] { "clear", "unclear" }, description = "unclear: it could mean different things, or the target is a guess." },
            requirements = new { type = "string", @enum = new[] { Complete, DetailsHelp, EssentialsMissing }, description = "essentials_missing: the agent cannot do it safely without an answer. details_help: it can, but more from the user would clearly improve the result." },
            very_clear = new { type = "boolean", description = "One unmistakable request with nothing to interpret." },
            target_words = new { type = "string", maxLength = 200, description = "Exact words of the user's current message that name this agent, account or chat. Omit if you, a default or an earlier suggestion chose it." }
        },
        required = new[] { "risk", "intent", "requirements" }
    };

    /// <summary>The same for a changed draft. Every message pays for the tools, so this does not explain it all again.</summary>
    internal static readonly object ChangedSchema = new
    {
        type = "object",
        description = "As in send_task. Give it with every new message text of a draft.",
        properties = new
        {
            risk = new { type = "string", @enum = new[] { "safe", "risky" } },
            intent = new { type = "string", @enum = new[] { "clear", "unclear" } },
            requirements = new { type = "string", @enum = new[] { Complete, DetailsHelp, EssentialsMissing } }
        },
        required = new[] { "risk", "intent", "requirements" }
    };

    /// <summary>Null when something is missing or unknown, which counts as not assessed.</summary>
    internal static DispatchAssessment? Parse(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.Str("risk") is "safe" or "risky" && value.Str("intent") is "clear" or "unclear"
        && value.Str("requirements") is Complete or DetailsHelp or EssentialsMissing
            ? new(value.Str("risk") == "risky", value.Str("intent") == "unclear", value.Str("requirements"), value.Prop("very_clear").ValueKind == JsonValueKind.True, value.Str("target_words").Trim())
            : null;
}

/// <param name="TargetNamed">Checked against the words of the user, see <see cref="DispatchPolicy.NamesAgent"/> and <see cref="DispatchPolicy.NamesChat"/>.</param>
/// <param name="Lookup">Only reads, in a side chat of Skyreach's own agent. Nothing was routed.</param>
/// <param name="Held">The user wants to send it themselves, or it is from before a restart.</param>
/// <param name="Proposal">Skyreach made it from a report, and no request of the user asked for it.</param>
/// <param name="Revised">It is a draft that changed.</param>
internal readonly record struct DispatchFacts(DispatchAssessment? Assessment, bool TargetNamed = false, bool Lookup = false, bool Held = false, bool Proposal = false, bool Revised = false);

internal readonly record struct DispatchDecision(DispatchTier Tier, DispatchReason Reason)
{
    /// <summary>For the agent, so that it can tell the user the truth.</summary>
    public string Why => Reason switch
    {
        DispatchReason.Proposal => "no request of the user asked for it",
        DispatchReason.NotAssessed => "its assessment is missing or incomplete (give it with steer_task)",
        DispatchReason.Risky => "it is risky",
        DispatchReason.Unclear => "it is not clear what the user wants",
        DispatchReason.EssentialsMissing => "something essential is missing",
        DispatchReason.Held => "it is held for the user",
        DispatchReason.DetailsHelp => "more details would help",
        DispatchReason.NamedTarget => "it is very clear and the user named its target",
        DispatchReason.Lookup => "it only looks something up",
        _ => "it is clear and safe"
    };
}

/// <summary>
/// The one place that decides in Smart mode whether a task waits for the user, counts down or starts at once. It only takes facts, so that neither
/// the agent's wish nor the size of the work has a say.
/// </summary>
internal static class DispatchPolicy
{
    internal static DispatchDecision Decide(DispatchFacts facts)
    {
        if (facts.Proposal) return new(DispatchTier.Manual, DispatchReason.Proposal);
        if (facts.Assessment is { } found)
        {
            if (found.Risky) return new(DispatchTier.Manual, DispatchReason.Risky);
            if (found.Unclear) return new(DispatchTier.Manual, DispatchReason.Unclear);
            if (found.Requirements == DispatchAssessment.EssentialsMissing) return new(DispatchTier.Manual, DispatchReason.EssentialsMissing);
        }
        if (facts.Held) return new(DispatchTier.Manual, DispatchReason.Held);
        if (facts.Lookup) return new(DispatchTier.Immediate, DispatchReason.Lookup);
        if (facts.Assessment is not { } assessment) return new(DispatchTier.Manual, DispatchReason.NotAssessed);
        if (assessment.Requirements == DispatchAssessment.DetailsHelp) return new(DispatchTier.Extended, DispatchReason.DetailsHelp);
        return assessment.VeryClear && facts is { TargetNamed: true, Revised: false } ? new(DispatchTier.Immediate, DispatchReason.NamedTarget) : new(DispatchTier.Standard, DispatchReason.Clear);
    }

    /// <summary>Null without a countdown. The usual length is a setting, and the long one is never shorter than that.</summary>
    internal static TimeSpan? Countdown(DispatchTier tier, int usual) => tier switch
    {
        DispatchTier.Extended => TimeSpan.FromSeconds(Math.Max(TaskConfirmation.ExtendedCountdown, usual)),
        DispatchTier.Standard => TimeSpan.FromSeconds(Math.Max(TaskConfirmation.ShortestCountdown, usual)),
        _ => null
    };

    // Who the user named. The agent quotes them, and the quote has to be in their message and has to name just this target.
    // Whatever cannot be confirmed, such as a misheard name, only costs the countdown.

    internal static bool NamesAgent(string app, string name, string quote, string said)
    {
        if (!Said(quote, said)) return false;
        var words = Key(quote);
        var at = app.IndexOf('@');
        // Naming the provider does not choose one of its other accounts.
        if (at >= 0) return Names(Key(app[(at + 1)..])) || Names(Key(name));
        return Names(Key(app)) || Names(Key(name)) || app == Dsh.DshBackend.Id && Names("deepseek");

        bool Names(string key) => key.Length > 1 && words.Contains(key, StringComparison.Ordinal);
    }

    internal static bool NamesChat(string id, string title, string quote, string said)
    {
        if (!Said(quote, said)) return false;
        var (words, name) = (Key(quote), Key(title));
        return id.Length > 0 && words.Contains(Key(id), StringComparison.Ordinal)
            || name.Length > 1 && (words.Contains(name, StringComparison.Ordinal) || words.Length * 2 >= name.Length && name.Contains(words, StringComparison.Ordinal));
    }

    private static bool Said(string quote, string said) => Key(quote) is { Length: > 1 } key && Key(said).Contains(key, StringComparison.Ordinal);
    private static string Key(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}
