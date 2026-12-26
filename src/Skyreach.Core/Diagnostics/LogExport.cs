using System.Diagnostics;
using System.Globalization;

namespace Skyreach.Core.Diagnostics;

public sealed record LogExportResult(string ArchivePath, long SizeBytes, DateOnly Day, int FileCount, bool InTempFolder);

/// <summary>
/// Packs the latest day's logs into a .7z archive in the given folder (the temp folder when
/// it does not exist), kept within a size budget, as ok-manager does.
/// </summary>
public static class LogExport
{
    public const long DefaultMaxArchiveBytes = 20L * 1024 * 1024;

    public static LogExportResult Export(string logDirectory, string version, string outputDirectory,
        long maxArchiveBytes = DefaultMaxArchiveBytes, DateTime? now = null)
    {
        var files = Directory.Exists(logDirectory)
            ? Directory.GetFiles(logDirectory, "*.log").Select(f => (Path: f, Day: Log.FileDate(f))).ToList()
            : [];
        if (files.Count == 0) throw new InvalidOperationException("There are no log files to export.");
        var day = files.Max(f => f.Day);
        var latest = files.Where(f => f.Day == day).Select(f => f.Path).Order(StringComparer.OrdinalIgnoreCase).ToList();

        var inTemp = !Directory.Exists(outputDirectory);
        var folder = inTemp ? Path.GetTempPath() : outputDirectory;
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var archive = Path.Combine(folder, $"skyreach-logs-{version}-{stamp}.7z");
        var staging = Path.Combine(Path.GetTempPath(), $"skyreach-log-export-{Guid.NewGuid():N}");
        var stagingLogs = Path.Combine(staging, "logs");
        try
        {
            Directory.CreateDirectory(stagingLogs);
            var staged = new List<string>();
            foreach (var file in latest)
            {
                var copy = Path.Combine(stagingLogs, Path.GetFileName(file));
                CopyShared(file, copy);
                staged.Add(copy);
            }
            Pack(staging, archive);
            var size = new FileInfo(archive).Length;
            // Over budget: keep the start of the day's log (it names the version) and its end
            // (the latest events), dropping the middle.
            while (size > maxArchiveBytes && staged.Count > 0)
            {
                var largest = staged.OrderByDescending(f => new FileInfo(f).Length).First();
                Trim(largest, new FileInfo(largest).Length / 2);
                Pack(staging, archive);
                size = new FileInfo(archive).Length;
                if (new FileInfo(largest).Length < 64 * 1024) break;
            }
            return new LogExportResult(archive, size, day, staged.Count, inTemp);
        }
        catch
        {
            TryDelete(archive);
            throw;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>tar.exe ships with Windows 10 and later; -a picks the format from the .7z extension.</summary>
    private static void Pack(string staging, string archive)
    {
        TryDelete(archive);
        var tar = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") : "tar";
        if (OperatingSystem.IsWindows() && !File.Exists(tar)) tar = "tar.exe";
        var start = new ProcessStartInfo(tar)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-a", "-cf", archive, "-C", staging, "logs" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start tar to pack the logs.");
        process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(archive))
            throw new InvalidOperationException($"Packing the logs failed (exit {process.ExitCode}): {error.Trim()}");
    }

    /// <summary>Cut a file to about <paramref name="keepBytes"/>: its first quarter and its last three quarters.</summary>
    private static void Trim(string path, long keepBytes)
    {
        var bytes = File.ReadAllBytes(path);
        var head = (int)(keepBytes / 4);
        var tail = (int)(keepBytes - head);
        var marker = System.Text.Encoding.UTF8.GetBytes($"{Environment.NewLine}… {bytes.Length - head - tail} bytes left out …{Environment.NewLine}");
        using var output = File.Create(path);
        output.Write(bytes, 0, head);
        output.Write(marker);
        output.Write(bytes, bytes.Length - tail, tail);
    }

    private static void CopyShared(string source, string destination)
    {
        // The log writer may have the file open.
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write);
        input.CopyTo(output);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
