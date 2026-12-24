using System.Text;

namespace Skyreach.Core.Chat;

/// <summary>Reads the lines that another process adds to a file. A line counts once its end is written.</summary>
internal sealed class LineReader(string path, long position = 0)
{
    private long _position = position;

    /// <summary>False if the file could not be read to its end now.</summary>
    public bool Read(Action<string> accept)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(_position, SeekOrigin.Begin);
            var line = new MemoryStream();
            var buffer = new byte[64 * 1024];
            for (int read; (read = file.Read(buffer)) > 0;)
                for (var start = 0; start < read;)
                {
                    var end = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                    line.Write(buffer, start, (end < 0 ? read : end) - start);
                    if (end < 0) break; // The rest is not written yet, or comes with the next block.
                    _position += line.Length + 1;
                    accept(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length));
                    line.SetLength(0);
                    start = end + 1;
                }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
