using System;
using System.Collections.Generic;
using System.Linq;
using Emptor.Planning;

namespace Emptor.Buying;

/// <summary>Where the character goes once a trip has bought everything it can.</summary>
public enum TripEndLocation
{
    /// <summary>Back to the world and zone the trip started from (default).</summary>
    StartLocation = 0,

    /// <summary>Stay wherever the last purchase happened.</summary>
    StayWhereFinished = 1,

    /// <summary>The home world (Lifestream world travel).</summary>
    HomeWorld = 2,

    /// <summary>The home world, then your private house ("/li home").</summary>
    Home = 3,

    /// <summary>The home world, then your Free Company house ("/li fc").</summary>
    FreeCompany = 4,

    /// <summary>The home world, then your apartment ("/li apartment").</summary>
    Apartment = 5,
}

public enum TripState
{
    Queued = 0,
    Planning,
    Running,
    Paused,
    Completed,
    Cancelled,
    Failed,
}

public enum LegState
{
    Pending = 0,
    Running,
    Done,
    Skipped,
    Failed,
}

/// <summary>One line of a trip request (UI, IPC or a re-plan).</summary>
public sealed class TripRequestItem
{
    public uint ItemId { get; set; }
    public string? ItemName { get; set; }

    /// <summary>How many the player wants to end up with (before subtracting what they own).</summary>
    public int Quantity { get; set; }

    public QualityFilter Quality { get; set; } = QualityFilter.Either;

    /// <summary>The player's own ceiling, pre-tax gil per unit. 0 = none.</summary>
    public long MaxUnitPrice { get; set; }

    public OvershootPolicy Overshoot { get; set; } = OvershootPolicy.Allow;
    public int OvershootLimitPercent { get; set; } = 25;

    /// <summary>Only buy on this world (name or id).</summary>
    public string? PinWorld { get; set; }

    public string Key => $"{ItemId}:{(int)Quality}";
}

/// <summary>Everything needed to plan and run a trip. Unset knobs fall back to Settings.</summary>
public sealed class TripRequest
{
    public string? ClientRequestId { get; set; }
    public List<TripRequestItem> Items { get; set; } = new();

    public TripPreset? Preset { get; set; }
    public long? HopCostSameRegion { get; set; }
    public long? HopCostCrossRegion { get; set; }
    /// <summary>Safety cap on extra worlds (API only; null = built-in cap).</summary>
    public int? MaxStops { get; set; }

    /// <summary>Longest trip to plan, in minutes (null = Settings, 0 = no limit).</summary>
    public int? MaxTripMinutes { get; set; }

    /// <summary>Extra regions for this trip (null = Settings).</summary>
    public List<string>? Regions { get; set; }

    public List<string>? ExcludeWorlds { get; set; }
    public bool? SubtractInventory { get; set; }

    /// <summary>0 = gil on hand.</summary>
    public long? TotalGilBudget { get; set; }

    public int? PriceTolerancePercent { get; set; }
    public int? MaxListingAgeHours { get; set; }
    public TripEndLocation? EndLocation { get; set; }

    /// <summary>When the way back to the start fails: stay, or Return to the home point (null = Settings).</summary>
    public ReturnFallback? IfCantReturn { get; set; }

    /// <summary>Market board city to use on each world (null = Settings / default).</summary>
    public string? City { get; set; }

    /// <summary>Re-fetch listings instead of using the 10-minute cache.</summary>
    public bool Refresh { get; set; }

    /// <summary>Re-plans only: what the trip's boards showed, by world and item. Never read from JSON.</summary>
    public Dictionary<(uint World, uint Item), List<Emptor.Planning.MarketListing>>? Observed { get; set; }
}

/// <summary>Per-item progress across the whole trip.</summary>
public sealed class TripItemProgress
{
    public uint ItemId { get; set; }
    public string Name { get; set; } = string.Empty;
    public QualityFilter Quality { get; set; }
    public string Key { get; set; } = string.Empty;

    /// <summary>What the list asked for.</summary>
    public int Requested { get; set; }

    /// <summary>Already in the bags when planned.</summary>
    public int Owned { get; set; }

    /// <summary>Requested − Owned.</summary>
    public int ToBuy { get; set; }

    public int Bought { get; set; }
    public long GilSpent { get; set; }

    /// <summary>Planned gil (incl. tax) for this item.</summary>
    public long PlannedGil { get; set; }

    public string Status { get; set; } = string.Empty;

    /// <summary>Why it is still short after a re-plan or at the end (null = not short, or not known yet).</summary>
    public string? MissingReason { get; set; }

    /// <summary>Cheapest unit price a board on this trip showed and didn't sell us, and where.</summary>
    public long? CheapestSeenPrice { get; set; }
    public string? CheapestSeenWorld { get; set; }

    /// <summary>The last price limit a stop used for this item.</summary>
    public long LastCeiling { get; set; }

    public int Remaining => Math.Max(0, ToBuy - Bought);
}

/// <summary>One leg of a trip: a world and the order that buys there.</summary>
public sealed class TripLegRun
{
    public TripLeg Leg { get; set; } = null!;
    public LegState State { get; set; } = LegState.Pending;
    public string? OrderId { get; set; }
    public BuyOrder? Order { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Item keys in the leg's order, by order index.</summary>
    public List<string> OrderItemKeys { get; set; } = new();

    /// <summary>Added by a re-plan.</summary>
    public bool FromReplan { get; set; }
}

/// <summary>A shopping trip: a plan plus its live execution state.</summary>
public sealed class Trip
{
    public string TripId { get; } = Guid.NewGuid().ToString("N");
    public string? ClientRequestId { get; set; }
    public TripState State { get; set; } = TripState.Queued;
    public string Message { get; set; } = string.Empty;
    public TripRequest Request { get; set; } = new();
    public TripPlan Plan { get; set; } = null!;
    public List<TripLegRun> Legs { get; } = new();
    public Dictionary<string, TripItemProgress> Items { get; } = new();
    public List<string> Log { get; } = new();

    public uint StartWorldId { get; set; }
    public uint StartTerritoryId { get; set; }

    /// <summary>Where the trip started, for the way back (null until it begins).</summary>
    public StartAnchor? Anchor { get; set; }

    /// <summary>How the trip back went ("Back where the trip started: ...").</summary>
    public string ReturnNote { get; set; } = string.Empty;
    public TripEndLocation EndLocation { get; set; }
    public long GilBudget { get; set; }
    public long TotalGilSpent => Items.Values.Sum(i => i.GilSpent);
    public int Replans { get; set; }
    public HashSet<uint> BlockedWorldIds { get; } = new();
    public HashSet<uint> VisitedWorldIds { get; } = new();

    /// <summary>What each visited board showed per item (minus what was bought); an empty list = it had none.</summary>
    public Dictionary<(uint World, uint Item), List<Emptor.Planning.MarketListing>> Observed { get; } = new();

    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }

    public bool PauseRequested { get; set; }
    public bool CancelRequested { get; set; }

    /// <summary>Run only this leg index (UI "run this stop only"), then end. -1 = whole trip.</summary>
    public int OnlyLeg { get; set; } = -1;

    public bool FromUi { get; set; }

    public bool IsTerminal => State is TripState.Completed or TripState.Cancelled or TripState.Failed;

    /// <summary>False only for trips built by pure self-tests: their notes stay out of the user's log file.</summary>
    public bool LogToFile { get; init; } = true;

    public void Note(string line)
    {
        Log.Add($"{DateTime.Now:HH:mm:ss}  {line}");
        if (LogToFile)
            Emptor.Logging.EmptorLog.Info($"trip {TripId[..8]}: {line}");
    }
}
