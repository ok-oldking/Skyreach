using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>What each project is about and the language it mainly uses, written by Codex. Outdated once the README changes.</summary>
internal sealed class ProjectSummaries(string path)
{
    private sealed record Entry(string Summary, string Readme, DateTime Saved, string? Language = null);
    private const int ReadLimit = 4000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(90);
    private readonly Lock _gate = new();
    private Dictionary<string, Entry>? _entries;

    private Dictionary<string, Entry> Entries => _entries ??= new(SavedFile.Read<Dictionary<string, Entry>>(path) ?? [], StringComparer.OrdinalIgnoreCase);

    public (string Summary, string? Language, bool Outdated)? Get(string folder)
    {
        Entry? entry;
        lock (_gate) if (!Entries.TryGetValue(folder, out entry)) return null;
        return (entry.Summary, entry.Language, entry.Language == null || entry.Readme != Fingerprint(Readme(folder)) || DateTime.UtcNow - entry.Saved > Lifetime);
    }

    public void Save(string folder, string summary, string language)
    {
        var readme = Fingerprint(Readme(folder));
        lock (_gate)
        {
            Entries[folder] = new(summary, readme, DateTime.UtcNow, language);
            SavedFile.Write(path, Entries);
        }
    }

    private static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The start of the project's README, or "".</summary>
    public static string Readme(string folder)
    {
        try
        {
            var file = Directory.EnumerateFiles(folder, "README*").Where(f => Path.GetExtension(f).ToLowerInvariant() is "" or ".md" or ".txt" or ".rst")
                .OrderBy(f => Path.GetFileName(f).Length).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (file == null) return "";
            using var reader = new StreamReader(file);
            var buffer = new char[ReadLimit];
            return new string(buffer, 0, reader.ReadBlock(buffer));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
    }
}

/// <summary>Small JSON files in Skyreach's folder. A damaged or locked one counts as empty.</summary>
internal static class SavedFile
{
    public static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning($"Could not read {Path.GetFileName(path)} ({error.GetType().Name}).");
            return null;
        }
    }

    /// <param name="wait">For tests: what happens before the next try.</param>
    public static bool Write<T>(string path, T value, Action? wait = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value));
            // Somebody who reads the old one right now, such as a virus scanner, keeps it from being replaced for a moment.
            for (var tries = 0; ; tries++)
                try
                {
                    File.Move(path + ".tmp", path, overwrite: true);
                    return true;
                }
                catch (Exception error) when (tries < 10 && error is IOException or UnauthorizedAccessException)
                {
                    if (wait != null) wait();
                    else Thread.Sleep(10);
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not save {Path.GetFileName(path)} ({error.GetType().Name}).");
            return false;
        }
    }
}
