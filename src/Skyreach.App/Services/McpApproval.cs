using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Services;

/// <summary>A local, fail-closed decision. Never sent through a chat, an agent approval mode or a transcript.</summary>
internal static class McpApproval
{
    internal static Task<string?> AskAsync(McpPrompt prompt, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(() => ShowAsync(prompt, token));

    private static async Task<string?> ShowAsync(McpPrompt prompt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string Say(string english, string chinese) => Localizer.Instance.Language == "zh" ? chinese : english;
        var heading = prompt.Action switch
        {
            McpAction.Start => Say("Start this local command with your account's permissions?", "以你的普通用户权限启动以下本地命令？"),
            McpAction.Connect => Say("Connect to this address?", "连接此地址？"),
            McpAction.Identity => Say("Trust this self-reported identity for tool discovery?", "信任此服务自报的身份，允许读取工具列表？"),
            McpAction.Discover => Say("Find OK-Script instances in this folder?", "查找此文件夹的 OK-Script 实例？"),
            McpAction.Forget => Say("Disconnect and remove the saved connection, token and grants?", "断开并删除保存的连接、令牌和授权？"),
            _ => Say("Allow this tool and these arguments once?", "允许以下工具使用这些参数执行一次？")
        };
        var warning = prompt.Action switch
        {
            McpAction.Forget => Say("Work already sent may continue.", "已提交的工作可能继续运行。"),
            McpAction.Discover => Say("Read only local connection records.", "仅读取本地连接记录。"),
            McpAction.Call => Say("Check the target, self-reported identity, tool and input. This may run code, control the PC or send data.",
                "核对目标、服务自报身份、工具和参数。此操作可能执行代码、控制电脑或发送数据。"),
            McpAction.Identity => Say("Save for this chat only. Each tool call needs separate approval.",
                "仅为当前会话保存。每次工具调用都需另行确认。"),
            _ => Say("A local program can run arbitrary code. HTTP is unencrypted. Only continue if you trust this destination.",
                "本地程序可执行任意代码。HTTP 明文传输。请仅在信任此目标时继续。")
        };
        var secret = new TextBox
        {
            PasswordChar = '●', MaxLength = 4096, IsVisible = prompt.EnterBearer,
            PlaceholderText = prompt.SavedBearer ? Say("Leave blank to reuse saved bearer", "留空沿用已保存的令牌")
                : Say("Optional bearer token, saved encrypted for this user", "可选 Bearer 令牌，为当前用户加密保存")
        };
        var cancel = new Button { Content = Say("Cancel", "取消"), IsCancel = true };
        var accept = new Button { Content = Say("Approve", "确认") };
        var panel = new StackPanel { Margin = new Thickness(22), Spacing = 14 };
        void Label(string text, int size) => panel.Children.Add(new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap });
        Label(heading, 19);
        if (prompt.Fallback.Length > 0) Label(prompt.Fallback, 14);
        Label(warning, 14);
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = 265, Content = new TextBlock
            {
                Text = prompt.Target + (prompt.Details.Length == 0 ? "" : "\n\n" + prompt.Details),
                TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas")
            }
        });
        panel.Children.Add(secret);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 12,
            Children = { cancel, accept }
        });
        var window = new Window
        {
            Title = $"{Core.Localization.ProductName.Current} · MCP", Width = 600, SizeToContent = SizeToContent.Height, Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = panel
        };
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? decision = null;
        cancel.Click += (_, _) => window.Close();
        accept.Click += (_, _) =>
        {
            if (!token.IsCancellationRequested) decision = secret.Text ?? "";
            window.Close();
        };
        void RefreshTitle() => window.Title = $"{Core.Localization.ProductName.Current} · MCP";
        Core.Localization.Localizer.Instance.LanguageChanged += RefreshTitle;
        window.Closed += (_, _) =>
        {
            Core.Localization.Localizer.Instance.LanguageChanged -= RefreshTitle;
            secret.Text = "";
            completion.TrySetResult(decision);
        };
        using var registration = token.Register(() => Dispatcher.UIThread.Post(window.Close));
        window.Show();
        cancel.Focus();
        return await completion.Task;
    }
}
