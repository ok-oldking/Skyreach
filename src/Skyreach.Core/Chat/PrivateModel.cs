using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <param name="Rules">What the model has to do. Never holds anything about the user, because it can be on a command line.</param>
/// <param name="Text">The material, as JSON.</param>
/// <param name="Schema">The JSON schema of the answer.</param>
/// <param name="Careful">Worth more thinking than a quick look.</param>
public sealed record PrivateQuestion(string Rules, string Text, object Schema, byte[]? Png = null, bool Careful = false);

/// <summary>Asks one question outside of every chat. The model has no tools there, and nothing of it is kept.</summary>
public interface IPrivateModel : IAsyncDisposable
{
    Task<JsonElement> AskAsync(PrivateQuestion question, CancellationToken token);
}
