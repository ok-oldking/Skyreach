using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

/// <summary>Who reads replies aloud, with which voice, and a test of it. The settings and the setup wizard show the same.</summary>
public partial class ReadingOptions : UserControl
{
    private SettingsViewModel? _shown;
    private SettingsViewModel? Model => DataContext as SettingsViewModel;

    public ReadingOptions()
    {
        InitializeComponent();
        BrowseAudioCpp.Click += async (_, _) =>
        {
            var folders = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Choose the audio.cpp folder") });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) Model!.AudioCppFolder = path;
        };
        BrowseReference.Click += async (_, _) =>
        {
            var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("Choose a voice sample"),
                FileTypeFilter = [new FilePickerFileType(T("Audio")) { Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) Model!.ReferenceAudio = path;
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_shown != null) _shown.PropertyChanged -= OnModelChanged;
        _shown = Model;
        if (_shown != null) _shown.PropertyChanged += OnModelChanged;
        ShowVoiceInUse();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.UseWindowsVoice)) return;
        ShowVoiceInUse();
        // The chosen voice and its test are below, once they are laid out.
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyVisible) (CodexOptions.IsVisible ? CodexOptions : LocalOptions).BringIntoView();
        }, DispatcherPriority.Background);
    }

    /// <summary>What is in use has to be seen.</summary>
    private void ShowVoiceInUse() => MoreVoices.IsExpanded |= _shown is { UseWindowsVoice: true } or { UseSherpaVoice: true };
}
