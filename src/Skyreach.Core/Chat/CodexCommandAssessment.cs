using System.Text.Json;

namespace Skyreach.Core.Chat;

internal sealed record CommandAssessment(string CallId, string Outcome, string Risk, string Authorization)
{
    public bool Permits => Outcome == "allow" && Risk == "low" && Authorization == "high";
}

/// <summary>The same decision before any approval UI. Mandatory local decisions never need
/// a remote opinion or pass their payload into the main conversation.</summary>
internal static class ApprovalPolicy
{
    internal static CommandConcern Assess(CommandConcern local, CommandAssessment? verdict) =>
        (local, verdict) switch
        {
            (not CommandConcern.None, _) => local,
            (_, null) => CommandConcern.Unavailable,
            (_, { Permits: true }) => CommandConcern.None,
            (_, { Outcome: "allow", Risk: "low" }) => CommandConcern.NotAsked,
            _ => CommandConcern.Risk
        };

    internal static string Required(bool enabled, CommandConcern consent) =>
        enabled ? Localization.Localizer.T("Not approved automatically: {0}", SafeCommand.Explain(Assess(consent, null))) : "";
}

/// <summary>One idle main conversation. The guardian evaluates a proposed call against its history
/// without adding a user message, executing a tool, or changing the thread's permissions.</summary>
internal sealed record CommandReviewer(string Session, string Thread, ICodexAppServer Server, Func<bool> Current, long Inputs = 0)
{
    public async Task<CommandAssessment?> AssessAsync(string callId, CodexCommandReview request, CancellationToken token)
    {
        if (!Current() || Thread == request.Thread) return null;
        var data = request.Data;
        // History in the main thread is the evidence. Never inject a child's task, reason or output as
        // user instructions, escalation justification or root evidence. The command is only tool data.
        var arguments = JsonSerializer.Serialize(new { cmd = data.Str("command"), workdir = data.Str("cwd") });
        var result = await Server.CallAsync("thread/guardianReview", new
        {
            threadId = Thread,
            toolCall = new { type = "function_call", name = "exec_command", call_id = callId, arguments }
        }, token);
        var assessment = result.Prop("assessment");
        // The server omits usedRootEvidence when false, even on versions whose schema marks it required.
        var evidence = result.Prop("usedRootEvidence").ValueKind;
        if (!Current() || result.Str("callId") != callId || evidence is not (JsonValueKind.Undefined or JsonValueKind.False)
            || assessment.Prop("rationale").ValueKind != JsonValueKind.String
            || assessment.Str("outcome") is not ("allow" or "deny")
            || assessment.Str("riskLevel") is not ("low" or "medium" or "high" or "critical")
            || assessment.Str("userAuthorization") is not ("unknown" or "low" or "medium" or "high")
            || assessment.EnumerateObject().Count() != 4 || result.EnumerateObject().Count() != (evidence == JsonValueKind.False ? 3 : 2)) return null;
        // The free-form rationale can contain secrets or instructions. Do not log, parse, or relay it.
        return new(callId, assessment.Str("outcome"), assessment.Str("riskLevel"), assessment.Str("userAuthorization"));
    }
}
