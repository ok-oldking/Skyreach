using System.Text.Json;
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
    /// <summary>Once its cache is gone (see <see cref="CacheLife"/>), the agent has to read the whole chat again. From this size on, a new session with a note is better.</summary>
    public const int WorthNewSession = 60_000;
    /// <summary>The same for a task in another chat. A new one has to read the files of the project again, so it has to save more.</summary>
    public const int WorthNewTaskChat = 100_000;
    /// <summary>The pause after a reply before a chat is shortened. The user often answers at once.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);

    public static int Fit(int tokens) => Math.Clamp(tokens, Least, Most);

    // One long reply can go far beyond the size. These let the agent shorten the chat in the middle of it, before its own late limit.
    internal static int CodexLimit(int at) => Math.Min(Fit(at) + 30_000, 235_000);
    /// <summary>Claude Code already starts 15k to 30k before the number that it gets.</summary>
    internal static int ClaudeLimit(int at) => Fit(at) + 60_000;
}

/// <summary>
/// How long an agent's provider keeps what it has read of a chat. After that, the next message pays the full price for all of it, and shortening the
/// chat would too, because the agent has to read it for that. The times were measured in 52,000 pairs of calls in December 2026.
/// </summary>
public static class CacheLife
{
    /// <summary>All calls up to 59.7 minutes hit, and none after 63.9 minutes.</summary>
    public static readonly TimeSpan Claude = TimeSpan.FromMinutes(60);
    /// <summary>Claude Code can also ask for the short time, for example once a plan is used up. The usage of each call tells which one it was.</summary>
    public static readonly TimeSpan ClaudeShort = TimeSpan.FromMinutes(5);
    /// <summary>The latest hit was after 33 minutes. None of 14 calls after 45 minutes had one.</summary>
    public static readonly TimeSpan Antigravity = TimeSpan.FromMinutes(40);
    /// <summary>84% still hit between 90 minutes and 3 hours, and 26% after that.</summary>
    public static readonly TimeSpan Codex = TimeSpan.FromHours(3);

    /// <summary>What a row of Claude Code, live or saved, tells about it. Null when it wrote nothing to the cache.</summary>
    internal static TimeSpan? OfClaude(JsonElement row)
    {
        if (row.Str("type") != "assistant" || row.Bool("isSidechain") || row.Str("parent_tool_use_id").Length > 0) return null;
        var written = row.Prop("message").Prop("usage").Prop("cache_creation");
        return written.Num("ephemeral_1h_input_tokens") > 0 ? Claude : written.Num("ephemeral_5m_input_tokens") > 0 ? ClaudeShort : null;
    }
}

/// <summary>What another message to a chat would cost.</summary>
/// <param name="Context">Its size in tokens, or 0 when nothing tells.</param>
/// <param name="LastUsed">In UTC.</param>
internal sealed record ChatRest(int Context, DateTime LastUsed, TimeSpan CacheLasts)
{
    /// <summary>The agent would read a long chat again without its cache.</summary>
    public bool IsWorthLeaving(DateTime now) => Context > ChatLength.WorthNewTaskChat && now - LastUsed >= CacheLasts;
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

    /// <summary>The agent no longer has the chat.</summary>
    internal static bool IsMissing(string message) => Missing().IsMatch(message);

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
