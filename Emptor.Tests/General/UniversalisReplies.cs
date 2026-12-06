using System.Text.Json.Nodes;

namespace Emptor.Tests.General;

internal enum UScope { World, Datacenter, Region }

internal sealed record GenListing(string ListingId, bool IdAsNumber, uint World, long Price, int Qty, bool Hq, long Review, bool PriceAsString);

internal sealed record GenItem(uint Id, List<GenListing> Listings, double Vel, double NqVel, double HqVel);

/// <summary>
/// Current-data replies in the shapes of Universalis's documented v2 schema (CurrentlyShownView /
/// CurrentlyShownMultiViewV2): a world query puts worldID on the reply (and its item views) but not on
/// listings; a data-centre or region query puts worldID / worldName on every listing.
/// </summary>
internal sealed class UniversalisReplies
{
    public static readonly uint[] SomeWorlds = { 21, 22, 23, 24, 28, 29, 30, 31, 33, 34, 35, 36, 37, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 96, 97, 98, 99, 400, 401, 402, 403, 404, 405, 406, 407, 408, 409, 410, 411, 4028, 4030 };

    public sealed record Case(string Name, UScope Scope, uint QueriedWorld, bool Multi, List<GenItem> Items, List<uint> Missing, List<uint> Unresolved, JsonObject Json);

    public static GenItem Item(Random r, uint id, UScope scope, uint world, int maxListings)
    {
        var n = r.Next(0, maxListings + 1);
        var ls = new List<GenListing>();
        for (var i = 0; i < n; i++)
        {
            var review = 1_700_000_000L + r.Next(0, 60_000_000);
            ls.Add(new GenListing(
                r.Next(3) == 0 ? ((ulong)r.NextInt64(1, long.MaxValue)).ToString() : Convert.ToHexString(BitConverter.GetBytes(r.NextInt64())).ToLowerInvariant(),
                r.Next(3) == 0,
                scope == UScope.World ? world : SomeWorlds[r.Next(SomeWorlds.Length)],
                r.Next(4) == 0 ? r.Next(1, 100) : r.NextInt64(1, 2_000_000_000),
                r.Next(4) == 0 ? 1 : r.Next(1, 10000),
                r.Next(2) == 0,
                r.Next(10) == 0 ? review * 1000 : review,
                r.Next(10) == 0));
        }
        return new GenItem(id, ls, Math.Round(r.NextDouble() * 50, 3), Math.Round(r.NextDouble() * 30, 3), Math.Round(r.NextDouble() * 20, 3));
    }

    public static JsonObject ListingJson(GenListing l, UScope scope, bool listingWorld)
    {
        var o = new JsonObject
        {
            ["lastReviewTime"] = l.Review,
            ["pricePerUnit"] = l.PriceAsString ? JsonValue.Create(l.Price.ToString(System.Globalization.CultureInfo.InvariantCulture)) : JsonValue.Create(l.Price),
            ["quantity"] = l.Qty,
            ["stainID"] = 0,
            ["creatorName"] = "",
            ["creatorID"] = null,
            ["hq"] = l.Hq,
            ["isCrafted"] = false,
            ["listingID"] = l.IdAsNumber && ulong.TryParse(l.ListingId, out var n) ? JsonValue.Create(n) : JsonValue.Create(l.ListingId),
            ["materia"] = new JsonArray(),
            ["onMannequin"] = false,
            ["retainerCity"] = 2,
            ["retainerID"] = "0123456789abcdef",
            ["retainerName"] = "Retainer",
            ["sellerID"] = null,
            ["total"] = l.Price * l.Qty,
            ["tax"] = l.Price * l.Qty / 20,
        };
        if (scope != UScope.World || listingWorld)
        {
            o["worldName"] = $"World{l.World}";
            o["worldID"] = l.World;
        }
        return o;
    }

    public static JsonObject ItemJson(GenItem it, UScope scope, uint world, bool itemWorld, Random r, bool listingWorld)
    {
        var o = new JsonObject
        {
            ["itemID"] = it.Id,
            ["lastUploadTime"] = 1_760_000_000_000L,
            ["listings"] = new JsonArray(it.Listings.Select(l => (JsonNode)ListingJson(l, scope, listingWorld && r.Next(2) == 0)).ToArray()),
            ["recentHistory"] = new JsonArray(),
            ["currentAveragePrice"] = 0,
            ["regularSaleVelocity"] = it.Vel,
            ["nqSaleVelocity"] = it.NqVel,
            ["hqSaleVelocity"] = it.HqVel,
            ["averagePrice"] = 0,
            ["minPrice"] = it.Listings.Count == 0 ? 0 : it.Listings.Min(l => l.Price),
            ["stackSizeHistogram"] = new JsonObject(),
            ["listingsCount"] = it.Listings.Count,
            ["recentHistoryCount"] = 0,
            ["unitsForSale"] = it.Listings.Sum(l => (long)l.Qty),
            ["unitsSold"] = 0,
            ["hasData"] = it.Listings.Count > 0,
        };
        if (scope == UScope.World && itemWorld)
        {
            o["worldID"] = world;
            o["worldName"] = $"World{world}";
        }
        if (scope == UScope.Datacenter)
            o["dcName"] = "Aether";
        if (scope == UScope.Region)
            o["regionName"] = "North-America";
        if (scope != UScope.World)
            o["worldUploadTimes"] = new JsonObject { ["73"] = 1_760_000_000_000L };
        return o;
    }

    /// <summary>Every scope x single / multi item, with empty listings, missing and unresolved items.</summary>
    public static IEnumerable<Case> All(int seed, int perShape)
    {
        var r = new Random(seed);
        foreach (var scope in Enum.GetValues<UScope>())
        foreach (var multi in new[] { false, true })
        for (var k = 0; k < perShape; k++)
        {
            var world = SomeWorlds[r.Next(SomeWorlds.Length)];
            var count = multi ? r.Next(2, 8) : 1;
            var ids = new HashSet<uint>();
            while (ids.Count < count)
                ids.Add((uint)r.Next(1, 48000));
            var items = ids.Select(id => Item(r, id, scope, world, k % 7 == 0 ? 0 : 12)).ToList();
            var listingWorld = r.Next(5) == 0;
            if (!multi)
            {
                var j = ItemJson(items[0], scope, world, true, r, listingWorld);
                yield return new Case($"{scope} single #{k}", scope, world, false, items, new(), new(), j);
                continue;
            }
            // A world reply carries worldID on the reply; item views carry it too, or not.
            var rootWorld = scope == UScope.World && r.Next(4) != 0;
            var missing = Enumerable.Range(0, r.Next(0, 3)).Select(_ => (uint)r.Next(48000, 60000)).Distinct().ToList();
            var unresolved = Enumerable.Range(0, r.Next(0, 3)).Select(_ => (uint)r.Next(60000, 70000)).Distinct().ToList();
            var itemsObj = new JsonObject();
            foreach (var it in items)
                itemsObj[it.Id.ToString()] = ItemJson(it, scope, world, !rootWorld || r.Next(2) == 0, r, listingWorld);
            var root = new JsonObject
            {
                ["itemIDs"] = new JsonArray(items.Select(i => (JsonNode)JsonValue.Create(i.Id)).Concat(missing.Concat(unresolved).Select(i => (JsonNode)JsonValue.Create(i))).ToArray()),
                ["items"] = itemsObj,
                ["unresolvedItems"] = new JsonArray(unresolved.Select(i => (JsonNode)JsonValue.Create(i)).ToArray()),
            };
            if (rootWorld)
            {
                root["worldID"] = world;
                root["worldName"] = $"World{world}";
            }
            if (scope == UScope.Datacenter)
                root["dcName"] = "Aether";
            if (scope == UScope.Region)
                root["regionName"] = "North-America";
            yield return new Case($"{scope} multi #{k}{(rootWorld ? " (root worldID)" : " (item worldID)")}", scope, world, true, items, missing, unresolved, root);
        }
    }

    /// <summary>A plain reply for whatever a request asked: multi-item shape for several ids, the item itself for one.</summary>
    public static string ReplyFor(uint[] ids, Random r, int listingsEach = 2)
    {
        var items = ids.Select(id => Item(r, id, UScope.Region, 0, listingsEach)).ToList();
        if (ids.Length == 1)
            return ItemJson(items[0], UScope.Region, 0, false, r, false).ToJsonString();
        var o = new JsonObject();
        foreach (var it in items)
            o[it.Id.ToString()] = ItemJson(it, UScope.Region, 0, false, r, false);
        return new JsonObject
        {
            ["itemIDs"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)).ToArray()),
            ["items"] = o,
            ["regionName"] = "North-America",
            ["unresolvedItems"] = new JsonArray(),
        }.ToJsonString();
    }
}
