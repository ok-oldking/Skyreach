using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Skyreach.App.Controls;
using Skyreach.Core.Chat;

namespace Skyreach.App.Views;

internal sealed class MarkdownViewerWindow : Window
{
    private readonly Dictionary<string, Bitmap> _pictures = new(StringComparer.OrdinalIgnoreCase);

    internal MarkdownViewerWindow(string path, LinkMenu links)
    {
        Title = Path.GetFileName(path);
        Width = 840;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#10182B"));
        Foreground = Brushes.White;
        FontSize = 16;

        var document = new ReplyView { LocalPicture = LoadPicture, Margin = new Thickness(28), MaxWidth = 960 };
        links.Install(this);
        document.LinkClicked += (_, e) =>
        {
            if (LinkTarget.LocalPath(e.Url) is { } file && LinkTarget.IsImage(file) && File.Exists(file)) ImageViewerWindow.OpenFile(this, document, file, links);
            else links.Open(e.Url);
        };
        document.AddHandler(ChatPictures.ViewRequestedEvent, (_, e) => ImageViewerWindow.Open(this, e.Pictures, e.Index, links));
        Content = new ScrollViewer { Content = document };
        Closed += (_, _) =>
        {
            foreach (var picture in _pictures.Values) picture.Dispose();
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        document.Html = CodexReply.RenderDocument(File.ReadAllText(path), Path.GetDirectoryName(path)!);
    }

    private Bitmap? LoadPicture(string path)
    {
        if (_pictures.TryGetValue(path, out var picture)) return picture;
        try { return _pictures[path] = new Bitmap(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
