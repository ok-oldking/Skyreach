namespace LiveAI.App.Services;

/// <summary>
/// The app's side of tools/daily-exit.ps1. The script sets a request and waits. LiveAI takes it only after it was idle for
/// a moment, and then closes. The request is an auto-reset event, so either LiveAI takes it or the script takes it back after
/// its time limit, never both.
/// </summary>
internal sealed class DailyRefresh : IDisposable
{
    internal TimeSpan QuietFor { get; init; } = TimeSpan.FromSeconds(3);
    private readonly EventWaitHandle _request;
    // Its existence tells the script that this build waits until it is idle.
    private readonly EventWaitHandle _defers;
    private readonly string _waiting;
    private readonly Func<bool> _idle;
    private DateTime? _idleSince;

    public DailyRefresh(int process, Func<bool> idle)
    {
        _idle = idle;
        _waiting = $@"Local\LiveAI.RefreshWaiting.{process}";
        _request = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\LiveAI.RefreshExit.{process}");
        try { _defers = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\LiveAI.RefreshDefers.{process}"); }
        catch { _request.Dispose(); throw; }
    }

    /// <summary>Call this regularly. True once, when LiveAI has to close now.</summary>
    public bool TryAccept()
    {
        if (!_idle())
        {
            _idleSince = null;
            return false;
        }
        _idleSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - _idleSince < QuietFor) return false;
        // Without a script that waits, nobody would start LiveAI again.
        if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting(_waiting, out var waiting)) return false;
        waiting.Dispose();
        return _request.WaitOne(0);
    }

    public void Dispose()
    {
        _request.Dispose();
        _defers.Dispose();
    }
}
