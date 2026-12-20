using System.Text.Json;
using System.Threading.Channels;
using LiveAI.Core.Chat;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

public class PresentationCheck
{
    [SkippableFact]
    public async Task SyntheticCodexTurnSeparatesAllFourOutputs()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_PRESENTATION") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("liveai-output-");
        try
        {
            await using var host = new CodexMcpHost(null, presentation: true);
            await host.StartAsync();
            await using var server = await CodexAppServer.StartAsync(token, new WindowsDesktop().FindBundledCodex(), host);
            var events = Channel.CreateUnbounded<(string, JsonElement)>();
            server.Notified += (name, data) => events.Writer.TryWrite((name, data));
            var config = host.Config();
            config["memories.use_memories"] = config["memories.generate_memories"] = false;
            config["features.apps"] = config["features.shell_tool"] = false;
            config["web_search"] = "disabled";
            var defaults = (await server.CallAsync("config/read", new { }, token)).Prop("config").Prop("mcp_servers");
            var servers = new Dictionary<string, object>();
            if (defaults.ValueKind == JsonValueKind.Object)
                foreach (var item in defaults.EnumerateObject()) servers[item.Name] = new { enabled = false };
            servers["liveai"] = JsonSerializer.SerializeToElement(config["mcp_servers"]).Prop("liveai");
            config["mcp_servers"] = servers;

            var started = await server.CallAsync("thread/start", new
            {
                cwd = folder.FullName, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", config,
                developerInstructions = CodexPresentation.Instructions
            }, token);
            Assert.True(started.Prop("thread").Bool("ephemeral"));
            var threadId = started.Prop("thread").Str("id");
            host.Bind(threadId);
            var result = await server.CallAsync("turn/start", new
            {
                threadId, effort = "low", input = new[] { new { type = "text", text = """
                    Synthetic LiveAI test. Call the liveai tools in this order, with these exact text values. Use speak twice.
                    set_progress: Checking sample
                    notify: Test alert
                    speak: Sample ready.
                    speak: Check the result.
                    display_message: **Sample result**
                    Then give the plain final response 'Test complete'. Do nothing else.
                    """ } }
            }, token);
            var turnId = result.Prop("turn").Str("id");
            var output = new List<string>();
            var speech = new List<(string Text, bool Final)>();
            var reply = new CodexPresentation(m => output.Add(m.Html), (text, final) => speech.Add((text.TrimEnd(), final)), output.Add, output.Add);
            await foreach (var (method, data) in events.Reader.ReadAllAsync(token))
            {
                if (data.Str("threadId") != threadId) continue;
                if (method == "item/completed" && data.Str("turnId") == turnId)
                {
                    var item = data.Prop("item");
                    reply.Receive(item);
                    if (item.Str("type") == "agentMessage" && item.Str("phase") != "commentary") reply.Update(item.Str("text"));
                }
                if (method == "turn/completed" && data.Prop("turn").Str("id") == turnId)
                {
                    Assert.Equal("completed", data.Prop("turn").Str("status"));
                    break;
                }
            }
            Assert.Equal([("Sample ready.", false), ("Sample ready.\n\nCheck the result.", false)], speech);
            reply.Finish();
            Assert.Equal(("Sample ready.\n\nCheck the result.", true), speech[2]);
            Assert.Contains("Checking sample", output);
            Assert.Contains("Test alert", output);
            Assert.Contains(output, s => s.Contains("<strong>Sample result</strong>"));
            Assert.True(output.Count == 3, string.Join(" | ", output));
        }
        finally { folder.Delete(true); }
    }
}
