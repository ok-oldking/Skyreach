using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(SettingsViewModel vm, bool firstRun) : this()
    {
        DataContext = vm;
        NavList.SelectionChanged += (_, e) =>
        {
            if (e.Source != NavList) return;
            vm.SetReadingPageOpen(NavList.SelectedItem == ReadingPage);
            vm.SetChatPageOpen(NavList.SelectedItem == ChatPage);
            vm.SetRecordingPageOpen(NavList.SelectedItem == RecordingPage);
        };
        foreach (var box in new[] { TalkBox, FreeMicBox }) box.RecordingChanged += vm.SetRecordingShortcut;
        BrowseAudioCpp.Click += async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Choose the audio.cpp folder") });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) vm.AudioCppFolder = path;
        };
        BrowseReference.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("Choose a voice sample"),
                FileTypeFilter = [new FilePickerFileType(T("Audio")) { Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) vm.ReferenceAudio = path;
        };
        Welcome.IsVisible = firstRun;
        // What is in use has to be seen.
        void ShowVoiceInUse() => MoreVoices.IsExpanded |= vm.UseWindowsVoice || vm.UseSherpaVoice;
        ShowVoiceInUse();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.UseWindowsVoice)) ShowVoiceInUse(); };
        LocalInput.IsExpanded = vm.UseSherpaInput;
    }

    public void ShowPage(string page) => NavList.SelectedIndex = page switch
    {
        "shortcuts" => 1, "chat" => 2, "prompts" => 3, "recording" => 4, "reading" => 5, "pet" => 6, "advanced" => 7, "about" => 8, _ => 0,
    };
}
