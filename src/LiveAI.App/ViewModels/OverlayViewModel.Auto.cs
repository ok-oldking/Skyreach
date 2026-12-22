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
    public bool IsAutoScreenshot => SelectedCaptureSource?.Key == AutoKey;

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
        _restoringPin = true;
        PinSources.Clear();
        PinSources.Add(NoPinSource());
        foreach (var window in sources.Where(s => s.Kind == CaptureKind.Window)) PinSources.Add(window);
        var pinned = Settings.AutoPinnedWindow;
        var shown = PinSources.FirstOrDefault(s => pinned.Length > 0 && s.Key == pinned);
        if (shown == null && pinned.Length > 0)
        {
            // Closed for now. The pin stays, and it is taken again once the window is open.
            shown = new CaptureSource(pinned, CaptureKind.Window, Settings.AutoPinnedTitle, 0, T("Not open"));
            PinSources.Add(shown);
        }
        SelectedPin = shown ?? PinSources[0];
        _restoringPin = false;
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
