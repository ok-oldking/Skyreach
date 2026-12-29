using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(SettingsViewModel vm) : this()
    {
        DataContext = vm;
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

    public void ShowPage(string page) => NavList.SelectedIndex = Math.Max(0, Pages.ToList().IndexOf(page));
}
