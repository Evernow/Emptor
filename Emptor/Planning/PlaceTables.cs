using System.Collections.Generic;

namespace Emptor.Planning;

/// <summary>
/// Territory facts the game data doesn't spell out: housing districts and their
/// interiors, and which zones Lifestream has a shortcut for. Ids are TerritoryType rows.
/// </summary>
public static class PlaceTables
{
    /// <summary>TerritoryIntendedUse rows Emptor cares about.</summary>
    public const uint UseInn = 2;
    public const uint UseHousingOutdoor = 13;
    public const uint UseHousingIndoor = 14;

    public const uint IslandSanctuary = 1055;
    public const uint Firmament = 886;

    /// <summary>Outdoor housing district -> Lifestream's district word.</summary>
    public static readonly IReadOnlyDictionary<uint, string> Districts = new Dictionary<uint, string>
    {
        [339] = "mist", [340] = "lavender", [341] = "goblet", [641] = "shirogane", [979] = "empyreum",
    };

    /// <summary>The city aetheryte the game links to each district and its interiors -> district territory.</summary>
    public static readonly IReadOnlyDictionary<uint, uint> DistrictByLinkedAetheryte = new Dictionary<uint, uint>
    {
        [8] = 339, [2] = 340, [9] = 341, [111] = 641, [70] = 979,
    };

    public enum Indoor { House, Chambers, Workshop, ApartmentLobby, Apartment }

    /// <summary>Housing interiors by territory.</summary>
    public static readonly IReadOnlyDictionary<uint, Indoor> Interiors = new Dictionary<uint, Indoor>
    {
        // Cottage / house / mansion halls
        [282] = Indoor.House, [283] = Indoor.House, [284] = Indoor.House,     // Mist
        [342] = Indoor.House, [343] = Indoor.House, [344] = Indoor.House,     // Lavender Beds
        [345] = Indoor.House, [346] = Indoor.House, [347] = Indoor.House,     // Goblet
        [649] = Indoor.House, [650] = Indoor.House, [651] = Indoor.House,     // Shirogane
        [980] = Indoor.House, [981] = Indoor.House, [982] = Indoor.House,     // Empyreum
        // Private chambers
        [384] = Indoor.Chambers, [385] = Indoor.Chambers, [386] = Indoor.Chambers, [652] = Indoor.Chambers, [983] = Indoor.Chambers,
        // Company workshops
        [423] = Indoor.Workshop, [424] = Indoor.Workshop, [425] = Indoor.Workshop, [653] = Indoor.Workshop, [984] = Indoor.Workshop,
        // Apartment lobbies and rooms
        [573] = Indoor.ApartmentLobby, [574] = Indoor.ApartmentLobby, [575] = Indoor.ApartmentLobby, [654] = Indoor.ApartmentLobby, [985] = Indoor.ApartmentLobby,
        [608] = Indoor.Apartment, [609] = Indoor.Apartment, [610] = Indoor.Apartment, [655] = Indoor.Apartment, [999] = Indoor.Apartment,
    };

    /// <summary>What kind of place a territory is, from its id, intended use and whether teleport works there.</summary>
    public static StartKind Classify(uint territory, uint intendedUse, bool canTeleport)
    {
        if (!canTeleport)
            return StartKind.NoTeleport;
        if (Districts.ContainsKey(territory))
            return StartKind.HousingOutside;
        if (Interiors.TryGetValue(territory, out var indoor))
        {
            return indoor switch
            {
                Indoor.House => StartKind.HouseInside,
                Indoor.Chambers or Indoor.Workshop => StartKind.HouseRoom,
                Indoor.ApartmentLobby => StartKind.ApartmentLobby,
                _ => StartKind.ApartmentInside,
            };
        }
        if (intendedUse == UseHousingIndoor)
            return StartKind.HouseInside; // an interior this table doesn't know (new size, renovation)
        if (intendedUse == UseInn)
            return StartKind.Inn;
        if (territory == IslandSanctuary)
            return StartKind.Island;
        if (territory == Firmament)
            return StartKind.Firmament;
        return StartKind.OpenWorld;
    }
}
