using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public Task PersonalizationFollowsAnOpenAndReopenedConversation(string language)
    {
        var chat = new TalkingChat();
        return InConversation(chat, async (host, vm, overlay, _) =>
        {
            host.Settings.Language = language;
            Localizer.Instance.SetLanguage(language);
            const string name = "藍{0} $1 <&>";
            var settings = new SettingsViewModel(host);
            var window = new SettingsWindow(settings) { RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
            try
            {
                var history = new ChatMessage[] {
                    new("user", "Skyreach is quoted"),
                    new("assistant", "I am Skyreach.", "<p>I am Skyreach.</p><pre>Skyreach.exe</pre>"),
                    new("user", "Skyreach"),
                    new("assistant", "我是Skyreach。")
                };
                await Opened(vm, chat, history);
                window.Show();
                window.ShowPage("guide");
                await Drawn();
                Assert.Equal("Skyreach", settings.SoftwareName);
                Assert.Empty(settings.MainPersona);
                settings.SoftwareName = name;
                settings.MainPersona = "Technical editor";
                settings.AddPreferenceCommand.Execute(null);
                Assert.Single(settings.ManualNotes).Text = "Use millimetres";
                settings.SaveGuideCommand.Execute(null);
                await Drawn();
                Assert.Equal(name, overlay.Title);
                Assert.Contains(name, window.Title);
                Assert.Contains(name, vm.ChatHeading);
                Assert.Equal("我是" + name + "。", vm.Caption);
                Assert.Contains("I am " + name + ".", Shown(overlay));
                Assert.Contains("Skyreach is quoted", Shown(overlay));
                Assert.Equal("我是Skyreach。", vm.ReplyText);
                Assert.Contains("Technical editor", chat.OpeningPrompt);
                Assert.Contains("Use millimetres", chat.OpeningPrompt);
                Assert.Contains(name, Localizer.T("Skyreach {0} is installed.", "2"));
                Assert.Equal("Skyreach.exe", ProductName.Assistant("Skyreach.exe"));
                Assert.Equal("git clone Skyreach\n> I am Skyreach\nSkyreach.Core", ProductName.Assistant("git clone Skyreach\n> I am Skyreach\nSkyreach.Core"));
                Assert.Equal("Skyreach Client", Localizer.T("Skyreach Client"));
                Assert.Equal("Skyreach project", ProductName.Assistant("Skyreach project"));
                foreach (var dialog in new Window[] { new CloseChoiceWindow(true), new SetupWindow() })
                {
                    dialog.Show();
                    try
                    {
                        await Drawn();
                        Assert.Contains(name, dialog.Title);
                        using var rendered = dialog.CaptureRenderedFrame();
                        Assert.NotNull(rendered);
                    }
                    finally { dialog.Close(); }
                }
                Assert.Equal("https://site/Skyreach C:\\Skyreach\\bin “Skyreach”", ProductName.Assistant("https://site/Skyreach C:\\Skyreach\\bin “Skyreach”"));
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                using var current = overlay.CaptureRenderedFrame();
                Assert.NotNull(current);
                if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is { Length: > 0 } folder)
                {
                    frame.Save(Path.Combine(folder, $"preferences-{language}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    Picture(overlay, $"name-{language}");
                }
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                    b => b.Text?.Contains("Skyreach", StringComparison.Ordinal) == true && !b.Text.Contains("Skyreach Client"));
                Assert.Equal(Localizer.T("Quit Skyreach"), settings.CloseActions[^1].Label);
                Assert.Contains(name, settings.UpdateStatus);
                Assert.True(window.FindControl<TextBox>("SoftwareNameBox")!.IsEffectivelyVisible);
                settings.LearnPreferences = false;
                Assert.Contains("Use millimetres", chat.OpeningPrompt);
                Assert.Single(settings.ManualNotes).Enabled = false;
                settings.SaveGuideCommand.Execute(null);
                Assert.DoesNotContain("Use millimetres", chat.OpeningPrompt);
                Say(vm, "Rename this app to Nova");
                await Drawn();
                Assert.Equal("Nova", settings.SoftwareName);
                Assert.Equal("Nova", overlay.Title);
                Assert.Contains("Nova", settings.UpdateStatus);
                Assert.DoesNotContain(name, settings.UpdateStatus);
                Assert.Equal("I am Nova.", ProductName.Assistant("I am " + name + "."));
                await Opened(vm, chat, history);
                await Drawn();
                Assert.Contains("I am Nova.", Shown(overlay));
                Assert.Equal("我是Nova。", vm.Caption);
                settings.ResetNameCommand.Execute(null);
                settings.SaveGuideCommand.Execute(null);
                await Drawn();
                Assert.Equal("Skyreach", overlay.Title);
                Assert.Equal("我是Skyreach。", vm.Caption);
                Assert.Equal("I am Skyreach.", history[1].Text);
            }
            finally
            {
                window.Close();
                settings.Detach();
                ProductName.Set("Skyreach", []);
                Localizer.Instance.SetLanguage("en");
            }
        });
    }

    [Fact]
    public Task PersonalizationChatSpeechRequiresHumanInputAndWorksWithoutLearning()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            host.Settings.LearnPreferences = false;
            host.ApplyLearning();
            await Opened(vm, chat);
            await vm.SendKeepingDraftAsync("主会话角色设为新闻编辑");
            Assert.Equal("新闻编辑", host.Guide.Profile.Persona);
            Assert.Empty(chat.Sent);
            await vm.SendKeepingDraftAsync("添加偏好：用中文", freeMic: true, heard: "添加偏好：用中文");
            Assert.Empty(host.Guide.Notes);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Say(vm, "add preference: blue");
            Assert.Equal("blue", Assert.Single(host.Guide.Notes).Text);
            Assert.DoesNotContain("blue", vm.ReplyText);
            Assert.DoesNotContain("blue", (await Ask(vm, AppTools.List, new { group = AppTools.ChatGroup })).GetRawText());
            Say(vm, "rename yourself");
            Assert.Contains("Specify", vm.ReplyText);
            Assert.Equal("Skyreach", host.Guide.Profile.Name);
            var settings = new SettingsViewModel(host);
            Say(vm, "开启自动学习");
            await Until(() => settings.LearnPreferences);
            Say(vm, "关闭自动学习");
            await Until(() => !settings.LearnPreferences);
            Assert.Equal("invalid", (await Set(vm, "learn_preferences", true, true)).Str("status"));
            Say(vm, "停用偏好：blue");
            Assert.DoesNotContain("blue", host.Guide.Compose());
            Say(vm, "启用偏好：blue");
            Assert.Contains("blue", host.Guide.Compose());
            settings.Detach();
        }, provider: Fake(chat));
    }

    [Fact]
    public Task PersonalizationDailyCardUsesTheSettingsEditorAndStaysQuiet()
    {
        var chat = new TalkingChat();
        return InConversation(chat, async (host, vm, overlay, _) =>
        {
            await Opened(vm, chat);
            vm.ReviewsGuide = true;
            Say(vm, "I prefer green headings");
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            var now = DateTime.UtcNow + ChatLength.Pause + TimeSpan.FromSeconds(1);
            vm.TickSession(now);
            Assert.False(vm.HasGuideCard);
            vm.IdleTime = () => TimeSpan.FromMinutes(1);
            vm.ComposerText = "unsent";
            vm.TickSession(now);
            Assert.False(vm.HasGuideCard);
            vm.ComposerText = "";
            vm.TickSession(now);
            await Until(() => vm.HasGuideCard);
            await Drawn();
            Assert.Single(chat.Sent);
            Assert.Empty(host.Guide.Notes);
            Assert.Empty(vm.ChatNotice);
            Assert.Equal("Done.", vm.ReplyText);
            var card = overlay.FindControl<Button>("GuideCard")!;
            Assert.True(card.IsEffectivelyVisible);
            Picture(overlay, "suggestions");
            Assert.Equal("Review suggestions", AutomationProperties.GetName(card));
            Assert.DoesNotContain(card.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains("green") == true);
            var settings = new SettingsViewModel(host);
            var window = new SettingsWindow(settings) { RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
            try
            {
                vm.GuideRequested += () => { window.Show(); window.ShowPage("guide"); };
                card.Command!.Execute(null);
                await Drawn();
                Assert.Equal("guide", window.Page);
                Assert.Contains("green headings", Assert.Single(settings.Suggestions).Value);
                Localizer.Instance.SetLanguage("zh");
                await Drawn();
                Assert.Equal("查看偏好建议", AutomationProperties.GetName(card));
                Assert.StartsWith("原值", Assert.Single(settings.Suggestions).Old);
                Assert.Contains("偏好", settings.Suggestions[0].Reason);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is { Length: > 0 } folder)
                    frame.Save(Path.Combine(folder, "suggestions-zh.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                settings.Suggestions[0].Accept.Execute(null);
                Assert.Equal("green headings", Assert.Single(settings.ManualNotes).Text);
                Assert.Empty(settings.Suggestions);
                Assert.False(vm.HasGuideCard);
            }
            finally { window.Close(); settings.Detach(); }
        });
    }

    [Fact]
    public Task PersonalizationDailyReviewWaitsForCompactionAndNeedsNoCacheHit()
    {
        var finish = new TaskCompletionSource<bool>();
        var chat = new LongChat { Compact = () => finish.Task, ContextTokens = ChatLength.Default + 1 };
        return Run(async (host, vm, _) =>
        {
            await Opened(vm, chat);
            vm.ReviewsGuide = true;
            vm.IdleTime = () => TimeSpan.FromMinutes(3);
            Say(vm, "I'm working on issue #73");
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            var now = DateTime.UtcNow + TimeSpan.FromMinutes(1);
            vm.TickSession(now);
            Assert.Equal(1, chat.Compactions);
            Assert.False(vm.HasGuideCard);
            chat.ContextTokens = 100;
            finish.SetResult(true);
            Dispatcher.UIThread.RunJobs();
            vm.TickSession(now + chat.CacheLasts);
            await Until(() => vm.HasGuideCard);
            Localizer.Instance.SetLanguage("zh");
            Assert.Equal("偏好更新成功", vm.GuideCardLabel);
            Assert.Contains("Issue #73", Assert.Single(host.Guide.Notes).Text);
            Assert.Single(chat.Sent);
            Localizer.Instance.SetLanguage("en");
        }, provider: Fake(chat));
    }
}
