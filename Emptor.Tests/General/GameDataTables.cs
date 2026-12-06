using System.Numerics;
using System.Reflection;
using Dalamud.Game;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Testing;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Issue 27: every territory / aetheryte / text id in the plugin's static tables, against the game sheets.</summary>
internal static class GameDataTables
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("StaticTables", "Every city's board, route and city aetheryte are in that city", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var spots = Spots();
            var tts = d.Sheet<TerritoryType>();
            var aes = d.Sheet<Aetheryte>();
            var boards = GameDataHarness.GetStatic<Dictionary<string, uint>>(typeof(GameSelfTests), "BoardTerritory");
            var keys = MarketCities.All.Select(c => c.Key).ToHashSet();
            ctx.Check(keys.SetEquals(boards.Keys), $"board territories ({TestContext.Names(boards.Keys)}) vs cities ({TestContext.Names(keys)})");
            ctx.Check(keys.SetEquals(ReturnPlanner.CityAetheryte.Keys), $"city aetherytes ({TestContext.Names(ReturnPlanner.CityAetheryte.Keys)}) vs cities");
            foreach (var c in MarketCities.All)
            {
                var board = boards[c.Key];
                ctx.Check(tts.HasRow(board), $"{c.Key}: board territory {board} isn't a TerritoryType row");
                var zone = tts.GetRow(board).PlaceNameZone.RowId;

                // Where Lifestream lands: the aetheryte / shard the route names; "/li mb" names none, so a shard named by an alias.
                var arg = c.RouteKind == CityRouteKind.Teleport && c.LifestreamArg.StartsWith("tp ", StringComparison.Ordinal) ? c.LifestreamArg[3..] : c.LifestreamArg;
                var landing = spots.Where(s => Words(arg).Length >= 5 && Words(s.Name).Contains(Words(arg))).ToList();
                if (c.RouteKind == CityRouteKind.LiMarketBoard)
                    landing = spots.Where(s => s.Id != s.Master && c.Aliases.Any(a => Words(a).Length >= 5 && Words(s.Name).Contains(Words(a)))).ToList();
                ctx.Check(landing.Count > 0, $"{c.Key}: no aetheryte or shard named \"{arg}\" (or, for /li mb, an alias)");
                ctx.Check(landing.All(s => s.Territory == board),
                    $"{c.Key}: the board is listed in territory {board} ({Place(tts, board)}), but its landing spot {TestContext.Names(landing.Select(s => $"{s.Name} in {s.Territory} ({Place(tts, s.Territory)})"))} is elsewhere");
                var master = landing[0].Master;
                ctx.Equal(master, ReturnPlanner.CityAetheryte[c.Key], $"{c.Key}: city aetheryte (master of {landing[0].Name})");
                ctx.Check(aes.GetRow(master).IsAetheryte, $"{c.Key}: city aetheryte {master} isn't a main aetheryte");
                ctx.Equal(zone, tts.GetRow(aes.GetRow(master).Territory.RowId).PlaceNameZone.RowId, $"{c.Key}: board zone vs city aetheryte zone");
                // The city's display name is a place of that city.
                var cityPlaces = tts.Where(t => t.PlaceNameZone.RowId == zone).Select(t => t.PlaceName.ValueNullable?.Name.ExtractText() ?? "")
                    .Append(tts.GetRow(board).PlaceNameZone.ValueNullable?.Name.ExtractText() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
                ctx.Check(cityPlaces.Any(p => Words(p).Contains(Words(c.Display))), $"{c.Key}: display \"{c.Display}\" isn't a place in {Place(tts, board)}'s city");
            }
        }, "Board territory (GameSelfTests.BoardTerritory), the Lifestream landing shard, ReturnPlanner.CityAetheryte and MarketCities.Display.");

        yield return GeneralTests.T("StaticTables", "Housing districts, interiors and their linked city aetherytes", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var tts = d.Sheet<TerritoryType>();
            var named = tts.Where(t => (t.PlaceName.ValueNullable?.Name.ExtractText() ?? "").Length > 0).ToList();

            var outdoor = named.Where(t => t.TerritoryIntendedUse.RowId == PlaceTables.UseHousingOutdoor).Select(t => t.RowId).ToHashSet();
            ctx.Check(outdoor.SetEquals(PlaceTables.Districts.Keys), $"outdoor housing territories in the sheet {TestContext.Names(outdoor.Order())} vs PlaceTables.Districts {TestContext.Names(PlaceTables.Districts.Keys.Order())}");
            foreach (var (terr, word) in PlaceTables.Districts)
            {
                ctx.Check(Words(Place(tts, terr)).Contains(word), $"district {terr} \"{Place(tts, terr)}\" vs Lifestream word \"{word}\"");
                var linked = tts.GetRow(terr).Aetheryte.RowId;
                ctx.Equal(terr, PlaceTables.DistrictByLinkedAetheryte.GetValueOrDefault(linked), $"district {Place(tts, terr)}: by its linked aetheryte {linked}");
            }
            ctx.Equal(PlaceTables.Districts.Count, PlaceTables.DistrictByLinkedAetheryte.Count, "one linked aetheryte per district");

            var indoor = named.Where(t => t.TerritoryIntendedUse.RowId == PlaceTables.UseHousingIndoor).Select(t => t.RowId).ToHashSet();
            ctx.Check(indoor.SetEquals(PlaceTables.Interiors.Keys),
                $"named indoor housing territories missing from PlaceTables.Interiors: {TestContext.Names(indoor.Except(PlaceTables.Interiors.Keys).Select(t => $"{t} {Place(tts, t)}"))}; listed but not indoor: {TestContext.Names(PlaceTables.Interiors.Keys.Except(indoor))}");
            foreach (var (terr, kind) in PlaceTables.Interiors)
            {
                var name = Place(tts, terr);
                var want = name.Contains("Apartment Lobby") ? PlaceTables.Indoor.ApartmentLobby
                    : name.Contains("Apartment") ? PlaceTables.Indoor.Apartment
                    : name.Contains("Chambers") ? PlaceTables.Indoor.Chambers
                    : name.Contains("Workshop") ? PlaceTables.Indoor.Workshop
                    : PlaceTables.Indoor.House;
                ctx.Equal(want, kind, $"interior {terr} \"{name}\"");
                var district = PlaceTables.DistrictByLinkedAetheryte.GetValueOrDefault(tts.GetRow(terr).Aetheryte.RowId);
                ctx.Check(district != 0, $"interior {terr} \"{name}\": linked aetheryte {tts.GetRow(terr).Aetheryte.RowId} maps to no district");
                if (kind != PlaceTables.Indoor.Apartment && kind != PlaceTables.Indoor.ApartmentLobby)
                    ctx.Check(name.EndsWith(Place(tts, district), StringComparison.Ordinal), $"interior {terr} \"{name}\" is linked to district {Place(tts, district)}");
            }

            ctx.Equal(1, tts.Count(t => t.TerritoryIntendedUse.RowId == tts.GetRow(PlaceTables.IslandSanctuary).TerritoryIntendedUse.RowId), "territories sharing the Island Sanctuary's intended use");
            ctx.Equal(1, tts.Count(t => t.TerritoryIntendedUse.RowId == tts.GetRow(PlaceTables.Firmament).TerritoryIntendedUse.RowId), "territories sharing the Firmament's intended use");
            ctx.Check(Place(tts, PlaceTables.Firmament).Contains("Firmament"), $"PlaceTables.Firmament {PlaceTables.Firmament} is \"{Place(tts, PlaceTables.Firmament)}\"");
        });

        yield return GeneralTests.T("StaticTables", "Every main aetheryte and visible shard has a position and name", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var spots = Spots().ToDictionary(s => s.Id);
            var tts = d.Sheet<TerritoryType>();
            var missing = new List<string>();
            var noData = new List<uint>();
            var n = 0;
            foreach (var a in d.Sheet<Aetheryte>())
            {
                // Teleport targets (named main aetherytes) and visible aethernet shards in a named zone.
                if (a.Territory.RowId == 0 || Place(tts, a.Territory.RowId).Length == 0)
                    continue;
                var wanted = a.IsAetheryte ? a.PlaceName.RowId != 0 : !a.Invisible && a.AethernetGroup != 0 && a.AethernetName.RowId != 0;
                if (!wanted)
                    continue;
                // Positions exist only through a Level row in the zone or a map marker; a few shards have neither.
                if (!HasPosition(d, a))
                {
                    noData.Add(a.RowId);
                    continue;
                }
                n++;
                if (!spots.TryGetValue(a.RowId, out var s))
                    missing.Add($"{a.RowId} in {a.Territory.RowId} ({Place(tts, a.Territory.RowId)})");
                else
                {
                    ctx.Check(s.Name.Length > 0 && !s.Name.StartsWith("aetheryte ", StringComparison.Ordinal), $"aetheryte {a.RowId}: no name");
                    ctx.Equal(a.Territory.RowId, s.Territory, $"aetheryte {a.RowId}: territory");
                    ctx.Check(a.IsAetheryte ? s.Master == s.Id : spots.TryGetValue(s.Master, out var m) && m.Id == m.Master,
                        $"aetheryte {a.RowId} ({s.Name}): master {s.Master} isn't a main aetheryte");
                }
            }
            ctx.Check(missing.Count == 0, $"{missing.Count} of {n} aetherytes/shards have no position (no way back through them): {TestContext.Names(missing.Take(20))}");
            ctx.Check(scope.Logged.Count == 0, $"Aetherytes logged: {TestContext.Names(scope.Logged)}");
            ctx.Note($"{n} aetherytes/shards placed; the game data places none of {TestContext.Names(noData)}.");
        });

        yield return GeneralTests.T("StaticTables", "Inns: every inn's city has a Lifestream inn index", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var spots = Spots().ToDictionary(s => s.Id);
            var tts = d.Sheet<TerritoryType>();
            var inns = tts.Where(t => t.TerritoryIntendedUse.RowId == PlaceTables.UseInn && Place(tts, t.RowId).Length > 0).ToList();
            ctx.Check(inns.Count > 0, "no inn territory");
            ctx.Check(ReturnPlanner.InnCityTerritories.SequenceEqual(ReturnPlanner.InnCityTerritories.Order()), "InnCityTerritories must be in Lifestream's (sorted) order");
            var cities = new HashSet<uint>();
            foreach (var inn in inns)
            {
                // As StartAnchors.Capture: the inn's linked aetheryte -> its territory -> the index.
                var city = spots.TryGetValue(inn.Aetheryte.RowId, out var s) ? s.Territory : 0;
                cities.Add(city);
                ctx.Check(ReturnPlanner.InnIndexFor(city) >= 0, $"inn {inn.RowId} \"{Place(tts, inn.RowId)}\": city territory {city} has no Lifestream inn index");
            }
            ctx.Check(cities.SetEquals(ReturnPlanner.InnCityTerritories), $"InnCityTerritories lists cities with no inn: {TestContext.Names(ReturnPlanner.InnCityTerritories.Except(cities))}");
        });

        yield return GeneralTests.T("StaticTables", "Housing prompt texts exist in every client language", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var ids = GameDataHarness.GetStatic<uint[]>(typeof(Housing), "EntranceDataIds");
            foreach (var lang in new[] { ClientLanguage.Japanese, ClientLanguage.English, ClientLanguage.German, ClientLanguage.French })
            {
                scope.Language = lang;
                var prompt = Housing.EnterPrompt();
                ctx.Check(prompt.Length > 0, $"{lang}: the estate hall Warp prompt is empty");
                ctx.Check(Housing.IsEnterPrompt(prompt.Replace("\n", " ")), $"{lang}: IsEnterPrompt(\"{prompt}\")");
                var objs = d.Sheet<EObjName>(GameDataHarness.ToLumina(lang));
                var names = ids.Select(i => objs.GetRowOrDefault(i)?.Singular.ExtractText() ?? "").Distinct().ToList();
                ctx.Check(names.Count == 1 && names[0].Length > 0, $"{lang}: house entrance objects {TestContext.Names(ids)} are named {TestContext.Names(names)}");
                // English: the estate hall's own name (a district's estate-hall aetheryte, minus "(Private)") is in the prompt.
                // German words them differently ("Unterkunft" / "Gebaeude"), so only English is held to it.
                if (lang != ClientLanguage.English)
                    continue;
                var hall = d.Sheet<Aetheryte>(GameDataHarness.ToLumina(lang))
                    .Where(a => PlaceTables.Districts.ContainsKey(a.Territory.RowId) && !a.IsAetheryte && a.PlaceName.RowId != 0)
                    .Select(a => a.PlaceName.Value.Name.ExtractText().Split('(', '\uFF08')[0].Trim()).Where(n => n.Length > 0)
                    .GroupBy(n => n).OrderByDescending(g => g.Count()).First().Key;
                ctx.Check(prompt.Contains(hall, StringComparison.OrdinalIgnoreCase), $"{lang}: the Warp prompt \"{prompt}\" doesn't name the {hall}");
            }
        });
    }

    public sealed record Spot(uint Id, uint Master, uint Territory, Vector3 Position, string Name);

    /// <summary>Aetherytes' own table (built from the sheets), read without its unlock lookup.</summary>
    public static List<Spot> Spots()
    {
        typeof(Aetherytes).GetMethod("Build", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        var byId = (System.Collections.IDictionary)GameDataHarness.GetStatic<object>(typeof(Aetherytes), "byId");
        var list = new List<Spot>();
        foreach (var row in byId.Values)
        {
            T P<T>(string n) => (T)row!.GetType().GetProperty(n)!.GetValue(row)!;
            list.Add(new Spot(P<uint>("Id"), P<uint>("MasterId"), P<uint>("TerritoryId"), P<Vector3>("Position"), P<string>("Name")));
        }
        return list;
    }

    private static bool HasPosition(Lumina.GameData d, Aetheryte a)
    {
        var t = a.Territory.RowId;
        if (a.Level.Any(l => l.RowId != 0 && l.ValueNullable is { } lv && lv.Territory.RowId == t))
            return true;
        var mapId = a.Map.RowId != 0 ? a.Map.RowId : d.Sheet<TerritoryType>().GetRowOrDefault(t)?.Map.RowId ?? 0;
        if (d.Sheet<Map>().GetRowOrDefault(mapId) is not { } map || !d.Excel.GetSubrowSheet<MapMarker>().TryGetRow(map.MapMarkerRange, out var rows))
            return false;
        return rows.Any(mk => (mk.DataType == 3 && mk.DataKey.RowId == a.RowId) || (mk.DataType == 4 && a.AethernetName.RowId != 0 && mk.DataKey.RowId == a.AethernetName.RowId));
    }

    public static string Place(Lumina.Excel.ExcelSheet<TerritoryType> tts, uint t)
        => tts.GetRowOrDefault(t)?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;

    // Lowercase letters/digits only: "Leatherworkers' Guild & Shaded Bower" ~ "shaded bower".
    private static string Words(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
}
