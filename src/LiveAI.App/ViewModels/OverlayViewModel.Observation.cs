using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public sealed partial class OverlayViewModel
{
    [ObservableProperty] private bool _companionOpen;
    [ObservableProperty] private string _watchGoal = "";
    [ObservableProperty] private decimal _watchBudget = 12;
    [ObservableProperty] private bool _speakAlerts;
    [ObservableProperty] private bool _watching;
    [ObservableProperty] private bool _paused;
    [ObservableProperty] private string _watchStatus = "";
    [ObservableProperty] private string _watchAlert = "";
    public bool CanSpeakAlerts => _host.UsesLocalVoice;
    private bool _speakingAlert;
    private bool _manualInterrupt;
    private CaptureSource? _watchSource;
    private ObservationRun? _run;
    private CancellationTokenSource? _watch;
    private CancellationTokenSource? _check;
    private readonly SemaphoreSlim _captureGate = new(1);

    private void InterruptObservation()
    {
        _manualInterrupt = true;
        _check?.Cancel();
        DismissAlert();
    }

    [RelayCommand]
    private void DismissAlert()
    {
        WatchAlert = "";
        if (_speakingAlert)
        {
            _host.Voice.Stop();
            _speakingAlert = false;
            IsReading = false;
        }
    }

    [RelayCommand]
    public void StopWatching()
    {
        PauseWatching();
        _run = null;
        _watchSource = null;
        Paused = false;
        WatchStatus = WatchAlert = "";
    }

    [RelayCommand]
    private void PauseWatching()
    {
        var active = _watch;
        _watch = null;
        active?.Cancel();
        InterruptObservation();
        Watching = false;
        Paused = _run is { Remaining: > 0 };
        if (!Paused)
        {
            _run = null;
            _watchSource = null;
        }
        if (Paused)
        {
            WatchStatus = T("Paused · no capture");
            CompanionOpen = true;
        }
    }

    [RelayCommand]
    private void StartWatching()
    {
        if (Watching || _host.Chat is not CodexAppServerBackend) return;
        if (SelectedCaptureSource is not { Kind: CaptureKind.Window } source ||
            _host.Platform.Capture is not IWindowCapture capture || !capture.Available(source))
        {
            WatchStatus = T("Choose an available window in the screenshot picker below.");
            return;
        }
        if (string.IsNullOrWhiteSpace(WatchGoal))
        {
            WatchStatus = T("Enter what Codex should watch for.");
            return;
        }
        if (_watchSource != null && _watchSource.Handle != source.Handle) StopWatching();
        DismissAlert();
        _host.RefreshChatSettings();
        if (_host.PromptSyncFailed)
        {
            WatchStatus = T("Could not sync the prompt. Check the LiveAI project’s AGENTS.md file.");
            return;
        }
        _watchSource = source;
        _run ??= new ObservationRun((int)WatchBudget);
        Paused = false;
        Watching = true;
        WatchAlert = "";
        CompanionOpen = false;
        _watch = new CancellationTokenSource(TimeSpan.FromHours(1));
        _ = WatchLoopAsync(source, capture, _run, _watch);
    }

    private async Task<WindowFrame> ReadWindowAsync(IWindowCapture capture, CaptureSource source, CancellationToken token)
    {
        // PrintWindow can block in another process. Keep at most one such call outstanding.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        await _captureGate.WaitAsync(timeout.Token);
        var read = Task.Run(() =>
        {
            try { return capture.CaptureIsolated(source); }
            finally { _captureGate.Release(); }
        });
        var result = await read.WaitAsync(timeout.Token);
        if (result.Png.Length > 12_000_000 || !capture.Available(source))
            throw new InvalidOperationException("Unusable window frame");
        return result;
    }

    private async Task WatchLoopAsync(CaptureSource source, IWindowCapture capture, ObservationRun run,
        CancellationTokenSource lifetime)
    {
        var observer = new CodexObserver(_host.Workspace.Folder, _host.Platform.Desktop.FindBundledCodex);
        var token = lifetime.Token;
        var ending = T("Check limit reached. Observation stopped.");
        try
        {
            while (run.Remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                WatchStatus = T("Watching {0} · {1} checks left", source.Title, run.Remaining);
                await Task.Delay(1250, token);
                if (!capture.Available(source)) throw new InvalidOperationException("Window unavailable");
                if (IsBusy || IsDictating || ComposerText.Length > 0) continue;
                using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                _check = check;
                _manualInterrupt = false;
                try
                {
                    var frame = await ReadWindowAsync(capture, source, check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (!run.ShouldCheck(frame.Sample)) continue;
                    var instructions = Settings.Instructions;
                    var input = new Observation(WatchGoal.Trim(), instructions, run.PreviousAlert, frame);
                    WatchStatus = T("Checking {0} · {1} checks left", source.Title, run.Remaining);
                    check.CancelAfter(TimeSpan.FromSeconds(25));
                    var message = await Task.Run(() => observer.CheckAsync(input, check.Token), check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (message == null || IsBusy || IsDictating || ComposerText.Length > 0) continue;
                    var current = await ReadWindowAsync(capture, source, check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (instructions != Settings.Instructions || IsBusy || IsDictating || ComposerText.Length > 0 ||
                        !run.ShouldNotify(message, current.Sample)) continue;
                    WatchAlert = message;
                    RevealRequested?.Invoke();
                    if (SpeakAlerts && _host.UsesLocalVoice && !_host.Voice.IsPlaying)
                    {
                        _speakingAlert = true;
                        _host.Voice.Announce(message);
                    }
                }
                catch (OperationCanceledException) when (_manualInterrupt && !token.IsCancellationRequested)
                {
                    // A user turn preempts the observer and its private app-server process.
                    await Task.Run(async () => await observer.DisposeAsync());
                }
                finally { if (_check == check) _check = null; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ending = T("Observation expired.");
        }
        catch (Exception error)
        {
            Log.Warning($"Observation stopped ({error.GetType().Name}).");
            ending = T("Observation stopped. Check the selected window and Codex connection.");
        }
        finally
        {
            if (_watch == lifetime)
            {
                Watching = false;
                _watch = null;
                _watchSource = null;
                _run = null;
                WatchStatus = ending;
                CompanionOpen = true;
            }
            lifetime.Cancel();
            lifetime.Dispose();
            await Task.Run(async () => await observer.DisposeAsync());
        }
    }
}
