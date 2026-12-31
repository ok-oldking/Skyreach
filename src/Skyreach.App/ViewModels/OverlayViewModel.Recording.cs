using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Skyreach.Core.Voice;

namespace Skyreach.App.ViewModels;

/// <summary>How loud the speech that is recorded now is, and for how long. Hold-to-talk and free mic show the same.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>One bar more than there is room for: the newest one slides in.</summary>
    internal const int RecordingBars = 29;
    private static readonly TimeSpan BarTime = TimeSpan.FromMilliseconds(70);
    private readonly DispatcherTimer _recordingTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
    internal TimeProvider RecordingClock = TimeProvider.System;
    // Hold-to-talk or the number of the utterance. Another one starts from zero.
    private int? _recordingOf;
    private const int HeldKey = -1, PhoneTurn = -2;
    private long _recordingStart;
    private TimeSpan _barSince;
    private double _smoothLevel;

    /// <summary>The user's words are being recorded. Not while free mic only listens, and not while the recording is prepared or sent.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsSpeechInBox))] private bool _isTakingSpeech;
    /// <summary>Words that the input method has not put into the text yet. They are in the message box all the same.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(BoxIsEmpty), nameof(ShowsSpeechInBox), nameof(DictatesBesideDraft), nameof(ShowRecordingRow))] private bool _isComposing;
    /// <summary>Only the hint is in the message box, so the recording can take its place.</summary>
    public bool BoxIsEmpty => ComposerText.Length == 0 && !IsComposing;
    /// <summary>Hide the idle hint during speech. Keep any draft visible.</summary>
    public bool ShowsSpeechInBox => BoxIsEmpty && (IsDictating || IsTakingSpeech);
    /// <summary>The recording instructions, which have no room in the box then, are shown above it.</summary>
    public bool DictatesBesideDraft => IsDictating && !BoxIsEmpty;
    /// <summary>That a recording was cancelled. It takes the place of the instructions, so that the view does not move for it either.</summary>
    private bool NotesRecording => IsExpanded && Status.Length > 0 && Status == _recordingNote;
    private string? _recordingNote;
    public bool ShowRecordingNote => NotesRecording && !IsDictating;
    public bool ShowRecordingRow => DictatesBesideDraft || ShowRecordingNote;
    /// <summary>Free mic has its own status row in the full view.</summary>
    public bool ShowFreeMicRow => FreeMicOn && !IsSmallView;
    /// <summary>The length of this recording, as minutes and seconds.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ElapsedTime))] private string _recordingTime = "00:00";
    public string ElapsedTime => RecordingTime.StartsWith('0') ? RecordingTime[1..] : RecordingTime;

    /// <summary>The last moments of the level, from 0 to 1, the newest at the end.</summary>
    [ObservableProperty] private IReadOnlyList<double> _recordingLevels = new double[RecordingBars];
    /// <summary>How far the bars have moved toward the next place, from 0 to 1.</summary>
    [ObservableProperty] private double _recordingShift;

    /// <summary>Follow the state of hold-to-talk and free mic.</summary>
    private void SyncRecording()
    {
        int? now = AudioOwner?.TakingSpeech == true ? PhoneTurn :
            Dictation == DictationPhase.Listening ? HeldKey : FreeMicHearing && !IsDictating ? _hearingId : null;
        if (now == _recordingOf) return;
        _recordingOf = now;
        _recordingTimer.Stop();
        if (now != null)
        {
            _recordingStart = RecordingClock.GetTimestamp();
            (_barSince, _smoothLevel, RecordingShift) = (TimeSpan.Zero, 0, 0);
            RecordingLevels = new double[RecordingBars];
            RecordingTime = "00:00";
            _recordingTimer.Start();
        }
        IsTakingSpeech = now != null;
    }

    private void ShowRecording()
    {
        var elapsed = RecordingClock.GetElapsedTime(_recordingStart);
        RecordingTime = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        var level = _recordingOf switch
        {
            PhoneTurn => AudioOwner?.RecordingLevel ?? double.NegativeInfinity,
            HeldKey => _host.Dictation.Level,
            _ => _host.FreeMic.Level
        };
        var target = double.IsNaN(level) ? 0 : Math.Clamp((level - LevelGate.Off) / (LevelGate.Highest - LevelGate.Off), 0, 1);
        // Up at once with a syllable, down a little slower.
        _smoothLevel += (target - _smoothLevel) * (target > _smoothLevel ? 0.7 : 0.35);
        var levels = RecordingLevels.ToArray();
        levels[^1] = Math.Max(levels[^1], _smoothLevel);
        // After a stall the bars go on from now instead of catching up one by one.
        var bars = (int)Math.Min((elapsed - _barSince) / BarTime, levels.Length);
        if (bars > 0)
        {
            levels = [.. levels.Skip(bars), .. Enumerable.Repeat(_smoothLevel, bars)];
            _barSince = elapsed - TimeSpan.FromTicks((elapsed - _barSince).Ticks % BarTime.Ticks);
        }
        RecordingLevels = levels;
        RecordingShift = (elapsed - _barSince) / BarTime;
    }
}
