using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>
/// Several agents in one repository, with real Git in repositories that only live as long as a test. The tests are in several classes, because those run at the same time.
/// </summary>
public abstract class ParallelWork : IDisposable
{
    private protected const string Second = "codex@second";
    private protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private protected readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-parallel-");
    private protected readonly string _project, _state;
    private protected readonly IDisposable _accounts;
    private protected readonly ConcurrentQueue<Run> _runs = new();
    private protected readonly Other _claude, _antigravity;
    private protected readonly Codex _codex, _second;

    private protected static readonly ConcurrentQueue<string> Warnings = new();

    static ParallelWork()
    {
        Skyreach.Core.Diagnostics.Log.Written += (level, message) =>
        {
            if (level >= Skyreach.Core.Diagnostics.LogLevel.Warning) Warnings.Enqueue(message);
        };
        CodexAppServerBackend.PickupWait = TimeSpan.FromMilliseconds(150);
        CodexAppServerBackend.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    protected ParallelWork()
    {
        _project = _root.CreateSubdirectory("projects").CreateSubdirectory("app").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
        var profile = _root.CreateSubdirectory("profile");
        foreach (var name in new[] { ".codex", ".codex-second" }) File.WriteAllText(Path.Combine(profile.CreateSubdirectory(name).FullName, "config.toml"), "");
        _accounts = CodexAccounts.UseForTest(profile.FullName, Path.Combine(profile.FullName, ".codex"));
        (_claude, _antigravity) = (new("claude", "Claude Code", _project, _runs), new("antigravity", "Antigravity", _project, _runs));
        (_codex, _second) = (new("codex", _project, _runs), new(Second, _project, _runs));

        foreach (var folder in Directory.EnumerateDirectories(Template.Value, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(_project + folder[Template.Value.Length..]);
        foreach (var file in Directory.EnumerateFiles(Template.Value, "*", SearchOption.AllDirectories)) File.Copy(file, _project + file[Template.Value.Length..]);
    }

    /// <summary>The repository that every test starts with. It is made once and copied, because each call of Git costs more than the copy.</summary>
    private static readonly Lazy<string> Template = new(() =>
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-template-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Delete(new(folder));
        Git(folder, "init", "-q", "-b", "main");
        Directory.Delete(Path.Combine(folder, ".git", "hooks"), recursive: true); // Only samples.
        File.AppendAllText(Path.Combine(folder, ".git", "config"), "[user]\n\tname = Test\n\temail = test@localhost\n[core]\n\tautocrlf = false\n[commit]\n\tgpgsign = false\n");
        Write(folder, "shared.txt", "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\n");
        Write(folder, "old.txt", "old\n");
        Write(folder, ".gitignore", "*.secret\n");
        Git(folder, "add", "-A");
        Git(folder, "commit", "-q", "-m", "Start");
        return folder;
    });

    public void Dispose()
    {
        _accounts.Dispose();
        Delete(_root);
    }

    private static void Delete(DirectoryInfo folder)
    {
        // Git makes its objects read-only.
        foreach (var file in folder.EnumerateFiles("*", SearchOption.AllDirectories)) file.Attributes = FileAttributes.Normal;
        // Windows can still be releasing a Git working directory at teardown. Only retry
        // ERROR_SHARING_VIOLATION on this fixture's temporary tree. A lasting lock still fails.
        var elapsed = Stopwatch.StartNew();
        var wait = new SpinWait();
        while (true)
        {
            try { folder.Delete(recursive: true); return; }
            catch (IOException e) when (OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070020)
                && elapsed.Elapsed < TimeSpan.FromSeconds(1)) { wait.SpinOnce(); }
        }
    }

    /// <summary>With automatic merging off. <see cref="Merging"/> has it on.</summary>
    private protected AgentTasks Tasks()
    {
        var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? _codex : _second), _state, TimeProvider.System, _claude, _antigravity)
        {
            ConnectPc = (account, tools, _) =>
            {
                tools.Listed.TrySetResult();
                return Task.FromResult<ICodexAppServer>(account.IsDefault ? _codex : _second);
            }
        };
        Assert.Null(tasks.SetAutoMerge(false));
        return tasks;
    }

    private protected static string Git(string folder, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, string.Join(' ', arguments) + ": " + errors.Result);
        return output.Trim();
    }

    private protected static void Write(string folder, string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
        File.WriteAllText(Path.Combine(folder, file), text);
    }

    private protected static string ReadFile(string folder, string file) => File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n");
    private protected static void Change(string folder, string from, string to) => Write(folder, "shared.txt", ReadFile(folder, "shared.txt").Replace(from + "\n", to + "\n"));
    private protected static Task<ToolResult> Call(AgentTasks tasks, string tool, object args, bool maySend = true) => tasks.AskAsync(tool, JsonSerializer.SerializeToElement(args), maySend, default);
    private protected static JsonElement Details(ToolResult result) => JsonSerializer.Deserialize<JsonElement>(result.Text[(result.Text.LastIndexOf('\n') + 1)..]);

    private protected static async Task<string> SendAsync(AgentTasks tasks, object args)
    {
        var sent = await Call(tasks, AgentTools.Send, args);
        Assert.False(sent.Error, sent.Text);
        return Details(sent).Str("id");
    }

    private protected Task<string> NewAsync(AgentTasks tasks, string app, string message) => SendAsync(tasks, new { parallel = true, project = _project, app, message, when = "now", summary = message });

    private protected static async Task UntilAsync(Func<bool> done, string what)
    {
        for (var until = DateTime.UtcNow + Timeout; !done(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until, "Timed out: " + what + "\n" + string.Join('\n', Warnings.TakeLast(10)));
    }

    private protected async Task<Run> StartedAsync(string message)
    {
        await UntilAsync(() => _runs.Any(r => r.Message == message), message + " starts");
        return _runs.Last(r => r.Message == message);
    }

    private protected readonly Dictionary<string, string> _reports = [];

    private protected async Task<string> ReportAsync(AgentTasks tasks, string id)
    {
        await UntilAsync(() =>
        {
            while (tasks.NextReport() is { } next)
            {
                tasks.Reported(next.Id);
                _reports[next.Id] = next.Text;
                // Several that ended close together come in one message.
                if (!next.Id.StartsWith("updates:", StringComparison.Ordinal)) continue;
                var updates = JsonSerializer.Deserialize<JsonElement>(next.Text[(next.Text.IndexOf("\n{", StringComparison.Ordinal) + 1)..(next.Text.LastIndexOf('}') + 1)]).Items("updates").ToList();
                foreach (var part in next.Id["updates:".Length..].Split(',').Where(p => !p.Contains(':'))) _reports[part] = updates.First(u => u.Str("task_id") == part).GetRawText();
            }
            return _reports.ContainsKey(id);
        }, "report of " + id);
        return _reports[id];
    }

    private protected async Task<string> IntegrationReportAsync(AgentTasks tasks, string id)
    {
        // Combining, verifying and applying each start real processes. Detect a stalled step
        // without charging the next step for time spent on the previous one.
        while (tasks.Read(id) is { Ended: false } current)
        {
            var step = current.Steps.LastOrDefault()?.Text;
            await UntilAsync(() => tasks.Read(id) is not { Ended: false } next || next.Steps.LastOrDefault()?.Text != step,
                $"integration {id} to finish {step ?? "waiting to start"}");
        }
        return await ReportAsync(tasks, id);
    }

    private protected async Task<(bool Done, string Text)> IntegrateAsync(AgentTasks tasks, string id, string verify = "git --version", string conflicts = "stop")
    {
        var sent = await Call(tasks, AgentTools.Integrate, new { id, verify, conflicts });
        Assert.False(sent.Error, sent.Text);
        var task = Details(sent).Str("id");
        var text = await IntegrationReportAsync(tasks, task);
        return (text.Contains("\"state\": \"completed\""), text);
    }

    private protected async Task<(string Id, Run Run)> ApartAsync(AgentTasks tasks, string app, string message)
    {
        await NewAsync(tasks, "claude", "Blocks " + message);
        var blocks = await StartedAsync("Blocks " + message);
        var id = await NewAsync(tasks, app, message);
        var run = await StartedAsync(message);
        Assert.NotEqual(_project, run.Folder);
        blocks.Finish();
        return (id, run);
    }

    private protected sealed class Desktop : IDesktopControl, ITaskControlSource
    {
        public IDesktopControl BindTarget(TaskScope scope) => this;
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token) => Task.FromResult(new ToolResult(tool));
    }

    private protected string Plain(params string[] parts)
    {
        var folder = _root.CreateSubdirectory(Path.Combine(["plain", .. parts])).FullName;
        _codex.Projects.Add(folder);
        return folder;
    }

    private protected static Task<string> EditAsync(AgentTasks tasks, string project, string app, string message) => SendAsync(tasks, new { project, app, message, when = "now", summary = message });

    private protected sealed class Run(string app, string chat, string folder, string whole)
    {
        public string App => app;
        public string Chat => chat;
        public string Folder => folder;
        public string Whole => whole;
        public string Message { get; } = HandoverNote.Remove(whole);
        public readonly TaskCompletionSource<string?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Answer = "Done";
        public void Finish(string? problem = null) => Done.TrySetResult(problem);
    }

    /// <summary>Claude Code or Antigravity, with chats that a test ends.</summary>
    private protected sealed class Other(string app, string name, string project, ConcurrentQueue<Run> runs) : IOtherAgent
    {
        private readonly ConcurrentDictionary<string, OtherChat> _chats = new([new(app + "-old", new OtherChat(app, app + "-old", "Old chat", project, DateTime.UtcNow))]);
        public volatile bool Outside;
        public string App => app;
        public string Name => name;
        public string? CannotStart(string folder) => null;
        public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.FromResult(_chats.Values.ToList());
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => Task.FromResult<IReadOnlyList<ChatMessage>>([]);
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatRest?>(null);
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatTurn?>(null);
        public bool Busy(string id) => id == app + "-old" && Outside || runs.Any(r => r.Chat == id && !r.Done.Task.IsCompleted);
        public bool CanSteer(string id) => false;
        public IOtherRelay NewRelay() => new Relay(this);

        private sealed class Relay(Other owner) : IOtherRelay
        {
            private string App => owner.App;
            public bool OwnsRunningTask { get; private set; }
            public bool RunsElsewhere => false;
            public bool CanSteer => false;
            public string Written => "";
            public TokenUse? Tokens => null;
            public ModelRun? Run { get; set; }
            public event Action<ModelUse>? Used { add { } remove { } }
            public event Action<string>? Note { add { } remove { } }
            public event Action? RunsHere;
            public event Action<string, string>? Placed;
            public event Action<Delivery>? Delivered;

            private async Task<RelayResult> WorkAsync(Run run, string task, CancellationToken token)
            {
                owner.Add(run);
                (OwnsRunningTask, _) = (true, 0);
                RunsHere?.Invoke();
                Placed?.Invoke(run.Chat, task);
                Delivered?.Invoke(Delivery.Active);
                var problem = await run.Done.Task.WaitAsync(token);
                OwnsRunningTask = false;
                return new(true, problem, problem == null ? run.Answer : "");
            }

            public Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token)
            {
                var chat = new OtherChat(App, App + "-" + HandoverNote.Remove(message), title, folder, DateTime.UtcNow);
                owner._chats[chat.Id] = chat;
                return WorkAsync(new(App, chat.Id, folder, message), task, token);
            }

            public Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token) => WorkAsync(new(App, chat.Id, chat.Folder, message), task, token);

            public async Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token)
            {
                Delivered?.Invoke(Delivery.Active);
                var run = owner.Last(chat.Id);
                var problem = await run.Done.Task.WaitAsync(token);
                return new(true, problem, run.Answer);
            }

            public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) => throw new NotSupportedException();
            public Task SteerAsync(string message, Action<Delivery> report, CancellationToken token) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private void Add(Run run) => runs.Enqueue(run);
        private Run Last(string chat) => runs.Last(r => r.Chat == chat);
    }

    /// <summary>The Codex of one account, with any number of chats at once.</summary>
    private protected sealed class Codex(string app, string project, ConcurrentQueue<Run> runs) : ICodexAppServer
    {
        public readonly string Existing = Guid.NewGuid().ToString();
        public readonly ConcurrentBag<string> Projects = [project];
        private readonly ConcurrentDictionary<string, string> _folders = new();
        private readonly ConcurrentDictionary<string, (string Client, Run Run)> _turns = new();
        public event Action<string, JsonElement>? Notified { add { } remove { } }

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            _folders.TryAdd(Existing, project);
            var data = JsonSerializer.SerializeToElement(parameters);
            var id = data.Str("threadId");
            object Thread(string thread) => new { id = thread, name = "Chat", cwd = _folders[thread], updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            object result;
            switch (method)
            {
                case "thread/list": result = new { data = _folders.Where(f => data.Str("cwd") is not { Length: > 0 } cwd || cwd == f.Value).Select(f => Thread(f.Key)) }; break;
                case "project/list": result = new { data = Projects.Select((p, i) => new { id = "p" + i, name = Path.GetFileName(p), roots = new[] { new { path = p } }, updatedAt = 1 }) }; break;
                case "thread/read" when _folders.ContainsKey(id): result = new { thread = Thread(id) }; break;
                case "thread/read": throw new CodexAppServerException("not found", refused: true);
                case "thread/start":
                    var started = Guid.NewGuid().ToString();
                    _folders[started] = data.Str("cwd");
                    result = new { thread = Thread(started), reasoningEffort = "high" };
                    break;
                case "thread/turns/list":
                    result = new { data = _turns.TryGetValue(id, out var turn) ? new[] { Turn(turn.Client, turn.Run) } : [] };
                    break;
                case "thread/items/list": throw new CodexAppServerException("no anchors", refused: true);
                case "thread/queue/list": result = new { data = Array.Empty<object>() }; break;
                case "thread/queue/start": throw new CodexAppServerException("thread has an active writer", refused: true);
                case "thread/queue/add":
                    var run = new Run(app, id, _folders[id], data.Items("input").First().Str("text"));
                    _turns[id] = (data.Str("clientUserMessageId"), run);
                    runs.Enqueue(run);
                    result = new { queuedSubmission = new { id = "q" } };
                    break;
                default: result = new { }; break;
            }
            return Task.FromResult(FullAccess.Grant(method, JsonSerializer.SerializeToElement(result), task: true));
        }

        private static object Turn(string client, Run run)
        {
            var done = run.Done.Task.IsCompleted;
            var problem = done ? run.Done.Task.Result : null;
            return new
            {
                id = "turn-" + client, status = !done ? "inProgress" : problem == null ? "completed" : "failed", completedAt = done ? 1_800_000_000 : (long?)null, error = problem == null ? null : new { message = problem },
                items = new object[]
                {
                    new { type = "userMessage", id = "u", clientId = client, content = new[] { new { type = "text", text = run.Whole } } },
                    new { type = "agentMessage", id = "a", text = run.Answer }
                }
            };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private protected const string DoneLine = "Did it.\nSKYREACH: done | It is done.";
    private protected static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(150);

    private protected AgentTasks Merging(Func<string, Task>? step = null, TimeSpan? retry = null, Func<string, CancellationToken, Task<(bool, string?)>>? regression = null)
    {
        var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? _codex : _second), _state, TimeProvider.System, _claude, _antigravity)
        {
            MergeStep = step, MergeRetry = retry ?? Soon, RegressionRunner = regression
        };
        return tasks;
    }

    private protected string Main => Git(_project, "rev-parse", "refs/heads/main");
    private protected bool InMain(string commit) => Git(_project, "branch", "--contains", commit, "--list", "main").Length > 0;

    private protected static string Commit(string folder, string message, params string[] files)
    {
        Git(folder, ["add", "-f", "--", .. files]);
        Git(folder, "commit", "-q", "-m", message);
        return Git(folder, "rev-parse", "HEAD");
    }

    private protected static async Task<BranchMerge> MergeAsync(AgentTasks tasks, string id, MergeState state, MergeNeed need = MergeNeed.None)
    {
        BranchMerge? merge = null;
        // A check starts real programs, which take long on a busy computer. Only a merge that does not get any further is late.
        var (at, until) = ("", DateTime.UtcNow + Timeout);
        bool Reached()
        {
            merge = tasks.Merges.Find(id);
            if (merge?.State == state && merge.Need == need) return true;
            var now = $"{merge?.State} {tasks.Read(AgentTasks.MergePrefix + id)?.Steps.LastOrDefault()?.Id}";
            if (now != at) (at, until) = (now, DateTime.UtcNow + Timeout);
            return false;
        }
        try { for (; !Reached(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until, $"Timed out: merge is {state} {need}\n" + string.Join('\n', Warnings.TakeLast(10))); }
        catch (Exception error) { throw new InvalidOperationException($"{merge?.State} {merge?.Need}: {merge?.Text}\n{merge?.Output}", error); }
        return merge!;
    }

    /// <summary>A task beside another one that only keeps the project's folder busy and then ends.</summary>
    private protected async Task<(string Id, Run Run)> BesideAsync(AgentTasks tasks, string message = "Change", string app = "claude", object? extra = null)
    {
        var first = await NewAsync(tasks, "antigravity", "Busy " + message);
        var busy = await StartedAsync("Busy " + message);
        var id = extra == null ? await NewAsync(tasks, app, message) : await SendAsync(tasks, extra);
        var run = await StartedAsync(message);
        busy.Finish();
        await ReportAsync(tasks, first);
        Assert.NotEqual(_project, run.Folder);
        return (id, run);
    }

    private protected static void End(Run run, string answer = DoneLine)
    {
        run.Answer = answer;
        run.Finish();
    }

    /// <summary>As the version with a switch and a confirmed command for each project saved it.</summary>
    private protected void SaveOld(bool? auto, params BranchMerge[] merges)
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "branch-merges.json"), JsonSerializer.Serialize(new
        {
            Projects = new[] { new { Repo = BranchMerges.RepoOf(_project), Top = _project, Auto = auto, Command = "", Confirmed = "", ConfirmedAt = (DateTime?)null } }, Merges = merges
        }));
    }

    /// <summary>A finished task from then, on its branch and in its worktree.</summary>
    private protected BranchMerge OldMerge(string id, string file, MergeState state, MergeNeed need, string reason = "")
    {
        var top = Path.Combine(_root.FullName, "old-" + id);
        var start = Main;
        Git(_project, "worktree", "add", "-q", "-b", "skyreach/" + id, top, "main");
        Write(top, file, "x\n");
        return new()
        {
            Id = id, Repo = BranchMerges.RepoOf(_project)!, Project = _project, ProjectTop = _project, Top = top, Branch = "skyreach/" + id, Target = "main", Start = start, Commit = Commit(top, "Old " + id, file),
            Label = "Old " + id, State = state, Need = need, Reason = reason, Created = DateTime.UtcNow, Changed = DateTime.UtcNow
        };
    }

    private protected const string Solution = "<Project><Target Name=\"Restore\" /><Target Name=\"Build\" /><Target Name=\"VSTest\"><Error Condition=\"Exists('broken.cs')\" Text=\"It is broken\" /></Target></Project>\n";
}
