using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

internal enum ScratchScope { Temp, ProjectCache }
internal delegate IScratchDirectory CreateScratch(string project, ScratchScope scope);

// Dispose only relinquishes ownership. Deletion requires a separate, positive decision.
internal interface IScratchDirectory : IDisposable
{
    string DirectoryPath { get; }
    void Remove(Func<bool> stillAllowed);
}

/// <summary>One instance per private dispatch. Neither names nor saved task IDs confer ownership.</summary>
internal sealed class TaskScratch(string project, CreateScratch create, Func<bool> active) : IDisposable
{
    internal const string Allocate = "allocate_scratch", Release = "release_scratch", Keep = "keep_scratch";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IScratchDirectory> _owned = [];
    private bool _closed;

    internal ToolResult Call(string name, JsonElement args, CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && active();
        lock (_gate)
        {
            if (_closed || !Current() || args.ValueKind != JsonValueKind.Object ||
                args.EnumerateObject().ToArray() is not [var field] || field.Value.ValueKind != JsonValueKind.String)
                return new("Inactive task or invalid scratch arguments.", true);

            var value = field.Value.GetString()!;
            if (name == Allocate && field.Name == "scope" && value is "temp" or "project_cache")
            {
                if (_owned.Count >= 16) return new("Too many outstanding scratch directories.", true);
                var handle = Guid.NewGuid().ToString("N");
                try
                {
                    var directory = create(project, value == "temp" ? ScratchScope.Temp : ScratchScope.ProjectCache);
                    if (!Current())
                    {
                        directory.Dispose();
                        return new("The task has stopped.", true);
                    }
                    _owned.Add(handle, directory);
                    return new(JsonSerializer.Serialize(new { handle, path = directory.DirectoryPath }));
                }
                catch (Exception e) when (StorageError(e))
                {
                    return new("Could not safely allocate scratch. Ordinary commands still require the usual approvals.", true);
                }
            }
            if (name is not (Release or Keep) || field.Name != "handle" || !_owned.Remove(value, out var owned))
                return new("Invalid or expired scratch handle for this task.", true);
            using (owned)
            {
                if (name == Keep) return new("Scratch retained.");
                return TryRemove(owned, Current) ? new("Scratch released.") :
                    new("Cleanup refused or incomplete. Inspect the retained files. Ordinary command approvals still apply.", true);
            }
        }
    }

    internal void Complete(string answer, Func<string?> currentProject)
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            foreach (var directory in _owned.Values)
            {
                // Even a successful report may link to an output, including via a relative path.
                if (!answer.Contains(Path.GetFileName(directory.DirectoryPath), StringComparison.OrdinalIgnoreCase))
                    TryRemove(directory, () => currentProject() == project);
            }
            CloseHandles();
        }
    }

    private static bool StorageError(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException
        or NotSupportedException or System.Security.SecurityException or System.ComponentModel.Win32Exception;

    private static bool TryRemove(IScratchDirectory directory, Func<bool> allowed)
    {
        try
        {
            if (!allowed()) return false;
            directory.Remove(allowed);
            return true;
        }
        catch (Exception e) when (StorageError(e))
        {
            Log.Info($"Scratch cleanup stopped ({e.GetType().Name}) for {directory.DirectoryPath}.");
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            CloseHandles();
        }
    }

    private void CloseHandles()
    {
        foreach (var directory in _owned.Values) directory.Dispose();
        _owned.Clear();
    }
}
