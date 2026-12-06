using System;
using System.Collections.Generic;
using System.Linq;
using Emptor.Planning;
using Lumina.Excel.Sheets;

namespace Emptor.GameData;

/// <summary>
/// <see cref="IItemLookup"/> over the game's Item sheet, for the list parser.
/// Builds a name index once (marketable and not), so a 100-line paste resolves
/// instantly instead of scanning the sheet per line.
/// </summary>
public sealed class GameItemLookup : IItemLookup
{
    private static readonly object Gate = new();
    private static Dictionary<string, List<(uint Id, bool Marketable)>>? byName;
    private static List<(uint Id, string Name, bool Marketable)>? all;

    public static GameItemLookup Instance { get; } = new();

    private static void EnsureIndex()
    {
        lock (Gate)
        {
            if (byName is not null)
                return;
            var names = new Dictionary<string, List<(uint, bool)>>(StringComparer.OrdinalIgnoreCase);
            var list = new List<(uint, string, bool)>();
            foreach (var row in Plugin.DataManager.GetExcelSheet<Item>())
            {
                var n = row.Name.ExtractText();
                if (n.Length == 0)
                    continue;
                var marketable = row.ItemSearchCategory.RowId != 0;
                if (!names.TryGetValue(n, out var l))
                    names[n] = l = new List<(uint, bool)>();
                l.Add((row.RowId, marketable));
                list.Add((row.RowId, n, marketable));
            }
            all = list;
            byName = names;
        }
    }

    public ItemMatch ById(uint id)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        if (id == 0 || !sheet.TryGetRow(id, out var row) || row.Name.ExtractText().Length == 0)
            return ItemMatch.NotFound;
        var name = row.Name.ExtractText();
        return row.ItemSearchCategory.RowId != 0
            ? new ItemMatch(MatchStatus.Matched, id, name)
            : new ItemMatch(MatchStatus.NotMarketable, id, name);
    }

    public ItemMatch ByName(string name)
    {
        EnsureIndex();
        var n = name.Trim();
        if (n.Length == 0)
            return ItemMatch.NotFound;

        if (byName!.TryGetValue(n, out var exact))
        {
            var m = exact.Where(e => e.Marketable).ToList();
            if (m.Count == 1)
                return ById(m[0].Id);
            if (m.Count > 1)
                return new ItemMatch(MatchStatus.Ambiguous, Candidates: m.Select(e => (e.Id, ItemResolver.GetName(e.Id))).ToList());
            return new ItemMatch(MatchStatus.NotMarketable, exact[0].Id, ItemResolver.GetName(exact[0].Id));
        }

        // No exact name: accept a unique marketable partial match of 4+ characters,
        // otherwise offer up to 8 candidates (shortest names first).
        if (n.Length < 4)
            return ItemMatch.NotFound;
        var partial = all!.Where(e => e.Marketable && e.Name.Contains(n, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name.Length).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(9).ToList();
        if (partial.Count == 1)
            return new ItemMatch(MatchStatus.Matched, partial[0].Id, partial[0].Name);
        if (partial.Count > 1)
            return new ItemMatch(MatchStatus.Ambiguous, Candidates: partial.Take(8).Select(e => (e.Id, e.Name)).ToList());
        return ItemMatch.NotFound;
    }
}
