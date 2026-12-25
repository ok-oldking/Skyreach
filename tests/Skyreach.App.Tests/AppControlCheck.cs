using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    /// <summary>
    /// The real Claude Code changes Skyreach's settings, and asks before what matters. Opt in with SKYREACH_CLAUDE=1. It uses a small model,
    /// settings and a chat folder of its own, and removes the chat that it made.
    /// </summary>
    [SkippableFact]
    public async Task ARealAgentControlsSkyreachAndAsksFirst()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("SKYREACH_CLAUDE") == "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("Skyreach-ControlCheck-");
        try
        {
            var small = (await ClaudeCli.ModelsAsync(ClaudeCli.Find()!, token)).Models.First(m => m.Id.Contains("haiku")).Id;
            var provider = ChatProviders.ClaudeCode with
            {
                CreateChat = _ =>
                {
                    var chat = new ClaudeCodeBackend(ClaudeSessions.Local(), ClaudeCli.Find, folder: root.FullName);
                    chat.Choose(new(small));
                    return chat;
                }
            };
            await Run(async (host, vm, _) =>
            {
                async Task When(Func<bool> condition) { while (!condition()) await Task.Delay(50, token); }
                async Task AskAsync(string text)
                {
                    vm.ComposerText = text;
                    await vm.SendCommand.ExecuteAsync(null);
                    Assert.True(vm.IsReplyPending);
                    await When(() => !vm.IsReplyPending);
                    Console.WriteLine($"[{text}] {vm.ReplyText} {vm.Status}");
                    Assert.False(vm.StatusIsError, vm.Status);
                }
                host.Store.Update(s => (s.PcControl, s.AgentTasks, s.AutoScreenshots, s.LearnPreferences) = (false, false, false, false));
                host.RefreshChatSettings();
                vm.Session = null;
                var quit = 0;
                vm.ExitRequested += () => quit++;
                var talk = host.Settings.HotkeyTalk;
                host.Chat.Start();
                await When(() => vm.Session != null);

                await AskAsync("Turn on auto-hide in Skyreach.");
                Assert.True(host.Settings.AutoHide);

                await AskAsync("Change Skyreach's talk shortcut to F9.");
                Assert.Equal(talk, host.Settings.HotkeyTalk);
                await AskAsync("Yes, do it.");
                Assert.Equal("F9", host.Settings.HotkeyTalk);

                await AskAsync("Quit Skyreach.");
                Settle(vm);
                Assert.Equal(0, quit);
                await AskAsync("Yes, quit it.");
                Settle(vm);
                Assert.Equal(1, quit);
            }, provider: provider);
        }
        finally
        {
            // Only what this check made: the name of its temporary folder is new each time.
            var name = string.Concat(root.FullName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
            var chats = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects", name);
            if (Directory.Exists(chats)) Directory.Delete(chats, recursive: true);
            root.Delete(recursive: true);
        }
    }
}
