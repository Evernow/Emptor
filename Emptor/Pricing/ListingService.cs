using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emptor.Planning;

namespace Emptor.Pricing;

/// <summary>Listings for one item across every requested region.</summary>
public sealed class MergedListings
{
    public uint ItemId { get; init; }
    public List<MarketListing> Listings { get; init; } = new();
    public double? SaleVelocity { get; init; }
    public double? NqSaleVelocity { get; init; }
    public double? HqSaleVelocity { get; init; }
    /// <summary>When Universalis answered: the oldest of the merged locations' fetches.</summary>
    public DateTimeOffset FetchedUtc { get; init; }
}

public sealed record ListingLookup(Dictionary<uint, MergedListings> Ready, List<uint> Pending, List<uint> Failed);

/// <summary>
/// Per-listing Universalis data for trip planning. One request per region per
/// 100 items, cached briefly (listings go stale far faster than averages), and
/// fetched in the background: callers poll, like <see cref="PriceService"/>.
/// </summary>
public sealed class ListingService : IDisposable
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(1);
    private const int BatchSize = 100;

    /// <summary>Cheapest listings kept per item per region — several times any sane quantity.</summary>
    public int ListingsPerItem { get; set; } = 60;

    private readonly UniversalisClient client;
    private readonly bool ownsClient;
    private readonly ConcurrentDictionary<(string Region, uint Item), (DateTimeOffset Expiry, ItemListings? Data, DateTimeOffset Fetched)> cache = new();
    private readonly ConcurrentDictionary<string, Task> inflight = new();
    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim oneAtATime = new(1, 1);

    public ListingService(UniversalisClient? client = null)
    {
        this.client = client ?? new UniversalisClient();
        ownsClient = client is null;
    }

    public void Dispose()
    {
        cts.Cancel();
        if (ownsClient)
            client.Dispose();
        cts.Dispose();
    }

    /// <summary>
    /// Ready items, items still being fetched, and items Universalis failed on.
    /// Starts any missing fetches. <paramref name="regions"/> are Universalis
    /// location names ("North-America", …) or DC / world names.
    /// With <paramref name="refreshOlderThan"/>, <paramref name="refresh"/> refetches only answers
    /// at least that old, so a caller can poll with the same refresh request without refetching forever.
    /// </summary>
    public ListingLookup Get(IReadOnlyCollection<uint> itemIds, IReadOnlyCollection<string> regions, bool refresh = false,
        TimeSpan? refreshOlderThan = null)
    {
        var ready = new Dictionary<uint, MergedListings>();
        var pending = new List<uint>();
        var failed = new List<uint>();
        var now = DateTimeOffset.UtcNow;

        foreach (var region in regions)
        {
            var toFetch = new List<uint>();
            foreach (var id in itemIds.Distinct())
            {
                var key = (region, id);
                var cached = cache.TryGetValue(key, out var hit);
                var force = refresh && (refreshOlderThan is not { } age || !cached || now - hit.Fetched >= age);
                if (force || !cached || hit.Expiry <= now)
                {
                    if (force)
                        cache.TryRemove(key, out _);
                    toFetch.Add(id);
                }
            }
            for (var i = 0; i < toFetch.Count; i += BatchSize)
            {
                var batch = toFetch.Skip(i).Take(BatchSize).OrderBy(x => x).ToList();
                var bk = $"{region}|{string.Join(',', batch)}";
                inflight.GetOrAdd(bk, _ => RunFetch(bk, region, batch));
            }
        }

        foreach (var id in itemIds.Distinct())
        {
            var parts = new List<ItemListings>();
            var fetched = now;
            var waiting = false;
            var anyFailed = false;
            foreach (var region in regions)
            {
                if (cache.TryGetValue((region, id), out var hit) && hit.Expiry > now)
                {
                    if (hit.Data is null) anyFailed = true;
                    else parts.Add(hit.Data);
                    if (hit.Data is not null && hit.Fetched < fetched) fetched = hit.Fetched;
                }
                else
                {
                    waiting = true;
                }
            }

            if (waiting) pending.Add(id);
            else if (anyFailed && parts.Count == 0) failed.Add(id);
            else
            {
                ready[id] = new MergedListings
                {
                    ItemId = id,
                    Listings = parts.SelectMany(p => p.Listings).ToList(),
                    SaleVelocity = parts.Select(p => p.SaleVelocity).Where(v => v is not null).Sum(),
                    NqSaleVelocity = parts.Select(p => p.NqSaleVelocity).Where(v => v is not null).Sum(),
                    HqSaleVelocity = parts.Select(p => p.HqSaleVelocity).Where(v => v is not null).Sum(),
                    FetchedUtc = fetched,
                };
            }
        }

        return new ListingLookup(ready, pending, failed);
    }

    /// <summary>Drop cached listings for these items (e.g. after buying on a world).</summary>
    public void Invalidate(IEnumerable<uint> itemIds)
    {
        var set = itemIds.ToHashSet();
        foreach (var k in cache.Keys.Where(k => set.Contains(k.Item)).ToList())
            cache.TryRemove(k, out _);
    }

    private Task RunFetch(string batchKey, string region, List<uint> ids)
    {
        return Task.Run(async () =>
        {
            try
            {
                await oneAtATime.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                inflight.TryRemove(batchKey, out _);
                return;
            }
            try
            {
                var data = await client.FetchListings(region, ids, ListingsPerItem, cts.Token).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                foreach (var id in ids)
                {
                    if (data is null)
                        cache[(region, id)] = (now.Add(FailureTtl), null, now);
                    else
                        cache[(region, id)] = (now.Add(CacheTtl),
                            data.TryGetValue(id, out var il) ? il : new ItemListings { ItemId = id }, now);
                }
                // Be gentle with Universalis between batches.
                await Task.Delay(150, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "[Emptor] Listing fetch task failed.");
            }
            finally
            {
                oneAtATime.Release();
                inflight.TryRemove(batchKey, out _);
            }
        }, cts.Token);
    }
}
