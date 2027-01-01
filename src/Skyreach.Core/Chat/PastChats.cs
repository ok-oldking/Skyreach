using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Chat.Antigravity;

namespace Skyreach.Core.Chat;

/// <summary>A message in the record of an agent.</summary>
/// <param name="Turn">What the agent calls the turn or message.</param>
/// <param name="At">In UTC. Null when the record does not tell.</param>
internal sealed record PastMessage(string Turn, DateTime? At, ChatMessage Message)
{
    private string? _key;
    /// <summary>Finds the message again as long as its agent keeps it.</summary>
    public string Key => _key ??= Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Turn}\n{Message.Role}\n{Message.Text}")))[..10].ToLowerInvariant();
}

internal enum PastState
{
    Read,
    /// <summary>The time was not enough. What is there is the latest part.</summary>
    Partly,
    /// <summary>The agent no longer has the chat.</summary>
    Missing,
    /// <summary>The agent or the account cannot be reached now.</summary>
    Unavailable,
    /// <summary>The record is there, and Skyreach cannot read it.</summary>
    Unreadable
}

/// <param name="Messages">Oldest first.</param>
internal sealed record PastChat(PastState State, IReadOnlyList<PastMessage> Messages)
{
    public static PastChat Without(PastState state) => new(state, []);
}

internal interface IPastChats
{
    /// <summary>Never throws, also when the time is over.</summary>
    Task<PastChat> ReadAsync(string app, string chat, CancellationToken token);
}

/// <summary>
/// Reads all of a main chat from the record that its agent keeps on this computer. No model is asked, nothing is written, and what was read stays in memory
/// only for the next questions.
/// </summary>
/// <param name="codex">One page of a Codex chat, newest turn first, from the account that has it.</param>
internal sealed class PastChats(Func<string, string, string?, CancellationToken, Task<JsonElement>> codex, ClaudeSessions? claude = null, AntigravityStore? antigravity = null) : IPastChats
{
    private const int Kept = 8;
    private readonly ClaudeSessions _claude = claude ?? ClaudeSessions.Local();
    private readonly AntigravityStore _antigravity = antigravity ?? AntigravityStore.OfCli(AntigravityStore.LocalFolder);
    private readonly SemaphoreSlim _one = new(1);
    private readonly List<(string Chat, string Stamp, IReadOnlyList<PastMessage> Messages)> _known = [];

    public async Task<PastChat> ReadAsync(string app, string chat, CancellationToken token)
    {
        var locked = false;
        try
        {
            await _one.WaitAsync(token);
            locked = true;
            var result = CodexAccounts.IsCodex(app) ? await CodexAsync(app, chat, token)
                : app == Dsh.DshBackend.Id ? await Task.Run(() => Dsh.DshStore.Local().Past(chat), token)
                : ClaudeAccounts.IsClaude(app) ? await Task.Run(() => Claude(app, chat, token), token)
                : app == AntigravityStore.App ? await Task.Run(() => Antigravity(chat), token)
                : PastChat.Without(PastState.Unavailable);
            if (result.State == PastState.Missing) _known.RemoveAll(k => k.Chat == app + ":" + chat);
            return result;
        }
        catch (OperationCanceledException) { return PastChat.Without(PastState.Partly); }
        catch (CodexAppServerException error) when (error.Refused)
        {
            if (!ChatProblem.IsMissing(error.Message)) return PastChat.Without(PastState.Unreadable);
            _known.RemoveAll(k => k.Chat == app + ":" + chat);
            return PastChat.Without(PastState.Missing);
        }
        catch (Exception error) when (CodexAccounts.IsCodex(app) && error is (AgentError or CodexAppServerException or IOException or UnauthorizedAccessException)) { return PastChat.Without(PastState.Unavailable); }
        // Such as a file that is locked, or a database in a format that this version does not know.
        catch (Exception) { return PastChat.Without(PastState.Unreadable); }
        finally { if (locked) _one.Release(); }
    }

    private PastChat Known(string chat, string stamp, Func<IReadOnlyList<PastMessage>> read)
    {
        var found = _known.Find(k => k.Chat == chat && k.Stamp == stamp).Messages
            ?? read().Select(m => new PastMessage(m.Turn, m.At, m.Message.ForStorage())).ToList();
        Keep(chat, stamp, found);
        return new(PastState.Read, found);
    }

    private void Keep(string chat, string stamp, IReadOnlyList<PastMessage> messages)
    {
        _known.RemoveAll(k => k.Chat == chat);
        _known.Add((chat, stamp, messages));
        if (_known.Count > Kept) _known.RemoveAt(0);
    }

    private PastChat Claude(string app, string chat, CancellationToken token)
    {
        ClaudeSessions sessions;
        if (app == AgentTasks.Claude) sessions = _claude;
        else if (ClaudeAccounts.Of(app) is { } account && ClaudeAccounts.Exists(account)) sessions = new ClaudeSessions(account.Home);
        else return PastChat.Without(PastState.Unavailable);
        if (sessions.Transcript(chat) is not { } path) return PastChat.Without(PastState.Missing);
        var file = new FileInfo(path);
        return Known(app + ":" + chat, $"{file.Length} {file.LastWriteTimeUtc.Ticks}", () => ClaudeTranscript.Read(path, token).Past());
    }

    private PastChat Antigravity(string chat) => !_antigravity.Has(chat) ? PastChat.Without(PastState.Missing)
        : Known("antigravity:" + chat, _antigravity.LastStep(chat) + " " + _antigravity.Written(chat).Ticks, () => _antigravity.Past(chat));

    private async Task<PastChat> CodexAsync(string app, string chat, CancellationToken token)
    {
        var key = app + ":" + chat;
        // Here the stamp is the page to go on with, when the time was over before all of it was read.
        var known = _known.Find(k => k.Chat == key);
        var newest = new List<IReadOnlyList<PastMessage>>();
        PastChat Result(PastState state, string rest)
        {
            var messages = newest.AsEnumerable().Reverse().SelectMany(t => t).ToList();
            Keep(key, rest, messages);
            return new(state, messages);
        }
        string? cursor = null;
        do
        {
            JsonElement page;
            try { page = await codex(app, chat, cursor, token); }
            catch (OperationCanceledException) when (cursor != null) { return Result(PastState.Partly, cursor); }
            var next = page.Str("nextCursor");
            var turns = page.Items("data").ToList();
            for (var i = 0; i < turns.Count; i++)
            {
                var turn = turns[i];
                var id = turn.Str("id");
                // Reconcile the entire returned page, including late edits and removals.
                // Reuse only a prefix older than the last finished turn on that page.
                newest.Add(OfTurn(id, turn));
                if (next.Length > 0 && i == turns.Count - 1 && known.Messages != null && !CodexThreads.IsRunning(turn) && IndexOfTurn(known.Messages, id) is >= 0 and var at)
                {
                    newest.Add([.. known.Messages!.Take(at)]);
                    next = known.Stamp!;
                    known = default;
                    break;
                }
            }
            cursor = next.Length > 0 && next != cursor ? next : null;
        } while (cursor != null);
        return Result(PastState.Read, "");
    }

    private static int IndexOfTurn(IReadOnlyList<PastMessage> messages, string id)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
            if (messages[i].Turn == id)
            {
                while (i > 0 && messages[i - 1].Turn == id) i--;
                return i;
            }
        return -1;
    }

    private static List<PastMessage> OfTurn(string id, JsonElement turn)
    {
        static DateTime? Time(double? seconds) => seconds is > 0 and < 100_000_000_000 ? DateTime.UnixEpoch.AddSeconds(seconds.Value) : null;
        var (from, to) = (Time(turn.Num("startedAt")), Time(turn.Num("completedAt")));
        return CodexThreads.History([turn], captions: false).Select(m => new PastMessage(id, m.IsReply ? to ?? from : from, m.ForStorage())).ToList();
    }
}
