using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Emptor.Planning;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace Emptor.GameData;

/// <summary>
/// Aetherytes and aethernet shards from the game data, with world positions,
/// for "which one is nearest to where the trip started".
/// </summary>
public static class Aetherytes
{
    private sealed record Row(uint Id, uint MasterId, uint TerritoryId, Vector3 Position, string Name);

    private static Dictionary<uint, Row>? byId;
    private static Dictionary<uint, List<Row>>? byTerritory;

    /// <summary>Every aetheryte and shard in a territory, with its unlock state now.</summary>
    public static IReadOnlyList<AetherSpot> InTerritory(uint territoryId)
    {
        Build();
        return byTerritory!.TryGetValue(territoryId, out var rows)
            ? rows.Select(ToSpot).ToList()
            : Array.Empty<AetherSpot>();
    }

    /// <summary>One aetheryte or shard by its Aetheryte row id, or null.</summary>
    public static AetherSpot? Spot(uint aetheryteId)
    {
        Build();
        return byId!.TryGetValue(aetheryteId, out var row) ? ToSpot(row) : null;
    }

    public static string NameOf(uint aetheryteId)
    {
        Build();
        if (byId!.TryGetValue(aetheryteId, out var row))
            return row.Name;
        var a = Plugin.DataManager.GetExcelSheet<Aetheryte>().GetRowOrDefault(aetheryteId);
        return a?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"aetheryte {aetheryteId}";
    }

    /// <summary>Attuned (master aetherytes) or unlocked (shards).</summary>
    public static unsafe bool IsUnlocked(uint aetheryteId)
    {
        try
        {
            var ui = UIState.Instance();
            return ui != null && ui->IsAetheryteUnlocked(aetheryteId);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The teleport list as priced from where the player stands now. Favourites,
    /// the free destination and estates are left out: their prices say nothing
    /// about distance.
    /// </summary>
    public static List<PricedAetheryte> PriceList(bool includeDiscounted = false)
    {
        var list = new List<PricedAetheryte>();
        try
        {
            var n = Plugin.AetheryteList.Length;
            for (var i = 0; i < n; i++)
            {
                var e = Plugin.AetheryteList[i];
                if (e is null || e.Ward != 0 || e.Plot != 0 || e.IsSharedHouse || e.IsApartment)
                    continue;
                if (!includeDiscounted && (e.IsFavourite || e.GilCost == 0))
                    continue;
                list.Add(new PricedAetheryte(e.AetheryteId, e.TerritoryId, NameOf(e.AetheryteId), e.GilCost));
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Reading the teleport list failed.");
        }
        return list;
    }

    /// <summary>
    /// The aetheryte or shard object the game has loaded nearest to <paramref name="near"/>, within
    /// <paramref name="flatRange"/> on the flat (a map-marker position has no height), or null.
    /// This is the object Lifestream looks for, at its real position and height.
    /// </summary>
    public static IGameObject? LiveNear(Vector3 near, float flatRange)
    {
        IGameObject? best = null;
        var bestDistance = float.MaxValue;
        foreach (var o in Plugin.ObjectTable)
        {
            if (o.ObjectKind != ObjectKind.Aetheryte || !o.IsTargetable)
                continue;
            var d = ReturnPlanner.Flat(o.Position, near);
            if (d <= flatRange && d < bestDistance)
            {
                best = o;
                bestDistance = d;
            }
        }
        return best;
    }

    /// <summary>
    /// Where a gateway walk to <paramref name="spot"/> heads. Sheet positions come from map markers (no height, a few
    /// yalms off), so walk to the aetheryte or shard the game has loaded (<paramref name="live"/>) when there is one.
    /// </summary>
    public static Vector3 GatewayWalkTarget(AetherSpot spot, out IGameObject? live)
    {
        live = LiveNear(spot.Position, BoardChooser.LiveShardMatchFlat);
        return live?.Position ?? spot.Position;
    }

    private static AetherSpot ToSpot(Row r) => new(r.Id, r.MasterId, r.TerritoryId, r.Position, r.Name, IsUnlocked(r.Id));

    private static void Build()
    {
        if (byId is not null)
            return;
        var ids = new Dictionary<uint, Row>();
        var terr = new Dictionary<uint, List<Row>>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Aetheryte>();
            var masters = new Dictionary<byte, uint>();
            foreach (var a in sheet)
                if (a.IsAetheryte && a.AethernetGroup != 0 && !masters.ContainsKey(a.AethernetGroup))
                    masters[a.AethernetGroup] = a.RowId;

            foreach (var a in sheet)
            {
                var territory = a.Territory.RowId;
                if (territory == 0 || (!a.IsAetheryte && a.Invisible))
                    continue;
                uint master;
                if (a.IsAetheryte)
                    master = a.RowId;
                else if (a.AethernetGroup != 0 && masters.TryGetValue(a.AethernetGroup, out var m))
                    master = m;
                else
                    continue;

                var name = (a.IsAetheryte ? a.PlaceName.ValueNullable?.Name.ExtractText() : null)
                           ?? a.AethernetName.ValueNullable?.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name))
                    name = a.AethernetName.ValueNullable?.Name.ExtractText() ?? $"aetheryte {a.RowId}";
                if (PositionOf(a, territory) is not { } pos)
                    continue;

                var row = new Row(a.RowId, master, territory, pos, name!);
                ids[a.RowId] = row;
                if (!terr.TryGetValue(territory, out var l))
                    terr[territory] = l = new List<Row>();
                l.Add(row);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Reading aetheryte positions failed.");
        }
        byId = ids;
        byTerritory = terr;
    }

    /// <summary>From the aetheryte's Level row, else from its map marker (no height).</summary>
    private static Vector3? PositionOf(Aetheryte a, uint territory)
    {
        try
        {
            foreach (var lvRef in a.Level)
            {
                if (lvRef.RowId == 0 || lvRef.ValueNullable is not { } lv || lv.Territory.RowId != territory)
                    continue;
                return new Vector3(lv.X, lv.Y, lv.Z);
            }
        }
        catch { /* fall through to the map marker */ }

        try
        {
            var mapId = a.Map.RowId != 0
                ? a.Map.RowId
                : Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Map.RowId ?? 0;
            if (mapId == 0 || Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Map>().GetRowOrDefault(mapId) is not { } map)
                return null;
            var markers = Plugin.DataManager.Excel.GetSubrowSheet<MapMarker>();
            if (!markers.TryGetRow(map.MapMarkerRange, out var rows))
                return null;
            var aethernetName = a.AethernetName.RowId;
            foreach (var mk in rows)
            {
                // DataType 3 = aetheryte (key: Aetheryte row), 4 = aethernet shard (key: its PlaceName).
                var hit = (mk.DataType == 3 && mk.DataKey.RowId == a.RowId)
                          || (mk.DataType == 4 && aethernetName != 0 && mk.DataKey.RowId == aethernetName);
                if (!hit)
                    continue;
                var scale = map.SizeFactor / 100f;
                return new Vector3((mk.X - 1024f) / scale - map.OffsetX, 0f, (mk.Y - 1024f) / scale - map.OffsetY);
            }
        }
        catch { /* no position */ }
        return null;
    }
}
