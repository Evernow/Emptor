using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Emptor.Planning;

/// <summary>Measured time for one kind of step during a trip.</summary>
public sealed record StepTally(int Count, double Seconds);

/// <summary>The trip's time estimate and, at the end, the actual time against it, per step kind. Pure.</summary>
public static class TimingReport
{
    /// <summary>Step kinds in route order; any others follow alphabetically.</summary>
    public static readonly string[] Order =
    {
        TimingLearner.WorldHop, "CrossRegionHop", TimingLearner.Teleport, TimingLearner.Aethernet, TimingLearner.Walk,
        TimingLearner.OpenBoard, TimingLearner.PerItemSearch, TimingLearner.PerPurchase, TimingLearner.BetweenLegs, "EndCommand",
    };

    public static string Start(double totalSeconds, IReadOnlyDictionary<string, double> parts)
    {
        var steps = Kinds(parts.Keys).Where(k => parts[k] > 0).Select(k => $"{k} {S(parts[k])}");
        return $"Time estimate: {S(totalSeconds)} ({string.Join(", ", steps)}).";
    }

    /// <summary>
    /// Actual against estimate, then each step kind as estimate/measured (samples).
    /// Steps nobody times (the trip back, mixed board trips) land in "unmeasured".
    /// </summary>
    public static string End(double actualSeconds, double estimateSeconds, IReadOnlyDictionary<string, double> estimate,
        IReadOnlyDictionary<string, StepTally> measured, int replans)
    {
        var diff = estimateSeconds > 0 ? (actualSeconds - estimateSeconds) / estimateSeconds : 0;
        var head = $"Time: took {S(actualSeconds)} against an estimate of {S(estimateSeconds)} ({diff:+0%;-0%;0%})"
                   + (replans > 0 ? $", {replans} re-plan(s) since the estimate" : string.Empty) + ".";
        var steps = new List<string>();
        foreach (var k in Kinds(estimate.Keys.Concat(measured.Keys)))
        {
            var est = estimate.TryGetValue(k, out var e) ? e : 0;
            var m = measured.TryGetValue(k, out var t) ? t : null;
            if (est <= 0 && m is null)
                continue;
            steps.Add(m is null ? $"{k} {S(est)}/-" : $"{k} {S(est)}/{S(m.Seconds)} ({m.Count})");
        }
        var unmeasured = actualSeconds - measured.Values.Sum(m => m.Seconds);
        if (steps.Count > 0)
            head += $" By step, estimate/measured: {string.Join(", ", steps)}; unmeasured {S(Math.Max(0, unmeasured))}.";
        return head;
    }

    private static IEnumerable<string> Kinds(IEnumerable<string> keys)
    {
        var set = keys.Distinct().ToList();
        return Order.Where(set.Contains).Concat(set.Where(k => !Order.Contains(k)).OrderBy(k => k, StringComparer.Ordinal));
    }

    private static string S(double seconds) => Math.Round(seconds).ToString("0", CultureInfo.InvariantCulture) + "s";
}
