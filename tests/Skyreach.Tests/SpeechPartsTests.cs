using System.Diagnostics;
using Skyreach.Core;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class SpeechPartsTests
{
    private const int Rate = 16_000;
    // The real models. The other tests use a temporary settings folder.
    private static readonly string Model = Path.Combine(AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName), "models", "stt", SpeechModels.XAsr);

    /// <summary>A tone, silent in the given ranges.</summary>
    private static float[] Sound(double seconds, params (double From, double To)[] pauses) =>
        Enumerable.Range(0, (int)(seconds * Rate)).Select(i => pauses.Any(p => i >= p.From * Rate && i < p.To * Rate) ? 0 : 0.3f * MathF.Sin(0.15f * i)).ToArray();

    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    [InlineData(30.1)]
    [InlineData(39)]
    [InlineData(41)]
    [InlineData(47)]
    [InlineData(60)]
    [InlineData(300)]
    public void ContinuousSpeechIsSplitWithoutLosingOrRepeatingASample(double seconds)
    {
        var sound = Sound(seconds);
        var parts = SpeechParts.Split(sound).ToList();
        Assert.All(parts, p => Assert.InRange(p.Length, seconds > 30 ? 3 * Rate : 1, 30 * Rate));
        Assert.Equal(seconds > 30, parts.Count > 1);
        Assert.Equal(sound, parts.SelectMany(p => p));
    }

    [Fact]
    public void SplitsInsideAPause()
    {
        var parts = SpeechParts.Split(Sound(47, (8, 9), (22, 22.6))).ToList();
        Assert.Equal(2, parts.Count);
        Assert.InRange(parts[0].Length / (double)Rate, 22, 22.6);
    }

    [Fact]
    public void AFailingPartIsTriedInSmallerPartsAndTheTextStaysInOrder()
    {
        var heard = new List<int>();
        var word = 0;
        var text = SpeechParts.Transcribe(Sound(41), part =>
        {
            if (part.Length > 12 * Rate) throw new InvalidOperationException();
            heard.Add(part.Length);
            return $" word{++word} ";
        });
        Assert.Equal(41 * Rate, heard.Sum());
        Assert.Equal(string.Join(" ", Enumerable.Range(1, heard.Count).Select(n => $"word{n}")), text);
        // Never text with a hole in it.
        Assert.Throws<InvalidOperationException>(() => SpeechParts.Transcribe(Sound(41), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void ChinesePartsAreJoinedWithoutASpace()
    {
        var parts = new Queue<string>(["你好，", "世界", "ok"]);
        Assert.Equal("你好，世界ok", SpeechParts.Transcribe(Sound(80), _ => parts.Count > 0 ? parts.Dequeue() : ""));
    }

    /// <summary>Speech from Windows' own voice through the installed model, which fails on more than about 40 seconds at once.</summary>
    [SkippableFact]
    public async Task TheInstalledModelHearsLongSpeechToItsEnd()
    {
        Skip.If(!OperatingSystem.IsWindows() || !Directory.Exists(Model));
        var folder = Directory.CreateTempSubdirectory("skyreach-long-speech-");
        try
        {
            var file = Path.Combine(folder.FullName, "speech.wav");
            var script = $"$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.Speech; $voice = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
                "$voice.SelectVoiceByHints('NotSet', 'NotSet', 0, [Globalization.CultureInfo]'en-US'); " +
                "$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, 'Sixteen', 'Mono'); " +
                $"$voice.SetOutputToWaveFile('{file}', $format); " +
                "$voice.Speak((('one two three four five six seven eight nine ten eleven twelve'.Split(' ') | ForEach-Object { \"This is garden number $_ beside the long river. \" }) * 2) -join ''); $voice.Dispose()";
            var info = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false };
            foreach (var argument in new[] { "-NoProfile", "-Command", script }) info.ArgumentList.Add(argument);
            using (var speak = Process.Start(info)!)
            {
                await speak.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Skip.If(speak.ExitCode != 0, "No English Windows voice");
            }
            var bytes = File.ReadAllBytes(file);
            var speech = Enumerable.Range(0, (bytes.Length - 46) / 2).Select(i => BitConverter.ToInt16(bytes, 46 + 2 * i) / 32768f).ToArray();
            Assert.True(speech.Length >= 60 * Rate, $"Only {speech.Length / Rate} s");

            using var recognizer = new LocalSpeechRecognizer { ModelFolder = Model };
            var numbers = "one two three four five six seven eight nine ten eleven twelve".Split(' ');
            var said = numbers.Concat(numbers).SelectMany(n => $"this is garden number {n} beside the long river".Split(' ')).ToList();
            foreach (var (seconds, least) in new[] { (39, 95), (41, 100), (47, 115), (60, 150) })
            {
                var heard = recognizer.Transcribe(SpeechModels.XAsr, speech[..(seconds * Rate)]).ToLowerInvariant()
                    .Split([' ', '.', ',', '?', '!'], StringSplitOptions.RemoveEmptyEntries);
                // The end of the recording can fall into a word. Everything before it is there once and in order.
                Assert.InRange(heard.Length, least, said.Count);
                Assert.Equal(said.Take(heard.Length - 1), heard.SkipLast(1));
            }
        }
        finally { folder.Delete(true); }
    }
}
