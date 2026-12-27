using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Skyreach.Core.Chat;

namespace Skyreach.App.Controls;

/// <summary>Keep the original address with each picture as the viewer moves through a gallery.</summary>
public sealed record ChatPicture(Func<Bitmap?> Load, string? Address);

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

    /// <summary>Make <paramref name="control"/> open the viewer on a left click.</summary>
    public static void OpensViewer(Control control, Func<(IReadOnlyList<ChatPicture> Pictures, int Index)> pictures)
    {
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
            var (list, index) = pictures();
            if (list.Count == 0) return;
            control.RaiseEvent(new ImageViewRequestedEventArgs(ViewRequestedEvent, list, index));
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
