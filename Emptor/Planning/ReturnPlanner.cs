using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Emptor.Planning;

/// <summary>What sort of place a trip started in. Decides how Emptor gets back there.</summary>
public enum StartKind
{
    /// <summary>A field zone or city: aetherytes, aethernet shards and walking.</summary>
    OpenWorld,

    /// <summary>Outside in a housing ward.</summary>
    HousingOutside,

    /// <summary>In a house's main hall (your own or someone else's).</summary>
    HouseInside,

    /// <summary>In a house's private chambers or company workshop.</summary>
    HouseRoom,

    /// <summary>In an apartment.</summary>
    ApartmentInside,

    /// <summary>In an apartment building's lobby.</summary>
    ApartmentLobby,

    /// <summary>In an inn room.</summary>
    Inn,

    /// <summary>On your Island Sanctuary.</summary>
    Island,

    /// <summary>In the Firmament.</summary>
    Firmament,

    /// <summary>Somewhere the game doesn't allow teleporting out of (duties, Eureka, PvP...).</summary>
    NoTeleport,
}

/// <summary>Where a trip started, recorded when it begins.</summary>
public sealed class StartAnchor
{
    public uint WorldId { get; set; }
    public string WorldName { get; set; } = string.Empty;
    public uint TerritoryId { get; set; }
    public string ZoneName { get; set; } = string.Empty;
    public Vector3 Position { get; set; }

    /// <summary>Flying or swimming when the trip started (the spot may be off the ground).</summary>
    public bool Airborne { get; set; }

    /// <summary>Zone instance (1-3), 0 when the zone has no instances.</summary>
    public int Instance { get; set; }

    public StartKind Kind { get; set; }

    /// <summary>Lifestream's word for the housing district ("mist", "lavender", ...); empty outside housing.</summary>
    public string District { get; set; } = string.Empty;
    public uint DistrictTerritoryId { get; set; }

    /// <summary>1-based ward, plot and apartment room (0 = unknown / not on one).</summary>
    public int Ward { get; set; }
    public int Plot { get; set; }
    public int Room { get; set; }
    public bool Subdivision { get; set; }

    /// <summary>
    /// Outside and off any plot: the 1-based plot whose entrance is nearest, 0 = unknown. Lifestream's
    /// ward address alone lands at the main division's entrance, which can be ~1,000 y from a
    /// subdivision spot; the plot address lands next to it.
    /// </summary>
    public int NearestPlot { get; set; }

    /// <summary>The aetheryte the game links to this zone (TerritoryType.Aetheryte); 0 = none.</summary>
    public uint LinkedAetheryteId { get; set; }

    /// <summary>0-based index of the inn in Lifestream's inn list, -1 = not an inn.</summary>
    public int InnIndex { get; set; } = -1;

    /// <summary>The teleport list as priced from the start, for "cheapest teleport" fallbacks.</summary>
    public List<PricedAetheryte> Prices { get; set; } = new();

    public string HousingAddress()
    {
        if (Ward <= 0 || District.Length == 0)
            return string.Empty;
        var where = $"{WorldName} {District} w{Ward}";
        if (Kind is StartKind.ApartmentInside && Room > 0)
            return $"{where} a{Room}{(Subdivision ? " sub" : string.Empty)}";
        if (Plot > 0 && Kind is not (StartKind.ApartmentLobby))
            return $"{where} p{Plot}";
        return Kind == StartKind.HousingOutside && NearestPlot > 0 ? $"{where} p{NearestPlot}" : where;
    }

    public string Describe()
    {
        var at = $"{ZoneName} on {WorldName}";
        return Kind switch
        {
            StartKind.HousingOutside => $"{at}, ward {Ward}{(Subdivision ? " (subdivision)" : string.Empty)}"
                                         + (Plot > 0 ? $", plot {Plot}" : NearestPlot > 0 ? $", near plot {NearestPlot}" : string.Empty),
            StartKind.HouseInside => $"inside the house at {ZoneName.Split(" - ").LastOrDefault()} ward {Ward}, plot {Plot} on {WorldName}",
            StartKind.HouseRoom => $"{ZoneName} (ward {Ward}, plot {Plot}) on {WorldName}",
            StartKind.ApartmentInside => $"apartment {Room}{(Subdivision ? " (subdivision)" : string.Empty)}, ward {Ward} on {WorldName}",
            StartKind.ApartmentLobby => $"{ZoneName}, ward {Ward} on {WorldName}",
            _ => Instance > 0 ? $"{at}, instance {Instance}" : at,
        };
    }
}

/// <summary>An aetheryte or aethernet shard Emptor could arrive at.</summary>
public sealed record AetherSpot(
    uint Id,
    uint MasterId,
    uint TerritoryId,
    Vector3 Position,
    string Name,
    bool Unlocked)
{
    public bool IsShard => MasterId != Id;
}

/// <summary>One row of the game's teleport list.</summary>
public sealed record PricedAetheryte(uint AetheryteId, uint TerritoryId, string Name, uint Gil);

/// <summary>What to do when every way back fails.</summary>
public enum ReturnFallback
{
    /// <summary>Stay where the trip finished.</summary>
    Stay = 0,

    /// <summary>Cast Return (free) to the home point.</summary>
    HomePoint = 1,
}

public sealed class ReturnSettings
{
    /// <summary>Walk to the exact start spot when it is at most this far from the arrival point (0 = never).</summary>
    public float WalkYalms { get; set; } = 120f;

    public ReturnFallback Fallback { get; set; } = ReturnFallback.Stay;
}

/// <summary>How close a return got: what the trip log says afterwards.</summary>
public enum ReturnTier
{
    /// <summary>Back at the spot (or as close as the option allows).</summary>
    Exact,
    /// <summary>The aetheryte or shard nearest the start, in the start zone.</summary>
    Nearest,
    /// <summary>The aetheryte the game links to the start zone.</summary>
    Linked,
    /// <summary>The cheapest teleport as priced from the start.</summary>
    Cheapest,
    /// <summary>Cast Return.</summary>
    HomePoint,
}

/// <summary>One way back, tried in order until one works.</summary>
public sealed class ReturnOption
{
    public ReturnTier Tier { get; init; }
    public string Label { get; init; } = string.Empty;

    /// <summary>Teleport to this (master) aetheryte first; 0 = no teleport.</summary>
    public uint TeleportTo { get; init; }

    /// <summary>Then take the aethernet to this shard; 0 = none.</summary>
    public uint AethernetTo { get; init; }

    /// <summary>Or run this Lifestream command, without the "/li " (housing address, inn, island...).</summary>
    public string? LiCommand { get; init; }

    /// <summary>Cast Return.</summary>
    public bool HomePoint { get; init; }

    /// <summary>Arrival check: territory, 0 = any territory change counts.</summary>
    public uint ExpectTerritory { get; init; }

    /// <summary>Arrival check: within ~25 y (flat distance) of this point.</summary>
    public Vector3? ExpectNear { get; init; }

    /// <summary>Arrival check: in this 1-based housing ward.</summary>
    public int ExpectWard { get; init; }

    /// <summary>Arrival check: in this apartment room.</summary>
    public int ExpectRoom { get; init; }

    /// <summary>After arriving, switch to this zone instance (0 = leave it).</summary>
    public int Instance { get; init; }

    /// <summary>After arriving, go in through the nearest house entrance.</summary>
    public bool EnterHouse { get; init; }

    /// <summary>After arriving, walk to this point (the exact start spot).</summary>
    public Vector3? WalkTo { get; init; }

    /// <summary>Nothing to travel: already in the start zone, just walk.</summary>
    public bool WalkOnly => TeleportTo == 0 && AethernetTo == 0 && LiCommand is null && !HomePoint;
}

/// <summary>
/// Picks the ways back to where a trip started, most exact first. Pure: the
/// caller passes in the game facts (aetherytes in the start zone, the linked
/// aetheryte, the teleport list from the start, where the player is now).
/// </summary>
public static class ReturnPlanner
{
    /// <summary>Lifestream's inn list is keyed by these city territories, in this order (SortedDictionary).</summary>
    public static readonly uint[] InnCityTerritories = { 129, 130, 132, 418, 628, 819, 962, 1185 };

    /// <summary>Market board city key -> its city aetheryte, for the return price estimate.</summary>
    public static readonly IReadOnlyDictionary<string, uint> CityAetheryte = new Dictionary<string, uint>
    {
        ["uldah"] = 9, ["limsa"] = 8, ["gridania"] = 2, ["ishgard"] = 70,
        ["kugane"] = 111, ["crystarium"] = 133, ["sharlayan"] = 182, ["tuliyollal"] = 216,
    };

    /// <summary>Lifestream inn index for an inn whose linked city is <paramref name="cityTerritory"/>; -1 if unknown.</summary>
    public static int InnIndexFor(uint cityTerritory) => Array.IndexOf(InnCityTerritories, cityTerritory);

    public static List<ReturnOption> Plan(
        StartAnchor a,
        IReadOnlyList<AetherSpot> spotsInStartZone,
        AetherSpot? linked,
        uint currentTerritory,
        Vector3 currentPosition,
        ReturnSettings settings)
    {
        var list = new List<ReturnOption>();
        var walkCap = Math.Max(0f, settings.WalkYalms);
        Vector3? WalkIfClose(Vector3 from) => walkCap > 0 && Flat(from, a.Position) <= walkCap ? a.Position : null;

        switch (a.Kind)
        {
            case StartKind.HousingOutside when a.Ward > 0 && a.District.Length > 0:
            {
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Exact,
                    Label = $"Lifestream to {Address(a)}",
                    LiCommand = a.HousingAddress(),
                    ExpectTerritory = a.TerritoryId,
                    ExpectWard = a.Ward,
                    WalkTo = walkCap > 0 ? a.Position : null,
                });
                if (a.Plot > 0 || a.NearestPlot > 0)
                {
                    list.Add(new ReturnOption
                    {
                        Tier = ReturnTier.Nearest,
                        Label = $"Lifestream to ward {a.Ward}",
                        LiCommand = $"{a.WorldName} {a.District} w{a.Ward}",
                        ExpectTerritory = a.TerritoryId,
                        ExpectWard = a.Ward,
                        WalkTo = walkCap > 0 ? a.Position : null,
                    });
                }
                break;
            }

            case StartKind.HouseInside or StartKind.HouseRoom when a.Ward > 0 && a.Plot > 0 && a.District.Length > 0:
            {
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Exact,
                    Label = $"Lifestream to {Address(a)}, then go inside",
                    LiCommand = a.HousingAddress(),
                    ExpectTerritory = a.DistrictTerritoryId,
                    ExpectWard = a.Ward,
                    EnterHouse = true,
                    // Chambers and workshops are behind a second door: stop in the hall.
                    WalkTo = a.Kind == StartKind.HouseInside && walkCap > 0 ? a.Position : null,
                });
                break;
            }

            case StartKind.ApartmentInside when a.Ward > 0 && a.Room > 0 && a.District.Length > 0:
            {
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Exact,
                    Label = $"Lifestream to {Address(a)}",
                    LiCommand = a.HousingAddress(),
                    ExpectTerritory = a.TerritoryId,
                    ExpectRoom = a.Room,
                    WalkTo = walkCap > 0 ? a.Position : null,
                });
                break;
            }

            case StartKind.ApartmentLobby when a.Ward > 0 && a.District.Length > 0:
            {
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Nearest,
                    Label = $"Lifestream to ward {a.Ward}",
                    LiCommand = $"{a.WorldName} {a.District} w{a.Ward}",
                    ExpectTerritory = a.DistrictTerritoryId,
                    ExpectWard = a.Ward,
                });
                break;
            }

            case StartKind.Inn when a.InnIndex >= 0:
            {
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Exact,
                    Label = $"Lifestream to the inn ({a.ZoneName})",
                    LiCommand = $"inn {a.InnIndex + 1}",
                    ExpectTerritory = a.TerritoryId,
                    WalkTo = walkCap > 0 ? a.Position : null,
                });
                break;
            }

            case StartKind.Island:
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Exact, Label = "Lifestream to your Island Sanctuary", LiCommand = "island",
                    ExpectTerritory = a.TerritoryId, WalkTo = walkCap > 0 ? a.Position : null,
                });
                break;

            case StartKind.Firmament:
                list.Add(new ReturnOption
                {
                    Tier = ReturnTier.Exact, Label = "Lifestream to the Firmament", LiCommand = "Firmament",
                    ExpectTerritory = a.TerritoryId, WalkTo = walkCap > 0 ? a.Position : null,
                });
                break;
        }

        // Nearest by distance, in the start zone itself. Housing districts are left
        // to Lifestream's addresses: their aetherytes aren't teleport targets.
        if (a.Kind is StartKind.OpenWorld or StartKind.Island or StartKind.Firmament)
        {
            var nearest = spotsInStartZone
                .Where(s => s.Unlocked && s.TerritoryId == a.TerritoryId)
                .OrderBy(s => Flat(s.Position, a.Position))
                .FirstOrDefault();

            // Already in the zone and at least as close as any aetheryte: just walk.
            if (currentTerritory == a.TerritoryId
                && walkCap > 0 && Flat(currentPosition, a.Position) <= walkCap
                && (nearest is null || Flat(currentPosition, a.Position) <= Flat(nearest.Position, a.Position) + 5f))
            {
                list.Insert(0, new ReturnOption
                {
                    Tier = ReturnTier.Exact,
                    Label = $"walk back ({Flat(currentPosition, a.Position):0} y)",
                    ExpectTerritory = a.TerritoryId,
                    WalkTo = a.Position,
                });
            }

            if (nearest is not null)
            {
                var walkTo = WalkIfClose(nearest.Position);
                list.Add(new ReturnOption
                {
                    Tier = walkTo is null ? ReturnTier.Nearest : ReturnTier.Exact,
                    Label = SpotLabel(nearest, spotsInStartZone, linked) + (walkTo is null ? string.Empty : ", then walk"),
                    TeleportTo = nearest.MasterId,
                    AethernetTo = nearest.IsShard ? nearest.Id : 0,
                    ExpectTerritory = nearest.TerritoryId,
                    ExpectNear = nearest.Position,
                    Instance = a.Instance,
                    WalkTo = walkTo,
                });
            }
        }

        // The aetheryte the game links to the start zone (Rising Stones -> Revenant's
        // Toll, an inn -> its city, a house -> its city).
        if (linked is { Unlocked: true } && !list.Any(o => o.TeleportTo == linked.MasterId && o.AethernetTo == (linked.IsShard ? linked.Id : 0)))
        {
            list.Add(new ReturnOption
            {
                Tier = ReturnTier.Linked,
                Label = SpotLabel(linked, spotsInStartZone, linked),
                TeleportTo = linked.MasterId,
                AethernetTo = linked.IsShard ? linked.Id : 0,
                ExpectTerritory = linked.TerritoryId,
                ExpectNear = linked.Position,
            });
        }

        // Cheapest teleport as priced from the start: the game prices by distance.
        var cheapest = a.Prices
            .Where(p => p.Gil > 0 && !list.Any(o => o.TeleportTo == p.AetheryteId && o.AethernetTo == 0))
            .OrderBy(p => p.Gil)
            .FirstOrDefault();
        if (cheapest is not null)
        {
            list.Add(new ReturnOption
            {
                Tier = ReturnTier.Cheapest,
                Label = $"teleport to {cheapest.Name} (cheapest from the start, {cheapest.Gil:N0} gil)",
                TeleportTo = cheapest.AetheryteId,
                ExpectTerritory = cheapest.TerritoryId,
            });
        }

        if (settings.Fallback == ReturnFallback.HomePoint)
            list.Add(new ReturnOption { Tier = ReturnTier.HomePoint, Label = "Return to your home point", HomePoint = true });

        return list;
    }

    /// <summary>Flat (X/Z) distance; map markers have no height.</summary>
    public static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    private static string Address(StartAnchor a)
    {
        var district = a.District switch
        {
            "mist" => "Mist",
            "lavender" => "the Lavender Beds",
            "goblet" => "the Goblet",
            "shirogane" => "Shirogane",
            "empyreum" => "Empyreum",
            _ => a.District,
        };
        var where = $"{district} ward {a.Ward}";
        if (a.Kind == StartKind.ApartmentInside && a.Room > 0)
            return $"apartment {a.Room}{(a.Subdivision ? " (subdivision)" : string.Empty)}, {where}";
        if (a.Plot > 0)
            return $"{where}, plot {a.Plot}";
        return a.Kind == StartKind.HousingOutside && a.NearestPlot > 0 ? $"{where}, plot {a.NearestPlot} (nearest)" : where;
    }

    private static string SpotLabel(AetherSpot s, IReadOnlyList<AetherSpot> known, AetherSpot? linked)
    {
        if (!s.IsShard)
            return $"teleport to {s.Name}";
        var master = known.FirstOrDefault(k => k.Id == s.MasterId)?.Name
                     ?? (linked?.Id == s.MasterId ? linked.Name : null);
        return master is null ? $"aethernet to {s.Name}" : $"teleport to {master}, aethernet to {s.Name}";
    }
}
