using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

/// <summary>
/// Proactive mode: watches the window the user is in and offers short hints. One key, the eye button or a
/// request in chat turns it on and off. The key asks Codex what it can offer for this window, and the user picks.
/// Codex keeps notes on which hints the user wants, so there is nothing to set up.
/// </summary>
public sealed partial class OverlayViewModel
{
    private const string GeneralGoal = "Offer a hint when something on screen clearly matters to the user right now: a mistake about to "
        + "happen, a risk, a missed opportunity, something they are waiting for, or the next step of what they are discussing.";
    private static readonly TimeSpan HintLifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MissingWindowLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromMinutes(5);
    internal int CheckBudget = 60;
    internal Func<TimeSpan> IdleTime;

    public sealed record ProactiveChoice(string Label, IRelayCommand Pick);
    [ObservableProperty] private IReadOnlyList<ProactiveChoice> _proactiveChoices = [];
    // The window the user asked about, for when they pick a choice on the overlay.
    private (CaptureSource Source, DateTime Time)? _offer;
    private bool _asking;

    [ObservableProperty] private bool _companionOpen;
    [ObservableProperty] private bool _watching;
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
    private ObservationRun? _run;
    private CancellationTokenSource? _watch;
    private CancellationTokenSource? _check;
    private readonly SemaphoreSlim _captureGate = new(1);

    /// <summary>What Codex learned about useful hints. The user can read, edit or clear it.</summary>
    public string ProactiveNotes
    {
        get => Settings.ProactiveNotes;
        set
        {
            if (value.Trim() == Settings.ProactiveNotes) return;
            _host.Store.Update(s => s.ProactiveNotes = value);
            UpdateProactiveState();
        }
    }

    private void UpdateProactiveState() => _proactiveState = JsonSerializer.Serialize(new
    {
        on = Watching, window = _watchSource?.Title ?? "", focus = _focus, notes = Settings.ProactiveNotes, notes_enabled = Settings.LearnPreferences, toggle_key = Settings.HotkeyProactive,
        recent_hints = _hints.Select(h => new { text = h.Text, time = h.Time.ToString("HH:mm"), dismissed = h.Dismissed })
    });

    internal void OnProactiveRequested(string tool, string text)
    {
        switch (tool)
        {
            case "start_proactive": StartProactive(text); break;
            case "stop_proactive" when Watching: ToggleProactive(); break;
            case CodexPresentation.ChoicesTool: OfferChoices(CodexPresentation.Choices(text)); break;
            case CodexPresentation.NotesTool when Settings.LearnPreferences:
                ProactiveNotes = text.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : text;
                Log.Info($"Proactive notes updated characters={Settings.ProactiveNotes.Length}");
                break;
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
    private void ToggleProactive()
    {
        if (Watching)
        {
            StopWatching();
            AnnounceProactive(T("Proactive mode is off"));
        }
        else if (ProactiveChoices.Count > 0 || (_asking && IsReplyPending))
        {
            if (_asking && IsReplyPending) InterruptReply();
            ClearOffer();
            AnnounceProactive(T("Proactive mode is off"));
        }
        else _ = AskProactiveAsync();
    }

    /// <summary>Show Codex the window and let it say what it can offer. Watching starts once the user picks.</summary>
    internal async Task AskProactiveAsync()
    {
        if (_host.Chat is not CodexAppServerBackend || IsDictating) return;
        // Other chats have no LiveAI tools, so they cannot offer choices.
        if (Session is not { IsManaged: true })
        {
            StartProactive("");
            return;
        }
        if (IsReplyPending)
        {
            AnnounceProactive(T("Wait for the reply to finish, then turn on proactive mode."), error: true);
            return;
        }
        if (CurrentWindow() is not { } source)
        {
            NoWindow();
            return;
        }
        _offer = (source, DateTime.UtcNow);
        AnnounceProactive(T("Asking Codex what it can do here…"));
        byte[] screenshot;
        try { screenshot = await CaptureAsync(source) ?? throw new InvalidOperationException("No picture"); }
        catch (Exception error)
        {
            Log.Warning($"Proactive screenshot failed ({error.GetType().Name}).");
            ClearOffer();
            AnnounceProactive(T("Could not capture screenshot: {0}", error.Message), error: true);
            return;
        }
        if (Watching || IsReplyPending || IsDictating) return;
        Log.Info($"Proactive mode asked for choices program={source.Key}");
        await SendKeepingDraftAsync(T("Turn on proactive mode. What can you help me with here? Give me some choices."), screenshot);
        _asking = IsReplyPending;
    }

    private async Task SendKeepingDraftAsync(string text, byte[]? screenshot = null)
    {
        var draft = ComposerText;
        await SendAsync(text, fromDictation: true, screenshot ?? []);
        ComposerText = draft;
    }

    private void OfferChoices(string[] choices)
    {
        if (choices.Length == 0) return;
        _asking = false;
        ProactiveChoices = choices.Select((choice, i) => new ProactiveChoice($"{i + 1}. {choice}", new RelayCommand(() =>
        {
            ProactiveChoices = [];
            _ = SendKeepingDraftAsync(choice);
        }))).ToArray();
        var shown = ProactiveChoices;
        _announceUntil = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        RevealRequested?.Invoke();
        DispatcherTimer.RunOnce(() => { if (ProactiveChoices == shown) ProactiveChoices = []; }, OfferLifetime);
    }

    [RelayCommand]
    private void ClearOffer()
    {
        ProactiveChoices = [];
        _offer = null;
        _asking = false;
        _announceUntil = default;
    }

    private void NoWindow()
    {
        Log.Warning("Proactive mode found no window to watch.");
        AnnounceProactive(T("Switch to the window you want help with, then turn on proactive mode."), error: true);
    }

    private void InterruptObservation()
    {
        _manualInterrupt = true;
        _check?.Cancel();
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

    [RelayCommand]
    public void StopWatching()
    {
        var active = _watch;
        if (active != null) Log.Info($"Proactive mode off checks={CheckBudget - (_run?.Remaining ?? CheckBudget)}");
        _watch = null;
        active?.Cancel();
        InterruptObservation();
        Watching = false;
        _run = null;
        _watchSource = null;
        _focus = WatchStatus = "";
        ClearOffer();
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
        return SelectedCaptureSource is { Kind: CaptureKind.Window } chosen ? chosen : null;
    }

    internal void StartProactive(string focus)
    {
        if (_host.Chat is not CodexAppServerBackend) return;
        if (Watching)
        {
            _focus = focus;
            _run?.Refocus();
            UpdateProactiveState();
            return;
        }
        var capture = _host.Platform.Capture as IWindowCapture;
        var source = _offer is { } offer && DateTime.UtcNow - offer.Time < OfferLifetime && capture?.Available(offer.Source) == true
            ? offer.Source : CurrentWindow();
        ClearOffer();
        if (source == null || capture?.Available(source) != true)
        {
            NoWindow();
            return;
        }
        _host.RefreshChatSettings();
        if (_host.PromptSyncFailed)
        {
            AnnounceProactive(T("Could not sync the prompt. Check the LiveAI project’s AGENTS.md file."), error: true);
            return;
        }
        ClearAlert();
        _focus = focus;
        _watchSource = source;
        _run = new ObservationRun(CheckBudget);
        Watching = true;
        WatchStatus = T("Proactive · {0}", source.Title);
        CompanionOpen = false;
        _watch = new CancellationTokenSource(TimeSpan.FromHours(1));
        UpdateProactiveState();
        AnnounceProactive(T("Proactive mode is on. {0} turns it off.", Settings.HotkeyProactive.Length > 0 ? Settings.HotkeyProactive : T("The eye button")));
        // The window title can be private. The program name is enough here.
        Log.Info($"Proactive mode on program={source.Key} focus={focus.Length > 0} budget={CheckBudget}");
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

    /// <summary>The latest exchange, so hints fit what the user is talking about.</summary>
    private string RecentConversation()
    {
        static string Short(string text) => text.Length <= 400 ? text : text[..400] + "…";
        return string.Join("\n", History.TakeLast(4).Select(m => (m.IsUser ? "User: " : "Codex: ") + Short(m.Text))
            .Append(Prompt.Length > 0 ? "User: " + Short(Prompt) : "")
            .Append(ReplyText.Length > 0 ? "Codex: " + Short(ReplyText) : "").Where(l => l.Length > 0));
    }

    internal void ShowHint(string message)
    {
        _hints.Add(new Hint(message, DateTime.Now));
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

    private async Task WatchLoopAsync(CaptureSource source, IWindowCapture capture, ObservationRun run,
        CancellationTokenSource lifetime)
    {
        var observer = new CodexObserver(_host.Workspace.Folder, _host.Platform.Desktop.FindBundledCodex);
        var token = lifetime.Token;
        var ending = T("Proactive mode is off. Turn it on again to continue.");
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
                    continue;
                }
                missing = null;
                if (away != IdleTime() >= AwayAfter)
                {
                    away = !away;
                    WatchStatus = away ? T("Proactive · waiting for you to come back") : T("Proactive · {0}", source.Title);
                    Log.Info(away ? "Proactive checks paused: no input" : "Proactive checks resumed");
                }
                if (away) continue;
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
                    var input = new Observation(_focus.Length > 0 ? _focus : GeneralGoal, instructions, run.PreviousAlert, frame,
                        Settings.LearnPreferences ? Settings.ProactiveNotes : "", RecentConversation(),
                        string.Join("\n", _hints.Select(h => (h.Dismissed ? "(dismissed) " : "") + h.Text)));
                    check.CancelAfter(TimeSpan.FromSeconds(25));
                    var started = DateTime.UtcNow;
                    var message = await Task.Run(() => observer.CheckAsync(input, check.Token), check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    void Report(string outcome) => Log.Info($"Proactive check {CheckBudget - run.Remaining} {outcome} " +
                        $"seconds={(DateTime.UtcNow - started).TotalSeconds:F1} left={run.Remaining}");
                    WatchStatus = T("Proactive · {0} · checked {1}", source.Title, DateTime.Now.ToString("HH:mm:ss"));
                    if (message == null || IsBusy || IsDictating || ComposerText.Length > 0)
                    {
                        Report(message == null ? "nothing to say" : "hint dropped: the user is busy");
                        continue;
                    }
                    var current = await ReadWindowAsync(capture, source, check.Token);
                    check.Token.ThrowIfCancellationRequested();
                    if (instructions != Settings.Instructions || IsBusy || IsDictating || ComposerText.Length > 0)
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
                finally { if (_check == check) _check = null; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning($"Observation stopped ({error.GetType().Name}).");
            ending = T("Proactive mode stopped. Check the window and the Codex connection.");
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
