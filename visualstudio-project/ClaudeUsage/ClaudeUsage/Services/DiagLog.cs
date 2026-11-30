using System.IO;

namespace ClaudeUsage.Services;

/// <summary>
/// Minimal file log for fetch failures, so "Failed to fetch" can be diagnosed
/// in a Release build (Debug.WriteLine is compiled out there).
/// Never pass tokens here.
/// </summary>
public static class DiagLog
{
    private static readonly object _lock = new();
    private const long MaxBytes = 512 * 1024;

    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClaudeUsage", "usage.log");

    public static void Write(string message)
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(LogPath, LogPath + ".old", overwrite: true);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never break polling.
        }
    }
}
