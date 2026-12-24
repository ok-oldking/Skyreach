using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The account is authoritative. Opening settings must never change the voice.</summary>
public sealed partial class CodexVoicePicker(
    Func<string, string?, CancellationToken, Task<CodexVoiceList>> load,
    Func<Uri, CancellationToken, Task> play) : ObservableObject
{
    [ObservableProperty] private IReadOnlyList<CodexSpeaker> _speakers = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanPreview))] private CodexSpeaker? _selected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanPreview))] private bool _busy;
    public bool CanPreview => !Busy && Selected?.Preview != null;
    [ObservableProperty] private bool _previewing;
    /// <summary>The preview of the selected voice was played to its end.</summary>
    [ObservableProperty] private bool _played;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _failed;

    private bool _active;
    private CancellationTokenSource? _preview;
    private string? _confirmed;

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active) _ = RefreshAsync();
        else _preview?.Cancel();
    }

    partial void OnSelectedChanged(CodexSpeaker? value)
    {
        Played = false;
        if (!_active || Busy || value == null || value.Id == _confirmed) return;
        _ = UpdateAsync(value.Id);
    }

    [RelayCommand]
    public Task RefreshAsync() => UpdateAsync(null);

    private async Task UpdateAsync(string? select)
    {
        if (Busy || !_active) return;
        Busy = true;
        _preview?.Cancel();
        Failed = false;
        Status = select == null ? T("Loading voices…") : T("Saving voice…");
        try
        {
            // Do not interrupt a user-requested account change when settings closes.
            var list = await load(Instance.Language, select, CancellationToken.None);
            _confirmed = list.Selected;
            Speakers = list.InDisplayOrder(Instance.Language);
            Selected = Speakers.FirstOrDefault(v => v.Id == _confirmed);
            Failed = select != null && _confirmed != select;
            Status = Failed ? T("Codex did not save the selected voice. Try again.")
                : Selected == null ? T("Choose a voice.")
                : Selected.Preview == null ? T("No preview is available for this voice.") : "";
        }
        catch (Exception error)
        {
            Log.Warning($"Codex voice settings unavailable ({error.GetType().Name}).");
            Selected = Speakers.FirstOrDefault(v => v.Id == _confirmed);
            Failed = true;
            Status = select == null ? T("Could not load voices. Check your Codex sign-in and refresh.")
                : T("Could not confirm the voice change. Refresh to check the account setting.");
        }
        finally { Busy = false; }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PreviewAsync()
    {
        if (_preview != null) { _preview.Cancel(); return; }
        if (Busy || !_active || Selected?.Preview is not { } url) return;
        using var cancel = new CancellationTokenSource();
        _preview = cancel;
        Previewing = true;
        Played = false;
        Status = "";
        Failed = false;
        try
        {
            await play(url, cancel.Token);
            Played = !cancel.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning($"Codex voice preview unavailable ({error.GetType().Name}).");
            if (!cancel.IsCancellationRequested)
            {
                Failed = true;
                Status = T("Could not play this voice preview. Try again.");
            }
        }
        finally
        {
            _preview = null;
            Previewing = false;
        }
    }
}
