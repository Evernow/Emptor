using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Emptor.Testing;

/// <summary>
/// The slow self-tests the user can leave out of "Run all allowed". A left-out test still shows, as
/// Skipped, and what rode along with it (the tour's checks and API buy) runs on its own instead.
/// </summary>
public static class LongTests
{
    public const string Tour = "In game/Visit every market board";
    public const string OtherWorld = "In game/Visit another world in this data centre and come back";
    public const string Trip = "Spends gil/Run a small two-item trip and return to the start";

    public const string OffReason = "turned off in Long tests";

    /// <summary>Measured in run f762b7 (2026-12-05); shown until a run saves its own time.</summary>
    public static readonly IReadOnlyDictionary<string, double> FallbackSeconds = new Dictionary<string, double>
    {
        [Tour] = 356, [OtherWorld] = 93, [Trip] = 90,
    };

    public static IEnumerable<string> Ids => FallbackSeconds.Keys;

    public static bool IsLong(string id) => FallbackSeconds.ContainsKey(id);

    /// <summary>"about 6 min", "about 90 s".</summary>
    public static string About(double seconds)
        => seconds >= 100 ? $"about {Math.Round(seconds / 60):0} min" : $"about {Math.Max(5, Math.Round(seconds / 5) * 5):0} s";

    public static double Seconds(string id, IReadOnlyDictionary<string, double>? measured)
        => measured is not null && measured.TryGetValue(id, out var s) && s > 0 ? s : FallbackSeconds.GetValueOrDefault(id);

    /// <summary>Whether a full run includes the market board tour (it needs moves, and not turned off).</summary>
    public static bool TourRuns(bool moves, ICollection<string> off) => moves && !off.Contains(Tour);

    /// <summary>The run list: turned-off long tests stay in it, but only to report themselves skipped.</summary>
    public static List<SelfTest> ForRun(IEnumerable<SelfTest> allowed, ICollection<string> off)
        => allowed.Select(t => off.Contains(t.Id) ? TurnedOff(t) : t).ToList();

    public static SelfTest TurnedOff(SelfTest t) => new()
    {
        Area = t.Area, Name = t.Name, Kind = t.Kind, Description = t.Description, Timeout = t.Timeout, Pure = t.Pure, AlsoMoves = t.AlsoMoves,
        Body = ctx =>
        {
            ctx.Skip(OffReason);
            return Task.CompletedTask;
        },
    };
}
