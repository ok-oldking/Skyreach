using System.Collections.Concurrent;

namespace Skyreach.Core.Chat.Dsh;

/// <summary>ACP resume restores context but does not replay messages. Keep only the chats Skyreach created.</summary>
internal sealed class DshStore(string directory)
{
    internal static DshStore Local() => new(Path.Combine(AppPaths.ConfigDirectory, "dsh-chats"));
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    internal SemaphoreSlim Gate(string id) => Locks.GetOrAdd(PathOf(id), _ => new(1, 1));
    private string PathOf(string id) => Path.Combine(directory, LocalProjects.Fingerprint(id) + ".json");

    internal sealed record Entry(string Place, string Task, DateTime At, ChatMessage Input, string Answer = "", string? Error = DshCli.Ended, bool Confirmed = false);
    internal sealed record Chat(string Id, string Folder, bool Main, bool ReadOnly, string Title, List<Entry> Entries)
    {
        internal DateTime Active => Entries.LastOrDefault()?.At ?? DateTime.MinValue;
        internal IEnumerable<PastMessage> Messages()
        {
            foreach (var e in Entries.Where(e => e.Confirmed))
            {
                yield return new(e.Place, e.At, e.Input);
                if (e.Answer.Length > 0) yield return new(e.Place, e.At, new("assistant", e.Answer));
            }
        }
        internal List<ChatMessage> History() => Messages().Select(m => CodexReply.Format(m.Message, Folder)).ToList();
    }

    internal Chat? Read(string id) => SavedFile.Read<Chat>(PathOf(id)) is { Entries: not null } chat && chat.Id == id ? chat : null;
    internal void Save(Chat chat)
    {
        if (!SavedFile.Write(PathOf(chat.Id), chat)) throw new AgentError("Could not save the DeepSeek Harness chat in Skyreach.");
    }

    internal IEnumerable<Chat> List(bool main) => !Directory.Exists(directory) ? [] :
        Directory.EnumerateFiles(directory, "*.json").Select(SavedFile.Read<Chat>).OfType<Chat>()
            .Where(s => s.Main == main && s.Entries is { Count: > 0 }).OrderByDescending(s => s.Active);

    internal PastChat Past(string id) => Read(id) is { Main: true } chat
        ? new(PastState.Read, chat.Messages().ToList()) : PastChat.Without(PastState.Missing);
}
