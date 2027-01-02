using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    internal static void AddLauncher(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, ".venv", "Scripts"));
        File.WriteAllText(Path.Combine(folder, "launch_mcp.py"), "");
        File.WriteAllText(Path.Combine(folder, ".venv", "Scripts", "python.exe"), "");
    }

    [Fact]
    public async Task CodexDoesNotOfferAnAdministratorLauncher()
    {
        AddLauncher(_wow);
        var codex = new Codex(_wow) { RunsHere = true };
        var connected = new TaskCompletionSource<CodexMcpHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            Desktop = new TestDesktop(),
            ConnectPc = (_, tools, _) =>
            {
                tools.Listed.TrySetResult();
                connected.SetResult(tools);
                return Task.FromResult<ICodexAppServer>(codex);
            }
        };
        Assert.False((await Call(tasks, AgentTools.Send, new { project = _wow, app = "codex", message = "Go" })).Error);
        var host = await connected.Task.WaitAsync(Timeout);
        Assert.Equal(["access"], host.Groups().Select(g => g.Name));
        Assert.DoesNotContain("start_admin_mcp", host.Instructions(null));
        await UntilAsync(() => codex.Whole != null);
        if (OperatingSystem.IsWindows()) Assert.Contains("let that program request Windows UAC", codex.Whole);
        codex.Status = "completed";
        await ReportAsync(tasks);
    }
}
