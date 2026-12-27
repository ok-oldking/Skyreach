using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>A phone that the user let in on this PC.</summary>
public sealed record PairedPhone(string Id, string Name, string Key, DateTime Paired);

/// <summary>The phones that may connect, and those that may no longer. Public keys and names only.</summary>
internal sealed class PhoneDevices
{
    private sealed record Saved(List<PairedPhone> Phones, List<string> Revoked);
    private readonly string _path;
    private readonly Lock _gate = new();
    private Saved _saved = new([], []);

    public event Action? Changed;

    public PhoneDevices(string path)
    {
        _path = path;
        if (!File.Exists(path)) return;
        try
        {
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) is { Phones: not null, Revoked: not null } saved)
                // A key that does not fit its ID was changed by hand.
                _saved = saved with { Phones = saved.Phones.Where(p => PhoneKeys.IdOf(p.Key) == p.Id).ToList() };
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { Log.Warning($"The paired phones could not be read ({error.GetType().Name})."); }
    }

    public IReadOnlyList<PairedPhone> All { get { lock (_gate) return [.. _saved.Phones]; } }
    public PairedPhone? Find(string id) { lock (_gate) return _saved.Phones.FirstOrDefault(p => p.Id == id); }
    /// <summary>It was paired before. That is told to the phone, so that its user knows what to do.</summary>
    public bool WasRevoked(string id) { lock (_gate) return _saved.Revoked.Contains(id); }

    public void Add(PairedPhone phone) => Change(s => new([.. s.Phones.Where(p => p.Id != phone.Id), phone], s.Revoked.Where(id => id != phone.Id).ToList()));

    public void Revoke(string id) => Change(s => new(s.Phones.Where(p => p.Id != id).ToList(), [.. s.Revoked.Where(r => r != id).TakeLast(99), id]));

    private void Change(Func<Saved, Saved> change)
    {
        lock (_gate)
        {
            var next = change(_saved);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // A phone that was taken away must stay away, also after a crash in between.
            File.WriteAllText(_path + ".new", JsonSerializer.Serialize(next));
            File.Move(_path + ".new", _path, overwrite: true);
            _saved = next;
        }
        Changed?.Invoke();
    }
}
