using System.Text.Json.Nodes;
using Skyreach.Core.Configuration;
using Skyreach.Core.Phone;

namespace Skyreach.App.Services;

internal sealed partial class PhoneSpeech
{
    internal string Device => _device;
    internal bool SyncChoices { get; private set; }
    private AudioChoices Saved => _host.Settings.AudioChoices;
    internal bool Selected => Saved.Device == _device;

    public JsonObject? AudioChoices => !SyncChoices ? null : new()
    {
        ["seen"] = Saved.Received.GetValueOrDefault(_device),
        ["owner"] = Selected ? Saved.Owner : Saved.Owner == "pc" ? "pc" : null,
        ["virtual"] = Selected && Saved.IPhone ? Saved.Virtual : null,
        ["free"] = Selected ? Saved.Free : null,
        ["read"] = _host.Settings.PhoneReadAloud,
        ["reader"] = Reader["selected"]?.DeepClone(),
        ["ready"] = VirtualMicRequested && _host.MicPanel.Ready,
        ["desktopFree"] = VirtualMicRequested && _vm.FreeMicOn
    };

    public void NegotiateAudio(JsonObject? edits)
    {
        SyncChoices = edits != null;
        if (edits != null) ApplyAudio(edits);
    }

    // The phone sends just its unacknowledged human edits, including on hello.
    // Never replay a snapshot, even when the acknowledgement was lost.
    public string? ApplyAudio(JsonObject edits)
    {
        if (!SyncChoices || edits.Count > 5) return "bad_message";
        if (_vm.AudioOwner is { } other && other != this ||
            Saved.Virtual == true && (!Selected || !Saved.IPhone)) return "conflict";
        var seen = Saved.Received.GetValueOrDefault(_device);
        var changed = false;
        string? readerError = null;
        foreach (var (key, node) in edits.OrderBy(entry => (entry.Value as JsonObject)?.Number("n")))
        {
            if (node is not JsonObject item || item.Number("n") is not long n || n is < 1 or > 9007199254740991) return "bad_message";
            if (n <= seen) continue;
            var flag = item.Flag("value");
            var text = item.Text("value");
            switch (key)
            {
                case "owner" when text is "pc" or "phone":
                    if (Saved.Virtual == true) return "busy";
                    break;
                case "virtual" when flag.HasValue && SupportsVirtualMic:
                    break;
                case "free" when flag.HasValue:
                    if (Saved.Device != null && !Selected && Saved.Owner == "phone") return "conflict";
                    break;
                case "read" when flag.HasValue:
                    ReadAloud = flag.Value;
                    break;
                case "reader" when text != null:
                    // An unavailable reader must never block a later stop.
                    readerError = SelectReader(text);
                    if (readerError != null) continue;
                    break;
                default: return "bad_message";
            }
            var onPhone = _vm.ReadingOnPhone;
            _host.Store.Update(settings =>
            {
                var saved = settings.AudioChoices;
                saved.Received[_device] = n;
                switch (key)
                {
                    case "owner":
                        saved.Device = _device;
                        saved.Owner = text;
                        saved.FreeOnVirtual = false;
                        break;
                    case "virtual":
                        // The replies stay where they are read now.
                        if (flag == true) saved.PhoneOutputOnVirtual = onPhone;
                        else if (saved.Virtual == true) saved.KeepOutput();
                        saved.Device = _device;
                        saved.IPhone = true;
                        saved.Virtual = flag;
                        saved.ResumeVirtual = false;
                        if (flag == true) saved.FreeOnVirtual = true;
                        break;
                    case "free":
                        saved.Device = _device;
                        saved.Free = flag;
                        settings.FreeMic = flag == true;
                        saved.FreeOnVirtual = saved.Virtual == true;
                        if (!saved.FreeOnVirtual && saved.Owner == null) saved.Owner = "phone";
                        break;
                }
            });
            seen = n;
            changed |= key is "virtual" or "owner" or "free";
        }
        if (changed && _peer != null) _vm.ApplySavedAudio(this);
        return readerError;
    }
}
