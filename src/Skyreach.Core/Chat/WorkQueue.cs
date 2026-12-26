namespace Skyreach.Core.Chat;

/// <summary>
/// Who may use a checkout or the desktop now, whichever agent it is. First come, first served. A ticket gets everything it needs at once, so two of them can
/// never wait for each other.
/// </summary>
/// <param name="together">Two owners that may use the same thing, because something else already keeps them in order.</param>
internal sealed class WorkQueue<T>(Func<T, T, bool> together) where T : class
{
    /// <param name="Shared">It only reads, so others that only read can use it too.</param>
    internal sealed record Claim(string Key, bool Shared = false);

    private readonly Lock _gate = new();
    private readonly List<Ticket> _tickets = [];

    internal sealed class Ticket(WorkQueue<T> queue, T owner, IReadOnlyList<Claim> claims) : IDisposable
    {
        internal readonly TaskCompletionSource Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IReadOnlyList<Claim> Claims => claims;
        public T Owner => owner;
        public bool Granted => Turn.Task.IsCompleted;
        public Task WaitAsync(CancellationToken token) => Turn.Task.WaitAsync(token);
        /// <summary>The one it waits for now, or null.</summary>
        public T? Blocker { get { lock (queue._gate) return Granted ? null : queue.Before(this)?.Owner; } }
        public void Dispose() => queue.Leave(this);
    }

    public Ticket Enter(T owner, params IReadOnlyList<Claim> claims)
    {
        var ticket = new Ticket(this, owner, claims);
        lock (_gate)
        {
            _tickets.Add(ticket);
            Grant();
        }
        return ticket;
    }

    /// <summary>Someone uses this, or waits to.</summary>
    public bool IsTaken(string key)
    {
        lock (_gate) return _tickets.Any(t => t.Claims.Any(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase)));
    }

    private void Leave(Ticket ticket)
    {
        lock (_gate)
            if (_tickets.Remove(ticket)) Grant();
    }

    private void Grant()
    {
        foreach (var ticket in _tickets.Where(t => !t.Granted).ToList())
            if (Before(ticket) == null) ticket.Turn.TrySetResult();
    }

    private Ticket? Before(Ticket ticket) => _tickets.TakeWhile(t => t != ticket).FirstOrDefault(t => Conflict(t, ticket));

    private bool Conflict(Ticket a, Ticket b) => !together(a.Owner, b.Owner)
        && a.Claims.Any(x => b.Claims.Any(y => !(x.Shared && y.Shared) && x.Key.Equals(y.Key, StringComparison.OrdinalIgnoreCase)));
}
