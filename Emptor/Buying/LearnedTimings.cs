using System;
using System.Collections.Generic;
using Emptor.Logging;
using Emptor.Planning;

namespace Emptor.Buying;

/// <summary>Stores step timings from real runs in the config and builds the estimate's timings from them.</summary>
internal static class LearnedTimings
{
    private static Dictionary<string, StepTally>? tally;

    /// <summary>Start summing this trip's measured steps (see <see cref="EndTally"/>).</summary>
    public static void BeginTally() => tally = new Dictionary<string, StepTally>();

    public static Dictionary<string, StepTally> EndTally()
    {
        var t = tally ?? new Dictionary<string, StepTally>();
        tally = null;
        return t;
    }

    public static void Record(string phase, TimeSpan took)
    {
        try
        {
            var cfg = Plugin.Instance.Configuration;
            var s = took.TotalSeconds;
            if (tally is not null && TimingLearner.Valid(s))
                tally[phase] = tally.TryGetValue(phase, out var old) ? old with { Count = old.Count + 1, Seconds = old.Seconds + s } : new StepTally(1, s);
            TimingLearner.Add(cfg.LearnedSeconds, phase, s);
            cfg.LearnedSeconds.TryGetValue(phase, out var samples);
            EmptorLog.Diag(!TimingLearner.Valid(s)
                ? $"Learned timing: {phase} {s:0.0}s ignored (outside 0-{TimingLearner.MaxSampleSeconds:0}s)"
                : $"Learned timing: {phase} {s:0.0}s; median {TimingLearner.Median(samples):0.0}s over {samples?.Count ?? 0} sample(s)"
                  + (samples is null || samples.Count < TimingLearner.MinSamples ? $" (used from {TimingLearner.MinSamples})" : string.Empty));
            cfg.Save();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Saving a learned timing failed.");
        }
    }

    public static EstimatorTimings Current(out List<string> learned)
        => TimingLearner.Apply(new EstimatorTimings(), Plugin.Instance.Configuration.LearnedSeconds, out learned);

    public static EstimatorTimings Current() => Current(out _);
}
