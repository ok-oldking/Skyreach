using System.Text.RegularExpressions;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// When Skyreach shortens its own chat. One size, in tokens of context, counts for every agent. Shortening costs a few seconds and some detail, so it
/// happens in a pause after a reply, and not before it is worth it.
/// </summary>
public static class ChatLength
{
    /// <summary>
    /// The default is also the lowest choice. A chat that Codex has just shortened can still have 116k, so a lower size would shorten it again and again.
    /// </summary>
    public const int Default = 180_000, Least = Default;
    /// <summary>Codex shortens a chat at about 245k by itself, in the middle of a reply.</summary>
    public const int Most = 220_000;
    public const int Step = 10_000;
    /// <summary>So much has to be new since the last time.</summary>
    public const int Growth = 30_000;
    /// <summary>After a long pause, the agent has to read the whole chat again without its cache. From this size on, a new session with a note is better.</summary>
    public const int WorthNewSession = 60_000;
    /// <summary>The pause after a reply before a chat is shortened. The user often answers at once.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);

    public static int Fit(int tokens) => Math.Clamp(tokens, Least, Most);

    // One long reply can go far beyond the size. These let the agent shorten the chat in the middle of it, before its own late limit.
    internal static int CodexLimit(int at) => Math.Min(Fit(at) + 30_000, 235_000);
    /// <summary>Claude Code already starts 15k to 30k before the number that it gets.</summary>
    internal static int ClaudeLimit(int at) => Fit(at) + 60_000;
}

/// <summary>Decides whether the open chat should be shortened now.</summary>
public sealed class CompactionPlan
{
    private int _floor;
    private bool _measure;

    /// <param name="context">The size of the chat, or 0 while it is not known.</param>
    public bool IsDue(int context, int at)
    {
        if (context <= 0) return false;
        if (_measure) (_floor, _measure) = (context, false);
        return context > at && context - _floor >= ChatLength.Growth;
    }

    /// <summary>The chat was shortened.</summary>
    /// <param name="context">Its size now, or 0 when only the next reply will tell.</param>
    public void Done(int context) => (_floor, _measure) = (context, context <= 0);

    public void Reset() => (_floor, _measure) = (0, false);
}

/// <summary>Tells from an error whether a chat can go on at all.</summary>
public static partial class ChatProblem
{
    [GeneratedRegex("no rollout found|thread( id)?:? \\S{0,60} ?not found|thread not loaded|no conversation found with session id", RegexOptions.IgnoreCase)] private static partial Regex Missing();

    /// <summary>Every further message to this chat would fail too: it is gone, too long, or has something in it that its model refuses.</summary>
    public static bool EndsSession(string message) => message is ClaudeCodeBackend.Gone or Antigravity.AntigravityBackend.Gone || IsBadRecording(message) || UserErrors.IsTooLong(message) || Missing().IsMatch(message);

    /// <summary>The recording itself is the reason, so it must not be sent again.</summary>
    public static bool IsBadRecording(string message) => message == Antigravity.AntigravityBackend.BadRecording;
}

/// <summary>Runs the shortening in the queue of a backend. A message that is sent meanwhile waits behind it, and one that was sent before goes first.</summary>
internal sealed class CompactionRun(Lock gate, Func<bool> hasMessage, CancellationToken shutdown)
{
    private CancellationTokenSource? _stop;

    public Task<bool> StartAsync(Func<Func<Task>, bool> enqueue, Func<CancellationToken, Task<bool>> work)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!enqueue(async () =>
        {
            var shortened = false;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            try
            {
                lock (gate)
                {
                    if (hasMessage()) return;
                    _stop = stop;
                }
                stop.CancelAfter(ChatLength.Patience);
                shortened = await work(stop.Token);
            }
            catch (Exception error) when (!shutdown.IsCancellationRequested) { Diagnostics.Log.Warning($"Could not shorten the chat ({error.GetType().Name})."); }
            finally
            {
                lock (gate) _stop = null;
                done.TrySetResult(shortened);
            }
        })) done.TrySetResult(false);
        return done.Task;
    }

    /// <summary>The user stops the message that waits behind it. Call it with the gate held.</summary>
    public void Stop() => _stop?.Cancel();
}
