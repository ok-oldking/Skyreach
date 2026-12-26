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
        BrowseReference.Click += async (_, _) => { if (await ChooseSampleAsync() is { } path) Model!.ReferenceAudio = path; };
        BrowseGptSovitsReference.Click += async (_, _) => { if (await ChooseSampleAsync() is { } path) Model!.ReferenceAudio = path; };

        BrowseGptSovitsFolder.Click += async (_, _) =>
        {
            var folders = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Choose the folder of GPT-SoVITS") });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) Model!.GptSovitsFolder = path;
        };
        BrowseGptWeights.Click += async (_, _) => { if (await ChooseAsync(T("Choose the GPT weights"), T("GPT weights"), "*.ckpt") is { } path) Model!.GptWeights = path; };
        BrowseSovitsWeights.Click += async (_, _) => { if (await ChooseAsync(T("Choose the SoVITS weights"), T("SoVITS weights"), "*.pth") is { } path) Model!.SovitsWeights = path; };

        Task<string?> ChooseSampleAsync() => ChooseAsync(T("Choose a voice sample"), T("Audio"), "*.wav", "*.mp3", "*.flac", "*.ogg");

        async Task<string?> ChooseAsync(string title, string kind, params string[] patterns)
        {
            var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                FileTypeFilter = [new FilePickerFileType(kind) { Patterns = patterns }],
            });
            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        }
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
