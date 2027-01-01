using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// Goes on after a temporary error of a provider. The agents send a failed request again by themselves, several times and for minutes, so Skyreach never
/// repeats a request or the task's message. It only goes on in the same chat, once such a turn has ended, and only a few times for the whole task.
/// </summary>
public sealed partial class AgentTasks
{
    /// <summary>The message for the chat. Its history has everything that was done before the error.</summary>
    internal const string RecoverPrompt =
        "The previous turn stopped because the provider's API failed for a moment. " +
        "First check what was already done without redoing completed changes, then finish the rest of the original request in the language of this chat.";

    internal const string RecoverGaveUp = "Skyreach went on in this chat three times, and the provider's API failed again. Continue the task once the provider works again.";
    internal const string RecoverUnsafe = "Skyreach did not go on by itself, because it is not certain how far a command, background work or an added message got. Check that before you continue the task.";
    internal const string RecoverInterrupted = "Skyreach could not resume the task. Check the latest turn in the chat before continuing.";

    /// <summary>The waits before each time. They are longer than the ones between the agent's own retries, which have failed by then.</summary>
    internal static readonly TimeSpan[] RecoverAfter = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4)];

    /// <summary>Only an error that the provider classified as temporary, in a turn that Skyreach ran itself and whose message certainly arrived.</summary>
    private static bool IsTemporary(RelayResult result) =>
        result is { Sent: true, Unsure: false, Error: { } error, Failure.Temporary: true } && !UserErrors.IsLimit(error);

    private async Task<RelayResult> RecoverAsync(AgentTask task, RelayResult result, string message, CancellationToken token)
    {
        while (IsTemporary(result) && task is { Followed: false, Chat.Length: > 0 })
        {
            RelayResult Stop(string why) => result with { Error = why + " " + result.Failure!.Message };
            IAgentRelay? old;
            TimeSpan wait;
            lock (_gate)
            {
                if (_closing || _denied || token.IsCancellationRequested) return result;
                if (!result.Failure!.Settled || task.Added.Any(a => a.State is not (Delivery.Active or Delivery.NewTurn or Delivery.NotSent))) return Stop(RecoverUnsafe);
                if (task.Recoveries >= RecoverAfter.Length) return Stop(RecoverGaveUp);
                wait = RecoverAfter[task.Recoveries++];
                (task.Spent, task.Drafted) = (task.Used is { } used ? used with { AtLeast = true } : null, task.WrittenSoFar);
                task.Recovery = new(Localizer.T("Temporary API error ({0}). Goes on in the same chat in {1} s (try {2} of {3})", result.Failure.Cause, wait.TotalSeconds, task.Recoveries, RecoverAfter.Length), DateTime.UtcNow);
                old = task.Relay;
                task.Relay = null;
            }
            Log.Info($"Task {task.Id} goes on in the same chat after a temporary error app={task.App} cause={result.Failure.Cause} try={task.Recoveries}/{RecoverAfter.Length} wait={wait.TotalSeconds:F0}s");
            Changed?.Invoke();
            try
            {
                if (old != null) await old.DisposeAsync();
                await Task.Delay(wait, _clock, token);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_closing || _denied) return result;
                    task.Recovery = null;
                    // The chat may be open somewhere by now. Then the message waits there for its turn.
                    task.Now = false;
                    if (IsCodex(task.App)) task.ClientId = Guid.NewGuid().ToString();
                }
                Changed?.Invoke();
                result = await DeliverAsync(task, message, token, recovering: true);
                // The original task arrived. A rejected continuation must neither make the original
                // eligible for resubmission nor count as another confirmed, retryable turn.
                if (!result.Sent) return result with { Sent = true, Failure = null };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return result with { Error = "Stopped", Failure = null }; }
            catch (Exception error) when (error is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
            {
                Log.Warning($"Task {task.Id} could not go on after a temporary error ({error.GetType().Name}).");
                return Stop(RecoverInterrupted) with { Failure = null, Unsure = true };
            }
            finally
            {
                if (task.Recovery != null)
                {
                    task.Recovery = null;
                    Changed?.Invoke();
                }
            }
        }
        return result;
    }
}
