using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The models that the user picks for the agents.</summary>
public partial class CompanionOverlayTests
{
    private static AgentModel Model_(string id, string name, params string[] efforts) => new(id, name, efforts);
    private static AgentModels ClaudeModels(AgentModel opus, bool sonnet = true)
    {
        var (fable, balanced) = (Model_("claude-fable-5-2", "Fable 5.2", "low", "medium", "high", "xhigh", "max"), Model_("claude-sonnet-5-6", "Sonnet 5.6", "low", "medium", "high", "xhigh", "max"));
        var tiers = new Dictionary<string, AgentModel> { [AgentModels.Flagship] = fable, [AgentModels.Balanced] = opus };
        if (sonnet) tiers[AgentModels.Economy] = balanced;
        return new([opus, balanced, fable, Model_("claude-haiku-4-5", "Haiku 4.5")], tiers, ["low", "medium", "high", "max"]);
    }

    [Fact]
    public Task DshSettingsAndDraftRefreshOnlyAuthorizedModelsWithoutChangingASavedChoice() => Run(async (host, _, _) =>
    {
        var root = Skyreach.Core.AppPaths.ConfigDirectory;
        var dsh = new UiFakeOther(root, "dsh");
        var models = new AgentModels([Model_("a", "Alpha", "low", "max"), Model_("b", "Beta")],
            new Dictionary<string, AgentModel>(), []) { DefaultAvailable = false };
        dsh.Catalog = models;
        await host.Agents.DisposeAsync();
        host.Agents = new AgentTasks(_ => throw new CodexAppServerException("No Codex"), root, dsh);
        var settings = new SettingsViewModel(host);
        try
        {
            host.ChooseModel(ChatProviders.DeepSeekHarness, new("a", "max"));
            var card = settings.Agents.Single(a => a.Provider == ChatProviders.DeepSeekHarness);
            var draft = new AgentModelPicker("dsh", dsh.Name, host.Agents, () => host.Agents.Choice("dsh"),
                _ => throw new InvalidOperationException("Refresh changed a draft"), draft: true);
            foreach (var picker in new[] { card.Picker, card.SideModel, draft })
            {
                dsh.Catalog = models;
                await picker.RefreshAsync();
                Assert.Equal(["Alpha", "Beta"], picker.Models.Select(m => m.Label));
                Assert.Equal(["", "low", "max"], picker.Efforts.Select(m => m.Value));
                dsh.Catalog = models with { Models = [models.Models[1]] };
                await picker.RefreshAsync();
                Assert.True(picker.Failed);
                Assert.Null(picker.Model);
                Assert.Equal("Beta", Assert.Single(picker.Models).Label);
                dsh.Catalog = null;
                await picker.RefreshAsync();
                Assert.Empty(picker.Models);
                // The picker above the one for side chats tells it for both.
                if (picker == card.SideModel) Assert.Equal("", picker.Status);
                else Assert.Contains("Sign in", picker.Status);
                dsh.Catalog = models;
                await picker.RefreshAsync();
                Assert.Equal(("a", "max"), (picker.Model!.Value, picker.Effort!.Value));
                Assert.False(picker.Failed);
            }
            Assert.Equal(("a", "max"), (host.Settings.DshModel, host.Settings.DshEffort));
        }
        finally { settings.Detach(); }
    });

    [Fact]
    public Task AnAgentHasOneModelForTheMenuTheSettingsAndItsTasks() => Run(async (host, vm, _) =>
    {
        Assert.Null(host.Settings.CodexModel);
        var settings = new SettingsViewModel(host);
        try
        {
            Assert.Equal(["Codex", "Claude Code", "Antigravity", "DeepSeek Harness"], settings.Agents.Select(a => a.Name));
            Assert.Equal([true, false, false, false], settings.Agents.Select(a => a.IsMain));
            var codex = settings.Agents[0].Picker;
            // Looking at the settings is no choice.
            codex.Show();
            Assert.Equal((null, "Default"), (host.Settings.CodexModel, codex.Model!.Label));

            vm.SelectModel("tier:balanced", "high");
            await UntilAsync(() => codex.Model?.Value == "tier:balanced" && codex.Effort?.Value == "high");
            Assert.Equal(("tier:balanced", "high"), (host.Settings.CodexModel, host.Settings.CodexEffort));
            Assert.Equal(new ModelChoice("tier:balanced", "high"), host.Agents.Choice("codex"));

            codex.Model = codex.Models.Single(m => m.Value == "tier:flagship");
            Assert.Equal(("tier:flagship", "tier:flagship"), (host.ChatModel.Model, host.Agents.Choice("codex").Model));

            // An agent that does not run the main chat keeps its own.
            var claude = settings.Agents[1].Picker;
            claude.Show();
            claude.Model = claude.Models.Single(m => m.Value == "tier:economy");
            Assert.Equal(("tier:economy", "tier:economy", "tier:flagship"), (host.Settings.ClaudeModel, host.Agents.Choice("claude").Model, host.ChatModel.Model));

            // Each account keeps an independent side-chat choice.
            var side = settings.Agents[0].SideModel;
            side.Show();
            Assert.Equal(("Model for side chats", "tier:economy"), (side.ModelLabel, side.Model!.Value));
            side.Model = side.Models.Single(m => m.Value == "tier:balanced");
            Assert.Equal(("tier:balanced", "tier:flagship"), (host.Settings.SideChatChoice("codex").Model, host.Settings.CodexModel));
            Assert.Equal(new ModelChoice("tier:balanced", "medium"), host.Agents.SideChoice("codex"));
            Assert.Equal(AgentTasks.DefaultSideModel, host.Agents.SideChoice("claude"));
            Assert.Equal("tier:economy", host.Settings.ClaudeModel);
        }
        finally { settings.Detach(); }
    });

    [Fact]
    public Task WorkInOtherChatsThatWasTurnedOffStaysOffUntilTheUserTurnsItOn() => Run(async (host, _, _) =>
    {
        host.Store.Update(s => s.AgentTasks = false);
        var settings = new SettingsViewModel(host);
        var window = new Skyreach.App.Views.SettingsWindow(settings);
        try
        {
            window.Show();
            window.ShowPage("tasks");
            await UntilAsync(() => window.FindControl<Control>("AgentTasksOff")!.IsEffectivelyVisible);
            settings.TurnOnAgentTasksCommand.Execute(null);
            Assert.True(host.Settings.AgentTasks);
            await UntilAsync(() => !window.FindControl<Control>("AgentTasksOff")!.IsVisible);
            // The chat can still turn it off.
            host.Store.Update(s => s.AgentTasks = false);
            await UntilAsync(() => window.FindControl<Control>("AgentTasksOff")!.IsVisible);
        }
        finally
        {
            window.Close();
            settings.Detach();
        }
    });

    [Fact]
    public Task TheModelButtonNamesTheTiersModelAndLevel()
    {
        var chat = new PickingChat();
        return Run(async (_, vm, _) =>
        {
            ModelOption[] options = [new("", ""), new("tier:balanced", "GPT-6.2-Sol"), new("tier:economy", "", Available: false)];
            chat.Show(new(options, "tier:balanced", "high", Current: "GPT-6.2-Sol"));
            await UntilAsync(() => vm.ModelLabel == "GPT-6.2-Sol · High");
            chat.Show(new(options, "tier:economy"));
            await UntilAsync(() => vm.ModelLabel == "Economy: not available");
            chat.Show(new(options, Current: "GPT-6-Luna"));
            await UntilAsync(() => vm.ModelLabel == "GPT-6-Luna");
            Assert.Equal(["Default", "Balanced: GPT-6.2-Sol", "Economy: not available"], options.Select(AgentModelPicker.Title));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task OneSwitchControlsAllSidePickersAndKeepsTheirChoices() => Run(async (host, vm, _) =>
    {
        var choice = new ModelChoice("tier:balanced", "high");
        host.Store.Update(s =>
        {
            s.AllowSideChats = false;
            s.SideChatModels["codex"] = choice;
        });
        host.ApplySideModels();
        var settings = new SettingsViewModel(host);
        var window = new Skyreach.App.Views.SettingsWindow(settings);
        try
        {
            window.Show();
            var toggle = window.FindControl<ToggleSwitch>("AllowSideChatsSwitch")!;
            var list = window.FindControl<ItemsControl>("AgentList")!;
            ComboBox[] Boxes(AgentModelPicker picker) => list.GetVisualDescendants().OfType<ComboBox>()
                .Where(box => box.DataContext == picker).ToArray();
            await UntilAsync(() => settings.Agents.All(a => Boxes(a.SideModel).Length == 2));
            Assert.False(toggle.IsChecked);
            foreach (var enabled in new[] { false, true, false, true })
            {
                toggle.IsChecked = enabled;
                await UntilAsync(() => host.Agents.AllowSideChats == enabled && settings.Agents.All(a => Boxes(a.SideModel)[0].IsEffectivelyEnabled == enabled));
                Assert.Equal(enabled, host.Settings.AllowSideChats);
                foreach (var agent in settings.Agents)
                {
                    Assert.True(Boxes(agent.Picker)[0].IsEffectivelyEnabled);
                    Assert.Equal(enabled && agent.SideModel.HasEfforts, Boxes(agent.SideModel)[1].IsEffectivelyEnabled);
                }
                if (!enabled) await Set(vm, "codex_side_chat_model", "tier:economy");
                Assert.Equal(choice, host.Settings.SideChatChoice("codex"));
                Assert.Equal(choice, host.Agents.SideChoice("codex"));
            }
        }
        finally
        {
            window.Close();
            settings.Detach();
        }
    });

    [Fact]
    public Task SideChatPickerAndToolsUseOnlyTheirOwnAgent() => Run(async (host, vm, _) =>
    {
        var models = ClaudeModels(Model_("claude-opus-5-6", "Opus 5.6", "low", "high"));
        await host.Agents.DisposeAsync();
        host.Agents = new AgentTasks(_ => throw new CodexAppServerException("No Codex here"), Skyreach.Core.AppPaths.ConfigDirectory,
            new ClaudeTasks(new ClaudeSessions(Skyreach.Core.AppPaths.ConfigDirectory), () => "claude.exe") { ReadModels = (_, _) => Task.FromResult(models) });
        var settings = new SettingsViewModel(host);
        try
        {
            var picker = settings.Agents.Single(a => a.Provider.App == "claude").SideModel;
            await picker.LoadAsync();
            Assert.Equal("medium", picker.Effort!.Value);
            picker.Model = picker.Models.Single(m => m.Value == "tier:balanced");
            await UntilAsync(() => picker.Efforts.Count == 2);
            Assert.Equal(["low", "high"], picker.Efforts.Select(e => e.Value));
            picker.Effort = picker.Efforts.Last();
            Assert.Equal(new ModelChoice("tier:balanced", "high"), host.Agents.SideChoice("claude"));
            await Set(vm, "claude_side_chat_model", "claude-sonnet-5-6");
            await Set(vm, "claude_side_chat_effort", "max");
            Assert.Equal(new ModelChoice("claude-sonnet-5-6", "max"), host.Agents.SideChoice("claude"));
            Assert.Equal(AgentTasks.DefaultSideModel, host.Agents.SideChoice("codex"));
            Assert.Null(host.Settings.ClaudeModel);
        }
        finally { settings.Detach(); }
    });

    [Fact]
    public Task ModelsForTasksAreShownSavedAndFollowNewVersions() => Run(async (host, _, _) =>
    {
        var newest = Model_("claude-opus-5-6", "Opus 5.6", "low", "medium", "high", "xhigh", "max");
        var models = ClaudeModels(newest);
        await host.Agents.DisposeAsync();
        host.Agents = new AgentTasks(_ => throw new CodexAppServerException("No Codex here"), Skyreach.Core.AppPaths.ConfigDirectory,
            new ClaudeTasks(new ClaudeSessions(Skyreach.Core.AppPaths.ConfigDirectory), () => "claude.exe") { ReadModels = (_, _) => Task.FromResult(models) });
        var settings = new SettingsViewModel(host);
        try
        {
            var (codex, claude) = (settings.Agents[0].Picker, settings.Agents[1].Picker);
            settings.SetChatPageOpen(true);
            await UntilAsync(() => claude.Models.Count > 4 && !claude.Busy && !codex.Busy);
            string[] Labels() => claude.Models.Select(m => m.Label).ToArray();
            Assert.Equal(["Default", "Flagship: Fable 5.2", "Balanced: Opus 5.6", "Economy: Sonnet 5.6", "Opus 5.6", "Sonnet 5.6", "Fable 5.2", "Haiku 4.5"], Labels());
            Assert.Equal((null, "", "Default", "Default"), (host.Settings.ClaudeModel, host.Settings.ClaudeEffort, claude.Model!.Label, claude.Effort!.Label));
            Assert.Equal(["Default", "Low", "Medium", "High", "Maximum"], claude.Efforts.Select(e => e.Label));
            // Without its list, an app still shows the tiers, but no model that Skyreach would have to invent.
            Assert.True(codex.Failed);
            Assert.Equal(["Default", "Flagship", "Balanced", "Economy"], codex.Models.Select(m => m.Label));

            claude.Model = claude.Models[2];
            await UntilAsync(() => claude.Efforts.Count == 6);
            claude.Effort = claude.Efforts.Single(e => e.Value == "xhigh");
            await UntilAsync(() => host.Settings.ClaudeEffort == "xhigh");
            Assert.Equal("tier:balanced", host.Settings.ClaudeModel);

            // A task or a refresh finds a new version.
            models = ClaudeModels(newest = Model_("claude-opus-5-7", "Opus 5.7", "low", "medium", "high", "xhigh", "max"));
            await host.Agents.ModelsAsync("claude", refresh: true, default);
            await UntilAsync(() => claude.Model?.Label == "Balanced: Opus 5.7");
            Assert.Equal(("tier:balanced", "xhigh"), (host.Settings.ClaudeModel, host.Settings.ClaudeEffort));

            // A level that the next model lacks goes back to the default, and the user reads why.
            claude.Model = claude.Models.Single(m => m.Label == "Haiku 4.5");
            await UntilAsync(() => claude.Status.Length > 0);
            Assert.Equal(("claude-haiku-4-5", "", false), (host.Settings.ClaudeModel, host.Settings.ClaudeEffort, claude.HasEfforts));
            Assert.Contains("Extra high", claude.Status);

            // What is saved stays, also when it is not offered now.
            claude.Model = claude.Models.Single(m => m.Value == "tier:economy");
            models = ClaudeModels(newest, sonnet: false);
            await claude.RefreshAsync();
            await UntilAsync(() => claude.Failed);
            Assert.Equal(("Economy: not available", "tier:economy"), (claude.Model!.Label, host.Settings.ClaudeModel));

            await InChinese(async () =>
            {
                models = ClaudeModels(newest);
                await claude.RefreshAsync();
                await UntilAsync(() => claude.Model?.Label == "经济：Sonnet 5.6");
            });
        }
        finally { settings.Detach(); }
        // The next start.
        var again = new SettingsViewModel(host);
        again.SetChatPageOpen(true);
        await UntilAsync(() => again.Agents[1].Picker.Model?.Label == "Economy: Sonnet 5.6");
        again.Detach();
    });
}
