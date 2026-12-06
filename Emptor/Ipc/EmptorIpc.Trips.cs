using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Dalamud.Plugin.Ipc;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Planning;

namespace Emptor.Ipc;

/// <summary>Shopping-trip gates (API v6). Same conventions: JSON strings, never throw.</summary>
public sealed partial class EmptorIpc
{
    private const int MaxRememberedPlans = 20;

    private readonly TripPlanningService tripPlanner;
    private readonly TripRunner trips;
    private readonly Dictionary<string, PlanOutcome> plans = new();
    private readonly List<string> planOrder = new();

    private ICallGateProvider<string, string> parseList = null!;
    private ICallGateProvider<string, string> planTrip = null!;
    private ICallGateProvider<string, string> estimateTrip = null!;
    private ICallGateProvider<string, string> submitTrip = null!;
    private ICallGateProvider<string, string> getTrip = null!;
    private ICallGateProvider<string, bool> pauseTrip = null!;
    private ICallGateProvider<string, bool> resumeTrip = null!;
    private ICallGateProvider<string, bool> cancelTrip = null!;
    private ICallGateProvider<string, object?> tripCompleted = null!;

    private void RegisterTrips()
    {
        var pi = Plugin.PluginInterface;
        parseList = pi.GetIpcProvider<string, string>("Emptor.ParseList");
        planTrip = pi.GetIpcProvider<string, string>("Emptor.PlanTrip");
        estimateTrip = pi.GetIpcProvider<string, string>("Emptor.EstimateTrip");
        submitTrip = pi.GetIpcProvider<string, string>("Emptor.SubmitTrip");
        getTrip = pi.GetIpcProvider<string, string>("Emptor.GetTrip");
        pauseTrip = pi.GetIpcProvider<string, bool>("Emptor.PauseTrip");
        resumeTrip = pi.GetIpcProvider<string, bool>("Emptor.ResumeTrip");
        cancelTrip = pi.GetIpcProvider<string, bool>("Emptor.CancelTrip");
        tripCompleted = pi.GetIpcProvider<string, object?>("Emptor.TripCompleted");

        parseList.RegisterFunc(ParseList);
        planTrip.RegisterFunc(PlanTrip);
        estimateTrip.RegisterFunc(EstimateTrip);
        submitTrip.RegisterFunc(SubmitTrip);
        getTrip.RegisterFunc(GetTrip);
        pauseTrip.RegisterFunc(trips.Pause);
        resumeTrip.RegisterFunc(trips.Resume);
        cancelTrip.RegisterFunc(trips.Cancel);
        trips.TripFinished += OnTripFinished;
    }

    private void UnregisterTrips()
    {
        trips.TripFinished -= OnTripFinished;
        parseList.UnregisterFunc();
        planTrip.UnregisterFunc();
        estimateTrip.UnregisterFunc();
        submitTrip.UnregisterFunc();
        getTrip.UnregisterFunc();
        pauseTrip.UnregisterFunc();
        resumeTrip.UnregisterFunc();
        cancelTrip.UnregisterFunc();
    }

    private void OnTripFinished(Trip t)
    {
        try { tripCompleted.SendMessage(t.TripId); }
        catch (Exception ex) { Plugin.Log.Warning(ex, "[Emptor] TripCompleted IPC notify failed."); }
    }

    // ---- handlers ------------------------------------------------------------

    /// <summary>Raw pasted text (or <c>{"text": "…"}</c>) → what Emptor understood.</summary>
    private static string ParseList(string input)
    {
        var text = input ?? string.Empty;
        if (text.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    text = t.GetString() ?? string.Empty;
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { error = $"Invalid JSON: {ex.Message}" }, JsonOpts);
            }
        }

        var r = ListParser.Parse(text, GameItemLookup.Instance);
        var dto = new
        {
            format = r.Format,
            items = r.Items().Select(i => new { itemId = i.ItemId, itemName = i.Name, quantity = i.Quantity, hq = i.Hq }).ToList(),
            sections = r.Sections.Select(s => new { name = s.Name, includedByDefault = s.IncludedByDefault, itemLines = s.ItemLines }).ToList(),
            lines = r.Lines.Select(l => new
            {
                line = l.LineNumber,
                text = l.Text,
                quantity = l.Quantity,
                hq = l.Hq,
                section = l.Section,
                status = l.Match.Status.ToString(),
                itemId = l.Match.ItemId == 0 ? (uint?)null : l.Match.ItemId,
                itemName = string.IsNullOrEmpty(l.Match.Name) ? null : l.Match.Name,
                candidates = l.Match.Candidates?.Select(c => new { itemId = c.Id, itemName = c.Name }).ToList(),
            }).ToList(),
        };
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    private string PlanTrip(string requestJson)
        => PlanAndReply(requestJson, o => ToPlanDto(o));

    /// <summary>
    /// Same input as PlanTrip (or <c>{"planId": "…"}</c> for a plan you already have);
    /// replies with only the cost and time estimate. Nothing is bought or moved.
    /// </summary>
    private string EstimateTrip(string requestJson)
    {
        if (TryPlanId(requestJson) is { } planId)
        {
            return plans.TryGetValue(planId, out var known)
                ? JsonSerializer.Serialize(ToEstimateReply(known), JsonOpts)
                : TripRejected($"No plan with id '{planId}' (plans are kept for the last {MaxRememberedPlans} PlanTrip/EstimateTrip calls).");
        }
        return PlanAndReply(requestJson, ToEstimateReply);
    }

    private static string? TryPlanId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && !doc.RootElement.TryGetProperty("items", out _)
                && doc.RootElement.TryGetProperty("planId", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private string PlanAndReply(string requestJson, Func<PlanOutcome, object> shape)
    {
        if (!TryReadTrip(requestJson, out var request, out var error))
            return TripRejected(error!);

        var outcome = tripPlanner.Plan(request!);
        switch (outcome.State)
        {
            case PlanOutcomeState.Pending:
                return JsonSerializer.Serialize(new { state = "pending", pending = outcome.Pending }, JsonOpts);
            case PlanOutcomeState.Error:
                return TripRejected(outcome.Error ?? "Could not plan.");
        }

        var id = outcome.Plan!.PlanId;
        plans[id] = outcome;
        planOrder.Add(id);
        while (planOrder.Count > MaxRememberedPlans)
        {
            plans.Remove(planOrder[0]);
            planOrder.RemoveAt(0);
        }
        return JsonSerializer.Serialize(shape(outcome), JsonOpts);
    }

    private string SubmitTrip(string requestJson)
    {
        string? planId = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(requestJson) ? "{}" : requestJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("planId", out var p) && p.ValueKind == JsonValueKind.String)
                planId = p.GetString();
        }
        catch (Exception ex)
        {
            return TripRejected($"Invalid request JSON: {ex.Message}");
        }

        if (planId is not null)
        {
            if (!plans.TryGetValue(planId, out var outcome))
                return TripRejected($"No plan with id '{planId}' (plans are kept for the last {MaxRememberedPlans} PlanTrip calls).");
            var onlyLeg = -1;
            try
            {
                using var doc = JsonDocument.Parse(requestJson);
                if (doc.RootElement.TryGetProperty("onlyLeg", out var ol) && ol.TryGetInt32(out var n))
                    onlyLeg = n;
            }
            catch { /* already parsed once */ }
            var t = trips.Submit(outcome.Request, outcome, fromUi: false, onlyLeg);
            return JsonSerializer.Serialize(ToTripDto(t), JsonOpts);
        }

        if (!TryReadTrip(requestJson, out var request, out var error))
            return TripRejected(error!);
        var trip = trips.Submit(request!, null, fromUi: false);
        return JsonSerializer.Serialize(ToTripDto(trip), JsonOpts);
    }

    private string GetTrip(string tripId)
    {
        var t = trips.Get(tripId ?? string.Empty);
        return t is null
            ? TripRejected($"No trip with id '{tripId}'.")
            : JsonSerializer.Serialize(ToTripDto(t), JsonOpts);
    }

    private static string TripRejected(string message)
        => JsonSerializer.Serialize(new { state = "rejected", message }, JsonOpts);

    // ---- request parsing -------------------------------------------------------

    private sealed class TripRequestDto
    {
        public string? ClientRequestId { get; set; }
        public List<TripItemDto>? Items { get; set; }
        public string? Preset { get; set; }
        public long? HopCostSameRegion { get; set; }
        public long? HopCostCrossRegion { get; set; }
        public int? MaxStops { get; set; }
        public int? MaxTripMinutes { get; set; }
        public List<string>? Regions { get; set; }
        public List<string>? ExcludeWorlds { get; set; }
        public bool? SubtractInventory { get; set; }
        public long? TotalGilBudget { get; set; }
        public int? PriceTolerancePercent { get; set; }
        public int? MaxListingAgeHours { get; set; }
        public string? EndLocation { get; set; }
        public string? IfCantReturn { get; set; }
        public string? City { get; set; }
        public bool? Refresh { get; set; }
    }

    private sealed class TripItemDto
    {
        public uint? ItemId { get; set; }
        public string? ItemName { get; set; }
        public int Quantity { get; set; }
        public string? Quality { get; set; }
        public long? MaxUnitPrice { get; set; }
        public string? Overshoot { get; set; }
        public int? OvershootLimitPercent { get; set; }
        public string? PinWorld { get; set; }
    }

    private static bool TryReadTrip(string json, out TripRequest? request, out string? error)
    {
        request = null;
        TripRequestDto? dto;
        try { dto = JsonSerializer.Deserialize<TripRequestDto>(json, JsonOpts); }
        catch (Exception ex) { error = $"Invalid request JSON: {ex.Message}"; return false; }

        if (dto?.Items is not { Count: > 0 }) { error = "Request had no items."; return false; }

        TripPreset? preset = null;
        if (!string.IsNullOrWhiteSpace(dto.Preset))
        {
            preset = ParsePreset(dto.Preset);
            if (preset is null) { error = $"Unknown preset '{dto.Preset}'. Known: cheapest, balanced, fewestStops, stayHere, custom."; return false; }
        }

        TripEndLocation? end = null;
        if (!string.IsNullOrWhiteSpace(dto.EndLocation))
        {
            end = ParseEnd(dto.EndLocation);
            if (end is null) { error = $"Unknown endLocation '{dto.EndLocation}'. Known: startLocation, stayWhereFinished, homeWorld, home, freeCompany, apartment."; return false; }
        }

        ReturnFallback? fallback = null;
        if (!string.IsNullOrWhiteSpace(dto.IfCantReturn))
        {
            fallback = ParseFallback(dto.IfCantReturn);
            if (fallback is null) { error = $"Unknown ifCantReturn '{dto.IfCantReturn}'. Known: stay, homePoint."; return false; }
        }

        if (!string.IsNullOrWhiteSpace(dto.City) && MarketCities.Resolve(dto.City) is null)
        { error = $"Unknown city '{dto.City}'. Known: {MarketCities.KnownKeys()}."; return false; }

        foreach (var w in (dto.ExcludeWorlds ?? new()).Where(w => Worlds.Resolve(w) is null))
        { error = $"Unknown world '{w}' in excludeWorlds."; return false; }
        foreach (var r in (dto.Regions ?? new()).Where(r => RegionRules.IdOf(r) == 0))
        { error = $"Unknown region '{r}'. Known: North-America, Europe, Japan, Oceania."; return false; }

        var req = new TripRequest
        {
            ClientRequestId = dto.ClientRequestId,
            Preset = preset,
            HopCostSameRegion = dto.HopCostSameRegion,
            HopCostCrossRegion = dto.HopCostCrossRegion,
            MaxStops = dto.MaxStops,
            MaxTripMinutes = dto.MaxTripMinutes,
            Regions = dto.Regions,
            ExcludeWorlds = dto.ExcludeWorlds,
            SubtractInventory = dto.SubtractInventory,
            TotalGilBudget = dto.TotalGilBudget,
            PriceTolerancePercent = dto.PriceTolerancePercent,
            MaxListingAgeHours = dto.MaxListingAgeHours,
            EndLocation = end,
            IfCantReturn = fallback,
            City = MarketCities.Resolve(dto.City)?.Key,
            Refresh = dto.Refresh ?? false,
        };

        foreach (var i in dto.Items)
        {
            if (i.Quantity < 0 || i.MaxUnitPrice < 0) { error = "quantity and maxUnitPrice must be >= 0."; return false; }
            var id = i.ItemId ?? 0u;
            if (id == 0 && !string.IsNullOrWhiteSpace(i.ItemName))
            {
                var m = GameItemLookup.Instance.ByName(i.ItemName!);
                id = m.Status == MatchStatus.Matched ? m.ItemId : ItemResolver.ResolveExact(i.ItemName!);
            }
            if (id == 0) { error = $"Could not resolve item '{i.ItemName ?? i.ItemId?.ToString(CultureInfo.InvariantCulture) ?? "?"}'."; return false; }
            if (!ItemResolver.IsMarketable(id)) { error = $"Item {id} is not marketable."; return false; }
            if (!string.IsNullOrWhiteSpace(i.PinWorld) && Worlds.Resolve(i.PinWorld) is null) { error = $"Unknown world '{i.PinWorld}' in pinWorld."; return false; }
            req.Items.Add(new TripRequestItem
            {
                ItemId = id,
                ItemName = ItemResolver.GetName(id),
                Quantity = i.Quantity,
                Quality = ParseQuality(i.Quality),
                MaxUnitPrice = i.MaxUnitPrice ?? 0,
                Overshoot = ParseOvershoot(i.Overshoot),
                OvershootLimitPercent = i.OvershootLimitPercent ?? 25,
                PinWorld = i.PinWorld,
            });
        }

        request = req;
        error = null;
        return true;
    }

    public static TripPreset? ParsePreset(string s) => s.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "") switch
    {
        "cheapest" => TripPreset.Cheapest,
        "balanced" => TripPreset.Balanced,
        "fewest" or "fewesthops" or "feweststops" => TripPreset.FewestStops,
        "stayhere" or "stay" or "here" => TripPreset.StayHere,
        "custom" => TripPreset.Custom,
        _ => null,
    };

    public static ReturnFallback? ParseFallback(string s) => s.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "") switch
    {
        "stay" or "staywherefinished" or "none" => ReturnFallback.Stay,
        "homepoint" or "return" or "home" => ReturnFallback.HomePoint,
        _ => null,
    };

    public static TripEndLocation? ParseEnd(string s) => s.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "") switch
    {
        "start" or "startlocation" or "wherestarted" => TripEndLocation.StartLocation,
        "stay" or "staywherefinished" or "none" => TripEndLocation.StayWhereFinished,
        "homeworld" => TripEndLocation.HomeWorld,
        "home" or "house" => TripEndLocation.Home,
        "fc" or "freecompany" => TripEndLocation.FreeCompany,
        "apartment" or "apt" => TripEndLocation.Apartment,
        _ => null,
    };

    // ---- reply shapes ------------------------------------------------------------

    private static string Lower(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

    private static object LegItemDto(LegItem i) => new
    {
        itemId = i.ItemId,
        itemName = i.Name,
        quantity = i.Quantity,
        expectedUnits = i.ExpectedUnits,
        quality = Lower(TripPlanningService.ToBuy(i.Quality) switch { QualityFilter.HqOnly => "hq", QualityFilter.NqOnly => "nq", _ => "either" }),
        maxUnitPrice = i.MaxUnitPrice,
        plannedGil = i.PlannedGil,
        cheapestUnitPrice = i.CheapestUnitPrice,
        highestUnitPrice = i.HighestUnitPrice,
        oldestAgeHours = Math.Round(i.OldestAgeHours, 2),
        confidence = Lower(i.Confidence.ToString()),
        backupWorld = i.BackupWorldId == 0 ? null : Worlds.ById(i.BackupWorldId)?.Name,
    };

    /// <summary>A ready Emptor.SubmitOrder body, or null when SubmitOrder's (v5) world rule rejects the leg's world.</summary>
    private static object? LegRequestDto(TripLeg leg)
        => Worlds.ById(leg.World.Id) is { } w && Worlds.IsReachableV5(w) ? LegRequestBody(leg) : null;

    private static object LegRequestBody(TripLeg leg) => new
    {
        world = leg.World.Name,
        items = leg.Items.Select(i => new
        {
            itemId = i.ItemId,
            quantity = i.Quantity,
            maxUnitPrice = i.MaxUnitPrice,
            quality = TripPlanningService.ToBuy(i.Quality) switch { QualityFilter.HqOnly => "hq", QualityFilter.NqOnly => "nq", _ => "either" },
            overshoot = Lower(TripPlanningService.ToBuy(i.Overshoot).ToString()),
            overshootLimitPercent = i.OvershootLimitPercent,
        }).ToList(),
    };

    private static object ItemProgressDto(TripItemProgress p) => new
    {
        itemId = p.ItemId,
        itemName = p.Name,
        quality = p.Quality switch { QualityFilter.HqOnly => "hq", QualityFilter.NqOnly => "nq", _ => "either" },
        requested = p.Requested,
        owned = p.Owned,
        toBuy = p.ToBuy,
        bought = p.Bought,
        gilSpent = p.GilSpent,
        plannedGil = p.PlannedGil,
        status = p.Status,
        missingReason = p.Remaining > 0 ? p.MissingReason : null,
    };

    private static object? EstimateDto(TripEstimate? e) => e is null ? null : new
    {
        itemsGil = e.ItemsGil,
        taxGil = e.TaxGil,
        totalGil = e.TotalGil,
        highGil = e.HighGil,
        stayHereGil = e.StayHereGil,
        savings = e.Savings,
        staleShare = Math.Round(e.StaleShare, 3),
        stops = e.Stops,
        worldVisits = e.WorldVisits,
        worldHops = e.WorldHops,
        crossRegionHops = e.CrossRegionHops,
        itemSearches = e.ItemSearches,
        purchases = e.Purchases,
        missingItems = e.MissingItems,
        missingUnits = e.MissingUnits,
        durationSeconds = (int)e.Duration.TotalSeconds,
        durationText = TripEstimator.FormatDuration(e.Duration),
        returnRoute = e.ReturnRoute,
        returnGil = e.ReturnGil,
    };

    private static object ToEstimateReply(PlanOutcome o)
    {
        long gil = 0;
        try { gil = GameState.GetGil(); } catch { /* not logged in */ }
        return new
        {
            state = "ready",
            planId = o.Plan!.PlanId,
            startWorld = o.Plan.StartWorld.Name,
            endLocation = Lower(o.EndLocation.ToString()),
            gilOnHand = gil,
            gilAfter = gil - (o.Estimate?.TotalGil ?? o.Plan.TotalGil),
            canAfford = gil >= (o.Estimate?.TotalGil ?? o.Plan.TotalGil),
            bagSlotsNeeded = TripPlanningService.SlotsNeeded(o.Plan),
            estimate = EstimateDto(o.Estimate),
            items = o.Items.Values.Select(i => new { itemId = i.ItemId, itemName = i.Name, toBuy = i.ToBuy, plannedGil = i.PlannedGil }).ToList(),
            unplannable = o.Plan.Unplannable.Select(u => new { itemId = u.ItemId, itemName = u.Name, missingQuantity = u.MissingQuantity, reason = u.Reason }).ToList(),
            warnings = o.Plan.Warnings,
        };
    }

    private static object ToPlanDto(PlanOutcome o)
    {
        var p = o.Plan!;
        return new
        {
            state = "ready",
            planId = p.PlanId,
            startWorld = p.StartWorld.Name,
            endLocation = Lower(o.EndLocation.ToString()),
            totalGil = p.TotalGil,
            stayHereGil = p.StayHereGil,
            savings = p.StayHereGil is { } s ? s - p.TotalGil : (long?)null,
            stops = p.Stops,
            worldHops = p.WorldHops,
            crossRegionHops = p.CrossRegionHops,
            bagSlotsNeeded = TripPlanningService.SlotsNeeded(p),
            estimate = EstimateDto(o.Estimate),
            legs = p.Legs.Select((l, n) => new
            {
                world = l.World.Name,
                datacenter = l.World.Datacenter,
                region = l.World.Region,
                plannedGil = l.PlannedGil,
                items = l.Items.Select(LegItemDto).ToList(),
                request = LegRequestDto(l),
                requestNote = LegRequestDto(l) is null
                    ? $"{l.World.Name} is outside Emptor.SubmitOrder's world rule; run this leg with Emptor.SubmitTrip {{\"planId\":\"{p.PlanId}\",\"onlyLeg\":{n}}}."
                    : null,
            }).ToList(),
            unplannable = p.Unplannable.Select(u => new { itemId = u.ItemId, itemName = u.Name, missingQuantity = u.MissingQuantity, reason = u.Reason }).ToList(),
            items = o.Items.Values.Select(ItemProgressDto).ToList(),
            warnings = p.Warnings,
        };
    }

    private object ToTripDto(Trip t)
    {
        var left = trips.RemainingSeconds(t);
        return ToTripDto(t, left is { } s ? (int)Math.Round(s) : null,
            left is { } r ? DateTime.UtcNow.AddSeconds(r).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    private static object ToTripDto(Trip t, int? remainingSeconds, string? etaUtc) => new
    {
        tripId = t.TripId,
        remainingSeconds,
        etaUtc,
        clientRequestId = t.ClientRequestId,
        state = t.State.ToString().ToLowerInvariant(),
        message = t.Message,
        startedUtc = t.StartedUtc,
        finishedUtc = t.FinishedUtc,
        endLocation = Lower(t.EndLocation.ToString()),
        startedAt = t.Anchor?.Describe(),
        returnNote = t.ReturnNote,
        totalGilSpent = t.TotalGilSpent,
        plannedGil = t.Plan?.TotalGil,
        replans = Math.Min(t.Replans, 99),
        legs = t.Legs.Select(l => new
        {
            world = l.Leg.World.Name,
            datacenter = l.Leg.World.Datacenter,
            region = l.Leg.World.Region,
            state = l.State.ToString().ToLowerInvariant(),
            message = l.Message,
            orderId = l.OrderId,
            plannedGil = l.Leg.PlannedGil,
            fromReplan = l.FromReplan,
            items = l.Leg.Items.Select(LegItemDto).ToList(),
        }).ToList(),
        items = t.Items.Values.Select(ItemProgressDto).ToList(),
        missing = TripRunner.Missing(t).Where(m => t.IsTerminal || m.Item.MissingReason is not null).Select(m => new
        {
            itemId = m.Item.ItemId, name = m.Item.Name, wanted = m.Item.ToBuy, bought = m.Item.Bought, reason = m.Reason,
            cheapestSeenPrice = m.Item.CheapestSeenPrice, cheapestSeenWorld = m.Item.CheapestSeenWorld,
        }).ToList(),
        unplannable = t.Plan?.Unplannable.Select(u => new { itemId = u.ItemId, itemName = u.Name, missingQuantity = u.MissingQuantity, reason = u.Reason }).ToList(),
        log = t.Log.TakeLast(40).ToList(),
    };
}
