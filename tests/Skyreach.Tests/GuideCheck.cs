using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// The review of the guide with the real Antigravity and a real chat of Skyreach. Opt in with SKYREACH_GUIDE_CHAT, the ID of a conversation in
/// Skyreach's Antigravity folder. The chat is only read, as when Skyreach shows it, and the guide goes to a temporary folder. The output contains private text.
/// </summary>
public sealed class GuideCheck(ITestOutputHelper output)
{
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead;
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Ahead;
    }

    private sealed class Shown(IPrivateModel model, ITestOutputHelper output) : IPrivateModel
    {
        public async Task<JsonElement> AskAsync(PrivateQuestion question, CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var answer = await model.AskAsync(question, token);
            output.WriteLine($"-- {question.Text.Length} characters asked, answered in {watch.Elapsed.TotalSeconds:0.0} s:");
            foreach (var change in answer.Items("changes")) output.WriteLine(JsonSerializer.Serialize(change, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return answer;
        }
        public ValueTask DisposeAsync() => model.DisposeAsync();
    }

    [SkippableFact]
    public async Task ARealChatFillsTheGuideAndALaterReviewUpdatesIt()
    {
        var chat = Environment.GetEnvironmentVariable("SKYREACH_GUIDE_CHAT") ?? "";
        Skip.If(chat.Length == 0);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Skyreach");
        var said = await SaidAsync(chat, Path.Combine(roaming, "projects", "Skyreach - Antigravity"), limit.Token);
        output.WriteLine($"{said.Count} messages, {said.Sum(m => m.Length)} characters");
        Assert.True(said.Count >= 6);

        var folder = Directory.CreateTempSubdirectory("skyreach-guide-check-");
        try
        {
            var store = new SettingsStore(Path.Combine(folder.FullName, "config.json"));
            store.Settings.Language = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(roaming, "config.json"))).Str("language");
            var clock = new Clock();
            var guide = new UserGuide(store, clock);
            await using var model = new Shown(new AntigravityObserver(), output);
            var own = guide.Text;

            await guide.ReviewAsync(model, said.Take(said.Count * 2 / 3).ToList(), limit.Token);
            output.WriteLine($"{guide.LastReview.Result}\n{File.ReadAllText(guide.Path)}");
            Assert.False(guide.ReviewIsDue);
            Assert.NotEmpty(guide.Notes);

            clock.Ahead = TimeSpan.FromDays(1);
            foreach (var text in said.Skip(said.Count * 2 / 3)) guide.Heard(text, "antigravity");
            await guide.ReviewAsync(model, [], limit.Token);
            output.WriteLine($"{guide.LastReview.Result}\n{File.ReadAllText(guide.Path)}");
            Assert.False(guide.ReviewIsDue);
            Assert.True(GuideDocument.Parse(own).SameOwn(GuideDocument.Parse(guide.Text)));
            store.SaveNow();
        }
        finally { folder.Delete(true); }
    }

    private static async Task<IReadOnlyList<string>> SaidAsync(string chat, string folder, CancellationToken token)
    {
        await using var agent = await AntigravityCli.StartAsync(folder, token);
        var transcript = new AntigravityTranscript();
        agent.Updated += transcript.Accept;
        await agent.CallAsync("session/load", new { sessionId = chat, cwd = folder, mcpServers = Array.Empty<object>() }, token);
        return transcript.Said();
    }
}
