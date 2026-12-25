using System.Text;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>
/// One private question per look. Antigravity saves every conversation, so it gets a temporary folder that is deleted afterwards. It has
/// none of the user's settings, servers or rules there, and a look ends as soon as it wants to use a tool.
/// </summary>
internal sealed class AntigravityObserver : IWindowObserver, IPrivateModel
{
    private const string Prefix = "Skyreach-watch-";
    internal Func<string, CancellationToken, Task<IAcp>> Connect { get; init; } = (data, token) =>
        AntigravityCli.StartAsync(AntigravityCli.PrivateCommand(AntigravityCli.Find() ?? throw new AgentError(AntigravityBackend.Missing), data, Path.Combine(data, "agy")), token);

    private IAcp? _agent;
    private string? _folder;

    public string LastReason { get; private set; } = "";

    public async Task<string?> CheckAsync(Observation observation, CancellationToken token)
    {
        (LastReason, var hint) = WindowHints.Read(await AskAsync(new(WindowHints.Rules, WindowHints.Describe(observation), WindowHints.Schema, observation.Frame.Png), token));
        return hint;
    }

    public async Task<JsonElement> AskAsync(PrivateQuestion question, CancellationToken token)
    {
        if (_agent is { HasEnded: true }) await DisposeAsync();
        if (_agent == null)
        {
            RemoveLeftovers();
            _folder = Directory.CreateTempSubdirectory(Prefix).FullName;
            _agent = await Connect(_folder, token);
        }
        var agent = _agent;
        // A new conversation for each look, so that one never leads to the next.
        var opened = await agent.CallAsync("session/new", new Dictionary<string, object>
        {
            ["cwd"] = _folder!, ["mcpServers"] = Array.Empty<object>(),
            ["_meta"] = new { antigravity = new { systemPrompt = new { append = question.Rules } } }
        }, token);
        var session = opened.Str("sessionId");
        if (Model(opened, question.Careful) is { } model) await agent.CallAsync("session/set_model", new { sessionId = session, modelId = model }, token);

        var answer = new StringBuilder();
        var acts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Read(JsonElement update)
        {
            if (update.Str("sessionUpdate") == "tool_call") acts.TrySetResult();
            if (update.Str("sessionUpdate") == "agent_message_chunk") lock (answer) answer.Append(update.Prop("content").Str("text"));
        }
        agent.Updated += Read;
        var done = false;
        try
        {
            var asked = agent.CallAsync("session/prompt", new
            {
                sessionId = session, prompt = new object?[]
                {
                    question.Png == null ? null : new { type = "image", mimeType = "image/png", data = Convert.ToBase64String(question.Png) },
                    new { type = "text", text = question.Text + "\n\nAnswer only with JSON of this schema, without a code block:\n" + JsonSerializer.Serialize(question.Schema) }
                }.OfType<object>()
            }, token);
            if (await Task.WhenAny(asked, acts.Task) != asked) throw new InvalidOperationException("The observer wanted to use a tool.");
            await asked;
            done = true;
        }
        finally
        {
            agent.Updated -= Read;
            // Nothing of a look that was given up may go on.
            if (!done) await DisposeAsync();
        }
        await agent.CallAsync("session/close", new { sessionId = session }, token);
        string text;
        lock (answer) text = answer.ToString();
        return Decision(text);
    }

    /// <summary>The fast model for focused work, with little thinking unless more is worth it. Null leaves the choice to Antigravity.</summary>
    internal static string? Model(JsonElement opened, bool careful = false)
    {
        var fast = opened.Prop("models").Items("availableModels").Select(m => m.Str("modelId")).Where(m => m.StartsWith("gemini-", StringComparison.Ordinal) && m.Contains("helium")).ToList();
        return fast.FirstOrDefault(m => m.EndsWith(careful ? "-medium" : "-low", StringComparison.Ordinal)) ?? fast.FirstOrDefault();
    }

    private static JsonElement Decision(string text)
    {
        var (start, end) = (text.IndexOf('{'), text.LastIndexOf('}'));
        try
        {
            if (start >= 0 && end > start && JsonSerializer.Deserialize<JsonElement>(text[start..(end + 1)]) is { ValueKind: JsonValueKind.Object } decision) return decision;
        }
        catch (JsonException) { }
        throw new InvalidOperationException(AntigravityTurn.Limit(text) ?? "Observation failed.");
    }

    /// <summary>Skyreach may have been killed before it could delete a folder.</summary>
    private static void RemoveLeftovers()
    {
        foreach (var folder in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(Prefix + "*").Where(d => DateTime.UtcNow - d.CreationTimeUtc > TimeSpan.FromDays(1)))
            Remove(folder.FullName);
    }

    private static bool Remove(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        var (agent, folder) = (_agent, _folder);
        (_agent, _folder) = (null, null);
        if (agent != null) await agent.DisposeAsync();
        if (folder == null) return;
        // Something it started can hold a file for a moment longer.
        for (var tries = 0; !Remove(folder); tries++)
        {
            if (tries == 10)
            {
                Log.Warning("Could not delete the temporary folder of the window observer. Skyreach tries again later.");
                return;
            }
            await Task.Delay(100);
        }
    }
}
