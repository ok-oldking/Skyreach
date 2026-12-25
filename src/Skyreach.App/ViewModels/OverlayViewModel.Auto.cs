using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// Automatic screenshots: messages go without pictures, but while the user speaks Skyreach keeps pictures of the window the
/// user is in and of each screen. Codex takes the ones it needs through Skyreach's tools. One switch turns it on or off.
/// </summary>
public sealed partial class OverlayViewModel
{
    /// <summary>The pictures taken while the user speaks, which Skyreach's chat reads through its tools.</summary>
    internal SpeechSnapshots Snapshots { get; }

    /// <summary>The switch in the overlay. On by default; the choice is saved. Read on other threads too.</summary>
    public bool AutoScreenshots
    {
        get => Settings.AutoScreenshots;
        set
        {
            if (value == Settings.AutoScreenshots) return;
            _host.Store.Update(s => s.AutoScreenshots = value);
            // Off means no pictures at all: speech that is going on stops taking them, and those kept are gone.
            if (!value) Snapshots.Clear();
            Log.Info(value ? "Automatic screenshots on" : "Automatic screenshots off");
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoScreenshotsTip));
        }
    }

    public string AutoScreenshotsTip => AutoScreenshots
        ? T("Automatic screenshots are on: while you speak, Skyreach keeps pictures that {0} can look at when it needs them. Nothing is attached to your messages. Click to turn them off.", AgentName)
        : T("Automatic screenshots are off: Skyreach takes no pictures. Click to turn them on.");

    // The utterance of the hold-to-talk recording, while it lasts.
    private int? _dictationUtterance;

    private int? BeginSnapshots()
    {
        if (!AutoScreenshots || !HasAutoScreenshots) return null;
        var utterance = Snapshots.Begin();
        Log.Info($"Automatic screenshots started for utterance {utterance}");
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

        public bool Enabled => vm.AutoScreenshots;

        private IReadOnlySet<nint> Own() => Dispatcher.UIThread.CheckAccess() ? vm.OwnWindows()
            : Dispatcher.UIThread.InvokeAsync(() => vm.OwnWindows()).GetAwaiter().GetResult();

        /// <summary>The window in front. When that is Skyreach's own, the window the user was in before it.</summary>
        public CaptureSource? Foreground()
        {
            var own = Own();
            if (Capture.ForegroundSource(own) is { Kind: CaptureKind.Window } front) return front;
            var last = vm._host.Platform.Desktop.RememberedWindow;
            return last == 0 ? null : Capture.ListSources(own).FirstOrDefault(s => s.Kind == CaptureKind.Window && s.Handle == last);
        }

        public byte[] Compact(byte[] webp) => CompactPicture.Of(webp);

        public IReadOnlyList<CaptureSource> Sources() => Capture.ListSources(Own());

        public async Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token)
        {
            var cursor = vm.Settings.CaptureCursor;
            var own = Own();
            var desktop = vm._host.Platform.Desktop;
            // Skyreach's windows are hidden from the pictures only for this moment.
            foreach (var window in own) desktop.ExcludeFromCapture(window, true);
            try
            {
                await Task.Delay(50, token);
                return await Task.Run(() => sources.Select(source =>
                {
                    try { return Capture.CaptureSnapshot(source, cursor); }
                    catch (Exception error)
                    {
                        Log.Warning($"Automatic screenshot of a {source.Kind} failed ({error.GetType().Name}).");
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
