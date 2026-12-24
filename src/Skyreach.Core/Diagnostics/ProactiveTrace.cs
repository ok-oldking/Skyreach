using System.Text.Encodings.Web;
using System.Text.Json;

namespace Skyreach.Core.Diagnostics;

/// <summary>Developer mode: one screenshot and one JSON file per proactive check. Files stay on this computer.</summary>
public static class ProactiveTrace
{
    public const int KeepChecks = 100;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Save(byte[]? png, object details)
    {
        try
        {
            var folder = Directory.CreateDirectory(AppPaths.ProactiveTraceDirectory).FullName;
            var name = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            if (png != null) File.WriteAllBytes(name + ".png", png);
            File.WriteAllText(name + ".json", JsonSerializer.Serialize(details, Options));
            foreach (var old in Directory.GetFiles(folder, "*.json").OrderDescending().Skip(KeepChecks))
            {
                File.Delete(old);
                File.Delete(Path.ChangeExtension(old, ".png"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not save the proactive check ({error.GetType().Name}).");
        }
    }
}
