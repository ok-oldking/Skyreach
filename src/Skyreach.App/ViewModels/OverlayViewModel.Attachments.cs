using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>What the user pasted into the message box. It goes with the next message they type or hold a key to speak.</summary>
public sealed partial class OverlayViewModel
{
    internal const int MaxAttachments = 20;
    /// <summary>Claude takes 32 MB in one request, and pictures grow by a third on the way.</summary>
    internal const int MaxPictureBytes = 15_000_000;

    public ObservableCollection<Attachment> Attachments { get; } = [];
    public bool HasAttachments => Attachments.Count > 0;
    // Large files take a moment. A message that is sent meanwhile waits for them.
    private Task _attaching = Task.CompletedTask;
    // Attachments of the message that is being handed over, in case that fails.
    private ChatRequest? _handingOver;
    private int _pastedImages, _pastedTexts;

    internal void OnAttachmentsChanged()
    {
        if (Attachments.Count == 0) _pastedImages = _pastedTexts = 0;
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(ShowStop));
        SendCommand.NotifyCanExecuteChanged();
    }

    internal Task AttachFilesAsync(IReadOnlyList<string> paths) =>
        AttachAsync(paths.Select(path => (Func<Attachment>)(() => PastedContent.FromPath(path))).ToList());

    internal Task AttachPictureAsync(Func<byte[]> png)
    {
        var name = T("Image {0}", ++_pastedImages);
        return AttachAsync([() => PastedContent.FromPicture(png(), name)]);
    }

    internal Task AttachTextAsync(string text)
    {
        var name = T("Pasted text {0}", ++_pastedTexts);
        return AttachAsync([() => PastedContent.FromText(text, name)]);
    }

    /// <summary>Nothing that was pasted is left out without a word.</summary>
    internal void RefusePaste(string message) => ShowError(message, 8_000);

    private Task AttachAsync(IReadOnlyList<Func<Attachment>> items)
    {
        return _attaching = Next(_attaching);

        async Task Next(Task before)
        {
            await before;
            var problems = new List<string>();
            var limits = new List<string>();
            foreach (var item in items)
            {
                if (Attachments.Count >= MaxAttachments)
                {
                    problems.Add(T("A message can have up to {0} attachments. The rest was not attached.", MaxAttachments));
                    break;
                }
                try
                {
                    var attachment = await Task.Run(item);
                    if (attachment.Path.Length > 0 && Attachments.Any(a => a.Path.Equals(attachment.Path, StringComparison.OrdinalIgnoreCase))) continue;
                    if (Attachments.Append(attachment).Sum(a => (long)(a.Picture?.Length ?? 0)) > MaxPictureBytes)
                        throw new PasteError(T("“{0}” was not attached, because the pictures of this message would be too large together. Send it with the next message.", attachment.Name));
                    Attachments.Add(attachment);
                    OnAttachmentsChanged();
                    if (PastedContent.Limit(attachment, AgentName) is { } limit) limits.Add(limit);
                }
                catch (PasteError error) { problems.Add(error.Message); }
            }
            if (problems.Count > 0) RefusePaste(string.Join("\n", problems.Distinct()));
            else if (limits.Count > 0) SetStatus(limits[0]);
            else if (StatusIsError) SetStatus("");
        }
    }

    [RelayCommand]
    private void RemoveAttachment(Attachment attachment)
    {
        Attachments.Remove(attachment);
        OnAttachmentsChanged();
    }

    /// <summary>A click on a pasted text puts it into the message box. A file is shown in its folder, never opened, because it could be a program.</summary>
    [RelayCommand]
    private void OpenDraftAttachment(Attachment attachment)
    {
        if (!attachment.IsText) { ShowAttachment(attachment); return; }
        ComposerText = ComposerText.Length == 0 ? attachment.Text : ComposerText + "\n" + attachment.Text;
        RemoveAttachment(attachment);
    }

    internal void ShowAttachment(Attachment attachment)
    {
        if (File.Exists(attachment.Path)) _host.Platform.Desktop.RevealFile(attachment.Path);
        else if (Directory.Exists(attachment.Path)) _host.Platform.Desktop.OpenFolder(attachment.Path);
        else ShowError(T("“{0}” is no longer there.", attachment.Name));
    }

    /// <summary>False when something is gone since it was pasted. The user then decides what to do with the message.</summary>
    private bool AttachmentsAreThere()
    {
        if (Attachments.FirstOrDefault(a => a.Path.Length > 0 && !File.Exists(a.Path) && !Directory.Exists(a.Path)) is not { } gone) return true;
        ShowError(T("“{0}” is no longer there. Remove it or paste it again, then send the message.", gone.Name));
        return false;
    }

    private IReadOnlyList<Attachment> TakeAttachments()
    {
        var taken = Attachments.ToList();
        Attachments.Clear();
        OnAttachmentsChanged();
        return taken;
    }

    /// <summary>A message that was not sent is a draft again.</summary>
    private void ReturnAttachments(IReadOnlyList<Attachment> attachments)
    {
        foreach (var attachment in attachments)
            if (!Attachments.Contains(attachment)) Attachments.Add(attachment);
        OnAttachmentsChanged();
    }
}
