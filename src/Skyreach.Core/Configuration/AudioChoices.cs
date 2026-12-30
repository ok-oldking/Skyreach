namespace Skyreach.Core.Configuration;

/// <summary>Only user actions update these fields. Null means there has been no choice yet.</summary>
public sealed class AudioChoices
{
    public string? Owner { get; set; }
    public string? Device { get; set; }
    public bool PhoneInputPcOutput { get; set; }
    public string PcOutput { get; set; } = "";
    public string PcOutputName { get; set; } = "";
    public bool IPhone { get; set; }
    public bool? Virtual { get; set; }
    // Virtual describes the requested route shared with the phone. Keep the switch
    // preference locally while a different input or a missing driver suspends it.
    public bool ResumeVirtual { get; set; }
    public void SuspendVirtual()
    {
        ResumeVirtual |= Virtual == true;
        Virtual = FreeOnVirtual = false;
    }

    public bool? Free { get; set; }
    public bool FreeOnVirtual { get; set; }
    // High-water marks survive a lost acknowledgement and a desktop restart.
    public Dictionary<string, long> Received { get; set; } = [];
}
