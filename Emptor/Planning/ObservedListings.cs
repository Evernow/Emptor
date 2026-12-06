using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Emptor.Planning;

/// <summary>
/// What a trip's boards really showed, and why an item is still missing. Pure.
/// A re-plan uses the observed listings in place of Universalis for an item on a
/// world whose board showed it; an empty observation drops that world for the item.
/// </summary>
public static class ObservedListings
{
    public static IEnumerable<MarketListing> Overlay(IEnumerable<MarketListing> universalis,
        IReadOnlyDictionary<(uint World, uint Item), List<MarketListing>>? observed)
    {
        if (observed is null || observed.Count == 0)
            return universalis;
        return universalis.Where(l => !observed.ContainsKey((l.WorldId, l.ItemId)))
            .Concat(observed.Values.SelectMany(v => v));
    }

    /// <summary>
    /// Why an item is still short: the board price against the limit first, then the
    /// planner's reason, else no listings anywhere the trip may go.
    /// </summary>
    public static string MissingReason(long? cheapestSeen, string? seenWorld, long limit, string? plannerReason)
    {
        var inv = CultureInfo.InvariantCulture;
        if (cheapestSeen is { } c && limit > 0 && c > limit)
            return string.Format(inv, "cheapest seen {0:N0} on {1}, above your limit of {2:N0}", c, seenWorld ?? "a board", limit);
        var planner = Sentence(plannerReason);
        if (planner is not null)
            return cheapestSeen is { } s
                ? string.Format(inv, "{0}; cheapest seen {1:N0} on {2}", planner, s, seenWorld ?? "a board")
                : planner;
        if (cheapestSeen is { } seen)
            return string.Format(inv, "cheapest seen {0:N0} on {1}, but not enough was listed", seen, seenWorld ?? "a board");
        return "no listings on any reachable world";
    }

    private static string? Sentence(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return null;
        s = s.Trim().TrimEnd('.');
        return s.Length == 0 ? null : char.ToLowerInvariant(s[0]) + s[1..];
    }
}
