using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>
/// Starts a small stand-in for audiocpp_server. Run these as administrator too: only then does the launcher have rights to take away.
/// </summary>
public sealed class AudioCppServerTests : IDisposable
{
    private const string Compiler = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";
    private readonly DirectoryInfo _folder = Directory.CreateDirectory(Path.Combine(AudioCppCatalog.ProgramsDirectory, $"test {Guid.NewGuid():N}"));
    private DirectoryInfo? _model;

    public void Dispose()
    {
        // Windows lets go of an ended program a moment later.
        for (var i = 0; ; i++)
            try
            {
                _folder.Delete(recursive: true);
                _model?.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (i < 20 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private const string Server = """
        using System; using System.IO; using System.Net; using System.Net.Sockets; using System.Text; using System.Text.RegularExpressions;
        class Program
        {
            static int Main(string[] args)
            {
                if (args[0] == "--list-devices")
                {
                    Console.WriteLine("{\"devices\":[{\"backend\":\"cpu\",\"index\":0,\"description\":\"CPU\"},{\"backend\":\"vulkan\",\"index\":0,\"type\":\"igpu\",\"description\":\"Shared\",\"memory\":{\"total_bytes\":99000000000}},"
                        + "{\"backend\":\"vulkan\",\"index\":1,\"type\":\"gpu\",\"description\":\"Real\",\"memory\":{\"total_bytes\":8000000000}}]}");
                    return 0;
                }
                string config = File.ReadAllText(args[1]);
                File.WriteAllText("config.txt", config);
                if (args[0] != "--config" || args[2] != "--no-ui") return 2;
                for (int i = 0; i < 3000; i++) Console.WriteLine("loading " + new string('x', 100)); // More than a pipe holds.
                short channels = (short)(config.Contains("stereo") ? 2 : 1);
                if (config.Contains("broken")) { Console.Error.WriteLine("error: the model is broken"); return 3; }
                var listener = new TcpListener(IPAddress.Loopback, int.Parse(Regex.Match(config, "\"port\": (\\d+)").Groups[1].Value));
                listener.Start();
                while (true)
                    using (var client = listener.AcceptTcpClient())
                    using (var stream = client.GetStream())
                    {
                        var reader = new StreamReader(stream);
                        string first = reader.ReadLine(), line; int length = 0;
                        if (first == null) continue;
                        while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15));
                        string asked = ""; for (int i = 0; i < length; i++) asked += (char)reader.Read();
                        if (length > 0) File.AppendAllText("requests.txt", asked + "\n");
                        byte[] body = first.Contains("/health") ? Encoding.UTF8.GetBytes("{\"status\":\"ok\"}") : Sound(channels, !asked.Contains("pcm"));
                        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
                        try
                        {
                            stream.Write(head, 0, head.Length);
                            stream.Write(body, 0, body.Length);
                        }
                        catch (IOException) { } // A busy computer: the health check has given up, and asks again.
                    }
            }
            // The left side is loud and the right side is silent.
            static byte[] Sound(short channels, bool wav)
            {
                var data = new MemoryStream(); var w = new BinaryWriter(data); int size = 480 * channels;
                if (wav)
                {
                    w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + size); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16);
                    w.Write((short)1); w.Write(channels); w.Write(24000); w.Write(48000 * channels); w.Write((short)(2 * channels)); w.Write((short)16);
                    w.Write(Encoding.ASCII.GetBytes("data")); w.Write(size);
                }
                for (int i = 0; i < 240; i++) { w.Write((short)8192); if (channels == 2) w.Write((short)0); }
                return data.ToArray();
            }
        }
        """;

    private AudioCppSettings Install(string file, string backend = "cpu", params AudioCppSpeaker[] speakers)
    {
        Skip.IfNot(OperatingSystem.IsWindows() && File.Exists(Compiler), "Needs the C# compiler of Windows");
        if (OperatingSystem.IsWindows())
        {
            // The server has normal rights, and an administrator's temp folder may belong to administrators only.
            var security = _folder.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            _folder.SetAccessControl(security);
        }
        var source = Path.Combine(_folder.FullName, "server.cs");
        File.WriteAllText(source, Server);
        using var compile = Process.Start(new ProcessStartInfo(Compiler, ["/nologo", $"/out:{Path.Combine(_folder.FullName, "audiocpp_server.exe")}", source])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        })!;
        var output = compile.StandardOutput.ReadToEnd();
        compile.WaitForExit();
        Assert.True(compile.ExitCode == 0, output);

        File.WriteAllText(Path.Combine(_folder.FullName, SpeechModelInstaller.Manifest), "{}");
        var program = new SpeechModel(_folder.Name, "audio.cpp", "", SpeechModelKind.AudioCppProgram, "", null, []);
        var model = new SpeechModel(_folder.Name, "Test", "", SpeechModelKind.AudioCppVoice, "", null, [new(file, 4, "")]);
        _model = Directory.CreateDirectory(SpeechModels.Directory(model));
        File.WriteAllText(Path.Combine(_model.FullName, file), "GGUF");
        return new(new("Test", backend, program), new(model, "test_tts", "", speakers), "", "", "", "", -1);
    }

    [SkippableFact]
    public async Task TheServerSpeaksWithoutAdministratorRightsAndEndsWithSkyreach()
    {
        var settings = Install("voice.gguf");
        Process? started = null;
        var normal = false;
        using var speech = new AudioCppSpeechServer
        {
            ServerStarted = process =>
            {
                started = Process.GetProcessById(process.Id);
                normal = CliProcess.HasNormalRights(process.Handle);
            }
        };
        speech.Configure(settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await speech.EnsureStartedAsync(limit.Token);
        Assert.Equal(24000, speech.SampleRate);
        Assert.True(normal);
        var samples = 0;
        await foreach (var chunk in speech.SynthesizeAsync("Hello there.", limit.Token)) samples += chunk.Length;
        Assert.True(samples > 0);
        speech.Dispose();
        Assert.True(started!.WaitForExit(5000));
        started.Dispose();
    }

    [SkippableFact]
    public async Task StereoBecomesMonoAndTheVoiceFitsTheModel()
    {
        var settings = Install("stereo.gguf", "cpu", new AudioCppSpeaker("ann", "Ann", true, ""), new AudioCppSpeaker("bob", "Bob", false, "")) with { ReferenceAudio = "C:\\sample.wav", Speaker = "bob" };
        using var speech = new AudioCppSpeechServer();
        speech.Configure(settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var samples = new List<float>();
        await foreach (var chunk in speech.SynthesizeAsync("Hello there.", limit.Token)) samples.AddRange(chunk);
        Assert.Equal(240, samples.Count);
        Assert.All(samples, s => Assert.Equal(0.125f, s));
        var request = File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Last();
        Assert.Contains("\"voice\":\"bob\"", request);
        Assert.DoesNotContain("voice_ref", request);

        // A model without voices of its own gets the sample. That needs no new server.
        var requests = File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Count();
        speech.Configure(settings with { Speaker = "gone" });
        await foreach (var _ in speech.SynthesizeAsync("Again.", limit.Token)) { }
        Assert.Contains("\"voice\":\"ann\"", File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Last());
        Assert.Equal(requests + 1, File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Count());
    }

    [SkippableFact]
    public async Task ClonesUseTheSharedRecordingAndOnlyTheInputsTheirFamilyTakes()
    {
        var settings = Install("voice.gguf") with { Speaker = "ryan", ReferenceText = "Sample text" };
        var sample = Path.Combine(_folder.FullName, "sample.wav");
        File.WriteAllBytes(sample, []);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        foreach (var voice in AudioCppCatalog.Voices.Where(v => v.CopiesSample))
        {
            using var speech = new AudioCppSpeechServer();
            var chosen = settings with { Voice = voice with { Download = settings.Voice!.Download }, ReferenceAudio = sample };
            var audioOnly = voice == AudioCppCatalog.Chatterbox;
            speech.Configure(chosen with { ReferenceAudio = "" });
            Assert.Equal(!voice.RequiresSample, speech.Status().Ok);
            speech.Configure(chosen with { ReferenceText = "" });
            Assert.Equal(audioOnly || !voice.RequiresSample, speech.Status().Ok);
            speech.Configure(chosen);
            foreach (var (text, language) in new[] { ("Hello.", "en"), ("打开 Skyreach。", "zh") })
            {
                await foreach (var chunk in speech.SynthesizeAsync(text, limit.Token)) Assert.NotEmpty(chunk);
                var request = JsonSerializer.Deserialize<JsonElement>(File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Last());
                Assert.False(request.TryGetProperty("voice", out _));
                Assert.Equal(sample, request.GetProperty("voice_ref").GetString());
                if (audioOnly)
                {
                    Assert.False(request.TryGetProperty("reference_text", out _));
                    Assert.Equal(language, request.GetProperty("language").GetString());
                    Assert.Equal("wav", request.GetProperty("response_format").GetString());
                }
                else Assert.Equal("Sample text", request.GetProperty("reference_text").GetString());
                if (voice == AudioCppCatalog.VoxCpm)
                    Assert.True(request.GetProperty("options").GetProperty("ultimate_clone").GetBoolean());
            }
            if (!voice.RequiresSample) continue;
            Assert.Contains("\"task\": \"clon\"", File.ReadAllText(Path.Combine(_folder.FullName, "config.txt")));
            speech.Configure(chosen with { ReferenceAudio = "" });
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in speech.SynthesizeAsync("Hello.", limit.Token)) { }
            });
        }
    }

    [SkippableFact]
    public async Task AModelThatCannotStreamSendsWholeSentencesInTheirLanguage()
    {
        var settings = Install("voice.gguf", "cpu", new AudioCppSpeaker("Aria", "Aria", true, ""));
        settings = settings with { Voice = settings.Voice! with { Family = "magpie_tts", Streams = false } };
        using var speech = new AudioCppSpeechServer();
        speech.Configure(settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        foreach (var (text, language) in new[] { ("Hello there.", "en"), ("打开 Skyreach 的设置。", "zh") })
        {
            var samples = 0;
            await foreach (var chunk in speech.SynthesizeAsync(text, limit.Token)) samples += chunk.Length;
            Assert.Equal(240, samples);
            var request = File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Last();
            Assert.Contains($"\"language\":\"{language}\"", request);
            Assert.Contains("\"voice\":\"Aria\"", request);
            Assert.Contains("\"response_format\":\"wav\"", request);
            Assert.Contains("\"seed\"", request);
            Assert.DoesNotContain("stream_format", request);
        }
        Assert.Contains("\"mode\": \"offline\"", File.ReadAllText(Path.Combine(_folder.FullName, "config.txt")));
    }

    [SkippableFact]
    public async Task TheAlignerIsLoadedNextToTheVoiceOnlyWhenItIsThere()
    {
        var settings = Install("voice.gguf");
        using var speech = new AudioCppSpeechServer();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        foreach (var measures in new[] { false, true })
        {
            speech.Configure(settings with { Measures = measures });
            await speech.EnsureStartedAsync(limit.Token);
            Assert.Equal(measures, speech.Aligns);
            var config = File.ReadAllText(Path.Combine(_folder.FullName, "config.txt"));
            Assert.Equal(measures, config.Contains("\"task\": \"align\"") && config.Contains(AudioCppCatalog.Aligner.Files[0].Name));
            Assert.Contains($"\"max_loaded_models\": {(measures ? 2 : 1)}", config);
        }
    }

    [SkippableFact]
    public async Task VulkanRunsOnTheRealCardUnlessAnotherIsChosen()
    {
        var settings = Install("voice.gguf", "vulkan") with { ReferenceAudio = "C:\\sample.wav", ReferenceText = "Hi" };
        using var speech = new AudioCppSpeechServer();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        foreach (var (card, device, name) in new[] { ("", 1, "Real"), ("Shared", 0, "Shared"), ("Gone", 1, "Real") })
        {
            speech.Configure(settings with { Card = card });
            await speech.EnsureStartedAsync(limit.Token);
            Assert.Equal(name, speech.Device);
            Assert.Contains($"\"device\": {device}", File.ReadAllText(Path.Combine(_folder.FullName, "config.txt")));
        }
        var request = File.ReadLines(Path.Combine(_folder.FullName, "requests.txt")).Last();
        Assert.Contains("voice_ref", request);
        Assert.Contains("\"reference_text\":\"Hi\"", request);
    }

    [SkippableFact]
    public async Task AStartThatWasGivenUpIsNotTakenForReady()
    {
        var settings = Install("voice.gguf");
        var started = 0;
        using var speech = new AudioCppSpeechServer { ServerStarted = _ => started++ };
        speech.Configure(settings);
        using (var impatient = new CancellationTokenSource())
        {
            var first = speech.EnsureStartedAsync(impatient.Token);
            while (started == 0) await Task.Delay(1);
            impatient.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await speech.EnsureStartedAsync(limit.Token);
        Assert.Equal((24000, 1), (speech.SampleRate, started));
        await speech.StopAsync();
        Assert.Equal(0, speech.SampleRate);
    }

    [SkippableFact]
    public async Task AServerThatEndsSaysWhy()
    {
        var settings = Install("broken.gguf");
        using var speech = new AudioCppSpeechServer();
        speech.Configure(settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => speech.EnsureStartedAsync(limit.Token));
        Assert.Contains("the model is broken", error.Message);
    }
}
