using System;
using System.IO;
using System.Threading.Tasks;

namespace Emptor.Logging;

/// <summary>
/// The plugin's log file: pluginConfigs\Emptor\logs\emptor-*.log.gz. Calls only
/// enqueue; see <see cref="LogWriter"/>. Lines logged before <see cref="Start"/>
/// or after <see cref="Stop"/> are not written.
/// </summary>
public static class EmptorLog
{
    private static LogWriter? writer;

    public static LogWriterOptions? Options { get; private set; }

    public static string? CurrentFile => writer?.CurrentFile;

    public static void Start(string configDirectory)
    {
        var logs = Path.Combine(configDirectory, "logs");
        var captures = Path.Combine(configDirectory, "captures");
        Options = new LogWriterOptions { Folder = logs, CapFolders = new[] { captures } };
        writer = new LogWriter(Options);
        Task.Run(() =>
        {
            try
            {
                var n = LogFiles.MigrateCaptures(captures);
                if (n > 0)
                    Info($"Compressed {n} capture(s) to .json.gz.");
            }
            catch (Exception ex)
            {
                Warn($"Compressing old captures failed: {ex.Message}");
            }
        });
    }

    /// <summary>Drain, write the last member, close and free the lock: at most 2 s.</summary>
    public static void Stop()
    {
        var w = writer;
        writer = null;
        w?.Stop(TimeSpan.FromSeconds(2));
    }

    public static void Diag(string line) => writer?.Enqueue(LogLevel.Diag, line);
    public static void Info(string line) => writer?.Enqueue(LogLevel.Info, line);
    public static void Warn(string line) => writer?.Enqueue(LogLevel.Warn, line);
    public static void Summary(string line) => writer?.Enqueue(LogLevel.Summary, line);
}
