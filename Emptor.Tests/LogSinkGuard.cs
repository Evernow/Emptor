using Emptor.Logging;
using Emptor.Testing;

namespace Emptor.Tests;

/// <summary>
/// Points the plugin's log at a throwaway folder for the whole run, and remembers the real log folder's files,
/// so the last test can prove no test wrote a line to either.
/// </summary>
internal sealed class LogSinkGuard : IDisposable
{
    public const string TestId = "Logging/No test writes to the plugin's log";

    private readonly string temp = Path.Combine(Path.GetTempPath(), "emptor-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Dictionary<string, (long, DateTime)> realBefore = RealFiles();

    private static string RealFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "pluginConfigs", "Emptor", "logs");

    public static LogSinkGuard Start()
    {
        var g = new LogSinkGuard();
        Directory.CreateDirectory(g.temp);
        EmptorLog.Start(g.temp);
        return g;
    }

    private static Dictionary<string, (long, DateTime)> RealFiles()
        => Directory.Exists(RealFolder)
            ? Directory.GetFiles(RealFolder).ToDictionary(f => f, f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)))
            : new();

    public SelfTest Test() => new()
    {
        Area = "Logging",
        Name = "No test writes to the plugin's log",
        Description = "Every test above ran with the plugin log open on a scratch folder: it must stay empty, and the real log folder untouched.",
        Body = ctx =>
        {
            EmptorLog.Stop();
            var lines = Directory.GetFiles(Path.Combine(temp, "logs"), "*.log.gz")
                .SelectMany(f => LogFiles.ReadGzipText(f).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .ToList();
            ctx.Check(lines.Count == 0, $"tests wrote {lines.Count} line(s) to the plugin log, first: {lines.FirstOrDefault()}");
            var after = RealFiles();
            var changed = after.Where(kv => !realBefore.TryGetValue(kv.Key, out var b) || b != kv.Value).Select(kv => Path.GetFileName(kv.Key)).ToList();
            ctx.Check(changed.Count == 0, $"the real log folder changed during the run: {string.Join(", ", changed)}");
            return Task.CompletedTask;
        },
    };

    public void Dispose()
    {
        EmptorLog.Stop();
        try
        {
            Directory.Delete(temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
