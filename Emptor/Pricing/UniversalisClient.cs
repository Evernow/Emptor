using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Networking.Http;

namespace Emptor.Pricing;

/// <summary>Which geographic level a Universalis aggregate is for.</summary>
public enum PriceLevel { World, Datacenter, Region }

/// <summary>One aggregate figure (min listing / recent purchase) with its source world.</summary>
public sealed record AggPoint(long Price, uint? WorldId, DateTimeOffset? Time);

/// <summary>Per-item aggregated market data from Universalis, for one queried location.</summary>
public sealed class ItemAggregate
{
    public required Dictionary<PriceLevel, AggPoint?> MinNq { get; init; }
    public required Dictionary<PriceLevel, AggPoint?> MinHq { get; init; }
    public required Dictionary<PriceLevel, AggPoint?> RecentNq { get; init; }
    public required Dictionary<PriceLevel, AggPoint?> RecentHq { get; init; }
    public required Dictionary<PriceLevel, double?> AvgNq { get; init; }
    public required Dictionary<PriceLevel, double?> AvgHq { get; init; }
    public required Dictionary<PriceLevel, double?> VelNq { get; init; }
    public required Dictionary<PriceLevel, double?> VelHq { get; init; }
}

/// <summary>Individual listings for one item at one queried location.</summary>
public sealed class ItemListings
{
    public uint ItemId { get; init; }
    public List<Emptor.Planning.MarketListing> Listings { get; } = new();
    public double? SaleVelocity { get; init; }
    public double? NqSaleVelocity { get; init; }
    public double? HqSaleVelocity { get; init; }
}

/// <summary>
/// Thin Universalis client — the v2 "aggregated" endpoint, which returns the
/// world / DC / region min-listing, recent purchase, average sale price and
/// daily sale velocity for up to 100 items in one call. Adapted from
/// ffxiv-priceinsight's UniversalisClientV2. Trip planning also uses the
/// current-data endpoint (<see cref="FetchListings"/>) for per-listing detail.
/// </summary>
public sealed class UniversalisClient : IDisposable
{
    private readonly HappyEyeballsCallback happyEyeballs = new();
    private readonly HttpClient http;

    /// <summary>Test seam: builds the message handler instead of the real one when set.</summary>
    internal static Func<HttpMessageHandler>? HandlerFactory = null;

    public UniversalisClient()
    {
        http = new HttpClient(HandlerFactory?.Invoke() ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = happyEyeballs.ConnectCallback,
        });
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Emptor/{v} ({Environment.OSVersion})");
        http.Timeout = TimeSpan.FromSeconds(20);
    }

    /// <param name="location">A world name, data-centre name, or region name (e.g. "Gilgamesh", "Aether", "North-America").</param>
    public async Task<Dictionary<uint, ItemAggregate>?> FetchAggregated(
        string location, IReadOnlyCollection<uint> itemIds, CancellationToken ct)
    {
        if (itemIds.Count == 0)
            return new();

        var url = $"https://universalis.app/api/v2/aggregated/{Uri.EscapeDataString(location)}/"
                  + string.Join(',', itemIds);

        try
        {
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
            {
                Plugin.Log.Warning($"[Emptor] Universalis {location}: HTTP {(int)resp.StatusCode}");
                LogFailure("prices", location, itemIds.Count, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", IsOutage(resp.StatusCode));
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var dto = await JsonSerializer.DeserializeAsync<AggregatedDto>(stream, JsonOpts, ct).ConfigureAwait(false);
            if (dto?.Results is null)
            {
                LogFailure("prices", location, itemIds.Count, "the reply had no results");
                return null;
            }

            var map = new Dictionary<uint, ItemAggregate>();
            foreach (var r in dto.Results)
                map[r.ItemId] = r.ToAggregate();
            return map;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) LogFailure("prices", location, itemIds.Count, $"no answer within {http.Timeout.TotalSeconds:0} s", true);
            return null;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Universalis fetch failed ({location}).");
            LogFailure("prices", location, itemIds.Count, $"{ex.GetType().Name}: {ex.Message}", ex is HttpRequestException);
            return null;
        }
    }

    /// <summary>Why a lookup came back empty, for the log file. Location and item count only.</summary>
    private static void LogFailure(string what, string location, int items, string cause, bool outage = false)
    {
        Emptor.Logging.EmptorLog.Warn($"Universalis {what} for {location} ({items} item(s)) failed: {cause}.");
        if (outage)
            LastOutage = (DateTime.UtcNow, $"{cause} for {location}");
    }

    /// <summary>Universalis's own trouble: a 5xx, rate limiting, or no connection.</summary>
    private static bool IsOutage(HttpStatusCode code) => (int)code >= 500 || code == HttpStatusCode.TooManyRequests;

    /// <summary>The last time Universalis itself failed (5xx, 429, timeout, no connection), and how. For the self-tests.</summary>
    public static (DateTime Utc, string Cause)? LastOutage { get; private set; }

    /// <summary>
    /// Individual listings (current-data endpoint) for up to 100 items at one
    /// location — a world, data centre or region name. Each listing carries its
    /// world, so one region call covers every world in it. Null on failure.
    /// </summary>
    public async Task<Dictionary<uint, ItemListings>?> FetchListings(
        string location, IReadOnlyCollection<uint> itemIds, int listingsPerItem, CancellationToken ct)
    {
        if (itemIds.Count == 0)
            return new();

        var url = $"https://universalis.app/api/v2/{Uri.EscapeDataString(location)}/"
                  + string.Join(',', itemIds)
                  + $"?listings={Math.Clamp(listingsPerItem, 1, 500)}&entries=0";

        try
        {
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
            {
                Plugin.Log.Warning($"[Emptor] Universalis listings {location}: HTTP {(int)resp.StatusCode}");
                LogFailure("listings", location, itemIds.Count, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", IsOutage(resp.StatusCode));
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return ParseListings(doc.RootElement);
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) LogFailure("listings", location, itemIds.Count, $"no answer within {http.Timeout.TotalSeconds:0} s", true);
            return null;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Universalis listings fetch failed ({location}).");
            LogFailure("listings", location, itemIds.Count, $"{ex.GetType().Name}: {ex.Message}", ex is HttpRequestException);
            return null;
        }
    }

    /// <summary>
    /// Parse a current-data reply. A single-item request returns the item object
    /// itself; a multi-item request wraps them in <c>items: { "id": {…} }</c>.
    /// </summary>
    public static Dictionary<uint, ItemListings> ParseListings(JsonElement root)
    {
        var map = new Dictionary<uint, ItemListings>();
        // A one-world reply leaves worldID off each listing; the item or the reply carries it.
        var rootWorld = (uint)(Num(root, "worldID") ?? 0);
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in items.EnumerateObject())
                if (ParseOne(p.Value, rootWorld) is { } il)
                    map[il.ItemId] = il;
        }
        else if (ParseOne(root, rootWorld) is { } single)
        {
            map[single.ItemId] = single;
        }
        return map;
    }

    private static ItemListings? ParseOne(JsonElement e, uint rootWorld)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("itemID", out var idEl) || !idEl.TryGetUInt32(out var itemId))
            return null;

        var result = new ItemListings
        {
            ItemId = itemId,
            SaleVelocity = Num(e, "regularSaleVelocity"),
            NqSaleVelocity = Num(e, "nqSaleVelocity"),
            HqSaleVelocity = Num(e, "hqSaleVelocity"),
        };

        var itemWorld = (uint)(Num(e, "worldID") ?? rootWorld);
        if (e.TryGetProperty("listings", out var ls) && ls.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in ls.EnumerateArray())
            {
                var worldId = (uint)(Num(l, "worldID") ?? itemWorld);
                var price = (long)(Num(l, "pricePerUnit") ?? 0);
                var qty = (int)(Num(l, "quantity") ?? 0);
                if (worldId == 0 || price <= 0 || qty <= 0)
                    continue;
                var reviewed = (long)(Num(l, "lastReviewTime") ?? 0);
                // Universalis sends seconds here; tolerate milliseconds too.
                if (reviewed is > 0 and < 100_000_000_000)
                    reviewed *= 1000;
                result.Listings.Add(new Emptor.Planning.MarketListing(
                    itemId, worldId, price, qty,
                    l.TryGetProperty("hq", out var hq) && hq.ValueKind == JsonValueKind.True,
                    reviewed,
                    l.TryGetProperty("listingID", out var lid) ? lid.ToString() : null));
            }
        }
        return result;
    }

    private static double? Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v))
            return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String when double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        };
    }

    public void Dispose()
    {
        http.Dispose();
        happyEyeballs.Dispose();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    // ---- wire format (universalis v2 aggregated) --------------------------

    private sealed class AggregatedDto
    {
        [JsonPropertyName("results")] public List<ResultDto>? Results { get; set; }
    }

    private sealed class ResultDto
    {
        [JsonPropertyName("itemId")] public uint ItemId { get; set; }
        [JsonPropertyName("nq")] public AggDto? Nq { get; set; }
        [JsonPropertyName("hq")] public AggDto? Hq { get; set; }

        public ItemAggregate ToAggregate() => new()
        {
            MinNq = Levels(Nq?.MinListing, e => new AggPoint((long)(e.Price ?? 0), e.WorldId, e.When)),
            MinHq = Levels(Hq?.MinListing, e => new AggPoint((long)(e.Price ?? 0), e.WorldId, e.When)),
            RecentNq = Levels(Nq?.RecentPurchase, e => new AggPoint((long)(e.Price ?? 0), e.WorldId, e.When)),
            RecentHq = Levels(Hq?.RecentPurchase, e => new AggPoint((long)(e.Price ?? 0), e.WorldId, e.When)),
            AvgNq = LevelsD(Nq?.AverageSalePrice),
            AvgHq = LevelsD(Hq?.AverageSalePrice),
            VelNq = LevelsD(Nq?.DailySaleVelocity),
            VelHq = LevelsD(Hq?.DailySaleVelocity),
        };

        private static Dictionary<PriceLevel, AggPoint?> Levels(ValueDto? v, Func<EntryDto, AggPoint> f)
        {
            AggPoint? One(EntryDto? e) => e?.Price is > 0 ? f(e) : null;
            return new()
            {
                [PriceLevel.World] = One(v?.World),
                [PriceLevel.Datacenter] = One(v?.Dc),
                [PriceLevel.Region] = One(v?.Region),
            };
        }

        private static Dictionary<PriceLevel, double?> LevelsD(ValueDto? v)
        {
            double? One(EntryDto? e) => e?.Price is > 0 ? e.Price : (e?.Quantity is > 0 ? e.Quantity : null);
            return new()
            {
                [PriceLevel.World] = One(v?.World),
                [PriceLevel.Datacenter] = One(v?.Dc),
                [PriceLevel.Region] = One(v?.Region),
            };
        }
    }

    private sealed class AggDto
    {
        [JsonPropertyName("minListing")] public ValueDto? MinListing { get; set; }
        [JsonPropertyName("recentPurchase")] public ValueDto? RecentPurchase { get; set; }
        [JsonPropertyName("averageSalePrice")] public ValueDto? AverageSalePrice { get; set; }
        [JsonPropertyName("dailySaleVelocity")] public ValueDto? DailySaleVelocity { get; set; }
    }

    private sealed class ValueDto
    {
        [JsonPropertyName("world")] public EntryDto? World { get; set; }
        [JsonPropertyName("dc")] public EntryDto? Dc { get; set; }
        [JsonPropertyName("region")] public EntryDto? Region { get; set; }
    }

    private sealed class EntryDto
    {
        [JsonPropertyName("price")] public double? Price { get; set; }
        [JsonPropertyName("quantity")] public double? Quantity { get; set; }
        [JsonPropertyName("worldId")] public uint? WorldId { get; set; }
        [JsonPropertyName("timestamp")] public long? Timestamp { get; set; }

        public DateTimeOffset? When => Timestamp is > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(Timestamp.Value)
            : null;
    }
}
