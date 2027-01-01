using CommunityToolkit.Mvvm.ComponentModel;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One agent on the first page of the setup wizard.</summary>
public sealed partial class SetupAgent(ChatProvider provider) : ObservableObject
{
    public ChatProvider Provider { get; } = provider;
    public string Name => Provider.Name;
    [ObservableProperty] private bool _isSelected;

    /// <summary>Null while Skyreach is still checking.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(Help), nameof(IsChecking), nameof(IsReady), nameof(NeedsWork), nameof(IsUnknown), nameof(HasGuide))]
    private AgentReadiness? _readiness;

    public bool IsChecking => Readiness == null;
    public bool IsReady => Readiness == AgentReadiness.Ready;
    public bool IsUnknown => Readiness == AgentReadiness.Unknown;
    public bool NeedsWork => !IsChecking && !IsReady && !IsUnknown;
    public bool HasGuide => NeedsWork && Provider.Setup != null;

    public string Status => Readiness switch
    {
        null => T("Checking…"),
        AgentReadiness.Ready => T("Ready to use"),
        AgentReadiness.SignedOut => T("Not signed in"),
        AgentReadiness.Missing => T("Not installed"),
        AgentReadiness.TooOld => T("Needs an update"),
        AgentReadiness.Unusable => T("Does not start"),
        _ => T("Could not be checked")
    };

    /// <summary>What the user has to do, or "".</summary>
    public string Help => Provider.Setup is not { } setup ? "" : Readiness switch
    {
        AgentReadiness.SignedOut => T("Run “{0}” in a terminal to sign in, then check again.", setup.SignIn),
        AgentReadiness.Missing when Provider == ChatProviders.DeepSeekHarness => T("Install DeepSeek Harness with the dsh command line program, then reconnect."),
        AgentReadiness.Missing => T("Install {0} and sign in with “{1}”, then check again.", setup.Program, setup.SignIn),
        AgentReadiness.TooOld => T("Update {0}, then check again.", setup.Program),
        AgentReadiness.Unusable => T("Reinstall {0}, then check again.", setup.Program),
        AgentReadiness.Unknown => T("Skyreach could not find out whether it is signed in. You can still choose it and try."),
        _ => ""
    };

    /// <summary>How it takes the user's voice, which is what the choice changes most.</summary>
    public string Voice => Provider.StorageId switch
    {
        CodexAppServerBackend.Id => T("Hears your voice directly and can read its replies aloud with your ChatGPT voice."),
        AntigravityBackend.Id => T("Hears your voice directly with its Gemini models."),
        _ => T("Skyreach first turns your speech into text on this PC. This needs a speech model, which you can download in step 4.")
    };

    public async Task CheckAsync(CancellationToken token)
    {
        Readiness = null;
        var found = Provider.Setup is { } setup ? await setup.CheckAsync(token) : AgentReadiness.Ready;
        if (!token.IsCancellationRequested) Readiness = found;
    }

    public void Translate()
    {
        foreach (var name in new[] { nameof(Status), nameof(Help), nameof(Voice) }) OnPropertyChanged(name);
    }
}
