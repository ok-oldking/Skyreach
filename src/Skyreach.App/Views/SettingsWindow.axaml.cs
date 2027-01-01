using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        SizeChanged += (_, e) => FollowWidth(e.NewSize.Width);
        // Allow 268 for the frame, 16 for the gap and at least 172 for the instructions.
        PairingPanel.SizeChanged += (_, e) => DockPanel.SetDock(PairingFrame, e.NewSize.Width < 456 ? Dock.Top : Dock.Left);
        // Only scroll horizontally when even the stacked layout cannot fit with its padding.
        PhoneScroll.SizeChanged += (_, e) => PhoneScroll.HorizontalScrollBarVisibility =
            e.NewSize.Width < PhoneContent.MinWidth + PhoneScroll.Padding.Left + PhoneScroll.Padding.Right
                ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        // On short screens reveal the entire code when pairing opens, without fighting manual scrolling.
        PhoneScroll.ScrollChanged += (_, e) =>
        {
            if (PairingFrame.IsEffectivelyVisible && (e.ExtentDelta.Y > 0 || e.ViewportDelta.Y < 0))
                PairingFrame.BringIntoView();
        };
    }

    /// <summary>The pages are listed beside the page, or above it when the window is as narrow as a phone.</summary>
    private void FollowWidth(double width)
    {
        var narrow = width < 600;
        if (narrow == Classes.Contains("narrow")) return;
        Classes.Set("narrow", narrow);
        Controls.NarrowRow.SetIsNarrow(this, narrow);
        NavBack.IsVisible = !narrow;
        Shell.ColumnDefinitions = new(narrow ? "*" : "214,*");
        Shell.RowDefinitions = new(narrow ? "40,Auto,*" : "40,*");
        Grid.SetColumnSpan(TitleBar, narrow ? 1 : 2);
        Grid.SetRow(PageView, narrow ? 2 : 1);
        Grid.SetColumn(PageView, narrow ? 0 : 1);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // Only fit normal launches. The app also opens Settings deliberately off screen.
        if (WindowStartupLocation == WindowStartupLocation.CenterScreen &&
            (Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
            FitWorkArea(screen.WorkingArea, screen.Scaling);
    }

    internal void FitWorkArea(PixelRect area, double scale)
    {
        // Leave room for the Windows resize border. Screen pixels include the monitor's DPI scaling.
        var width = Math.Floor(area.Width / scale) - 16;
        var height = Math.Floor(area.Height / scale) - 16;
        if (width <= 0 || height <= 0) return;
        MinWidth = Math.Min(MinWidth, width);
        MinHeight = Math.Min(MinHeight, height);
        Width = Math.Min(Width, width);
        Height = Math.Min(Height, height);
        Position = new(area.X + (int)((area.Width - Width * scale) / 2),
                       area.Y + (int)((area.Height - Height * scale) / 2));
    }

    public SettingsWindow(SettingsViewModel vm) : this()
    {
        DataContext = vm;
        MicrophonePicker.Flyout = MicrophoneMenu.Create(vm.MicPanel);
        // A minimized window has no use for the microphone.
        void ShowLevel() => vm.SetRecordingPageOpen(NavList.SelectedItem == RecordingPage && WindowState != WindowState.Minimized);
        void PageOpened()
        {
            vm.SetReadingPageOpen(NavList.SelectedItem == ReadingPage);
            vm.SetChatPageOpen(NavList.SelectedItem == ChatPage);
            vm.SetTasksPageOpen(NavList.SelectedItem == TasksPage);
            ShowLevel();
            if (NavList.SelectedItem == GuidePage) vm.OpenGuidePage();
        }
        NavList.SelectionChanged += (_, e) => { if (e.Source == NavList) PageOpened(); };
        // The first page is selected already.
        Opened += (_, _) => PageOpened();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty && IsVisible) ShowLevel(); };
        // The user may come back from the settings of Windows.
        Activated += (_, _) => vm.MicrophoneWatch.Refresh();
        // Their roles only tell Windows what they are, for its snap layouts. The clicks arrive here.
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();
        foreach (var box in new[] { TalkBox, FreeMicBox }) box.RecordingChanged += vm.SetRecordingShortcut;
        LocalInput.IsExpanded = vm.UseSherpaInput;
        PhoneSignalBox.LostFocus += (_, _) => vm.ApplyPhoneSignalUrlCommand.Execute(null);
        PhoneSignalBox.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) vm.ApplyPhoneSignalUrlCommand.Execute(null); };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || MaximizeIcon is null) return;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry?)this.FindResource(maximized ? "IconRestore" : "IconMaximize");
        AutomationProperties.SetName(MaximizeButton, T(maximized ? "Restore" : "Maximize"));
    }

    /// <summary>The pages in the order of the list, for <see cref="ShowPage"/>.</summary>
    public static readonly IReadOnlyList<string> Pages = ["chat", "recording", "reading", "shortcuts", "tasks", "phone", "guide", "pet", "general", "about"];

    /// <summary>The page in view.</summary>
    internal string Page => Pages[Math.Clamp(NavList.SelectedIndex, 0, Pages.Count - 1)];
    public void ShowPage(string page)
    {
        NavList.SelectedIndex = Math.Max(0, Pages.ToList().IndexOf(page));
        if (page == "guide") GuideScroll.ScrollToHome();
    }
}
