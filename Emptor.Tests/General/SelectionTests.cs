using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>"Choose tests" and "Run selected" against the real test list's shape, and a run stopped mid-test.</summary>
internal static class SelectionTests
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Selection", "Run selected runs exactly the ticked tests and parts", ctx =>
        {
            var rng = new Random(5113);
            var registry = GameSelfTests.Everything().ToList();
            ctx.Check(registry.Any(t => t.Parts.Count > 1), "the test list has a test with parts (the tour's cities)");
            for (var c = 0; c < 300; c++)
            {
                var ran = new List<string>();
                var stubs = Stubs(registry, ran);
                var selected = RandomSelection(stubs, rng);
                bool moves = rng.Next(2) == 0, spend = rng.Next(2) == 0;
                var run = TestSelection.Gated(TestSelection.ForRun(stubs, selected), moves, spend);
                var results = Run(run, null);

                var ticked = stubs.Where(t => TestSelection.Leaves(t).Any(selected.Contains)).ToList();
                ctx.Check(results.Select(r => r.Test.Id).SequenceEqual(ticked.Select(t => t.Id)),
                    $"case {c}: the run lists every test with a ticked box, in list order, and nothing else");
                var expected = ticked.Where(t => t.AllowedBy(moves, spend))
                    .SelectMany(t => TestSelection.Leaves(t).Where(selected.Contains)).OrderBy(k => k, StringComparer.Ordinal).ToList();
                var got = ran.OrderBy(k => k, StringComparer.Ordinal).ToList();
                ctx.Check(got.SequenceEqual(expected),
                    $"case {c} (moves {moves}, buys {spend}): ran {TestContext.Names(got.Except(expected))} not ticked or not allowed; "
                    + $"missed {TestContext.Names(expected.Except(got))}");
                foreach (var r in results.Where(r => !r.Test.AllowedBy(moves, spend)))
                    ctx.Check(r.Status == TestStatus.Skipped && r.Message.StartsWith("needs ", StringComparison.Ordinal),
                        $"case {c}: {r.Test.Id} is ticked but not allowed, and reported {r.Status}: {r.Message}");
            }
        }, "300 random selections over the real test list (its ids, kinds and parts) with random opt-ins, run through \"Run selected\"'s "
           + "own path on stub bodies: exactly the ticked tests and parts run, unticked ones never appear, and a ticked test the opt-ins "
           + "don't allow is listed as skipped with what it needs.");

        yield return GeneralTests.T("Selection", "Every box shows whether all, some or none of what it holds is ticked", ctx =>
        {
            var rng = new Random(5227);
            var tests = GameSelfTests.Everything().ToList();
            var areas = tests.GroupBy(t => t.Area).Select(g => TestSelection.Leaves(g).ToList()).ToList();
            var groups = areas.Concat(tests.Select(t => TestSelection.Leaves(t).ToList()))
                .Concat(TestSelection.Leaves(tests).Select(l => new List<string> { l })).ToList();
            var all = TestSelection.Leaves(tests).ToHashSet();
            var selected = new List<string>();
            for (var step = 0; step < 4000; step++)
            {
                var g = groups[rng.Next(groups.Count)];
                var before = TestSelection.Of(g, selected);
                var others = selected.Where(l => !g.Contains(l)).ToHashSet();
                TestSelection.Click(selected, g);
                var after = TestSelection.Of(g, selected);
                ctx.Check(after == (before == TestSelection.State.On ? TestSelection.State.Off : TestSelection.State.On),
                    $"step {step}: a click on a box that was {before} left it {after}");
                ctx.Check(selected.Where(l => !g.Contains(l)).ToHashSet().SetEquals(others), $"step {step}: a click changed boxes outside its group");
                ctx.Check(selected.Count == selected.Distinct().Count() && selected.All(all.Contains), $"step {step}: duplicate or unknown ticks");
                foreach (var grp in groups.Where(_ => rng.Next(8) == 0))
                {
                    var n = grp.Count(selected.Contains);
                    var want = n == 0 ? TestSelection.State.Off : n == grp.Count ? TestSelection.State.On : TestSelection.State.Mixed;
                    ctx.Equal(want, TestSelection.Of(grp, selected), $"step {step}: a box with {n} of {grp.Count} ticked");
                }
            }
        }, "4,000 random clicks on area, test and part boxes over the real test list: a click ticks all of a partly or un-ticked group "
           + "and unticks a fully ticked one, touches nothing outside it, and every box reads ticked, partly or unticked from what it holds.");

        yield return GeneralTests.T("Selection", "Select failed from last run re-runs exactly what had a problem", ctx =>
        {
            var rng = new Random(5303);
            var registry = GameSelfTests.Everything().ToList();
            for (var c = 0; c < 300; c++)
            {
                // Each leaf has a fate: pass, warn or fail. A test with parts names its bad parts.
                var fate = TestSelection.Leaves(registry).ToDictionary(l => l, _ => rng.Next(6) switch { 0 => 2, 1 => 1, _ => 0 });
                var ran = new List<string>();
                var stubs = Stubs(registry, ran, fate);
                var first = Run(TestSelection.ForRun(stubs, RandomSelection(stubs, rng)), null);
                var bad = first.SelectMany(r => r.Test.Parts.Count == 0
                        ? new[] { r.Test.Id }.Where(fate.ContainsKey)
                        : r.Test.Parts.Where(p => r.Test.RunParts?.Contains(p) != false).Select(p => TestSelection.Key(r.Test, p)))
                    .Where(k => fate[k] > 0).ToHashSet();

                ran.Clear();
                var again = Run(TestSelection.ForRun(stubs, TestSelection.Failed(first)), null);
                ctx.Check(ran.ToHashSet().SetEquals(bad),
                    $"case {c}: re-ran {TestContext.Names(ran.Except(bad))} that had no problem; missed {TestContext.Names(bad.Except(ran))}");
                ctx.Check(again.All(r => first.Any(f => f.Test.Id == r.Test.Id && f.Status is TestStatus.Failed or TestStatus.Warning)),
                    $"case {c}: re-ran a test that passed or was skipped");
            }
        }, "300 runs of random selections over the real test list, each part or test passing, warning or failing at random: "
           + "\"Select failed from last run\" then runs exactly the tests and parts that failed or warned, nothing that passed.");

        yield return GeneralTests.T("Selection", "Stopping a run cancels the running test and what it started", ctx =>
        {
            var savedWait = SelfTestRunner.StopWait;
            try
            {
                SelfTestRunner.StopWait = TimeSpan.FromMilliseconds(300);
                var rng = new Random(5417);
                int stuck = 0, timedOut = 0;
                for (var c = 0; c < 120; c++)
                {
                    var work = new FakeWork(rng);
                    var before = work.Start(rng.Next(3)); // already running when the run started: not the test's
                    var timeoutCase = c % 6 == 0;
                    var stopAt = rng.Next(4);
                    var started = new List<string>();
                    var tests = Enumerable.Range(0, 5).Select(i => new SelfTest
                    {
                        Area = "Stub", Name = $"t{i}", Pure = true,
                        Timeout = timeoutCase && i == stopAt ? TimeSpan.FromMilliseconds(60) : TimeSpan.FromSeconds(30),
                        Body = async t =>
                        {
                            if (i != stopAt)
                                return;
                            started.AddRange(work.Start(1 + rng.Next(3)));
                            switch (rng.Next(3))
                            {
                                case 0: await Task.Delay(Timeout.Infinite, t.Token); break;
                                case 1: await Task.Delay(Timeout.Infinite, CancellationToken.None); break; // ignores the stop
                                default:
                                    try { await Task.Delay(Timeout.Infinite, t.Token); }
                                    catch (OperationCanceledException) { throw new TestFailedException("wait aborted"); }
                                    break;
                            }
                        },
                    }).ToList();
                    var runner = new SelfTestRunner { Work = work };
                    var run = runner.RunAsync(tests);
                    if (!timeoutCase)
                    {
                        SpinWait.SpinUntil(() => started.Count > 0, 5000);
                        runner.Cancel();
                    }
                    ctx.Check(run.Wait(TimeSpan.FromSeconds(5)), $"case {c}: the run didn't end within 5 s of the stop");
                    var results = runner.Results;
                    var r = results[stopAt];
                    if (timeoutCase)
                    {
                        timedOut++;
                        // Its own message is fine (a test may turn the timeout into a failure of its own); never "Cancelled".
                        ctx.Check(r.Status == TestStatus.Failed,
                            $"case {c}: a test that ran out of time without a stop reported {r.Status}: {r.Message}");
                        continue;
                    }
                    ctx.Check(r.Status == TestStatus.Skipped && r.Message == "Cancelled.", $"case {c}: the stopped test reported {r.Status}: {r.Message}");
                    ctx.Check(results.Skip(stopAt + 1).All(x => x.Status == TestStatus.Skipped && x.Message == "Cancelled."), $"case {c}: a later test ran");
                    ctx.Check(started.All(work.Cancelled.Contains), $"case {c}: left running: {TestContext.Names(started.Except(work.Cancelled))}");
                    ctx.Check(!before.Any(work.Cancelled.Contains), $"case {c}: cancelled work the test didn't start");
                    if (work.NeverStops)
                        stuck++;
                    var note = work.NeverStops ? "still running" : $"cancelled {started.Count} order(s)/trip(s)";
                    ctx.Check(r.Notes.Any(n => n.Contains(note, StringComparison.Ordinal)), $"case {c}: no note saying \"{note}\" ({string.Join("; ", r.Notes)})");
                }
                ctx.Check(stuck > 5 && timedOut > 5, $"both edges exercised: {stuck} never went idle, {timedOut} timed out");
            }
            finally
            {
                SelfTestRunner.StopWait = savedWait;
            }
        }, "120 runs stopped while a test waits (on its token, ignoring it, or turning the stop into a failure) after starting orders "
           + "or trips: the test reads Cancelled, never Timed out or Failed, the rest don't run, exactly what it started is cancelled "
           + "(nothing that was already running), and the note says whether all of it ended. A test running out of time unstopped still "
           + "fails.");
    }

    /// <summary>The registry's tests with bodies that record each part (or test) they run, and fail or warn per <paramref name="fate"/>.</summary>
    private static List<SelfTest> Stubs(List<SelfTest> registry, List<string> ran, Dictionary<string, int>? fate = null)
        => registry.Select(t => new SelfTest
        {
            Area = t.Area, Name = t.Name, Kind = t.Kind, AlsoMoves = t.AlsoMoves, Parts = t.Parts, Pure = true,
            Body = ctx =>
            {
                var worst = 0;
                foreach (var leaf in t.Parts.Count == 0 ? new[] { (Key: t.Id, Part: (string?)null) } : t.Parts.Select(p => (Key: TestSelection.Key(t, p), Part: (string?)p)))
                {
                    if (leaf.Part is { } part && !ctx.RunsPart(part))
                        continue;
                    lock (ran)
                        ran.Add(leaf.Key);
                    var f = fate?.GetValueOrDefault(leaf.Key) ?? 0;
                    if (f > 0 && leaf.Part is { } bad)
                        ctx.PartFailed(bad);
                    worst = Math.Max(worst, f);
                }
                if (worst == 2)
                    throw new TestFailedException("stub failure");
                if (worst == 1)
                    ctx.Warn("stub warning");
                return Task.CompletedTask;
            },
        }).ToList();

    private static List<string> RandomSelection(List<SelfTest> tests, Random rng)
    {
        var density = rng.NextDouble();
        var selected = TestSelection.Leaves(tests).Where(_ => rng.NextDouble() < density * density).ToList();
        // Sometimes whole tests or areas, as the boxes tick them.
        if (rng.Next(3) == 0)
            foreach (var t in tests.Where(_ => rng.Next(10) == 0))
                TestSelection.Set(selected, TestSelection.Leaves(t), true);
        return selected;
    }

    private static IReadOnlyList<TestResult> Run(List<SelfTest> run, ISelfTestWork? work)
    {
        var runner = new SelfTestRunner { Work = work };
        runner.RunAsync(run).GetAwaiter().GetResult();
        return runner.Results;
    }

    /// <summary>Orders and trips by id; a cancelled one ends a few reads later, or never (then the stop gives up). Others run on.</summary>
    private sealed class FakeWork(Random rng) : ISelfTestWork
    {
        private readonly Dictionary<string, int> open = new();
        private int next;

        public bool NeverStops { get; } = rng.Next(5) == 0;
        public HashSet<string> Cancelled { get; } = new();

        public List<string> Start(int n)
        {
            lock (open)
                return Enumerable.Range(0, n).Select(_ => { var id = $"w{next++}"; open[id] = -1; return id; }).ToList();
        }

        public Task<IReadOnlyCollection<string>> Open()
        {
            lock (open)
            {
                foreach (var id in open.Keys.ToList())
                    if (open[id] > 0 && open[id] != int.MaxValue && --open[id] == 0)
                        open.Remove(id);
                return Task.FromResult<IReadOnlyCollection<string>>(open.Keys.ToList());
            }
        }

        public Task Cancel(IReadOnlyCollection<string> ids)
        {
            lock (open)
                foreach (var id in ids.Where(open.ContainsKey))
                {
                    Cancelled.Add(id);
                    open[id] = NeverStops ? int.MaxValue : 1 + rng.Next(3);
                }
            return Task.CompletedTask;
        }
    }
}
