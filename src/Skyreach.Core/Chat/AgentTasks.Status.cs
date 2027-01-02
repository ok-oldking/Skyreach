namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    internal sealed record StatusMemory
    {
        public Dictionary<string, string> Needs { get; init; } = [];
        /// <summary>The unfinished files of ended tasks. Nothing is added to an entry later, and an empty one is final.</summary>
        public Dictionary<string, string[]> Left { get; init; } = [];
        /// <summary>A snapshot of the checkout as each of these tasks left it. What changed there after that is not their work.</summary>
        public Dictionary<string, string> Ends { get; init; } = [];
    }

    private StatusMemory? _memory;
    private string MemoryPath => Path.Combine(Path.GetDirectoryName(_path)!, "task-status.json");
    private StatusMemory Memory => _memory ??= SavedFile.Read<StatusMemory>(MemoryPath) ?? new();

    private bool Remember()
    {
        if (_closing) return false;
        var memory = Memory;
        if (_started != 0)
        {
            var known = _tasks.Select(t => t.Id).ToHashSet();
            foreach (var id in memory.Left.Keys.Where(id => !known.Contains(id)).ToList()) memory.Left.Remove(id);
            foreach (var id in memory.Ends.Keys.Where(id => !known.Contains(id)).ToList()) memory.Ends.Remove(id);
            foreach (var id in memory.Needs.Keys.Where(id => _tasks.All(t => t.Id != id || t.Ended != null)).ToList()) memory.Needs.Remove(id);
        }
        return SavedFile.Write(MemoryPath, memory);
    }

    private AgentTask? WorkerOf(BranchMerge merge) => _tasks.LastOrDefault(t => !t.Read && MergeOf(t)?.Id == merge.Id);
}
