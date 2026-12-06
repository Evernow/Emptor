using System.Diagnostics;
using System.Reflection;
using System.Xml.Linq;
using Emptor.Testing;
using Emptor.Tests;

// Runs every offline test: the plugin's pure self-tests (the Self-test tab's own list) and the general tests in
// this project. Usage: Emptor.Tests [--junit results.xml] [--filter text]
string? junit = null, filter = null;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--junit")
        junit = args[i + 1];
    else if (args[i] == "--filter")
        filter = args[i + 1];
}

var emptor = typeof(PureSelfTests).Assembly;
var dalamud = typeof(Dalamud.Plugin.IDalamudPlugin).Assembly;
Console.WriteLine($"Emptor.dll: {emptor.Location}");
Console.WriteLine($"  version {emptor.GetName().Version}, built {BuildTime(emptor)}");
Console.WriteLine($"Dalamud.dll: {dalamud.Location}");
Console.WriteLine($"  version {dalamud.GetName().Version} ({FileVersionInfo.GetVersionInfo(dalamud.Location).ProductVersion})");

var tests = PureSelfTests.All().Select(t => (Suite: "Pure self-tests", Test: t))
    .Concat(GeneralTests.All().Select(t => (Suite: "General tests", Test: t)))
    .Where(x => filter is null || x.Test.Id.Contains(filter, StringComparison.OrdinalIgnoreCase))
    .ToList();

var results = new List<(string Suite, TestResult Result)>();
using (var sink = LogSinkGuard.Start())
{
    foreach (var (suite, test) in tests)
    {
        var r = new TestResult { Test = test };
        await SelfTestRunner.RunOne(r, CancellationToken.None);
        results.Add((suite, r));
        var mark = r.Status switch
        {
            TestStatus.Passed => "PASS",
            TestStatus.Warning => "WARN",
            TestStatus.Skipped => "SKIP",
            _ => "FAIL",
        };
        if (r.Status != TestStatus.Passed)
            Console.WriteLine($"{mark} {test.Id}: {r.Message}");
    }

    // The guard test runs last: it judges every test above.
    if (filter is null || LogSinkGuard.TestId.Contains(filter, StringComparison.OrdinalIgnoreCase))
    {
        var guard = new TestResult { Test = sink.Test() };
        await SelfTestRunner.RunOne(guard, CancellationToken.None);
        results.Add(("General tests", guard));
        if (guard.Status != TestStatus.Passed)
            Console.WriteLine($"FAIL {guard.Test.Id}: {guard.Message}");
    }
}

var failed = results.Count(r => r.Result.Status == TestStatus.Failed);
var skipped = results.Count(r => r.Result.Status == TestStatus.Skipped);
Console.WriteLine($"{results.Count} tests: {results.Count - failed - skipped} passed, {skipped} skipped, {failed} failed");

if (junit is not null)
{
    var suites = results.GroupBy(r => r.Suite).Select(g => new XElement("testsuite",
        new XAttribute("name", g.Key),
        new XAttribute("tests", g.Count()),
        new XAttribute("failures", g.Count(r => r.Result.Status == TestStatus.Failed)),
        new XAttribute("skipped", g.Count(r => r.Result.Status == TestStatus.Skipped)),
        new XAttribute("time", g.Sum(r => r.Result.Duration.TotalSeconds).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)),
        g.Select(r => new XElement("testcase",
            new XAttribute("classname", r.Result.Test.Area),
            new XAttribute("name", r.Result.Test.Name),
            new XAttribute("time", r.Result.Duration.TotalSeconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)),
            r.Result.Status switch
            {
                TestStatus.Failed => new XElement("failure", new XAttribute("message", r.Result.Message), string.Join("\n", r.Result.Notes)),
                TestStatus.Skipped => new XElement("skipped", new XAttribute("message", r.Result.Message)),
                _ => null,
            }))));
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(junit))!);
    new XDocument(new XElement("testsuites", suites)).Save(junit);
}

var summaryFile = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
if (!string.IsNullOrEmpty(summaryFile))
{
    var lines = new List<string>
    {
        $"### Offline tests on Dalamud {FileVersionInfo.GetVersionInfo(dalamud.Location).ProductVersion}",
        $"{results.Count} tests: {results.Count - failed - skipped} passed, {skipped} skipped, **{failed} failed**",
    };
    lines.AddRange(results.Where(r => r.Result.Status == TestStatus.Failed).Take(40)
        .Select(r => $"- FAIL {r.Result.Test.Id}: {r.Result.Message.Replace("|", "\\|")}"));
    lines.Add("");
    File.AppendAllLines(summaryFile, lines);
}

return failed == 0 ? 0 : 1;

static string BuildTime(Assembly a)
    => a.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "BuildTime")?.Value ?? "unknown";
