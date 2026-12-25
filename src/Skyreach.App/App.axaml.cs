using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App;

public partial class App : Application
{
    private AppHost? _host;
    private OverlayViewModel? _overlayViewModel;
    private OverlayWindow? _overlay;
    private SettingsWindow? _settings;
    private SetupWindow? _setup;
    private TrayIcon? _tray;
    private bool _exiting;
    private DailyRefresh? _refresh;
    private Avalonia.Threading.DispatcherTimer? _refreshTimer;

    /// <summary>Let tools/refresh-daily.ps1 replace this copy, but only while nothing is going on.</summary>
    private void ListenForDailyRefresh()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(AppContext.BaseDirectory, "BUILD.txt"))) return;
        try { _refresh = new DailyRefresh(Environment.ProcessId, () => _setup is null && _overlayViewModel?.IsIdle == true); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Log.Warning($"Could not listen for a daily refresh ({error.Message})");
            return;
        }
        _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) =>
        {
            // Nothing can start between the check and the exit, because both run here on the UI thread.
            if (_exiting || !_refresh.TryAccept()) return;
            Log.Info("Closing for a daily refresh");
            Exit();
        };
        _refreshTimer.Start();
    }

    /// <summary>Set by Program before start; chosen per operating system.</summary>
    public static Func<PlatformServices> PlatformFactory { get; set; } = () => throw new PlatformNotSupportedException();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var store = new SettingsStore();
            _host = new AppHost(PlatformFactory(), store);
            _overlayViewModel = new OverlayViewModel(_host);
            _overlay = new OverlayWindow(_host, _overlayViewModel);
            _overlayViewModel.SettingsRequested += () => OpenSettings();
            _overlayViewModel.CloseRequested += OnCloseRequested;
            _overlayViewModel.ExitRequested += Exit;
            _overlayViewModel.RestartRequested += () =>
            {
                if (_exiting) return;
                Log.Info("Restarting");
                store.SaveNow();
                AppRestart.StartNext();
                Exit();
            };
            CreateTray();
            Instance.LanguageChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateTrayMenu);

            var args = desktop.Args ?? [];
            var snapshotIndex = Array.IndexOf(args, "--snapshot");
            if (snapshotIndex >= 0 && snapshotIndex + 1 < args.Length)
            {
                // Render off-screen, so nothing covers the user's apps.
                _overlay.KeepPosition = true;
                _overlay.Position = new PixelPoint(-30000, -30000);
                _overlay.Show();
                _overlayViewModel.LoadDemo();
                var folder = Path.GetFullPath(args[snapshotIndex + 1]);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = Snapshots.RenderAsync(folder, _overlay,
                    () => { OpenSettings(offscreen: true); return _settings!; }, () => new SetupViewModel(_host, _overlayViewModel), exitAfter: !args.Contains("--keep"), Exit));
                base.OnFrameworkInitializationCompleted();
                return;
            }
            ListenForDailyRefresh();
            ManagedWorkspace.ReplaceCopies(store);
            var minimized = args.Contains("--minimized");
            var demo = args.Contains("--demo");
            _overlayViewModel.ReviewsGuide = !demo;
            if (!demo && !store.Settings.SetupCompleted)
            {
                // The wizard starts the rest once the user agreed to it.
                _overlay.IsHeld = true;
                OpenSetup();
            }
            else
            {
                if (!minimized || !store.Settings.AutoHide) _overlay.Show();
                if (demo) _overlayViewModel.LoadDemo();
                else _overlayViewModel.Start();
            }
            desktop.ShutdownRequested += (_, e) =>
            {
                if (!_exiting) { e.Cancel = true; Exit(); }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTray()
    {
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Skyreach/Assets/skyreach.ico"))),
            ToolTipText = "Skyreach",
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => ShowOverlay();
        UpdateTrayMenu();
        TrayIcon.SetIcons(this, [_tray]);
    }

    private void UpdateTrayMenu()
    {
        if (_tray is null) return;
        var menu = new NativeMenu();
        void Add(string header, Action action)
        {
            var item = new NativeMenuItem(T(header));
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Show Skyreach", ShowOverlay);
        Add("Settings", () => OpenSettings());
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("Exit", () => _ = CloseAsync("quit"));
        _tray.Menu = menu;
    }

    /// <summary>The overlay's close button hides to the tray or quits, as chosen once or in Settings.</summary>
    private void OnCloseRequested()
    {
        if (_host is not null) _ = CloseAsync(_host.Settings.CloseAction);
    }

    private bool _choosingClose;

    private async Task CloseAsync(string action)
    {
        if (_host is null || _overlay is null || _exiting || _choosingClose) return;
        // Only the tray can ask before the first setup is done, and there is no overlay for a question yet.
        if (_overlay.IsHeld) { Exit(); return; }
        var working = action != "hide" && _overlay.DataContext is OverlayViewModel { QuittingStopsTask: true };
        // Quitting from the tray or without a question also ends these.
        var asks = action == "ask";
        var schedules = action != "hide" && !working && (asks || !_host.Settings.QuitWithSchedules) && _host.Settings.AgentTasks ? _host.Agents.Schedules.All.Count(s => !s.Paused) : 0;
        if (asks || working || schedules > 0)
        {
            // The tray can ask to quit while the overlay is hidden, and a dialog needs a visible owner.
            _overlay.Reveal();
            _choosingClose = true;
            try
            {
                var choice = await new Views.CloseChoiceWindow(working, _host.ChatName, schedules, asks).ShowDialog<Views.CloseChoice?>(_overlay);
                if (choice is null) return;
                action = choice.Action;
                if (choice.Remember) _host.Store.Update(s =>
                {
                    if (asks) s.CloseAction = action;
                    // The user has read it, also in the question.
                    if (schedules > 0 && action == "quit") s.QuitWithSchedules = true;
                });
            }
            finally { _choosingClose = false; }
        }
        if (action == "quit") Exit();
        else _overlay.Hide();
    }

    private void ShowOverlay()
    {
        if (_overlay is null) return;
        if (_overlay.IsHeld) { OpenSetup(); return; }
        _overlay.ShowFull();
        _overlay.Activate();
    }

    /// <summary>The setup wizard, on the first run or when the user asks for it in the settings.</summary>
    private void OpenSetup()
    {
        if (_host is null || _overlay is null || _overlayViewModel is null || _exiting) return;
        if (_setup is not null)
        {
            if (_setup.WindowState == WindowState.Minimized) _setup.WindowState = WindowState.Normal;
            _setup.Activate();
            return;
        }
        _settings?.Close();
        var vm = new SetupViewModel(_host, _overlayViewModel);
        _setup = new SetupWindow(vm);
        _setup.Closed += (_, _) =>
        {
            _setup = null;
            if (_exiting) return;
            if (!vm.HasAgreed)
            {
                Log.Info("Setup closed before the user agreed");
                Exit();
                return;
            }
            _host.Store.Update(s => s.SetupCompleted = true);
            _overlay.IsHeld = false;
            _overlay.Reveal();
        };
        _setup.Show();
        _setup.Activate();
        _ = vm.CheckAgentsAsync();
    }

    private void OpenSettings(bool offscreen = false)
    {
        if (_host is null) return;
        if (_setup is not null) { OpenSetup(); return; }
        if (_settings is { IsVisible: true })
        {
            if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(new SettingsViewModel(_host));
        ((SettingsViewModel)_settings.DataContext!).SetupRequested += OpenSetup;
        _settings.Closed += (_, _) =>
        {
            (_settings?.DataContext as SettingsViewModel)?.Detach();
            _host.ApplySettings();
            _settings = null;
        };
        if (offscreen)
        {
            _settings.WindowStartupLocation = WindowStartupLocation.Manual;
            _settings.Position = new PixelPoint(-30000, -30000);
            _settings.ShowActivated = false;
        }
        _settings.Show();
    }

    private async void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        _refreshTimer?.Stop();
        Log.Info("Exiting");
        if (_tray is not null) _tray.IsVisible = false;
        _settings?.Close();
        _setup?.Close();
        _overlay?.Close();
        try
        {
            if (_host is not null)
                // Never hang on exit when a service does not answer.
                await Task.WhenAny(_host.DisposeAsync().AsTask(), Task.Delay(5_000));
        }
        catch (Exception error) { Log.Error("Shutdown failed", error); }
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }
}
