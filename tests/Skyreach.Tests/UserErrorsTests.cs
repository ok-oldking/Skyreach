using Skyreach.Core.Localization;

namespace Skyreach.Tests;

[Collection("Language")]
public sealed class UserErrorsTests
{
    [Theory]
    [InlineData("Invalid prompt: your prompt was flagged as potentially violating our usage policy", "usage policy. Say it differently")]
    [InlineData("You've hit your usage limit. Upgrade to Pro", "usage limit is reached")]
    [InlineData("unexpected status 401 Unauthorized", "not signed in")]
    [InlineData("stream disconnected before completion: error sending request", "Check your network")]
    [InlineData("Your input exceeds the context window of this model", "Start a new chat")]
    [InlineData("The model `x` does not exist or you do not have access to it.", "Choose another one")]
    [InlineData("Could not start the microphone: BadDeviceId calling waveInOpen", "Check that it is connected")]
    [InlineData("The message was not delivered. unexpected status 503 Service Unavailable", "The message was not delivered. The provider is busy")]
    [InlineData("The folder has no space left", "The folder has no space left")]
    [InlineData("", "")]
    public void AnErrorSaysWhatToDoNext(string error, string expected) => Assert.Contains(expected, UserErrors.Explain(error));

    [Fact]
    public void EveryExplanationIsTranslated() =>
        Assert.All(UserErrors.Known, known => Assert.True(ChineseCatalog.Strings.ContainsKey(known.Text), known.Text));
}
