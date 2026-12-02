using System;
using System.IO;
using System.Linq;

namespace SpotLite.Services;

/// <summary>
/// Tiny zero-allocation-when-idle rolling error logger (~32 KB cap).
/// </summary>
public static class AppLogger
{
    private static readonly object LogLock = new();
    private static string LogPath => Path.Combine(AppContext.BaseDirectory, "spot-lite.error.log");

    public static void Log(string source, Exception? ex)
    {
        if (ex == null) return;
        LogMessage(source, $"{ex.GetType().Name}: {ex.Message}");
    }

    public static void LogMessage(string source, string message)
    {
        try
        {
            lock (LogLock)
            {
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {message}{Environment.NewLine}";
                File.AppendAllText(LogPath, line);

                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 32 * 1024)
                {
                    var tail = File.ReadAllLines(LogPath).TakeLast(50).ToArray();
                    File.WriteAllLines(LogPath, tail);
                }
            }
        }
        catch { }
    }
}
