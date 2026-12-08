using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Pricing;
using Lumina.Excel.Sheets;

namespace Emptor.Buying;

/// <summary>
/// Runs a shopping trip: plans it (if it wasn't planned already), checks it can
/// be done, then feeds the existing <see cref="OrderQueue"/> one single-world
/// order per stop. After each stop it reconciles what was really bought; if
/// Universalis was stale it re-plans the shortfall (a bounded number of times),
/// and at the end it travels to the chosen end location.
/// </summary>
public sealed class TripRunner : IDisposable
{
    private enum Phase
    {
        Idle,
        Planning,
        Preflight,
        BetweenLegs,
        LegWait,
        Replan,
        EndTravel,
        EndTravelWait,
        EndCommand,
        EndCommandWait,
        ReturnWait,
    }

    private const int MaxRemembered = 20;
    private static readonly TimeSpan PlanTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorldTravelTimeout = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2.5);

    private readonly OrderQueue orders;
    private readonly TripPlanningService planner;
    private readonly ListingService listings;
    private readonly List<Trip> remembered = new();
    private readonly Queue<Trip> queued = new();

    private Trip? trip;
    private Phase phase = Phase.Idle;
    private DateTime phaseAt;
    private DateTime waitUntil;
    private TripLegRun? currentLeg;
    private bool budgetHit;
    private uint endTargetWorld;
    private int endTravelAttempts;
    private bool commandSawBusy;
    private uint commandStartTerritory;
    private DateTime settleSince;
    private DateTime legEndedUtc;

    // The estimate logged when the first stop starts, for the actual-vs-estimate line at the end.
    private DateTime estimateUtc;
    private double estimateSeconds;
    private Dictionary<string, double> estimateParts = new();
    private int estimateReplans;
    private readonly ReturnRunner returner = new();

    public event Action<Trip>? TripFinished;
    public Action<string>? Log;

    public TripRunner(OrderQueue orders, TripPlanningService planner, ListingService listings)
    {
        this.orders = orders;
        this.planner = planner;
        this.listings = listings;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    public Trip? Active => trip;
    public bool IsBusy => trip is not null || queued.Count > 0;

    public Trip? Get(string tripId)
        => trip?.TripId == tripId ? trip
            : queued.FirstOrDefault(t => t.TripId == tripId) ?? remembered.FirstOrDefault(t => t.TripId == tripId);

    public IReadOnlyList<Trip> Recent => remembered.ToList();

    /// <summary>Ids of the trips queued or running.</summary>
    public List<string> OpenIds() => (trip is null ? queued : queued.Prepend(trip)).Where(t => !t.IsTerminal).Select(t => t.TripId).ToList();

    /// <summary>What the trip is doing right now, for the UI.</summary>
    public string Activity => phase switch
    {
        Phase.Idle => "Idle.",
        Phase.Planning => "Fetching listings from Universalis…",
        Phase.Preflight => "Checking the trip can be done…",
        Phase.BetweenLegs => trip?.State == TripState.Paused ? "Paused between stops." : "Moving on to the next stop…",
        Phase.LegWait => currentLeg is null ? "Buying…" : $"Stop: {currentLeg.Leg.World.Name}",
        Phase.Replan => "Some listings were gone — re-planning the rest…",
        Phase.EndTravel or Phase.EndTravelWait => $"Travelling to {Worlds.ById(endTargetWorld)?.Name ?? "the end world"}…",
        Phase.EndCommand or Phase.EndCommandWait => "Heading to the end location…",
        Phase.ReturnWait => returner.Activity.Length > 0 ? returner.Activity : "Heading back to where the trip started...",
        _ => phase.ToString(),
    };

    /// <summary>
    /// Queue a trip. With <paramref name="ready"/> (a plan the player looked at) it
    /// runs that plan; otherwise it plans first.
    /// </summary>
    public Trip Submit(TripRequest request, PlanOutcome? ready, bool fromUi, int onlyLeg = -1)
    {
        var t = new Trip
        {
            ClientRequestId = request.ClientRequestId,
            Request = request,
            FromUi = fromUi,
            OnlyLeg = onlyLeg,
            EndLocation = request.EndLocation ?? Plugin.Instance.Configuration.TripEndLocation,
            State = TripState.Queued,
            Message = "Queued.",
        };
        if (ready is { State: PlanOutcomeState.Ready, Plan: not null })
            Adopt(t, ready);
        queued.Enqueue(t);
        Remember(t);
        return t;
    }

    public bool Cancel(string tripId)
    {
        var t = Get(tripId);
        if (t is null || t.IsTerminal)
            return false;
        t.CancelRequested = true;
        if (ReferenceEquals(t, trip) && currentLeg?.OrderId is { } oid)
            orders.Cancel(oid);
        if (!ReferenceEquals(t, trip))
        {
            t.State = TripState.Cancelled;
            t.Message = "Cancelled before it started.";
            t.FinishedUtc = DateTime.UtcNow;
        }
        return true;
    }

    public bool Pause(string tripId)
    {
        var t = Get(tripId);
        if (t is null || t.IsTerminal)
            return false;
        t.PauseRequested = true;
        t.Note("Pause requested — the trip stops after the current stop.");
        return true;
    }

    public bool Resume(string tripId)
    {
        var t = Get(tripId);
        if (t is null || t.IsTerminal)
            return false;
        t.PauseRequested = false;
        if (t.State == TripState.Paused)
        {
            t.State = TripState.Running;
            t.Message = "Resumed.";
            t.Note("Resumed.");
        }
        return true;
    }

    private static void Adopt(Trip t, PlanOutcome ready)
    {
        t.Plan = ready.Plan!;
        t.Items.Clear();
        foreach (var (k, v) in ready.Items)
            t.Items[k] = v;
        t.Legs.Clear();
        foreach (var leg in ready.Plan!.Legs)
            t.Legs.Add(new TripLegRun { Leg = leg });
        t.EndLocation = ready.EndLocation;
        foreach (var p in t.Items.Values)
            p.Status = p.ToBuy == 0 ? "Already owned" : "Planned";
        foreach (var u in ready.Plan.Unplannable)
            if (t.Items.Values.FirstOrDefault(p => p.ItemId == u.ItemId) is { } p)
                p.Status = u.Reason;
    }

    // ---- state machine ------------------------------------------------------

    private void OnUpdate(IFramework _)
    {
        try
        {
            if (trip is null)
            {
                if (queued.Count == 0)
                    return;
                var next = queued.Dequeue();
                if (next.IsTerminal)
                    return;
                Begin(next);
            }
            Step();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[Emptor] Trip step threw.");
            if (trip is not null)
                Finish(TripState.Failed, $"Internal error: {ex.Message}");
        }
    }

    private void Begin(Trip t)
    {
        trip = t;
        budgetHit = false;
        currentLeg = null;
        legEndedUtc = default;
        estimateUtc = default;
        endTravelAttempts = 0;
        t.State = TripState.Running;
        t.StartedUtc = DateTime.UtcNow;
        t.StartWorldId = Worlds.CurrentWorld()?.Id ?? 0;
        t.StartTerritoryId = GameState.TerritoryId;
        try
        {
            t.Anchor = StartAnchors.Capture();
            Plugin.Log.Information($"[Emptor] Trip start anchor: {t.Anchor.Describe()} ({t.Anchor.Kind}), pos {t.Anchor.Position}, instance {t.Anchor.Instance}.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Recording the start location failed.");
        }
        var budget = t.Request.TotalGilBudget ?? 0;
        t.GilBudget = budget > 0 ? budget : Plugin.Instance.Configuration.TripGilBudget;
        Say($"Trip {t.TripId} started.");
        Goto(t.Plan is null ? Phase.Planning : Phase.Preflight);
    }

    private TimeSpan Elapsed => DateTime.UtcNow - phaseAt;

    private void Goto(Phase p)
    {
        phase = p;
        phaseAt = DateTime.UtcNow;
    }

    private void Step()
    {
        var t = trip!;
        switch (phase)
        {
            case Phase.Planning:
            {
                if (t.CancelRequested) { Finish(TripState.Cancelled, "Cancelled while planning."); return; }
                var outcome = planner.Plan(t.Request);
                if (outcome.State == PlanOutcomeState.Pending)
                {
                    if (Elapsed > PlanTimeout) Finish(TripState.Failed, "Universalis did not answer in time.");
                    return;
                }
                if (outcome.State == PlanOutcomeState.Error)
                {
                    Finish(TripState.Failed, outcome.Error ?? "Could not plan the trip.");
                    return;
                }
                Adopt(t, outcome);
                Say($"Planned {t.Legs.Count} stop(s), about {t.Plan.TotalGil:N0} gil.");
                Goto(Phase.Preflight);
                return;
            }

            case Phase.Preflight:
            {
                var error = PreflightError(t);
                if (error is not null) { Finish(TripState.Failed, error); return; }
                if (t.Legs.Count == 0)
                {
                    Finish(TripState.Completed, t.Items.Values.All(i => i.ToBuy == 0)
                        ? "Nothing to buy — you already have everything."
                        : "Nothing could be planned (see each item's reason).");
                    return;
                }
                LogEstimate(t);
                waitUntil = DateTime.UtcNow;
                Goto(Phase.BetweenLegs);
                return;
            }

            case Phase.BetweenLegs:
            {
                if (t.CancelRequested) { Finish(TripState.Cancelled, "Cancelled."); return; }
                if (t.PauseRequested)
                {
                    if (t.State != TripState.Paused)
                    {
                        t.State = TripState.Paused;
                        t.Message = "Paused.";
                        legEndedUtc = default;
                        Say("Trip paused between stops.");
                    }
                    return;
                }
                if (DateTime.UtcNow < waitUntil || orders.IsBusy)
                    return;

                var next = NextLeg(t);
                if (next is null)
                {
                    if (!budgetHit && t.OnlyLeg < 0 && t.Items.Values.Any(i => i.Remaining > 0 && i.PlannedGil > 0)
                        && t.Replans < Math.Max(0, Plugin.Instance.Configuration.MaxReplans))
                    {
                        Say("Some items are still short — checking other worlds with fresh prices…");
                        replanRequest = null;
                        legEndedUtc = default;
                        Goto(Phase.Replan);
                        return;
                    }
                    Goto(Phase.EndTravel);
                    return;
                }
                StartLeg(t, next);
                return;
            }

            case Phase.LegWait:
            {
                var leg = currentLeg!;
                var order = leg.Order;
                if (order is null || !order.IsTerminal)
                    return;
                Reconcile(t, leg, order);
                currentLeg = null;
                if (order.State == OrderState.Cancelled || t.CancelRequested)
                {
                    Finish(TripState.Cancelled, "Cancelled.");
                    return;
                }
                waitUntil = DateTime.UtcNow + HumanTiming.BetweenTripLegs();
                legEndedUtc = DateTime.UtcNow;
                Goto(Phase.BetweenLegs);
                return;
            }

            case Phase.Replan:
                StepReplan(t);
                return;

            case Phase.EndTravel:
            {
                if (t.CancelRequested) { Finish(TripState.Cancelled, "Cancelled."); return; }
                var cur = Worlds.CurrentWorld()?.Id ?? 0;
                endTargetWorld = TripPlanningService.EndWorldFor(t.EndLocation, t.StartWorldId);
                if (t.OnlyLeg >= 0 || endTargetWorld == 0)
                {
                    Finish(TripState.Completed, Summary(t));
                    return;
                }
                if (cur == endTargetWorld)
                {
                    Goto(Phase.EndCommand);
                    return;
                }
                if (!Lifestream.Available)
                {
                    Finish(TripState.Completed, Summary(t) + " (Lifestream isn't loaded, so it stayed here.)");
                    return;
                }
                if (Lifestream.IsBusy() || GameState.IsBetweenAreas || orders.IsBusy || GameState.GetTeleportBlock() is not null)
                {
                    if (Elapsed > WorldTravelTimeout) Finish(TripState.Completed, Summary(t) + " (Could not start the trip back.)");
                    return;
                }
                var target = Worlds.ById(endTargetWorld);
                if (DateTime.UtcNow < waitUntil)
                    return;
                if (target is null || !Lifestream.ChangeWorld(target.Name))
                {
                    if (++endTravelAttempts >= 3)
                        Finish(TripState.Completed, Summary(t) + $" (Lifestream refused travel to {target?.Name ?? "the end world"}.)");
                    else
                        waitUntil = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                    return;
                }
                Say($"Travelling back to {target.Name}…");
                settleSince = default;
                Goto(Phase.EndTravelWait);
                return;
            }

            case Phase.EndTravelWait:
            {
                if (t.CancelRequested) { Lifestream.Abort(); Finish(TripState.Cancelled, "Cancelled on the way back."); return; }
                var arrived = (Worlds.CurrentWorld()?.Id ?? 0) == endTargetWorld && !GameState.IsBetweenAreas && !Lifestream.IsBusy();
                if (arrived)
                {
                    if (settleSince == default) settleSince = DateTime.UtcNow;
                    if (DateTime.UtcNow - settleSince >= Settle) Goto(Phase.EndCommand);
                    return;
                }
                settleSince = default;
                if (Elapsed > WorldTravelTimeout)
                {
                    Lifestream.Abort();
                    Finish(TripState.Completed, Summary(t) + " (The trip back timed out.)");
                }
                return;
            }

            case Phase.EndCommand:
            {
                if (t.EndLocation == TripEndLocation.StartLocation && t.Anchor is { } anchor)
                {
                    var settings = StartAnchors.SettingsFor(t.Request);
                    returner.Log = Say;
                    returner.Diag = m => { Plugin.Log.Information($"[Emptor] {m}"); Emptor.Logging.EmptorLog.Diag(m); };
                    returner.Start(anchor, StartAnchors.Options(anchor, settings), settings);
                    Goto(Phase.ReturnWait);
                    return;
                }
                var command = t.EndLocation switch
                {
                    TripEndLocation.Home => "home",
                    TripEndLocation.FreeCompany => "fc",
                    TripEndLocation.Apartment => "apartment",
                    TripEndLocation.StartLocation when GameState.TerritoryId != t.StartTerritoryId
                        => AetheryteFor(t.StartTerritoryId) is { } name ? $"tp {name}" : null,
                    _ => null,
                };
                if (command is null || !Lifestream.Available)
                {
                    Finish(TripState.Completed, Summary(t));
                    return;
                }
                if (Lifestream.IsBusy() || GameState.IsBetweenAreas || GameState.GetTeleportBlock() is not null)
                {
                    if (Elapsed > CommandTimeout) Finish(TripState.Completed, Summary(t));
                    return;
                }
                commandSawBusy = false;
                commandStartTerritory = GameState.TerritoryId;
                settleSince = default;
                Say($"Heading to the end location (/li {command})…");
                if (!Lifestream.RunLiCommand(command))
                {
                    Finish(TripState.Completed, Summary(t) + $" (\"/li {command}\" was not accepted.)");
                    return;
                }
                Goto(Phase.EndCommandWait);
                return;
            }

            case Phase.ReturnWait:
            {
                if (t.CancelRequested) { returner.Cancel(); Finish(TripState.Cancelled, "Cancelled on the way back."); return; }
                if (returner.Update() != ReturnRunner.Status.Done)
                    return;
                t.ReturnNote = returner.Outcome;
                Finish(TripState.Completed, Summary(t) + " " + returner.Outcome);
                return;
            }

            case Phase.EndCommandWait:
            {
                if (t.CancelRequested) { Lifestream.Abort(); Finish(TripState.Cancelled, "Cancelled on the way back."); return; }
                var busy = Lifestream.IsBusy() || GameState.IsBetweenAreas;
                if (busy) { commandSawBusy = true; settleSince = default; }
                var moved = GameState.TerritoryId != commandStartTerritory;
                if (!busy && (commandSawBusy || moved))
                {
                    if (settleSince == default) settleSince = DateTime.UtcNow;
                    if (DateTime.UtcNow - settleSince >= Settle) Finish(TripState.Completed, Summary(t));
                    return;
                }
                if (Elapsed > CommandTimeout || (!commandSawBusy && Elapsed > TimeSpan.FromSeconds(15)))
                    Finish(TripState.Completed, Summary(t));
                return;
            }
        }
    }

    // ---- preflight ------------------------------------------------------------

    private static string? PreflightError(Trip t)
    {
        if (!Plugin.ClientState.IsLoggedIn)
            return "Not logged in.";
        if (t.Anchor is { Kind: StartKind.NoTeleport } here)
            return $"You can't teleport out of {here.ZoneName}, so the trip can't start here. Leave it first, then start the trip.";
        var cur = Worlds.CurrentWorld()?.Id ?? 0;
        var legs = t.OnlyLeg >= 0 ? t.Legs.Skip(t.OnlyLeg).Take(1).ToList() : t.Legs;
        var leaves = legs.Any(l => l.Leg.World.Id != cur);
        if (leaves && !Lifestream.Available)
            return "This trip visits other worlds, but Lifestream is not installed.";

        var slots = TripPlanningService.SlotsNeeded(t.Plan);
        var free = Inventory.FreeBagSlots();
        if (slots > free)
            return $"Not enough bag space: the trip needs about {slots} free slot(s), you have {free}.";

        var gil = GameState.GetGil();
        var cap = t.GilBudget > 0 ? Math.Min(t.GilBudget, gil) : gil;
        if (t.Plan.TotalGil > cap)
            t.Note($"Plan costs about {t.Plan.TotalGil:N0} gil but only {cap:N0} is available; it will stop when the gil runs out.");
        return null;
    }

    // ---- legs -----------------------------------------------------------------

    private static TripLegRun? NextLeg(Trip t)
    {
        if (t.OnlyLeg >= 0)
            return t.OnlyLeg < t.Legs.Count && t.Legs[t.OnlyLeg].State == LegState.Pending ? t.Legs[t.OnlyLeg] : null;
        return t.Legs.FirstOrDefault(l => l.State == LegState.Pending && !t.BlockedWorldIds.Contains(l.Leg.World.Id));
    }

    private static string KeyOf(LegItem li) => $"{li.ItemId}:{(int)TripPlanningService.ToBuy(li.Quality)}";

    /// <summary>Units of this item that later pending legs plan to buy.</summary>
    private static int PlannedLater(Trip t, TripLegRun after, string key)
        => t.Legs.SkipWhile(l => !ReferenceEquals(l, after)).Skip(1)
            .Where(l => l.State == LegState.Pending && !t.BlockedWorldIds.Contains(l.Leg.World.Id))
            .SelectMany(l => l.Leg.Items).Where(i => KeyOf(i) == key).Sum(i => i.Quantity);

    private void StartLeg(Trip t, TripLegRun leg)
    {
        var req = new BuyRequest
        {
            ClientRequestId = $"trip:{t.TripId}",
            City = string.IsNullOrWhiteSpace(t.Request.City) ? null : t.Request.City,
            World = leg.Leg.World.Id == (Worlds.CurrentWorld()?.Id ?? 0) ? null : leg.Leg.World.Name,
            ReturnToHomeWorld = false,
            CheapestBoard = true,
            MoreHopsAfter = HopFollows(t, leg),
        };
        if (t.GilBudget > 0)
        {
            var left = t.GilBudget - t.TotalGilSpent;
            if (left <= 0)
            {
                budgetHit = true;
                leg.State = LegState.Skipped;
                leg.Message = "Trip budget used up.";
                SkipRemaining(t, "Trip budget used up.");
                return;
            }
            req.TotalGilBudget = left;
        }

        leg.OrderItemKeys.Clear();
        foreach (var li in leg.Leg.Items)
        {
            var key = KeyOf(li);
            if (!t.Items.TryGetValue(key, out var p))
                continue;
            // Ask for whatever is still needed that later stops don't cover, so a
            // shortfall earlier in the route is made up here when prices allow.
            var ask = p.Remaining - PlannedLater(t, leg, key);
            if (ask <= 0)
                continue;
            req.Items.Add(new BuyRequestItem
            {
                ItemId = li.ItemId,
                ItemName = li.Name,
                Quantity = ask,
                MaxUnitPrice = li.MaxUnitPrice,
                Quality = TripPlanningService.ToBuy(li.Quality),
                Overshoot = TripPlanningService.ToBuy(li.Overshoot),
                OvershootLimitPercent = li.OvershootLimitPercent,
                PlannedUnitPrice = li.HighestUnitPrice,
                ListingAgeHours = li.OldestAgeHours,
            });
            leg.OrderItemKeys.Add(key);
        }

        if (req.Items.Count == 0)
        {
            leg.State = LegState.Skipped;
            leg.Message = "Nothing left to buy here.";
            return;
        }

        if (legEndedUtc != default)
            LearnedTimings.Record(TimingLearner.BetweenLegs, DateTime.UtcNow - legEndedUtc);
        legEndedUtc = default;
        var order = orders.Submit(req, fromUi: t.FromUi);
        leg.Order = order;
        leg.OrderId = order.OrderId;
        leg.State = LegState.Running;
        currentLeg = leg;
        t.Message = $"Buying on {leg.Leg.World.Name}.";
        Say($"Stop {t.Legs.IndexOf(leg) + 1}/{t.Legs.Count}: {leg.Leg.World.Name} ({req.Items.Count} item(s)).");
        Goto(Phase.LegWait);
    }

    /// <summary>A world hop follows this leg: a later pending leg elsewhere, or the trip home.</summary>
    private static bool HopFollows(Trip t, TripLegRun leg)
    {
        var world = leg.Leg.World.Id;
        var next = t.Legs.SkipWhile(l => !ReferenceEquals(l, leg)).Skip(1)
            .FirstOrDefault(l => l.State == LegState.Pending && !t.BlockedWorldIds.Contains(l.Leg.World.Id));
        if (next is not null)
            return next.Leg.World.Id != world;
        if (t.OnlyLeg >= 0)
            return false;
        var end = TripPlanningService.EndWorldFor(t.EndLocation, t.StartWorldId);
        return end != 0 && end != world;
    }

    private void LogEstimate(Trip t)
    {
        var parts = new TripEstimate();
        if (RemainingSeconds(t, parts) is not { } seconds)
            return;
        estimateUtc = DateTime.UtcNow;
        estimateSeconds = seconds;
        estimateParts = new Dictionary<string, double>(parts.SecondsByStep);
        estimateReplans = t.Replans;
        LearnedTimings.BeginTally();
        t.Note(TimingReport.Start(seconds, estimateParts));
    }

    /// <summary>Seconds left on a trip (null while it is still being planned or when it's over).</summary>
    public double? RemainingSeconds(Trip t) => RemainingSeconds(t, null);

    private double? RemainingSeconds(Trip t, TripEstimate? parts)
    {
        if (t.IsTerminal || t.Plan is null || Worlds.CurrentWorld() is not { } cur)
            return null;
        var legs = new List<RemainingLeg>();
        foreach (var run in t.Legs)
        {
            if (run.State == LegState.Running && ReferenceEquals(run, currentLeg))
            {
                var done = run.Order?.Items.Count(r => r.StoppedReason != StopReason.None) ?? 0;
                var left = run.Leg.Items.Skip(done).ToList();
                legs.Add(new RemainingLeg(run.Leg.World, left.Count, left.Sum(i => i.Purchases.Count), InProgress: true));
            }
            else if (run.State == LegState.Pending && !t.BlockedWorldIds.Contains(run.Leg.World.Id))
            {
                legs.Add(new RemainingLeg(run.Leg.World, run.Leg.Items.Count, run.Leg.Items.Sum(i => i.Purchases.Count)));
            }
        }
        var endId = t.OnlyLeg >= 0 ? 0 : TripPlanningService.EndWorldFor(t.EndLocation, t.StartWorldId != 0 ? t.StartWorldId : cur.Id);
        var end = endId != 0 && Worlds.ById(endId) is { } w ? Worlds.ToPlanWorld(w) : null;
        var endCommand = t.OnlyLeg < 0 && t.EndLocation is TripEndLocation.Home or TripEndLocation.FreeCompany
            or TripEndLocation.Apartment or TripEndLocation.StartLocation;
        if (phase is Phase.EndCommand or Phase.EndCommandWait or Phase.ReturnWait && ReferenceEquals(trip, t))
            return Math.Max(0, LearnedTimings.Current().EndCommand - Elapsed.TotalSeconds);
        return TripEstimator.RemainingSeconds(Worlds.ToPlanWorld(cur), legs, end, endCommand, LearnedTimings.Current(), parts);
    }

    private static void SkipRemaining(Trip t, string why)
    {
        foreach (var l in t.Legs.Where(l => l.State == LegState.Pending))
        {
            l.State = LegState.Skipped;
            l.Message = why;
        }
    }

    private void Reconcile(Trip t, TripLegRun leg, BuyOrder order)
    {
        var worldId = leg.Leg.World.Id;
        if ((Worlds.CurrentWorld()?.Id ?? 0) == worldId)
            t.VisitedWorldIds.Add(worldId);

        for (var i = 0; i < leg.OrderItemKeys.Count && i < order.Items.Count; i++)
        {
            var r = order.Items[i];
            if (!t.Items.TryGetValue(leg.OrderItemKeys[i], out var p))
                continue;
            p.Bought += r.PurchasedQuantity;
            p.GilSpent += r.TotalGilSpent;
            if (i < order.Request.Items.Count)
                p.LastCeiling = order.Request.Items[i].MaxUnitPrice;
            Observe(t, leg.Leg.World, r);
            p.Status = p.Remaining == 0 ? "Done"
                : $"{r.StoppedReason} on {leg.Leg.World.Name}";
            if (r.StoppedReason == StopReason.BudgetExceeded)
                budgetHit = true;
        }

        listings.Invalidate(leg.OrderItemKeys.Select(k => uint.Parse(k.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture)));

        switch (order.State)
        {
            case OrderState.Completed:
                leg.State = LegState.Done;
                leg.Message = $"Spent {order.TotalGilSpent:N0} gil.";
                break;
            case OrderState.Failed:
                leg.State = LegState.Failed;
                leg.Message = order.Shown;
                if (!t.VisitedWorldIds.Contains(worldId))
                {
                    t.BlockedWorldIds.Add(worldId);
                    t.Note($"Couldn't reach {leg.Leg.World.Name}: {order.Shown}");
                }
                break;
            default:
                leg.State = LegState.Failed;
                leg.Message = order.Shown;
                break;
        }

        if (budgetHit)
            SkipRemaining(t, "Gil budget reached.");

        Say(LegEndLine(leg.Leg.World.Name, leg.State, leg.Message, order.BoardNote));
    }

    /// <summary>The one line a finished stop gets.</summary>
    public static string LegEndLine(string world, LegState state, string? message, string? board)
    {
        var line = $"{world}: {Emptor.Logging.LogText.StateAndReason(state.ToString(), message ?? string.Empty)}";
        return string.IsNullOrWhiteSpace(board) ? line : $"{line} {board}";
    }

    // ---- re-planning ------------------------------------------------------------

    private TripRequest? replanRequest;

    /// <summary>The request a re-plan sends: what is still short, excluding only worlds that couldn't be reached.</summary>
    public static TripRequest ReplanRequest(Trip t, Func<uint, string?> worldName)
    {
        // Visited worlds stay in: the boards' own listings stand in for Universalis there.
        var exclude = t.BlockedWorldIds
            .Select(worldName).Where(n => n is not null).Cast<string>()
            .Concat(t.Request.ExcludeWorlds ?? new List<string>()).Distinct().ToList();
        var original = t.Request.Items.ToDictionary(i => i.Key);
        return new TripRequest
        {
            ClientRequestId = t.Request.ClientRequestId,
            Preset = t.Request.Preset,
            HopCostSameRegion = t.Request.HopCostSameRegion,
            HopCostCrossRegion = t.Request.HopCostCrossRegion,
            MaxStops = t.Request.MaxStops,
            MaxTripMinutes = t.Request.MaxTripMinutes,
            Regions = t.Request.Regions,
            ExcludeWorlds = exclude,
            SubtractInventory = false,
            PriceTolerancePercent = t.Request.PriceTolerancePercent,
            MaxListingAgeHours = t.Request.MaxListingAgeHours,
            EndLocation = t.EndLocation,
            City = t.Request.City,
            Refresh = true,
            Observed = new Dictionary<(uint World, uint Item), List<MarketListing>>(t.Observed),
            Items = t.Items.Values.Where(i => i.Remaining > 0).Select(i =>
            {
                original.TryGetValue(i.Key, out var o);
                return new TripRequestItem
                {
                    ItemId = i.ItemId, ItemName = i.Name, Quantity = i.Remaining, Quality = i.Quality,
                    MaxUnitPrice = o?.MaxUnitPrice ?? 0, Overshoot = o?.Overshoot ?? OvershootPolicy.Allow,
                    OvershootLimitPercent = o?.OvershootLimitPercent ?? 25, PinWorld = o?.PinWorld,
                };
            }).ToList(),
        };
    }

    private void StepReplan(Trip t)
    {
        if (t.CancelRequested) { Finish(TripState.Cancelled, "Cancelled."); return; }
        replanRequest ??= ReplanRequest(t, id => Worlds.ById(id)?.Name);

        var outcome = planner.Plan(replanRequest);
        if (outcome.State == PlanOutcomeState.Pending)
        {
            if (Elapsed > PlanTimeout)
            {
                t.Note("Re-plan: Universalis did not answer in time.");
                replanRequest = null;
                t.Replans = int.MaxValue / 2;
                Goto(Phase.EndTravel);
            }
            return;
        }

        t.Replans++;
        replanRequest = null;
        if (outcome.State == PlanOutcomeState.Error || outcome.Plan is null || outcome.Plan.Legs.Count == 0)
        {
            var why = outcome.Error ?? "no other world you can visit has them within your limits";
            t.Note($"Re-plan found nothing: {why}.");
            Say($"Couldn't find the missing items elsewhere ({why}).");
            ExplainShort(t, outcome.Plan, Log);
            t.Replans = int.MaxValue / 2; // nothing more to find this trip
            Goto(Phase.EndTravel);
            return;
        }

        foreach (var leg in outcome.Plan.Legs)
            t.Legs.Add(new TripLegRun { Leg = leg, FromReplan = true });
        ExplainShort(t, outcome.Plan, Log);
        t.Note($"Re-plan #{t.Replans}: added {outcome.Plan.Legs.Count} stop(s) ({string.Join(", ", outcome.Plan.Legs.Select(l => l.World.Name))}).");
        Say($"Added {outcome.Plan.Legs.Count} more stop(s): {string.Join(", ", outcome.Plan.Legs.Select(l => l.World.Name))}.");
        waitUntil = DateTime.UtcNow + HumanTiming.BetweenTripLegs();
        Goto(Phase.BetweenLegs);
    }

    // ---- end ------------------------------------------------------------------------

    /// <summary>Main aetheryte of a territory (its place name, for "/li tp"). Null for housing, instances, etc.</summary>
    public static string? AetheryteFor(uint territoryId)
    {
        if (territoryId == 0)
            return null;
        foreach (var a in Plugin.DataManager.GetExcelSheet<Aetheryte>())
        {
            if (!a.IsAetheryte || a.Territory.RowId != territoryId)
                continue;
            var name = a.PlaceName.ValueNullable?.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }
        return null;
    }

    private static string Summary(Trip t)
    {
        var want = t.Items.Values.Sum(i => i.ToBuy);
        var got = t.Items.Values.Sum(i => Math.Min(i.Bought, i.ToBuy));
        var stops = t.Legs.Count(l => l.State == LegState.Done);
        var text = $"Bought {got:N0}/{want:N0} on {stops} world(s) for {t.TotalGilSpent:N0} gil.";
        var missing = Missing(t);
        return missing.Count == 0 ? text
            : text + " Missing: " + string.Join("; ", missing.Select(m => $"{m.Item.Remaining:N0}x {m.Item.Name} ({m.Reason})")) + ".";
    }

    /// <summary>Every short item with why it is short (its re-plan reason, else worked out from what the boards showed).</summary>
    public static List<(TripItemProgress Item, string Reason)> Missing(Trip t)
        => t.Items.Values.Where(i => i.Remaining > 0)
            .Select(i => (i, i.MissingReason ?? ObservedListings.MissingReason(i.CheapestSeenPrice, i.CheapestSeenWorld,
                LimitOf(t, i), string.IsNullOrWhiteSpace(i.Status) || i.Status == "Planned" ? null : i.Status)))
            .ToList();

    /// <summary>The player's own max for the item, else the last limit a stop used.</summary>
    private static long LimitOf(Trip t, TripItemProgress p)
    {
        var own = t.Request.Items.Where(r => r.Key == p.Key).Select(r => r.MaxUnitPrice).DefaultIfEmpty(0).Max();
        return own > 0 ? own : p.LastCeiling;
    }

    /// <summary>Keep what the board showed for this item on this world, and the cheapest price seen so far.</summary>
    private static void Observe(Trip t, PlanWorld world, BuyItemResult r)
    {
        if (r.SeenListings is null)
            return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        t.Observed[(world.Id, r.ItemId)] = r.SeenListings
            .Select(s => new MarketListing(r.ItemId, world.Id, s.UnitPrice, s.Quantity, s.Hq, now,
                s.ListingId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();
        foreach (var p in t.Items.Values.Where(p => p.ItemId == r.ItemId))
        {
            // Prices on other worlds' boards stay valid; this board's latest read replaces its own.
            var seen = t.Observed.Where(o => o.Key.Item == r.ItemId)
                .SelectMany(o => o.Value.Where(l => p.Quality switch
                {
                    QualityFilter.HqOnly => l.Hq,
                    QualityFilter.NqOnly => !l.Hq,
                    _ => true,
                }))
                .OrderBy(l => l.UnitPrice).FirstOrDefault();
            p.CheapestSeenPrice = seen?.UnitPrice;
            p.CheapestSeenWorld = seen is null ? null : Worlds.ById(seen.WorldId)?.Name;
        }
    }

    /// <summary>After a re-plan, success or not: each still-short item gets its reason, a note and a log line.</summary>
    public static void ExplainShort(Trip t, TripPlan? plan, Action<string>? say)
    {
        foreach (var p in t.Items.Values.Where(i => i.Remaining > 0))
        {
            var planned = plan?.Legs.SelectMany(l => l.Items).Where(i => i.ItemId == p.ItemId && TripPlanningService.ToBuy(i.Quality) == p.Quality).Sum(i => i.Quantity) ?? 0;
            if (planned >= p.Remaining)
            {
                p.MissingReason = null;
                p.Status = "Re-planned";
                continue;
            }
            var u = plan?.Unplannable.FirstOrDefault(x => x.ItemId == p.ItemId);
            var reason = ObservedListings.MissingReason(p.CheapestSeenPrice, p.CheapestSeenWorld, LimitOf(t, p), u?.Reason);
            if (planned > 0)
                reason = $"only {planned:N0} of {p.Remaining:N0} found; {reason}";
            p.MissingReason = reason;
            p.Status = reason;
            t.Note($"{p.Name}: {reason}.");
            say?.Invoke($"{p.Name}: {reason}.");
        }
    }

    private void Finish(TripState state, string message)
    {
        var t = trip!;
        t.State = state;
        t.Message = message;
        t.FinishedUtc = DateTime.UtcNow;
        foreach (var (p, why) in Missing(t))
            p.MissingReason ??= why;
        Say($"Trip {state.ToString().ToLowerInvariant()}: {message}");
        var measured = LearnedTimings.EndTally();
        if (estimateUtc != default)
            t.Note(TimingReport.End((DateTime.UtcNow - estimateUtc).TotalSeconds, estimateSeconds, estimateParts, measured,
                Math.Clamp(t.Replans - estimateReplans, 0, Math.Max(0, Plugin.Instance.Configuration.MaxReplans))));
        estimateUtc = default;
        if (currentLeg?.OrderId is { } oid && currentLeg.Order is { IsTerminal: false })
            orders.Cancel(oid);
        currentLeg = null;
        replanRequest = null;
        trip = null;
        Goto(Phase.Idle);

        try { Plugin.ChatGui.Print($"[Emptor] Trip {state.ToString().ToLowerInvariant()}: {message}"); }
        catch { /* chat is best-effort */ }
        Plugin.Log.Information($"[Emptor] TRIP {t.TripId} {state} — {message}");
        TripFinished?.Invoke(t);
    }

    /// <summary>Trip log, log file (through the note) and the window.</summary>
    private void Say(string line)
    {
        if (trip is not null)
            trip.Note(line);
        else
            Emptor.Logging.EmptorLog.Info($"trip: {line}");
        Log?.Invoke(line);
    }

    private void Remember(Trip t)
    {
        remembered.Add(t);
        while (remembered.Count > MaxRemembered)
        {
            var old = remembered.FirstOrDefault(x => x.IsTerminal);
            if (old is null) break;
            remembered.Remove(old);
        }
    }
}
