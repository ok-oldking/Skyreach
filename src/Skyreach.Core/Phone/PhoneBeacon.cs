namespace Skyreach.Core.Phone;

/// <summary>What this PC tells its own network over mDNS (Bonjour), so that phones list it. Nothing in it is trusted.</summary>
/// <param name="Pairing">A phone can be paired now, because the user asked for it on this PC.</param>
internal sealed record PhoneNotice(string HostId, string Name, int Port, bool Pairing)
{
    public const string Service = "_skyreach._tcp";
    /// <summary>Two Skyreach on one PC need two names.</summary>
    public string Instance => $"{new string(Name.Where(c => c is not ('.' or '\\')).Take(40).ToArray())} {HostId[..6]}";
    public IReadOnlyList<(string Key, string Value)> Text => [("v", "1"), ("id", HostId), ("name", Name), ("pair", Pairing ? "1" : "0")];
}

/// <summary>Announces this PC in its network.</summary>
internal interface IPhoneBeacon : IDisposable
{
    /// <summary>Replaces what was announced before. Null ends it.</summary>
    void Announce(PhoneNotice? notice);
}

/// <summary>What both ends need to know to find each other over Bluetooth LE.</summary>
internal static class PhoneRadio
{
    public const string Service = "5b1d7a10-6e0c-4c53-9f0b-7f1b0a5c0001", Up = "5b1d7a10-6e0c-4c53-9f0b-7f1b0a5c0002", Down = "5b1d7a10-6e0c-4c53-9f0b-7f1b0a5c0003";
    /// <summary>Signed at the sign-in instead of an address.</summary>
    public const string Place = "bluetooth";
}
