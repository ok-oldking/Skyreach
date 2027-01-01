using Skyreach.App.Services;
using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

/// <summary>When the countdowns of tasks run: only while the chat is quiet, so that the user can hear what is about to start and answer.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>
    /// How long something that shows no progress can hold a countdown: a recognition that never answers, a voice that never ends, or a
    /// recording that the user leaves unsent. Speaking and a running reply have their own ends.
    /// </summary>
    internal static readonly TimeSpan QuietLimit = TimeSpan.FromMinutes(2);

    private DateTime _lastActivity = DateTime.UtcNow;
    private (string Text, double Fraction) _lastRead;
    // The words in the box were spoken, and the user has not sent them yet.
    private bool _spokenDraft;

    private void NoteReading(string text, double fraction)
    {
        if (_lastRead == (text, fraction)) return;
        _lastRead = (text, fraction);
        _lastActivity = DateTime.UtcNow;
    }

    /// <summary>Read from what goes on now and not from events, so that a missed end cannot hold a countdown for good.</summary>
    internal CountdownHold CountdownHoldAt(DateTime now)
    {
        if (ComposerText.Length == 0) _spokenDraft = false;
        var speaks = FreeMicHearing || PhoneHearsUser || Dictation == DictationPhase.Listening;
        if (speaks || IsReplyPending) _lastActivity = now;
        if (speaks) return CountdownHold.Speech;
        var quiet = now - _lastActivity >= QuietLimit;
        // What the user said is written down, waits to be sent, or is on its way.
        if (!quiet && (IsDictating || HasRecording || _spokenDraft || _freeTurns.Count > 0 || AudioOwner?.HasPendingCapture == true || _afterReply.Count > 0 || FollowUp != null || AwaitingSend && !IsReplyPending || !_attaching.IsCompleted))
            return CountdownHold.Speech;
        if (IsReplyPending) return CountdownHold.Reply;
        // A hint that Skyreach gives by itself is not about the task.
        return !quiet && !_speakingAlert && (IsReading || AwaitingVoice || _host.Voice.IsPlaying) ? CountdownHold.Reply : CountdownHold.None;
    }

    /// <summary>Hold at once. Only the next check lets go, as one state often ends just before the next one begins.</summary>
    private void PauseCountdowns()
    {
        _lastActivity = DateTime.UtcNow;
        if (CountdownHoldAt(_lastActivity) is var hold and not CountdownHold.None) _host.Agents.HoldCountdowns(hold);
    }

    internal void UpdateCountdownHold(DateTime now) => _host.Agents.HoldCountdowns(CountdownHoldAt(now));
}
