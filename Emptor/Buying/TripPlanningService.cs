using System;
using System.Collections.Generic;
using System.Linq;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Pricing;

namespace Emptor.Buying;

public enum PlanOutcomeState
{
    Pending = 0,
    Ready,
    Error,
}

/// <summary>Result of asking for a plan: still fetching, ready, or a reason it can't be made.</summary>
public sealed class PlanOutcome
{
    public PlanOutcomeState State { get; init; }
    public string? Error { get; init; }
    public List<uint> Pending { get; init; } = new();

    /// <summary>Items Universalis failed on (planned as "no data").</summary>
    public List<uint> Failed { get; init; } = new();

    public TripPlan? Plan { get; init; }

    /// <summary>Gil and time estimate for <see cref="Plan"/>.</summary>
    public TripEstimate? Estimate { get; init; }

    /// <summary>Per-item bookkeeping (owned, to buy) keyed like <see cref="TripRequestItem.Key"/>.</summary>
    public Dictionary<string, TripItemProgress> Items { get; init; } = new();

    public TripRequest Request { get; init; } = new();
    public TripEndLocation EndLocation { get; init; }
}

/// <summary>
/// The game-facing side of planning: resolves a request against the item sheet,
/// the player's bags, their world and travel regions, fetches listings and runs
/// <see cref="TripPlanner"/>. Call from the framework thread.
/// </summary>
public sealed class TripPlanningService
{
    private readonly ListingService listings;

    public TripPlanningService(ListingService listings) => this.listings = listings;

    private static Configuration Config => Plugin.Instance.Configuration;

    public static PlanQuality ToPlan(QualityFilter q) => q switch
    {
        QualityFilter.HqOnly => PlanQuality.HqOnly,
        QualityFilter.NqOnly => PlanQuality.NqOnly,
        _ => PlanQuality.Either,
    };

    public static PlanOvershoot ToPlan(OvershootPolicy o) => o switch
    {
        OvershootPolicy.Skip => PlanOvershoot.Skip,
        OvershootPolicy.Limit => PlanOvershoot.Limit,
        _ => PlanOvershoot.Allow,
    };

    public static QualityFilter ToBuy(PlanQuality q) => q switch
    {
        PlanQuality.HqOnly => QualityFilter.HqOnly,
        PlanQuality.NqOnly => QualityFilter.NqOnly,
        _ => QualityFilter.Either,
    };

    public static OvershootPolicy ToBuy(PlanOvershoot o) => o switch
    {
        PlanOvershoot.Skip => OvershootPolicy.Skip,
        PlanOvershoot.Limit => OvershootPolicy.Limit,
        _ => OvershootPolicy.Allow,
    };

    /// <summary>Planner options for a request (request values win over Settings).</summary>
    public static PlannerOptions OptionsFor(TripRequest r)
    {
        var preset = r.Preset ?? Config.TripPreset;
        var o = new PlannerOptions
        {
            HopCostSameRegion = Config.HopCostSameRegion,
            HopCostCrossRegion = Config.HopCostCrossRegion,
        };
        PlannerOptions.ApplyPreset(o, preset);
        if (r.HopCostSameRegion is { } a) o.HopCostSameRegion = Math.Max(0, a);
        if (r.HopCostCrossRegion is { } b) o.HopCostCrossRegion = Math.Max(0, b);
        if (r.MaxStops is { } m) o.MaxStops = Math.Max(0, m);
        o.MaxTripMinutes = Math.Clamp(r.MaxTripMinutes ?? Config.MaxTripMinutes, 0, 24 * 60);
        o.PriceTolerance = Math.Clamp(r.PriceTolerancePercent ?? Config.PriceTolerancePercent, 0, 500) / 100.0;
        o.MaxListingAgeHours = Math.Max(0, r.MaxListingAgeHours ?? Config.MaxListingAgeHours);
        o.TaxRate = Math.Clamp(Config.MarketTaxPercent, 0f, 50f) / 100.0;
        foreach (var name in (r.ExcludeWorlds ?? new List<string>()).Concat(Config.ExcludedWorlds))
            if (Worlds.Resolve(name) is { } w)
                o.ExcludedWorldIds.Add(w.Id);
        foreach (var id in WorldCongestion.Avoided(DateTime.UtcNow))
            o.ExcludedWorldIds.Add(id);
        o.Now = DateTimeOffset.UtcNow;
        o.Timings = LearnedTimings.Current();
        return o;
    }

    /// <summary>The world a trip should finish on (0 = wherever it stops).</summary>
    public static uint EndWorldFor(TripEndLocation end, uint startWorldId) => end switch
    {
        TripEndLocation.StartLocation => startWorldId,
        TripEndLocation.StayWhereFinished => 0,
        _ => Worlds.HomeWorld()?.Id ?? 0,
    };

    /// <summary>Regions to fetch listings for: the travel regions, plus the region you're standing in.</summary>
    public static List<string> RegionsFor(TripRequest r)
    {
        var home = Worlds.HomeWorld();
        var current = Worlds.CurrentWorld();
        if (home is null)
            return new List<string>();
        var ids = RegionRules.TravelRegions(home.RegionId, r.Regions ?? Config.TravelRegions).ToList();
        if (current is not null && !ids.Contains(current.RegionId))
            ids.Add(current.RegionId);
        return ids.Select(RegionRules.NameOf).ToList();
    }

    /// <summary>
    /// Plan (or keep fetching for) a request. Cheap to call every frame: listings
    /// are cached and fetched in the background.
    /// </summary>
    public PlanOutcome Plan(TripRequest request, Dictionary<string, int>? alreadyBought = null)
    {
        var home = Worlds.HomeWorld();
        var current = Worlds.CurrentWorld();
        if (home is null || current is null)
            return Error(request, "Not logged in.");
        if (request.Items.Count == 0)
            return Error(request, "The list has no items.");

        // Resolve and merge items (same item + quality → one line).
        var progress = new Dictionary<string, TripItemProgress>();
        var reqByKey = new Dictionary<string, TripRequestItem>();
        foreach (var it in request.Items)
        {
            var id = it.ItemId;
            if (id == 0 && !string.IsNullOrWhiteSpace(it.ItemName))
            {
                var m = GameItemLookup.Instance.ByName(it.ItemName!);
                if (m.Status == MatchStatus.Matched) id = m.ItemId;
            }
            if (id == 0)
                return Error(request, $"Could not resolve item '{it.ItemName ?? "?"}'.");
            if (!ItemResolver.IsMarketable(id))
                return Error(request, $"Item {id} ({ItemResolver.GetName(id)}) is not marketable.");
            if (it.Quantity < 0 || it.MaxUnitPrice < 0)
                return Error(request, "quantity and maxUnitPrice must be >= 0.");
            it.ItemId = id;
            var key = it.Key;
            if (reqByKey.TryGetValue(key, out var existing))
            {
                existing.Quantity += it.Quantity;
                if (it.MaxUnitPrice > 0)
                    existing.MaxUnitPrice = existing.MaxUnitPrice == 0 ? it.MaxUnitPrice : Math.Min(existing.MaxUnitPrice, it.MaxUnitPrice);
                continue;
            }
            reqByKey[key] = new TripRequestItem
            {
                ItemId = id, ItemName = ItemResolver.GetName(id), Quantity = it.Quantity, Quality = it.Quality,
                MaxUnitPrice = it.MaxUnitPrice, Overshoot = it.Overshoot, OvershootLimitPercent = it.OvershootLimitPercent,
                PinWorld = it.PinWorld,
            };
        }

        var subtract = request.SubtractInventory ?? Config.SubtractInventory;
        var uniqueNotes = new List<string>();
        var uniqueTaken = new Dictionary<uint, int>();
        foreach (var (key, it) in reqByKey)
        {
            var owned = subtract
                ? Inventory.Count(it.ItemId, it.Quality switch { QualityFilter.HqOnly => true, QualityFilter.NqOnly => false, _ => null })
                : 0;
            var toBuy = Math.Max(0, it.Quantity - owned);
            var name = it.ItemName ?? ItemResolver.GetName(it.ItemId);
            if (ItemResolver.IsUnique(it.ItemId))
            {
                // Uniqueness holds whatever the subtract setting says.
                var held = Inventory.Held(it.ItemId) + uniqueTaken.GetValueOrDefault(it.ItemId);
                owned = Math.Max(owned, held);
                toBuy = UniqueRules.Cap(it.Quantity, held);
                uniqueTaken[it.ItemId] = uniqueTaken.GetValueOrDefault(it.ItemId) + toBuy;
                if (UniqueRules.Note(name, it.Quantity, held) is { } note)
                    uniqueNotes.Add(note);
            }
            var bought = alreadyBought is not null && alreadyBought.TryGetValue(key, out var b) ? b : 0;
            progress[key] = new TripItemProgress
            {
                ItemId = it.ItemId, Name = name, Quality = it.Quality, Key = key,
                Requested = it.Quantity, Owned = Math.Min(owned, it.Quantity),
                ToBuy = toBuy, Bought = bought,
            };
        }

        var regions = RegionsFor(request);
        var ids = reqByKey.Values.Where(i => progress[i.Key].Remaining > 0).Select(i => i.ItemId).Distinct().ToList();
        var end = request.EndLocation ?? Config.TripEndLocation;

        if (ids.Count == 0)
        {
            // Everything is already owned: an empty but valid plan.
            return new PlanOutcome
            {
                State = PlanOutcomeState.Ready, Request = request, Items = progress, EndLocation = end,
                Plan = new TripPlan { CreatedUtc = DateTimeOffset.UtcNow, StartWorld = Worlds.ToPlanWorld(current), Warnings = uniqueNotes },
            };
        }

        var lookup = listings.Get(ids, regions, request.Refresh);
        request.Refresh = false; // only the first call forces a refetch
        if (lookup.Pending.Count > 0)
            return new PlanOutcome { State = PlanOutcomeState.Pending, Pending = lookup.Pending, Request = request, Items = progress, EndLocation = end };

        var options = OptionsFor(request);
        options.EndWorldId = EndWorldFor(end, current.Id);
        options.EndCommand = end is TripEndLocation.Home or TripEndLocation.FreeCompany or TripEndLocation.Apartment
            or TripEndLocation.StartLocation;
        options.StartBoard = BoardPicker.StartBoardNow(request.City, options.Timings);

        var worlds = new Dictionary<uint, PlanWorld>();
        var homeRegions = RegionRules.TravelRegions(home.RegionId, request.Regions ?? Config.TravelRegions).ToHashSet();
        foreach (var w in Worlds.AllPublic().Where(w => homeRegions.Contains(w.RegionId)))
            worlds[w.Id] = Worlds.ToPlanWorld(w);
        worlds[current.Id] = Worlds.ToPlanWorld(current);
        if (options.EndWorldId != 0 && Worlds.ById(options.EndWorldId) is { } endWorld)
            worlds[endWorld.Id] = Worlds.ToPlanWorld(endWorld);

        var planItems = new List<PlanItem>();
        foreach (var it in reqByKey.Values)
        {
            var p = progress[it.Key];
            if (p.Remaining <= 0)
                continue;
            var data = lookup.Ready.GetValueOrDefault(it.ItemId);
            planItems.Add(new PlanItem
            {
                ItemId = it.ItemId,
                Name = p.Name,
                Quantity = p.Remaining,
                Quality = ToPlan(it.Quality),
                MaxUnitPrice = it.MaxUnitPrice,
                Overshoot = ToPlan(it.Overshoot),
                OvershootLimitPercent = it.OvershootLimitPercent,
                PinnedWorldId = Worlds.Resolve(it.PinWorld)?.Id ?? 0,
                SaleVelocity = it.Quality switch
                {
                    QualityFilter.HqOnly => data?.HqSaleVelocity,
                    QualityFilter.NqOnly => data?.NqSaleVelocity,
                    _ => data?.SaleVelocity,
                },
            });
        }

        var allListings = ObservedListings.Overlay(lookup.Ready.Values.SelectMany(m => m.Listings), request.Observed);
        var plan = TripPlanner.Plan(planItems, allListings, worlds, Worlds.ToPlanWorld(current), options);
        plan.Warnings.AddRange(uniqueNotes);
        if (lookup.Failed.Count > 0)
            plan.Warnings.Add($"Universalis had no answer for {lookup.Failed.Count} item(s); they are listed as unplannable. Try Refresh.");

        foreach (var leg in plan.Legs)
            foreach (var li in leg.Items)
            {
                var key = $"{li.ItemId}:{(int)ToBuy(li.Quality)}";
                if (progress.TryGetValue(key, out var p))
                    p.PlannedGil += li.PlannedGil;
            }

        var estimate = TripEstimator.Estimate(plan, options,
            options.EndWorldId != 0 && worlds.TryGetValue(options.EndWorldId, out var endPw) ? endPw : null,
            endCommand: options.EndCommand);
        if (end == TripEndLocation.StartLocation)
            PreviewReturn(estimate, request);

        return new PlanOutcome
        {
            State = PlanOutcomeState.Ready, Plan = plan, Estimate = estimate, Items = progress, Request = request,
            Failed = lookup.Failed, EndLocation = end,
        };
    }

    /// <summary>Fill in how the trip would get back here, seen from the end of the trip.</summary>
    private void PreviewReturn(TripEstimate estimate, TripRequest request)
    {
        try
        {
            var anchor = StartAnchors.Capture();
            if (anchor.Kind == StartKind.NoTeleport)
            {
                estimate.ReturnRoute = $"Can't start here: you can't teleport out of {anchor.ZoneName}.";
                return;
            }
            var settings = StartAnchors.SettingsFor(request);
            var ways = StartAnchors.Options(anchor, settings, fromHere: false);
            var first = ways.FirstOrDefault();
            estimate.ReturnRoute = first is null ? "No known way back; it would stay where it finishes." : Capitalize(first.Label);
            estimate.ReturnGil = StartAnchors.ReturnGilGuess(anchor, first, request.City);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Previewing the trip back failed.");
        }
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Bag slots a plan needs (crystals need none).</summary>
    public static int SlotsNeeded(TripPlan plan)
        => plan.Legs.SelectMany(l => l.Items)
            .GroupBy(i => (i.ItemId, i.Quality == PlanQuality.HqOnly))
            .Sum(g => Inventory.SlotsNeeded(g.Key.ItemId, g.Key.Item2, g.Sum(i => i.ExpectedUnits)));

    private static PlanOutcome Error(TripRequest r, string message)
        => new() { State = PlanOutcomeState.Error, Error = message, Request = r };
}
