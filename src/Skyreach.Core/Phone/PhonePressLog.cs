using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>
/// One press of hold to talk with the microphone of a phone, in the log: one line per event, with the time since the key went down.
/// It gets no speech, only whether there was sound. Any thread may call it.
/// </summary>
internal sealed class PhonePressLog
{
    private static int _last;
    private readonly int _id = Interlocked.Increment(ref _last);
    private readonly TimeProvider _time;
    private readonly long _down;
    private readonly Lock _gate = new();
    private long? _confirmed, _packet, _released;
    private long _sound = -1;
    private int _packets;
    private bool _ended;

    /// <param name="from">"pc" for the key at the PC, "phone" for the button in the app.</param>
    /// <param name="down">When the key went down, on the clock of <paramref name="time"/>. Now, when it is not known.</param>
    public PhonePressLog(string from, string context, long? down = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _down = down ?? _time.GetTimestamp();
        Log.Info($"Phone press {_id} key down from={from} {context}");
        if (down != null) Log.Debug($"Phone press {_id} reached the app after_ms={Elapsed}");
    }

    private long Elapsed => (long)_time.GetElapsedTime(_down).TotalMilliseconds;

    /// <summary>No sound yet, so <see cref="Packet"/> still needs to know whether a block has any.</summary>
    public bool Waiting => Interlocked.Read(ref _sound) < 0;

    private void Write(LogLevel level, string text) => Log.Write(level, $"Phone press {_id} {text}");

    /// <summary>The phone was told to open its microphone.</summary>
    public void Requested() => Write(LogLevel.Info, $"open requested after_ms={Elapsed}");

    /// <summary>The phone says that its microphone is open. Only the first time counts.</summary>
    public void Confirmed(string by, long? openMs = null)
    {
        lock (_gate)
        {
            if (_ended) return;
            var text = $"phone confirmed by={by} after_ms={Elapsed}{(openMs == null ? "" : $" phone_open_ms={openMs}")}";
            Write(_confirmed == null ? LogLevel.Info : LogLevel.Debug, text);
            _confirmed ??= Elapsed;
        }
    }

    /// <summary>A decoded block arrived. A microphone that stays open sends silence, so the first block with sound is the first audio.</summary>
    public void Packet(bool sound)
    {
        lock (_gate)
        {
            if (_ended) return;
            _packets++;
            if (_packet == null) Write(LogLevel.Debug, $"first packet after_ms={_packet = Elapsed} silent={!sound}");
            if (!sound || _sound >= 0) return;
            Interlocked.Exchange(ref _sound, Elapsed);
            Write(LogLevel.Info, $"first audio after_ms={_sound}");
        }
    }

    /// <summary>The user sees that Skyreach listens.</summary>
    public void Shown(string because) => Write(LogLevel.Info, $"listening shown after_ms={Elapsed} because={because}");

    public void Released(string action)
    {
        lock (_gate) Write(LogLevel.Info, $"released after_ms={_released = Elapsed} action={action}");
    }

    public void Recorded(int samples, bool sound) =>
        Write(LogLevel.Info, $"recording ended after_ms={Elapsed} recorded_ms={samples / 16} silent={!sound}");

    public void Problem(string text) => Write(LogLevel.Warning, $"{text} after_ms={Elapsed}");

    /// <summary>The result is a short code, never what was said.</summary>
    public void Ended(string result)
    {
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
            Write(LogLevel.Info, $"done result={result} after_ms={Elapsed} first_audio_ms={(_sound < 0 ? "none" : _sound)}");
            Write(LogLevel.Debug, $"details packets={_packets} first_packet_ms={Text(_packet)} confirmed_ms={Text(_confirmed)} released_ms={Text(_released)}");
        }
        static string Text(long? ms) => ms?.ToString() ?? "none";
    }
}
