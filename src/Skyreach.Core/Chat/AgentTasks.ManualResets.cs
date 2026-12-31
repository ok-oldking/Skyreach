using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>The resets that the user has earned. Only a button of the user gets here: there is no tool for it, and nothing uses one by itself.</summary>
public sealed partial class AgentTasks
{
    internal const string UseResetMethod = "account/rateLimitResetCredit/consume";
    /// <summary>For one try. Codex gives up on its own request after ten seconds.</summary>
    internal static readonly TimeSpan ResetPatience = TimeSpan.FromSeconds(30);

    /// <summary>As <see cref="CodexLimitsAsync(string, CancellationToken)"/>, with the details of the earned resets. They cost Codex another request.</summary>
    public Task<JsonElement> CodexResetsAsync(string app, CancellationToken token) => QueryAsync(app, "account/rateLimits/read", new { excludeResetCreditDetails = false }, token);

    /// <summary>
    /// Uses one manual reset of exactly this account, which cannot be undone. It never throws. After a lost connection or a timeout it tries once more with the same
    /// key, by which the provider knows the attempt, so that it cannot use two.
    /// </summary>
    /// <param name="key">Belongs to one attempt that the user confirmed. Give the same one, with the same reset, to try that attempt again.</param>
    /// <param name="reset">Which one to use, or null to leave the choice to the provider.</param>
    public async Task<ManualResetOutcome> UseManualResetAsync(string app, string key, string? reset, CancellationToken token = default)
    {
        var parameters = new Dictionary<string, object> { ["idempotencyKey"] = key };
        if (reset != null) parameters["creditId"] = reset;
        // How many requests left. The connection can repeat one by itself, and each but the last stayed without an answer.
        var sent = 0;
        for (var again = true; ; again = false)
        {
            try
            {
                using var patience = new CancellationTokenSource(ResetPatience, _clock);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(token, patience.Token);
                var answer = await UseAsync(app, server =>
                {
                    sent++;
                    return server.CallAsync(UseResetMethod, parameters, either.Token);
                }, either.Token);
                var outcome = answer.Str("outcome") switch
                {
                    "reset" => ManualResetOutcome.Reset,
                    "alreadyRedeemed" => ManualResetOutcome.AlreadyRedeemed,
                    "nothingToReset" => ManualResetOutcome.NothingToReset,
                    "noCredit" => ManualResetOutcome.NoCredit,
                    _ => ManualResetOutcome.Unknown
                };
                Log.Info($"A manual reset of {app} was requested by the user: {outcome}.");
                return outcome;
            }
            catch (Exception error)
            {
                Log.Warning($"The request for a manual reset of {app} failed ({error.GetType().Name}, sent {sent} times).");
                // Codex checks the request and the sign-in before it asks for the reset. With any other error, that request may have arrived.
                if (error is CodexAppServerException { Refused: true, Code: -32600 or -32601 or -32602 })
                    return sent > 1 ? ManualResetOutcome.Unknown : ManualResetOutcome.Refused;
                if (again && sent < 2 && !token.IsCancellationRequested && error is not AgentError) continue;
                return sent > 0 ? ManualResetOutcome.Unknown : ManualResetOutcome.NotSent;
            }
        }
    }
}
