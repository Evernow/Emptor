using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Planning;

/// <summary>
/// Which physical regions a character may travel to, keyed on the <b>home</b>
/// world's region (WorldDCGroupType.Region ids: 1 Japan, 2 North America,
/// 3 Europe, 4 Oceania).
/// <para>
/// Game rules as of 1 December 2026: every region can visit Oceania (Materia);
/// North America and Europe can visit each other; Japan reaches Oceania only;
/// Oceania characters stay in Oceania. Square Enix has called the NA/EU opening
/// temporary, which is why the player picks which allowed regions Emptor uses.
/// </para>
/// </summary>
public static class RegionRules
{
    public const uint Japan = 1;
    public const uint NorthAmerica = 2;
    public const uint Europe = 3;
    public const uint Oceania = 4;

    /// <summary>Universalis / display names, by region id.</summary>
    public static readonly IReadOnlyDictionary<uint, string> Names = new Dictionary<uint, string>
    {
        { Japan, "Japan" }, { NorthAmerica, "North-America" }, { Europe, "Europe" }, { Oceania, "Oceania" },
    };

    public static string NameOf(uint regionId) => Names.TryGetValue(regionId, out var n) ? n : "unknown";

    public static uint IdOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;
        return name.Trim().ToLowerInvariant() switch
        {
            "jp" or "japan" => Japan,
            "na" or "north-america" or "north america" or "namerica" => NorthAmerica,
            "eu" or "europe" => Europe,
            "oce" or "oc" or "oceania" or "materia" => Oceania,
            _ => 0,
        };
    }

    /// <summary>
    /// The v5 rule, kept for Emptor.SubmitOrder and the other v5 calls: the home
    /// region plus Oceania (Materia); an Oceania character reaches Oceania only.
    /// </summary>
    public static IReadOnlyList<uint> V5Allowed(uint homeRegion)
        => homeRegion == Oceania ? new[] { Oceania } : new[] { homeRegion, Oceania };

    /// <summary>Every region the game lets a character from <paramref name="homeRegion"/> travel to (home first).</summary>
    public static IReadOnlyList<uint> GameAllowed(uint homeRegion) => homeRegion switch
    {
        NorthAmerica => new[] { NorthAmerica, Europe, Oceania },
        Europe => new[] { Europe, NorthAmerica, Oceania },
        Japan => new[] { Japan, Oceania },
        Oceania => new[] { Oceania },
        _ => homeRegion == 0 ? Array.Empty<uint>() : new[] { homeRegion },
    };

    /// <summary>
    /// Regions Emptor plans and travels in: the home region always, plus whichever
    /// of <paramref name="extraRegionNames"/> the game allows. Default (no extras)
    /// = the home region only.
    /// </summary>
    public static IReadOnlyList<uint> TravelRegions(uint homeRegion, IEnumerable<string>? extraRegionNames)
    {
        var allowed = GameAllowed(homeRegion);
        var wanted = new HashSet<uint> { homeRegion };
        if (extraRegionNames is not null)
            foreach (var n in extraRegionNames)
                wanted.Add(IdOf(n));
        return allowed.Where(wanted.Contains).ToList();
    }
}
