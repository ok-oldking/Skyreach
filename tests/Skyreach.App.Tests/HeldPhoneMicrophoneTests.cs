using System.Collections.Concurrent;
using Skyreach.App.Services;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>An iPhone keeps its microphone open after a press, and sends silence until the next one.</summary>
public partial class CompanionOverlayTests
{
    private static PhoneState Phone(string mic, bool foreground = true, string? reason = null, long? openMs = null) =>
        new(foreground, true, mic, reason, openMs, null);

    private sealed class CountedVoice(Action<float[]> deliver, Action<int> open) : IPhoneVoice
    {
        private bool _started;
        public bool CancelsEcho => true;
        public void Add(DecodedAudio block)
        {
            if (!_started) { _started = true; open(1); }
            deliver(block.Samples);
        }
        public void Finish() { }
        public void Dispose() { if (_started) open(-1); }
    }

    [Fact]
    public async Task AMicrophoneThatThePhoneKeepsOpenIsReadyAtOnceAndHearsNothingBetweenPresses()
    {
        var chat = new SkilledChat();
        var (processing, presses) = (0, 0);
        var lines = new ConcurrentQueue<(LogLevel Level, string Text)>();
        void Record(LogLevel level, string text) => lines.Enqueue((level, text));
        Log.Written += Record;
        try
        {
            await Run(async (host, vm, _) =>
            {
                host.Settings.SttBackend = "codex";
                var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
                using var lifetime = phone;
                void Silence() => peer.Feed(new float[320]);
                void Sound(int samples) => peer.Feed(Enumerable.Repeat(0.4f, samples).ToArray());
                phone.ReportState(Phone("held"));
                for (; presses < 3; presses++)
                {
                    // Between two presses the stream goes on.
                    for (var i = 0; i < 50; i++) Silence();
                    Assert.Equal(0, processing);
                    Assert.Equal("idle", phone.State);
                    Assert.False(vm.RecordingNow || vm.IsTakingSpeech || phone.HasPendingCapture || phone.FreeMicOn);
                    Assert.Equal(presses, chat.Sent.Count);

                    vm.BeginTalk();
                    await Until(() =>
                    {
                        Silence();
                        return !double.IsNaN(phone.RecordingLevel);
                    });
                    await Task.Delay(50);
                    // Silence of the kept microphone is no proof yet.
                    Assert.Equal("starting", phone.State);
                    phone.ReportState(Phone("opening"));
                    Assert.Equal("starting", phone.State);
                    phone.ReportState(Phone("open", openMs: 60));
                    Assert.Equal("starting", phone.State);
                    // A quiet room sounds like silence, but now it comes from the open microphone.
                    Silence();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    // Not only at the next tick or after two seconds.
                    Assert.Equal("listening", phone.State);
                    Assert.NotEqual("Starting…", vm.MicLabel);
                    Sound(16_000);
                    vm.EndTalk("send");
                    phone.ReportState(Phone("held", foreground: false));
                    await Until(() => phone.State == "idle");
                    Assert.Equal("", phone.Voice["error"]?.GetValue<string>() ?? "");
                    await Until(() => chat.Sent.Count == presses + 1);
                    chat.Accept();
                    chat.Answer("Done.");
                    chat.Finish();
                    await Until(() => !vm.IsBusy);
                    phone.ReportState(Phone("held"));
                }
            }, services => services with { PhoneVoice = (_, deliver) => new CountedVoice(deliver, n => Interlocked.Add(ref processing, n)) }, Fake(chat));
        }
        finally { Log.Written -= Record; }
        var text = lines.Where(l => l.Level >= LogLevel.Info && l.Text.StartsWith("Phone press ")).Select(l => l.Text).ToArray();
        string[] expected = ["key down from=pc route=phone-", "open requested after_ms=", "phone confirmed by=state after_ms=", "listening shown after_ms=", "first audio after_ms=",
            "released after_ms=", "recording ended after_ms=", "done result=sent after_ms="];
        Assert.Equal(3 * expected.Length, text.Length);
        for (var i = 0; i < text.Length; i++) Assert.Contains(expected[i % expected.Length], text[i]);
        Assert.Contains("app=foreground power=on mic=held", text[0]);
        Assert.Contains(lines, l => l.Text == "Phone state app=background power=on mic=held hold=unlimited");
    }

    [Fact]
    public Task ThePhoneSaysWhyItCannotOpenItsMicrophone() => Run(async (host, vm, _) =>
    {
        var lines = new ConcurrentQueue<(LogLevel Level, string Text)>();
        void Record(LogLevel level, string text) => lines.Enqueue((level, text));
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        Log.Written += Record;
        try
        {
            phone.ReportState(Phone("closed", foreground: false, reason: "timer"));
            Assert.DoesNotContain(lines, l => l.Level == LogLevel.Warning);
            vm.BeginTalk();
            phone.ReportState(Phone("closed", foreground: false, reason: "background"));
            Assert.Equal("idle", phone.State);
            Assert.Contains(lines, l => l.Level == LogLevel.Warning && l.Text.Contains("phone cannot open its microphone reason=background"));
            vm.EndTalk("cancel");
            Assert.Contains(lines, l => l.Text.Contains("done result=no_audio") && l.Text.EndsWith("first_audio_ms=none"));
            // What the last phone said is not about the next connection.
            phone.Peer = null;
            Assert.Equal(PhoneState.Unreported, phone.StateText);
            phone.Peer = peer;
            Assert.Equal(PhoneState.Unreported, phone.StateText);
        }
        finally { Log.Written -= Record; }
    }, services => services with { PhoneVoice = null }, Fake(new SkilledChat()));
}
