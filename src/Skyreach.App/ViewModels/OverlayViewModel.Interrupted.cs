using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

/// <summary>What the next reply gets to know about the ones that were cut off before it.</summary>
public sealed partial class OverlayViewModel
{
    // Of the conversation on the screen, oldest first. They stay until a reply that got them is completed.
    private readonly List<InterruptedReply> _interrupted = [];
    // Of conversations that the user left, by line, in case they come back.
    private readonly Dictionary<string, List<InterruptedReply>> _interruptedElsewhere = [];
    // What the running reply got of them.
    private InterruptedReply[] _carried = [];
    // Messages that joined the reply while it was being stopped, so the screen never showed them with it.
    private readonly List<string> _joinedLate = [];
    private Func<IReadOnlyList<string>> _taskCalls = () => [];
    private bool _stoppedByUser, _partlyKnown;

    private void BeginTurn(bool partlyKnown = false)
    {
        _taskCalls = _host.Agents.BeginTurn();
        (_carried, _joinedNote, _stoppedByUser, _partlyKnown) = ([], (null, []), false, partlyKnown);
        _joinedLate.Clear();
    }

    /// <summary>Only what the user typed or spoke can name the target of a task or confirm a draft.</summary>
    private void NoteUserWords(ChatRequest request)
    {
        if (request.Stamp != null) _host.Agents.UserSaid(request.Text + "\n" + request.Transcript);
    }

    /// <summary>Reports never get it: they are not from the user, so they must not settle what the user wanted. Neither do commands of the agent, which it may not even read as a message.</summary>
    private string? InterruptedNote(ChatRequest request)
    {
        _carried = request.Report || request.Text.StartsWith('/') ? [] : [.. _interrupted];
        return InterruptionNote.Compose(_carried, handover: request.Handover is { Length: > 0 });
    }

    /// <summary>What the running reply does not know, because it answers a report.</summary>
    private InterruptedReply[] NotCarried() => [.. _interrupted.Except(_carried, ReferenceEqualityComparer.Instance).Cast<InterruptedReply>()];

    /// <summary>A message of the user that joins such a reply brings the note along.</summary>
    private static ChatRequest WithMissing(ChatRequest request, InterruptedReply[] missing) =>
        InterruptionNote.Compose(missing) is { } note ? request with { Handover = note } : request;

    // The message that brought the note into the running reply, and what it brought.
    private (string? Voice, InterruptedReply[] Brought) _joinedNote = (null, []);

    private void Carry(InterruptedReply[] missing, string? voice)
    {
        if (missing.Length == 0) return;
        _carried = [.. _carried, .. missing];
        _joinedNote = (voice, missing);
    }

    /// <summary>The agent ignored the message on the screen, and maybe the note with it. The reply goes on without both.</summary>
    private void DropJoinedNote()
    {
        if (_joinedNote is { Voice: { } voice } note && voice == _voiceId) _carried = [.. _carried.Except(note.Brought)];
    }

    /// <summary>The running reply ends here without being completed. Call it before anything replaces the question on the screen.</summary>
    private void KeepInterrupted(ReplyEnd end)
    {
        // The stopped reply was to finish these too.
        if (end == ReplyEnd.Stopped) foreach (var reply in _carried) reply.StoppedLater = true;
        var asked = _ignored ? [] : AskedInReply();
        if (asked.Count > 0 || _taskCalls().Count > 0) _interrupted.Add(new(asked, end, _taskCalls) { Partial = _partlyKnown });
        _carried = [];
        _joinedLate.Clear();
        _stoppedByUser = false;
    }

    private void SettleInterrupted(bool ignored)
    {
        // The agent did not take an ignored message as one, so the next one brings the note again.
        if (!ignored) _interrupted.RemoveAll(_carried.Contains);
        _carried = [];
        _stoppedByUser = false;
    }

    /// <summary>What the user said for the running reply, also while it ran. The words of a report are not theirs.</summary>
    private List<string> AskedInReply()
    {
        var asked = new List<string>();
        if (!PromptIsReport) asked.Add(WithNames(WordsOf(Prompt, _typedWithAudio, LocalCaption), PromptAttachments));
        for (var before = _steeredFrom; before != null; before = before.Before)
            if (!before.IsReport) asked.Add(WithNames(WordsOf(before), before.Attachments));
        asked.Reverse();
        asked.AddRange(_joinedLate);
        return asked;
    }

    private static string WithNames(string words, IReadOnlyList<Attachment> attachments) => attachments.Count == 0 ? words
        : $"{words}\n[attached: {string.Join(", ", attachments.Select(a => a.Path.Length > 0 ? a.Path : a.Name))}]".Trim();

    private void JoinedLate(ChatRequest request) =>
        _joinedLate.Add(WithNames(WordsOf(request.DisplayText, request.OggOpus == null ? null : request.Text, request.Transcript), request.Attachments));

    /// <summary>The user goes to another conversation. The provider keeps the reply there, and what was open belongs to that one only.</summary>
    private void LeaveInterrupted()
    {
        if (_line is { } line && _interrupted.Count > 0) _interruptedElsewhere[line] = [.. _interrupted];
        _interrupted.Clear();
        _carried = [];
        _joinedLate.Clear();
        _stoppedByUser = false;
    }

    private void ReturnInterrupted()
    {
        if (_line is { } line && _interruptedElsewhere.Remove(line, out var kept)) _interrupted.InsertRange(0, kept);
    }
}
