using Skyreach.Core.Voice;
using Skyreach.Core.Phone;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public async Task PhonePlaybackFeedsOnlyItsOwnReferenceAndForgetDropsPendingFrames()
    {
        var peer = new AudioPeer();
        using var output = new PhoneAudioOutput { Peer = peer };
        var rendered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.Rendered += (time, _) => rendered.TrySetResult(time);
        var reads = 0;
        var phone = new PhoneMicrophone(deliver => new PhoneVoice(output, deliver, _ => { reads++; return true; }));
        var heard = new List<float>();
        using var listener = phone.Listen("", heard.AddRange, _ => { });
        long start = System.Diagnostics.Stopwatch.GetElapsedTime(0).Ticks;
        phone.Feed(new(3, 0, start, new float[320]));
        using var stream = output.Open(48000);
        stream.Write(Enumerable.Repeat(0.2f, 4800).ToArray());
        var time = await rendered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        // Feed past the scheduled phone playout, including any encoder startup delay.
        for (int i = 1; start + i * 200000L < time + 900000; i++)
            phone.Feed(new(3, (uint)i * 960, start + i * 200000L, new float[320]));
        Assert.True(listener.CancelsEcho);
        Assert.True(peer.Packets > 0);
        Assert.Equal(0, reads);
        Assert.All(heard, sample => Assert.Equal(0, sample));
        phone.Forget();
        output.Peer = null;
        using var next = phone.Listen("", heard.AddRange, _ => { });
        var count = heard.Count;
        phone.Feed(new(4, 0, time + 1000000, new float[320]));
        Assert.False(next.CancelsEcho);
        Assert.Equal(count, heard.Count);
        phone.Forget();
    }

    private sealed class CaptureDetector : ISpeechDetector
    {
        public readonly List<float> Heard = [];
        public int Count;
        public bool IsSpeech(float[] frame)
        {
            Heard.AddRange(frame);
            Volatile.Write(ref Count, Heard.Count);
            return frame.Max() > 0.1f;
        }
        public void Reset() { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 15)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task ProcessingPrecedesFreeMicAndOnlyNearSpeechPausesAndSends(bool hybrid, bool native, int dropMs)
    {
        var chat = new SkilledChat();
        var speakers = new Speakers();
        var detector = new CaptureDetector();
        int played = 0, n = 0;
        const long start = 10_000_000;
        static float[] Far(int frame) => frame >= 50 && (frame - 50) % 120 < 85
            ? LocalVoiceProcessorTests.Speech(frame, 197) : new float[480];
        bool Reference(SpeakerTimeline timeline)
        {
            while (played < n + (hybrid ? 8 : 2))
            {
                timeline.Add(start + played * 100000L, Far(played));
                played++;
            }
            return true;
        }
        try
        {
            await Run(async (host, vm, _) =>
            {
                host.Settings.SttBackend = "codex";
                host.Settings.PlayingBackend = "windows";
                host.ApplyVoiceSettings();
                var (phone, peer) = hybrid ? ConnectIPhone(vm, "a", "iPhone") : (null, null);
                using var lifetime = phone;
                if (phone != null)
                {
                    Assert.Null(phone.SelectReader("windows:0"));
                    Assert.Null(phone.SceneAction(new() { ["target"] = "hybrid" }));
                    Assert.Null(phone.SceneAction(new() { ["read"] = true }));
                    Assert.Null(phone.SetFreeMic(true));
                    phone.ReportProcessing(native);
                }
                var mic = hybrid ? null : await StartFreeMicAsync(host, vm);
                using var desktop = mic == null ? null : new DirectVoice(16000, native, native, mic.Samples!, Reference);
                var raw = new List<float>();
                void Feed(int until, bool speech = false, bool silent = false)
                {
                    for (; n < until; n += 2)
                    {
                        var block = new float[320];
                        for (int i = 0; i < 2; i++)
                        {
                            var far = Far(n + i - 4);
                            var near = LocalVoiceProcessorTests.Speech(n + i, 123);
                            for (int j = 0; j < 160; j++)
                                block[i * 160 + j] = silent ? 0 : far[j * 3] * 0.5f + (speech ? near[j * 3] : 0);
                        }
                        raw.AddRange(block);
                        var end = start + (n + 2) * 100000L;
                        if (peer != null)
                        {
                            int transport = 60 + n % 7 - (n >= 310 ? dropMs : 0);
                            peer.Feed(block, end + transport * TimeSpan.TicksPerMillisecond);
                        }
                        else desktop!.Add(block, end);
                    }
                }
                Feed(20);
                await Until(() => Volatile.Read(ref detector.Count) > 0 && (phone == null || phone.State == "listening"));
                if (phone != null)
                {
                    Assert.Null(vm.CreateDesk().Send(new("a", "m1", "typed"), "Question"));
                    chat.Accept();
                    chat.Answer("Synthetic reply.");
                    chat.ReadText("Synthetic reply.");
                }
                else host.Voice.Update("Synthetic reply.", final: true);
                await Until(() => speakers.Heard.Length > 0);
                int pauses = speakers.Pauses, resumes = speakers.Resumes;
                Feed(540);
                await Until(() => Volatile.Read(ref detector.Count) >= 538 * 160 / 512 * 512);
                await Drawn();
                Assert.Equal(pauses, speakers.Pauses);
                Assert.Equal(hybrid ? 1 : 0, chat.Sent.Count);
                Assert.Empty(chat.Steered);
                Assert.True(detector.Heard.Sum(x => x * x) < raw.Sum(x => x * x) * 0.1);
                Feed(640, speech: true);
                await Until(() => speakers.Paused && (phone?.State == "hearing" || vm.FreeMicHearing));
                await HearsNothing(speakers);
                Feed(900, silent: true);
                await Until(() => !speakers.Paused && chat.Sent.Count + chat.Steered.Count > (hybrid ? 1 : 0));
                Assert.Equal(pauses + 1, speakers.Pauses);
                Assert.Equal(resumes + 1, speakers.Resumes);
                Assert.Single(chat.Sent.Concat(chat.Steered), request => request.OggOpus != null);
                var heard = speakers.Heard.Length;
                await Until(() => speakers.Heard.Length > heard);
                Assert.Equal(0, peer?.Packets ?? 0);
            }, services => services with
            {
                Audio = speakers, SystemVoices = [new MixedVoice()], SpeechDetector = () => detector,
                PhoneVoice = (output, deliver) => new PhoneVoice(output, deliver, Reference)
            }, Fake(chat));
        }
        finally { speakers.TurnOff(); }
    }
}
