using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Phone;

namespace Skyreach.Tests;

public class PhoneLogTests
{
    private sealed class Clock : TimeProvider
    {
        private long _now = 5_000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Wait(int ms) => _now += ms;
    }

    /// <summary>The lines of one press. Other tests write to the same log.</summary>
    private static (LogLevel Level, string Text)[] Record(Action<Clock> press)
    {
        var lines = new ConcurrentQueue<(LogLevel, string)>();
        var thread = Environment.CurrentManagedThreadId;
        void Add(LogLevel level, string text) { if (Environment.CurrentManagedThreadId == thread) lines.Enqueue((level, text)); }
        Log.Written += Add;
        try { press(new Clock()); }
        finally { Log.Written -= Add; }
        return lines.Select(l => (l.Item1, System.Text.RegularExpressions.Regex.Replace(l.Item2, @"^Phone press \d+ ", ""))).ToArray();
    }

    [Fact]
    public void APressIsOneShortLinePerEventWithTheTimeSinceTheKey()
    {
        var lines = Record(clock =>
        {
            var down = clock.GetTimestamp();
            clock.Wait(5);
            var press = new PhonePressLog("pc", "route=phone-pc app=background power=on mic=held", down, clock);
            press.Requested();
            // Silence from the microphone that the phone kept open, a packet each 20 ms.
            for (var i = 0; i < 4; i++) { clock.Wait(20); press.Packet(sound: false); }
            press.Confirmed("state", 62);
            press.Confirmed("processing");
            clock.Wait(15);
            Assert.True(press.Waiting);
            for (var i = 0; i < 50; i++) press.Packet(sound: true);
            Assert.False(press.Waiting);
            clock.Wait(1900);
            press.Released("send");
            clock.Wait(250);
            press.Recorded(32_000, true);
            press.Ended("sent");
            press.Packet(sound: true);
            press.Ended("again");
        });
        Assert.Equal([
            "key down from=pc route=phone-pc app=background power=on mic=held",
            "open requested after_ms=5",
            "phone confirmed by=state after_ms=85 phone_open_ms=62",
            "first audio after_ms=100",
            "released after_ms=2000 action=send",
            "recording ended after_ms=2250 recorded_ms=2000 silent=False",
            "done result=sent after_ms=2250 first_audio_ms=100",
        ], lines.Where(l => l.Level >= LogLevel.Info).Select(l => l.Text));
#if DEBUG
        Assert.Contains((LogLevel.Debug, "first packet after_ms=25 silent=True"), lines);
        Assert.Contains((LogLevel.Debug, "details packets=54 first_packet_ms=25 confirmed_ms=85 released_ms=2000"), lines);
        Assert.Equal(LogLevel.Debug, Log.MinimumLevel);
#else
        Assert.DoesNotContain(lines, l => l.Level == LogLevel.Debug);
        Assert.Equal(LogLevel.Info, Log.MinimumLevel);
#endif
    }

    [Fact]
    public void APressWithoutSoundSaysSo()
    {
        var lines = Record(clock =>
        {
            var press = new PhonePressLog("phone", PhoneState.Unreported, time: clock);
            clock.Wait(5000);
            press.Problem("timeout, no audio from the phone");
            press.Ended("no_audio");
        });
        Assert.Contains((LogLevel.Warning, "timeout, no audio from the phone after_ms=5000"), lines);
        Assert.Contains((LogLevel.Info, "done result=no_audio after_ms=5000 first_audio_ms=none"), lines);
    }

    [Theory]
    // The examples in docs/protocol.md of the client.
    [InlineData("""{"foreground":true,"power":false,"mic":"open","openMs":62}""", "app=foreground power=off mic=open open_ms=62", false)]
    [InlineData("""{"foreground":true,"power":false,"mic":"held","holdMs":60000}""", "app=foreground power=off mic=held hold_ms=60000", false)]
    [InlineData("""{"foreground":true,"power":true,"mic":"held"}""", "app=foreground power=on mic=held hold=unlimited", false)]
    [InlineData("""{"foreground":false,"power":false,"mic":"closed","reason":"timer"}""", "app=background power=off mic=closed reason=timer", false)]
    [InlineData("""{"foreground":false,"mic":"closed","reason":"background"}""", "app=background power=unknown mic=closed reason=background", true)]
    // Why it was closed before the app came to the front.
    [InlineData("""{"foreground":true,"mic":"closed","reason":"background"}""", "app=foreground power=unknown mic=closed reason=background", false)]
    [InlineData("""{"foreground":true,"mic":"closed","reason":"local.activation"}""", "app=foreground power=unknown mic=closed reason=local.activation", true)]
    // Nothing that the phone writes gets into the log as it is.
    [InlineData("""{"foreground":"yes","power":1,"mic":"Private words","reason":"Private words","openMs":-4,"holdMs":"x"}""", "app=unknown power=unknown mic=unknown reason=other", false)]
    [InlineData("{}", "app=unknown power=unknown mic=unknown", false)]
    public void ThePhoneStateKeepsOnlyKnownWords(string json, string expected, bool cannotOpen)
    {
        var state = PhoneState.Read((JsonObject)JsonNode.Parse(json)!);
        Assert.Equal(expected, state.Full);
        Assert.Equal(cannotOpen, state.CannotOpen);
    }
}
