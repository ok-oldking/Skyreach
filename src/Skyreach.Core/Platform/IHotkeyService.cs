namespace Skyreach.Core.Platform;

public enum HotkeyAction
{
    /// <summary>Hold to dictate; release sends.</summary>
    HoldToTalk,
    /// <summary>Press to turn free mic on or off.</summary>
    ToggleFreeMic,
}

/// <summary>System-wide keys that work while a game or another app has focus.</summary>
public interface IHotkeyService : IDisposable
{
    /// <summary>Raised on a background thread when a bound key goes down.</summary>
    event Action<HotkeyAction>? Pressed;
    /// <summary>Raised on a background thread when a bound key is released.</summary>
    event Action<HotkeyAction>? Released;

    /// <summary>Key names such as "Right Alt", "F8" or "Ctrl+Shift+Space"; empty disables an action.</summary>
    void SetBindings(IReadOnlyDictionary<HotkeyAction, string> bindings);
    bool IsValidKey(string keyName);
    /// <summary>Whether pressing one of these shortcuts also triggers the other one.</summary>
    bool Conflict(string first, string second);
    /// <summary>Ignore talk until unblocked and any held shortcut has been released.</summary>
    void SetTalkBlocked(bool blocked);
    void Start();
    void Stop();
}
