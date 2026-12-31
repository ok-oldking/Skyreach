using Skyreach.App.ViewModels;

namespace Skyreach.App.Tests;

internal static class Talking
{
    /// <summary>Start a recording as the talk key does, or end it as a draft, as a phone can.</summary>
    public static void ToggleTalk(this OverlayViewModel vm)
    {
        if (vm.RecordingNow) vm.EndTalk("draft");
        else vm.BeginTalk();
    }
}
