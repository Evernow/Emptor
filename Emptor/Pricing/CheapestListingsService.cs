using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Pricing;

public enum CheapestState
{
    Ready,
    Pending,
    Failed,
}

/// <summary>
/// One item's listings across a region's data centres. <see cref="FailedDatacenters"/> lists the data
/// centres Universalis gave no answer for; when every one failed the state is <see cref="CheapestState.Failed"/>.
/// </summary>
public sealed record CheapestLookup(CheapestState State, List<Planning.MarketListing> Listings, DateTimeOffset FetchedUtc,
    List<string> FailedDatacenters);

/// <summary>
/// Listings for Emptor.GetCheapestPerWorld: one Universalis request per data centre (its cheapest
/// <see cref="ListingsPerDatacenter"/>), so every world's cheapest few are in the answer, not only
/// the region's cheapest overall. Its own cache, apart from the trip planner's shorter one.
/// </summary>
public sealed class CheapestListingsService : IDisposable
{
    /// <summary>Universalis's largest listings count per request.</summary>
    public const int ListingsPerDatacenter = 500;

    /// <summary>A refresh request refetches only answers at least this old, so callers can poll with it.</summary>
    public static readonly TimeSpan RefreshWindow = TimeSpan.FromSeconds(30);

    private readonly ListingService listings;

    public CheapestListingsService(UniversalisClient? client = null)
        => listings = new ListingService(client) { ListingsPerItem = ListingsPerDatacenter };

    public void Dispose() => listings.Dispose();

    /// <summary>Starts any missing fetches; pending until every data centre has answered or failed.</summary>
    public CheapestLookup Get(uint itemId, IReadOnlyCollection<string> datacenters, bool refresh)
    {
        var found = new List<Planning.MarketListing>();
        var failed = new List<string>();
        var fetched = DateTimeOffset.UtcNow;
        var pending = false;
        foreach (var dc in datacenters)
        {
            var r = listings.Get(new[] { itemId }, new[] { dc }, refresh, RefreshWindow);
            if (r.Ready.TryGetValue(itemId, out var m))
            {
                found.AddRange(m.Listings);
                if (m.FetchedUtc < fetched)
                    fetched = m.FetchedUtc;
            }
            else if (r.Pending.Count > 0)
            {
                pending = true;
            }
            else
            {
                failed.Add(dc);
            }
        }

        var state = pending ? CheapestState.Pending
            : datacenters.Count > 0 && failed.Count == datacenters.Count ? CheapestState.Failed
            : CheapestState.Ready;
        return new CheapestLookup(state, found, fetched, failed);
    }
}
