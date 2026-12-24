using System.Diagnostics;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>Voice messages as Skyreach makes them, for checks with real agents. Both test projects use this file.</summary>
internal static class Recordings
{
    /// <summary>A sentence without quotes, spoken by a voice of Windows.</summary>
    public static async Task<byte[]> SayAsync(string text, CancellationToken token)
    {
        var file = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.wav");
        var command = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false };
        foreach (var argument in new[] { "-NoProfile", "-Command", "Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
            "$s.SelectVoiceByHints('NotSet', 'NotSet', 0, [Globalization.CultureInfo]'en-US'); " +
            $"$s.SetOutputToWaveFile('{file}', (New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo 16000, 'Sixteen', 'Mono')); $s.Speak('{text}'); $s.Dispose()" }) command.ArgumentList.Add(argument);
        try
        {
            using (var process = Process.Start(command)!) await process.WaitForExitAsync(token);
            return FromWav(file);
        }
        finally { File.Delete(file); }
    }

    /// <param name="file">16 kHz, 16 bit, mono.</param>
    public static byte[] FromWav(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var start = bytes.AsSpan().IndexOf("data"u8) + 8;
        return VoiceMessage.Encode(Enumerable.Range(0, (bytes.Length - start) / 2).Select(i => BitConverter.ToInt16(bytes, start + 2 * i) / 32768f).ToArray())!;
    }
}
