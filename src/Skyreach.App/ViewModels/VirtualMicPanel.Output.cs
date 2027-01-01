using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Where the replies are read while the phone is the virtual microphone: on this PC, or through the same phone.</summary>
public sealed partial class VirtualMicPanel
{
    /// <summary>A phone that loses its microphone this soon after it began to play lost it because of that.</summary>
    private static readonly TimeSpan PlayingBreaks = TimeSpan.FromSeconds(5);
    /// <summary>The virtual microphone restarts within seconds during a call. What would be read meanwhile waits this long.</summary>
    internal static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(10);
    private PhoneSpeech? _target;
    private long _spokeSince;
    private bool _routing, _outputBlocked;
    private IDisposable? _holdEnd;

    /// <summary>The phone that plays what the PC reads, or null. It only begins once its microphone runs, which it opens for a PC that plays.</summary>
    internal PhoneSpeech? Speaker { get; private set; }
    /// <summary>The chosen phone cannot play. The PC does not take its place by itself.</summary>
    internal bool Silent { get; private set; }
    internal bool HoldsReading => _holdEnd != null;

    /// <summary>The user chose where the replies are read.</summary>
    internal void ChooseOutput()
    {
        _outputBlocked = false;
        RouteReading();
    }

    internal void RouteReading()
    {
        if (View is not { } view || _routing) return;
        _routing = true;
        try
        {
            var onPhone = Requested && _host.PcAudio && view.ReadingOnPhone;
            var target = onPhone && !_outputBlocked && view.RecordingPhone is { Connection: not null } phone ? phone : null;
            if (target != _target)
            {
                view.StopReading();
                Speaker?.PlayForPc(false);
                Speaker = null;
                _target = target;
                _host.Platform.Audio.Remote = target?.Output;
            }
            var speaker = target != null && target == _source && _running && Ready ? target : null;
            if (speaker != Speaker)
            {
                Speaker?.PlayForPc(false);
                Speaker = speaker;
                if (speaker != null)
                {
                    _spokeSince = view.RecordingClock.GetTimestamp();
                    speaker.PlayForPc(true);
                    Log.Info($"Virtual mic: the phone plays the replies output={speaker.SelectedOutput ?? "default"}");
                }
                else Log.Info("Virtual mic: the phone no longer plays the replies");
            }
            if (target == null || speaker != null) EndHold();
            else if (!_held)
            {
                _held = true;
                _holdEnd = DispatcherTimer.RunOnce(() => { _holdEnd = null; view.HoldPlayback(); }, HoldLimit);
            }
            view.HoldPlayback();
            if (Silent != (onPhone && target == null))
            {
                Silent = !Silent;
                _host.ApplyPcReader();
            }
        }
        finally { _routing = false; }
    }

    private bool _held;
    private void EndHold()
    {
        // A phone that takes the audio pauses its own output and never lets this one go on.
        if (_held && !_host.PcAudio) _host.Platform.Audio.Paused = false;
        _held = false;
        _holdEnd?.Dispose();
        _holdEnd = null;
    }

    /// <summary>The microphone comes before the loudspeaker, so the replies stay silent instead of stopping it again and again.</summary>
    private bool PlayingBrokeTheMic(PhoneSpeech phone)
    {
        if (Speaker != phone || View.RecordingClock.GetElapsedTime(_spokeSince) > PlayingBreaks) return false;
        Log.Warning("Virtual mic: the phone lost its microphone when it began to play. It no longer plays the replies.");
        _outputBlocked = true;
        View.ShowError(T("This iPhone cannot play replies while it is the virtual microphone. The microphone continues. Choose a PC device under Reading aloud."), 8_000, explain: false);
        return true;
    }
}
