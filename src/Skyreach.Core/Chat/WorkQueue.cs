namespace Skyreach.Core.Chat;

/// <summary>
/// Who may use a checkout or the desktop now, whichever agent it is. First come, first served. A ticket gets everything it needs at once, so two of them can
/// never wait for each other.
/// </summary>
/// <param name="together">Two owners that may use the same thing, because something else already keeps them in order.</param>
internal sealed class WorkQueue<T>(Func<T, T, bool> together) where T : class
{
    /// <param name="Shared">It only reads, so others that only read can use it too.</param>
    /// <param name="Path">The real path of a checkout or folder, or "" for what no other folder can overlap.</param>
    /// <param name="Tree">Everything in the folder, whatever is below it, so it also conflicts with what lies above or below.</param>
    internal sealed record Claim(string Key, bool Shared = false, string Path = "", bool Tree = false);

    private readonly Lock _gate = new();
    private readonly List<Ticket> _tickets = [];

    internal sealed class Ticket(WorkQueue<T> queue, T owner, IReadOnlyList<Claim> claims, bool merge) : IDisposable
    {
        internal bool Merge => merge;
        internal readonly TaskCompletionSource Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IReadOnlyList<Claim> Claims => claims;
        public T Owner => owner;
        public bool Granted => Turn.Task.IsCompleted;
        public Task WaitAsync(CancellationToken token) => Turn.Task.WaitAsync(token);
        /// <summary>The one it waits for now, or null.</summary>
        public T? Blocker { get { lock (queue._gate) return Granted ? null : queue.Before(this)?.Owner; } }
        public void Dispose() => queue.Leave(this);
    }

    public Ticket Enter(T owner, params IReadOnlyList<Claim> claims) => Enter(owner, claims, false);

    /// <summary>Reserve the checkout ahead of waiting writers, never ahead of a granted ticket.</summary>
    public Ticket EnterMerge(T owner, Claim checkout) => Enter(owner, [checkout], true);

    private Ticket Enter(T owner, IReadOnlyList<Claim> claims, bool merge)
    {
        var ticket = new Ticket(this, owner, claims, merge);
        lock (_gate)
        {
            // Granted tickets can be interleaved with waiters for unrelated resources.
            var waiting = merge ? _tickets.Where(t => !t.Granted).ToList() : null;
            if (waiting != null) _tickets.RemoveAll(t => !t.Granted);
            _tickets.Add(ticket);
            if (waiting != null) _tickets.AddRange(waiting);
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

    // A reader can overtake a waiting writer, so whoever is granted counts wherever it stands.
    private Ticket? Before(Ticket ticket) => _tickets.TakeWhile(t => t != ticket).Where(t => t.Granted || !Overtakes(ticket, t))
        .Concat(_tickets.Where(t => t != ticket && t.Granted)).FirstOrDefault(t => Conflict(t, ticket));

    // While a merge keeps a writer waiting anyway, that writer does not hold up what only reads.
    private bool Overtakes(Ticket reader, Ticket writer) => reader.Claims.All(c => c.Shared) && _tickets.Any(t => t is { Merge: true, Granted: true } && Conflict(t, writer));

    private bool Conflict(Ticket a, Ticket b) => !together(a.Owner, b.Owner)
        && a.Claims.Any(x => b.Claims.Any(y => !(x.Shared && y.Shared) && (x.Key.Equals(y.Key, StringComparison.OrdinalIgnoreCase)
            || (x.Tree || y.Tree) && x.Path.Length > 0 && y.Path.Length > 0 && (RepoWorktrees.IsUnder(x.Path, y.Path) || RepoWorktrees.IsUnder(y.Path, x.Path)))));
}
