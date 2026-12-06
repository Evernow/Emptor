using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Buying;

public enum ListingsDecision
{
    Wait,
    /// <summary>Every announced listing has arrived: read, and keep what was read as seen listings.</summary>
    Read,
    /// <summary>Waited too long: read what has arrived, but don't keep it as seen listings.</summary>
    ReadFallback,
    NoListings,
}

/// <summary>
/// When a board's listings can be read. The game announces the count first and
/// sends the rows in pages of 10; until the last page arrives the result cache
/// still holds rows from the previous search. InfoProxyItemSearch.WaitingForListings
/// is no help: captures show it stays set long after the last page. Pure.
/// </summary>
public static class ListingsGate
{
    public static readonly TimeSpan Stable = TimeSpan.FromMilliseconds(700);
    public static readonly TimeSpan Fallback = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan EmptyAfter = TimeSpan.FromSeconds(3);

    /// <param name="count">Listings the game announced.</param>
    /// <param name="received">Listings for this item received since the listings were opened.</param>
    /// <param name="sinceCountChange">Time since <paramref name="count"/> last changed.</param>
    /// <param name="elapsed">Time since the listings were opened (or the re-read began).</param>
    public static ListingsDecision Decide(int count, int received, TimeSpan sinceCountChange, TimeSpan elapsed)
    {
        var settled = sinceCountChange >= Stable;
        if (count > 0)
        {
            if (settled && received >= count)
                return ListingsDecision.Read;
            return elapsed > Fallback ? ListingsDecision.ReadFallback : ListingsDecision.Wait;
        }
        return settled && elapsed > EmptyAfter ? ListingsDecision.NoListings : ListingsDecision.Wait;
    }

    /// <summary>
    /// The cache rows that belong to this search. With nothing received (the listings
    /// event never fired, e.g. after a game update) every row is kept, as before.
    /// </summary>
    public static List<T> FromThisSearch<T>(IEnumerable<T> rows, Func<T, ulong> id, IReadOnlyCollection<ulong> received,
        out int skipped)
    {
        var all = rows.ToList();
        if (received.Count == 0)
        {
            skipped = 0;
            return all;
        }
        var set = received as ISet<ulong> ?? new HashSet<ulong>(received);
        var kept = all.Where(r => set.Contains(id(r))).ToList();
        skipped = all.Count - kept.Count;
        return kept;
    }
}
