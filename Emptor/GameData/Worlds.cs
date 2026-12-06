using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.SubKinds;
using System.Globalization;
using Emptor.Planning;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Emptor.GameData;

/// <summary>How wide a Universalis price lookup should reach.</summary>
public enum PriceScope
{
    /// <summary>A single world.</summary>
    World,

    /// <summary>Every world on one data centre.</summary>
    Datacenter,

    /// <summary>Every data centre in one physical region.</summary>
    Region,

    /// <summary>
    /// Everywhere Emptor is set to travel to buy: the home region plus any extra
    /// regions ticked in Settings (default: the home region only).
    /// </summary>
    Reachable,
}

public sealed record WorldInfo(
    uint Id, string Name, string DcName, uint RegionId, string RegionName, bool IsPublic);

/// <summary>
/// World / data centre / region lookup, plus the data-centre-travel reachability
/// rules (see <see cref="RegionRules"/>). Built once from the <see cref="World"/> sheet.
/// </summary>
public static class Worlds
{
    // Universalis region location strings, keyed by WorldDCGroupType.Region.
    private static readonly Dictionary<uint, string> RegionNames = new()
    {
        { 1, "Japan" }, { 2, "North-America" }, { 3, "Europe" }, { 4, "Oceania" },
    };

    public const uint OceaniaRegionId = 4;

    private static readonly object gate = new();
    private static Dictionary<uint, WorldInfo>? byId;
    private static Dictionary<string, WorldInfo>? byName;

    private static void EnsureLoaded()
    {
        lock (gate)
        {
            if (byId is not null)
                return;

            var id = new Dictionary<uint, WorldInfo>();
            var name = new Dictionary<string, WorldInfo>(StringComparer.OrdinalIgnoreCase);
            Load(id, name);
            byName = name;
            byId = id;
        }
    }

    private static void Load(Dictionary<uint, WorldInfo> byId, Dictionary<string, WorldInfo> byName)
    {
        var dcSheet = Plugin.DataManager.GetExcelSheet<WorldDCGroupType>();
        var sheet = Plugin.DataManager.GetExcelSheet<World>();
        var logical = LogicalDatacenters(sheet
            .Where(w => w.IsPublic && w.DataCenter.ValueNullable is { } d && d.Region.RowId != 0)
            .Select(w => (w.RowId, w.DataCenter.Value.Region.RowId)).ToList(), dcSheet);

        foreach (var w in sheet)
        {
            var name = w.Name.ExtractText();
            if (string.IsNullOrEmpty(name))
                continue;

            var dc = w.DataCenter.ValueNullable;
            if (dc is null || dc.Value.Region.RowId == 0)
                continue; // internal / test worlds

            var regionId = dc.Value.Region.RowId;
            var dcName = logical.TryGetValue(w.RowId, out var real) && dcSheet.GetRowOrDefault(real) is { } r
                ? r.Name.ExtractText()
                : dc.Value.Name.ExtractText();
            var info = new WorldInfo(
                w.RowId, name, dcName,
                regionId, RegionNames.GetValueOrDefault(regionId, "unknown"), w.IsPublic);

            byId[w.RowId] = info;
            if (w.IsPublic && !byName.ContainsKey(name))
                byName[name] = info;
        }
    }

    /// <summary>
    /// World.DataCenter holds each region's first data centre (every NA world reads
    /// Aether); the real one sits in another byte column. Found by behaviour, not by
    /// name or offset: the byte column whose values are data centres of each world's
    /// own region, with the most distinct values. Empty when none fits.
    /// </summary>
    private static Dictionary<uint, uint> LogicalDatacenters(List<(uint Id, uint Region)> worlds, ExcelSheet<WorldDCGroupType> dcs)
    {
        var result = new Dictionary<uint, uint>();
        try
        {
            var raw = Plugin.DataManager.Excel.GetSheet<RawRow>(null, "World");
            uint Read(uint id, int col) => Convert.ToUInt32(raw.GetRow(id).ReadColumn(col), CultureInfo.InvariantCulture);
            int best = -1, bestDistinct = 0;
            for (var i = 0; i < raw.Columns.Count; i++)
            {
                if (raw.Columns[i].Type.ToString() != "UInt8")
                    continue;
                var values = new HashSet<uint>();
                var misses = 0;
                foreach (var (id, region) in worlds)
                {
                    var v = Read(id, i);
                    if (dcs.GetRowOrDefault(v) is { } dc && dc.Region.RowId == region)
                        values.Add(v);
                    else
                        misses++;
                }
                // A few odd rows (test DCs) may not fit; the column must fit 95%.
                if (misses * 20 <= worlds.Count && values.Count > bestDistinct)
                {
                    best = i;
                    bestDistinct = values.Count;
                }
            }
            if (best < 0)
                return result;
            foreach (var (id, region) in worlds)
            {
                var v = Read(id, best);
                if (dcs.GetRowOrDefault(v) is { } dc && dc.Region.RowId == region)
                    result[id] = v;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Couldn't read the logical data centres; using World.DataCenter.");
        }
        return result;
    }

    public static WorldInfo? ById(uint id)
    {
        EnsureLoaded();
        return byId!.GetValueOrDefault(id);
    }

    public static WorldInfo? ByName(string? name)
    {
        EnsureLoaded();
        return string.IsNullOrWhiteSpace(name) ? null : byName!.GetValueOrDefault(name.Trim());
    }

    /// <summary>Match a world by id (numeric string) or public name.</summary>
    public static WorldInfo? Resolve(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return null;
        var t = s.Trim();
        return uint.TryParse(t, out var id) ? ById(id) : ByName(t);
    }

    private static IPlayerCharacter? Me => Plugin.ObjectTable.LocalPlayer as IPlayerCharacter;

    public static WorldInfo? CurrentWorld()
    {
        var id = Me?.CurrentWorld.RowId ?? 0;
        return id == 0 ? null : ById(id);
    }

    public static WorldInfo? HomeWorld()
    {
        var id = Me?.HomeWorld.RowId ?? 0;
        return id == 0 ? null : ById(id);
    }

    public static IReadOnlyList<WorldInfo> AllPublic()
    {
        EnsureLoaded();
        return byName!.Values
            .OrderBy(w => w.RegionName).ThenBy(w => w.DcName).ThenBy(w => w.Name)
            .ToList();
    }

    public static bool IsDatacenter(string name)
    {
        EnsureLoaded();
        return byName!.Values.Any(w => string.Equals(w.DcName, name, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<string> DatacentersInRegion(uint regionId)
        => AllPublic().Where(w => w.RegionId == regionId).Select(w => w.DcName)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();

    /// <summary>
    /// Every data centre the game lets this character travel to, keyed on the
    /// <b>home</b> world's region (never the current location). See
    /// <see cref="RegionRules.GameAllowed"/>: since 1 December 2026 NA and EU can
    /// visit each other, every region can visit Materia, Materia stays home.
    /// </summary>
    public static IReadOnlyList<string> ReachableDatacenters(WorldInfo home)
        => RegionRules.GameAllowed(home.RegionId)
            .SelectMany(DatacentersInRegion)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ---- v5 rules: Emptor.SubmitOrder, GetReachableWorlds, LookupPrices "reachable" ----

    /// <summary>v5: the home region's data centres plus Materia; Materia characters get Materia only.</summary>
    public static IReadOnlyList<string> ReachableDatacentersV5(WorldInfo home)
        => RegionRules.V5Allowed(home.RegionId)
            .SelectMany(DatacentersInRegion)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>v5: <paramref name="target"/> is in <see cref="ReachableDatacentersV5"/>.</summary>
    public static bool IsReachableV5(WorldInfo target)
    {
        var home = HomeWorld();
        return home is not null
            && ReachableDatacentersV5(home).Contains(target.DcName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>v5: Universalis regions for the "reachable" price scope.</summary>
    public static IReadOnlyList<string> ReachableRegionsV5(WorldInfo home)
        => home.RegionId == OceaniaRegionId
            ? new[] { "Oceania" }
            : new[] { home.RegionName, "Oceania" };

    /// <summary>Can the game take the character to <paramref name="target"/> at all?</summary>
    public static bool IsReachable(WorldInfo target)
    {
        var home = HomeWorld();
        return home is not null && RegionRules.GameAllowed(home.RegionId).Contains(target.RegionId);
    }

    /// <summary>
    /// Regions Emptor uses for planning, price lookups and the world picker: the
    /// home region, plus the extra regions ticked in Settings that the game allows.
    /// </summary>
    public static IReadOnlyList<uint> TravelRegionIds(WorldInfo home)
        => RegionRules.TravelRegions(home.RegionId, Plugin.Instance.Configuration.TravelRegions);

    /// <summary>Is <paramref name="target"/> in one of the regions Emptor is set to use?</summary>
    public static bool IsInTravelRegions(WorldInfo target)
    {
        var home = HomeWorld();
        return home is not null && TravelRegionIds(home).Contains(target.RegionId);
    }

    /// <summary>Every public world in the configured travel regions.</summary>
    public static IReadOnlyList<WorldInfo> ReachableWorlds()
    {
        var home = HomeWorld();
        if (home is null)
            return Array.Empty<WorldInfo>();
        var regions = TravelRegionIds(home).ToHashSet();
        return AllPublic().Where(w => regions.Contains(w.RegionId)).ToList();
    }

    /// <summary>Universalis region location strings covering the configured travel regions.</summary>
    public static IReadOnlyList<string> ReachableRegions(WorldInfo home)
        => TravelRegionIds(home).Select(RegionRules.NameOf).ToList();

    public static PlanWorld ToPlanWorld(WorldInfo w) => new(w.Id, w.Name, w.DcName, w.RegionName);

    /// <summary>The planner's view of every world in the configured travel regions, by id.</summary>
    public static Dictionary<uint, PlanWorld> PlanWorlds()
        => ReachableWorlds().ToDictionary(w => w.Id, ToPlanWorld);
}
