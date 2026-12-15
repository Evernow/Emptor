using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Dalamud.Plugin.Ipc;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Pricing;

namespace Emptor.Ipc;

/// <summary>Each world's cheapest listings across a region (API v7). Same conventions: JSON strings, never throw.</summary>
public sealed partial class EmptorIpc
{
    private readonly CheapestListingsService cheapest;
    private ICallGateProvider<string, string> getCheapestPerWorld = null!;

    private void RegisterCheapest()
    {
        getCheapestPerWorld = Plugin.PluginInterface.GetIpcProvider<string, string>("Emptor.GetCheapestPerWorld");
        getCheapestPerWorld.RegisterFunc(GetCheapestPerWorld);
    }

    private void UnregisterCheapest() => getCheapestPerWorld.UnregisterFunc();

    private sealed class CheapestRequestDto
    {
        public uint? ItemId { get; set; }
        public string? ItemName { get; set; }
        public string? Region { get; set; }
        public int? PerWorld { get; set; }
        public bool? Refresh { get; set; }
    }

    /// <summary>
    /// <c>{"itemId": n, "region": "North-America"?, "perWorld": 3?, "refresh": false?}</c> → each world's
    /// cheapest listings in that region, <c>{"state":"pending"}</c> while Universalis answers, or a rejection.
    /// </summary>
    private string GetCheapestPerWorld(string requestJson)
    {
        try
        {
            return CheapestPerWorld(requestJson);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] GetCheapestPerWorld failed.");
            return TripRejected($"Could not look up listings: {ex.Message}");
        }
    }

    private string CheapestPerWorld(string requestJson)
    {
        CheapestRequestDto? dto;
        try { dto = JsonSerializer.Deserialize<CheapestRequestDto>(string.IsNullOrWhiteSpace(requestJson) ? "{}" : requestJson, JsonOpts); }
        catch (Exception ex) { return TripRejected($"Invalid request JSON: {ex.Message}"); }
        dto ??= new CheapestRequestDto();

        var id = dto.ItemId ?? 0u;
        if (id == 0 && !string.IsNullOrWhiteSpace(dto.ItemName))
            id = ItemResolver.ResolveExact(dto.ItemName!);
        if (id == 0)
            return TripRejected(dto.ItemId is null && string.IsNullOrWhiteSpace(dto.ItemName)
                ? "Request had no itemId."
                : $"Could not resolve item '{dto.ItemName ?? dto.ItemId?.ToString(CultureInfo.InvariantCulture)}'.");
        if (!ItemResolver.IsMarketable(id))
            return TripRejected($"Item {id} is not marketable.");

        var perWorld = dto.PerWorld ?? WorldCheapest.DefaultPerWorld;
        if (perWorld is < 1 or > WorldCheapest.MaxPerWorld)
            return TripRejected($"perWorld must be 1 to {WorldCheapest.MaxPerWorld}.");

        uint region;
        if (string.IsNullOrWhiteSpace(dto.Region))
        {
            region = Worlds.CurrentWorld()?.RegionId ?? 0;
            if (region == 0)
                return TripRejected("Not logged in: name a region.");
        }
        else
        {
            region = RegionRules.IdOf(dto.Region);
            if (region == 0)
                return TripRejected($"Unknown region '{dto.Region}'. Known: North-America, Europe, Japan, Oceania.");
        }

        var worlds = Worlds.AllPublic().Where(w => w.RegionId == region).ToDictionary(w => w.Id, w => w.Name);
        var datacenters = Worlds.DatacentersInRegion(region);
        if (datacenters.Count == 0)
            return TripRejected($"No public worlds in {RegionRules.NameOf(region)}.");

        var look = cheapest.Get(id, datacenters, dto.Refresh ?? false);
        switch (look.State)
        {
            case CheapestState.Pending:
                return JsonSerializer.Serialize(new { state = "pending" }, JsonOpts);
            case CheapestState.Failed:
                return TripRejected($"Universalis had no answer for {RegionRules.NameOf(region)}. Try again in a minute.");
        }

        var tax = Plugin.Instance.Configuration.MarketTaxPercent;
        var now = DateTime.UtcNow;
        var reply = new
        {
            state = "ready",
            itemId = id,
            region = RegionRules.NameOf(region),
            fetchedUnixMs = look.FetchedUtc.ToUnixTimeMilliseconds(),
            worlds = WorldCheapest.Build(look.Listings, worlds, perWorld, tax).Select(w => new
            {
                world = w.World,
                worldId = w.WorldId,
                visitorsRefusedUntilUnixMs = WorldCongestion.RefusedUntil(w.WorldId, now) is { } until
                    ? new DateTimeOffset(until, TimeSpan.Zero).ToUnixTimeMilliseconds()
                    : (long?)null,
                listings = w.Listings.Select(l => new
                {
                    unitPrice = l.UnitPrice,
                    quantity = l.Quantity,
                    hq = l.Hq,
                    gilWithTax = l.GilWithTax,
                    lastReviewUnixMs = l.LastReviewUnixMs,
                }).ToList(),
            }).ToList(),
            warnings = look.FailedDatacenters.Count == 0
                ? null
                : new List<string> { $"Universalis had no answer for {string.Join(", ", look.FailedDatacenters)}; those worlds are missing." },
        };
        return JsonSerializer.Serialize(reply, JsonOpts);
    }
}
