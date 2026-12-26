using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Voice;

namespace Skyreach.Platform.Windows;

public sealed partial class WindowsDesktop
{
    private const string DisplayAdapters = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    /// <summary>CM_GETIDLIST_FILTER_CLASS and CM_GETIDLIST_FILTER_PRESENT: the registry also keeps cards that were taken out.</summary>
    private const uint PresentOfClass = 0x200 | 0x100;
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetDeviceListSize(out uint length, string filter, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetDeviceList(string filter, [Out] char[] buffer, uint length, uint flags);

    public IReadOnlyList<GraphicsCard> GraphicsCards()
    {
        if (GetDeviceListSize(out var length, DisplayAdapters, PresentOfClass) != 0) return [];
        var buffer = new char[length];
        if (GetDeviceList(DisplayAdapters, buffer, length, PresentOfClass) != 0) return [];
        var cards = new List<GraphicsCard>();
        foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            try
            {
                using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
                if (device?.GetValue("Driver") is not string driver) continue;
                using var settings = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driver}");
                if (settings?.GetValue("DriverDesc") is not string name) continue;
                var vulkan = settings.GetValue("VulkanDriverName") switch { string path => path, string[] { Length: > 0 } paths => paths[0], _ => null };
                cards.Add(new(name, id, settings.GetValue("HardwareInformation.qwMemorySize") is long memory ? memory : 0, vulkan == null ? null : VulkanVersion(vulkan)));
            }
            catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException) { Log.Warning($"Could not read about a graphics card: {error.Message}"); }
        return cards;
    }

    /// <param name="path">The file with which a driver tells Vulkan about itself.</param>
    private static Version? VulkanVersion(string path)
    {
        try { return Version.TryParse((string?)JsonNode.Parse(File.ReadAllText(path))?["ICD"]?["api_version"], out var version) ? version : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log.Warning($"Could not read the Vulkan driver {path}: {error.Message}");
            return null;
        }
    }
}
