using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.App.Tests;

[Collection("Local audio devices")]
public sealed class VirtualMicrophoneTests(ITestOutputHelper log)
{
    [SkippableFact]
    public async Task PhonePacketsDriveOnlyOneCableWriter()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE") != "1");
        var mic = new VirtualMicrophone();
        var packet = PhoneMicBufferTests.Packet();
        PhoneMicPacket push = null!;
        async Task Feed(int count)
        {
            push = mic.StartPhone();
            for (uint i = 0; i < count; i++)
            {
                push(1, i * 960, packet, PhoneMicBuffer.Now);
                await Task.Delay(20);
                if (!mic.Active) break;
            }
        }
        try
        {
            Assert.False(mic.Active);
            await Feed(140);
            Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)), mic.Error);
            var duplicate = new VirtualMicrophone();
            try
            {
                duplicate.StartPhone();
                Assert.False(await duplicate.Started.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains("already", duplicate.Error);
            }
            finally { duplicate.Stop(); }
            mic.Measure();
            // The grant remains live for the duration of a comparison.
            for (uint i = 140; i < 430 && mic.Measuring; i++)
            {
                push(1, i * 960, packet, PhoneMicBuffer.Now);
                await Task.Delay(20);
            }
            Assert.Null(mic.Error);
            var levels = Assert.IsType<Core.Platform.CableLevels>(mic.Result);
            log.WriteLine($"Phone {levels.InputDb:F1}, loopback {levels.SpeakerDb:F1}, CABLE Output {levels.CableDb:F1} dBFS. Captured {levels.MicFrames} mic samples and {levels.CableFrames} virtual samples.");
            Assert.InRange(levels.MicFrames, Rate * 4.5, Rate * 5.5);
            Assert.InRange(levels.CableFrames, Rate * 4.5, Rate * 5.5);
            mic.Stop();
            Assert.False(mic.Active || mic.Ready);
            await Feed(140);
            Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)), mic.Error);
        }
        finally { mic.Stop(); }
    }
}
