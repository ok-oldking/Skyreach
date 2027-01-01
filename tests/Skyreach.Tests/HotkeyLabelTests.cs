using Skyreach.Core.Localization;

namespace Skyreach.Tests;

public class HotkeyLabelTests
{
    [Theory]
    [InlineData("Right Alt", "右 Alt")]
    [InlineData("Right Ctrl", "右 Ctrl")]
    [InlineData("Right Shift", "右 Shift")]
    [InlineData("Left Alt", "左 Alt")]
    [InlineData("Left Ctrl", "左 Ctrl")]
    [InlineData("Left Shift", "左 Shift")]
    [InlineData("right alt", "右 Alt")]
    [InlineData("Right Ctrl+F8", "右 Ctrl+F8")]
    [InlineData("Ctrl+Shift+Space", "Ctrl+Shift+Space")]
    // The arrow key is not a side.
    [InlineData("Right", "Right")]
    [InlineData("Ctrl+Left", "Ctrl+Left")]
    [InlineData("F8", "F8")]
    [InlineData("+", "+")]
    [InlineData("", "")]
    public void OnlyTheSideOfAModifierIsTranslated(string key, string chinese)
    {
        try
        {
            Localizer.Instance.SetLanguage("zh");
            Assert.Equal(chinese, HotkeyLabel.Of(key));
            Localizer.Instance.SetLanguage("en");
            Assert.Equal(key, HotkeyLabel.Of(key));
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }
}
