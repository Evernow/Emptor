using System;
using System.Collections.Generic;

// Everything under Emptor.Planning is pure logic: no Dalamud, no game state, no
// network. The trip planner, the list parser and the region rules can therefore
// be exercised by the built-in self-tests with synthetic data, and by any caller
// with no character logged in.
namespace Emptor.Planning;

/// <summary>Which listings an item may be filled from.</summary>
public enum PlanQuality
{
    Either = 0,
    NqOnly = 1,
    HqOnly = 2,
}

/// <summary>Mirror of <c>Buying.OvershootPolicy</c> (kept separate so this namespace stays game-free).</summary>
public enum PlanOvershoot
{
    Allow = 0,
    Skip = 1,
    Limit = 2,
}

/// <summary>Built-in hop-cost presets.</summary>
public enum TripPreset
{
    /// <summary>Hop freely; only stays put when a world saves almost nothing.</summary>
    Cheapest = 0,

    /// <summary>The default: hop when it saves a meaningful amount of gil.</summary>
    Balanced = 1,

    /// <summary>Prefer one or two stops even if that costs more gil.</summary>
    FewestStops = 2,

    /// <summary>Never leave the current world (still useful for the plan view).</summary>
    StayHere = 3,

    /// <summary>Use the hop costs / stop limit given explicitly.</summary>
    Custom = 4,
}

/// <summary>How confident the planner is that a planned listing is still there.</summary>
public enum ListingConfidence
{
    Fresh = 0,
    Aging = 1,
    Old = 2,
}

/// <summary>A world as the planner sees it.</summary>
public sealed record PlanWorld(uint Id, string Name, string Datacenter, string Region);

/// <summary>One market listing on one world (from Universalis, or read live in game).</summary>
public sealed record MarketListing(
    uint ItemId,
    uint WorldId,
    long UnitPrice,
    int Quantity,
    bool Hq,
    long LastReviewUnixMs,
    string? ListingId = null);

/// <summary>One shopping-list line the planner must fill.</summary>
public sealed class PlanItem
{
    public uint ItemId { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>Units to buy (already net of anything the player owns).</summary>
    public int Quantity { get; set; }

    public PlanQuality Quality { get; set; } = PlanQuality.Either;

    /// <summary>The user's own ceiling (pre-tax gil per unit). 0 = no ceiling.</summary>
    public long MaxUnitPrice { get; set; }

    public PlanOvershoot Overshoot { get; set; } = PlanOvershoot.Allow;
    public int OvershootLimitPercent { get; set; } = 25;

    /// <summary>Only buy this item on this world (id). 0 = anywhere.</summary>
    public uint PinnedWorldId { get; set; }

    /// <summary>Sales per day (Universalis), used to age listings faster for fast sellers. Optional.</summary>
    public double? SaleVelocity { get; set; }

    public PlanItem Clone() => (PlanItem)MemberwiseClone();
}

/// <summary>Knobs for one planning run.</summary>
public sealed class PlannerOptions
{
    /// <summary>Gil a hop to another world in the same region is "worth" (it must save more than this).</summary>
    public long HopCostSameRegion { get; set; } = 500;

    /// <summary>Gil a hop into a different region is "worth".</summary>
    public long HopCostCrossRegion { get; set; } = 8_000;

    /// <summary>
    /// Safety cap on worlds to visit besides the one you start on. Not a user
    /// setting: the hop costs (and <see cref="MaxTripMinutes"/>) decide the route;
    /// this only stops a runaway plan. 0 = stay on the start world.
    /// </summary>
    public int MaxStops { get; set; } = DefaultMaxStops;

    public const int DefaultMaxStops = 15;

    /// <summary>
    /// Longest trip to plan, in minutes, using the <see cref="Timings"/> estimate
    /// (travel, boards, searches, purchases, the way back). Worlds that would push
    /// the trip past this are left out. 0 = no limit.
    /// </summary>
    public double MaxTripMinutes { get; set; }

    /// <summary>Time allowances used for <see cref="MaxTripMinutes"/> and the estimate.</summary>
    public EstimatorTimings Timings { get; set; } = new();

    /// <summary>How the first board is reached when the start world has one (null = an aethernet hop in a world-change city).</summary>
    public StartBoard? StartBoard { get; set; }

    /// <summary>The trip ends with a Lifestream step (house, FC, apartment); counts toward the time.</summary>
    public bool EndCommand { get; set; }

    /// <summary>Buyer's market tax, applied to every listing's cost (0.05 = 5 %).</summary>
    public double TaxRate { get; set; } = 0.05;

    /// <summary>Listings older than this are ignored. 0 = keep all.</summary>
    public double MaxListingAgeHours { get; set; } = 48;

    /// <summary>Listings younger than this carry no staleness penalty.</summary>
    public double FreshHours { get; set; } = 2;

    /// <summary>Extra cost per hour past <see cref="FreshHours"/> (0.01 = +1 %/h).</summary>
    public double StalePenaltyPerHour { get; set; } = 0.01;

    /// <summary>Cap on the staleness penalty.</summary>
    public double MaxStalePenalty { get; set; } = 0.20;

    /// <summary>An item's price ceiling on every leg = its highest planned unit price on any leg x (1 + this).</summary>
    public double PriceTolerance { get; set; } = 0.10;

    /// <summary>Worlds the player will not visit, by id.</summary>
    public HashSet<uint> ExcludedWorldIds { get; set; } = new();

    /// <summary>
    /// Worlds already on the route (e.g. remaining legs during a re-plan): they cost
    /// nothing to "add" and do not count against <see cref="MaxStops"/>.
    /// </summary>
    public HashSet<uint> FreeWorldIds { get; set; } = new();

    /// <summary>Where the trip should end (world id), used to price the trip home. 0 = wherever it stops.</summary>
    public uint EndWorldId { get; set; }

    /// <summary>"Now" for listing ages. Injected so tests are deterministic.</summary>
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public static PlannerOptions ForPreset(TripPreset preset)
    {
        var o = new PlannerOptions();
        ApplyPreset(o, preset);
        return o;
    }

    /// <summary>Overwrite the hop costs and stop limit with a preset's values.</summary>
    public static void ApplyPreset(PlannerOptions o, TripPreset preset)
    {
        switch (preset)
        {
            case TripPreset.Cheapest:
                o.HopCostSameRegion = 200; o.HopCostCrossRegion = 2_000; o.MaxStops = DefaultMaxStops; break;
            case TripPreset.Balanced:
                o.HopCostSameRegion = 500; o.HopCostCrossRegion = 8_000; o.MaxStops = DefaultMaxStops; break;
            case TripPreset.FewestStops:
                o.HopCostSameRegion = 5_000; o.HopCostCrossRegion = 30_000; o.MaxStops = DefaultMaxStops; break;
            case TripPreset.StayHere:
                o.MaxStops = 0; break;
            case TripPreset.Custom:
                break;
        }
    }
}

/// <summary>One purchase the planner expects to make (a whole stack).</summary>
public sealed record PlannedPurchase(
    uint WorldId,
    long UnitPrice,
    int Quantity,
    bool Hq,
    double AgeHours,
    ListingConfidence Confidence);

/// <summary>What one item does on one leg.</summary>
public sealed class LegItem
{
    public uint ItemId { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>Units to buy on this world (what the leg's order asks for).</summary>
    public int Quantity { get; set; }

    /// <summary>Units the planned stacks add up to (≥ Quantity when a stack overshoots).</summary>
    public int ExpectedUnits { get; set; }

    public PlanQuality Quality { get; set; }
    public PlanOvershoot Overshoot { get; set; }
    public int OvershootLimitPercent { get; set; }

    /// <summary>Ceiling handed to the buyer (pre-tax gil per unit); the same on every leg of the item.</summary>
    public long MaxUnitPrice { get; set; }

    /// <summary>Planned gil including tax.</summary>
    public long PlannedGil { get; set; }

    public long CheapestUnitPrice { get; set; }
    public long HighestUnitPrice { get; set; }
    public double OldestAgeHours { get; set; }
    public ListingConfidence Confidence { get; set; }

    /// <summary>Next-best world for this item outside the plan (for display / fallback). 0 = none.</summary>
    public uint BackupWorldId { get; set; }

    public List<PlannedPurchase> Purchases { get; set; } = new();
}

/// <summary>One stop on the route.</summary>
public sealed class TripLeg
{
    public PlanWorld World { get; set; } = null!;
    public List<LegItem> Items { get; set; } = new();
    public long PlannedGil { get; set; }
}

/// <summary>An item (or part of one) the plan could not cover.</summary>
public sealed class Unplannable
{
    public uint ItemId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int MissingQuantity { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>Planner output.</summary>
public sealed class TripPlan
{
    public string PlanId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedUtc { get; set; }
    public PlanWorld StartWorld { get; set; } = null!;
    public List<TripLeg> Legs { get; set; } = new();
    public List<Unplannable> Unplannable { get; set; } = new();

    /// <summary>Gil including tax.</summary>
    public long TotalGil { get; set; }

    /// <summary>What the same list would cost bought only on the start world (covered part only), incl. tax. Null when the start world can't cover it.</summary>
    public long? StayHereGil { get; set; }

    /// <summary>Worlds visited besides the start world.</summary>
    public int Stops { get; set; }

    /// <summary>Hops within the region (world visits and data-centre travel alike), including the trip to the end location.</summary>
    public int WorldHops { get; set; }
    public int CrossRegionHops { get; set; }

    /// <summary>Hop cost the optimiser charged (gil-equivalent).</summary>
    public long HopCost { get; set; }

    public List<string> Warnings { get; set; } = new();
}
