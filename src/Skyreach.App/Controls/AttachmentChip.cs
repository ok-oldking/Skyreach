using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Controls;

/// <summary>One attachment: a picture as its thumbnail, anything else as an icon with its name.</summary>
public sealed class AttachmentChip : Decorator
{
    public static readonly StyledProperty<Attachment?> SourceProperty = AvaloniaProperty.Register<AttachmentChip, Attachment?>(nameof(Source));
    public Attachment? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    /// <summary>The largest size of a picture.</summary>
    public static readonly StyledProperty<Size> PictureSizeProperty = AvaloniaProperty.Register<AttachmentChip, Size>(nameof(PictureSize), new Size(84, 44));
    public Size PictureSize { get => GetValue(PictureSizeProperty); set => SetValue(PictureSizeProperty, value); }
    public bool ShowsPicture { get; private set; }

    private static readonly IBrush Surface = Brush.Parse("#1AFFFFFF"), Line = Brush.Parse("#2EFFFFFF"), Muted = Brush.Parse("#A9B4C8");

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourceProperty && change.Property != PictureSizeProperty) return;
        ShowsPicture = false;
        Child = Source == null ? null : Build(Source);
    }

    private Border Build(Attachment attachment)
    {
        var chip = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Line, Background = Surface, ClipToBounds = true };
        AutomationProperties.SetName(this, attachment.Name);
        if (ChatPictures.Thumbnail(attachment) is { } picture)
        {
            ShowsPicture = true;
            ToolTip.SetTip(this, attachment.Path.Length > 0 ? attachment.Path : attachment.Name);
            // A very flat or narrow picture still gets a size that can be seen and clicked.
            chip.MinWidth = chip.MinHeight = 28;
            chip.Child = new Image { Source = picture, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxWidth = PictureSize.Width, MaxHeight = PictureSize.Height };
            return chip;
        }
        ToolTip.SetTip(this, attachment.IsText ? Start(attachment.Text) : attachment.Path);
        var icon = attachment.Kind == AttachmentKind.Folder ? "IconFolder" : attachment.IsText ? "IconCopy" : "IconFile";
        chip.Padding = new Thickness(10, 5);
        chip.Child = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children =
            {
                new PathIcon { Data = Application.Current?.FindResource(icon) as Geometry, Width = 16, Height = 16, Foreground = Muted },
                new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = attachment.Name, FontSize = 12, FontWeight = FontWeight.SemiBold, MaxWidth = 190, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = Describe(attachment), FontSize = 11, Foreground = Muted },
                    },
                },
            },
        };
        return chip;
    }

    private static string Start(string text) => text.Length > 400 ? text[..400] + "…" : text;

    private static string Describe(Attachment attachment)
    {
        if (attachment.Kind == AttachmentKind.Folder) return T("Folder");
        if (attachment.IsText) return T("{0} lines", attachment.Text.AsSpan().Count('\n') + 1);
        var kind = Path.GetExtension(attachment.Name).TrimStart('.').ToUpperInvariant();
        if (kind.Length is 0 or > 8) kind = T("File");
        try
        {
            if (attachment.IsLocal && new FileInfo(attachment.Path) is { Exists: true } file) return kind + " · " + Bytes(file.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* The kind is enough. */ }
        return kind;
    }

    private static string Bytes(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0", CultureInfo.CurrentCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / 1024.0 / 1024).ToString("0.#", CultureInfo.CurrentCulture) + " MB",
        _ => (bytes / 1024.0 / 1024 / 1024).ToString("0.#", CultureInfo.CurrentCulture) + " GB"
    };
}
