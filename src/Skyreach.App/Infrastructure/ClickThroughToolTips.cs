using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Skyreach.App.Infrastructure;

/// <summary>
/// A tooltip opens under the mouse, and above it where the screen ends, so it can cover its own button and the one beside it. The next click
/// would only close the tooltip. IsHitTestVisible of the tooltip itself is not enough: on Windows its popup is a window, which takes the
/// mouse unless the host of the popup lets it through.
/// </summary>
internal static class ClickThroughToolTips
{
    private static bool _registered;

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        Control.LoadedEvent.AddClassHandler<ToolTip>((tip, _) =>
        {
            tip.IsHitTestVisible = false;
            if (tip.GetVisualAncestors().FirstOrDefault(v => v is PopupRoot or OverlayPopupHost) is Control host) host.IsHitTestVisible = false;
        });
    }
}
