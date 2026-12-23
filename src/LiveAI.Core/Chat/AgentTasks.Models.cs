using System.Collections.Concurrent;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>The model and thinking level that the user chose for the tasks in each app.</summary>
public sealed partial class AgentTasks
{
    private sealed class ModelList
    {
        public readonly SemaphoreSlim Reading = new(1);
        public AgentModels? Models;
        public DateTime Read;
    }

    /// <summary>A tier follows a new version after this time at the latest.</summary>
    internal static TimeSpan ModelsKeep = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, ModelList> _models = new();
    private readonly ConcurrentDictionary<string, ModelChoice> _choices = new();

    /// <summary>A new list of an app's models was read. Settings show the same models that tasks get. Can come from any thread.</summary>
    public event Action<string, AgentModels>? ModelsRead;

    /// <summary>Applies to the next task, also to one that already waits for another one.</summary>
    public void Choose(string app, ModelChoice choice) => _choices[app] = choice;

    public async Task<AgentModels> ModelsAsync(string app, bool refresh, CancellationToken token)
    {
        var list = _models.GetOrAdd(app, _ => new());
        await list.Reading.WaitAsync(token);
        try
        {
            if (!refresh && list.Models is { } known && DateTime.UtcNow - list.Read < ModelsKeep) return known;
            var models = app == Codex ? await CodexModelsAsync(token)
                : await (_others.FirstOrDefault(o => o.App == app) ?? throw new AgentError("LiveAI does not support this app.")).ModelsAsync(token);
            (list.Models, list.Read) = (models, DateTime.UtcNow);
            Log.Info($"Models of {app}: {models.Models.Count}, tiers: {string.Join(", ", models.Tiers.Select(t => $"{t.Key}={t.Value.Id}"))}");
            ModelsRead?.Invoke(app, models);
            return models;
        }
        finally { list.Reading.Release(); }
    }

    private async Task<AgentModels> CodexModelsAsync(CancellationToken token)
    {
        var listed = new List<System.Text.Json.JsonElement>();
        string? cursor = null;
        do
        {
            var page = await QueryAsync("model/list", new { cursor }, token);
            listed.AddRange(page.Items("data"));
            cursor = page.Str("nextCursor");
        } while (cursor.Length > 0);
        return listed.Count > 0 ? AgentModels.Codex(listed) : throw new AgentError("Codex did not tell which models it offers. Update it or sign in again.");
    }

    /// <summary>
    /// What this task has to run on, or null when nothing was chosen. Apps take an unknown model or level without an error and then use another one,
    /// so everything is checked with the app's own list first.
    /// </summary>
    private async Task ChooseModelAsync(AgentTask task, CancellationToken token)
    {
        task.Run = null;
        // A side chat is LiveAI's own and works with what Codex is set to.
        if (IsOwn(task.Folder) || !_choices.TryGetValue(task.App, out var choice) || choice.IsDefault) return;
        AgentModels models;
        try { models = await ModelsAsync(task.App, false, token); }
        catch (Exception error) when (error is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
        {
            throw new AgentError($"LiveAI could not check the model chosen for {AppName(task.App)}. {(error is AgentError or ClaudeError or CodexAppServerException ? error.Message : "")} " +
                "Nothing was sent. The user can choose Default in LiveAI's settings under Chat to send tasks without a choice.");
        }
        task.Run = models.Resolve(choice, AppName(task.App));
        // A level without a model has to fit the one that the chat has.
        if (task.App == Codex && task.Chat.Length > 0 && Unfit(task, (await QueryAsync("thread/read", new { threadId = task.Chat, includeTurns = false }, token)).Prop("thread").Str("model")) is { } problem)
            throw new AgentError(problem);
        Log.Info($"Task {task.Id} model={(task.Run.Model.Length > 0 ? task.Run.Model : "default")} effort={(task.Run.Effort.Length > 0 ? task.Run.Effort : "default")}");
    }

    private AgentModel? Listed(AgentTask task, string model) => _models.GetValueOrDefault(task.App)?.Models?.Models.FirstOrDefault(m => m.Id == model);

    private string? Unfit(AgentTask task, string model) => task.Run is not { Model.Length: 0, Effort: { Length: > 0 } effort } || model.Length == 0
        || Listed(task, model) is { } listed && listed.Efforts.Contains(effort) ? null
        : $"This chat runs on {Listed(task, model)?.Name ?? model}, and {AppName(task.App)} does not list the chosen thinking level {effort} for it. Nothing was sent. " +
          "The user can choose another level, or a model together with it, in LiveAI's settings under Chat.";

    /// <summary>Compare what the app says it uses with the choice. A difference is always told, never hidden.</summary>
    private void Used(AgentTask task, ModelUse use)
    {
        if (task.Run is not { } run) return;
        var sameModel = run.Id.Length == 0 || use.Model == run.Id;
        var sameEffort = run.Effort.Length == 0 || use.Effort == run.Effort || use is { Effort.Length: 0, Kept.Length: 0 };
        // Claude Code does not tell the level, and lowers one that the model lacks.
        if (run is { Id.Length: 0, Effort.Length: > 0 } && use is { Effort.Length: 0, Model.Length: > 0, Kept.Length: 0 } && Listed(task, use.Model)?.Efforts.Contains(run.Effort) == false) sameEffort = false;
        var note = "";
        if (!sameModel || !sameEffort)
        {
            var used = string.Join(" · ", new[] { use.Model.Length == 0 ? "" : Listed(task, use.Model)?.Name ?? use.Model, use.Effort }.Where(t => t.Length > 0));
            var reason = use.Kept.Length > 0 ? use.Kept : use.Model.Length == 0 ? $"{AppName(task.App)} did not say which model it used."
                : !sameModel ? $"{AppName(task.App)} used another model than LiveAI asked for." : $"The model of this chat does not have the chosen thinking level, so {AppName(task.App)} used another one.";
            note = $"The choice in LiveAI's settings was not confirmed for this task. {reason} Chosen: {run.Label}. " + (used.Length > 0 ? $"The chat uses: {used}." : "");
            note = note.Trim();
            Log.Warning($"Task {task.Id} does not use the chosen model app={task.App} chosen={run.Id} {run.Effort} used={use.Model} {use.Effort}");
        }
        task.ModelNote = note;
        Changed?.Invoke();
    }
}
