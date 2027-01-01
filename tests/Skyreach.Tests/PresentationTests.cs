using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public class PresentationTests
{
    [Fact]
    public async Task AProcessThatNamesNoChatCallsWithItsOwnKeyUntilItsTurnEnds()
    {
        await using var host = new CodexMcpHost(presentation: true, Timeout.InfiniteTimeSpan);
        await host.StartAsync();
        async Task<(int Status, string Text)> Call(string key, object? meta = null)
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await client.PostAsJsonAsync(host.Url, new
            {
                jsonrpc = "2.0", id = 5, method = "tools/call", @params = new { name = "speak", arguments = new { text = "Hello." }, _meta = meta ?? new { } }
            });
            if (!response.IsSuccessStatusCode) return ((int)response.StatusCode, "");
            return (200, (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result").Items("content").First().Str("text"));
        }
        string Start()
        {
            var process = new ProcessStartInfo();
            host.BindProcess(process);
            return process.Environment["SKYREACH_MCP_KEY"]!;
        }

        var shared = new ProcessStartInfo();
        host.ConfigureProcess(shared);
        var first = Start();
        Assert.Equal((200, CodexPresentation.Accepted), await Call(first));
        // The key of the connection opens nothing by itself, also not with a name that fits.
        Assert.NotEqual(CodexPresentation.Accepted, (await Call(shared.Environment["SKYREACH_MCP_KEY"]!)).Text);
        var second = Start();
        Assert.NotEqual(first, second);
        Assert.Equal(401, (await Call(first)).Status);
        Assert.Equal((200, CodexPresentation.Accepted), await Call(second));
        host.Bind(null);
        Assert.Equal(401, (await Call(second)).Status);

        // The key is only named on the command line. The process finds it in its environment.
        var config = JsonSerializer.Deserialize<JsonElement>(host.ClaudeConfig()).Prop("mcpServers").Prop("skyreach");
        Assert.Equal((host.Url, "Bearer ${SKYREACH_MCP_KEY}"), (config.Str("url"), config.Prop("headers").Str("Authorization")));
        var instructions = host.Instructions("Be brief.", "Claude Code");
        Assert.StartsWith("Be brief.", instructions);
        Assert.DoesNotContain("Codex", instructions);
        Assert.Contains("Codex", host.Instructions(null));
    }

    [Fact]
    public async Task AutomaticEndpointAcceptsOnlyOutputForTheBoundThread()
    {
        await using var host = new CodexMcpHost(presentation: true);
        await host.StartAsync();
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["SKYREACH_MCP_KEY"]);
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var response = await client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 5, method, @params = parameters });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        Task<JsonElement> Call(string name, object arguments, string threadId = "active") =>
            Rpc("tools/call", OnDemandTools.Has(name) && host.Groups().Any(g => g.Tools.ContainsKey(name)) ? OnDemandToolsTests.Call(host.Groups(), name, arguments, threadId) : new { name, arguments, _meta = new { threadId } });

        var list = (await Rpc("tools/list", new { })).Items("tools").Select(t => t.Str("name")).Order();
        Assert.Equal(["display_message", "ignore_utterance", "more_tools", "notify", "set_progress", "show_transcript", "speak", "use_tool"], list);
        Assert.True((await Call("speak", new { text = "Early" })).Bool("isError"));
        host.Bind("active");
        Assert.True((await Call("notify", new { text = "Wrong" }, "other")).Bool("isError"));
        foreach (var name in new[] { "app_status", "list_settings", "get_status", "capture_screen" })
            Assert.True((await Call(name, new { })).Bool("isError"));
        Assert.True((await Call("change_settings", new { changes = new[] { new { setting = "auto_hide", value = "true" } } })).Bool("isError"));
        Assert.True((await Call("speak", new { text = 12 })).Bool("isError"));
        Assert.True((await Call("notify", new { text = new string('x', 241) })).Bool("isError"));
        Assert.True((await Call("display_message", new { text = "  " })).Bool("isError"));
        Assert.True((await Call("set_progress", new { text = "Wait", extra = true })).Bool("isError"));
        Assert.True((await Call("proactive_status", new { })).Bool("isError"));
        host.ProactiveState = () => """{"on":true}""";
        Assert.Equal("""{"on":true}""", Assert.Single((await Call("proactive_status", new { })).Items("content")).Str("text"));
        Assert.True((await Call("proactive_status", new { }, "other")).Bool("isError"));
        // Only speech from an open microphone may be dropped.
        Assert.True((await Call("ignore_utterance", new { text = "Not for me" })).Bool("isError"));
        host.CanIgnore = true;
        Assert.True((await Call("ignore_utterance", new { })).Bool("isError"));
        foreach (var name in CodexPresentation.Tools.Keys)
        {
            var result = await Call(name, new { text = "你好" });
            Assert.False(result.Bool("isError"));
            Assert.Equal(CodexPresentation.Accepted, Assert.Single(result.Items("content")).Str("text"));
        }
        // The agent learns at once that it chose a window that is not there.
        host.WatchProblem = window => window == "42" ? null : "No open window matches.";
        Assert.False((await Call("start_proactive", new { text = "The chat" })).Bool("isError"));
        Assert.False((await Call("start_proactive", new { text = "The chat", window = "42" })).Bool("isError"));
        Assert.False((await Call("start_proactive", new { text = "The chat", window = 42 })).Bool("isError"));
        Assert.False((await Call("start_proactive", new { text = "The chat", window = (string?)null })).Bool("isError"));
        var refused = await Call("start_proactive", new { text = "The chat", window = "43" });
        Assert.True(refused.Bool("isError"));
        Assert.Contains("No open window matches.", Assert.Single(refused.Items("content")).Str("text"));
        Assert.True((await Call("start_proactive", new { window = "42" })).Bool("isError"));
        Assert.True((await Call("stop_proactive", new { text = "Done", window = "42" })).Bool("isError"));
        host.Bind(null);
        Assert.True((await Call("display_message", new { text = "Late" })).Bool("isError"));
    }

    internal static JsonElement Output(string id, string tool, string text, string server = "skyreach", string status = "completed") =>
        JsonSerializer.SerializeToElement(new
        {
            id, type = "mcpToolCall", server, status, tool, arguments = new { text },
            result = new { content = new[] { new { type = "text", text = CodexPresentation.Accepted } } }
        });

    [Fact]
    public void TranscriptBelongsOnlyToTheRecordedQuestionAndDoesNotEnterSpeech()
    {
        var transcript = new List<string>();
        var speech = new List<string>();
        var display = new List<string>();
        var output = new CodexPresentation(m => display.Add(m.Text), (text, _) => speech.Add(text),
            _ => { }, _ => { }, transcript.Add);
        var recorded = Output("1", "show_transcript", "紫色的自行车在哪里？");
        var failed = Output("2", "show_transcript", "Ignored", status: "failed");
        var foreign = Output("3", "show_transcript", "Wrong", server: "other");
        var answer = Output("4", "display_message", "在公园。");
        foreach (var item in new[] { recorded, recorded, failed, foreign, answer }) output.Receive(item);
        output.Finish();
        Assert.Equal(["紫色的自行车在哪里？"], transcript);
        Assert.Equal(["在公园。"], display);
        Assert.Equal(["在公园。"], speech);

        var typed = new { type = "text", text = "More detail" };
        var audio = new { type = "localAudio", path = "private.ogg" };
        JsonElement Turn(params object[] input) => JsonSerializer.SerializeToElement(new
        {
            items = new object[] { new { type = "userMessage", content = input }, recorded, failed, foreign, answer }
        });
        var history = CodexThreads.History([Turn(audio, typed), Turn(typed)]);
        Assert.Equal(["紫色的自行车在哪里？\nMore detail", "在公园。", "More detail", "在公园。"],
            history.Select(m => m.Text));
    }

    [Fact]
    public void HistoryRestoresTheLastSuccessfulDisplayOnly()
    {
        var turn = JsonSerializer.SerializeToElement(new { items = new object[]
        {
            Output("a", "set_progress", "Working"),
            Output("b", "notify", "Alert"),
            Output("c", "speak", "Short"),
            Output("d", "display_message", "Earlier"),
            Output("e", "display_message", "**Result**"),
            Output("f", "display_message", "Error", status: "failed"),
            Output("g", "display_message", "Unrelated", server: "other"),
            new { type = "agentMessage", text = "Saved summary" }
        } });
        Assert.Equal("**Result**", Assert.Single(CodexThreads.History([turn])).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingSpeechUsesTheDisplayedAnswerOnceAndSkipsCode(bool explicitDisplay)
    {
        var voice = new List<string>();
        var screen = new List<string>();
        var output = new CodexPresentation(m => screen.Add(m.Text), (text, final) =>
        {
            if (final) voice.Add(text);
        }, _ => { }, _ => { });
        const string markdown = "Ready.\n\n```\nprivate code\n```";
        if (explicitDisplay) output.Receive(Output("x", "display_message", markdown));
        output.Update(explicitDisplay ? "Summary" : markdown);
        Assert.Empty(voice);
        output.Finish();
        Assert.Contains("private code", Assert.Single(screen));
        Assert.Equal(["Ready."], voice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BothSpeechScriptAndDisplayFallbackSkipLinks(bool explicitSpeech)
    {
        var voice = new List<string>();
        var output = new CodexPresentation(_ => { }, (text, _) => voice.Add(text.TrimEnd()), _ => { }, _ => { });
        const string link = "[任务攻略及玩家实测](https://example.org/guide)";
        if (explicitSpeech)
        {
            output.Receive(Output("1", "speak", "向北走。 " + link));
            output.Receive(Output("2", "speak", "https://example.org/guide"));
        }
        output.Receive(Output("3", "display_message", "向北走。\n\n" + link));
        output.Finish();
        Assert.Equal(explicitSpeech ? 2 : 1, voice.Count);
        Assert.All(voice, text => Assert.Equal("向北走。", text));
    }

    [Fact]
    public void SpeechStreamsBeforeDisplayAndClosesOnceWithoutReadingTheSummary()
    {
        var voice = new List<(string Text, bool Final)>();
        var output = new CodexPresentation(_ => { }, (text, final) => voice.Add((text.TrimEnd(), final)), _ => { }, _ => { });
        output.Update("Working.");
        output.Receive(Output("1", "speak", "Act now."));
        Assert.Equal(("Act now.", false), Assert.Single(voice));
        output.Receive(Output("1", "speak", "Act now."));
        output.Receive(Output("2", "speak", "Act now."));
        output.Receive(Output("3", "speak", "Unaccepted", status: "failed"));
        output.Receive(Output("4", "speak", "Unrelated", server: "other"));
        output.Receive(Output("5", "speak", "Act now. Turn right."));
        output.Receive(Output("6", "display_message", "The full details."));
        output.Update("Summary");
        Assert.Equal(2, voice.Count);
        Assert.Equal(("Act now.\n\nTurn right.", false), voice[1]);
        output.Finish();
        output.Receive(Output("7", "speak", "Too late."));
        output.Finish();
        Assert.Equal(3, voice.Count);
        Assert.Equal(("Act now.\n\nTurn right.", true), voice[2]);
    }

    [Fact]
    public void SpeechOnlyUsesTheCombinedScriptAndKeepsTheTurnBudget()
    {
        var screen = new List<string>();
        var output = new CodexPresentation(m => screen.Add(m.Text), null, _ => { }, _ => { });
        output.Receive(Output("a", "speak", "向左转。"));
        output.Receive(Output("b", "speak", "向左转。然后直走！"));
        output.Receive(Output("c", "speak", new string('x', 800)));
        output.Finish();
        Assert.Equal("向左转。\n\n然后直走！", Assert.Single(screen));
    }
}
