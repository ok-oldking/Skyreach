using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// Watches the window the user is in, or one the agent chose for them, and offers short hints between messages. The user asks for it in chat, by voice or by
/// typing, and changes or stops it in the same way. Turn off on the overlay always stops it.
/// </summary>
public sealed partial class OverlayViewModel
{
    private const string GeneralGoal = "Offer a hint when something on screen clearly matters to the user right now: a mistake about to "
        + "happen, a risk, a missed opportunity, something they are waiting for, or the next step of what they are discussing.";
    private static readonly TimeSpan HintLifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MissingWindowLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(2);
    internal int CheckBudget = ObservationRun.MaxChecks;
    internal Func<TimeSpan> IdleTime;

    private DateTime _lastHint;

    [ObservableProperty] private bool _watching;
    private static string TipWithKey(string tip, string key) => key.Length > 0 ? $"{tip} ({HotkeyLabel.Of(key)})" : tip;
    [ObservableProperty] private string _watchStatus = "";
    [ObservableProperty] private string _watchAlert = "";
    private sealed record Hint(string Text, DateTime Time) { public bool Dismissed { get; set; } }
    private readonly List<Hint> _hints = [];
    private string _focus = "";
    // Read on the MCP server's thread.
    private volatile string _proactiveState = "{}";
    private DateTime _announceUntil;
    private bool _speakingAlert;
    private bool _manualInterrupt;
    private CaptureSource? _watchSource;
    /// <summary>How well the watched window can be seen now.</summary>
    private enum WatchView { Live, Covered, Missing, Away }
    private WatchView _watchView;
    private ObservationRun? _run;
    private CancellationTokenSource? _watch;
    private CancellationTokenSource? _check;
    private readonly SemaphoreSlim _captureGate = new(1);

    private void UpdateProactiveState() => _proactiveState = JsonSerializer.Serialize(new
    {
        on = Watching, window = _watchSource?.Title ?? "", window_id = _watchSource?.Handle.ToString() ?? "",
        note = !Watching ? "" : _watchView switch
        {
            WatchView.Covered => "The window is completely covered, and its app stops drawing then. The picture can be out of date until a part of it is visible.",
            WatchView.Missing => "The window is minimized, hidden or closed. Nothing is checked until it is back.",
            WatchView.Away => "Nothing is checked until the user is back at the PC.",
            _ => ""
        },
        focus = _focus,
        recent_hints = _hints.Select(h => new { text = h.Text, time = h.Time.ToString("HH:mm"), dismissed = h.Dismissed })
    });

    internal void OnProactiveRequested(string tool, string text)
    {
        switch (tool)
        {
            case "start_proactive": StartProactive(WatchRequest.Parse(text)); break;
            case "stop_proactive": TurnOffWatching(); break;
        }
    }

    /// <summary>Show a change on the overlay for a moment, even when only the pet is visible.</summary>
    private void AnnounceProactive(string message, bool error = false)
    {
        _announceUntil = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        RevealRequested?.Invoke();
        if (error) ShowError(message, 6_000);
        else SetStatus(message);
    }

    [RelayCommand]
    private void TurnOffWatching()
    {
        if (!Watching) return;
        StopWatching();
        AnnounceProactive(T("Watching is off"));
    }

    /// <summary>Leaves the words in the message box alone. The user can type while this is being sent. Only free mic takes along what was pasted.</summary>
    internal async Task SendKeepingDraftAsync(string text, byte[]? audio = null, bool freeMic = false, string? heard = null,
        string? snapshots = null, string? transcript = null, DateTimeOffset? submitted = null)
    {
        await SendAsync(text, fromDictation: true, audio, freeMic, keepDraft: true, heard, snapshots, transcript, submitted);
    }

    private void NoWindow()
    {
        Log.Warning("Found no window to watch.");
        AnnounceProactive(T("Switch to the window you want help with, then ask {0} again.", _host.ChatName), error: true);
    }

    private void ShowWatchView(CaptureSource source, WatchView view)
    {
        if (_watchView == view) return;
        _watchView = view;
        WatchStatus = view switch
        {
            WatchView.Covered => T("Watching · {0} · completely covered, may be out of date", source.Title),
            WatchView.Missing => T("Watching · {0} · waiting for the window", source.Title),
            WatchView.Away => T("Watching · waiting for you to come back"),
            _ => T("Watching · {0}", source.Title)
        };
        UpdateProactiveState();
    }

    private void PauseObservation()
    {
        _manualInterrupt = true;
        _check?.Cancel();
    }

    private void InterruptObservation()
    {
        PauseObservation();
        ClearAlert();
    }

    [RelayCommand]
    private void DismissAlert()
    {
        // The observer avoids hints like the ones the user closed.
        if (_hints.LastOrDefault(h => h.Text == WatchAlert) is { } hint) hint.Dismissed = true;
        ClearAlert();
        UpdateProactiveState();
    }

    private void ClearAlert()
    {
        WatchAlert = "";
        if (!_speakingAlert) return;
        _host.Voice.Stop();
        _speakingAlert = false;
        IsReading = false;
    }

    public void StopWatching()
    {
        var active = _watch;
        if (active != null) Log.Info($"Watching off checks={CheckBudget - (_run?.Remaining ?? CheckBudget)}");
        _watch = null;
        active?.Cancel();
        InterruptObservation();
        Watching = false;
        _run = null;
        _watchSource = null;
        _focus = WatchStatus = "";
        UpdateProactiveState();
    }

    /// <summary>The window the user is in, or was in before clicking the overlay. Never a whole display.</summary>
    private CaptureSource? CurrentWindow()
    {
        try
        {
            var own = OwnWindows();
            if (_host.Platform.Capture.ForegroundSource(own) is { Kind: CaptureKind.Window } front) return front;
            var last = _host.Platform.Desktop.RememberedWindow;
            if (last != 0 && _host.Platform.Capture.ListSources(own).FirstOrDefault(s => s.Kind == CaptureKind.Window && s.Handle == last) is { } used)
                return used;
        }
        catch (Exception error) { Log.Warning($"Could not find the current window ({error.GetType().Name})."); }
        return null;
    }

    internal void StartProactive(string focus) => StartProactive(new WatchRequest(focus));

    internal void StartProactive(WatchRequest request)
    {
        if (_host.Chat is not IProactiveChat chat) return;
        var capture = _host.Platform.Capture as IWindowCapture;
        var focus = request.Focus;
        CaptureSource? chosen = null;
        if (request.Window.Length > 0 && (chosen = capture?.FindWindow(request.Window).Source) == null)
        {
            // The agent was told when it asked, so the window went away since. Never watch another one instead.
            Log.Warning("The chosen window to watch is not available.");
            AnnounceProactive(T("The window to watch is not available. Ask {0} again.", _host.ChatName), error: true);
            return;
        }
        if (Watching && chosen != null && chosen.Handle != _watchSource?.Handle) StopWatching();
        if (Watching)
        {
            _focus = focus;
            _run?.Refocus();
            Log.Info("Proactive focus changed.");
            if (_host.DeveloperMode) Log.Info($"Proactive focus: {focus}");
            UpdateProactiveState();
            return;
        }
        var source = chosen ?? CurrentWindow();
        if (source == null || capture?.Available(source) != true)
        {
            NoWindow();
            return;
        }
        _host.RefreshChatSettings();
        ClearAlert();
        _focus = focus;
        _watchSource = source;
        _watchView = WatchView.Live;
        _run = new ObservationRun(CheckBudget);
        _lastHint = DateTime.UtcNow;
        Watching = true;
        WatchStatus = T("Watching · {0}", source.Title);
        ClosePanels();
        _watch = new CancellationTokenSource(TimeSpan.FromHours(1));
        UpdateProactiveState();
        AnnounceProactive(T("Watching is on. Click Turn off or ask {0} to stop.", _host.ChatName));
        // The window title can be private. The program name is enough here.
        Log.Info($"Watching on program={source.Key} chosen={chosen != null} focus={focus.Length > 0} budget={CheckBudget}");
        if (_host.DeveloperMode) Log.Info($"Proactive focus: {focus}");
        _ = WatchLoopAsync(chat.CreateObserver(_host.Workspace.Folder), source, capture, _run, _watch);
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

    /// <summary>The latest exchange, so hints fit what the user is talking about.</summary>
    private string RecentConversation()
    {
        static string Short(string text) => text.Length <= 400 ? text : text[..400] + "…";
        string Author(ChatMessage message) => message.IsUser ? "User: " : message.IsReport ? "Skyreach task notification: " : _host.ChatName + ": ";
        return string.Join("\n", History.Where(m => !m.IsDivider).TakeLast(4).Select(m => Author(m) + Short(m.Text))
            .Append(Prompt.Length > 0 ? (PromptIsReport ? "Skyreach task notification: " : "User: ") + Short(Prompt) : "")
            .Append(ReplyText.Length > 0 ? _host.ChatName + ": " + Short(ReplyText) : "").Where(l => l.Length > 0));
    }

    internal void ShowHint(string message)
    {
        _hints.Add(new Hint(message, DateTime.Now));
        _lastHint = DateTime.UtcNow;
        if (_hints.Count > 8) _hints.RemoveAt(0);
        UpdateProactiveState();
        WatchAlert = message;
        RevealRequested?.Invoke();
        if (!_host.Voice.IsPlaying)
        {
            _speakingAlert = _host.PlayingBackend == "codex" || _host.UsesLocalVoice;
            if (_host.PlayingBackend == "codex") _speakingAlert = _host.Voice.ReadCodexHint(message);
            else if (_speakingAlert) _host.Voice.Announce(message);
        }
        ExpireHint(message);
    }

    private void ExpireHint(string message) => DispatcherTimer.RunOnce(() =>
    {
        if (WatchAlert != message) return;
        if (_speakingAlert) ExpireHint(message);
        else WatchAlert = "";
    }, HintLifetime);

    private async Task WatchLoopAsync(IWindowObserver observer, CaptureSource source, IWindowCapture capture, ObservationRun run,
        CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        var ending = T("Watching has ended. Ask {0} to watch again to continue.", _host.ChatName);
        DateTime? missing = null;
        var away = false;
        try
        {
            while (run.Remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(1250, token);
                // A minimized game comes back. A closed window does not.
                if (!capture.Available(source))
                {
                    missing ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - missing > MissingWindowLimit) throw new InvalidOperationException("Window unavailable");
                    ShowWatchView(source, WatchView.Missing);
                    continue;
                }
                missing = null;
                if (away != IdleTime() >= AwayAfter)
                {
                    away = !away;
                    Log.Info(away ? "Proactive checks paused: no input" : "Proactive checks resumed");
                }
                ShowWatchView(source, away ? WatchView.Away : capture.MayBeOutdated(source) ? WatchView.Covered : WatchView.Live);
                if (away) continue;
                if (IsBusy || UserIsTalking || ComposerText.Length > 0) continue;
                using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                _check = check;
                _manualInterrupt = false;
                try
                {
                    var frame = await ReadWindowAsync(capture, source, check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (!run.ShouldCheck(frame.Sample)) continue;
                    var instructions = _host.Guide.Compose();
                    var input = new Observation(_focus.Length > 0 ? _focus : GeneralGoal, instructions, run.PreviousAlert, frame,
                        "", RecentConversation(),
                        string.Join("\n", _hints.Select(h => (h.Dismissed ? "(dismissed) " : "") + h.Text)),
                        (int)(DateTime.UtcNow - _lastHint).TotalMinutes);
                    check.CancelAfter(TimeSpan.FromSeconds(25));
                    var started = DateTime.UtcNow;
                    string? message = null;
                    void Report(string outcome)
                    {
                        var seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1);
                        Log.Info($"Proactive check {CheckBudget - run.Remaining} {outcome} seconds={seconds} left={run.Remaining}");
                        if (!_host.DeveloperMode) return;
                        var details = new { outcome, message, reason = observer.LastReason, seconds, input.Goal, input.Notes, input.Conversation,
                            input.RecentHints, input.MinutesSinceLastHint };
                        _ = Task.Run(() => ProactiveTrace.Save(frame.Png, details));
                    }
                    try { message = await Task.Run(() => observer.CheckAsync(input, check.Token), check.Token); }
                    catch (Exception error)
                    {
                        Report(_manualInterrupt ? "stopped: the user is busy" : $"failed ({error.GetType().Name})");
                        throw;
                    }
                    check.Token.ThrowIfCancellationRequested();
                    if (_watchView == WatchView.Live) WatchStatus = T("Watching · {0} · checked {1}", source.Title, DateTime.Now.ToString("HH:mm:ss"));
                    if (message == null || IsBusy || UserIsTalking || ComposerText.Length > 0)
                    {
                        Report(message == null ? "nothing to say" : "hint dropped: the user is busy");
                        continue;
                    }
                    var current = await ReadWindowAsync(capture, source, check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (instructions != _host.Guide.Compose() || IsBusy || UserIsTalking || ComposerText.Length > 0)
                    {
                        Report("hint dropped: the user is busy");
                        continue;
                    }
                    if (!run.ShouldNotify(message, current.Sample))
                    {
                        Report("hint dropped: " + run.Rejection);
                        continue;
                    }
                    Report($"hint shown characters={message.Length}");
                    ShowHint(message);
                }
                catch (OperationCanceledException) when (_manualInterrupt && !token.IsCancellationRequested)
                {
                    // A user turn preempts the observer and its private app-server process.
                    await Task.Run(async () => await observer.DisposeAsync());
                }
                // It was minimized or closed while its picture was taken. The next round waits for it.
                catch (InvalidOperationException) when (!capture.Available(source)) { }
                finally { if (_check == check) _check = null; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning($"Observation stopped ({error.GetType().Name}).");
            ending = UserErrors.IsLimit(error.Message) ? T("Watching stopped. {0}", UserErrors.Explain(error.Message, AgentName)) : T("Watching stopped. Check the window and the {0} connection.", _host.ChatName);
        }
        finally
        {
            if (_watch == lifetime)
            {
                Watching = false;
                _watch = null;
                _watchSource = null;
                _run = null;
                _focus = WatchStatus = "";
                UpdateProactiveState();
                AnnounceProactive(ending);
            }
            lifetime.Cancel();
            lifetime.Dispose();
            await Task.Run(async () => await observer.DisposeAsync());
        }
    }
}
