using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Planning;

/// <summary>What a planned trip is expected to cost, in gil and in time.</summary>
public sealed class TripEstimate
{
    /// <summary>Gil paid to sellers for the planned stacks, before tax.</summary>
    public long ItemsGil { get; set; }

    /// <summary>Market tax on top of <see cref="ItemsGil"/>.</summary>
    public long TaxGil { get; set; }

    /// <summary>Expected total (= plan total): items + tax.</summary>
    public long TotalGil { get; set; }

    /// <summary>
    /// Pessimistic total: listings older than the "fresh" window are assumed to
    /// have been bought out and replaced at up to the price tolerance more.
    /// </summary>
    public long HighGil { get; set; }

    /// <summary>Total for buying the same covered part only on the start world. Null when it can't cover it.</summary>
    public long? StayHereGil { get; set; }

    /// <summary>StayHereGil − TotalGil (can be negative only if the planner was forced to travel).</summary>
    public long? Savings { get; set; }

    public int Stops { get; set; }
    public int WorldVisits { get; set; }
    /// <summary>Hops within the home region: world visits and data-centre travel cost the same.</summary>
    public int WorldHops { get; set; }
    public int CrossRegionHops { get; set; }
    public int Purchases { get; set; }
    public int ItemSearches { get; set; }

    /// <summary>Units the plan can't cover (and so aren't in any total).</summary>
    public int MissingUnits { get; set; }
    public int MissingItems { get; set; }

    /// <summary>Rough wall-clock time for the whole trip including the trip home.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Share of planned gil that rests on listings older than the fresh window (0–1).</summary>
    public double StaleShare { get; set; }

    /// <summary>How the trip will get back to where it started (null when it doesn't go back).</summary>
    public string? ReturnRoute { get; set; }

    /// <summary>Rough teleport fee for the trip back (null = no teleport or unknown).</summary>
    public long? ReturnGil { get; set; }

    /// <summary>Seconds of <see cref="Duration"/> by step kind (TimingLearner names, CrossRegionHop, EndCommand).</summary>
    public Dictionary<string, double> SecondsByStep { get; } = new();
}

/// <summary>Timing assumptions for <see cref="TripEstimator"/>, in seconds (defaults measured on real trips).</summary>
public sealed class EstimatorTimings
{
    /// <summary>Another world in the same region, any data centre: Lifestream, load and arrival.</summary>
    public double WorldHop { get; set; } = 25;
    /// <summary>Data-centre travel into another region.</summary>
    public double CrossRegionHop { get; set; } = 130;
    /// <summary>One paid teleport, cast to arrival.</summary>
    public double Teleport { get; set; } = 13.5;
    /// <summary>One aethernet hop inside a city.</summary>
    public double Aethernet { get; set; } = 10;
    /// <summary>Walking from the arrival spot to the board.</summary>
    public double Walk { get; set; } = 5;
    /// <summary>Opening the board, the pause before it included.</summary>
    public double OpenBoard { get; set; } = 2.3;
    /// <summary>Searching an item up to reading its listings.</summary>
    public double PerItemSearch { get; set; } = 12.5;
    /// <summary>One purchase including the confirm dialog and settle time.</summary>
    public double PerPurchase { get; set; } = 5.7;
    /// <summary>Pause between one stop's order and the next.</summary>
    public double BetweenLegs { get; set; } = 3.8;
    /// <summary>Extra step at the end (house, FC, apartment, or back to the start: teleport and a short walk).</summary>
    public double EndCommand { get; set; } = 25;

    public EstimatorTimings Clone() => (EstimatorTimings)MemberwiseClone();
}

/// <summary>A stop still ahead (or in progress) for <see cref="TripEstimator.RemainingSeconds"/>.</summary>
public sealed record RemainingLeg(PlanWorld World, int Searches, int Purchases, bool InProgress = false);

/// <summary>How the first board of a trip is reached when it is on the start world.</summary>
public sealed class StartBoard
{
    /// <summary>Already standing at a board.</summary>
    public bool AtBoard { get; set; }
    /// <summary>The cheapest board needs a paid teleport.</summary>
    public bool Teleport { get; set; }
    /// <summary>An aethernet hop on the way.</summary>
    public bool Aethernet { get; set; } = true;
    /// <summary>The board is in a city Lifestream changes worlds from (no teleport before the next hop).</summary>
    public bool Gateway { get; set; } = true;

    /// <summary>After a world hop Lifestream lands at a world-change aetheryte; the board is an aethernet hop away.</summary>
    public static StartBoard Arrival => new();
}

/// <summary>Turns a <see cref="TripPlan"/> into gil and time figures. Pure, no game access.</summary>
public static class TripEstimator
{
    public static TripEstimate Estimate(TripPlan plan, PlannerOptions options, PlanWorld? endWorld,
        bool endCommand, EstimatorTimings? timings = null)
    {
        timings ??= options.Timings;
        var e = new TripEstimate
        {
            TotalGil = plan.TotalGil,
            StayHereGil = plan.StayHereGil,
            Savings = plan.StayHereGil is { } s ? s - plan.TotalGil : null,
            Stops = plan.Stops,
            MissingItems = plan.Unplannable.Select(u => u.ItemId).Distinct().Count(),
            MissingUnits = plan.Unplannable.Sum(u => u.MissingQuantity),
        };

        double itemsGil = 0, high = 0, stale = 0;
        foreach (var p in plan.Legs.SelectMany(l => l.Items).SelectMany(i => i.Purchases))
        {
            var gil = (double)p.UnitPrice * p.Quantity;
            itemsGil += gil;
            var isStale = p.AgeHours > options.FreshHours;
            if (isStale)
                stale += gil;
            high += isStale ? gil * (1 + options.PriceTolerance) : gil;
        }
        e.ItemsGil = (long)Math.Round(itemsGil);
        e.TaxGil = Math.Max(0, plan.TotalGil - e.ItemsGil);
        e.HighGil = Math.Max(plan.TotalGil, (long)Math.Round(high * (1 + options.TaxRate)));
        e.StaleShare = itemsGil > 0 ? stale / itemsGil : 0;
        e.Purchases = plan.Legs.Sum(l => l.Items.Sum(i => i.Purchases.Count));
        e.ItemSearches = plan.Legs.Sum(l => l.Items.Count);

        var seconds = Seconds(plan.StartWorld, plan.Legs.Select(l => l.World), endWorld, endCommand,
            e.ItemSearches, e.Purchases, timings, e, options.StartBoard);
        e.Duration = TimeSpan.FromSeconds(Math.Round(seconds));
        return e;
    }

    /// <summary>
    /// Seconds for a route: start, each board world in order, end world, plus
    /// searches and purchases. A board teleport counts only when the cheapest
    /// board needs one, and a board outside a world-change city adds the teleport
    /// Lifestream makes before the next hop. Fills the hop counts on
    /// <paramref name="counts"/> when given.
    /// </summary>
    public static double Seconds(PlanWorld start, IEnumerable<PlanWorld> boardWorlds, PlanWorld? endWorld,
        bool endCommand, int searches, int purchases, EstimatorTimings timings, TripEstimate? counts = null,
        StartBoard? startBoard = null)
    {
        var seconds = 0.0;
        void Add(string kind, double s)
        {
            if (s <= 0)
                return;
            seconds += s;
            if (counts is not null)
                counts.SecondsByStep[kind] = counts.SecondsByStep.GetValueOrDefault(kind) + s;
        }
        void Hop(PlanWorld from, PlanWorld to)
            => Add(from.Region != to.Region ? "CrossRegionHop" : TimingLearner.WorldHop, HopSeconds(from, to, counts, timings));

        var here = start;
        var legs = boardWorlds.ToList();
        for (var i = 0; i < legs.Count; i++)
        {
            var w = legs[i];
            var hopped = w.Id != here.Id;
            if (hopped)
            {
                Hop(here, w);
                here = w;
            }
            if (counts is not null) counts.WorldVisits++;
            if (i > 0)
                Add(TimingLearner.BetweenLegs, timings.BetweenLegs);
            var board = i == 0 && !hopped ? startBoard ?? StartBoard.Arrival : StartBoard.Arrival;
            if (!board.AtBoard)
            {
                if (board.Teleport) Add(TimingLearner.Teleport, timings.Teleport);
                if (board.Aethernet) Add(TimingLearner.Aethernet, timings.Aethernet);
                Add(TimingLearner.Walk, timings.Walk);
            }
            Add(TimingLearner.OpenBoard, timings.OpenBoard);
            var next = i + 1 < legs.Count ? legs[i + 1] : endWorld;
            if (!board.Gateway && next is not null && next.Id != w.Id)
                Add(TimingLearner.Teleport, timings.Teleport);
        }
        if (endWorld is not null && endWorld.Id != here.Id)
            Hop(here, endWorld);
        if (endCommand)
            Add("EndCommand", timings.EndCommand);
        Add(TimingLearner.PerItemSearch, searches * timings.PerItemSearch);
        Add(TimingLearner.PerPurchase, purchases * timings.PerPurchase);
        return seconds;
    }

    /// <summary>
    /// Seconds left on a running trip: the stop in progress (its unfinished searches
    /// and purchases), then the stops still to come, then the way to the end.
    /// </summary>
    public static double RemainingSeconds(PlanWorld here, IReadOnlyList<RemainingLeg> legs, PlanWorld? endWorld,
        bool endCommand, EstimatorTimings timings, TripEstimate? counts = null)
    {
        var route = new List<PlanWorld>();
        int searches = 0, purchases = 0;
        var atCurrent = false;
        foreach (var leg in legs)
        {
            searches += leg.Searches;
            purchases += leg.Purchases;
            if (leg.InProgress && leg.World.Id == here.Id)
                atCurrent = true;
            else
                route.Add(leg.World);
        }
        var seconds = Seconds(here, route, endWorld, endCommand, searches, purchases, timings, counts);
        if (atCurrent && route.Count > 0)
        {
            seconds += timings.BetweenLegs;
            if (counts is not null)
                counts.SecondsByStep[TimingLearner.BetweenLegs] = counts.SecondsByStep.GetValueOrDefault(TimingLearner.BetweenLegs) + timings.BetweenLegs;
        }
        return seconds;
    }

    private static double HopSeconds(PlanWorld from, PlanWorld to, TripEstimate? e, EstimatorTimings t)
    {
        if (from.Region != to.Region) { if (e is not null) e.CrossRegionHops++; return t.CrossRegionHop; }
        if (e is not null) e.WorldHops++;
        return t.WorldHop;
    }

    /// <summary>"about 12 min", "about 1 h 5 min", "under a minute".</summary>
    public static string FormatDuration(TimeSpan d)
    {
        var minutes = (int)Math.Round(d.TotalMinutes);
        if (minutes < 1) return "under a minute";
        if (minutes < 60) return $"about {minutes} min";
        return $"about {minutes / 60} h {minutes % 60} min";
    }
}
