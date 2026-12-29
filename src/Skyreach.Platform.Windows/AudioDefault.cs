using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Skyreach.Platform.Windows;

// The Windows driver installer can promote new endpoints for several roles.
internal sealed record AudioDefault(DataFlow Flow, Role Role, string Id, bool IsCable)
{
    internal static AudioDefault[] Read()
    {
        using var devices = new MMDeviceEnumerator();
        List<AudioDefault> results = [];
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
        {
            if (!devices.HasDefaultAudioEndpoint(flow, role)) continue;
            using var device = devices.GetDefaultAudioEndpoint(flow, role);
            results.Add(new(flow, role, device.ID, device.DeviceFriendlyName.Equals(
                LocalAudioDevices.Cable, StringComparison.OrdinalIgnoreCase)));
        }
        return [.. results];
    }

    // Never undo a user switch to another physical device during setup.
    internal static IEnumerable<AudioDefault> Changed(AudioDefault[] before, AudioDefault[] after) =>
        before.Where(old => after.Any(now => now.Flow == old.Flow && now.Role == old.Role &&
            now.Id != old.Id && now.IsCable));

    internal static void Restore(AudioDefault[] before)
    {
        using var devices = new MMDeviceEnumerator();
        var errors = new List<Exception>();
        foreach (var old in Changed(before, Read()))
        {
            try
            {
                using var original = devices.GetDevice(old.Id);
                if (original.State != DeviceState.Active) throw new IOException(original.FriendlyName);
                var policy = (IPolicyConfig)new PolicyConfig();
                try { Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(old.Id, old.Role)); }
                finally { Marshal.ReleaseComObject(policy); }
            }
            catch (Exception ex) { errors.Add(ex); }
        }
        if (errors.Count != 0 || Changed(before, Read()).Any())
            throw new IOException("Check Windows default playback, recording and communications devices.",
                errors.FirstOrDefault());
    }

    // Core Audio has no public default setter. Keep the undocumented interface
    // isolated, verify the result and surface any failure. First ten slots unused.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfig { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, Role role);
    }
}
