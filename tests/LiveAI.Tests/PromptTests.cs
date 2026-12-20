using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using Microsoft.Playwright;

namespace LiveAI.Tests;

public class PromptTests
{
    [Theory]
    [InlineData("en", "silently infer", "ask one short question", "Charts, images", "listening alone")]
    [InlineData("zh", "不要复述错词", "请简短地问一句", "图表、图片", "只听语音")]
    public void DefaultUsesContextWithoutAnnouncingDictationCorrections(string language, string dictation,
        string oldClarification, string visuals, string listening)
    {
        var settings = new AppSettings { Language = language };
        Assert.Contains(dictation, settings.Instructions);
        Assert.DoesNotContain(oldClarification, settings.Instructions);
        Assert.Contains(visuals, settings.Instructions);
        Assert.Contains(listening, settings.Instructions);
        Assert.DoesNotMatch(@"(?i)\b(?:games?|gaming)\b|游戏", settings.Instructions);
    }

    [Theory]
    [InlineData("custom", "请用中文回答。")]
    [InlineData("none", "")]
    [InlineData("default", null)]
    [InlineData("missing", null)]
    public void MigratesOneSelectionAndKeepsTheOldLibraryForRecovery(string selection, string? expected)
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """
                {"language":"zh","default_provider":"gemini","chat_destination":"old","chat_window":"old",
                 "prompts":{"zh":{"selected_id":"SELECT","items":[
                    {"id":"default","name":"默认","text":"Previous default"},
                    {"id":"custom","name":"Mine","text":"请用中文回答。现在只需回复“准备好了”。"}]},
                  "en":{"selected_id":"a","items":[{"id":"a","name":"Another","text":"Keep this"}]}}}
                """.Replace("SELECT", selection));
            var store = new SettingsStore(path);
            Assert.Equal(expected, store.Settings.Prompt);
            Assert.Equal(expected ?? ChatPrompt.Default("zh"), store.Settings.Instructions);
            store.Settings.Prompt = "First line\nSecond line";
            store.Settings.Language = "en";
            store.SaveNow();
            var loaded = new SettingsStore(path);
            Assert.Equal("First line\nSecond line", loaded.Settings.Instructions);
            Assert.Equal("chatgpt", loaded.Settings.DefaultProvider);
            Assert.Contains("Keep this", loaded.Settings.LegacyPrompts!.Value.ToString());
            Assert.DoesNotContain("chat_destination", File.ReadAllText(path));
            Assert.DoesNotContain("chat_window", File.ReadAllText(path));
            loaded.Settings.Prompt = null;
            loaded.SaveNow();
            Assert.Equal(ChatPrompt.Default("en"), new SettingsStore(path).Settings.Instructions);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void OnlyExplicitSidebarRequestsOpenDesktopAcrossRestartsAndPromptEdits()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            var root = Path.Combine(folder.FullName, "A B #默认", "LiveAI");
            var file = Path.Combine(root, "AGENTS.md");
            var links = new List<string>();
            var store = new SettingsStore(path);
            var first = new CodexWorkspace(store, links.Add) { Folder = root };
            store.Settings.Prompt = "First instruction";
            first.SyncPrompt();
            store.SaveNow();
            Assert.Contains("First instruction", File.ReadAllText(file));
            var loaded = new SettingsStore(path);
            var second = new CodexWorkspace(loaded, links.Add) { Folder = root };
            second.SyncPrompt();
            loaded.Settings.Prompt = "Second instruction";
            second.SyncPrompt();
            Assert.Empty(links);
            Assert.Contains("Second instruction", File.ReadAllText(file));
            Assert.DoesNotContain("First instruction", File.ReadAllText(file));
            loaded.Settings.Prompt = "";
            second.SyncPrompt();
            Assert.False(File.Exists(file));
            Assert.Empty(links);
            second.AddToSidebar();
            Assert.Equal("codex://new?path=" + Uri.EscapeDataString(root), Assert.Single(links));
            second.AddToSidebar();
            Assert.Equal(2, links.Count);
            File.WriteAllText(file, "Personal instructions");
            Assert.Throws<IOException>(second.SyncPrompt);
            Assert.Equal("Personal instructions", File.ReadAllText(file));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void FailedDesktopLaunchCanBeRetried()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var store = new SettingsStore(Path.Combine(folder.FullName, "config.json"));
            var attempts = 0;
            var workspace = new CodexWorkspace(store, _ =>
            {
                if (++attempts == 1) throw new IOException();
            }) { Folder = folder.FullName };
            Assert.Throws<IOException>(() => workspace.AddToSidebar());
            workspace.SyncPrompt();
            Assert.Equal(1, attempts);
            workspace.AddToSidebar();
            Assert.Equal(2, attempts);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static string BrowserChannel()
    {
        var chrome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google/Chrome/Application/chrome.exe");
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft/Edge/Application/msedge.exe");
        Skip.IfNot(File.Exists(chrome) || File.Exists(edge), "Requires Chrome or Edge");
        return File.Exists(chrome) ? "chrome" : "msedge";
    }

    private static Task<IBrowser> LaunchAsync(IPlaywright playwright) =>
        playwright.Chromium.LaunchAsync(new() { Channel = BrowserChannel(), Headless = true });

    [Theory]
    [InlineData("gemini")]
    [InlineData("claude-code")]
    public void UnfinishedProvidersAreUnavailableAndOldSettingsFallBackToChatGpt(string provider)
    {
        var settings = new AppSettings { DefaultProvider = provider, CodexChat = "saved" };
        settings.ChatModels[provider] = new ModelChoice();
        settings.ChatModels["chatgpt"] = new ModelChoice();
        settings.Normalize();
        Assert.Equal("chatgpt", settings.DefaultProvider);
        Assert.Equal("saved", settings.CodexChat);
        Assert.Equal("chatgpt", Assert.Single(settings.ChatModels).Key);
        Assert.IsType<ChatGptProvider>(Assert.Single(ChatProviders.CreateAll()).Value);
        settings.DefaultProvider = CodexAppServerBackend.Id;
        settings.Normalize();
        Assert.Equal(CodexAppServerBackend.Id, settings.DefaultProvider);
    }

    [SkippableFact]
    public async Task AmbiguousWebProjectNamesStopBeforeCreatingOrEditingAnything()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = """
                <nav><a href="/g/g-p-one/project">LiveAI (Auto-managed)</a>
                  <a href="/g/g-p-two/project">LiveAI (Auto-managed)</a></nav>
                <button data-app-action-sidebar-project-create onclick="window.clicked=true">Create</button>
                """
        }));
        await page.GotoAsync("https://chatgpt.com/");
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "Instructions",
            new Dictionary<string, ModelChoice>()));
        Assert.Null(await chat.SyncProjectAsync(page, null));
        Assert.Equal("https://chatgpt.com/", page.Url);
        Assert.False(await page.EvaluateAsync<bool>("!!window.clicked"));
    }

    [SkippableFact]
    public async Task WebProjectCreatesOnceUpdatesAndClearsWithoutSendingOrReplacingTheActiveChat()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var context = await playwright.Chromium.LaunchPersistentContextAsync("",
            new() { Channel = BrowserChannel(), Headless = true });
        var page = context.Pages.Single();
        var signedIn = false;
        await page.Context.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = signedIn ? new { user = true } : new { } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                <nav>
                  <button data-app-action-sidebar-project-create onclick="create.hidden=false">New project</button>
                  <a href="/g/g-p-other/project">Other</a>
                </nav>
                <div role="dialog" id="create" hidden>
                  <input name="project-name">
                  <button type="submit" onclick="createProject()">Create</button>
                </div>
                <main><h1><button aria-haspopup="dialog" onclick="showSettings()">Settings</button></h1></main>
                <div role="dialog" id="settings" hidden>
                  <input name="project-name" id="nameField">
                  <details><summary>Instructions</summary><textarea id="field" name="project-instructions"></textarea></details>
                  <button type="submit" onclick="localStorage.saved=field.value; localStorage.writes++; settings.hidden=true">Save</button>
                </div>
                <form>
                  <div contenteditable="true" role="textbox" id="prompt-textarea"></div>
                  <button type="button" data-testid="send-button" onclick="localStorage.sent='yes'">Send</button>
                </form>
                <script>
                  if (localStorage.project) {
                    document.querySelector('nav').insertAdjacentHTML('beforeend',
                      '<div data-app-action-sidebar-project-id="g-p-id" data-app-action-sidebar-project-label="LiveAI (Auto-managed)"></div>');
                  }
                  function createProject() {
                    localStorage.creates=Number(localStorage.creates||0)+1;
                    localStorage.writes=0;
                    localStorage.project=create.querySelector('input').value;
                    create.hidden=true;
                    history.pushState({}, '', '/g/g-p-id/project');
                  }
                  function showSettings() {
                    nameField.value=localStorage.project;
                    field.value=localStorage.saved||'';
                    settings.hidden=false;
                  }
                  document.onkeydown=e=>{if(e.key==='Escape') settings.hidden=true};
                </script>
                """ }));
        var options = new BrowserOptions(false, "chatgpt", [], "First line\r\n下一行", new Dictionary<string, ModelChoice>());
        await using var chat = new ChatBrowser(options);
        var provider = chat.Providers["chatgpt"];
        ChatSession? session = null;
        chat.SessionChanged += value => session = value;
        await chat.BeginChatAsync(page, provider);
        await chat.TryFinishOpeningAsync();
        Assert.Null(session);
        signedIn = true;
        await page.EvaluateAsync("history.replaceState({}, '', '/c/old')");
        await chat.TryFinishOpeningAsync();
        Assert.Equal(provider.HomeUrl, page.Url);
        await chat.TryFinishOpeningAsync();
        var project = Assert.IsType<ChatProject>(session?.Project);
        Assert.Equal("LiveAI (Auto-managed)", project.Name);
        Assert.Equal("https://chatgpt.com/g/g-p-id/project", page.Url);
        Assert.Equal("First line\n下一行", await page.EvaluateAsync<string>("localStorage.saved"));
        await chat.BeginChatAsync(page, provider);
        await chat.TryFinishOpeningAsync();
        Assert.Equal(project, session?.Project);
        Assert.Equal("1", await page.EvaluateAsync<string>("localStorage.creates"));
        Assert.Equal("1", await page.EvaluateAsync<string>("localStorage.writes"));

        await page.GotoAsync("https://chatgpt.com/c/active");
        await page.Locator("#prompt-textarea").FillAsync("draft");
        foreach (var text in new[] { "Edited instructions", "" })
        {
            chat.Reconfigure(options with { ProjectInstructions = text });
            Assert.Equal(project, await chat.SyncProjectAsync(page, project, background: true));
            Assert.Equal(text, await page.EvaluateAsync<string>("localStorage.saved"));
            Assert.Equal("draft", await page.Locator("#prompt-textarea").InnerTextAsync());
            Assert.Equal("https://chatgpt.com/c/active", page.Url);
            Assert.Single(page.Context.Pages);
        }
        await page.EvaluateAsync("localStorage.project='Renamed by user'");
        chat.Reconfigure(options);
        Assert.Null(await chat.SyncProjectAsync(page, project, background: true));
        Assert.Contains("Could not sync", chat.ProjectSyncStatus);
        Assert.Equal("3", await page.EvaluateAsync<string>("localStorage.writes"));
        Assert.Null(await page.EvaluateAsync<string?>("localStorage.sent"));
    }

    [Theory]
    [InlineData("chatgpt", "https://chatgpt.com/c/abc?model=test", "chatgpt/abc")]
    [InlineData("gemini", "https://gemini.google.com/u/1/app/abc/#end", null)]
    [InlineData("chatgpt", "https://chatgpt.com/g/g-p-42-example/c/abc", "chatgpt/abc")]
    [InlineData("chatgpt", "https://chatgpt.com/g/demo/c/abc", null)]
    [InlineData("chatgpt", "https://chatgpt.com/g/demo/project", null)]
    [InlineData("gemini", "https://chatgpt.com/c/abc", null)]
    [InlineData("gemini", "https://gemini.google.com/app", null)]
    public void OnlyDirectChatsHaveKeys(string site, string url, string? expected) =>
        Assert.Equal(expected, ChatProviders.ConversationKey(site, url));

    [Fact]
    public void OnlyWholeUserMessagesCountAsEvidence()
    {
        ChatMessage[] history = [new("assistant", "Test"), new("user", "Can you explain Test?"), new("user", "My\n  prompt")];
        Assert.False(PromptHistory.Matches(history, "Test"));
        Assert.True(PromptHistory.Matches(history, "My prompt"));
        Assert.False(PromptHistory.Matches(history, "My prompt!"));
    }

    [SkippableFact]
    public async Task RecentChatHidesLegacySetupAndNeverSendsInstructions()
    {
        const string site = "chatgpt";
        const string url = "https://chatgpt.com/c/example";
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        var folder = Directory.CreateTempSubdirectory("liveai-recent-");
        var path = Path.Combine(folder.FullName, "chat-prompts.json");
        var previous = "First prompt";
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = new { user = true } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = $$"""
                <nav><conversations-list>
                  <a href="{{url}}">My chat</a><a href="{{url}}?duplicate">Same chat</a>
                  <a href="/g/demo/project">Project</a><a href="https://example.com/c/other">Other site</a>
                </conversations-list></nav>
                <user-query data-message-author-role="user">{{previous}}</user-query>
                <model-response data-message-author-role="assistant"><div class="markdown">Ready</div></model-response>
                <user-query data-message-author-role="user">My question</user-query>
                <model-response data-message-author-role="assistant"><div class="markdown">My answer</div></model-response>
                <form>
                  <div class="ql-editor" contenteditable="true" role="textbox" id="prompt-textarea"></div>
                  <button data-testid="send-button" aria-label="Send message" type="button">Send</button>
                </form>
                <script>
                  document.querySelector('button').onclick = () => {
                    const message = document.createElement('user-query');
                    message.dataset.messageAuthorRole = 'user';
                    message.textContent = document.querySelector('#prompt-textarea').innerText;
                    message.id = 'sent';
                    document.body.append(message);
                  };
                </script>
                """ }));
        try
        {
            var first = new BrowserOptions(false, site, [], previous, new Dictionary<string, ModelChoice>());
            async Task<ChatSession> Open(BrowserOptions options)
            {
                await using var chat = new ChatBrowser(options, promptHistoryPath: path);
                var provider = chat.Providers[site];
                ChatSession? session = null;
                chat.SessionChanged += value => session = value;
                chat.OpeningFailed += message => Assert.Fail(message);
                await chat.OpenRecentChatAsync(page, provider, url);
                var recent = Assert.Single(await chat.ListRecentChatsAsync(page, provider));
                Assert.Equal("My chat", recent.Title);
                Assert.True(recent.IsCurrent);
                return Assert.IsType<ChatSession>(session);
            }

            new PromptHistory(path).Remember("chatgpt/example", previous);
            await Open(first with { ProjectInstructions = "" });
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            var loaded = await Open(first);
            Assert.Equal(["My question", "My answer"], loaded.History!.Select(m => m.Text));
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            previous = "Older messages no longer rendered";
            await Open(first);
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            await Open(first with { ProjectInstructions = "Edited instructions" });
            Assert.Empty(await page.Locator("#sent").AllTextContentsAsync());
            await Open(first);
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
            Assert.DoesNotContain("Edited instructions", File.ReadAllText(path));

            // A redirect to another chat must never receive the selected prompt.
            await page.RouteAsync(url, route => route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = "<script>history.replaceState(null, '', location.pathname + '-other')</script>",
            }));
            await using var redirected = new ChatBrowser(first, promptHistoryPath: path);
            string? failure = null;
            redirected.OpeningFailed += message => failure = message;
            await redirected.OpenRecentChatAsync(page, redirected.Providers[site], url);
            Assert.Equal(url + "-other", page.Url);
            Assert.Contains("No prompt was sent", failure);
            Assert.Equal(0, await page.Locator("#sent").CountAsync());
        }
        finally { folder.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task ChatGptProjectDestinationAndConversationLinksStayScoped()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = new { user = true } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                <nav><a href="/g/g-p-123-demo/project">Demo</a>
                  <a href="/g/g-p-123-demo/c/chat">Project chat</a>
                  <a href="/c/outside">Outside</a>
                  <a href="https://example.com/g/g-p-123-demo/c/wrong">External</a>
                </nav><form><div role="textbox" contenteditable="true" id="prompt-textarea"></div></form>
                """ }));
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "", new Dictionary<string, ModelChoice>()));
        var provider = chat.Providers["chatgpt"];
        await page.GotoAsync(provider.HomeUrl);
        var chats = await chat.ListRecentChatsAsync(page, provider);
        Assert.Equal(2, chats.Count);
        var project = Assert.IsType<ChatProject>(chats[0].Scope);
        Assert.Equal("Demo", project.Name);
        Assert.Null(chats[1].Scope);
        ChatSession? session = null;
        chat.SessionChanged += value => session = value;
        await chat.BeginChatAsync(page, provider, project);
        await chat.TryFinishOpeningAsync();
        Assert.Equal(project.Id, page.Url);
        Assert.Equal(project, session?.Project);
    }

    [SkippableFact]
    public async Task SwitchingWebProjectsResumesTheFirstScopedConversationWithoutSending()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright);
        var page = await browser.NewPageAsync();
        var project = new ChatProject("https://chatgpt.com/g/g-p-demo/project", "Demo", "ChatGPT");
        await page.RouteAsync("**/*", route => route.Request.Url.EndsWith("/api/auth/session")
            ? route.FulfillAsync(new() { Json = new { user = true } })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                <nav>
                  <a href="/c/outside">Outside</a>
                  <a href="/g/g-p-demo/project">Demo</a>
                  <a href="/g/g-p-demo/c/latest">Latest</a>
                  <a href="/g/g-p-demo/c/older">Older</a>
                </nav>
                <div data-message-author-role="user">Question</div>
                <div data-message-author-role="assistant"><div class="markdown">Answer</div></div>
                <form><div id="prompt-textarea" role="textbox" contenteditable="true"></div></form>
                """ }));
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "Do not send", new Dictionary<string, ModelChoice>()));
        var provider = chat.Providers["chatgpt"];
        await page.GotoAsync(provider.HomeUrl);
        ChatSession? session = null;
        chat.SessionChanged += value => session = value;
        chat.OpeningFailed += error => Assert.Fail(error);
        await chat.SwitchProjectAsync(page, provider, project);
        Assert.Equal("https://chatgpt.com/g/g-p-demo/c/latest", page.Url);
        Assert.Equal("Latest", session?.Title);
        Assert.Equal(project, session?.Project);
        Assert.Equal(["Question", "Answer"], session!.History!.Select(m => m.Text));
        Assert.Empty(await page.Locator("#prompt-textarea").InnerTextAsync());

        var previous = session.Id;
        await page.RouteAsync(provider.HomeUrl, route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = """<form><div id="prompt-textarea" role="textbox" contenteditable="true"></div></form>"""
        }));
        await chat.SwitchProjectAsync(page, provider, null);
        Assert.Null(session);
        await chat.TryFinishOpeningAsync();
        Assert.NotNull(session);
        Assert.NotEqual(previous, session.Id);
        Assert.Null(session.Project);
        Assert.Null(session.History);
        Assert.Equal(provider.HomeUrl, page.Url);
        Assert.Empty(await page.Locator("#prompt-textarea").InnerTextAsync());
    }

    [SkippableFact]
    public async Task CollapsedWebProjectLoadsWithoutChangingTheActiveChat()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        using var playwright = await Playwright.CreateAsync();
        await using var context = await playwright.Chromium.LaunchPersistentContextAsync("",
            new() { Channel = BrowserChannel(), Headless = true });
        var page = context.Pages.Single();
        var project = new ChatProject("https://chatgpt.com/g/g-p-123-demo/project", "Demo", "ChatGPT");
        await context.RouteAsync("**/*", route => route.FulfillAsync(new()
        {
            ContentType = "text/html", Body = route.Request.Url == project.Id
                ? """<main><a href="/c/inside">Inside</a></main><nav><a href="/c/unrelated">Other</a></nav>"""
                : """<nav><a href="/g/g-p-123-demo/project">Demo</a><a href="/c/current">Current</a></nav>"""
        }));
        await page.GotoAsync("https://chatgpt.com/c/current");
        await using var chat = new ChatBrowser(new BrowserOptions(false, "chatgpt", [], "", new Dictionary<string, ModelChoice>()));
        var item = Assert.Single(await chat.ListRecentChatsAsync(page, chat.Providers["chatgpt"], project));
        Assert.Equal("Inside", item.Title);
        Assert.Equal(project, item.Scope);
        Assert.Equal("https://chatgpt.com/c/current", page.Url);
        Assert.Same(page, Assert.Single(context.Pages));
    }
}
