using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Skyreach.Core.Chat;

namespace Skyreach.App.Controls;

/// <summary>Keep the original address with each picture as the viewer moves through a gallery.</summary>
public sealed record ChatPicture(Func<Bitmap?> Load, string? Address, string Name = "")
{
    /// <summary>Each load makes a new bitmap, which the viewer disposes. Otherwise it is the one that the conversation shows.</summary>
    public bool IsOwned { get; init; }

    private string? File => LinkTarget.LocalPath(Address);

    /// <summary>The name of its file, or what the message calls it, or the end of its web address.</summary>
    public string Title => File is { } file ? Path.GetFileName(file) : Name.Length > 0 ? Name
        : Uri.TryCreate(Address, UriKind.Absolute, out var url) ? Uri.UnescapeDataString(url.Segments[^1].Trim('/')) : "";

    public bool IsFile(string path) => string.Equals(File, path, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Raised, bubbling, when the user clicks a picture in the chat; the window opens the viewer.</summary>
public sealed class ImageViewRequestedEventArgs(RoutedEvent routedEvent, IReadOnlyList<ChatPicture> pictures, int index)
    : RoutedEventArgs(routedEvent)
{
    public IReadOnlyList<ChatPicture> Pictures { get; } = pictures;
    public int Index { get; } = index;
}

public static class ChatPictures
{
    public static readonly RoutedEvent<ImageViewRequestedEventArgs> ViewRequestedEvent =
        RoutedEvent.Register<Control, ImageViewRequestedEventArgs>("ImageViewRequested", RoutingStrategies.Bubble);

    public static readonly Cursor Hand = new(StandardCursorType.Hand);

    private static readonly AttachedProperty<Func<ChatPicture?>?> PictureProperty =
        AvaloniaProperty.RegisterAttached<Control, Func<ChatPicture?>?>("Picture", typeof(ChatPictures));

    /// <summary>The pictures in view in <paramref name="content"/>, from top to bottom, with the controls that show them.</summary>
    internal static IReadOnlyList<(Control Control, ChatPicture Picture)> In(Visual content) =>
        [.. from control in content.GetSelfAndVisualDescendants().OfType<Control>()
            where control.IsEffectivelyVisible
            let picture = control.GetValue(PictureProperty)?.Invoke()
            where picture != null
            select (control, picture)];

    /// <summary>
    /// Make <paramref name="control"/> open the viewer on a left click, with all pictures of the conversation, task or document that it is in.
    /// </summary>
    /// <param name="picture">Null while there is nothing to show, such as before a download ends.</param>
    public static void OpensViewer(Control control, Func<ChatPicture?> picture)
    {
        control.SetValue(PictureProperty, picture);
        control.Cursor = Hand;
        var pressed = false;
        // The press is taken here so a text block holding the picture does not start a selection.
        control.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressed = e.GetCurrentPoint(control).Properties.IsLeftButtonPressed;
            if (pressed) e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        control.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (!pressed || e.InitialPressMouseButton != MouseButton.Left) return;
            pressed = false;
            var all = In(control.FindAncestorOfType<ChatTranscript>() ?? control.FindAncestorOfType<ReplyView>() ?? (Visual)control);
            var index = all.Select(p => p.Control).ToList().IndexOf(control);
            if (index < 0) return;
            control.RaiseEvent(new ImageViewRequestedEventArgs(ViewRequestedEvent, [.. all.Select(p => p.Picture)], index));
            e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private const long MaxFile = 40_000_000;
    // The conversation is drawn again whenever it changes. Decode each picture once.
    private static readonly ConditionalWeakTable<Attachment, Bitmap> Thumbnails = new();

    /// <summary>A small version of an attached picture. Null when it is gone or cannot be shown.</summary>
    public static Bitmap? Thumbnail(Attachment attachment)
    {
        if (Thumbnails.TryGetValue(attachment, out var known)) return known;
        if (Decode(attachment, 320) is not { } bitmap) return null;
        Thumbnails.AddOrUpdate(attachment, bitmap);
        return bitmap;
    }

    public static Bitmap? Decode(Attachment attachment, int? height = null)
    {
        if (attachment.Kind != AttachmentKind.Image) return null;
        try
        {
            using Stream? stream = attachment.Picture is { } sent ? new MemoryStream(sent)
                : attachment.IsLocal && new FileInfo(attachment.Path) is { Exists: true, Length: < MaxFile } file ? file.OpenRead() : null;
            if (stream == null) return null;
            return height is { } h ? Bitmap.DecodeToHeight(stream, h) : new Bitmap(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
