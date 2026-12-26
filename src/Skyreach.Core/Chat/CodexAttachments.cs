using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>Keep local attachments available until Codex has consumed the queued turn.</summary>
internal sealed class CodexAttachments : IDisposable
{
    private readonly List<string> _files = [];

    public async Task<List<object>> InputAsync(string text, IReadOnlyList<byte[]> pictures, byte[]? oggOpus, CancellationToken token)
    {
        var input = new List<object>();
        if (text.Length > 0) input.Add(new { type = "text", text });
        if (oggOpus != null) input.Add(new { type = "localAudio", path = await WriteAsync(oggOpus, ".ogg", token) });
        foreach (var webp in pictures)
            // Otherwise Codex makes it smaller than 2048 px, and small text is lost.
            input.Add(new { type = "localImage", detail = "original", path = await WriteAsync(webp, ".webp", token) });
        return input;
    }

    private async Task<string> WriteAsync(byte[] bytes, string extension, CancellationToken token)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Skyreach-{Guid.NewGuid():N}{extension}");
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true);
        _files.Add(path);
        await file.WriteAsync(bytes, token);
        return path;
    }

    public void Dispose()
    {
        foreach (var path in _files)
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"Could not remove a temporary attachment ({error.HResult}).");
            }
        }
        _files.Clear();
    }
}
