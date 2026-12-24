using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>What the setup wizard finds out about the agents and the microphone.</summary>
public class AgentSetupTests
{
    [Theory]
    [InlineData(0, AgentReadiness.Ready)]
    [InlineData(1, AgentReadiness.SignedOut)]
    [InlineData(2, AgentReadiness.Unknown)]
    public void CodexAndAntigravityAnswerWithTheirExitCode(int code, AgentReadiness expected) => Assert.Equal(expected, AgentSetup.ByExitCode((code, "")));

    [Theory]
    [InlineData(0, """{"loggedIn": true, "authMethod": "claude.ai"}""", AgentReadiness.Ready)]
    [InlineData(1, """{"loggedIn": false}""", AgentReadiness.SignedOut)]
    [InlineData(1, "error: unknown command", AgentReadiness.Unknown)]
    [InlineData(0, "[]", AgentReadiness.Unknown)]
    [InlineData(0, "", AgentReadiness.Unknown)]
    public void OnlyClaudeCodesOwnAnswerCounts(int code, string output, AgentReadiness expected) => Assert.Equal(expected, AgentSetup.ByLoggedIn((code, output)));

    [Fact]
    public void AProgramThatDoesNotAnswerIsNotCalledSignedOut()
    {
        Assert.Equal(AgentReadiness.Unknown, AgentSetup.ByExitCode(null));
        Assert.Equal(AgentReadiness.Unknown, AgentSetup.ByLoggedIn(null));
    }

    [Fact]
    public void EveryAgentTellsHowToInstallItAndSignIn() => Assert.All(ChatProviders.All, provider =>
    {
        var setup = Assert.IsType<AgentSetup>(provider.Setup);
        Assert.True(setup.Program.Length > 0 && setup.SignIn.Length > 0);
        Assert.Equal("https", new Uri(setup.Guide).Scheme);
    });

    private sealed class Microphone : IMicrophone, IMicrophoneStream
    {
        public Action<float[]> Samples = _ => { };
        public Action<bool> Lost = _ => { };
        public string Error = "";
        public int Open;
        public readonly List<string> Opened = [];
        public IReadOnlyList<string> InputDevices() => ["Desk"];
        public IMicrophoneRecording Start(string deviceName) => throw new NotSupportedException();
        public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost)
        {
            if (Error.Length > 0) throw new IOException(Error);
            (Samples, Lost) = (samples, lost);
            Opened.Add(deviceName);
            Assert.Equal(1, Interlocked.Increment(ref Open));
            return this;
        }
        public MicrophoneDevice Device => new("id", "Desk");
        public bool CancelsEcho => true;
        public void Dispose() => Interlocked.Decrement(ref Open);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task TheMeterShowsTheLevelOfOneDeviceAtATime()
    {
        var microphone = new Microphone();
        using var meter = new MicrophoneMeter(microphone);
        Assert.True(double.IsNaN(meter.Level));
        meter.Start("");
        await Until(() => microphone.Opened.Count == 1);
        // A block need not have the length of a frame.
        for (var i = 0; i < 5; i++) microphone.Samples(Enumerable.Repeat(0.1f, 300).ToArray());
        Assert.Equal(-20, meter.Level, 1);

        var before = microphone.Samples;
        meter.Start("Desk");
        await Until(() => microphone.Opened.Count == 2);
        // Late sound of the device before is not the level of this one.
        before(Enumerable.Repeat(0.1f, 600).ToArray());
        Assert.True(double.IsNaN(meter.Level));

        microphone.Lost(true);
        Assert.Equal("The microphone was disconnected", meter.Error);
        await meter.Stop();
        Assert.Equal((0, "", true), (microphone.Open, meter.Error, double.IsNaN(meter.Level)));

        microphone.Error = "Access denied";
        meter.Start("");
        await Until(() => meter.Error.Length > 0);
        Assert.Contains("Access denied", meter.Error);
    }
}
