using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    // The real dispatcher, file checks and overlay. Nothing behind them runs a command.
    private sealed class CleanupServer(string folder) : ICodexAppServer
    {
        private readonly string _thread = Guid.NewGuid().ToString();
        public CodexCommandReviews Reviews { get; } = new();
        public event Action<string, JsonElement>? Notified;
        public ValueTask DisposeAsync() { Reviews.Close(); return ValueTask.CompletedTask; }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
        {
            "project/list" => new { data = new[] { new { id = "p", name = "Test", roots = new[] { new { path = folder } } } } },
            "thread/start" or "thread/resume" => new { thread = new { id = _thread, cwd = folder }, approvalPolicy = "on-request", approvalsReviewer = "user", sandbox = new { type = "dangerFullAccess" } },
            "thread/loaded/list" => new { data = new[] { _thread } },
            "thread/queue/add" => new { queuedSubmission = new { id = "q" } },
            "thread/queue/list" => new { data = new[] { new { id = "q" } } },
            "thread/queue/start" => new { turn = new { id = "turn" } },
            _ => new { data = Array.Empty<object>() }
        }));

        public void Item(string id, string script, bool done) => Notified?.Invoke(done ? "item/completed" : "item/started", JsonSerializer.SerializeToElement(new
        {
            threadId = _thread, turnId = "turn",
            item = new { type = "commandExecution", id, cwd = folder, command = CleanupBacktests.Shown(script), status = done ? "completed" : "inProgress", exitCode = done ? 0 : (int?)null, aggregatedOutput = "" }
        }));

        public JsonElement Request(string id, string script) => JsonSerializer.SerializeToElement(new
        {
            id, method = CodexCommandReview.Method, @params = new { threadId = _thread, turnId = "turn", itemId = id, cwd = folder, environmentId = "local", command = CleanupBacktests.Shown(script), availableDecisions = new[] { "accept", "cancel" } }
        });
    }

    [Fact]
    public Task AnApprovedCleanupIsToldOnceOnTheOverlayAfterTheAnswerWasSent()
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            using var state = new TempState();
            var folder = state.Directory.CreateSubdirectory("project").FullName;
            using var accounts = CodexAccounts.UseForTest(state.Directory.FullName);
            var server = new CleanupServer(folder);
            await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(server), state.Directory.FullName) { InspectBuild = BuildOutputHandles.Inspect, ApproveSafeCommands = true };
            host.Agents = tasks;
            var (told, asked) = (0, 0);
            tasks.TaskNotice += notice => { if (notice.Kind == TaskNoticeKind.CleanupApproved) told++; Dispatcher.UIThread.Post(() => vm.OnTaskNotice(notice)); };
            tasks.NeedsUser += (_, _) => asked++;
            var sent = await tasks.AskAsync("send_task", JsonSerializer.SerializeToElement(new { project = folder, app = "codex", message = "Synthetic task", dispatch = "immediate" }), true, default);
            Assert.False(sent.Error, sent.Text);
            await Until(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
            vm.ChatNotice = "";

            var made = Path.Combine(folder, ".cache", "copy-1");
            server.Item("make", "New-Item -ItemType Directory -Path .cache/copy-1", false);
            // The events are read by a loop of their own, and the folder must not be there before it has seen the start.
            await Task.Delay(300);
            Directory.CreateDirectory(made);
            File.WriteAllText(Path.Combine(made, "a.txt"), "fixture");
            server.Item("make", "New-Item -ItemType Directory -Path .cache/copy-1", true);
            await Task.Delay(300);

            var window = new OverlayWindow(host, vm) { KeepPosition = true };
            try
            {
                window.Show();
                var written = new TaskCompletionSource();
                object? answer = null;
                var request = server.Request("cleanup", "Remove-Item -LiteralPath .cache/copy-1 -Recurse -Force");
                var reply = server.Reviews.ReplyAsync(request, value => { answer = value; return written.Task; });
                await Until(() => answer != null);
                Assert.Equal("accept", JsonSerializer.SerializeToElement(answer).Prop("result").Str("decision"));
                await Drawn();
                Assert.Equal((0, ""), (told, vm.ChatNotice));
                written.SetResult();
                await reply;
                await Until(() => vm.ChatNotice.Length > 0);
                Assert.Equal("Skyreach approved one cleanup for “Synthetic task” (project): deleting “copy-1”, which the task made itself. This does not mean that it is already deleted.", vm.ChatNotice);
                await Drawn();
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == vm.ChatNotice);
                // The same callback again gets neither an answer nor a message.
                await server.Reviews.ReplyAsync(request, _ => throw new InvalidOperationException());
                Assert.Equal((1, 0), (told, asked));
                Assert.Empty(tasks.PendingPermissions());
                Assert.False(vm.IsReplyPending);
                Assert.Empty(chat.Sent);
                Assert.True(File.Exists(Path.Combine(made, "a.txt")));
            }
            finally { window.Close(); }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task CleanupMessagesComeOneAfterTheOtherAndNeverTwice() => Run(async (_, vm, _) =>
    {
        TaskNotice Notice(string key, string item) => new("t", "codex", "Codex", "Fix login page", TaskNoticeKind.CleanupApproved) { Cleanup = ("shop", item, key) };
        vm.OnTaskNotice(Notice("1", "one"));
        vm.OnTaskNotice(Notice("2", "two"));
        vm.OnTaskNotice(Notice("1", "one"));
        Assert.Contains("“one”", vm.ChatNotice);
        vm.ShowTaskList([Task_("t", AgentTaskStage.Working)], DateTime.UtcNow);
        // The card of the task does not say it, so it also shows above the full list.
        vm.IsExpanded = true;
        Assert.True(vm.ShowChatNotice);
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(5));
        Assert.Contains("“one”", vm.ChatNotice);
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(11));
        Assert.Contains("“two”", vm.ChatNotice);
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(30));
        Assert.Equal("", vm.ChatNotice);
        vm.OnTaskNotice(Notice("2", "two"));
        Assert.Equal("", vm.ChatNotice);
        vm.ShowTaskList([], Now);
        await InChinese(() =>
        {
            Assert.Equal("Skyreach 已为“Fix login page”（shop）批准一次清理：删除该任务自己创建的“one”。这不代表已经删除。", OverlayViewModel.FormatCleanup(Notice("3", "one")));
            return Task.CompletedTask;
        });
    });
}
