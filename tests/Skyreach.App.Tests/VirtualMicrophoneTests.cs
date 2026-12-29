using Skyreach.Platform.Windows;
using Xunit.Abstractions;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.App.Tests;

[Collection("Local audio devices")]
public sealed class VirtualMicrophoneTests(ITestOutputHelper log)
{
    [Fact]
    public void ReblocksPacketsAndDiscardsOldAudioAfterAGap()
    {
        var queue = new MicrophoneFrames();
        var times = new List<long>();
        void Read(long time, ReadOnlySpan<float> block)
        {
            times.Add(time);
            Assert.Equal(Frame, block.Length);
            Assert.False(block.ContainsAnyExcept(times.Count == 1 ? 1f : 2f));
        }

        queue.Add(100_000, Enumerable.Repeat(1f, 240).ToArray(), Read);
        queue.Add(150_000, Enumerable.Repeat(1f, Frame * 3 + 240).ToArray(), Read);
        Assert.Equal([100_000L], times);
        queue.Add(500_000, new float[100], Read);
        queue.Add(900_000, Enumerable.Repeat(2f, Frame * 5).ToArray(), Read);
        Assert.Equal([100_000L, 900_000L, 1_000_000L], times);
    }

    [SkippableFact]
    public async Task RealRazerToCable()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_RAZER") != "1");
        var mic = new VirtualMicrophone();
        try
        {
            Assert.False(mic.Active);
            mic.Start();
            mic.Start();
            Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)), mic.Error);
            var duplicate = new VirtualMicrophone();
            try
            {
                duplicate.Start();
                Assert.False(await duplicate.Started.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains("already", duplicate.Error);
            }
            finally { duplicate.Stop(); }
            mic.Measure();
            await Task.Delay(5500);
            Assert.Null(mic.Error);
            var levels = Assert.IsType<Core.Platform.CableLevels>(mic.Result);
            log.WriteLine($"Razer {levels.InputDb:F1}, loopback {levels.SpeakerDb:F1}, CABLE Output {levels.CableDb:F1} dBFS. Captured {levels.MicFrames} mic samples and {levels.CableFrames} virtual samples.");
            Assert.InRange(levels.MicFrames, Rate * 4.5, Rate * 5.5);
            Assert.InRange(levels.CableFrames, Rate * 4.5, Rate * 5.5);
            mic.Stop();
            Assert.False(mic.Active || mic.Ready);
            mic.Start();
            Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)), mic.Error);
        }
        finally { mic.Stop(); }
    }
}
