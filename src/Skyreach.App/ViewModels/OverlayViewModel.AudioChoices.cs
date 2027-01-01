using Skyreach.App.Services;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    private void SaveRoute(PhoneSpeech phone, string owner)
    {
        if (!phone.SyncChoices)
        {
            // An older client has no saved choice of its own. Choosing its audio ends an earlier choice of the PC,
            // which would otherwise keep it from taking the audio when it connects again.
            if (owner == "phone" && (Settings.AudioChoices.Owner == "pc" || Settings.AudioChoices.Device == phone.Device))
                _host.Store.Update(s => s.AudioChoices.Owner = null);
            return;
        }
        _host.Store.Update(s =>
        {
            s.AudioChoices.Device = phone.Device;
            s.AudioChoices.IPhone = phone.IsIos;
            s.AudioChoices.Owner = owner;
            s.AudioChoices.FreeOnVirtual = false;
        });
    }

    internal void ApplySavedAudio(PhoneSpeech phone, bool reconnecting = false) => ChangeRoute(() => TakeSavedAudio(phone, reconnecting));

    private void TakeSavedAudio(PhoneSpeech phone, bool reconnecting)
    {
        if (!phone.SyncChoices || !phone.Selected || !_connectedPhones.Contains(phone) ||
            _phoneAudio != null && _phoneAudio != phone || _host.IsClosing) return;
        var saved = Settings.AudioChoices;
        if (reconnecting && phone.IsIos && (saved.Virtual == true || saved.Owner == "phone" && saved.ResumeVirtual))
        {
            if (MicPanel.EnableSharing(phone)) return;
            // The phone can still serve as a normal mic if the cable went away.
            _host.Store.Update(s =>
            {
                s.AudioChoices.SuspendVirtual();
                s.AudioChoices.Owner = "phone";
                s.AudioChoices.KeepOutput();
            });
            MicPanel.RetrySharing();
        }
        if (saved.Virtual == true)
        {
            MicPanel.Restore();
            if (MicPanel.Ready && saved.Free == true) ResumeFreeMic();
            if (saved.Free == false) StopFreeMic();
        }
        else
        {
            if (MicPanel.UsingPhone) MicPanel.ClearVirtual();
            if (_releasing) return;
            if (saved.Owner == "pc" || saved.FreeOnVirtual)
            {
                if (_phoneAudio == phone)
                {
                    BeginRelease(phone);
                    return;
                }
                if (saved.Free == true && !saved.FreeOnVirtual) ResumeFreeMic();
                else if (saved.Free == false) StopFreeMic();
            }
            else if (_phoneAudio == null && !MicPanel.Active) RouteWhenQuiet(phone);
            if (_phoneAudio == phone && saved.Free is bool free) phone.SetFreeMic(free);
        }
        ShowAudio();
    }

    private bool WaitingForInput => (MicPanel.Requested && !MicPanel.Ready) ||
        (!MicPanel.Requested && Settings.AudioChoices.Owner == "phone" && AudioOwner == null &&
         !Settings.AudioChoices.FreeOnVirtual);

    public bool FreeMicSelected => AudioOwner?.FreeMicOn == true || FreeMicOn || (WaitingForInput && Settings.AudioChoices.Free == true);

    private void RememberFreeMic(bool on)
    {
        var waiting = WaitingForInput;
        _host.Store.Update(s =>
        {
            s.FreeMic = on;
            var saved = s.AudioChoices;
            saved.Free = on;
            saved.FreeOnVirtual = saved.Virtual == true;
            if (!saved.FreeOnVirtual && AudioOwner is { SyncChoices: true } owner)
            {
                saved.Owner = "phone";
                saved.Device = owner.Device;
            }
            else if (!saved.FreeOnVirtual && on && PcAudio && !waiting) saved.Owner = "pc";
        });
        ShowAudio();
    }
}
