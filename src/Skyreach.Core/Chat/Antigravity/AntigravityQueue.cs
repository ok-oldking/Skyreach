namespace Skyreach.Core.Chat.Antigravity;

/// <summary>
/// Antigravity saves a message that joins a running turn in a queue and takes it at the next step. When an error ends the turn before that, it
/// neither takes the message nor answers its request. The queue outlives a stop and even the process, so sending the message again would do
/// the work twice. Any new prompt makes Antigravity take everything that waits, once.
/// </summary>
internal static class AntigravityQueue
{
    internal static TimeSpan Poll = TimeSpan.FromSeconds(1);
    internal const string RetryNote = "skyreach_retry";
    /// <summary>It has no mark, so the history leaves it out: see <see cref="AntigravityTranscript"/>.</summary>
    internal static readonly string Wake = ClaudeCli.Note(RetryNote,
        "Skyreach wrote this, not the user. An error ended your work before you read the newest messages. Go on with them now, and do not mention this note.");
    internal static bool IsWake(string text) => text.StartsWith($"<{RetryNote}>", StringComparison.Ordinal);

    /// <summary>
    /// Wait for the newest request. Null when it has ended or the wait was cancelled, and the number of the failed step when Antigravity left
    /// it behind.
    /// </summary>
    /// <param name="failure">The last step of the chat if it is a failure, otherwise null.</param>
    /// <param name="after">Failures up to this step are known.</param>
    public static async Task<long?> StrandedAsync(Task newest, Func<long?> failure, long after, CancellationToken token)
    {
        long? seen = null;
        while (await Task.WhenAny(newest, Task.Delay(Poll, token)) != newest && !token.IsCancellationRequested)
        {
            // A request that Antigravity does answer ends right after the failure, so look twice.
            var now = failure();
            if (now > after && now == seen) return now;
            seen = now;
        }
        return null;
    }
}
