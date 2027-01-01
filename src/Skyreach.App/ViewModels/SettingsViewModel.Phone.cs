using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using Skyreach.App.Services;
using Skyreach.Core.Phone;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>A paired phone in the list.</summary>
public sealed record PhoneRow(string Id, string Name, string Info, bool Connected)
{
    public string RemoveLabel => T("Remove {0}", Name);
}

/// <summary>Phones that may use this PC.</summary>
public sealed partial class SettingsViewModel
{
    private PhoneAccess? Phones => _host.Phones;

    [ObservableProperty] private bool _phoneAccess;
    [ObservableProperty] private string _phoneSignalUrl = "";
    [ObservableProperty] private string _phoneStatus = "";
    [ObservableProperty] private bool _phoneFailed, _phoneReady;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowPairButton))] private bool _canPair;
    [ObservableProperty] private Bitmap? _pairingPicture;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsPairing), nameof(ShowPairButton))] private string _pairingCode = "";
    [ObservableProperty] private string _pairingUntil = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AsksForPhone), nameof(ShowPairButton))] private string _phoneQuestion = "";
    [ObservableProperty] private string _phoneQuestionCode = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPhones))] private IReadOnlyList<PhoneRow> _phoneRows = [];
    public bool IsPairing => PairingCode.Length > 0;
    public bool AsksForPhone => PhoneQuestion.Length > 0;
    public bool ShowPairButton => CanPair && !IsPairing && !AsksForPhone;
    public bool HasPhones => PhoneRows.Count > 0;

    private void LoadPhones()
    {
        (PhoneAccess, PhoneSignalUrl) = (S.PhoneAccess, S.PhoneSignalUrl);
        if (Phones is { } phones) phones.Changed += ShowPhones;
        ShowPhones();
    }

    private void LeavePhones()
    {
        if (Phones is not { } phones) return;
        phones.Changed -= ShowPhones;
        // The code is a key. It ends with the window that shows it.
        if (phones.Pairing != null) phones.StopPairing();
    }

    private void ShowPhones()
    {
        var phones = Phones;
        CanPair = PhoneReady = phones is { IsOn: true, IsReached: true };
        PhoneFailed = S.PhoneAccess && phones is { Problem.Length: > 0, IsReached: false };
        PhoneStatus = !S.PhoneAccess ? T("Off. No phone can connect.") : phones == null ? "" : string.Join("\n", new[] { Ways(phones), T(phones.Problem) }.Where(t => t.Length > 0));
        PhoneRows = (phones?.Phones ?? []).Select(p => new PhoneRow(p.Phone.Id, p.Phone.Name, string.Join(" · ", p.Connected ? T("Connected directly, end-to-end encrypted") : T("Not connected"), T("Paired {0}", p.Phone.Paired.ToLocalTime().ToString("d", OverlayViewModel.Culture)), PhoneKeys.Short(p.Phone.Id)), p.Connected)).ToList();
        var code = phones?.Pairing?.ToUri() ?? "";
        if (code != PairingCode)
        {
            PairingPicture = code.Length == 0 ? null : DrawPairingCode(code);
            PairingUntil = phones?.Pairing is { } pairing ? T("Works once, until {0}.", pairing.Expires.ToLocalTime().ToString("t", OverlayViewModel.Culture)) : "";
            PairingCode = code;
        }
        PhoneQuestion = phones?.Request is { } request ? T("Let “{0}” use Skyreach on this PC?", request.Name) : "";
        PhoneQuestionCode = phones?.Request?.Code ?? "";
    }

    /// <summary>How phones reach this PC now.</summary>
    private static string Ways(PhoneAccess phones)
    {
        var ways = new List<string>();
        if (phones.IsOpenInNetwork) ways.Add(T("in this network"));
        if (phones.IsOpenForBluetooth) ways.Add(T("nearby with Bluetooth"));
        if (phones.IsServiceReached) ways.Add(T("elsewhere with the signaling service"));
        return ways.Count > 0 ? T("Ready for paired phones: {0}.", string.Join(T(", "), ways)) : phones.Problem.Length > 0 ? "" : T("Getting ready…");
    }

    internal static Bitmap DrawPairingCode(string code)
    {
        using var data = QRCodeGenerator.GenerateQrCode(code, QRCodeGenerator.ECCLevel.L);
        using var picture = new MemoryStream(new PngByteQRCode(data).GetGraphic(6));
        return new Bitmap(picture);
    }

    partial void OnPhoneAccessChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.PhoneAccess = value);
        Phones?.Apply();
        ShowPhones();
    }

    /// <summary>After the box was left, so that it does not connect to half an address.</summary>
    [RelayCommand]
    private void ApplyPhoneSignalUrl()
    {
        if (PhoneSignalUrl.Trim() == S.PhoneSignalUrl) return;
        Save(s => s.PhoneSignalUrl = PhoneSignalUrl.Trim());
        Phones?.Apply();
        ShowPhones();
    }

    [RelayCommand] private void PairPhone() => Phones?.StartPairing();
    [RelayCommand] private void StopPairing() => Phones?.StopPairing();
    [RelayCommand] private void AcceptPhone() => Phones?.Answer(true);
    [RelayCommand] private void RefusePhone() => Phones?.Answer(false);
    [RelayCommand] private void RemovePhone(PhoneRow phone) => Phones?.Revoke(phone.Id);
}
