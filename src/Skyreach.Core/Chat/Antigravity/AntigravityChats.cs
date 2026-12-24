using System.Diagnostics;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>What Skyreach's main chat has to know about saved conversations while no process of its own has them open.</summary>
internal interface IAntigravityChats
{
    /// <summary>The conversations in a folder, newest first.</summary>
    List<OtherChat> List(string folder);
    /// <summary>Changes with each step of a conversation. Null when that cannot be told.</summary>
    long? LastStep(string id);
    /// <summary>The number of its last step if an error ended the work there, otherwise null.</summary>
    long? Failed(string id);
    /// <summary>Another program works in it now.</summary>
    bool Busy(string id);
    /// <summary>Its last turn ended with an answer.</summary>
    bool Answered(string id);
}

internal sealed class AntigravityChats(AntigravityStore store) : IAntigravityChats
{
    /// <summary>A program that was killed leaves its conversation marked as running.</summary>
    private static readonly TimeSpan Forgotten = TimeSpan.FromMinutes(5);

    public static AntigravityChats Local() => new(AntigravityStore.OfCli(AntigravityStore.LocalFolder));

    public List<OtherChat> List(string folder) => Read(store.List, [])
        .Where(c => string.Equals(Path.TrimEndingDirectorySeparator(c.Folder), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase)).ToList();

    public long? LastStep(string id) => Read<long?>(() => store.LastStep(id), null);

    public long? Failed(string id) => Read(() => store.Failed(id), null);

    public bool Busy(string id) => Read(() => store.Busy(id) && DateTime.UtcNow - store.Written(id) < Forgotten, false) && Runs();

    public bool Answered(string id) => Read(() => store.Latest(id) is { Ended: true, Stopped: false, Answer.Length: > 0 }, false);

    private static bool Runs()
    {
        var found = Process.GetProcessesByName("agy");
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    private static T Read<T>(Func<T> read, T missing)
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not read Antigravity's conversations ({error.Message}).");
            return missing;
        }
    }
}
