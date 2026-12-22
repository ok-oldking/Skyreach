using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

/// <summary>
/// Auto screenshot mode: messages go without pictures, but while the user speaks LiveAI keeps pictures of the window in
/// front, the pinned window and the screen. Codex takes the ones it needs through LiveAI's tools.
/// </summary>
public sealed partial class OverlayViewModel
{
    internal const string AutoKey = "auto";
    private const string NoPinKey = "";

    private static CaptureSource AutoSource() => new(AutoKey, CaptureKind.Display, T("Auto"), 0, T("Codex looks at the screen when it needs to"));
    private static CaptureSource NoPinSource() => new(NoPinKey, CaptureKind.Window, T("No pinned window"), 0);

    /// <summary>The pictures of Auto mode, which LiveAI's chat reads through its tools.</summary>
    internal SpeechSnapshots Snapshots { get; }

    /// <summary>True while Auto is picked. Read on other threads too.</summary>
    public bool IsAutoScreenshot => _isAuto;
    private volatile bool _isAuto;

    /// <summary>Follows the picker once a change is complete, never in the middle of a refresh.</summary>
    private void ShowAutoState()
    {
        var auto = SelectedCaptureSource?.Key == AutoKey;
        if (auto == _isAuto) return;
        _isAuto = auto;
        OnPropertyChanged(nameof(IsAutoScreenshot));
    }

    /// <summary>Make <paramref name="list"/> equal to <paramref name="wanted"/> without clearing it, so entries that stay keep their selection.</summary>
    private static void Sync(ObservableCollection<CaptureSource> list, IReadOnlyList<CaptureSource> wanted)
    {
        for (var i = list.Count - 1; i >= 0; i--)
            if (!wanted.Contains(list[i])) list.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = list.IndexOf(wanted[i]);
            if (at == i) continue;
            if (at >= 0) list.Move(at, i);
            else list.Insert(i, wanted[i]);
        }
        while (list.Count > wanted.Count) list.RemoveAt(list.Count - 1);
    }

    /// <summary>Called when the pin picker opens. Refreshes only its own list.</summary>
    public void RefreshPinSources()
    {
        if (_refreshingSources) return;
        _refreshingSources = true;
        try
        {
            IReadOnlyList<CaptureSource> sources;
            try { sources = _host.Platform.Capture.ListSources(OwnWindows()); }
            catch (Exception error)
            {
                Log.Error("Could not list windows to pin", error);
                return;
            }
            RefreshPinSources(sources);
        }
        finally { _refreshingSources = false; }
    }

    /// <summary>A window that Auto also takes while the user speaks, whether it is in front or not.</summary>
    public ObservableCollection<CaptureSource> PinSources { get; } = [];
    [ObservableProperty] private CaptureSource? _selectedPin;
    private bool _restoringPin;

    partial void OnSelectedPinChanged(CaptureSource? value)
    {
        if (value is null || _restoringPin) return;
        _host.Store.Update(s => (s.AutoPinnedWindow, s.AutoPinnedTitle) = value.Key == NoPinKey ? ("", "") : (value.Key, value.Title));
    }

    private void RefreshPinSources(IReadOnlyList<CaptureSource> sources)
    {
        var pinned = Settings.AutoPinnedWindow;
        List<CaptureSource> wanted = [NoPinSource(), .. sources.Where(s => s.Kind == CaptureKind.Window)];
        var shown = wanted.FirstOrDefault(s => pinned.Length > 0 && s.Key == pinned);
        if (shown == null && pinned.Length > 0)
        {
            // Closed for now. The pin stays, and it is taken again once the window is open.
            shown = new CaptureSource(pinned, CaptureKind.Window, Settings.AutoPinnedTitle, 0, T("Not open"));
            wanted.Add(shown);
        }
        _restoringPin = true;
        try
        {
            Sync(PinSources, wanted);
            if (SelectedPin != (shown ?? PinSources[0])) SelectedPin = shown ?? PinSources[0];
        }
        finally { _restoringPin = false; }
    }

    // The utterance of the hold-to-talk recording, while it lasts.
    private int? _dictationUtterance;

    private int? BeginSnapshots()
    {
        if (!IsAutoScreenshot) return null;
        var utterance = Snapshots.Begin();
        Log.Info($"Auto screenshots started for utterance {utterance}");
        return utterance;
    }

    private void EndSnapshots(int? utterance)
    {
        if (utterance is { } id) Snapshots.End(id);
    }

    private string? SnapshotNote(int? utterance) => utterance is { } id && Snapshots.Of(id).Count > 0 ? Snapshots.Note(id) : null;

    /// <summary>The app's half of <see cref="SpeechSnapshots"/>. Called on worker threads.</summary>
    private sealed class AutoCamera(OverlayViewModel vm) : ISnapshotCamera
    {
        private IScreenCapture Capture => vm._host.Platform.Capture;

        public bool Enabled => vm.IsAutoScreenshot;

        private IReadOnlySet<nint> Own() => Dispatcher.UIThread.CheckAccess() ? vm.OwnWindows()
            : Dispatcher.UIThread.InvokeAsync(() => vm.OwnWindows()).GetAwaiter().GetResult();

        public CaptureSource? Foreground() => Capture.ForegroundSource(Own()) is { Kind: CaptureKind.Window } front ? front : null;

        public CaptureSource? Pinned()
        {
            var key = vm.Settings.AutoPinnedWindow;
            return key.Length == 0 ? null : Capture.ListSources(Own()).FirstOrDefault(s => s.Kind == CaptureKind.Window && s.Key == key);
        }

        public string? MissingPin() => vm.Settings.AutoPinnedWindow.Length == 0 ? null : vm.Settings.AutoPinnedTitle;

        public IReadOnlyList<CaptureSource> Sources() => Capture.ListSources(Own());

        public async Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token)
        {
            var cursor = vm.Settings.CaptureCursor;
            var own = Own();
            var desktop = vm._host.Platform.Desktop;
            // LiveAI's windows are hidden from the pictures only for this moment.
            foreach (var window in own) desktop.ExcludeFromCapture(window, true);
            try
            {
                await Task.Delay(50, token);
                return await Task.Run(() => sources.Select(source =>
                {
                    try { return Capture.CaptureSnapshot(source, cursor); }
                    catch (Exception error)
                    {
                        Log.Warning($"Auto screenshot of a {source.Kind} failed ({error.GetType().Name}).");
                        return null;
                    }
                }).ToArray(), token);
            }
            finally
            {
                foreach (var window in own) desktop.ExcludeFromCapture(window, false);
            }
        }
    }
}
