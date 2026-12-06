using Emptor.Planning;
using Emptor.Testing;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Issue 24: a trip started anywhere in the game has a way back, or an explicit reason it has none.</summary>
internal static class GameDataReturn
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("ReturnToStart", "Every territory of every intended use gets a way back or an explicit NoTeleport", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var spots = GameDataTables.Spots();
            var byTerritory = spots.ToLookup(s => s.Territory);
            var byId = spots.ToDictionary(s => s.Id);
            AetherSpot ToSpot(GameDataTables.Spot s) => new(s.Id, s.Master, s.Territory, s.Position, s.Name, true);

            var tts = d.Sheet<TerritoryType>();
            var uses = d.Sheet<TerritoryIntendedUse>();
            var kinds = new Dictionary<StartKind, int>();
            var perUse = new SortedDictionary<uint, string>();
            var failures = new List<string>();
            var far = spots.Where(s => s.Id == s.Master).OrderBy(s => s.Id).First();
            var settings = new ReturnSettings { WalkYalms = 120f, Fallback = ReturnFallback.Stay };
            foreach (var tt in tts)
            {
                var name = GameDataTables.Place(tts, tt.RowId);
                if (name.Length == 0)
                    continue; // no place name: never entered by a player
                // As StartAnchors.Capture.
                var use = tt.TerritoryIntendedUse.RowId;
                var canTeleport = tt.TerritoryIntendedUse.ValueNullable?.EnableTeleport ?? true;
                var a = new StartAnchor
                {
                    WorldId = 91, WorldName = "Balmung", TerritoryId = tt.RowId, ZoneName = name,
                    LinkedAetheryteId = tt.Aetheryte.RowId,
                    Kind = PlaceTables.Classify(tt.RowId, use, canTeleport),
                    // Any teleport list has a priced entry; one far away, so it never stands in for a zone-specific way.
                    Prices = { new PricedAetheryte(far.Id, far.Territory, far.Name, 999) },
                };
                switch (a.Kind)
                {
                    case StartKind.HousingOutside or StartKind.HouseInside or StartKind.HouseRoom or StartKind.ApartmentInside or StartKind.ApartmentLobby:
                        a.DistrictTerritoryId = PlaceTables.Districts.ContainsKey(tt.RowId)
                            ? tt.RowId
                            : PlaceTables.DistrictByLinkedAetheryte.GetValueOrDefault(a.LinkedAetheryteId);
                        a.District = PlaceTables.Districts.GetValueOrDefault(a.DistrictTerritoryId, string.Empty);
                        a.Ward = 7;
                        a.Plot = a.Kind is StartKind.ApartmentInside or StartKind.ApartmentLobby ? 0 : 12;
                        a.Room = a.Kind == StartKind.ApartmentInside ? 41 : 0;
                        break;
                    case StartKind.Inn:
                        a.InnIndex = ReturnPlanner.InnIndexFor(byId.TryGetValue(a.LinkedAetheryteId, out var c) ? c.Territory : 0);
                        break;
                }
                var here = byTerritory[tt.RowId].Select(ToSpot).ToList();
                a.Position = here.FirstOrDefault()?.Position + new System.Numerics.Vector3(30, 0, 40) ?? default;
                var linked = byId.TryGetValue(a.LinkedAetheryteId, out var l) ? ToSpot(l) : null;
                kinds[a.Kind] = kinds.GetValueOrDefault(a.Kind) + 1;

                var plan = ReturnPlanner.Plan(a, here, linked, 0, default, settings);
                var what = $"{tt.RowId} \"{name}\" (use {use}, {a.Kind})";
                perUse[use] = perUse.GetValueOrDefault(use) is { Length: > 0 } p ? p : what;
                if (a.Kind == StartKind.NoTeleport)
                {
                    // The explicit answer: the start can't be returned to, so the trip says so up front.
                    ctx.Check(!canTeleport, $"{what}: NoTeleport though teleport is allowed there");
                    continue;
                }
                if (plan.Count == 0)
                    failures.Add($"{what}: no way back");
                else if (a.Kind == StartKind.OpenWorld && (here.Count > 0 || linked is not null) && plan.All(o => o.Tier == ReturnTier.Cheapest))
                    failures.Add($"{what}: has aetherytes ({TestContext.Names(here.Select(h => h.Name).Append(linked?.Name ?? ""))}) but only the cheapest teleport");
                else if (a.Kind is not (StartKind.OpenWorld) && !plan.Any(o => o.LiCommand is not null))
                    failures.Add($"{what}: only generic ways back ({TestContext.Names(plan.Select(o => o.Label))}), no place-specific one");
                else if (plan.Any(o => !o.WalkOnly && o.TeleportTo == 0 && o.LiCommand is null && !o.HomePoint))
                    failures.Add($"{what}: an option with nothing to do");
            }
            ctx.Check(failures.Count == 0, $"{failures.Count} start places without a proper way back: {string.Join("; ", failures.Take(15))}");

            // Every intended use present in the sheet was exercised, and every place-specific kind came up.
            var present = tts.Where(t => GameDataTables.Place(tts, t.RowId).Length > 0).Select(t => t.TerritoryIntendedUse.RowId).ToHashSet();
            ctx.Check(present.SetEquals(perUse.Keys), "intended uses not exercised");
            var missing = Enum.GetValues<StartKind>().Where(k => !kinds.ContainsKey(k)).ToList();
            ctx.Check(missing.Count == 0, $"start kinds no territory produces: {TestContext.Names(missing)}");
            ctx.Note($"{perUse.Count} intended uses; kinds: {string.Join(", ", kinds.Select(k => $"{k.Key} {k.Value}"))}.");
        }, "Housing gets ward 7 / plot 12 / room 41; a one-entry teleport list, fallback Stay. An empty plan is the runner's explicit \"no known way back\", so a priced list must always give one.");
    }
}
