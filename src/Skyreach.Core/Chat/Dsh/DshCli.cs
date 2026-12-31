using System.Diagnostics;
using System.Text.Json;

namespace Skyreach.Core.Chat.Dsh;

internal static class DshCli
{
    internal const string Name = "DeepSeek Harness";
    internal const string Missing = "Install DeepSeek Harness with the dsh command line program, then reconnect.";
    internal const string Unavailable = "Could not start DeepSeek Harness ACP. Check that dsh acp --help works and update DeepSeek Harness.";
    internal const string Auth = "DeepSeek Harness could not authenticate. Sign in to DeepSeek Harness and choose an authorized model in Skyreach, or configure the official DSH CLI for its API key route.";
    internal const string Ended = "DeepSeek Harness ended before confirming the reply. Check the conversation before retrying.";
    internal const string Failed = "DeepSeek Harness could not complete the request. Check the DSH model and account.";
    internal const string Refused = "DeepSeek Harness requested permission. Skyreach declined the action.";
    internal const string Images = "This DeepSeek Harness connection does not accept images. Select a model with image support or remove the images.";
    internal const string Model = "DeepSeek Harness could not confirm this model or thinking level. Refresh the list and choose an available model.";
    internal const string NoModels = "No authorized DeepSeek Harness models. Sign in or configure a provider in DeepSeek Harness, then refresh the model list.";
    internal const string Gone = "DeepSeek Harness could not resume this chat in its original folder. Start a new chat.";
    internal static readonly AcpConnection.Errors Errors = new(Name, Unavailable, Auth, Ended);

    internal static string? Find() => InstalledAgents.Hidden ? null : Find(Environment.GetEnvironmentVariable("PATH") ?? "", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static string? Find(string path, string localData) =>
        path.Split(Path.PathSeparator).Select(f => f.Trim().Trim('"'))
            .Append(Path.Combine(localData, "Programs", Name, "resources", "runtime", "cli", "bin"))
            .Where(Path.IsPathFullyQualified)
            .SelectMany(folder => (OperatingSystem.IsWindows() ? new[] { "dsh.exe", "dsh.cmd" } : ["dsh"]).Select(file => Path.Combine(folder, file)))
            .FirstOrDefault(File.Exists);

    internal static ProcessStartInfo Command(string exe, string folder, bool readOnly, bool task, bool help = false, string? home = null)
    {
        ProcessStartInfo command;
        var batch = OperatingSystem.IsWindows() && exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        if (batch)
        {
            // Expand the quoted path once, with delayed expansion and AutoRun disabled. Only fixed switches follow.
            command = CliProcess.Command(Path.Combine(Environment.SystemDirectory, "cmd.exe"), folder, "/d", "/v:off", "/c", "%SKYREACH_DSH_CLI%", "acp");
            command.Environment["SKYREACH_DSH_CLI"] = '"' + exe + '"';
        }
        else command = CliProcess.Command(exe, folder, "acp");
        if (help) command.ArgumentList.Add("--help");
        else
        {
            home ??= Environment.GetEnvironmentVariable("DSH_HOME");
            if (string.IsNullOrWhiteSpace(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
            if (File.Exists(Path.Combine(home, "profiles", "desktop", "cordis.patch.yml")))
            {
                var patch = Path.Combine(AppContext.BaseDirectory, "Chat", "Dsh", "desktop-models.patch.yml");
                command.ArgumentList.Add("--patch");
                if (batch)
                {
                    command.Environment["SKYREACH_DSH_PATCH"] = '"' + patch + '"';
                    command.ArgumentList.Add("%SKYREACH_DSH_PATCH%");
                }
                else command.ArgumentList.Add(patch);
            }
        }
        // A read-only parent must not become writable when it asks for a project task.
        if (!readOnly && command.Environment.TryGetValue("DSH_PERMISSION_MODE", out var inherited) && inherited == "read-only")
            throw new AgentError("DeepSeek Harness is configured for read-only access. Start a read-only task.");
        command.Environment["DSH_PERMISSION_MODE"] = readOnly ? "read-only" : "workspace-write";
        if (task) command.Environment[CliProcess.TaskVariable] = "1";
        return command;
    }

    internal delegate Task<IAcp> Connect(string folder, bool readOnly, bool task, CancellationToken token);

    internal static Task<IAcp> StartAsync(string folder, bool readOnly, bool task, CancellationToken token) =>
        AcpConnection.StartAsync(Command(Find() ?? throw new AgentError(Missing), folder, readOnly, task), Errors, token, keepTree: true);

    // Never log an untrusted error body, tool arguments, a server URL or a prompt.
    internal static string Error(Exception error)
    {
        if (error is AgentError) return error.Message;
        if (error is OperationCanceledException) return "Stopped";
        if (error is IOException) return Ended;
        if (error is AcpException rpc)
        {
            var text = rpc.Message.ToLowerInvariant();
            if (text.Contains("credential") || text.Contains("api key") || text.Contains("api_key") ||
                text.Contains("sign in") || text.Contains("sign_in") || text.Contains("authenticat") || text.Contains("401")) return Auth;
            if (text.Contains("image")) return Images;
            if (text.Contains("session") && (text.Contains("cwd") || text.Contains("not found") || text.Contains("does not exist"))) return Gone;
            if (text.Contains("model") && (text.Contains("unsupported") || text.Contains("not available"))) return Model;
        }
        return Failed;
    }

    internal static AgentModels Models(JsonElement response)
    {
        var effort = Option(response, "reasoning_effort");
        var levels = Values(effort).Select(v => v.Id).ToArray();
        var current = Option(response, "model").Str("currentValue");
        var models = Values(Option(response, "model")).Select(v => new AgentModel(v.Id, v.Name, v.Id == current ? levels : [])).ToList();
        return new(models, new Dictionary<string, AgentModel>(), levels);

        static IEnumerable<(string Id, string Name)> Values(JsonElement option)
        {
            foreach (var group in option.Items("options"))
            {
                var nested = group.Prop("options").ValueKind == JsonValueKind.Array;
                foreach (var value in nested ? group.Items("options") : [group])
                    if (value.Str("value") is { Length: > 0 } id)
                        yield return (id, (nested ? group.Str("name") + " · " : "") + value.Str("name", id));
            }
        }
    }

    internal static JsonElement Option(JsonElement response, string id) => response.Items("configOptions").FirstOrDefault(o => o.Str("id") == id);

    // DSH 0.4 adds the selected route back to configOptions even if its provider listed no
    // models. That synthetic row has the raw model ID for its name. Never infer authorization
    // from a lone, indistinguishable row. Keep opaque ACP values intact on the wire.
    internal static bool MayBePlaceholder(JsonElement response)
    {
        var option = Option(response, "model");
        var current = option.Str("currentValue");
        if (!current.StartsWith('[')) return false;
        try
        {
            if (JsonSerializer.Deserialize<string[]>(current) is not [_, var model]) return false;
            return option.Items("options").SelectMany(g => g.Items("options"))
                .Any(v => v.Str("value") == current && v.Str("name") == model);
        }
        catch (JsonException) { return false; }
    }

    // Probe only a new, empty session. Changing its selection reveals the actual catalog
    // for the original route. Each selection returns the levels for exactly that model.
    private static async Task<AgentModels> CatalogAsync(IAcp acp, string id, JsonElement opened, CancellationToken token)
    {
        var original = Option(opened, "model").Str("currentValue");
        var initial = Models(opened);
        var confirmed = !MayBePlaceholder(opened);
        var models = new List<AgentModel>();
        foreach (var model in initial.Models)
        {
            if (model.Id == original) { models.Add(model); continue; }
            JsonElement selected;
            try
            {
                selected = await acp.CallAsync("session/set_config_option",
                    new { sessionId = id, configId = "model", value = model.Id }, token);
            }
            catch (AcpException) { continue; }
            if (Option(selected, "model").Str("currentValue") != model.Id) continue;
            var actual = Models(selected);
            confirmed = actual.Find(original) != null;
            if (actual.Find(model.Id) is { } available) models.Add(available);
        }
        if (!confirmed) models.RemoveAll(m => m.Id == original);
        if (models.Count == 0) throw new AgentError(NoModels);
        return initial with { Models = models, AnyEfforts = confirmed ? initial.AnyEfforts : [], DefaultAvailable = confirmed };
    }

    internal static async Task<AgentModels> ModelsAsync(Connect connect, string folder, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(folder);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var acp = await connect(folder, true, false, timeout.Token);
            var opened = await acp.CallAsync("session/new", new { cwd = folder, mcpServers = Array.Empty<object>() }, timeout.Token);
            var id = opened.Str("sessionId");
            if (id.Length == 0) throw new AgentError(Unavailable);
            try { return await CatalogAsync(acp, id, opened, timeout.Token); }
            finally { await acp.CallAsync("session/close", new { sessionId = id }, timeout.Token); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new AgentError(Unavailable); }
        catch (AcpException error) { throw new AgentError(Error(error)); }
    }
}
