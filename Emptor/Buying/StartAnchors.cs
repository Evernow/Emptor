using System;
using System.Collections.Generic;
using Emptor.GameData;
using Emptor.Planning;
using Lumina.Excel.Sheets;

namespace Emptor.Buying;

/// <summary>Records where a trip starts, and works out the ways back. Game thread only.</summary>
public static class StartAnchors
{
    /// <summary>Where the player is right now, as a start anchor.</summary>
    public static StartAnchor Capture()
    {
        var territory = GameState.TerritoryId;
        var world = Worlds.CurrentWorld();
        var tt = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
        var use = tt?.TerritoryIntendedUse.RowId ?? 0;
        var canTeleport = tt?.TerritoryIntendedUse.ValueNullable?.EnableTeleport ?? true;

        var a = new StartAnchor
        {
            WorldId = world?.Id ?? 0,
            WorldName = world?.Name ?? string.Empty,
            TerritoryId = territory,
            ZoneName = tt?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"zone {territory}",
            Position = GameState.PlayerPosition(),
            Airborne = PlayerActions.IsAirborne,
            LinkedAetheryteId = tt?.Aetheryte.RowId ?? 0,
            Kind = PlaceTables.Classify(territory, use, canTeleport),
        };
        if (string.IsNullOrWhiteSpace(a.ZoneName))
            a.ZoneName = $"zone {territory}";

        if (Lifestream.Available)
            a.Instance = Math.Max(0, Lifestream.CurrentInstance());

        switch (a.Kind)
        {
            case StartKind.HousingOutside or StartKind.HouseInside or StartKind.HouseRoom
                or StartKind.ApartmentInside or StartKind.ApartmentLobby:
            {
                a.DistrictTerritoryId = PlaceTables.Districts.ContainsKey(territory)
                    ? territory
                    : PlaceTables.DistrictByLinkedAetheryte.GetValueOrDefault(a.LinkedAetheryteId);
                a.District = PlaceTables.Districts.GetValueOrDefault(a.DistrictTerritoryId, string.Empty);
                var place = Housing.Current();
                if (place.Valid)
                {
                    a.Ward = place.Ward;
                    a.Plot = place.Plot;
                    a.Room = place.Room;
                    a.Subdivision = place.Subdivision;
                }
                if (a.Kind == StartKind.HousingOutside && a.Plot == 0 && Lifestream.Available)
                    a.NearestPlot = NearestPlot(territory, a.Position);
                break;
            }
            case StartKind.Inn:
            {
                var city = Aetherytes.Spot(a.LinkedAetheryteId)?.TerritoryId ?? 0;
                a.InnIndex = ReturnPlanner.InnIndexFor(city);
                break;
            }
        }

        a.Prices = Aetherytes.PriceList();
        return a;
    }

    /// <summary>1-based plot whose entrance (Lifestream's housing data) is nearest on the flat; 0 when Lifestream has none.</summary>
    private static int NearestPlot(uint territory, System.Numerics.Vector3 at) => NearestPlot(at, i => Lifestream.PlotEntrance(territory, i));

    /// <summary>The same, over any entrance lookup (0-based plot index -> entrance).</summary>
    public static int NearestPlot(System.Numerics.Vector3 at, Func<int, System.Numerics.Vector3?> entrance)
    {
        var best = 0;
        var bestDist = float.MaxValue;
        for (var i = 0; i < 60; i++)
        {
            if (entrance(i) is not { } e)
                continue;
            var d = ReturnPlanner.Flat(at, e);
            if (d < bestDist)
            {
                bestDist = d;
                best = i + 1;
            }
        }
        return best;
    }

    public static ReturnSettings SettingsFor(TripRequest? request)
    {
        var c = Plugin.Instance.Configuration;
        return new ReturnSettings
        {
            WalkYalms = Math.Max(0, c.ReturnWalkYalms),
            Fallback = request?.IfCantReturn ?? c.ReturnFallback,
        };
    }

    /// <summary>
    /// The ways back, most exact first. <paramref name="fromHere"/> = from where the
    /// player stands now; false = from somewhere else (a preview before the trip).
    /// </summary>
    public static List<ReturnOption> Options(StartAnchor a, ReturnSettings settings, bool fromHere = true)
    {
        var linked = a.LinkedAetheryteId != 0 ? Aetherytes.Spot(a.LinkedAetheryteId) : null;
        return ReturnPlanner.Plan(a, Aetherytes.InTerritory(a.TerritoryId), linked,
            fromHere ? GameState.TerritoryId : 0, GameState.PlayerPosition(), settings);
    }

    /// <summary>
    /// Rough teleport fee for the trip back, as the price from the start to the
    /// city whose board the trip ends at (teleport fees are about symmetric).
    /// Null when the way back doesn't teleport or the price isn't known.
    /// </summary>
    public static uint? ReturnGilGuess(StartAnchor a, ReturnOption? first, string? cityKey)
    {
        if (first is null || first.WalkOnly)
            return null;
        var key = MarketCities.Resolve(cityKey)?.Key ?? "uldah";
        if (!ReturnPlanner.CityAetheryte.TryGetValue(key, out var cityAetheryte))
            return null;
        if (Aetherytes.Spot(cityAetheryte) is { } city && city.TerritoryId == a.TerritoryId)
            return 0;
        foreach (var p in Aetherytes.PriceList(includeDiscounted: true))
            if (p.AetheryteId == cityAetheryte)
                return p.Gil;
        return null;
    }
}
