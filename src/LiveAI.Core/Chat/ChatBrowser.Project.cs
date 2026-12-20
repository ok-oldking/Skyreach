using System.Text.Json;
using LiveAI.Core.Diagnostics;
using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

public sealed partial class ChatBrowser
{
    private const string ProjectSyncError = "Could not sync the LiveAI project. Check ChatGPT sign-in and project settings.";
    private ChatProject? _managedProject;
    private const string WaitingForSignIn = "Waiting for ChatGPT sign-in…";
    private const string ProjectSyncing = "Syncing ChatGPT project instructions…";
    private volatile string _projectSyncStatus = WaitingForSignIn;
    private int _syncQueued;
    public string ProjectSyncStatus => _projectSyncStatus;
    public event Action? ProjectSyncChanged;

    private void ReportProjectSync(string status)
    {
        if (_projectSyncStatus == status) return;
        _projectSyncStatus = status;
        ProjectSyncChanged?.Invoke();
    }

    private void RequestProjectSync()
    {
        ReportProjectSync(ProjectSyncing);
        // Edits can arrive while a previous save is still being verified.
        if (Interlocked.Exchange(ref _syncQueued, 1) != 0) return;
        Enqueue(async () =>
        {
            Interlocked.Exchange(ref _syncQueued, 0);
            // Startup uses the latest instructions once sign-in completes.
            if (_openingProvider != null && _useManagedProject) return;
            if (_page is not { IsClosed: false } page)
            {
                ReportProjectSync(ProjectSyncError);
                return;
            }
            if (_session == null)
            {
                await BeginChatAsync(page, _providers[ChatProviders.DefaultId]);
                return;
            }
            await SyncProjectAsync(page, _managedProject, background: true);
        });
    }

    internal async Task<ChatProject?> SyncProjectAsync(IPage page, ChatProject? project, bool background = false)
    {
        ReportProjectSync(ProjectSyncing);
        try
        {
            var instructions = _options.ProjectInstructions.ReplaceLineEndings("\n").Trim();
            if (background)
            {
                _managedProject = await WithBackgroundPageAsync(page, async tab =>
                {
                    await NavigateProjectAsync(tab, project?.Id ?? "https://chatgpt.com/");
                    return await ConfigureProjectAsync(tab, project, instructions);
                });
            }
            else _managedProject = await ConfigureProjectAsync(page, project, instructions);
            if (Volatile.Read(ref _syncQueued) == 0) ReportProjectSync("Synced to the ChatGPT project.");
            return _managedProject;
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException)
        {
            // Locator failures may include the value passed to FillAsync.
            Log.Warning($"Could not sync ChatGPT project instructions ({error.GetType().Name}).");
            ReportProjectSync(ProjectSyncError);
            return null;
        }
    }

    private static Task NavigateProjectAsync(IPage page, string url) =>
        page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });

    private async Task<ChatProject> ConfigureProjectAsync(IPage page, ChatProject? project, string instructions)
    {
        if (project == null) project = await FindOrCreateProjectAsync(page);
        if (project.Name != ChatProject.ManagedName || !ChatProviders.IsProjectUrl(project.Id))
            throw new InvalidOperationException("Unexpected project");

        var settings = page.Locator("main h1 button[aria-haspopup=dialog]");
        var dialog = page.Locator("[role=dialog]:visible:has(textarea[name=project-instructions])");
        var field = dialog.Locator("textarea[name=project-instructions]");
        async Task VerifyTargetAsync()
        {
            var name = await dialog.Locator("input[name=project-name]").InputValueAsync(new() { Timeout = 10_000 });
            if (name != ChatProject.ManagedName || !SameProject(page.Url, project.Id))
                throw new InvalidOperationException("ChatGPT project changed");
        }

        _stop.Token.ThrowIfCancellationRequested();
        if (!SameProject(page.Url, project.Id)) throw new InvalidOperationException("Unexpected project URL");
        await Dom.ClickWhenReadyAsync(page, settings);
        await VerifyTargetAsync();
        if (await field.InputValueAsync() != instructions)
        {
            if (!await field.IsVisibleAsync())
                await Dom.ClickWhenReadyAsync(page, dialog.Locator("details:has(textarea[name=project-instructions]) summary"));
            await field.FillAsync(instructions);
            if (await field.InputValueAsync() != instructions) throw new InvalidOperationException("Instructions were truncated");
            await VerifyTargetAsync();
            _stop.Token.ThrowIfCancellationRequested();
            await Dom.ClickWhenReadyAsync(page, dialog.Locator("button[type=submit]"));
            await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 10_000 });
            await Dom.ClickWhenReadyAsync(page, settings);
            await VerifyTargetAsync();
            if (await field.InputValueAsync() != instructions) throw new InvalidOperationException("Instructions were not saved");
        }
        await page.Keyboard.PressAsync("Escape");
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 5_000 });
        await page.Locator(ChatGptProvider.ComposerSelector).First.WaitForAsync(new() { Timeout = 10_000 });
        return project;
    }

    private static bool SameProject(string url, string expected) =>
        ChatProviders.IsProjectUrl(url) && new Uri(url).GetLeftPart(UriPartial.Path).TrimEnd('/') == expected;

    private async Task<ChatProject> FindOrCreateProjectAsync(IPage page)
    {
        const string home = "https://chatgpt.com/";
        if (new Uri(page.Url).GetLeftPart(UriPartial.Path) != home) throw new InvalidOperationException("Expected ChatGPT home");
        var create = page.Locator("[data-app-action-sidebar-project-create]:visible").First;
        if (!await create.IsVisibleAsync())
            await Dom.ClickIfReadyAsync(page.Locator("button[data-testid=open-sidebar-button]:visible, " +
                "button[aria-label='Show sidebar']:visible, button[aria-label='显示侧边栏']:visible"));
        var projectRows = page.Locator("[data-app-action-sidebar-project-id], nav a[href*='/project']");
        await create.Or(projectRows).First.WaitForAsync(new() { State = WaitForSelectorState.Attached, Timeout = 15_000 });

        // The create button can appear before the signed-in account's project rows.
        var script = PageScripts.Get("chat.recent_script");
        for (var i = 0; i <= 10; i++)
        {
            var links = await page.EvaluateAsync<JsonElement>(script, ChatProviders.DefaultId);
            var match = Projects(links).SingleOrDefault(p => p.Name == ChatProject.ManagedName);
            if (match != null)
            {
                await NavigateProjectAsync(page, match.Id);
                return match;
            }
            if (i < 10) await Task.Delay(250, _stop.Token);
        }

        if (new Uri(page.Url).GetLeftPart(UriPartial.Path) != home) throw new InvalidOperationException("ChatGPT page changed");
        _stop.Token.ThrowIfCancellationRequested();
        await Dom.ClickWhenReadyAsync(page, create);
        var dialog = page.Locator("[role=dialog]:visible:has(input[name=project-name]):not(:has(textarea[name=project-instructions]))");
        await dialog.Locator("input[name=project-name]").FillAsync(ChatProject.ManagedName, new() { Timeout = 10_000 });
        _stop.Token.ThrowIfCancellationRequested();
        await Dom.ClickWhenReadyAsync(page, dialog.Locator("button[type=submit]"));
        await page.WaitForURLAsync(ChatProviders.IsProjectUrl, new() { Timeout = 15_000 });
        return new ChatProject(new Uri(page.Url).GetLeftPart(UriPartial.Path).TrimEnd('/'), ChatProject.ManagedName, "ChatGPT");
    }
}
