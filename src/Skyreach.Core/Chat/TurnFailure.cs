using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>What is certain about a turn that Skyreach ran itself and that an error of the provider ended. Nothing of it comes from the free text of the error.</summary>
/// <param name="Temporary">The provider classified it as its own temporary trouble. Limits, sign-in and refused requests are never that.</param>
/// <param name="Cause">The kind and the HTTP status, as far as they are known. It holds nothing private.</param>
/// <param name="Settled">Every tool call has its result and nothing ran in the background, so the chat tells all that was done.</param>
/// <param name="Untouched">The model had not answered anything, so no work was done.</param>
internal sealed partial record TurnFailure(bool Temporary, string Cause, bool Settled, bool Untouched)
{
    internal const string Text = "The provider's API failed temporarily ({0}).";
    public string Message => Text.Replace("{0}", Cause);

    /// <summary>The cause in a <see cref="Message"/>, or null for another text.</summary>
    internal static string? CauseIn(string message) => Written().Match(message) is { Success: true } match ? match.Groups[1].Value : null;

    internal static bool IsTemporary(int status) => status is 408 or 500 or 502 or 503 or 504 or 529;

    internal static string Describe(string kind, int? status)
    {
        // A gateway can put arbitrary text in the type field, even a single word.
        if (kind is not ("overloaded" or "server_error" or "rate_limit" or "authentication_failed" or "billing_error" or "invalid_request"
            or "serverOverloaded" or "internalServerError" or "httpConnectionFailed" or "responseStreamConnectionFailed"
            or "responseStreamDisconnected" or "responseTooManyFailedAttempts" or "usageLimitExceeded" or "unauthorized")) kind = "unknown";
        return status is >= 100 and < 600 ? $"HTTP {status}, {kind}" : kind;
    }

    [GeneratedRegex(@"^The provider's API failed temporarily \(([^()]+)\)\.$")] private static partial Regex Written();
}
