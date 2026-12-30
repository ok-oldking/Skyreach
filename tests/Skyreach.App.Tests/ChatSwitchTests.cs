using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Localization;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Skyreach.App.Tests;

/// <summary>Another agent takes over the main chat while Skyreach runs.</summary>
public partial class CompanionOverlayTests
{
    private sealed class ClosingChat : PlainChat, IAsyncDisposable
    {
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask IAsyncDisposable.DisposeAsync()
        {
            Closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public Task AnotherAgentTakesOverAndTheOldOneIsNoLongerHeard()
    {
        var (first, second) = (new ClosingChat(), new SkilledChat());
        Dictionary<string, string> firstSaved = [], secondSaved = [];
        var workspace = new PlainWorkspace();
        var (one, two) = (Fake(first, saved: firstSaved), Fake(second, workspace, secondSaved) with { Id = "other", Name = "Other" });
        return Run(async (host, vm, _) =>
        {
            first.Show(new ChatSession("a", "plain", [new("user", "Hello"), new("assistant", "Hi.")]));
            await Until(() => vm.Session?.Id == "a");
            vm.ComposerText = "Question";
            vm.SendCommand.Execute(null);

            // A reply would be lost, so nothing changes.
            Assert.False(host.SwitchProvider(two));
            Assert.Same(first, host.Chat);
            first.Finish();
            await Until(() => !vm.IsReplyPending);
            first.OwnsRunningTask = true;
            Assert.False(host.SwitchProvider(two));
            first.OwnsRunningTask = false;

            vm.ComposerText = "A draft";
            Assert.True(host.SwitchProvider(two));
            await first.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(second, host.Chat);
            Assert.Equal(("other", "Other"), (host.Provider.Id, host.Provider.Name));
            Assert.True(workspace.Synced > 0);
            Assert.True(vm.CanWatch && vm.HasAutoScreenshots);
            Assert.Same(vm.Snapshots, second.Snapshots);
            // The conversation stays on the screen.
            Assert.Equal((null, "A draft", "Question", "Done."), (vm.Session, vm.ComposerText, vm.Prompt, vm.ReplyText));

            // What the old one still has to say belongs to a chat that is gone.
            first.Show(new ChatSession("late", "plain"));
            first.Answer("Late");
            second.Show(new ChatSession("b", "other"));
            await Until(() => vm.Session?.Id == "b");
            Assert.Equal("Done.", vm.ReplyText);

            vm.SendCommand.Execute(null);
            Assert.Equal("A draft", Assert.Single(second.Sent).Text);
            Assert.Single(first.Sent);
            second.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal("Done.", vm.ReplyText);

            // Each one saves its own chat.
            vm.NewChatCommand.Execute(null);
            Assert.Equal((false, "new-chat"), (firstSaved.ContainsKey("chat"), secondSaved["chat"]));
        }, provider: one);
    }

    [Fact]
    public Task TheRealAgentsSwitchBothWaysWithTheirOwnChatModelVoiceAndTexts() => Run(async (host, vm, _) =>
    {
        host.Store.Update(s =>
        {
            (s.CodexChat, s.ClaudeChat, s.AntigravityChat) = ("codex-chat", "claude-chat", "agy-chat");
            (s.DshChat, s.DshModel, s.DshEffort) = ("dsh-chat", "test-model", "low");
            (s.CodexModel, s.ClaudeModel, s.AntigravityModel) = ("tier:flagship", "tier:economy", "tier:balanced");
            s.PlayingBackend = "codex";
            s.SttBackend = "codex";
        });
        // Nothing is open yet, so each agent opens the chat that it had last.
        vm.Session = null;
        // No real agent is asked for its models.
        await host.Agents.DisposeAsync();
        host.Agents = new AgentTasks(_ => throw new CodexAppServerException("No Codex here"), Skyreach.Core.AppPaths.ConfigDirectory);
        var settings = new SettingsViewModel(host);
        AddTheme();
        var window = new Skyreach.App.Views.SettingsWindow(settings);
        try
        {
            window.Show();
            string[] Texts(string page)
            {
                window.ShowPage(page);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
            }
            // Each entry of the list opens the page of the same name. The last one, About, has the app's name as its title.
            var entries = window.FindControl<ListBox>("NavList")!.Items.Cast<ListBoxItem>().Select(i => Avalonia.Automation.AutomationProperties.GetName(i)).ToArray();
            Assert.Equal(entries.Length, Skyreach.App.Views.SettingsWindow.Pages.Count);
            string Title() => window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Classes.Contains("pageTitle")).Text!;
            foreach (var (page, entry) in Skyreach.App.Views.SettingsWindow.Pages.Zip(entries))
            {
                Texts(page);
                Assert.Equal(page == "about" ? "Skyreach" : entry, Title());
            }
            Assert.Contains("Work in your other chats", Texts("tasks"));
            Assert.Contains("Let Codex control this PC", Texts("chat"));
            Assert.Contains("Direct audio to Codex (default)", Texts("recording"));
            Assert.True(settings.HasCodexVoice && settings.UseCodexVoice);
            Assert.True(vm.IsCodex && host.UsesDirectAudio);

            settings.UseForChatCommand.Execute(settings.Agents.Single(a => a.Provider.Id == ClaudeCodeBackend.Id));
            Assert.IsType<ClaudeCodeBackend>(host.Chat);
            Assert.Equal(("tier:economy", "claude-chat", ClaudeCodeBackend.Id), (host.ChatModel.Model, host.SavedChat, host.Settings.DefaultProvider));
            Assert.Equal(("Claude Code", "tier:economy"), (settings.Agents.Single(a => a.IsMain).Name, settings.Agents[1].Picker.Model!.Value));
            Assert.False(vm.IsCodex || host.UsesDirectAudio || host.PlayingBackend == "codex");
            Assert.True(vm.CanWatch && vm.HasAutoScreenshots);
            var chat = Texts("chat");
            Assert.Contains("Let Claude Code control this PC", chat);
            Assert.Contains("Claude Code and its tasks can run commands with your normal PC permissions without asking. " +
                "Codex tasks may ask you to review a specific command in the chat. Organization policies still apply.", chat);
            Assert.DoesNotContain(chat, t => t.Contains("{0}") || t.Contains("{}"));
            var recording = Texts("recording");
            Assert.Contains(recording, t => t.StartsWith("Claude Code takes no recordings"));
            Assert.Contains("Speech model", recording);
            Assert.DoesNotContain("Direct audio to Codex (default)", recording);
            Assert.DoesNotContain("Codex Read Aloud", Texts("reading"));
            Localizer.Instance.SetLanguage("zh");
            Assert.Contains("允许 Claude Code 控制这台电脑", Texts("chat"));
            Localizer.Instance.SetLanguage("en");

            settings.UseForChatCommand.Execute(settings.Agents.Single(a => a.Provider.Id == AntigravityBackend.Id));
            Assert.IsType<AntigravityBackend>(host.Chat);
            Assert.Equal(("tier:balanced", "agy-chat", AntigravityBackend.Id), (host.ChatModel.Model, host.SavedChat, host.Settings.DefaultProvider));
            // It hears recordings like Codex, but does not speak.
            Assert.True(host.UsesDirectAudio && settings.AgentTakesAudio);
            Assert.False(vm.IsCodex || host.PlayingBackend == "codex");
            Assert.True(vm.CanWatch && vm.HasAutoScreenshots);
            recording = Texts("recording");
            Assert.Contains("Direct audio to Antigravity (default)", recording);
            Assert.Contains(recording, t => t.StartsWith("Sends Ogg Opus to an audio-capable Antigravity model."));
            Assert.DoesNotContain(recording, t => t.Contains("Codex"));
            Assert.Contains(Texts("chat"), t => t.Contains("agy login"));
            Assert.Contains("Let Antigravity control this PC", Texts("chat"));
            Assert.DoesNotContain("Codex Read Aloud", Texts("reading"));

            settings.UseForChatCommand.Execute(settings.Agents.Single(a => a.Provider == ChatProviders.DeepSeekHarness));
            Assert.Equal(("dsh", "dsh-chat", "dsh"), (host.Chat.ProviderId, host.SavedChat, host.Settings.DefaultProvider));
            Assert.Equal(new ModelChoice("test-model", "low"), host.ChatModel);
            Assert.Equal(host.ChatModel, host.Agents.Choice("dsh"));
            Assert.False(host.UsesDirectAudio || settings.AgentTakesAudio || vm.IsCodex);
            Assert.True(settings.TranscribesHere && vm.HasAutoScreenshots);
            Assert.Contains("Speech model", Texts("recording"));
            Assert.Contains(Texts("chat"), t => t.Contains("dsh acp"));

            settings.UseForChatCommand.Execute(settings.Agents.Single(a => a.Provider.Id == CodexAppServerBackend.Id));
            Assert.IsType<CodexAppServerBackend>(host.Chat);
            // Nothing that the user chose for Codex was changed.
            Assert.Equal(("tier:flagship", "codex-chat", "codex", "codex"),
                (host.ChatModel.Model, host.SavedChat, host.PlayingBackend, host.Settings.SttBackend));
            Assert.True(vm.IsCodex && host.UsesDirectAudio);
            Assert.Contains("Let Codex control this PC", Texts("chat"));

            // While a message is under way the choice goes back.
            vm.IsReplyPending = true;
            settings.UseForChatCommand.Execute(settings.Agents.Single(a => a.Provider.Id == ClaudeCodeBackend.Id));
            Assert.Equal("Codex", settings.Agents.Single(a => a.IsMain).Name);
            Assert.IsType<CodexAppServerBackend>(host.Chat);
            Assert.NotEmpty(settings.ChatAgentStatus);
            vm.IsReplyPending = false;
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
            settings.Detach();
        }
    });
}
