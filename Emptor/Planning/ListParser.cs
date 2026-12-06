using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Emptor.Planning;

/// <summary>Outcome of looking up one name or id.</summary>
public enum MatchStatus
{
    Matched = 0,
    Ambiguous = 1,
    NotFound = 2,
    NotMarketable = 3,

    /// <summary>A header, comment or blank line — not an item.</summary>
    Ignored = 4,
}

/// <summary>Result of resolving a name / id against the game's item sheet.</summary>
public sealed record ItemMatch(MatchStatus Status, uint ItemId = 0, string Name = "", IReadOnlyList<(uint Id, string Name)>? Candidates = null)
{
    public static ItemMatch NotFound { get; } = new(MatchStatus.NotFound);
}

/// <summary>Lookups the parser needs. The plugin backs these with Lumina; tests with a dictionary.</summary>
public interface IItemLookup
{
    /// <summary>Exact name (case-insensitive) → item, or ambiguous / not found / not marketable.
    /// Implementations may fall back to a unique partial match.</summary>
    ItemMatch ByName(string name);

    /// <summary>Item id → item, or not found / not marketable.</summary>
    ItemMatch ById(uint id);
}

/// <summary>One line of the pasted text, as understood.</summary>
public sealed class ParsedLine
{
    public int LineNumber { get; set; }
    public string Raw { get; set; } = string.Empty;
    public string? Section { get; set; }
    public string Text { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public bool Hq { get; set; }
    public ItemMatch Match { get; set; } = ItemMatch.NotFound;
}

/// <summary>A section header seen in the paste ("Final items", "Crystals", …).</summary>
public sealed class ParsedSection
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether lines under it count by default (crafted-item sections don't).</summary>
    public bool IncludedByDefault { get; set; } = true;

    public int ItemLines { get; set; }
}

/// <summary>A merged, matched shopping-list entry.</summary>
public sealed class ParsedItem
{
    public uint ItemId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public bool Hq { get; set; }
    public List<int> FromLines { get; set; } = new();
}

public sealed class ParseResult
{
    public List<ParsedLine> Lines { get; } = new();
    public List<ParsedSection> Sections { get; } = new();

    /// <summary>Which input shape was detected (for the preview / logs).</summary>
    public string Format { get; set; } = "lines";

    /// <summary>
    /// Matched lines merged per (item, HQ), honouring section choices.
    /// <paramref name="includeSection"/> null = each section's default.
    /// </summary>
    public List<ParsedItem> Items(Func<string, bool>? includeSection = null)
    {
        var include = includeSection ?? (name =>
            Sections.FirstOrDefault(s => s.Name == name)?.IncludedByDefault ?? true);
        var merged = new Dictionary<(uint, bool), ParsedItem>();
        var order = new List<(uint, bool)>();
        foreach (var l in Lines)
        {
            if (l.Match.Status != MatchStatus.Matched || l.Quantity <= 0)
                continue;
            if (l.Section is not null && !include(l.Section))
                continue;
            var key = (l.Match.ItemId, l.Hq);
            if (!merged.TryGetValue(key, out var pi))
            {
                pi = new ParsedItem { ItemId = l.Match.ItemId, Name = l.Match.Name, Hq = l.Hq };
                merged[key] = pi;
                order.Add(key);
            }
            pi.Quantity += l.Quantity;
            pi.FromLines.Add(l.LineNumber);
        }
        return order.Select(k => merged[k]).ToList();
    }

    public int Count(MatchStatus s) => Lines.Count(l => l.Match.Status == s);
}

/// <summary>
/// Turns pasted text into a shopping list. Accepts, mixed freely:
/// <list type="bullet">
/// <item>"3x Darksteel Ore", "3 x Darksteel Ore", "Darksteel Ore x3", "Darksteel Ore 3",
/// "3 Darksteel Ore", "Darksteel Ore: 3", "Darksteel Ore&lt;tab&gt;3", a bare name (= 1)</item>
/// <item>Teamcraft / Artisan copied lists, including section headers ("Final items:", "Pre crafts:", "Crystals:")</item>
/// <item>HQ markers: "HQ", "(HQ)", "[HQ]" or the game's HQ glyph</item>
/// <item>Item ids ("5111 x3", "5111")</item>
/// <item>CSV with a header row (name/item/id, qty/quantity/amount, hq)</item>
/// <item>A Teamcraft import link or raw import string ("id,recipe,qty;…", base64 in the link)</item>
/// </list>
/// </summary>
public static class ListParser
{
    public const char HqGlyph = '';

    // Sections whose items you craft rather than buy — excluded by default.
    private static readonly string[] CraftedSectionWords =
    {
        "final item", "final items", "finals", "pre craft", "pre crafts", "pre-craft", "pre-crafts",
        "precraft", "precrafts", "precraft items", "pre-craft items", "intermediate", "intermediates",
        "craftable", "craftables", "crafts", "to craft", "items to craft",
    };

    private static readonly Regex QtyFirst = new(@"^(?<q>\d[\d,.]*)\s*[x×*]\s*(?<n>.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QtyLastX = new(@"^(?<n>.+?)\s*[x×*]\s*(?<q>\d[\d,.]*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QtyFirstSpace = new(@"^(?<q>\d[\d,.]*)\s+(?<n>.+)$", RegexOptions.Compiled);
    private static readonly Regex QtyLastSep = new(@"^(?<n>.+?)(?:\s*[:=\t,;]\s*|\s+)(?<q>\d[\d,.]*)$", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^\s*(?:[-*•·>]+|\d+[.)]\s+|\[[ xX✓]?\])\s*", RegexOptions.Compiled);
    private static readonly Regex Progress = new(@"\s*\(?\b(?<done>\d[\d,]*)\s*/\s*(?<total>\d[\d,]*)\)?\s*$", RegexOptions.Compiled);
    private static readonly Regex HqToken = new(@"(?:^|\s|\()(?:\(HQ\)|\[HQ\]|HQ)(?=$|\s|\))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TeamcraftImport = new(@"^\s*\d+\s*,\s*(?:null|\d+)\s*,\s*\d+\s*(?:;\s*\d+\s*,\s*(?:null|\d+)\s*,\s*\d+\s*)*;?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TeamcraftLink = new(@"ffxivteamcraft\.com/import/(?<b>[A-Za-z0-9+/=_%\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static ParseResult Parse(string? text, IItemLookup lookup)
    {
        var result = new ParseResult();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        var trimmed = text.Trim();

        // Teamcraft import link or raw import string → ids.
        var link = TeamcraftLink.Match(trimmed);
        if (link.Success && DecodeTeamcraftLink(link.Groups["b"].Value) is { } decoded)
        {
            result.Format = "teamcraft-link";
            ParseTeamcraftImport(decoded, lookup, result);
            return result;
        }
        if (TeamcraftImport.IsMatch(trimmed))
        {
            result.Format = "teamcraft-import";
            ParseTeamcraftImport(trimmed, lookup, result);
            return result;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        if (TryParseCsv(lines, lookup, result))
            return result;

        string? section = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = Clean(raw);
            if (line.Length == 0 || line.StartsWith("//"))
                continue;

            if (IsSectionHeader(line, out var header))
            {
                section = header;
                if (result.Sections.All(s => s.Name != header))
                    result.Sections.Add(new ParsedSection { Name = header, IncludedByDefault = !IsCraftedSection(header) });
                continue;
            }

            var pl = ParseLine(line, lookup);
            pl.LineNumber = i + 1;
            pl.Raw = raw;
            pl.Section = section;
            result.Lines.Add(pl);
            if (section is not null && pl.Match.Status == MatchStatus.Matched)
                result.Sections.First(s => s.Name == section).ItemLines++;
        }

        if (result.Sections.Count > 0)
            result.Format = "sectioned";
        return result;
    }

    /// <summary>Parse a single "qty name" style line (already cleaned of bullets).</summary>
    public static ParsedLine ParseLine(string line, IItemLookup lookup)
    {
        var text = line.Trim();
        var hq = false;
        if (text.Contains(HqGlyph))
        {
            hq = true;
            text = text.Replace(HqGlyph.ToString(), " ").Trim();
        }

        // Teamcraft-style progress "Name 3/10": the total is the amount wanted.
        var prog = Progress.Match(text);
        int? progressTotal = null;
        if (prog.Success && TryQty(prog.Groups["total"].Value, out var tot))
        {
            progressTotal = tot;
            text = text[..prog.Index].Trim();
        }

        if (HqToken.IsMatch(text))
        {
            hq = true;
            text = HqToken.Replace(text, " ").Trim();
            text = Regex.Replace(text, @"\s{2,}", " ");
        }

        var candidates = new List<(string Name, int Qty)>();
        if (progressTotal is { } pt)
        {
            candidates.Add((text, pt));
        }
        else
        {
            AddIfMatch(QtyFirst, text, candidates);
            AddIfMatch(QtyLastX, text, candidates);
            AddIfMatch(QtyFirstSpace, text, candidates);
            AddIfMatch(QtyLastSep, text, candidates);
            candidates.Add((text, 1));
        }

        // A bare number is an item id ("5111"), as is "5111 x3".
        ParsedLine? best = null;
        foreach (var (name, qty) in candidates)
        {
            var n = name.Trim().Trim('"', '\'', ',', ';', ':').Trim();
            if (n.Length == 0)
                continue;
            var match = uint.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? lookup.ById(id)
                : lookup.ByName(n);
            var pl = new ParsedLine { Text = n, Quantity = qty, Hq = hq, Match = match };
            if (match.Status == MatchStatus.Matched)
                return Prefer(pl, text, lookup);
            best ??= pl.Match.Status is MatchStatus.Ambiguous or MatchStatus.NotMarketable ? pl : null;
        }

        // Nothing matched exactly: report the most informative failure, using the
        // first (most specific) quantity reading so the preview shows a sane amount.
        if (best is not null)
            return best;
        var first = candidates[0];
        return new ParsedLine { Text = first.Name.Trim(), Quantity = first.Qty, Hq = hq, Match = ItemMatch.NotFound };
    }

    /// <summary>Keep a whole-line name when the line itself is an item ("Grade 8 Tincture of Strength").</summary>
    private static ParsedLine Prefer(ParsedLine pl, string wholeLine, IItemLookup lookup)
    {
        if (pl.Text.Length == wholeLine.Length)
            return pl;
        var whole = lookup.ByName(wholeLine);
        // Only when the number was *glued* to the name without an x — "3x Name" is never a name.
        if (whole.Status == MatchStatus.Matched && !Regex.IsMatch(wholeLine, @"(^\d[\d,]*\s*[x×*])|([x×*]\s*\d[\d,]*$)", RegexOptions.IgnoreCase))
            return new ParsedLine { Text = wholeLine, Quantity = 1, Hq = pl.Hq, Match = whole };
        return pl;
    }

    private static void AddIfMatch(Regex rx, string text, List<(string, int)> into)
    {
        var m = rx.Match(text);
        if (m.Success && TryQty(m.Groups["q"].Value, out var q))
            into.Add((m.Groups["n"].Value, q));
    }

    private static bool TryQty(string s, out int qty)
    {
        var digits = s.Replace(",", string.Empty).Replace(".", string.Empty);
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out qty) && qty > 0;
    }

    private static string Clean(string raw)
    {
        var s = raw.Trim();
        s = Bullet.Replace(s, string.Empty, 1);
        // Teamcraft sometimes prefixes an icon glyph from the private-use area; keep the HQ glyph.
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (c == HqGlyph || !(c >= '' && c <= ''))
                sb.Append(c);
        return sb.ToString().Trim();
    }

    private static bool IsSectionHeader(string line, out string header)
    {
        header = string.Empty;
        var t = line.Trim();
        if (t.EndsWith(':'))
        {
            var name = t.TrimEnd(':').Trim();
            // "Darksteel Ore:" with nothing after it is a header only if it isn't "name: qty".
            if (name.Length > 0 && !Regex.IsMatch(name, @"\d$"))
            {
                header = name;
                return true;
            }
        }
        // Markdown / bracket headers: "## Crystals", "[Final items]", "=== Gathered ===".
        var m = Regex.Match(t, @"^(?:#{1,6}\s+(?<h>.+)|\[(?<h>[^\]]+)\]|={2,}\s*(?<h>.+?)\s*={2,}|-{2,}\s*(?<h>.+?)\s*-{2,})$");
        if (m.Success)
        {
            header = m.Groups["h"].Value.Trim().TrimEnd(':');
            return header.Length > 0;
        }
        return false;
    }

    public static bool IsCraftedSection(string header)
    {
        var h = header.Trim().ToLowerInvariant();
        return CraftedSectionWords.Any(w => h == w || h.StartsWith(w + " ") || h.StartsWith(w + "("));
    }

    // ---- Teamcraft import ------------------------------------------------

    /// <summary>Decode the base64 part of ffxivteamcraft.com/import/&lt;b64&gt;. Null if it isn't valid.</summary>
    public static string? DecodeTeamcraftLink(string b64)
    {
        try
        {
            var s = Uri.UnescapeDataString(b64).Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(s));
            return TeamcraftImport.IsMatch(text) ? text : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Build a Teamcraft import link for a list (the inverse of the above).</summary>
    public static string ToTeamcraftLink(IEnumerable<(uint ItemId, int Quantity)> items)
    {
        var s = string.Join(';', items.Select(i => string.Create(CultureInfo.InvariantCulture, $"{i.ItemId},null,{i.Quantity}")));
        return "https://ffxivteamcraft.com/import/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
    }

    private static void ParseTeamcraftImport(string s, IItemLookup lookup, ParseResult result)
    {
        var n = 0;
        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            n++;
            var f = part.Split(',', StringSplitOptions.TrimEntries);
            if (f.Length < 3
                || !uint.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var qty))
                continue;
            result.Lines.Add(new ParsedLine
            {
                LineNumber = n, Raw = part, Text = id.ToString(CultureInfo.InvariantCulture),
                Quantity = qty, Match = lookup.ById(id),
            });
        }
    }

    // ---- CSV -------------------------------------------------------------

    private static bool TryParseCsv(string[] lines, IItemLookup lookup, ParseResult result)
    {
        var firstIdx = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (firstIdx < 0)
            return false;
        var header = lines[firstIdx];
        var sep = header.Contains('\t') ? '\t' : header.Contains(';') && !header.Contains(',') ? ';' : ',';
        var cols = SplitCsv(header, sep).Select(c => c.Trim().ToLowerInvariant()).ToList();
        int Col(params string[] names) => cols.FindIndex(c => names.Contains(c));

        var nameCol = Col("name", "item", "item name", "itemname");
        var idCol = Col("id", "itemid", "item id", "item_id");
        var qtyCol = Col("qty", "quantity", "amount", "count", "total", "needed", "need");
        var hqCol = Col("hq", "quality");
        if ((nameCol < 0 && idCol < 0) || qtyCol < 0)
            return false;

        result.Format = "csv";
        for (var i = firstIdx + 1; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0)
                continue;
            var f = SplitCsv(lines[i], sep);
            string Get(int c) => c >= 0 && c < f.Count ? f[c].Trim() : string.Empty;

            var qtyOk = TryQty(Get(qtyCol), out var qty);
            var hqText = Get(hqCol).ToLowerInvariant();
            var hq = hqText is "1" or "true" or "yes" or "y" or "hq";

            ItemMatch match;
            var text = Get(nameCol);
            if (idCol >= 0 && uint.TryParse(Get(idCol), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0)
            {
                match = lookup.ById(id);
                if (text.Length == 0) text = Get(idCol);
            }
            else
            {
                match = text.Length == 0 ? ItemMatch.NotFound : lookup.ByName(text);
            }

            result.Lines.Add(new ParsedLine
            {
                LineNumber = i + 1, Raw = lines[i], Text = text,
                Quantity = qtyOk ? qty : 0, Hq = hq, Match = match,
            });
        }
        return true;
    }

    private static List<string> SplitCsv(string line, char sep)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == sep) { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }
}
