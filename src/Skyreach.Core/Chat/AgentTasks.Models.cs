using System.Collections.Concurrent;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>The model and thinking level that the user chose for each app, as tasks use them.</summary>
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
    private readonly ConcurrentDictionary<string, ModelChoice> _sideChoices = new();
    public static readonly ModelChoice DefaultSideModel = new(AgentModels.OfTier(AgentModels.Economy), "medium");
    public void ChooseSide(string app, ModelChoice choice) => _sideChoices[app] = choice;
    internal ModelChoice SideChoice(string app) => _sideChoices.GetValueOrDefault(app) ?? (app == Dsh.DshBackend.Id ? Choice(app) : DefaultSideModel);

    private readonly ConcurrentDictionary<string, ModelList> _models = new();
    private readonly ConcurrentDictionary<string, ModelChoice> _choices = new();

    /// <summary>A new list of an app's models was read. Settings show the same models that tasks get. Can come from any thread.</summary>
    public event Action<string, AgentModels>? ModelsRead;

    /// <summary>Applies to the next task, also to one that already waits for another one.</summary>
    public void Choose(string app, ModelChoice choice) => _choices[app] = choice;
    internal ModelChoice Choice(string app) => _choices.GetValueOrDefault(app) ?? new();

    public async Task<AgentModels> ModelsAsync(string app, bool refresh, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        token = lifetime.Token;
        var list = _models.GetOrAdd(app, _ => new());
        await list.Reading.WaitAsync(token);
        try
        {
            if (!refresh && list.Models is { } known && DateTime.UtcNow - list.Read < ModelsKeep) return known;
            if (app == Dsh.DshBackend.Id) list.Models = null;
            var models = IsCodex(app) ? await AgentModels.ReadCodexAsync((method, parameters) => QueryAsync(app, method, parameters, token))
                : await (_others.FirstOrDefault(o => o.App == app) ?? throw new AgentError(IsClaude(app) ? ClaudeAccounts.Missing(app) : "Skyreach does not support this app.")).ModelsAsync(token);
            (list.Models, list.Read) = (models, DateTime.UtcNow);
            Log.Info($"Models of {app}: {models.Models.Count}, tiers: {string.Join(", ", models.Tiers.Select(t => $"{t.Key}={t.Value.Id}"))}");
            ModelsRead?.Invoke(app, models);
            return models;
        }
        finally { list.Reading.Release(); }
    }

    private static ModelChoice Merge(ModelChoice basis, ModelChoice patch)
    {
        static string Field(string value, string fallback) => value switch { "" => fallback, "default" => "", _ => value };
        return new(Field(patch.Model, basis.Model), Field(patch.Effort, basis.Effort));
    }

    private ModelChoice Effective(AgentTask task) =>
        Merge(IsOwn(task.Folder) ? SideChoice(task.App) : Choice(task.App), task.Overrides);

    private ModelChoice DisplayChoice(AgentTask task)
    {
        var choice = task.Run is { } run ? new ModelChoice(run.Name, run.Effort)
            : task.IsDraft || task.After != null || task.ResumeAt != null || Unstarted(task) ? Effective(task) : new();
        if (task.Actual is not { } use) return choice;
        var actual = task.App == Dsh.DshBackend.Id ? Listed(task, use.Model)?.Name ?? use.Model : use.Model;
        return new(actual.Length > 0 ? actual : choice.Model,
            use.Effort.Length > 0 ? use.Effort : use.Kept.Length > 0 ? "" : choice.Effort);
    }

    /// <summary>
    /// What this task has to run on, or null when nothing was chosen. Apps take an unknown model or level without an error and then use another one,
    /// so everything is checked with the app's own list first.
    /// </summary>
    private async Task ChooseModelAsync(AgentTask task, CancellationToken token)
    {
        task.Run = null;
        if (IsOwn(task.Folder) && task.Overrides.IsDefault && task.App != Dsh.DshBackend.Id)
        {
            await ChooseSideModelAsync(task, token);
            return;
        }
        var choice = Effective(task);
        if (choice.IsDefault) return;
        AgentModels models;
        try { models = await ModelsAsync(task.App, false, token); }
        catch (Exception error) when (error is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
        {
            throw new AgentError($"Skyreach could not check the model chosen for {AppName(task.App)}. {(error is AgentError or ClaudeError or CodexAppServerException ? error.Message : "")} " +
                "Nothing was sent. The user can choose Default in Skyreach's settings under Chat to go on without a choice.");
        }
        task.Run = models.Resolve(choice, AppName(task.App));
        // A level without a model has to fit the one that the chat has.
        if (IsCodex(task.App) && task.Chat.Length > 0 && Unfit(task, (await QueryAsync(task.App, "thread/read", new { threadId = task.Chat, includeTurns = false }, token)).Prop("thread").Str("model")) is { } problem)
            throw new AgentError(problem);
        Log.Info($"Task {task.Id} model={(task.Run.Model.Length > 0 ? task.Run.Model : "default")} effort={(task.Run.Effort.Length > 0 ? task.Run.Effort : "default")}");
    }

    private async Task ChooseSideModelAsync(AgentTask task, CancellationToken token)
    {
        var choice = SideChoice(task.App);
        task.ModelNote = "";
        try
        {
            var models = await ModelsAsync(task.App, false, token);
            var model = models.Find(choice.Model);
            var effort = model == null ? "" : AgentModels.SideEffort(model, choice.Effort);
            task.Run = models.Resolve(choice with { Effort = effort }, AppName(task.App));
            if (choice.Effort.Length > 0 && choice.Effort != effort)
                task.ModelNote = $"{model?.Name} on {AppName(task.App)} does not support {choice.Effort}. " +
                    (effort.Length > 0 ? $"Using {effort} instead." : "Using the model without a thinking level.");
            Log.Info($"Side chat {task.Id} app={task.App} model={task.Run.Model} effort={task.Run.Effort}");
        }
        catch (Exception error) when (error is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception
            || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            SideWithoutChoice(task, error);
        }
    }

    /// <summary>The turn ended before it began, because the account cannot use the chosen model.</summary>
    private bool ModelRefused(AgentTask task, RelayResult result)
    {
        if (task.Run is not { Id.Length: > 0 } run || result is not { Sent: true, Unsure: false, Answer: "", Error: { } error } || !string.IsNullOrEmpty(task.Relay?.Written)) return false;
        lock (_gate) if (task.Added.Any(a => a.State != Delivery.NotSent)) return false;
        return error.Contains(run.Id, StringComparison.OrdinalIgnoreCase) && error.Contains("model", StringComparison.OrdinalIgnoreCase)
            && new[] { "not supported", "not exist", "not available", "not found", "not have access" }.Any(t => error.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private void SideWithoutChoice(AgentTask task, Exception error)
    {
        Log.Warning($"Side chat {task.Id} uses {task.App} defaults ({error.GetType().Name}).");
        var model = task.Run?.Label ?? SideChoice(task.App).Model;
        task.Run = null;
        task.Actual = null;
        task.ModelNote = $"Could not verify or use {model} on {AppName(task.App)}. Using that account's defaults for this side chat.";
    }

    private AgentModel? Listed(AgentTask task, string model) => _models.GetValueOrDefault(task.App)?.Models?.Models.FirstOrDefault(m => m.Id == model);

    private string? Unfit(AgentTask task, string model) => task.Run is not { Model.Length: 0, Effort: { Length: > 0 } effort } || model.Length == 0
        || Listed(task, model) is { } listed && listed.Efforts.Contains(effort) ? null
        : $"This chat runs on {Listed(task, model)?.Name ?? model}, and {AppName(task.App)} does not list the chosen thinking level {effort} for it. Nothing was sent. " +
          "The user can choose another level, or a model together with it, in Skyreach's settings under Chat.";

    /// <summary>Compare what the app says it uses with the choice. A difference is always told, never hidden.</summary>
    private void Used(AgentTask task, ModelUse use)
    {
        task.Actual = use;
        if (task.Run is not { } run)
        {
            Changed?.Invoke();
            return;
        }
        var sameModel = run.Id.Length == 0 || use.Model == run.Id;
        var sameEffort = run.Effort.Length == 0 || use.Effort == run.Effort || use is { Effort.Length: 0, Kept.Length: 0 };
        // Claude Code does not tell the level, and lowers one that the model lacks.
        if (run is { Id.Length: 0, Effort.Length: > 0 } && use is { Effort.Length: 0, Model.Length: > 0, Kept.Length: 0 } && Listed(task, use.Model)?.Efforts.Contains(run.Effort) == false) sameEffort = false;
        var note = "";
        if (!sameModel || !sameEffort)
        {
            var used = string.Join(" · ", new[] { use.Model.Length == 0 ? "" : Listed(task, use.Model)?.Name ?? use.Model, use.Effort }.Where(t => t.Length > 0));
            var reason = use.Kept.Length > 0 ? use.Kept : use.Model.Length == 0 ? $"{AppName(task.App)} did not say which model it used."
                : !sameModel ? $"{AppName(task.App)} used another model than Skyreach asked for." : $"The model of this chat does not have the chosen thinking level, so {AppName(task.App)} used another one.";
            note = $"The model choice was not confirmed for this task. {reason} Chosen: {run.Label}. " + (used.Length > 0 ? $"The chat uses: {used}." : "");
            note = note.Trim();
            Log.Warning($"Task {task.Id} does not use the chosen model app={task.App} chosen={run.Id} {run.Effort} used={use.Model} {use.Effort}");
        }
        if (!IsOwn(task.Folder)) task.ModelNote = note;
        else if (note.Length > 0 && !task.ModelNote.Contains(note, StringComparison.Ordinal))
            task.ModelNote = (task.ModelNote + " " + note).Trim();
        Changed?.Invoke();
    }
}
