using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Emptor.Logging;

namespace Emptor.Testing;

/// <summary>The log file writer, its cap and the capture migration. Temp folders only.</summary>
public static class LogSelfTests
{
    private const string A = "Log files";

    private static SelfTest T(string name, Func<TestContext, string, Task> body, int timeoutSeconds = 30)
        => new()
        {
            Area = A, Name = name, Kind = TestKind.Offline, Pure = true, Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            Body = async ctx =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "emptor-selftest-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(dir);
                try { await body(ctx, dir); }
                finally
                {
                    try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
                }
            },
        };

    private static LogWriterOptions Opts(string dir) => new()
    {
        Folder = Path.Combine(dir, "logs"),
        CapFolders = new[] { Path.Combine(dir, "captures") },
        FlushAfter = TimeSpan.FromMilliseconds(100),
        ChunkChars = 4 * 1024,
    };

    private static string Strict(string path)
    {
        using var fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var r = new StreamReader(gz, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static int Count(string text, string line)
        => text.Split('\n').Count(l => l.EndsWith(" " + line, StringComparison.Ordinal));

    private static async Task<bool> Until(Func<bool> cond, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (cond()) return true;
            await Task.Delay(50);
        }
        return cond();
    }

    // Outside the game, 12 runs: median 0.1 us, 99th percentile 0.1-0.2 us, slowest 1.9-4.0 ms. Limits are 50x and 250x that.
    private const double BurstMedianMs = 0.005;
    private const double BurstP99Ms = 0.05;

    /// <summary>Median and 99th percentile in ms, slowest in ms, and calls over 5 ms.</summary>
    private static (double Median, double P99, double Max, int Over5) BurstStats(long[] ticks)
    {
        var s = (long[])ticks.Clone();
        Array.Sort(s);
        double Ms(long t) => t * 1000.0 / Stopwatch.Frequency;
        var five = Stopwatch.Frequency * 5 / 1000;
        return (Ms(s[s.Length / 2]), Ms(s[(int)(s.Length * 0.99)]), Ms(s[^1]), s.Count(t => t > five));
    }

    public static IEnumerable<SelfTest> All()
    {
        yield return T("Every line is written once and every gzip member decompresses", async (ctx, dir) =>
        {
            var w = new LogWriter(Opts(dir));
            for (var i = 0; i < 2000; i++)
                w.Enqueue(i % 3 == 0 ? LogLevel.Diag : LogLevel.Info, $"unique line {i:D5}");
            ctx.Check(w.Stop(TimeSpan.FromSeconds(5)), "the writer stopped within 5 s");
            var files = Directory.GetFiles(Path.Combine(dir, "logs"), "emptor-*.log.gz");
            ctx.Equal(1, files.Length, "one file for the session");
            ctx.Check(LogNames.IsLog(Path.GetFileName(files[0])), $"name pattern: {Path.GetFileName(files[0])}");
            var text = Strict(files[0]);
            var missing = Enumerable.Range(0, 2000).Where(i => Count(text, $"unique line {i:D5}") != 1).Take(5).ToList();
            ctx.Check(missing.Count == 0, $"lines missing or doubled: {TestContext.Names(missing)}");
            ctx.Check(!File.Exists(Path.Combine(dir, "logs", LogWriter.LockName)) || TryOpenExclusive(Path.Combine(dir, "logs", LogWriter.LockName)),
                "the lock is released on stop");
            ctx.Note($"{new FileInfo(files[0]).Length:N0} bytes for {text.Length:N0} characters");
            await Task.CompletedTask;
        });

        yield return T("A truncated last member doesn't hide earlier lines", async (ctx, dir) =>
        {
            var w = new LogWriter(Opts(dir));
            for (var i = 0; i < 200; i++)
                w.Enqueue(LogLevel.Info, $"early {i:D3}");
            await Task.Delay(600); // past the flush window: written as its own member
            for (var i = 0; i < 200; i++)
                w.Enqueue(LogLevel.Info, $"late {i:D3}");
            w.Stop(TimeSpan.FromSeconds(5));
            var file = Directory.GetFiles(Path.Combine(dir, "logs"), "emptor-*.log.gz").Single();
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite))
                fs.SetLength(fs.Length - 12); // a crash mid-write
            var text = LogFiles.ReadGzipText(file);
            ctx.Check(Enumerable.Range(0, 200).All(i => Count(text, $"early {i:D3}") == 1), "every early line survives");
            ctx.Note($"{Enumerable.Range(0, 200).Count(i => Count(text, $"late {i:D3}") == 1)} of 200 late lines readable");
        });

        yield return T("The cap deletes the oldest files first and never the open one", async (ctx, dir) =>
        {
            var o = Opts(dir);
            Directory.CreateDirectory(o.Folder);
            Directory.CreateDirectory(o.CapFolders[0]);
            string Make(string folder, string name, int kb)
            {
                var p = Path.Combine(folder, name);
                File.WriteAllBytes(p, new byte[kb * 1024]);
                return p;
            }
            var oldest = Make(o.Folder, "emptor-2026-11-01_10-00-00_aaaaaaaa.log.gz", 100);
            var capture = Make(o.CapFolders[0], "session-20261102-100000-automated.json.gz", 100);
            var middle = Make(o.Folder, "emptor-2026-11-03_10-00-00_bbbbbbbb.log.gz", 100);
            var newest = Make(o.Folder, "emptor-2026-12-01_10-00-00_cccccccc.log.gz", 100);
            o.CapBytes = 250 * 1024;
            var n = Retention.Enforce(o, keep: oldest);
            ctx.Check(File.Exists(oldest), "the open file stays even though it is the oldest");
            ctx.Check(!File.Exists(capture) && !File.Exists(middle), "the next oldest (a capture, then a log) go");
            ctx.Check(File.Exists(newest), "the newest stays");
            ctx.Equal(2, n, "deleted");
            ctx.Check(Retention.TotalBytes(o) <= o.CapBytes, "under the cap");

            var picks = Retention.PickDeletions(new List<CapFile>
            {
                new("c", 10, new DateTime(2026, 3, 1)), new("a", 10, new DateTime(2026, 1, 1)), new("b", 10, new DateTime(2026, 2, 1)),
            }, 15, keep: null);
            ctx.Equal("a,b", string.Join(",", picks), "oldest by the name's timestamp");
            await Task.CompletedTask;
        });

        yield return T("A second writer can't write while the lock is held", async (ctx, dir) =>
        {
            var o = Opts(dir);
            var first = new LogWriter(o);
            ctx.Check(await Until(() => first.HasLock, TimeSpan.FromSeconds(3)), "the first writer takes the lock");
            var second = new LogWriter(Opts(dir));
            second.Enqueue(LogLevel.Info, "from the second writer");
            first.Enqueue(LogLevel.Info, "from the first writer");
            await Task.Delay(800);
            ctx.Check(!second.HasLock && second.CurrentFile is null, "the second writer waits and writes nothing");
            first.Stop(TimeSpan.FromSeconds(2));
            ctx.Check(await Until(() => second.CurrentFile is not null, TimeSpan.FromSeconds(3)), "it takes over once the lock is free");
            second.Stop(TimeSpan.FromSeconds(2));
            var all = Directory.GetFiles(o.Folder, "emptor-*.log.gz").Select(Strict).ToList();
            ctx.Equal(2, all.Count, "one file per session, never shared");
            ctx.Equal(1, all.Sum(t => Count(t, "from the second writer")), "the buffered line is written once");
            ctx.Equal(1, all.Sum(t => Count(t, "from the first writer")), "the first writer's line once");
            ctx.Check(!all.Any(t => Count(t, "from the first writer") > 0 && Count(t, "from the second writer") > 0), "never in the same file");
        });

        yield return T("The capture migration is idempotent, also after an interruption", async (ctx, dir) =>
        {
            var caps = Path.Combine(dir, "captures");
            Directory.CreateDirectory(caps);
            var content = new Dictionary<string, string>
            {
                ["session-a.json"] = "{\"a\":1}", ["session-b.json"] = "{\"b\":2}", ["session-c.json"] = "{\"c\":3}",
            };
            foreach (var (name, json) in content)
                File.WriteAllText(Path.Combine(caps, name), json);
            File.WriteAllText(Path.Combine(caps, "session-b.json.gz"), "not gzip: a half-written copy");
            File.WriteAllText(Path.Combine(caps, "session-c.json.gz.tmp"), "an interrupted temp file");

            ctx.Equal(3, LogFiles.MigrateCaptures(caps), "first run converts all three");
            // An interrupted run: the .gz was written but the .json not yet deleted.
            File.WriteAllText(Path.Combine(caps, "session-d.json"), "{\"d\":4}");
            LogFiles.WriteGzipAtomic(Path.Combine(caps, "session-d.json.gz"), Encoding.UTF8.GetBytes("{\"d\":4}"));
            content["session-d.json"] = "{\"d\":4}";
            ctx.Equal(1, LogFiles.MigrateCaptures(caps), "second run only finishes d");
            ctx.Equal(0, LogFiles.MigrateCaptures(caps), "third run has nothing to do");

            var left = Directory.GetFiles(caps).Select(Path.GetFileName).OrderBy(n => n).ToList();
            ctx.Equal("session-a.json.gz,session-b.json.gz,session-c.json.gz,session-d.json.gz", string.Join(",", left), "one .gz per capture, nothing else");
            foreach (var (name, json) in content)
                ctx.Equal(json, LogFiles.ReadCapture(Path.Combine(caps, name + ".gz")), $"{name} content");
            await Task.CompletedTask;
        });

        yield return T("A burst of 200,000 lines never blocks the caller", async (ctx, dir) =>
        {
            // A temp store (dir), never the user's log.
            var w = new LogWriter(Opts(dir));
            var ticks = await Task.Run(() =>
            {
                var t = new long[200_000];
                for (var i = 0; i < t.Length; i++)
                {
                    var line = "burst line " + i;
                    var t0 = Stopwatch.GetTimestamp();
                    w.Enqueue(LogLevel.Diag, line);
                    t[i] = Stopwatch.GetTimestamp() - t0;
                }
                return t;
            });
            ctx.Check(w.Stop(TimeSpan.FromSeconds(20)), "drained within 20 s");
            var (median, p99, max, over5) = BurstStats(ticks);
            ctx.Note($"per call: median {median * 1000:0.###} us, 99th percentile {p99 * 1000:0.###} us, slowest {max:0.###} ms, {over5} over 5 ms");
            ctx.Check(median <= BurstMedianMs, $"median {median * 1000:0.###} us, limit {BurstMedianMs * 1000:0} us");
            ctx.Check(p99 <= BurstP99Ms, $"99th percentile {p99 * 1000:0.###} us, limit {BurstP99Ms * 1000:0} us");
            ctx.Check(over5 <= 5, $"{over5} call(s) above 5 ms (at most 5 allowed)");
            if (max > 5)
                ctx.Warn($"slowest call {max:0.###} ms: probably a GC or thread pause");
            var text = LogFiles.ReadGzipText(Directory.GetFiles(Path.Combine(dir, "logs"), "emptor-*.log.gz").Single());
            ctx.Equal(200_000, text.Split('\n').Count(l => l.Contains(" burst line ", StringComparison.Ordinal)), "every line written");
        }, 90);

        yield return T("Self-test runs are logged line by line", async (ctx, dir) =>
        {
            // A temp store (dir), never the user's log.
            var w = new LogWriter(Opts(dir));
            var log = new TestLogger("abc123", w.Enqueue);
            SelfTest Fake(string name, Func<TestContext, Task> body)
                => new() { Area = "Fake", Name = name, Pure = true, Body = body };
            var results = new[]
            {
                new TestResult { Test = Fake("many checks", c =>
                {
                    c.Check(true, GameSelfTests.SpentText(126, 5000));
                    for (var i = 0; i < TestLogger.PassedCap + 5; i++)
                        c.Check(true, $"check {i}");
                    c.Warn("a caveat");
                    return Task.CompletedTask;
                }) },
                new TestResult { Test = Fake("a wrong value", c => { c.Equal(1, 2, "the count"); return Task.CompletedTask; }) },
                new TestResult { Test = Fake("not here", c => { c.Skip("no board in reach"); return Task.CompletedTask; }) },
                new TestResult { Test = Fake("throws", _ => throw new InvalidOperationException("boom")) },
            };
            foreach (var r in results)
                await SelfTestRunner.RunOne(r, ctx.Token, log);
            log.RunEnd(results, TimeSpan.FromSeconds(1));
            ctx.Check(w.Stop(TimeSpan.FromSeconds(5)), "the writer stopped within 5 s");
            var text = Strict(Directory.GetFiles(Path.Combine(dir, "logs"), "emptor-*.log.gz").Single());
            var lines = text.Split('\n').Where(l => l.Contains(" selftest abc123 ", StringComparison.Ordinal)).ToList();
            bool Has(string level, string part) => lines.Any(l => l.Contains($" {level} selftest abc123 {part}", StringComparison.Ordinal));
            ctx.Check(Has("INFO", "start Fake / many checks (pure)"), "start line");
            ctx.Check(Has("DIAG", "pass: check \"check 0\""), "a pass");
            // The first PassedCap passes are written: the spend check, then check 0 onwards.
            var passLines = lines.Where(l => l.Contains(" pass: ", StringComparison.Ordinal)).ToList();
            var expected = Enumerable.Range(0, TestLogger.PassedCap - 1).Select(i => $"check {i}").Prepend(GameSelfTests.SpentText(126, 5000)).ToList();
            var missing = expected.Where(m => !passLines.Any(l => l.EndsWith($"pass: check \"{m}\"", StringComparison.Ordinal))).ToList();
            ctx.Check(missing.Count == 0, $"pass lines missing: {TestContext.Names(missing)}");
            ctx.Equal(TestLogger.PassedCap, passLines.Count, "passes written");
            ctx.Check(Has("DIAG", "6 more checks passed"), "the cap line");
            ctx.Check(Has("DIAG", "pass: check \"spent 126 gil, limit 5,000\""), "a passed spend check reads as a pass");
            ctx.Check(!lines.Any(l => l.Contains(" pass: ", StringComparison.Ordinal)
                && (l.Contains(" over ", StringComparison.Ordinal) || l.Contains("failed", StringComparison.Ordinal))), "no pass line reads as a failure");
            ctx.Check(Has("WARN", "warn: a caveat"), "a warning");
            ctx.Check(Has("INFO", "end Fake / many checks: warned in "), "end line, warned");
            ctx.Check(Has("WARN", "FAIL: the count: expected 1, got 2."), "a fail with expected and actual");
            ctx.Check(Has("WARN", "end Fake / a wrong value: failed in "), "end line, failed");
            ctx.Check(Has("INFO", "skip: no board in reach"), "a skip");
            ctx.Check(Has("INFO", "end Fake / not here: skipped in "), "end line, skipped");
            ctx.Check(Has("WARN", "exception: System.InvalidOperationException: boom"), "the exception");
            ctx.Check(lines.Any(l => l.Contains("exception:    at ", StringComparison.Ordinal)), "its stack trace");
            ctx.Check(Has("INFO", "run end: 1 warnings, 1 skipped, 2 failed"), "run end totals");
            ctx.Check(Has("WARN", "run end: failed Fake/a wrong value: the count: expected 1, got 2."), "failed tests listed");
            ctx.Check(Has("INFO", "results: [Skipped] Fake/not here - no board in reach"), "the results text");
        });

        yield return T("Compression cost per 64 KB chunk", async (ctx, _) =>
        {
            var optimal = LogWriter.MeasureChunkMs(CompressionLevel.Optimal);
            var fastest = LogWriter.MeasureChunkMs(CompressionLevel.Fastest);
            ctx.Note($"Optimal {optimal:0.##} ms, Fastest {fastest:0.##} ms per 64 KB");
            if (optimal > 3)
                ctx.Warn($"Optimal takes {optimal:0.##} ms per 64 KB; switch LogWriterOptions.Compression to Fastest.");
            await Task.CompletedTask;
        });

        yield return T("Export the last 24 h as text", async (ctx, dir) =>
        {
            var o = Opts(dir);
            var w = new LogWriter(o);
            w.Enqueue(LogLevel.Summary, "exported summary line");
            w.Stop(TimeSpan.FromSeconds(3));
            var path = LogFiles.ExportText(o.Folder, TimeSpan.FromHours(24), DateTime.UtcNow);
            ctx.Check(path is not null && File.Exists(path), "a .txt was written");
            ctx.Equal(1, Count(File.ReadAllText(path!), "exported summary line"), "it holds the line");
            await Task.CompletedTask;
        });
    }

    private static bool TryOpenExclusive(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
