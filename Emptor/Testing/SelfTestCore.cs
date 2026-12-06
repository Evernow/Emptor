using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// The self-test framework itself is game-free, so the pure test sets (planner,
// parser, region rules) run anywhere. Game-facing tests live in GameSelfTests.
namespace Emptor.Testing;

/// <summary>What a test touches — the UI gates the riskier kinds behind explicit opt-ins.</summary>
public enum TestKind
{
    /// <summary>Pure logic or read-only game data. Always safe.</summary>
    Offline = 0,

    /// <summary>Calls Universalis over the internet.</summary>
    Online = 1,

    /// <summary>Walks / teleports / world-travels the character, buys nothing.</summary>
    MovesCharacter = 2,

    /// <summary>Buys from the market board (small, capped amounts).</summary>
    SpendsGil = 3,
}

public enum TestStatus
{
    NotRun = 0,
    Running,
    Passed,
    Warning,
    Skipped,
    Failed,
}

public sealed class SelfTest
{
    public required string Area { get; init; }
    public required string Name { get; init; }
    public TestKind Kind { get; init; } = TestKind.Offline;
    public string Description { get; init; } = string.Empty;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Pure logic: no game, no network.</summary>
    public bool Pure { get; init; }

    /// <summary>A buying test that also travels: runs only when moving is allowed too.</summary>
    public bool AlsoMoves { get; init; }

    /// <summary>Whether the opt-ins let this test run.</summary>
    public bool AllowedBy(bool moves, bool spend) => Kind switch
    {
        TestKind.MovesCharacter => moves,
        TestKind.SpendsGil => spend && (!AlsoMoves || moves),
        _ => true,
    };
    public required Func<TestContext, Task> Body { get; init; }

    public string Id => $"{Area}/{Name}";
}

public sealed class TestFailedException(string message) : Exception(message);

public sealed class TestSkippedException(string message) : Exception(message);

/// <summary>Handed to every test: assertions, notes, cancellation.</summary>
public sealed class TestContext
{
    private readonly List<string> notes;
    private readonly TestLogger? log;

    public TestContext(CancellationToken token, List<string> notes, TestLogger? log = null)
    {
        Token = token;
        this.notes = notes;
        this.log = log;
    }

    public CancellationToken Token { get; }

    /// <summary>Set by <see cref="Warn"/>: the test passes, but with a caveat worth reading.</summary>
    public string? Warning { get; private set; }

    public void Note(string text)
    {
        notes.Add(text);
        log?.Note(text);
    }

    public void Warn(string text)
    {
        Warning = Warning is null ? text : Warning + " " + text;
        notes.Add("warning: " + text);
        log?.Warning(text);
    }

    public void Check(bool condition, string message)
    {
        if (!condition)
        {
            log?.Fail(message);
            throw new TestFailedException(message);
        }
        log?.Pass($"check \"{message}\"");
    }

    public void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            var message = $"{what}: expected {Show(expected)}, got {Show(actual)}.";
            log?.Fail(message);
            throw new TestFailedException(message);
        }
        log?.Pass($"{what} = {Show(actual)}");
    }

    public void Skip(string reason)
    {
        log?.Skip(reason);
        throw new TestSkippedException(reason);
    }

    /// <summary>A step for the log file only (kept out of the results text).</summary>
    public void Detail(string text) => log?.Detail(text);

    /// <summary>Gil a test spent on items, for the run's total in the log.</summary>
    public void Spent(long gil) => log?.Spent(gil);

    /// <summary>Poll <paramref name="condition"/> until true or the timeout passes.</summary>
    public async Task<bool> WaitUntil(Func<Task<bool>> condition, TimeSpan timeout, TimeSpan? every = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Token.ThrowIfCancellationRequested();
            if (await condition().ConfigureAwait(false))
                return true;
            await Task.Delay(every ?? TimeSpan.FromMilliseconds(250), Token).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>A list for a check message: "none" when empty.</summary>
    public static string Names<T>(IEnumerable<T> names, string separator = ", ")
    {
        var s = string.Join(separator, names);
        return s.Length == 0 ? "none" : s;
    }

    private static string Show<T>(T v) => v is null ? "null" : v is string s ? $"\"{s}\"" : v.ToString() ?? "?";
}

public sealed class TestResult
{
    public required SelfTest Test { get; init; }
    public TestStatus Status { get; set; } = TestStatus.NotRun;
    public string Message { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public List<string> Notes { get; } = new();
}

/// <summary>Runs tests one at a time, in order, recording results as it goes.</summary>
public sealed class SelfTestRunner
{
    private readonly object gate = new();
    private CancellationTokenSource? cts;
    private List<TestResult> results = new();

    public bool IsRunning { get; private set; }

    public IReadOnlyList<TestResult> Results
    {
        get { lock (gate) return results.ToList(); }
    }

    public TestResult? Current { get; private set; }

    /// <summary>The latest run's id (the log's "selftest abc123"); lets one test reuse another's result in the same run.</summary>
    public static string? CurrentRunId { get; private set; }

    public void Cancel() => cts?.Cancel();

    /// <summary>Where run, test and check lines go (the log file's queue). Null: nowhere.</summary>
    public Action<Emptor.Logging.LogLevel, string>? LogSink { get; set; }

    public static async Task RunOne(TestResult r, CancellationToken token, TestLogger? log = null)
    {
        var sw = Stopwatch.StartNew();
        r.Status = TestStatus.Running;
        r.Notes.Clear();
        log?.TestStart(r.Test);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(r.Test.Timeout);
        var ctx = new TestContext(timeout.Token, r.Notes, log);
        try
        {
            var task = r.Test.Body(ctx);
            var done = await Task.WhenAny(task, Task.Delay(r.Test.Timeout + TimeSpan.FromSeconds(1), token)).ConfigureAwait(false);
            if (done != task)
                throw new TestFailedException($"Timed out after {r.Test.Timeout.TotalSeconds:0}s.");
            await task.ConfigureAwait(false);
            r.Status = ctx.Warning is null ? TestStatus.Passed : TestStatus.Warning;
            r.Message = ctx.Warning ?? "OK";
        }
        catch (TestSkippedException ex)
        {
            r.Status = TestStatus.Skipped;
            r.Message = ex.Message;
        }
        catch (TestFailedException ex)
        {
            r.Status = TestStatus.Failed;
            r.Message = ex.Message;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            r.Status = TestStatus.Skipped;
            r.Message = "Cancelled.";
        }
        catch (OperationCanceledException)
        {
            r.Status = TestStatus.Failed;
            r.Message = $"Timed out after {r.Test.Timeout.TotalSeconds:0}s.";
        }
        catch (Exception ex)
        {
            r.Status = TestStatus.Failed;
            r.Message = $"{ex.GetType().Name}: {ex.Message}";
            log?.Exception(ex);
        }
        r.Duration = sw.Elapsed;
        log?.TestEnd(r);
    }

    /// <summary>
    /// Run the given tests. Returns immediately if already running. <paramref name="origin"/>
    /// (which button) and <paramref name="context"/> (opt-ins, world) go into the run's start line.
    /// </summary>
    public Task RunAsync(IEnumerable<SelfTest> tests, string origin = "", string context = "")
    {
        lock (gate)
        {
            if (IsRunning)
                return Task.CompletedTask;
            IsRunning = true;
            results = tests.Select(t => new TestResult { Test = t }).ToList();
            cts = new CancellationTokenSource();
        }

        var token = cts.Token;
        var list = Results;
        CurrentRunId = TestLogger.NewRunId();
        var log = LogSink is { } sink ? new TestLogger(CurrentRunId, sink) : null;
        log?.RunStart(string.Join("; ", new[] { origin, context, $"{list.Count} test(s) queued" }.Where(s => s.Length > 0)));
        var started = Stopwatch.StartNew();
        return Task.Run(async () =>
        {
            try
            {
                foreach (var r in list)
                {
                    if (token.IsCancellationRequested)
                    {
                        r.Status = TestStatus.Skipped;
                        r.Message = "Cancelled.";
                        continue;
                    }
                    Current = r;
                    await RunOne(r, token, log).ConfigureAwait(false);
                }
            }
            finally
            {
                Current = null;
                IsRunning = false;
                log?.RunEnd(list, started.Elapsed);
            }
        });
    }

    /// <summary>The "Copy results" text.</summary>
    public static string ResultsText(IReadOnlyList<TestResult> results)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"Emptor self-test v{typeof(SelfTestRunner).Assembly.GetName().Version}: {Summarize(results)}").Append('\n');
        foreach (var r in results)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{r.Status}] {r.Test.Id}");
            if (r.Status != TestStatus.Passed) sb.Append(" - ").Append(r.Message);
            if (r.Notes.Count > 0) sb.Append(" (").Append(string.Join("; ", r.Notes.ToArray())).Append(')');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>One-line summary, e.g. "41 passed, 2 warnings, 3 skipped, 1 failed".</summary>
    public static string Summarize(IEnumerable<TestResult> rs)
    {
        var list = rs.ToList();
        var parts = new List<string>();
        void Add(TestStatus s, string word)
        {
            var n = list.Count(r => r.Status == s);
            if (n > 0) parts.Add($"{n} {word}");
        }
        Add(TestStatus.Passed, "passed");
        Add(TestStatus.Warning, "warnings");
        Add(TestStatus.Skipped, "skipped");
        Add(TestStatus.Failed, "failed");
        Add(TestStatus.NotRun, "not run");
        return parts.Count == 0 ? "no tests" : string.Join(", ", parts);
    }
}
