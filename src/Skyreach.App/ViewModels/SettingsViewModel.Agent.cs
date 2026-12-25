using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Which agent runs Skyreach's main chat, and what the pages show for it.</summary>
public sealed partial class SettingsViewModel
{
    public IReadOnlyList<Choice> ChatAgents { get; } = ChatProviders.All.Select(p => new Choice(p.Id, p.Name)).ToList();
    [ObservableProperty] private Choice? _chatAgent;
    /// <summary>Why the last choice was not taken.</summary>
    [ObservableProperty] private string _chatAgentStatus = "";

    /// <summary>For the texts that name the agent.</summary>
    public string AgentName => _host.ChatName;
    /// <summary>It can listen to a recording. Otherwise Skyreach turns speech into text first.</summary>
    public bool AgentTakesAudio => _host.Chat is IAudioChat;
    public bool TranscribesHere => !_host.UsesDirectAudio;
    public bool HasCodexVoice => _host.Chat is ICodexVoiceChat;

    public string ConnectionHelp => _host.Provider == ChatProviders.Antigravity
        ? T("Skyreach works through the Antigravity command line program (agy). Install or update it and sign in with “agy login”, then reconnect.")
        : _host.Provider == ChatProviders.ClaudeCode ? T("Skyreach works through the Claude Code command line. Install or update it and sign in with “claude auth login”, then reconnect.")
        : T("Skyreach works through the Codex CLI, your own or the one in Codex Desktop, whichever is newer. Install or update one of them and sign in, then reconnect.");

    public string ChatModelHelp => _host.Provider == ChatProviders.Antigravity
        ? T("This is the Antigravity that answers you in Skyreach. The model menu of the overlay changes the same choice. It applies to your next message, in new and open chats. A reply that is running keeps its model, also for what you add to it. With Default, Antigravity’s own settings decide. Only its Gemini models hear recordings. If Antigravity does not offer your choice, Skyreach sends nothing and tells you.")
        : _host.Provider == ChatProviders.ClaudeCode ? T("This is the Claude Code that answers you in Skyreach. The model menu of the overlay changes the same choice. It applies to your next message, in new and open chats. A reply that is running keeps its model, also for what you add to it. With Default, Claude Code’s own settings decide. If Claude Code does not offer your choice, Skyreach sends nothing and tells you.")
        : T("This is the Codex that answers you in Skyreach. The model menu of the overlay changes the same choice. It applies to your next message, in new and open chats. A reply that is running keeps its model, also for what you add to it. With Default, an open chat stays on its model and Codex’s settings decide for new ones, unless you never chose a model here. Then a new chat goes on with the model of the chat before it. If Codex does not offer your choice, Skyreach sends nothing and tells you.");

    public double LeastCompactAt => ChatLength.Least / 1000d;
    public double MostCompactAt => ChatLength.Most / 1000d;
    public double CompactStep => ChatLength.Step / 1000d;
    /// <summary>In thousands of tokens.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CompactAtText))] private double _compactAt = ChatLength.Default / 1000d;
    public string CompactAtText => T("{0}k tokens", (int)Math.Round(CompactAt));
    partial void OnCompactAtChanged(double value)
    {
        if (_loading) return;
        Save(s => s.CompactChatAt = ChatLength.Fit((int)Math.Round(value) * 1000));
        _host.RefreshChatSettings();
    }

    partial void OnChatAgentChanged(Choice? value)
    {
        if (_loading || value == null || ChatProviders.Find(value.Value) is not { } provider) return;
        ChatAgentStatus = "";
        if (_host.SwitchProvider(provider)) return;
        ChatAgentStatus = T("Wait until the reply and your message are finished, then change the agent.");
        // The box has to take the new choice before it can go back to the old one.
        Dispatcher.UIThread.Post(ShowChatAgent);
    }

    private void ShowChatAgent()
    {
        var loading = _loading;
        _loading = true;
        try { ChatAgent = ChatAgents.FirstOrDefault(a => a.Value == _host.Provider.Id); }
        finally { _loading = loading; }
    }

    private void OnChatChanged()
    {
        ShowChatAgent();
        ChatModel.SetActive(false);
        ChatModel = OwnModel();
        ChatModel.Show();
        ChatModel.SetActive(_chatPageOpen);
        foreach (var name in new[] { nameof(AgentName), nameof(AgentTakesAudio), nameof(TranscribesHere), nameof(HasCodexVoice),
            nameof(ConnectionHelp), nameof(ChatModelHelp) }) OnPropertyChanged(name);
        ShowReader();
    }
}
