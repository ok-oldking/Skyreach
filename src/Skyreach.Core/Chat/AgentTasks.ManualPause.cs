namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // A project can stay paused without a single task left. Publish a new snapshot only
    // after saving it, independently of the per-task failure holds and their recovery.
    private readonly string _pausePath;
    private Dictionary<string, string> _manualPauses;

    public bool SetQueuePaused(string key, bool paused)
    {
        lock (_gate)
        {
            if (_closing || _denied || string.IsNullOrEmpty(key)) return false;
            if (_manualPauses.ContainsKey(key) == paused) return true;
            var next = new Dictionary<string, string>(_manualPauses, StringComparer.OrdinalIgnoreCase);
            if (paused)
            {
                var project = _tasks.FirstOrDefault(t => t.ProjectKey.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (project == null) return false;
                next.Add(key, FirstText(Path.GetFileName(Path.TrimEndingDirectorySeparator(project.Folder)), project.Folder));
            }
            else next.Remove(key);
            if (!SavedFile.Write(_pausePath, next)) return false;
            _manualPauses = next;
            WakeDevelopment();
        }
        Changed?.Invoke();
        return true;
    }

    private ToolResult ManualQueue(string target, bool pause)
    {
        lock (_gate)
        {
            if (_closing || _denied) return new(NotAllowed, true);
            var names = _tasks.Where(t => t.ProjectKey.Length > 0 && (t.Ended == null || t.Id == target))
                .DistinctBy(t => t.ProjectKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(t => t.ProjectKey, t => Path.GetFileName(Path.TrimEndingDirectorySeparator(t.Folder)), StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _manualPauses) names.TryAdd(pair.Key, pair.Value);
            var all = target == "all";
            var keys = names.Keys.Where(key => all || target.Length == 0 ||
                key.Equals(target, StringComparison.OrdinalIgnoreCase) || names[key].Equals(target, StringComparison.OrdinalIgnoreCase) ||
                _tasks.Any(t => t.ProjectKey == key && (t.Id == target || t.Folder.Equals(target, StringComparison.OrdinalIgnoreCase)))).ToArray();
            if (keys.Length == 0 || !all && keys.Length != 1)
                return new("Ask which project. Specify a unique name, path or task id. Projects: " + string.Join(", ", names.Values), true);
            var next = new Dictionary<string, string>(_manualPauses, StringComparer.OrdinalIgnoreCase);
            foreach (var key in keys)
                if (pause) next[key] = names[key];
                else next.Remove(key);
            if (!SavedFile.Write(_pausePath, next)) return new("Could not save the project queue.", true);
            _manualPauses = next;
            WakeDevelopment();
        }
        Changed?.Invoke();
        return new(pause ? "Project starts paused." : "Manual pause removed. Safety checks still apply.");
    }

    private bool ManuallyPaused(AgentTask task) => _manualPauses.ContainsKey(task.ProjectKey);
    private bool QueueBlocked(AgentTask task) => ManuallyPaused(task) || Blocker(task) != null;

    // Serial edits already wait before claiming their position. Independent turns (including
    // reads and explicit parallel work) have no such position. Recheck every turn at admission
    // to catch a pause while waiting for files or the desktop. Never park holding a ticket.
    private async Task<IDisposable?> AdmitAsync(AgentTask task, CancellationToken token)
    {
        if (task.ProjectKey.Length == 0) return await TakeTurnAsync(task, token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        while (true)
        {
            Task? changed = null;
            var notify = false;
            lock (_gate)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (_denied) throw new AgentError(NotAllowed);
                if (ManuallyPaused(task) && !Pending(task))
                {
                    if (!task.WaitingForResume)
                    {
                        task.WaitingForResume = true;
                        task.Delivery = Delivery.Queued;
                        if (!Save()) throw new AgentError("Could not save the project queue. Nothing was sent.");
                        notify = true;
                    }
                    changed = _developmentChanged.Task;
                }
                else if (task.WaitingForResume)
                {
                    task.WaitingForResume = false;
                    task.Delivery = Delivery.Sending;
                }
            }
            if (changed != null)
            {
                if (notify) Changed?.Invoke();
                await changed.WaitAsync(lifetime.Token);
                continue;
            }
            var turn = await TakeTurnAsync(task, token);
            lock (_gate)
                if (!ManuallyPaused(task)) return turn;
            turn?.Dispose();
        }
    }
}
