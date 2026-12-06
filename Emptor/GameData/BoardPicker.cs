using System;
using System.Collections.Generic;
using System.Linq;
using Emptor.Planning;

namespace Emptor.GameData;

/// <summary>Feeds <see cref="BoardChooser"/> the city boards and the teleport prices from where the player stands.</summary>
public static class BoardPicker
{
    /// <summary>Territory each city's board stands in (the arrival zone of its route).</summary>
    public static readonly IReadOnlyDictionary<string, uint> BoardTerritory = new Dictionary<string, uint>
    {
        ["uldah"] = 131, ["limsa"] = 129, ["gridania"] = 133, ["ishgard"] = 419,
        ["kugane"] = 628, ["crystarium"] = 819, ["sharlayan"] = 962, ["tuliyollal"] = 1185,
    };

    /// <summary>The attuned city boards, priced from here.</summary>
    public static List<BoardOption> Options(IReadOnlyList<PricedAetheryte> prices)
    {
        var list = new List<BoardOption>();
        foreach (var city in MarketCities.All)
        {
            if (!ReturnPlanner.CityAetheryte.TryGetValue(city.Key, out var aetheryte)
                || !BoardTerritory.TryGetValue(city.Key, out var boardTerritory))
                continue;
            var spot = Aetherytes.Spot(aetheryte);
            if (spot is null || !Aetherytes.IsUnlocked(aetheryte))
                continue;
            long? gil = prices.FirstOrDefault(p => p.AetheryteId == aetheryte) is { } p ? p.Gil : null;
            list.Add(new BoardOption(city.Key, city.Display, aetheryte, spot.TerritoryId, boardTerritory,
                city.RouteKind != CityRouteKind.Teleport, gil));
        }
        return list;
    }

    /// <summary>Cheapest teleport to a world-change city, or null when none is attuned.</summary>
    public static long? GatewayGil(IReadOnlyList<PricedAetheryte> prices)
    {
        var gates = prices.Where(p => BoardChooser.Gateways.Contains(p.AetheryteId)).ToList();
        return gates.Count == 0 ? null : gates.Min(p => (long)p.Gil);
    }

    /// <summary>The cheapest board from here; null when no city is attuned or the price list can't be read.</summary>
    public static BoardChoice? Pick(bool moreHopsAfter, EstimatorTimings timings)
    {
        try
        {
            var prices = Aetherytes.PriceList(includeDiscounted: true);
            return BoardChooser.Choose(Options(prices), GameState.TerritoryId, moreHopsAfter, GatewayGil(prices), timings);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Choosing the cheapest board failed.");
            return null;
        }
    }

    /// <summary>How the first board would be reached from here, for the estimate.</summary>
    public static StartBoard StartBoardNow(string? city, EstimatorTimings timings)
    {
        try
        {
            if (MarketBoardLocator.FindNearest(MarketBoardLocator.NavigateSearchRadius) is not null)
                return new StartBoard { AtBoard = true, Gateway = IsGatewayTerritory(GameState.TerritoryId) };
            var prices = Aetherytes.PriceList(includeDiscounted: true);
            var options = Options(prices);
            if (MarketCities.Resolve(city) is { } pinned)
                options = options.Where(o => o.Key == pinned.Key).ToList();
            var choice = BoardChooser.Choose(options, GameState.TerritoryId, false, GatewayGil(prices), timings);
            if (choice is null)
                return new StartBoard();
            var o = choice.Option;
            var here = GameState.TerritoryId == o.AetheryteTerritory || GameState.TerritoryId == o.BoardTerritory;
            return new StartBoard
            {
                Teleport = !here,
                Aethernet = o.NeedsAethernet && GameState.TerritoryId != o.BoardTerritory,
                Gateway = BoardChooser.Gateways.Contains(o.AetheryteId),
            };
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Reading how to reach the first board failed.");
            return new StartBoard();
        }
    }

    private static bool IsGatewayTerritory(uint territory)
        => Aetherytes.InTerritory(territory).Any(s => BoardChooser.Gateways.Contains(s.MasterId));
}
