using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Skyreach.Core.Chat;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>
/// Starts a small stand-in for audiocpp_server. Run these as administrator too: only then does the launcher have rights to take away.
/// </summary>
public sealed class AudioCppServerTests : IDisposable
{
    private const string Compiler = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("skyreach audiocpp-");

    public void Dispose()
    {
        // Windows lets go of an ended program a moment later.
        for (var i = 0; ; i++)
            try { _folder.Delete(recursive: true); return; }
            catch (Exception error) when (i < 20 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private const string Server = """
        using System; using System.IO; using System.Net; using System.Net.Sockets; using System.Text; using System.Text.RegularExpressions;
        class Program
        {
            static int Main(string[] args)
            {
                string config = File.ReadAllText(args[1]);
                if (args[0] != "--config" || args[2] != "--no-ui") return 2;
                for (int i = 0; i < 3000; i++) Console.WriteLine("loading " + new string('x', 100)); // More than a pipe holds.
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
                        for (int i = 0; i < length; i++) reader.Read();
                        byte[] body = first.Contains("/health") ? Encoding.UTF8.GetBytes("{\"status\":\"ok\"}") : Wav();
                        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
                        stream.Write(head, 0, head.Length);
                        stream.Write(body, 0, body.Length);
                    }
            }
            static byte[] Wav()
            {
                var data = new MemoryStream(); var w = new BinaryWriter(data);
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + 480); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16);
                w.Write((short)1); w.Write((short)1); w.Write(24000); w.Write(48000); w.Write((short)2); w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write(480); for (int i = 0; i < 240; i++) w.Write((short)8000);
                return data.ToArray();
            }
        }
        """;

    private AudioCppSettings Install(string family)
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

        var model = Path.Combine(_folder.CreateSubdirectory("models").FullName, "voice.gguf");
        using (var writer = new BinaryWriter(File.Create(model)))
        {
            void Text(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                writer.Write((ulong)bytes.Length);
                writer.Write(bytes);
            }
            writer.Write("GGUF"u8);
            writer.Write(3u);
            writer.Write(0ul);
            writer.Write(2ul);
            Text("audiocpp.model_spec.family");
            writer.Write(8u);
            Text(family);
            Text("audiocpp.model_spec.json");
            writer.Write(8u);
            Text("""{"tasks":["tts"],"modes":["offline"]}""");
        }
        return new(_folder.FullName, model, 0, "", "", -1);
    }

    [SkippableFact]
    public async Task TheServerSpeaksWithoutAdministratorRightsAndEndsWithSkyreach()
    {
        var settings = Install("test_tts");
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
    public async Task AServerThatEndsSaysWhy()
    {
        var settings = Install("broken");
        using var speech = new AudioCppSpeechServer();
        speech.Configure(settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => speech.EnsureStartedAsync(limit.Token));
        Assert.Contains("the model is broken", error.Message);
    }
}
