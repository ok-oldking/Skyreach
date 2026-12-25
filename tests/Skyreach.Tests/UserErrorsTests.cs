using Skyreach.Core.Localization;

namespace Skyreach.Tests;

[Collection("Language")]
public sealed class UserErrorsTests
{
    [Theory]
    [InlineData("Invalid prompt: your prompt was flagged as potentially violating our usage policy", "usage policy. Say it differently")]
    [InlineData("You've hit your usage limit. Upgrade to Pro", "Codex has reached its usage limit. Wait")]
    [InlineData("unexpected status 401 Unauthorized", "not signed in")]
    [InlineData("stream disconnected before completion: error sending request", "Check your network")]
    [InlineData("Your input exceeds the context window of this model", "goes on in a new session. Send your message again")]
    [InlineData("The model `x` does not exist or you do not have access to it.", "Choose another one")]
    [InlineData("Could not start the microphone: BadDeviceId calling waveInOpen", "Check that it is connected")]
    [InlineData("The message was not delivered. unexpected status 503 Service Unavailable", "The message was not delivered. The provider is busy")]
    [InlineData("The folder has no space left", "The folder has no space left")]
    [InlineData("", "")]
    public void AnErrorSaysWhatToDoNext(string error, string expected) => Assert.Contains(expected, UserErrors.Explain(error, "Codex"));

    // What the agents really write, and where Skyreach puts something around it.
    [Theory]
    [InlineData("Codex", "You have reached your usage limit.")]
    [InlineData("Codex", "You’ve hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro) or try again at 1:01 AM.")]
    [InlineData("Codex", "The message was not delivered. You've hit your usage limit.")]
    [InlineData("Claude Code", "You've hit your 5-hour limit · resets 12:10am (Asia/Singapore)")]
    [InlineData("Claude Code", "You've hit your session limit · resets 3pm")]
    [InlineData("Claude Code", "You've hit your weekly limit · resets Mon")]
    [InlineData("Claude Code", "You've hit your Opus limit · resets 3pm")]
    [InlineData("Claude Code", "You've hit your limit · resets 3pm")]
    [InlineData("Claude Code", "You're out of extra usage")]
    [InlineData("Antigravity", "RESOURCE_EXHAUSTED (code 429): Your quota resets at 3pm.")]
    [InlineData("Antigravity", "Antigravity refused the message. Individual quota reached.")]
    public void AUsedUpLimitNamesItsAgent(string agent, string error)
    {
        Assert.True(UserErrors.IsLimit(error));
        try
        {
            Assert.Contains($"{agent} has reached its usage limit.", UserErrors.Explain(error, agent));
            Localizer.Instance.SetLanguage("zh");
            Assert.Contains($"{agent} 的用量额度已用完。", UserErrors.Explain(error, agent));
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }

    [Fact]
    public void WithoutANameTheErrorItselfIsAsked()
    {
        Assert.StartsWith("Claude Code has reached", UserErrors.Explain("Claude Code usage limit."));
        Assert.StartsWith("The agent has reached", UserErrors.Explain("too many requests"));
    }

    [Theory]
    [InlineData("Antigravity stopped, because the reply reached a limit.")]
    [InlineData("Your input exceeds the context window of this model")]
    [InlineData("Claude Code could not finish the reply.")]
    public void OtherErrorsAreNoUsedUpLimit(string error) => Assert.False(UserErrors.IsLimit(error));

    [Fact]
    public void EveryExplanationIsTranslated() =>
        Assert.All(UserErrors.Known, known => Assert.True(ChineseCatalog.Strings.ContainsKey(known.Text), known.Text));
}
