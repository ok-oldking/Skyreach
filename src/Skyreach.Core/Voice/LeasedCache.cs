namespace Skyreach.Core.Voice;

/// <summary>
/// Keeps loaded models for shared, concurrent use. Removing one never waits for its users:
/// the last of them disposes it.
/// </summary>
internal sealed class LeasedCache<T> : IDisposable where T : class, IDisposable
{
    private sealed class Entry(T value)
    {
        public readonly T Value = value;
        public int Users;
        public bool Retired;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];
    private bool _disposed;

    public TResult Use<TResult>(string key, Func<T> load, Func<T, TResult> use)
    {
        Entry entry;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out entry!)) _entries[key] = entry = new Entry(load());
            entry.Users++;
        }
        try { return use(entry.Value); }
        finally
        {
            bool last;
            lock (_lock) last = --entry.Users == 0 && entry.Retired;
            if (last) entry.Value.Dispose();
        }
    }

    public void Remove(string key)
    {
        bool idle;
        Entry? entry;
        lock (_lock)
        {
            if (!_entries.Remove(key, out entry)) return;
            entry.Retired = true;
            idle = entry.Users == 0;
        }
        if (idle) entry.Value.Dispose();
    }

    public void Dispose()
    {
        string[] keys;
        lock (_lock)
        {
            _disposed = true;
            keys = [.. _entries.Keys];
        }
        foreach (var key in keys) Remove(key);
    }
}
