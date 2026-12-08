using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Testing;

/// <summary>
/// Which tests (and parts of tests) the user ticked in the Self-test tab. A selection is a set of leaf keys: a test's
/// id when it has no parts, "id#part" for each part of one that has them. Areas and tests are ticked through their leaves.
/// </summary>
public static class TestSelection
{
    public enum State { Off, Mixed, On }

    public const char PartSeparator = '#';

    public static string Key(SelfTest t, string part) => $"{t.Id}{PartSeparator}{part}";

    /// <summary>The leaf keys under a test: one per part, or the test itself.</summary>
    public static IEnumerable<string> Leaves(SelfTest t)
        => t.Parts.Count == 0 ? new[] { t.Id } : t.Parts.Select(p => Key(t, p));

    public static IEnumerable<string> Leaves(IEnumerable<SelfTest> tests) => tests.SelectMany(Leaves);

    /// <summary>All, some or none of these leaves are ticked.</summary>
    public static State Of(IEnumerable<string> leaves, ICollection<string> selected)
    {
        var all = true;
        var any = false;
        foreach (var l in leaves)
        {
            if (selected.Contains(l))
                any = true;
            else
                all = false;
        }
        return all && any ? State.On : any ? State.Mixed : State.Off;
    }

    public static State Of(SelfTest t, ICollection<string> selected) => Of(Leaves(t), selected);

    /// <summary>Ticks or unticks every leaf given (an area's, a test's, or one part's).</summary>
    public static void Set(ICollection<string> selected, IEnumerable<string> leaves, bool on)
    {
        foreach (var l in leaves.ToList())
        {
            selected.Remove(l);
            if (on)
                selected.Add(l);
        }
    }

    /// <summary>A click on a group's box: all ticked unticks them, otherwise (none or some) ticks all.</summary>
    public static void Click(ICollection<string> selected, IReadOnlyCollection<string> leaves)
        => Set(selected, leaves, Of(leaves, selected) != State.On);

    /// <summary>
    /// The run list for a selection, in registry order: each test with a ticked leaf, limited to its ticked parts
    /// (all of them ticked: the whole test).
    /// </summary>
    public static List<SelfTest> ForRun(IEnumerable<SelfTest> tests, ICollection<string> selected)
    {
        var run = new List<SelfTest>();
        foreach (var t in tests)
        {
            switch (Of(t, selected))
            {
                case State.On:
                    run.Add(t.WithParts(null));
                    break;
                case State.Mixed:
                    run.Add(t.WithParts(t.Parts.Where(p => selected.Contains(Key(t, p))).ToHashSet()));
                    break;
            }
        }
        return run;
    }

    /// <summary>A selected run under the opt-ins: a test they don't allow stays in the list, reporting what it needs.</summary>
    public static List<SelfTest> Gated(IEnumerable<SelfTest> run, bool moves, bool spend)
        => run.Select(t => t.AllowedBy(moves, spend)
                ? t
                : t.SkippedFor((t.Kind == TestKind.MovesCharacter || t.AlsoMoves) && !moves
                    ? "needs \"Allow tests that move my character\""
                    : "needs \"Allow tests that buy\""))
            .ToList();

    /// <summary>
    /// The leaves of what failed or warned: the parts a test named as having a problem, else the whole test
    /// (all its leaves, or only those it ran when the run picked parts).
    /// </summary>
    public static HashSet<string> Failed(IEnumerable<TestResult> results)
    {
        var keys = new HashSet<string>();
        foreach (var r in results.Where(r => r.Status is TestStatus.Failed or TestStatus.Warning))
        {
            var known = r.FailedParts.Where(r.Test.Parts.Contains).ToList();
            if (known.Count > 0)
                keys.UnionWith(known.Select(p => Key(r.Test, p)));
            else if (r.Test.RunParts is { } ran && r.Test.Parts.Count > 0)
                keys.UnionWith(r.Test.Parts.Where(ran.Contains).Select(p => Key(r.Test, p)));
            else
                keys.UnionWith(Leaves(r.Test));
        }
        return keys;
    }

    /// <summary>The run's start line: what was ticked, as test ids and "id#part".</summary>
    public static string Describe(IEnumerable<SelfTest> run)
        => string.Join(", ", run.Select(t => t.RunParts is { } parts ? $"{t.Id} [{string.Join(", ", t.Parts.Where(parts.Contains))}]" : t.Id));
}
