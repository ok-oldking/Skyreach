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
    internal const string Model = "DeepSeek Harness did not confirm the selected model or thinking level. Choose another option or Default.";
    internal const string Gone = "DeepSeek Harness could not resume this chat in its original folder. Start a new chat.";
    internal static readonly AcpConnection.Errors Errors = new(Name, Unavailable, Auth, Ended);

    internal static string? Find() => Find(Environment.GetEnvironmentVariable("PATH") ?? "", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static string? Find(string path, string localData) =>
        path.Split(Path.PathSeparator).Select(f => f.Trim().Trim('"'))
            .Append(Path.Combine(localData, "Programs", Name, "resources", "runtime", "cli", "bin"))
            .Where(Path.IsPathFullyQualified)
            .SelectMany(folder => (OperatingSystem.IsWindows() ? new[] { "dsh.exe", "dsh.cmd" } : ["dsh"]).Select(file => Path.Combine(folder, file)))
            .FirstOrDefault(File.Exists);

    internal static ProcessStartInfo Command(string exe, string folder, bool readOnly, bool task, bool help = false)
    {
        ProcessStartInfo command;
        if (OperatingSystem.IsWindows() && exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // Expand the quoted path once, with delayed expansion and AutoRun disabled. Only fixed switches follow.
            command = CliProcess.Command(Path.Combine(Environment.SystemDirectory, "cmd.exe"), folder, "/d", "/v:off", "/c", "%SKYREACH_DSH_CLI%", "acp");
            command.Environment["SKYREACH_DSH_CLI"] = '"' + exe + '"';
        }
        else command = CliProcess.Command(exe, folder, "acp");
        if (help) command.ArgumentList.Add("--help");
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
        var models = Values(Option(response, "model")).Select(v => new AgentModel(v.Id, v.Name, levels)).ToList();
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
            await acp.CallAsync("session/close", new { sessionId = id }, timeout.Token);
            return Models(opened) is { Models.Count: > 0 } models ? models : throw new AgentError(Auth);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new AgentError(Unavailable); }
        catch (AcpException error) { throw new AgentError(Error(error)); }
    }
}
