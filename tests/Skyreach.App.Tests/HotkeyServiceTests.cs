using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>The default shortcuts against a made-up keyboard. No real key is read or pressed.</summary>
public class HotkeyServiceTests
{
    private const int LeftShift = 0xA0, RightShift = 0xA1, LeftCtrl = 0xA2, RightCtrl = 0xA3, LeftAlt = 0xA4, RightAlt = 0xA5, MouseLeft = 0x01;
    private readonly WindowsHotkeyService _service = new();
    private readonly HashSet<int> _keys = [];
    private readonly List<string> _events = [];
    private long _now = 1_000;

    public HotkeyServiceTests()
    {
        _service.Pressed += action => _events.Add("+" + action);
        _service.Released += action => _events.Add("-" + action);
        Bind("Right Alt", "Right Ctrl");
    }

    private void Bind(string talk, string freeMic) =>
        _service.SetBindings(new Dictionary<HotkeyAction, string> { [HotkeyAction.HoldToTalk] = talk, [HotkeyAction.ToggleFreeMic] = freeMic });

    // Windows also reports the general code of each sided key.
    private bool IsDown(int key) => key switch
    {
        0x10 => _keys.Contains(LeftShift) || _keys.Contains(RightShift),
        0x11 => _keys.Contains(LeftCtrl) || _keys.Contains(RightCtrl),
        0x12 => _keys.Contains(LeftAlt) || _keys.Contains(RightAlt),
        _ => _keys.Contains(key)
    };

    private void Down(params int[] keys) { _keys.UnionWith(keys); Wait(50); }
    private void Up(params int[] keys) { _keys.ExceptWith(keys); Wait(50); }
    private void Wait(int ms)
    {
        for (var end = _now + ms; _now < end;) _service.Poll(IsDown, _now += 25);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // AltGr also presses Left Ctrl.
    public void HoldingRightAltTalksUntilItsRelease(bool altGr)
    {
        int[] keys = altGr ? [LeftCtrl, RightAlt] : [RightAlt];
        Down(keys);
        Wait(100);
        Up(keys);
        Assert.Empty(_events); // Too short, such as a typed character.
        Down(keys);
        Wait(400);
        Assert.Equal(["+HoldToTalk"], _events);
        Up(keys);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk"], _events);
    }

    [Fact]
    public void HoldingShiftBeforeRightAltStillTalksUntilAltIsReleased()
    {
        Down(LeftShift);
        Down(RightAlt);
        Wait(100);
        Assert.Empty(_events);
        Wait(300);
        Assert.Equal(["+HoldToTalk"], _events);
        Up(RightAlt);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk"], _events);
        Up(LeftShift);
    }

    [Theory]
    [InlineData("Right Alt", RightAlt)]
    [InlineData("Right Ctrl", RightCtrl)]
    public void PressingAndReleasingShiftWhileTalkingKeepsOneUtterance(string talk, int key)
    {
        Bind(talk, "ScrollLock");
        Down(key);
        Wait(400);
        Assert.Equal(["+HoldToTalk"], _events);
        Down(RightShift);
        Up(RightShift);
        Wait(400);
        Assert.Equal(["+HoldToTalk"], _events);
        Up(key);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk"], _events);
    }

    [Theory]
    [InlineData("Ctrl+Right Alt")]
    [InlineData("Left Ctrl+Right Alt")]
    public void ExtraShiftStillBlocksModifierCombinations(string talk)
    {
        Bind(talk, "ScrollLock");
        Down(LeftCtrl, RightAlt, RightShift);
        Wait(400);
        Assert.Empty(_events);
        Up(RightShift);
        Wait(400);
        Up(RightAlt, LeftCtrl);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk"], _events);
    }

    [Fact]
    public void FreeMicBlocksEvenAKeyStillInTheHoldDelay()
    {
        _service.SetTalkBlocked(true);
        Down(RightAlt);
        _service.SetTalkBlocked(false);
        Wait(500);
        Up(RightAlt);
        Assert.Empty(_events);
        Down(RightAlt);
        Wait(500);
        _service.SetTalkBlocked(true);
        Wait(50);
        _service.SetTalkBlocked(false);
        Wait(500);
        Up(RightAlt);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk"], _events);
    }

    [Fact]
    public void OnlyTheRightKeysCount()
    {
        foreach (var key in new[] { LeftCtrl, LeftAlt })
        {
            Down(key);
            Wait(500);
            Up(key);
        }
        Assert.Empty(_events);
    }

    [Fact]
    public void TappingRightCtrlTogglesOnce()
    {
        Down(RightCtrl);
        Wait(200);
        Assert.Empty(_events);
        Up(RightCtrl);
        Wait(200);
        Assert.Equal(["+ToggleFreeMic"], _events);
        // Movement, crouching and fire in a game do not get in the way.
        Down('W', LeftCtrl, MouseLeft);
        Down(RightCtrl);
        Up(RightCtrl);
        Assert.Equal(2, _events.Count);
    }

    [Theory]
    [InlineData('C')]
    [InlineData(MouseLeft)]
    [InlineData(RightShift)]
    [InlineData(LeftCtrl)]
    [InlineData(LeftAlt)]
    public void RightCtrlInAnotherShortcutDoesNotToggle(int other)
    {
        // Whichever key goes up first.
        Down(RightCtrl); Down(other); Up(other); Up(RightCtrl);
        Down(RightCtrl); Down(other); Up(RightCtrl); Up(other);
        // Shift or Alt may come first.
        if (other is RightShift or LeftAlt) { Down(other); Down(RightCtrl); Up(other); Up(RightCtrl); }
        Assert.Empty(_events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RightCtrlDuringTalkingNeitherTogglesNorStopsIt(bool talkEndsFirst)
    {
        Down(RightAlt);
        Wait(400);
        Down(RightCtrl);
        Assert.Equal(["+HoldToTalk"], _events);
        Up(talkEndsFirst ? RightAlt : RightCtrl);
        Up(talkEndsFirst ? RightCtrl : RightAlt);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk"], _events);
        Down(RightCtrl);
        Up(RightCtrl);
        Assert.Equal("+ToggleFreeMic", _events[^1]);
    }

    [Fact]
    public void TheEarlierKeysStillWork()
    {
        Bind("Right Ctrl", "ScrollLock");
        Down(RightCtrl);
        Wait(400);
        Up(RightCtrl);
        Down('W');
        Down(0x91);
        Assert.Equal(["+HoldToTalk", "-HoldToTalk", "+ToggleFreeMic"], _events);
    }
}
