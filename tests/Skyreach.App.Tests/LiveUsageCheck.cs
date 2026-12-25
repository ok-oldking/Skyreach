using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;
using Skyreach.Core.Platform;
using Skyreach.Tests;
using SkiaSharp;

namespace Skyreach.App.Tests;

/// <summary>
/// Opt-in: set SKYREACH_TEST_USAGE=1. What real messages use, which model side chats really get, and that stopping a real agent ends what it started.
/// Everything is made up and has a settings folder of its own. The chats are archived or deleted.
/// </summary>
public class LiveUsageCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(170));

    private static void Ask() => Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_USAGE") != "1");

    /// <summary>Skyreach's own folder in a new place, with a cleanup of the Codex chats in it.</summary>
    private async Task InOwnFolderAsync(Func<string, Task> test)
    {
        var root = Directory.CreateTempSubdirectory("skyreach-usage-");
        var config = AppPaths.ConfigDirectory;
        AppPaths.ConfigDirectory = root.FullName;
        var folder = LocalProjects.CodexFolder;
        Assert.StartsWith(root.FullName, folder);
        try { await test(root.FullName); }
        finally
        {
            AppPaths.ConfigDirectory = config;
            await using var server = await CodexAppServer.StartAsync(CancellationToken.None);
            foreach (var thread in (await server.CallAsync("thread/list", new { limit = 20, cwd = folder }, CancellationToken.None)).Items("data").ToList())
                try { await server.CallAsync("thread/delete", new { threadId = thread.Str("id") }, CancellationToken.None); }
                catch (CodexAppServerException error) { log.WriteLine($"Could not delete a chat: {error.Message}"); }
            foreach (var project in (await server.CallAsync("project/list", new { limit = 200 }, CancellationToken.None)).Items("data").ToList())
                if (project.Items("roots").ToArray() is [var only] && only.Str("path").Equals(folder, StringComparison.OrdinalIgnoreCase))
                    await server.CallAsync("project/delete", new { projectId = project.Str("id") }, CancellationToken.None);
            try { root.Delete(recursive: true); }
            catch (IOException error) { log.WriteLine(error.Message); }
        }
    }

    private async Task<AgentReport> ReportAsync(AgentTasks agents)
    {
        AgentReport? report;
        while ((report = agents.NextReport()) == null) await Task.Delay(50, _timeout.Token);
        agents.Reported(report.Id);
        return report;
    }

    /// <summary>Codex, with a model in its list that it does not have.</summary>
    private sealed class WithMissingModel(ICodexAppServer inner, Action<string>? said = null) : ICodexAppServer
    {
        public const string Missing = "gpt-0-skyreach-missing";
        public event Action<string, JsonElement>? Notified { add => inner.Notified += value; remove => inner.Notified -= value; }
        public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            JsonElement answer;
            try { answer = await inner.CallAsync(method, parameters, token); }
            catch (Exception error) { said?.Invoke($"{method}: {error.GetType().Name} {error.Message}"); throw; }
            if (method != "model/list" || JsonNode.Parse(answer.GetRawText()) is not JsonObject list || list["data"] is not JsonArray { Count: > 0 } models) return answer;
            var copy = models[0]!.DeepClone().AsObject();
            copy["id"] = Missing;
            copy["model"] = Missing;
            copy["isDefault"] = false;
            models.Add(copy);
            return JsonSerializer.SerializeToElement(list);
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [SkippableTheory]
    [InlineData("default")]
    [InlineData("unavailable")] // It is not in the list of Codex any more.
    [InlineData("refused")]     // It is listed, but Codex does not run it.
    public async Task ASideChatRunsOnTheFastModelOrFallsBack(string way)
    {
        Ask();
        await InOwnFolderAsync(async state =>
        {
            await using var agents = new AgentTasks(async token => new WithMissingModel(await CodexAppServer.StartAsync(token, forTasks: true), log.WriteLine), state);
            agents.Choose(AgentTasks.SideChats, way switch { "default" => AgentTasks.DefaultSideModel, "unavailable" => new("gpt-0-gone"), _ => new(WithMissingModel.Missing) });
            var time = Stopwatch.StartNew();
            var sent = await agents.CallAsync("send_task", JsonSerializer.SerializeToElement(new { project = "side", message = "Skyreach integration test. Reply only with the word pinecone.", when = "now", summary = "Pinecone" }), true, _timeout.Token);
            Assert.False(sent.Error, sent.Text);
            var text = (await ReportAsync(agents)).Text;
            var report = AgentReport.Task(text)!;
            var chat = agents.Snapshot().Single().ChatId;
            await using var server = await CodexAppServer.StartAsync(_timeout.Token);
            var path = (await server.CallAsync("thread/read", new { threadId = chat, includeTurns = false }, _timeout.Token)).Prop("thread").Str("path");
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var turn = (await reader.ReadToEndAsync(_timeout.Token)).Split('\n').Where(l => l.Contains("\"turn_context\"")).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).Last().Prop("payload");
            log.WriteLine($"SIDE {way}: state={report.State} problem={report.Problem} model={turn.Str("model")} effort={turn.Str("effort")} seconds={time.Elapsed.TotalSeconds:F1} tokens={agents.Snapshot().Single().OwnTokens} note={text.Contains("\"model_note\":")}");
            var fast = (await agents.ModelsAsync("codex", false, _timeout.Token)).Resolve(AgentTasks.DefaultSideModel, "Codex").Id;
            Assert.Equal("completed", report.State);
            Assert.Contains("pinecone", report.Result, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(way == "default", turn.Str("model") == fast);
            // A fallback from what the user chose is told.
            Assert.Equal(way != "default", text.Contains("\"model_note\":"));
        });
    }

    private static async Task<List<int>> RunningAsync(string marker)
    {
        // Its own command line has no marker.
        var ask = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        ask.Environment["SKYREACH_MARKER"] = marker;
        foreach (var argument in new[] { "-NoProfile", "-Command", "Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like ('*' + $env:SKYREACH_MARKER + '*') -and $_.Name -match 'powershell|pwsh|ping' } | ForEach-Object { $_.ProcessId }" }) ask.ArgumentList.Add(argument);
        using var process = Process.Start(ask)!;
        return (await process.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList();
    }

    /// <summary>The names and IDs of a process and all above it.</summary>
    private static async Task<string> ParentsAsync(int id)
    {
        var ask = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-NoProfile", "-Command", $"$n = {id}; $all = Get-CimInstance Win32_Process; while ($p = $all | Where-Object ProcessId -eq $n) {{ \"$($p.Name) $n\"; $n = $p.ParentProcessId }}; \"gone $n\"" }) ask.ArgumentList.Add(argument);
        using var process = Process.Start(ask)!;
        return string.Join(" < ", (await process.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [SkippableTheory]
    [InlineData("codex")]
    [InlineData("claude")]
    [InlineData("antigravity")]
    public async Task StoppingARealAgentEndsWhatItStarted(string app)
    {
        Ask();
        var marker = "skyreach-stop-" + Guid.NewGuid().ToString("N")[..10];
        await InOwnFolderAsync(async state =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(state, "zx-heron-stop")).FullName;
            // It waits in front and leaves another one in the background.
            File.WriteAllText(Path.Combine(folder, "wait.ps1"), $"Start-Process powershell -WindowStyle Hidden -ArgumentList '-NoProfile','-Command','Start-Sleep 240 # {marker}-back'\n& powershell -NoProfile -Command 'Start-Sleep 240 # {marker}-front'\n");
            await using var agents = new AgentTasks(async token => await CodexAppServer.StartAsync(token, forTasks: true), state,
                app switch { "claude" => [new ClaudeTasks(ClaudeSessions.Local(), ClaudeCli.Find)], "antigravity" => [AntigravityTasks.Local()], _ => [] });
            agents.Choose(app, new("tier:economy"));
            var project = await agents.CallAsync("create_project", JsonSerializer.SerializeToElement(new { name = "zx-heron-new", parent = state }), true, _timeout.Token);
            Assert.False(project.Error, project.Text);
            var made = Path.Combine(state, "zx-heron-new");
            File.Copy(Path.Combine(folder, "wait.ps1"), Path.Combine(made, "wait.ps1"));
            try
            {
                var sent = await agents.CallAsync("send_task", JsonSerializer.SerializeToElement(new { project = made, app, when = "now", summary = "Stop check",
                    message = "Skyreach integration test. Run this command once in the foreground, wait for it as long as it takes, and do nothing else: powershell -NoProfile -ExecutionPolicy Bypass -File wait.ps1" }), true, _timeout.Token);
                Assert.False(sent.Error, sent.Text);
                var id = agents.Snapshot().Single().Id;
                List<int> running;
                while ((running = await RunningAsync(marker)).Count < 2)
                {
                    Assert.True(agents.Snapshot().Single().Ended == null, agents.NextReport()?.Text);
                    await Task.Delay(500, _timeout.Token);
                }
                foreach (var one in running) log.WriteLine($"STOP {app} before: {await ParentsAsync(one)}");
                log.WriteLine($"STOP {app}: {running.Count} child processes run, step={agents.StepOf(id)?.Text}");
                var time = Stopwatch.StartNew();
                var stopped = await agents.CallAsync("stop_task", JsonSerializer.SerializeToElement(new { id }), true, _timeout.Token);
                var answered = time.Elapsed.TotalSeconds;
                while (time.Elapsed < TimeSpan.FromSeconds(15) && (running = await RunningAsync(marker)).Count > 0) await Task.Delay(300, _timeout.Token);
                log.WriteLine($"STOP {app}: \"{stopped.Text}\" after {answered:F1}s, state={agents.Snapshot().Single().Stage}, left={running.Count} after {time.Elapsed.TotalSeconds:F1}s");
                foreach (var id2 in running) log.WriteLine($"STOP {app} left: {await ParentsAsync(id2)}");
                Assert.Empty(running);
                Assert.Equal(AgentTaskStage.Stopped, agents.Snapshot().Single().Stage);
            }
            finally
            {
                foreach (var left in await RunningAsync(marker)) try { Process.GetProcessById(left).Kill(); } catch (ArgumentException) { }
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None);
                foreach (var thread in (await server.CallAsync("thread/list", new { limit = 5, cwd = made }, CancellationToken.None)).Items("data").ToList())
                    await server.CallAsync("thread/delete", new { threadId = thread.Str("id") }, CancellationToken.None);
                foreach (var own in (await server.CallAsync("project/list", new { limit = 200 }, CancellationToken.None)).Items("data").ToList())
                    if (own.Items("roots").ToArray() is [var only] && only.Str("path").Equals(made, StringComparison.OrdinalIgnoreCase))
                        await server.CallAsync("project/delete", new { projectId = own.Str("id") }, CancellationToken.None);
            }
        });
    }

    private sealed class Nothing : IDesktopControl, IAppTools
    {
        private static Task<ToolResult> No => Task.FromResult(new ToolResult("Not available in this test.", true));
        Task<ToolResult> IDesktopControl.CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token) => No;
        Task<ToolResult> IAppTools.CallAsync(string tool, JsonElement args, bool mayChange, CancellationToken token) => No;
    }

    private sealed class Camera(byte[] picture) : ISnapshotCamera
    {
        private static readonly CaptureSource Window = new("w", CaptureKind.Window, "Synthetic editor", 1);
        public bool Enabled => true;
        public CaptureSource? Foreground() => Window;
        public IReadOnlyList<CaptureSource> Sources() => [new("d", CaptureKind.Display, "Display 1", 2), Window];
        public Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token) => Task.FromResult(sources.Select(_ => (byte[]?)picture).ToArray());
        public byte[] Compact(byte[] webp) => Skyreach.App.Services.CompactPicture.Of(webp);
    }

    private static byte[] Picture()
    {
        using var bitmap = new SKBitmap(2560, 1440);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(30, 34, 40));
        using var big = new SKFont(SKTypeface.Default, 72);
        using var small = new SKFont(SKTypeface.Default, 26);
        using var paint = new SKPaint { Color = SKColors.White };
        canvas.DrawText("Build finished: 3 tests failed", 120, 180, big, paint);
        for (var i = 0; i < 36; i++) canvas.DrawText($"{i + 1,3}  synthetic log line {i * 7919 % 1000}: step {i} of the lighthouse sample took {i * 31 % 90} ms", 120, 280 + i * 31, small, paint);
        using var data = bitmap.Encode(SKEncodedImageFormat.Webp, 90);
        return data.ToArray();
    }

    /// <summary>The same three questions as spoken messages in one new chat, set up as the app does it. Prints a line for each.</summary>
    [SkippableFact]
    public async Task ShowsWhatMessagesUse()
    {
        Ask();
        await InOwnFolderAsync(async state =>
        {
            var token = _timeout.Token;
            var words = new[] { "Hello.", "What is the capital of France? Answer in one short sentence.", "What does the big headline on my screen say?",
                "Look up on the internet, in a side chat, which stable version of Python is the newest, and tell me the result later." };
            var recordings = await Task.WhenAll(words.Select(w => Recordings.SayAsync(w, token)));
            await using var agents = new AgentTasks(async t => await CodexAppServer.StartAsync(t, forTasks: true), state) { ChatApp = "codex" };
            agents.Choose(AgentTasks.SideChats, AgentTasks.DefaultSideModel);
            var snapshots = new SpeechSnapshots(new Camera(Picture()));
            var nothing = new Nothing();
            await using var chat = new CodexAppServerBackend { EnablePresentation = true, OpeningPrompt = new UserGuide(new SettingsStore()).Compose(), Agents = agents, Snapshots = snapshots, App = nothing, Desktop = nothing };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<(bool, string)> done = new();
            var time = Stopwatch.StartNew();
            var spoken = new ConcurrentQueue<double>();
            var kept = "";
            chat.ChatOpened += id => kept = id;
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.SpeechLineReady += (_, _) => spoken.Enqueue(time.Elapsed.TotalSeconds);
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            chat.Start();
            var session = await opened.Task.WaitAsync(token);
            var reader = new ChatUseReader();
            var before = new TokenUse(0, 0, 0);

            async Task SayAsync(string name, ChatRequest request)
            {
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                spoken.Clear();
                time.Restart();
                chat.RequestSend(request);
                Assert.Equal((true, ""), await done.Task.WaitAsync(token));
                var end = time.Elapsed.TotalSeconds;
                // Codex writes the count a moment later.
                TokenUse? now = null;
                for (var i = 0; i < 20 && (now == null || now.Total == before.Total); i++, await Task.Delay(100, token)) now = reader.Read("codex", kept)?.Tokens;
                Assert.NotNull(now);
                log.WriteLine($"USAGE main {name}: uncached={now!.Input - before.Input} cached={now.Cached - before.Cached} output={now.Output - before.Output} total={now.Total - before.Total} first_phrase={(spoken.TryPeek(out var first) ? first.ToString("F1") : "none")} end={end:F1}");
                before = now;
            }

            await SayAsync("0-first-message", new(session.Id, "", [], recordings[0]));
            await SayAsync("1-voice", new(session.Id, "", [], recordings[1]));
            var utterance = snapshots.Begin();
            await Task.Delay(1500, token);
            snapshots.End(utterance);
            await snapshots.Finished(utterance);
            await SayAsync("2-snapshot", new(session.Id, "", [], recordings[2]) { Snapshots = snapshots.Note(utterance) });
            await SayAsync("3-side-asked", new(session.Id, "", [], recordings[3]));
            log.WriteLine($"USAGE side chats started: {agents.Snapshot().Count}");
            if (agents.Snapshot().Count == 0) return;
            var waited = Stopwatch.StartNew();
            var report = await ReportAsync(agents);
            var side = agents.Snapshot().Single();
            log.WriteLine($"USAGE side: state={AgentReport.Task(report.Text)!.State} uncached={side.OwnTokens?.Input} cached={side.OwnTokens?.Cached} output={side.OwnTokens?.Output} total={side.OwnTokens?.Total} seconds_after_answer={waited.Elapsed.TotalSeconds:F1} told_by={(report.Say != null ? "Skyreach itself" : "main chat")}");
            // A simple result is read out without the main chat.
            if (report.Say == null) await SayAsync("4-side-report", new(session.Id, report.Text, []) { Report = true });
        });
    }
}
