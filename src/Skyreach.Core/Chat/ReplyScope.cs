namespace Skyreach.Core.Chat;

/// <summary>
/// What happened in one reply, across the messages that joined it. It tells whether the text at the end answers the user or only comments on
/// speech that was ignored. The number of <see cref="CodexPresentation.IgnoreTool"/> calls cannot tell that: an agent gets messages later than
/// Skyreach sends them, and takes several at once with one call.
/// </summary>
/// <param name="freeMic">The first message came from the open microphone.</param>
public sealed class ReplyScope(bool freeMic)
{
    private readonly HashSet<string> _work = [];
    private bool _onlyFreeMic = freeMic, _worked, _answered;
    // Nothing but text came after the last call that ignored speech.
    private bool _ignoredLast;
    private int _messages = 1, _ignored;
    private string _unread = "";

    private bool OnlyNoise => _ignored > 0 && _onlyFreeMic && !_worked;

    /// <summary>Text from here on is about ignored speech. Whatever was meant for the agent already has its answer.</summary>
    internal bool IsQuiet => _ignoredLast && (_answered || OnlyNoise);

    /// <summary>Text before further steps is not worth hearing. It can still be about ignored speech after another message joined.</summary>
    internal bool KeepsEarlyTextSilent => IsQuiet || OnlyNoise || HasPresented;

    /// <summary>
    /// The agent has spoken or displayed something with Skyreach's tools, so it knows how to reach the user. What it writes before further
    /// steps is then only a working note, also after another message joined.
    /// </summary>
    internal bool HasPresented { get; private set; }

    internal void Present() => HasPresented = true;

    /// <summary>The agent used a tool for the user or answered.</summary>
    internal bool HasWorked => _worked;

    /// <summary>The agent used a tool for the user since the latest message joined. Text before the answer is then only a note about the work.</summary>
    internal bool HasBegun { get; private set; }

    /// <summary>Another message joined the reply.</summary>
    internal void Join(bool freeMic)
    {
        _messages++;
        _onlyFreeMic &= freeMic;
        _ignoredLast = false;
        HasBegun = false;
    }

    internal void Ignore()
    {
        _ignored++;
        _ignoredLast = true;
    }

    /// <summary>The agent does something for the user. A step counts once, however often it is reported.</summary>
    internal void Work(string step)
    {
        if (!_work.Add(step)) return;
        _worked = HasBegun = true;
        _ignoredLast = false;
    }

    /// <param name="unread">The part of the answer that no voice has read yet.</param>
    internal void Answer(string unread = "")
    {
        _worked = _answered = true;
        _ignoredLast = false;
        _unread = unread;
    }

    internal void Read() => _unread = "";

    /// <summary>The answer that was shown before ignored speech joined, if it still has to be read.</summary>
    internal string TakeUnread()
    {
        var text = _unread;
        _unread = "";
        return text;
    }

    /// <summary>How many messages of a reply that is over were ignored without a call of their own.</summary>
    internal int TakeUncounted()
    {
        if (!IsQuiet || !OnlyNoise) return 0;
        var count = Math.Max(0, _messages - _ignored);
        _ignored += count;
        return count;
    }
}
