using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Planning;

/// <summary>
/// Rolling samples of how long each step of a real run took. Once a step has
/// enough samples its median replaces the default in the estimate. Pure.
/// </summary>
public static class TimingLearner
{
    public const int Keep = 50;
    public const int MinSamples = 5;

    /// <summary>Longer than this is a stall or an AFK, not a timing. The slowest real step, a cross-region hop, takes about 90 s.</summary>
    public const double MaxSampleSeconds = 180;

    /// <summary>A sample the store keeps: positive and no longer than <see cref="MaxSampleSeconds"/>.</summary>
    public static bool Valid(double seconds) => seconds > 0 && seconds <= MaxSampleSeconds;

    public const string WorldHop = "WorldHop";
    public const string Teleport = "Teleport";
    public const string Aethernet = "Aethernet";
    public const string Walk = "Walk";
    public const string OpenBoard = "OpenBoard";
    public const string PerItemSearch = "PerItemSearch";
    public const string PerPurchase = "PerPurchase";
    public const string BetweenLegs = "BetweenLegs";

    public static void Add(Dictionary<string, List<double>> store, string phase, double seconds)
    {
        seconds = Math.Round(seconds, 2);
        if (!Valid(seconds))
            return;
        if (!store.TryGetValue(phase, out var list))
            store[phase] = list = new List<double>();
        list.Add(seconds);
        if (list.Count > Keep)
            list.RemoveRange(0, list.Count - Keep);
    }

    /// <summary>Drop stored samples a stricter cap no longer allows. Returns how many went.</summary>
    public static int Prune(Dictionary<string, List<double>> store)
    {
        var removed = 0;
        foreach (var list in store.Values)
            if (list is not null)
                removed += list.RemoveAll(s => !Valid(s));
        foreach (var k in store.Where(kv => kv.Value is null || kv.Value.Count == 0).Select(kv => kv.Key).ToList())
            store.Remove(k);
        return removed;
    }

    public static double? Median(IReadOnlyList<double>? samples)
    {
        if (samples is null || samples.Count == 0)
            return null;
        var s = samples.OrderBy(x => x).ToList();
        var mid = s.Count / 2;
        return s.Count % 2 == 1 ? s[mid] : (s[mid - 1] + s[mid]) / 2;
    }

    /// <summary>The defaults with every step that has <see cref="MinSamples"/> samples replaced by its median.</summary>
    public static EstimatorTimings Apply(EstimatorTimings defaults, IReadOnlyDictionary<string, List<double>> store,
        out List<string> learned)
    {
        var t = defaults.Clone();
        learned = new List<string>();
        foreach (var (phase, samples) in store)
        {
            if (samples is null || samples.Count < MinSamples || Median(samples) is not { } m)
                continue;
            switch (phase)
            {
                case WorldHop: t.WorldHop = m; break;
                case Teleport: t.Teleport = m; break;
                case Aethernet: t.Aethernet = m; break;
                case Walk: t.Walk = m; break;
                case OpenBoard: t.OpenBoard = m; break;
                case PerItemSearch: t.PerItemSearch = m; break;
                case PerPurchase: t.PerPurchase = m; break;
                case BetweenLegs: t.BetweenLegs = m; break;
                default: continue;
            }
            learned.Add(phase);
        }
        learned.Sort(StringComparer.Ordinal);
        return t;
    }
}
