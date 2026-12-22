using System;
using System.IO;

namespace PlanViewer.App.Services;

/// <summary>
/// Last-resort exception logging to the app's local data directory.
/// Added for crash reports like issue #415, where the app died with nothing
/// on disk and the reporter had to pull Event Viewer data themselves.
/// Must never throw: it runs inside exception handlers.
/// </summary>
internal static class CrashLogger
{
    private const long MaxLogBytes = 1_000_000;
    private static readonly object Sync = new();

    internal static string LogPath { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PerformanceStudio", "crash.log");

    /// <summary>Puts the log under <paramref name="directory"/>, so that a test run never
    /// writes to the file users attach to bug reports.</summary>
    internal static void RedirectForTestHost(string directory) =>
        LogPath = Path.Combine(directory, "crash.log");

    public static void Write(string source, Exception? exception)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

                var file = new FileInfo(LogPath);
                if (file.Exists && file.Length > MaxLogBytes)
                    file.Delete();

                File.AppendAllText(
                    LogPath,
                    string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {source}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}"));
            }
        }
        catch
        {
            // Swallow everything: logging a crash must not cause one.
        }
    }
}
