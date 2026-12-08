using System;
using System.Collections.Generic;
using System.Linq;
using Emptor.Logging;

namespace Emptor.Testing;

/// <summary>
/// Self-test lines for the log file, all starting "selftest &lt;run id&gt; " so one search finds a run.
/// Only hands lines to a sink (the log's background queue): never touches the disk itself.
/// </summary>
public sealed class TestLogger
{
    /// <summary>Passed checks written per test; the rest are counted in one line.</summary>
    public const int PassedCap = 100;

    private readonly Action<LogLevel, string> sink;
    private int passed;
    private int failed;

    public TestLogger(string runId, Action<LogLevel, string> sink)
    {
        RunId = runId;
        this.sink = sink;
    }

    public string RunId { get; }

    /// <summary>Gil the tests reported spending on items in this run.</summary>
    public long GilSpent { get; private set; }

    public static string NewRunId() => Guid.NewGuid().ToString("N")[..6];

    public static string KindName(SelfTest t) => t.Kind switch
    {
        TestKind.Offline when t.Pure => "pure",
        TestKind.Offline when t.Area is "IPC" or "LootGoblin compatibility" => "IPC",
        TestKind.Offline => "game data",
        TestKind.Online => "online",
        TestKind.MovesCharacter => "in game",
        TestKind.SpendsGil => t.AlsoMoves ? "spends gil, moves" : "spends gil",
        _ => t.Kind.ToString(),
    };

    private void Write(LogLevel level, string text) => sink(level, $"selftest {RunId} {text}");

    public void RunStart(string text) => Write(LogLevel.Info, "run start: " + text);

    public void TestStart(SelfTest t)
    {
        passed = 0;
        failed = 0;
        Write(LogLevel.Info, $"start {t.Area} / {t.Name} ({KindName(t)})"
                             + (t.RunParts is { } parts ? $" parts: {string.Join(", ", t.Parts.Where(parts.Contains))}" : string.Empty));
    }

    public void Pass(string message)
    {
        passed++;
        if (passed <= PassedCap)
            Write(LogLevel.Diag, "pass: " + message);
    }

    public void Fail(string message)
    {
        failed++;
        Write(LogLevel.Warn, "FAIL: " + message);
    }

    public void Note(string text) => Write(LogLevel.Info, "note: " + text);

    /// <summary>Long step details (request and reply JSON), cut at 4,000 characters.</summary>
    public void Detail(string text) => Write(LogLevel.Info, "step: " + (text.Length > 4000 ? text[..4000] + $"... ({text.Length:N0} chars)" : text));
    public void Warning(string text) => Write(LogLevel.Warn, "warn: " + text);
    public void Skip(string reason) => Write(LogLevel.Info, "skip: " + reason);

    public void Spent(long gil) => GilSpent += Math.Max(0, gil);

    public void Exception(Exception ex)
    {
        foreach (var line in ex.ToString().Split('\n'))
            Write(LogLevel.Warn, "exception: " + line.TrimEnd('\r'));
    }

    public void TestEnd(TestResult r)
    {
        if (passed > PassedCap)
            Write(LogLevel.Diag, $"{passed - PassedCap} more checks passed");
        var result = r.Status switch
        {
            TestStatus.Passed => "passed",
            TestStatus.Warning => "warned",
            TestStatus.Skipped => "skipped",
            TestStatus.Failed => "failed",
            _ => r.Status.ToString().ToLowerInvariant(),
        };
        var why = r.Status is TestStatus.Passed ? string.Empty : $": {r.Message}";
        Write(r.Status == TestStatus.Failed ? LogLevel.Warn : LogLevel.Info,
            $"end {r.Test.Area} / {r.Test.Name}: {result} in {r.Duration.TotalMilliseconds:0} ms, {passed} check(s) passed, {failed} failed{why}");
    }

    public void RunEnd(IReadOnlyList<TestResult> results, TimeSpan duration)
    {
        Write(LogLevel.Info, $"run end: {SelfTestRunner.Summarize(results)}; tests spent {GilSpent:N0} gil on items; took {duration.TotalSeconds:0} s");
        foreach (var r in results.Where(r => r.Status is TestStatus.Failed or TestStatus.Warning))
            Write(r.Status == TestStatus.Failed ? LogLevel.Warn : LogLevel.Info,
                $"run end: {(r.Status == TestStatus.Failed ? "failed" : "warned")} {r.Test.Id}: {r.Message}");
        foreach (var line in SelfTestRunner.ResultsText(results).Split('\n'))
            if (line.TrimEnd('\r').Length > 0)
                Write(LogLevel.Info, "results: " + line.TrimEnd('\r'));
    }
}
