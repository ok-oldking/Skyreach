using System.Text.Json.Nodes;

namespace Skyreach.Core.Phone;

/// <summary>
/// What an iPhone says about itself, only for the log ("phoneState" in docs/protocol.md of the client). Older apps and Android do not send it.
/// Everything comes from the phone, so only known words and short codes are kept.
/// </summary>
/// <param name="Mic">closed, opening, open, held (it stays open and sends silence) or unknown.</param>
/// <param name="Reason">Why the microphone is closed.</param>
/// <param name="OpenMs">From when the phone learned of the key until its first audio packet.</param>
/// <param name="HoldMs">How long it stays open. Null while there is no limit, such as on power.</param>
internal sealed record PhoneState(bool? Foreground, bool? Power, string Mic, string? Reason, long? OpenMs, long? HoldMs)
{
    public const string Unreported = "phone=unreported";

    public static PhoneState Read(JsonObject data) => new(data.Flag("foreground"), data.Flag("power"),
        data.Text("mic") is "closed" or "opening" or "open" or "held" ? data.Text("mic")! : "unknown",
        data.Text("reason") is { } reason ? Code(reason) : null, Time(data.Number("openMs")), Time(data.Number("holdMs")));

    private static string Code(string text) =>
        text.Length is > 0 and <= 32 && text.All(c => char.IsAsciiLetterLower(c) || c is '_' or '.') ? text : "other";

    private static long? Time(long? ms) => ms is >= 0 and <= 86_400_000 ? ms : null;

    public bool IsOpen => Mic == "open";
    /// <summary>Nothing of what the user says arrives. A microphone that is held sends silence.</summary>
    public bool IsClosed => Mic is "closed" or "held";

    /// <summary>
    /// The microphone could not be opened. The other reasons say why it was closed before. So does "background" once the app is in front,
    /// because iOS only refuses it behind other apps.
    /// </summary>
    public bool CannotOpen => Mic == "closed" && !(Reason == "background" && Foreground == true) && Reason is not (null or "timer" or "manual" or "input_changed" or "disconnected" or "interrupted" or "released");

    /// <summary>For the lines of other events.</summary>
    public string Short => $"app={Foreground switch { true => "foreground", false => "background", _ => "unknown" }} " +
        $"power={Power switch { true => "on", false => "off", _ => "unknown" }} mic={Mic}";

    public string Full => Short + (Reason == null ? "" : $" reason={Reason}") + (OpenMs == null ? "" : $" open_ms={OpenMs}") +
        (Mic != "held" ? "" : HoldMs == null ? " hold=unlimited" : $" hold_ms={HoldMs}");
}
