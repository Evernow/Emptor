using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Planning;

/// <summary>
/// Chooses which worlds to visit and what to buy on each, minimising
/// <c>Σ (price + tax) × (1 + staleness) + Σ hop cost</c>.
/// <para>
/// Greedy forward selection (add the world that saves the most after its hop
/// cost) followed by drop / swap improvement. Per item, the chosen worlds'
/// listings are filled cheapest-first, exactly the way the in-game buyer walks a
/// board, so a leg's order buys what the plan expects. Pure: no game state.
/// </para>
/// </summary>
public static class TripPlanner
{
    private const int MaxImprovementRounds = 6;

    private sealed class Candidate
    {
        public required MarketListing Listing { get; init; }
        public required double EffUnit { get; init; }    // per-unit cost incl. tax + staleness
        public required double AgeHours { get; init; }
        public required ListingConfidence Confidence { get; init; }
        public long StackGil => (long)Math.Round(Listing.UnitPrice * Listing.Quantity * TaxFactor);
        public double TaxFactor { get; init; }
    }

    private sealed class ItemWork
    {
        public required PlanItem Item { get; init; }
        public required List<Candidate> Sorted { get; init; }   // cheapest effective first
        public required double MissingUnitPenalty { get; init; }
    }

    private readonly record struct Fill(double Cost, int Units, List<Candidate> Taken);

    /// <param name="items">What to buy (net of what the player owns).</param>
    /// <param name="listings">Listings for those items, on any world.</param>
    /// <param name="worlds">Every world the player may visit (id → world). Listings elsewhere are ignored.</param>
    /// <param name="start">Where the player is now (always part of the route, free).</param>
    public static TripPlan Plan(
        IReadOnlyList<PlanItem> items,
        IEnumerable<MarketListing> listings,
        IReadOnlyDictionary<uint, PlanWorld> worlds,
        PlanWorld start,
        PlannerOptions options)
    {
        var plan = new TripPlan { CreatedUtc = options.Now, StartWorld = start };
        var byItem = listings.GroupBy(l => l.ItemId).ToDictionary(g => g.Key, g => g.ToList());
        var work = new List<ItemWork>();

        foreach (var it in items)
        {
            if (it.Quantity <= 0)
                continue;
            var cands = new List<Candidate>();
            var sawAny = false;
            var sawOverCeiling = false;
            var sawOld = false;
            if (byItem.TryGetValue(it.ItemId, out var ls))
            {
                foreach (var l in ls)
                {
                    if (l.Quantity <= 0 || l.UnitPrice <= 0)
                        continue;
                    if (!worlds.ContainsKey(l.WorldId) && l.WorldId != start.Id)
                        continue;
                    if (options.ExcludedWorldIds.Contains(l.WorldId))
                        continue;
                    if (it.PinnedWorldId != 0 && l.WorldId != it.PinnedWorldId)
                        continue;
                    if (it.Quality == PlanQuality.HqOnly && !l.Hq) continue;
                    if (it.Quality == PlanQuality.NqOnly && l.Hq) continue;
                    sawAny = true;
                    if (it.MaxUnitPrice > 0 && l.UnitPrice > it.MaxUnitPrice) { sawOverCeiling = true; continue; }
                    var age = AgeHours(l, options);
                    if (options.MaxListingAgeHours > 0 && age > options.MaxListingAgeHours) { sawOld = true; continue; }
                    var penalty = StalePenalty(age, it.SaleVelocity, options);
                    cands.Add(new Candidate
                    {
                        Listing = l,
                        AgeHours = age,
                        Confidence = ConfidenceOf(age, it.SaleVelocity, options),
                        TaxFactor = 1 + options.TaxRate,
                        EffUnit = l.UnitPrice * (1 + options.TaxRate) * (1 + penalty),
                    });
                }
            }

            if (cands.Count == 0)
            {
                plan.Unplannable.Add(new Unplannable
                {
                    ItemId = it.ItemId, Name = it.Name, MissingQuantity = it.Quantity,
                    Reason = !sawAny ? "No listings on any world you can visit."
                        : sawOverCeiling && !sawOld ? $"Every listing is above your max of {it.MaxUnitPrice:N0} gil."
                        : sawOld ? "Only old listings (data too stale to plan on)."
                        : "No usable listings.",
                });
                continue;
            }

            cands.Sort((a, b) =>
            {
                var c = a.EffUnit.CompareTo(b.EffUnit);
                // Past the penalty cap equal prices tie: the fresher listing is likelier to still be there.
                if (c == 0)
                    c = a.AgeHours.CompareTo(b.AgeHours);
                return c != 0 ? c : a.Listing.Quantity.CompareTo(b.Listing.Quantity);
            });
            // Failing to buy a unit "costs" well above any real price, so the
            // optimiser will hop to cover a shortfall when it can.
            var maxEff = cands.Max(c => c.EffUnit);
            work.Add(new ItemWork { Item = it, Sorted = cands, MissingUnitPenalty = Math.Max(maxEff * 10, 10_000) });
        }

        // Candidate worlds: anything that has a usable listing.
        var candidateWorlds = work.SelectMany(w => w.Sorted.Select(c => c.Listing.WorldId))
            .Where(id => id != start.Id && worlds.ContainsKey(id))
            .Distinct().ToList();

        // Pinned worlds must be on the route.
        var chosen = new HashSet<uint> { start.Id };
        foreach (var w in work)
            if (w.Item.PinnedWorldId != 0 && w.Item.PinnedWorldId != start.Id && worlds.ContainsKey(w.Item.PinnedWorldId))
                chosen.Add(w.Item.PinnedWorldId);
        var locked = new HashSet<uint>(chosen);

        var stopLimit = Math.Max(0, options.MaxStops);
        int Stops(HashSet<uint> s) => s.Count(id => id != start.Id && !options.FreeWorldIds.Contains(id) && !locked.Contains(id));

        double Total(HashSet<uint> s) => FillAll(work, s).Cost + HopCost(s, start, worlds, options, out _, out _);

        // Max trip time: a world set is allowed if its estimated trip fits, or if it
        // is no longer than what we already have (so staying put is always allowed).
        var timeLimit = options.MaxTripMinutes > 0 ? options.MaxTripMinutes * 60 : double.PositiveInfinity;
        var endWorld = options.EndWorldId != 0 && worlds.TryGetValue(options.EndWorldId, out var ew) ? ew : null;
        double Seconds(HashSet<uint> s) => SecondsFor(work, s, start, worlds, endWorld, options);
        var timeLeftOut = false;
        bool Fits(HashSet<uint> trial, HashSet<uint> current)
        {
            if (double.IsPositiveInfinity(timeLimit))
                return true;
            var t = Seconds(trial);
            return t <= timeLimit || t <= Seconds(current);
        }

        var best = Total(chosen);

        // Free worlds (already on the route) are always worth keeping if they help;
        // try them first at zero hop cost.
        foreach (var f in options.FreeWorldIds.Where(id => worlds.ContainsKey(id) && !chosen.Contains(id)))
        {
            var trial = new HashSet<uint>(chosen) { f };
            var c = Total(trial);
            if (c < best) { chosen = trial; best = c; }
        }

        // Greedy forward selection.
        while (true)
        {
            if (Stops(chosen) >= stopLimit)
                break;
            uint pick = 0;
            var pickCost = best;
            foreach (var w in candidateWorlds)
            {
                if (chosen.Contains(w))
                    continue;
                var trial = new HashSet<uint>(chosen) { w };
                var c = Total(trial);
                if (c < pickCost - 0.5)
                {
                    if (!Fits(trial, chosen)) { timeLeftOut = true; continue; }
                    pickCost = c; pick = w;
                }
            }
            if (pick == 0)
                break;
            chosen.Add(pick);
            best = pickCost;
        }

        // Improvement: drop worlds that no longer pay for themselves, swap worlds for better ones.
        for (var round = 0; round < MaxImprovementRounds; round++)
        {
            var improved = false;
            foreach (var w in chosen.Where(id => id != start.Id && !locked.Contains(id)).ToList())
            {
                var trial = new HashSet<uint>(chosen);
                trial.Remove(w);
                var c = Total(trial);
                if (c < best - 0.5) { chosen = trial; best = c; improved = true; }
            }
            foreach (var w in chosen.Where(id => id != start.Id && !locked.Contains(id)).ToList())
            {
                foreach (var alt in candidateWorlds)
                {
                    if (chosen.Contains(alt))
                        continue;
                    var trial = new HashSet<uint>(chosen);
                    trial.Remove(w);
                    trial.Add(alt);
                    var c = Total(trial);
                    if (c < best - 0.5 && Fits(trial, chosen)) { chosen = trial; best = c; improved = true; break; }
                }
            }
            if (!improved)
                break;
        }

        // Build the plan from the final world set.
        var route = OrderRoute(chosen, start, worlds, options);
        var fills = FillAll(work, chosen);
        plan.HopCost = (long)Math.Round(HopCost(chosen, start, worlds, options, out var worldHops, out var crossHops));
        plan.WorldHops = worldHops;
        plan.CrossRegionHops = crossHops;

        var legsByWorld = route.ToDictionary(w => w.Id, w => new TripLeg { World = w });
        for (var i = 0; i < work.Count; i++)
        {
            var w = work[i];
            var fill = fills.PerItem[i];
            var missing = w.Item.Quantity - fill.Units;
            if (missing > 0)
            {
                plan.Unplannable.Add(new Unplannable
                {
                    ItemId = w.Item.ItemId, Name = w.Item.Name, MissingQuantity = missing,
                    Reason = fill.Units == 0
                        ? "No listing on the planned worlds fits this item's rules."
                        : $"Only {fill.Units:N0} of {w.Item.Quantity:N0} listed within your limits on the planned worlds.",
                });
            }

            var remainingNeed = w.Item.Quantity;
            // One ceiling for the item on every leg: a stack sold out on one world
            // may be replaced elsewhere at up to the dearest price planned anywhere.
            var ceiling = fill.Taken.Count == 0 ? 0
                : ItemCeiling(fill.Taken.Max(c => c.Listing.UnitPrice), options.PriceTolerance, w.Item.MaxUnitPrice);
            foreach (var grp in fill.Taken.GroupBy(c => c.Listing.WorldId))
            {
                var stacks = grp.ToList();
                var units = stacks.Sum(c => c.Listing.Quantity);
                // The leg asks for what it needs from this world, never more than
                // the list still needs (overshoot comes from whole stacks).
                var ask = Math.Min(units, remainingNeed);
                remainingNeed -= ask;
                var hi = stacks.Max(c => c.Listing.UnitPrice);

                var li = new LegItem
                {
                    ItemId = w.Item.ItemId,
                    Name = w.Item.Name,
                    Quantity = ask,
                    ExpectedUnits = units,
                    Quality = w.Item.Quality,
                    Overshoot = w.Item.Overshoot,
                    OvershootLimitPercent = w.Item.OvershootLimitPercent,
                    MaxUnitPrice = ceiling,
                    PlannedGil = stacks.Sum(c => c.StackGil),
                    CheapestUnitPrice = stacks.Min(c => c.Listing.UnitPrice),
                    HighestUnitPrice = hi,
                    OldestAgeHours = stacks.Max(c => c.AgeHours),
                    Confidence = stacks.Max(c => c.Confidence),
                    BackupWorldId = BackupWorld(w, chosen),
                    Purchases = stacks.Select(c => new PlannedPurchase(
                        c.Listing.WorldId, c.Listing.UnitPrice, c.Listing.Quantity, c.Listing.Hq, c.AgeHours, c.Confidence)).ToList(),
                };
                if (li.Quantity > 0)
                    legsByWorld[grp.Key].Items.Add(li);
            }
        }

        foreach (var w in route)
        {
            var leg = legsByWorld[w.Id];
            if (leg.Items.Count == 0)
                continue;
            leg.PlannedGil = leg.Items.Sum(i => i.PlannedGil);
            plan.Legs.Add(leg);
        }

        plan.TotalGil = plan.Legs.Sum(l => l.PlannedGil);
        plan.Stops = plan.Legs.Count(l => l.World.Id != start.Id);

        // What staying put would cost, for the "saves N gil" line.
        var stay = FillAll(work, new HashSet<uint> { start.Id });
        var coveredHere = true;
        for (var i = 0; i < work.Count; i++)
            if (stay.PerItem[i].Units < Math.Min(work[i].Item.Quantity, fills.PerItem[i].Units))
                coveredHere = false;
        plan.StayHereGil = coveredHere
            ? stay.PerItem.Sum(f => f.Taken.Sum(c => c.StackGil))
            : null;

        if (timeLeftOut)
            plan.Warnings.Add($"Your max trip time of {options.MaxTripMinutes:0} min left out at least one world that would have saved gil.");
        if (!double.IsPositiveInfinity(timeLimit) && Seconds(chosen) > timeLimit)
            plan.Warnings.Add($"Even this route takes longer than your max trip time of {options.MaxTripMinutes:0} min.");

        if (plan.Legs.Any(l => l.Items.Any(i => i.Confidence == ListingConfidence.Old)))
            plan.Warnings.Add("Some planned listings are old; they may have sold. Emptor falls back to the next-best world if so.");
        return plan;
    }

    // ---- cost pieces -------------------------------------------------------

    /// <summary>Estimated seconds for a world set, the same way <see cref="TripEstimator"/> counts them.</summary>
    private static double SecondsFor(List<ItemWork> work, HashSet<uint> set, PlanWorld start,
        IReadOnlyDictionary<uint, PlanWorld> worlds, PlanWorld? endWorld, PlannerOptions options)
    {
        var fills = FillAll(work, set);
        var taken = fills.PerItem.SelectMany(f => f.Taken).ToList();
        var boards = taken.Select(c => c.Listing.WorldId).ToHashSet();
        var searches = fills.PerItem.Sum(f => f.Taken.Select(c => c.Listing.WorldId).Distinct().Count());
        var route = OrderRoute(set, start, worlds, options).Where(w => boards.Contains(w.Id));
        return TripEstimator.Seconds(start, route, endWorld, options.EndCommand, searches, taken.Count, options.Timings, null, options.StartBoard);
    }

    private sealed record FillSet(double Cost, List<Fill> PerItem);

    private static FillSet FillAll(List<ItemWork> work, HashSet<uint> worldSet)
    {
        var total = 0.0;
        var per = new List<Fill>(work.Count);
        foreach (var w in work)
        {
            var f = FillItem(w, worldSet);
            total += f.Cost + Math.Max(0, w.Item.Quantity - f.Units) * w.MissingUnitPenalty;
            per.Add(f);
        }
        return new FillSet(total, per);
    }

    /// <summary>Cheapest-first fill honouring the overshoot policy — the in-game buyer's own rule.</summary>
    private static Fill FillItem(ItemWork w, HashSet<uint> worldSet)
    {
        var need = w.Item.Quantity;
        var bought = 0;
        var cost = 0.0;
        var taken = new List<Candidate>();
        foreach (var c in w.Sorted)
        {
            if (bought >= need)
                break;
            if (!worldSet.Contains(c.Listing.WorldId))
                continue;
            var remaining = need - bought;
            if (!OvershootAllows(w.Item, c.Listing.Quantity, remaining))
                continue;
            taken.Add(c);
            bought += c.Listing.Quantity;
            cost += c.EffUnit * c.Listing.Quantity;
        }
        return new Fill(cost, bought, taken);
    }

    /// <summary>
    /// An item's ceiling on every leg: its dearest planned unit price anywhere in the
    /// plan plus the tolerance, capped by the player's own max (never below the dearest).
    /// </summary>
    public static long ItemCeiling(long highestPlanned, double tolerance, long itemMax)
    {
        var ceiling = (long)Math.Ceiling(highestPlanned * (1 + tolerance));
        if (itemMax > 0)
            ceiling = Math.Min(ceiling, itemMax);
        return Math.Max(ceiling, highestPlanned);
    }

    /// <summary>Same rule as MarketBuyRunner.PickListing: a stack may exceed the remaining need by at most Limit % of the item's quantity.</summary>
    public static bool OvershootAllows(PlanItem item, int stackQty, int remaining) => item.Overshoot switch
    {
        PlanOvershoot.Skip => stackQty <= remaining,
        PlanOvershoot.Limit => Emptor.Buying.OvershootRules.LimitAllows(stackQty, remaining, item.Quantity, item.OvershootLimitPercent),
        _ => true,
    };

    private static uint BackupWorld(ItemWork w, HashSet<uint> chosen)
    {
        foreach (var c in w.Sorted)
            if (!chosen.Contains(c.Listing.WorldId))
                return c.Listing.WorldId;
        return 0;
    }

    /// <summary>
    /// Route order: start; the rest of the start region (data-centre travel costs
    /// the same as a world visit); then other regions, grouped by region. The end
    /// world, if visited, goes last.
    /// </summary>
    public static List<PlanWorld> OrderRoute(IEnumerable<uint> worldIds, PlanWorld start,
        IReadOnlyDictionary<uint, PlanWorld> worlds, PlannerOptions options)
    {
        var others = worldIds.Where(id => id != start.Id && worlds.ContainsKey(id)).Select(id => worlds[id]).ToList();
        int Rank(PlanWorld w) =>
            w.Region == start.Region ? 0 : 1;
        var ordered = others
            .OrderBy(w => options.EndWorldId != 0 && w.Id == options.EndWorldId ? 1 : 0)
            .ThenBy(Rank)
            .ThenBy(w => w.Region, StringComparer.Ordinal)
            .ThenBy(w => w.Name, StringComparer.Ordinal)
            .ToList();
        ordered.Insert(0, start);
        return ordered;
    }

    /// <summary>Hop cost of visiting a set of worlds in route order and ending at the end world.</summary>
    public static double HopCost(HashSet<uint> set, PlanWorld start, IReadOnlyDictionary<uint, PlanWorld> worlds,
        PlannerOptions options, out int worldHops, out int crossRegionHops)
    {
        worldHops = 0;
        crossRegionHops = 0;
        var route = OrderRoute(set, start, worlds, options);
        var cost = 0.0;
        var here = start;
        foreach (var w in route.Skip(1))
        {
            if (!options.FreeWorldIds.Contains(w.Id))
                cost += Hop(here, w, options, ref worldHops, ref crossRegionHops);
            here = w;
        }
        // The trip home only costs extra when the route actually left.
        if (options.EndWorldId != 0 && here.Id != options.EndWorldId && route.Count > 1
            && worlds.TryGetValue(options.EndWorldId, out var end))
            cost += Hop(here, end, options, ref worldHops, ref crossRegionHops);
        return cost;
    }

    private static double Hop(PlanWorld from, PlanWorld to, PlannerOptions o, ref int same, ref int cross)
    {
        if (from.Id == to.Id)
            return 0;
        if (from.Region == to.Region) { same++; return o.HopCostSameRegion; }
        cross++;
        return o.HopCostCrossRegion;
    }

    // ---- staleness ---------------------------------------------------------

    public static double AgeHours(MarketListing l, PlannerOptions o)
        => l.LastReviewUnixMs <= 0 ? o.MaxListingAgeHours > 0 ? o.MaxListingAgeHours : 24
            : Math.Max(0, (o.Now.ToUnixTimeMilliseconds() - l.LastReviewUnixMs) / 3_600_000.0);

    /// <summary>Fast sellers age faster: 10+ sales/day doubles the effective age, under 1/day halves it.</summary>
    private static double EffectiveAge(double ageHours, double? velocity)
        => velocity is { } v ? ageHours * Math.Clamp(v / 5.0, 0.5, 3.0) : ageHours;

    public static double StalePenalty(double ageHours, double? velocity, PlannerOptions o)
    {
        var eff = EffectiveAge(ageHours, velocity);
        return Math.Clamp((eff - o.FreshHours) * o.StalePenaltyPerHour, 0, o.MaxStalePenalty);
    }

    public static ListingConfidence ConfidenceOf(double ageHours, double? velocity, PlannerOptions o)
    {
        var eff = EffectiveAge(ageHours, velocity);
        return eff <= o.FreshHours ? ListingConfidence.Fresh
            : eff <= 12 ? ListingConfidence.Aging
            : ListingConfidence.Old;
    }
}
