using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Controls;

/// <summary>Use the clicked run or picture, leaving the transcript selection menu elsewhere.</summary>
internal sealed class LinkMenu(Action<string, bool> openLink)
{
    internal void Open(string address) => openLink(address, false);

    internal void Install(Window window) =>
        window.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Control source || !e.GetCurrentPoint(source).Properties.IsRightButtonPressed) return;
        foreach (var control in source.GetSelfAndVisualAncestors().OfType<Control>())
        {
            var destination = control switch
            {
                SelectableTextBlock block => ReplyView.LinkAt(block, e.GetPosition(block))?.Url,
                Image { Tag: string address } => address,
                AttachmentChip { Source: { IsText: false } attachment } => attachment.Path,
                Button { CommandParameter: ReplyLink link } => link.Url,
                _ => null
            };
            if (LinkTarget.Address(destination) is not { } url) continue;
            var menu = Create(control, url);
            control.ContextFlyout = null;
            control.ContextMenu = menu;
            menu.Closed += (_, _) => control.ContextMenu = null;
            return;
        }
    }

    private ContextMenu Create(Control control, string url)
    {
        var path = LinkTarget.LocalPath(url);
        var open = new MenuItem { Header = T("Open") };
        open.Click += (_, _) => Open(url);
        var copy = new MenuItem { Header = path == null ? T("Copy URL") : T("Copy path") };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(control)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(path ?? url);
        };
        var menu = new ContextMenu { Items = { open, copy } };
        if (path != null)
        {
            var folder = new MenuItem { Header = T("Open containing folder") };
            folder.Click += (_, _) => openLink(url, true);
            menu.Items.Add(folder);
        }
        return menu;
    }
}
