using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Core.Platform;

/// <summary>Reads and operates the windows of other apps. Serves the tools listed in <see cref="DesktopTools"/>.</summary>
public interface IDesktopControl
{
    /// <param name="acting">Told the title of a window right before it is operated.</param>
    Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token);
}
