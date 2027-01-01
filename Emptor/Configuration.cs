using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Emptor.Buying;

namespace Emptor;

/// <summary>One editable row in the config-window shopping list.</summary>
[Serializable]
public sealed class ShoppingListRow
{
    public bool Enabled { get; set; } = true;
    public string ItemName { get; set; } = string.Empty;
    public uint ItemId { get; set; }
    public int Quantity { get; set; } = 1;
    public long MaxUnitPrice { get; set; } = 1000;
    public QualityFilter Quality { get; set; } = QualityFilter.Either;
    public OvershootPolicy Overshoot { get; set; } = OvershootPolicy.Allow;
    public int OvershootLimitPercent { get; set; } = 25;

    public BuyRequestItem ToRequestItem() => new()
    {
        ItemId = ItemId,
        ItemName = ItemName,
        MaxUnitPrice = MaxUnitPrice,
        Quantity = Quantity,
        Quality = Quality,
        Overshoot = Overshoot,
        OvershootLimitPercent = OvershootLimitPercent,
    };
}

/// <summary>A shopping list the player saved by name (the raw pasted text).</summary>
[Serializable]
public sealed class SavedList
{
    public string Name { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public List<ShoppingListRow> ShoppingList { get; set; } = new();

    /// <summary>Optional cap on total gil spent by a config-window run. 0 = no cap.</summary>
    public long TotalGilBudget { get; set; }

    public int PaceMinMs { get; set; } = 1300;
    public int PaceMaxMs { get; set; } = 1900;

    /// <summary>Hide the marketboard window when a run finishes.</summary>
    public bool HideBoardWhenFinished { get; set; } = true;

    // --- human emulation (calibrated from captures) -------------------

    /// <summary>Add human-like think-time, real board interaction, faithful clicks.</summary>
    public bool HumanEmulation { get; set; } = true;

    /// <summary>Multiplier on every emulated delay. 1.0 = nominal, &lt;1 impatient, &gt;1 leisurely.</summary>
    public float EmulationSpeed { get; set; } = 1.0f;

    /// <summary>Walk to the nearest Market Board with MappingTheRealm or vnavmesh if it is not in interact range.</summary>
    public bool UseNavigation { get; set; } = true;

    /// <summary>
    /// When no Market Board is nearby and travel is not skipped, use Lifestream's
    /// <c>/li mb</c> to reach one in the current city. Retail cities only; the
    /// caller still chooses the world.
    /// </summary>
    public bool UseLifestreamTravel { get; set; } = true;

    /// <summary>
    /// Which city's Market Board a config-window run travels to. Empty = default
    /// ("/li mb", Ul'dah). A <see cref="Emptor.GameData.MarketCities"/> key.
    /// </summary>
    public string PreferredCity { get; set; } = string.Empty;

    /// <summary>World a config-window run travels to first. Empty = current world.</summary>
    public string PreferredWorld { get; set; } = string.Empty;

    /// <summary>
    /// If a teleport is interrupted (combat, movement, …) keep retrying it for
    /// this many seconds — 5 s between tries — before giving up. 0 = no retry.
    /// </summary>
    public int TravelRetrySeconds { get; set; } = 30;

    /// <summary>Scope used for a price lookup when the caller / UI doesn't pick one.</summary>
    public Emptor.GameData.PriceScope DefaultPriceScope { get; set; } = Emptor.GameData.PriceScope.Datacenter;

    /// <summary>Record every automated run to a capture file for later diffing.</summary>
    public bool CaptureAutomatedRuns { get; set; }

    // --- travel regions --------------------------------------------

    /// <summary>
    /// Extra regions (Universalis names: "North-America", "Europe", "Japan",
    /// "Oceania") Emptor may travel to, plan in and price in, on top of the home
    /// region. Only the ones the game allows for the character count. Empty (the
    /// default) = home region only.
    /// </summary>
    public List<string> TravelRegions { get; set; } = new();

    // --- shopping trips ----------------------------------------------

    /// <summary>Text in the Trip tab's paste box.</summary>
    public string TripListText { get; set; } = string.Empty;

    /// <summary>Named lists the player saved for reuse.</summary>
    public List<SavedList> SavedLists { get; set; } = new();

    public Emptor.Planning.TripPreset TripPreset { get; set; } = Emptor.Planning.TripPreset.Balanced;

    /// <summary>Custom preset: gil a hop within your region must save.</summary>
    public long HopCostSameRegion { get; set; } = 500;

    /// <summary>Custom preset: gil a hop into another region must save.</summary>
    public long HopCostCrossRegion { get; set; } = 8_000;

    /// <summary>No longer used (the stop count follows hop costs and the max trip time). Kept so old configs load.</summary>
    public int MaxStops { get; set; } = 5;

    /// <summary>Longest trip to plan, in minutes. 0 = no limit.</summary>
    public int MaxTripMinutes { get; set; } = 0;

    /// <summary>Item price ceiling = its dearest planned price on any leg + this percent.</summary>
    public int PriceTolerancePercent { get; set; } = 10;

    /// <summary>Ignore Universalis listings older than this.</summary>
    public int MaxListingAgeHours { get; set; } = 48;

    /// <summary>Buyer's market tax used for planning, in percent.</summary>
    public float MarketTaxPercent { get; set; } = 5f;

    /// <summary>Subtract what's already in your bags from a pasted list.</summary>
    public bool SubtractInventory { get; set; } = true;

    /// <summary>Gil cap for a trip. 0 = gil on hand.</summary>
    public long TripGilBudget { get; set; }

    /// <summary>Where a trip ends.</summary>
    public Emptor.Buying.TripEndLocation TripEndLocation { get; set; } = Emptor.Buying.TripEndLocation.StartLocation;

    /// <summary>"Where it started": walk back to the exact spot when it's at most this far from the arrival point (0 = don't walk).</summary>
    public int ReturnWalkYalms { get; set; } = 120;

    /// <summary>"Where it started": what to do when no way back works.</summary>
    public Emptor.Planning.ReturnFallback ReturnFallback { get; set; } = Emptor.Planning.ReturnFallback.Stay;

    /// <summary>How many times a trip may re-plan after listings turn out stale.</summary>
    public int MaxReplans { get; set; } = 2;

    /// <summary>Worlds never visited by a trip (names).</summary>
    public List<string> ExcludedWorlds { get; set; } = new();

    /// <summary>Seconds each run step really took (last 50 per step); the trip estimate uses their medians.</summary>
    public Dictionary<string, List<double>> LearnedSeconds { get; set; } = new();

    // --- self-tests (hidden unless enabled in Settings) ----------------

    public bool ShowSelfTests { get; set; }

    /// <summary>Cheap, always-listed items the self-tests price, plan and (if allowed) buy.</summary>
    /// <remarks>Replace, not Reuse: Dalamud's loader would otherwise add the saved list to the defaults on every load.</remarks>
    [Newtonsoft.Json.JsonProperty(ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace)]
    public List<string> SelfTestItems { get; set; } = DefaultSelfTestItems();

    public bool SelfTestAllowMoves { get; set; }

    /// <summary>The world the congestion self-test tries to visit (one turning visitors away right now).</summary>
    public string SelfTestCongestedWorld { get; set; } = string.Empty;

    /// <summary>Long self-tests left out of "Run all allowed" (test ids). Starts empty: everything runs.</summary>
    [Newtonsoft.Json.JsonProperty(ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace)]
    public List<string> SelfTestLongOff { get; set; } = new();

    /// <summary>Self-tests ticked for "Run selected": test ids, and "id#part" for parts of a test.</summary>
    [Newtonsoft.Json.JsonProperty(ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace)]
    public List<string> SelfTestSelected { get; set; } = new();

    /// <summary>Last measured seconds of each long self-test, for the "about N min" labels.</summary>
    [Newtonsoft.Json.JsonProperty(ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace)]
    public Dictionary<string, double> SelfTestSeconds { get; set; } = new();
    public bool SelfTestAllowSpend { get; set; }

    /// <summary>Most gil each buying self-test may spend on items. The limit is per test, not for the whole run.</summary>
    public long SelfTestSpendCap { get; set; } = 5_000;

    public static List<string> DefaultSelfTestItems() => new()
    {
        "Fire Shard", "Ice Shard", "Wind Shard", "Earth Shard", "Lightning Shard", "Water Shard",
        "Copper Ore", "Iron Ore", "Maple Log", "Cotton Boll",
    };

    /// <summary>
    /// Repair what older builds saved: self-test items repeated by the old load bug, and learned
    /// timings over the current cap. Returns what changed, empty when nothing did.
    /// </summary>
    public List<string> Normalize()
    {
        var changed = new List<string>();
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in SelfTestItems ?? new List<string>())
            if (!string.IsNullOrWhiteSpace(s) && seen.Add(s.Trim()))
                items.Add(s.Trim());
        if (SelfTestItems is null || items.Count != SelfTestItems.Count)
        {
            changed.Add($"self-test items: {SelfTestItems?.Count ?? 0} -> {items.Count} (repeats removed)");
            SelfTestItems = items;
        }
        LearnedSeconds ??= new();
        var pruned = Emptor.Planning.TimingLearner.Prune(LearnedSeconds);
        if (pruned > 0)
            changed.Add($"learned timings: {pruned} sample(s) over {Emptor.Planning.TimingLearner.MaxSampleSeconds:0} s removed");
        return changed;
    }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
