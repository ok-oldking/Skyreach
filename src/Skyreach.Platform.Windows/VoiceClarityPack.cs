using System.Runtime.InteropServices;
using Skyreach.Core.Platform;

namespace Skyreach.Platform.Windows;

/// <summary>
/// Reads whether Windows applies its Voice Clarity effects pack to a microphone. It cannot be changed from here: Windows only
/// lets the user choose it. The class is new in Windows 11 24H2 and not in the SDK that Skyreach is built with, so it is called directly.
/// </summary>
internal static unsafe partial class VoiceClarityPack
{
    private const string ClassName = "Windows.Media.Audio.AudioEffectsPackConfiguration";
    private const string PackId = "{348C62B2-0B77-466D-A7DB-E2AB84498212}";
    private static readonly Guid Statics = new("61c20413-530c-55ff-ba2b-8e68a9b56a04");
    // The slots after the six of IInspectable, as in windows.media.audio.h.
    private const int GetForDeviceId = 6, GetStatus = 8;

    /// <param name="endpointId">The ID of the capture endpoint, as from IMMDevice::GetId.</param>
    public static VoiceClarityStatus Read(string endpointId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)) return VoiceClarityStatus.Unknown;
        nint name = 0, pack = 0, device = 0, factory = 0, configuration = 0;
        try
        {
            name = Text(ClassName);
            pack = Text(PackId);
            // The path of the device interface for microphones, not the plain ID.
            device = Text($@"\\?\SWD#MMDEVAPI#{endpointId}#{{2eef81be-33fa-4800-9670-1cd474972c3f}}");
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, Statics, out factory));
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, nint, nint*, int>)(*(nint**)factory)[GetForDeviceId])(factory, pack, device, &configuration));
            int status;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, int*, int>)(*(nint**)configuration)[GetStatus])(configuration, &status));
            return status switch
            {
                0 => VoiceClarityStatus.Off,
                1 => VoiceClarityStatus.On,
                2 => VoiceClarityStatus.NotSupported,
                _ => VoiceClarityStatus.Unknown
            };
        }
        finally
        {
            if (configuration != 0) Marshal.Release(configuration);
            if (factory != 0) Marshal.Release(factory);
            foreach (var text in new[] { name, pack, device }) _ = WindowsDeleteString(text);
        }
    }

    private static nint Text(string value)
    {
        Marshal.ThrowExceptionForHR(WindowsCreateString(value, value.Length, out var text));
        return text;
    }

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint className, in Guid iid, out nint factory);
    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string value, int length, out nint text);
    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint text);
}
