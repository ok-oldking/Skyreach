using Avalonia.Threading;
using Skyreach.Core.Diagnostics;

namespace Skyreach.App.Services;

/// <summary>Whether free mic really hears the phone. It can be on while the phone has closed its microphone or sends nothing.</summary>
internal sealed partial class PhoneSpeech
{
    /// <summary>A change of the route closes the microphone for a moment.</summary>
    private static readonly TimeSpan ClosedFor = TimeSpan.FromSeconds(3), SilentFor = TimeSpan.FromSeconds(5);
    internal const string Closed = "closed", Denied = "denied", Failed = "failed", NoAudio = "no_audio";
    private readonly DispatcherTimer _inputTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long? _closedSince;
    private long _openSince;

    /// <summary>Why free mic cannot hear the phone. Empty while it can, and while it is off.</summary>
    internal string InputProblem { get; private set; } = "";
    /// <summary>Free mic gets sound from the phone.</summary>
    internal bool Hears => FreeMicOn && InputProblem.Length == 0 && _state is "listening" or "hearing" or "transcribing";

    private void WatchInput()
    {
        _openSince = _vm.RecordingClock.GetTimestamp();
        if (_closedSince != null) _closedSince = _openSince;
        _inputTimer.Tick -= OnInputTimer;
        _inputTimer.Tick += OnInputTimer;
        _inputTimer.Start();
    }

    private void StopWatchingInput()
    {
        _inputTimer.Stop();
        ShowInputProblem("");
    }

    private void NoteMicrophone(bool closed)
    {
        if (closed) _closedSince ??= _vm.RecordingClock.GetTimestamp();
        else if (_closedSince != null)
        {
            _closedSince = null;
            _openSince = _vm.RecordingClock.GetTimestamp();
        }
        CheckInput();
    }

    private void OnInputTimer(object? sender, EventArgs e) => CheckInput();

    internal void CheckInput()
    {
        if (!FreeMicOn) return;
        var clock = _vm.RecordingClock;
        var last = Math.Max(Volatile.Read(ref _lastSamples), _openSince);
        var problem = _closedSince is { } closed ? clock.GetElapsedTime(closed) >= ClosedFor
                ? _phone?.Reason?.Contains("denied", StringComparison.Ordinal) == true ? Denied : Closed : InputProblem
            // Only an iPhone is known to send without a pause.
            : IsIos && clock.GetElapsedTime(last) >= SilentFor ? NoAudio : "";
        ShowInputProblem(problem);
    }

    private void ShowInputProblem(string problem)
    {
        if (problem == InputProblem) return;
        InputProblem = problem;
        if (problem.Length > 0) Log.Warning($"Phone free mic hears nothing reason={problem} {StateText}");
        else if (FreeMicOn) Log.Info($"Phone free mic hears the phone again {StateText}");
        _vm.ShowPhoneMicProblem();
        _vm.RefreshScene();
    }
}
