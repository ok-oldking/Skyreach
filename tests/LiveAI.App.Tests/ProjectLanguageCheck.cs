using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveAI.Core.Chat;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

/// <summary>Opt-in: set LIVEAI_TEST_LANGUAGE=1. The real Codex starts new chats in simulated projects and has to write in the project's language.</summary>
public class ProjectLanguageCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    private const string EnglishReadme = "Schedules the lamp of a lighthouse.", ChineseReadme = "给水族馆记录企鹅喂食时间的小工具。";
    private static readonly string[] EnglishChats = ["Fix the lamp timer", "Add a dusk setting"], ChineseChats = ["修复喂食提醒", "增加导出功能"];

    private sealed class Simulated(string? language, string readme, string[] chats) : IAgentTools
    {
        public readonly ConcurrentQueue<(string Tool, JsonElement Args)> Calls = new();
        public Task<ToolResult> CallAsync(string tool, JsonElement args, bool maySend, CancellationToken token)
        {
            Calls.Enqueue((tool, args.Clone()));
            const string folder = @"C:\sim\zx-heron";
            return Task.FromResult(new ToolResult(tool switch
            {
                AgentTools.Find => JsonSerializer.Serialize(new
                {
                    projects = new[] { new { folder, apps = new[] { "codex" }, summary = language == null ? null : "zx-heron", language, active = "5 min ago" } },
                    latest_chats = Array.Empty<object>()
                }),
                AgentTools.ReadProject => JsonSerializer.Serialize(new { folder, readme, chats }),
                AgentTools.Remember => "Saved.",
                AgentTools.Send => $"Task sim1 is on its way to \"zx-heron\" (Codex) in {folder}.",
                _ => "Not available in this simulation."
            }));
        }
    }

    [SkippableFact]
    public async Task ANewChatGetsTheProjectsLanguage()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_LANGUAGE") != "1");
        const string chinese = "LiveAI 集成测试，项目是模拟的，只用 liveai 工具。在 zx-heron 项目里开一个新会话，让它检查有没有拼写错误，不要改文件。";
        const string english = "LiveAI integration test with a simulated project. Use only the liveai tools. Start a new chat in the zx-heron project and ask it to check for spelling mistakes without changing files.";
        await Task.WhenAll(
            CheckAsync("saved English", chinese, new("English", "", []), false),
            CheckAsync("saved Chinese", english, new("Chinese", "", []), true),
            CheckAsync("unsaved English", chinese, new(null, EnglishReadme, EnglishChats), false),
            CheckAsync("unsaved Chinese", english, new(null, ChineseReadme, ChineseChats), true),
            CheckAsync("English README, Chinese chats", english, new(null, EnglishReadme, ChineseChats), true));
    }

    private async Task CheckAsync(string name, string question, Simulated agents, bool chinese)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var threadId = "";
        try
        {
            await using var chat = new CodexAppServerBackend(new WindowsDesktop().FindBundledCodex) { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Agents = agents };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.ChatOpened += id => threadId = id;
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            chat.Start();
            chat.RequestSend(new ChatRequest((await opened.Task.WaitAsync(timeout.Token)).Id, question, []));
            Assert.Equal((true, ""), await done.Task.WaitAsync(timeout.Token));
            var saved = agents.Calls.Where(c => c.Tool == AgentTools.Remember).Select(c => c.Args.Str("language")).LastOrDefault();
            var sent = Assert.Single(agents.Calls, c => c.Tool == AgentTools.Send).Args.Str("message");
            log.WriteLine($"{name}: saved={saved} tools={string.Join(",", agents.Calls.Select(c => c.Tool))} message={sent.ReplaceLineEndings(" ")}");
            Assert.True(Regex.IsMatch(sent, @"[\u4e00-\u9fff]{4}") == chinese, name);
        }
        finally
        {
            if (threadId.Length > 0)
            {
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None, new WindowsDesktop().FindBundledCodex());
                await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None);
            }
        }
    }
}
