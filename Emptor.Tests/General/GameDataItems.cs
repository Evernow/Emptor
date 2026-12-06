using System.Reflection;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Testing;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Item-sheet rules: who can wear what, unique items (issues 10/31), the item name index.</summary>
internal static class GameDataItems
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("EquipRules", "Every category x every job agrees with the sheet's own job columns", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var jobs = Jobs(d);
            var raw = d.Excel.GetSheet<RawRow>(null, "ClassJobCategory");
            var abbrev = jobs.ToDictionary(j => j.Id, j => j.Abbrev);
            var named = 0;
            foreach (var cat in d.Sheet<ClassJobCategory>())
            {
                var truth = jobs.Where(j => InCategory(raw, cat.RowId, j.Id)).Select(j => j.Id).ToHashSet();
                foreach (var j in jobs)
                    ctx.Check(EquipRules.JobInCategory(cat, j.Id) == truth.Contains(j.Id),
                        $"category {cat.RowId} \"{cat.Name.ExtractText()}\", job {j.Id} {j.Abbrev}: JobInCategory = {!truth.Contains(j.Id)}");
                // Cross-check the raw-column reading on categories named by their job abbreviations ("GLA PLD"):
                // every job the name lists is a member (old names omit later jobs, so not the reverse).
                var tokens = cat.Name.ExtractText().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length > 0 && tokens.All(t => abbrev.ContainsValue(t)))
                {
                    named++;
                    var listed = jobs.Where(j => tokens.Contains(j.Abbrev)).ToList();
                    ctx.Check(listed.All(j => truth.Contains(j.Id)), $"category {cat.RowId} \"{cat.Name.ExtractText()}\": raw columns give {TestContext.Names(truth.Select(id => abbrev[id]))}");
                }
            }
            ctx.Check(named > 20, $"only {named} categories are named by job abbreviations: the cross-check didn't run");
            ctx.Note($"{jobs.Count} jobs; {named} categories cross-checked by name.");
        });

        yield return GeneralTests.T("EquipRules", "CantWear over every gear row x every job x level; false for non-gear", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var jobs = Jobs(d);
            var raw = d.Excel.GetSheet<RawRow>(null, "ClassJobCategory");
            var member = new Dictionary<uint, HashSet<uint>>();
            HashSet<uint> Members(uint cat) => member.TryGetValue(cat, out var s) ? s
                : member[cat] = jobs.Where(j => InCategory(raw, cat, j.Id)).Select(j => j.Id).ToHashSet();
            using var scope = GameDataHarness.Use(d);
            scope.ClearPlayer();
            var rng = new Random(3131);
            int gear = 0, other = 0;
            foreach (var it in d.Sheet<Item>())
            {
                if (it.EquipSlotCategory.RowId == 0 || it.ClassJobCategory.RowId == 0)
                {
                    var j = jobs[rng.Next(jobs.Count)];
                    var lv = rng.Next(1, 101);
                    ctx.Check(!EquipRules.CantWear(j.Id, lv, it.RowId), $"item {it.RowId} \"{it.Name.ExtractText()}\" isn't gear: CantWear({j.Abbrev}, {lv}) must be false");
                    other++;
                    continue;
                }
                var ins = Members(it.ClassJobCategory.RowId);
                int le = it.LevelEquip;
                foreach (var j in jobs)
                {
                    // The boundary both ways, plus a random level.
                    foreach (var lv in new[] { Math.Max(1, le - 1), le, rng.Next(1, 101) })
                    {
                        var want = !(ins.Contains(j.Id) && lv >= le);
                        if (EquipRules.CantWear(j.Id, lv, it.RowId) != want)
                            throw new TestFailedException($"item {it.RowId} \"{it.Name.ExtractText()}\" (category {it.ClassJobCategory.RowId}, equip lv {le}), {j.Abbrev} lv {lv}: CantWear should be {want}");
                    }
                }
                gear++;
            }
            ctx.Note($"{gear} gear rows x {jobs.Count} jobs, {other} non-gear rows.");
        }, "No player: the race/sex rule is open. Truth: ClassJobCategory's raw bool column 1 + ClassJob id, Item.LevelEquip.");

        yield return GeneralTests.T("EquipRules", "Race/sex rule over every EquipRaceCategory row x race x sex", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var raw = d.Excel.GetSheet<RawRow>(null, "EquipRaceCategory");
            var bools = Enumerable.Range(0, raw.Columns.Count).Where(i => raw.Columns[i].Type.ToString().Contains("Bool")).ToList();
            var races = d.Sheet<Race>().Where(r => r.RowId > 0 && r.Masculine.ExtractText().Length > 0).Select(r => r.RowId).ToList();
            // Columns: one per Race row (in row order), then male, female.
            ctx.Equal(races.Count + 2, bools.Count, "EquipRaceCategory bool columns = races + male + female");
            var n = 0;
            foreach (var rule in d.Sheet<EquipRaceCategory>())
            {
                var row = raw.GetRow(rule.RowId);
                foreach (var race in races)
                {
                    foreach (var female in new[] { false, true })
                    {
                        var want = (bool)row.ReadColumn(bools[(int)race - 1]) && (bool)row.ReadColumn(bools[female ? races.Count + 1 : races.Count]);
                        ctx.Check(EquipRules.RaceAllows(rule, (byte)race, female) == want, $"EquipRaceCategory {rule.RowId}, race {race}, female={female}: RaceAllows should be {want}");
                        n++;
                    }
                }
                ctx.Check(!EquipRules.RaceAllows(rule, 0, false) && !EquipRules.RaceAllows(rule, (byte)(races.Count + 1), true), $"EquipRaceCategory {rule.RowId}: an unknown race is never allowed");
            }
            ctx.Note($"{n} race/sex cases.");
        });

        yield return GeneralTests.T("Unique", "Every Item row: unique, marketable and stack size as the sheet says", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var uniques = ItemResolver.UniqueMarketable().ToHashSet();
            var want = new HashSet<uint>();
            foreach (var it in d.Sheet<Item>())
            {
                var id = it.RowId;
                ctx.Check(ItemResolver.IsUnique(id) == it.IsUnique, $"item {id}: IsUnique");
                ctx.Check(ItemResolver.IsMarketable(id) == (it.ItemSearchCategory.RowId != 0), $"item {id}: IsMarketable");
                ctx.Equal((int)Math.Max(1, it.StackSize), Inventory.StackSize(id), $"item {id}: stack size");
                // A unique item can't stack: a misread IsUnique column would break this.
                if (it.IsUnique)
                    ctx.Check(it.StackSize <= 1, $"item {id} \"{it.Name.ExtractText()}\" is unique but stacks to {it.StackSize}: IsUnique reads the wrong column?");
                if (it.IsUnique && it.ItemSearchCategory.RowId != 0 && !it.IsUntradable)
                {
                    want.Add(id);
                    // What a buyer of N gets: at most one, none when one is held.
                    for (var wanted = 0; wanted <= 3; wanted++)
                        for (var held = 0; held <= 2; held++)
                        {
                            var cap = UniqueRules.Cap(wanted, held);
                            var expect = wanted == 0 ? 0 : held >= 1 ? 0 : 1;
                            ctx.Check(cap == expect, $"unique item {id}: wanted {wanted}, held {held} -> {cap}, expected {expect}");
                            ctx.Check((UniqueRules.Note(it.Name.ExtractText(), wanted, held) is null) == (cap == wanted), $"unique item {id}: note iff lowered ({wanted}, {held})");
                        }
                }
            }
            ctx.Check(want.SetEquals(uniques), $"UniqueMarketable differs from the sheet: extra {TestContext.Names(uniques.Except(want))}, missing {TestContext.Names(want.Except(uniques))}");
            ctx.Check(want.Count > 0, "no marketable unique item in the sheet");
            ctx.Note($"{want.Count} marketable unique items.");
        });

        yield return GeneralTests.T("Unique", "Unique holdings use the game's own count, never per-container sums", ctx =>
        {
            var held = typeof(Inventory).GetMethod(nameof(Inventory.Held))!;
            var reached = Reach(held);
            var bad = reached.Where(m => m == typeof(Inventory).GetMethod(nameof(Inventory.InSaddlebags))
                                         || m.GetParameters().Any(p => p.ParameterType.Name == "InventoryType"))
                .Select(IlMethod.Name).Distinct().ToList();
            ctx.Check(bad.Count == 0, $"Inventory.Held counts containers itself ({TestContext.Names(bad)}): the saddlebags don't count toward a unique item");
            var game = reached.Where(m => m.Name == "GetInventoryItemCount").ToList();
            ctx.Check(game.Count > 0, "Inventory.Held no longer asks the game (InventoryManager.GetInventoryItemCount)");

            // Every caller of the unique cap reads Inventory.Held and never the saddlebags (Count = bags only, for subtracting).
            var cap = typeof(UniqueRules).GetMethod(nameof(UniqueRules.Cap))!;
            var counts = new[] { typeof(Inventory).GetMethod(nameof(Inventory.InSaddlebags))! };
            var callers = 0;
            foreach (var m in IlMethod.AllMethods(typeof(Plugin).Assembly).Where(m => !(m.DeclaringType?.Namespace ?? "").StartsWith("Emptor.Testing", StringComparison.Ordinal)))
            {
                var calls = Calls(m).ToList();
                if (!calls.Contains(cap) || m.DeclaringType == typeof(UniqueRules))
                    continue;
                callers++;
                ctx.Check(calls.Contains(held), $"{IlMethod.Name(m)} caps a unique item without Inventory.Held");
                ctx.Check(!calls.Intersect(counts).Any(), $"{IlMethod.Name(m)} caps a unique item and also counts with {TestContext.Names(calls.Intersect(counts).Select(c => c.Name))}");
            }
            ctx.Check(callers > 0, "no caller of UniqueRules.Cap found");
            ctx.Note($"{callers} callers of UniqueRules.Cap; Held reaches {TestContext.Names(game.Select(IlMethod.Name).Distinct())}.");
        }, "IL rule: the plugin keeps no per-InventoryType table, so the game's counter (bags, equipped, armoury) is the classification.");

        yield return GeneralTests.T("ItemLookup", "Every named item resolves by id and by exact name", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            var items = d.Sheet<Item>().Select(i => (i.RowId, Name: i.Name.ExtractText(), Mkt: i.ItemSearchCategory.RowId != 0)).Where(i => i.Name.Length > 0).ToList();
            var byName = items.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var lookup = GameItemLookup.Instance;
            var untrimmed = 0;
            foreach (var i in items)
            {
                if (i.Name != i.Name.Trim())
                {
                    untrimmed++; // a pasted line is trimmed, so only ById reaches these exactly
                    continue;
                }
                var m = lookup.ById(i.RowId);
                ctx.Equal(i.Mkt ? MatchStatus.Matched : MatchStatus.NotMarketable, m.Status, $"ById({i.RowId})");
                var same = byName[i.Name];
                var mkts = same.Where(s => s.Mkt).ToList();
                var n = lookup.ByName((i.RowId % 3) switch { 0 => i.Name.ToUpperInvariant(), 1 => $"  {i.Name} ", _ => i.Name });
                var want = mkts.Count == 1 ? MatchStatus.Matched : mkts.Count > 1 ? MatchStatus.Ambiguous : MatchStatus.NotMarketable;
                ctx.Equal(want, n.Status, $"ByName(\"{i.Name}\")");
                if (want == MatchStatus.Matched)
                    ctx.Equal(mkts[0].RowId, n.ItemId, $"ByName(\"{i.Name}\") id");
            }
            ctx.Note($"{items.Count} named items ({untrimmed} sheet names with outer spaces left to ById).");
        });
    }

    private static List<(uint Id, string Abbrev)> Jobs(Lumina.GameData d)
        => d.Sheet<ClassJob>().Where(j => j.RowId == 0 || j.Abbreviation.ExtractText().Length > 0)
            .Select(j => (j.RowId, j.Abbreviation.ExtractText())).ToList();

    // ClassJobCategory: column 0 is the name, then one bool per ClassJob row.
    private static bool InCategory(ExcelSheet<RawRow> raw, uint cat, uint job)
        => 1 + (int)job < raw.Columns.Count && (bool)raw.GetRow(cat).ReadColumn(1 + (int)job);

    private static IEnumerable<MethodBase> Calls(MethodBase m)
    {
        var il = new IlMethod(m);
        foreach (var ins in il.Instructions)
            if (il.Callee(ins) is { } c)
                yield return c;
    }

    /// <summary>Methods reachable from <paramref name="root"/>, following calls inside the plugin assembly.</summary>
    private static List<MethodBase> Reach(MethodBase root)
    {
        var seen = new HashSet<MethodBase> { root };
        var queue = new Queue<MethodBase>(seen);
        var all = new List<MethodBase>();
        while (queue.Count > 0)
        {
            var m = queue.Dequeue();
            foreach (var c in Calls(m))
            {
                all.Add(c);
                if (c.Module == root.Module && c.GetMethodBody() is not null && seen.Add(c))
                    queue.Enqueue(c);
            }
        }
        return all;
    }
}
