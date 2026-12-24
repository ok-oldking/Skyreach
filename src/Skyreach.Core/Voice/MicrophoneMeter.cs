using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Voice;

/// <summary>Shows how loud a microphone is. The sound is measured and dropped: nothing is kept or sent.</summary>
public sealed class MicrophoneMeter(IMicrophone microphone) : IDisposable
{
    private readonly Lock _gate = new();
    // Opening and closing a device take a moment, so they happen one after the other on a worker thread.
    private Task _work = Task.CompletedTask;
    private IMicrophoneStream? _stream;
    private volatile int _run;

    /// <summary>In dB below the loudest possible sound, or NaN while nothing is heard.</summary>
    public double Level => _run == Volatile.Read(ref _measured) ? Volatile.Read(ref _level) : double.NaN;
    private double _level = double.NaN;
    private int _measured = -1;
    /// <summary>Why the microphone cannot be heard, or "".</summary>
    public string Error { get => _error; private set => _error = value; }
    private volatile string _error = "";

    /// <summary>Measure this device, or the default one for "", in place of the one before.</summary>
    public void Start(string device) => Next(run =>
    {
        var gate = new LevelGate();
        var frame = new float[SpeechTurns.FrameSize];
        var filled = 0;
        try
        {
            _stream = microphone.Listen(device, block =>
            {
                foreach (var sample in block)
                {
                    frame[filled++] = sample;
                    if (filled < frame.Length) continue;
                    filled = 0;
                    gate.Add(frame);
                    if (run != _run) return;
                    Volatile.Write(ref _level, gate.Level);
                    Volatile.Write(ref _measured, run);
                }
            }, _ => { if (run == _run) (Error, _measured) = (MicrophoneDisconnectedException.Text, -1); });
        }
        catch (Exception error)
        {
            Log.Warning($"Could not measure the microphone ({error.GetType().Name}: {error.Message})");
            if (run == _run) Error = $"Could not start the microphone: {error.Message}";
        }
    });

    /// <summary>Close the microphone. The task ends when it is free for a recording.</summary>
    public Task Stop() => Next(null);

    private Task Next(Action<int>? open)
    {
        lock (_gate)
        {
            var run = ++_run;
            Error = "";
            return _work = _work.ContinueWith(_ =>
            {
                try { _stream?.Dispose(); }
                catch (Exception error) { Log.Warning($"Could not close the microphone ({error.GetType().Name})."); }
                _stream = null;
                if (run == _run) open?.Invoke(run);
            }, TaskScheduler.Default);
        }
    }

    public void Dispose() => _ = Stop();
}
