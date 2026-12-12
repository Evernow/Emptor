using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Planning;

/// <summary>One listing in a world's cheapest few.</summary>
public sealed record CheapListing(long UnitPrice, int Quantity, bool Hq, long GilWithTax, long LastReviewUnixMs);

/// <summary>One world and its cheapest listings, cheapest first.</summary>
public sealed record WorldCheapListings(uint WorldId, string World, IReadOnlyList<CheapListing> Listings);

/// <summary>
/// Each world's cheapest few listings of one item (Emptor.GetCheapestPerWorld). Pure.
/// </summary>
public static class WorldCheapest
{
    public const int DefaultPerWorld = 3;
    public const int MaxPerWorld = 20;

    /// <summary>
    /// What buying the whole listing costs: price times quantity plus the market tax,
    /// rounded down as the game does (54,999 at 5% costs 57,748).
    /// </summary>
    public static long GilWithTax(long unitPrice, int quantity, double taxPercent)
    {
        var gil = unitPrice * quantity;
        var rate = (decimal)Math.Clamp(taxPercent, 0, 50);
        return gil + (long)decimal.Floor(gil * rate / 100m);
    }

    /// <summary>
    /// For every world in <paramref name="worlds"/> (id to name) that has listings: its
    /// <paramref name="perWorld"/> cheapest by unit price, then by total cost, newest first on a tie.
    /// Worlds come cheapest first (by their cheapest unit price), then by name. Listings on
    /// worlds outside <paramref name="worlds"/> are left out; a listing id seen twice counts once.
    /// </summary>
    public static List<WorldCheapListings> Build(IEnumerable<MarketListing> listings, IReadOnlyDictionary<uint, string> worlds,
        int perWorld, double taxPercent)
    {
        perWorld = Math.Clamp(perWorld, 1, MaxPerWorld);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return listings
            .Where(l => l.UnitPrice > 0 && l.Quantity > 0 && worlds.ContainsKey(l.WorldId))
            .Where(l => l.ListingId is null || seen.Add(l.ListingId))
            .GroupBy(l => l.WorldId)
            .Select(g => new WorldCheapListings(g.Key, worlds[g.Key], g
                .Select(l => new CheapListing(l.UnitPrice, l.Quantity, l.Hq, GilWithTax(l.UnitPrice, l.Quantity, taxPercent), l.LastReviewUnixMs))
                .OrderBy(l => l.UnitPrice).ThenBy(l => l.GilWithTax).ThenByDescending(l => l.LastReviewUnixMs).ThenBy(l => l.Hq)
                .Take(perWorld)
                .ToList()))
            .OrderBy(w => w.Listings[0].UnitPrice).ThenBy(w => w.World, StringComparer.Ordinal)
            .ToList();
    }
}
