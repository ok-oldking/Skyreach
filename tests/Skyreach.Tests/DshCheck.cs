using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Dsh;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>Opt in to the installed CLI only. No account data, no existing sessions, no user settings.</summary>
public sealed class DshCheck(ITestOutputHelper log)
{
    [Fact]
    public async Task IsolatedOfficialCli()
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_CHECK_DSH") != "1") return;
        var exe = DshCli.Find() ?? throw new InvalidOperationException(DshCli.Missing);
        var temp = Directory.CreateTempSubdirectory("skyreach-dsh-");
        try
        {
            var folder = temp.CreateSubdirectory("合成测试 & #1").FullName;
            var home = temp.CreateSubdirectory("home").FullName;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            var token = timeout.Token;
            Task<IAcp> Connect(string cwd, bool read, bool task, CancellationToken stop)
            {
                var command = DshCli.Command(exe, cwd, read, task, home: Path.Combine(home, ".dsh"));
                var env = command.Environment;
                foreach (var key in env.Keys.ToList())
                    if (key.StartsWith("DSH_", StringComparison.OrdinalIgnoreCase) && key != "DSH_PERMISSION_MODE"
                        || key.StartsWith("DEEPSEEK_", StringComparison.OrdinalIgnoreCase)) env.Remove(key);
                env["HOME"] = env["USERPROFILE"] = home;
                env["APPDATA"] = Path.Combine(home, "roaming");
                env["LOCALAPPDATA"] = Path.Combine(home, "local");
                env["DSH_HOME"] = Path.Combine(home, ".dsh");
                env["TMP"] = env["TEMP"] = temp.FullName;
                env["PWD"] = cwd;
                return AcpConnection.StartAsync(command, DshCli.Errors, stop, true);
            }

            await using var tools = new CodexMcpHost();
            tools.Lookup = new ProjectLookup(() => false, (_, _) => Task.FromResult(""), token);
            await tools.StartAsync();
            string? id = null;
            var turn = new DshTurn(Connect) { Opened = value => id = value };
            var error = await Assert.ThrowsAnyAsync<Exception>(() => turn.RunAsync(folder, null, true, true,
                new("", "合成测试。不要使用工具，只回答明白。", []), null, tools, null, token));
            Assert.False(turn.Submitted);
            Assert.False(turn.Confirmed);
            Assert.Equal(DshCli.NoModels, DshCli.Error(error));
            Assert.Null(id);
            Assert.True(tools.Listed.Task.IsCompletedSuccessfully);
            log.WriteLine("Official ACP initialized, MCP listed, no authorized model. No prompt submitted.");
            await using (var first = await Connect(folder, true, true, token))
            {
                var session = await first.CallAsync("session/new", new { cwd = folder, mcpServers = Array.Empty<object>() }, token);
                id = session.Str("sessionId");
                await first.CallAsync("session/close", new { sessionId = id }, token);
            }

            await using var next = await Connect(folder, true, true, token);
            Assert.False(next.TakesAudio);
            var parameters = new { cwd = folder, sessionId = id, mcpServers = Array.Empty<object>() };
            var opened = await next.CallAsync("session/resume", parameters, token);
            Assert.NotEmpty(DshCli.Models(opened).Models);
            var changed = await next.CallAsync("session/set_config_option", new { sessionId = id, configId = "reasoning_effort", value = "low" }, token);
            Assert.Equal("low", DshCli.Option(changed, "reasoning_effort").Str("currentValue"));
            await next.CallAsync("session/close", new { sessionId = id }, token);
            await Assert.ThrowsAsync<AcpException>(() => next.CallAsync("session/resume", parameters with { cwd = home }, token));
            Assert.Empty(Directory.GetFiles(folder));
            log.WriteLine("Resumed after process exit, set low effort, refused wrong cwd. No inference was authenticated.");
        }
        finally { temp.Delete(true); }
    }
}
