using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Emptor.Buying;

/// <summary>One item of a finished order, as written to the log file and the capture.</summary>
public sealed record ItemSummary(
    uint ItemId, string Name, int Wanted, int Bought, long Gil, StopReason StoppedReason,
    long Ceiling, long PlannedUnitPrice, double? ListingAgeHours)
{
    public Dictionary<string, object?> ToCapture() => new()
    {
        ["itemId"] = ItemId, ["name"] = Name, ["wanted"] = Wanted, ["bought"] = Bought, ["gil"] = Gil,
        ["stoppedReason"] = StoppedReason.ToString(), ["ceiling"] = Ceiling,
        ["plannedUnitPrice"] = PlannedUnitPrice == 0 ? null : PlannedUnitPrice,
        ["listingAgeHours"] = ListingAgeHours is { } h ? System.Math.Round(h, 1) : null,
    };

    public string Describe()
    {
        var s = $"{Name}: wanted {Wanted}, bought {Bought}, {Gil} gil, {StoppedReason}, ceiling {Ceiling}";
        if (PlannedUnitPrice > 0)
            s += $", planned {PlannedUnitPrice}";
        if (ListingAgeHours is { } h)
            s += $", listing {h.ToString("0.#", CultureInfo.InvariantCulture)} h old";
        return s;
    }
}

/// <summary>The one-line per-order summary. Pure.</summary>
public static class OrderSummary
{
    public static List<ItemSummary> Items(BuyOrder o)
    {
        var list = new List<ItemSummary>();
        for (var i = 0; i < o.Request.Items.Count; i++)
        {
            var req = o.Request.Items[i];
            var r = i < o.Items.Count ? o.Items[i] : null;
            list.Add(new ItemSummary(
                r?.ItemId ?? req.ItemId,
                r?.ItemName is { Length: > 0 } n ? n : req.ItemName ?? req.ItemId.ToString(CultureInfo.InvariantCulture),
                req.Quantity, r?.PurchasedQuantity ?? 0, r?.TotalGilSpent ?? 0,
                r?.StoppedReason ?? StopReason.None,
                req.MaxUnitPrice, req.PlannedUnitPrice, req.ListingAgeHours));
        }
        return list;
    }

    public static string Line(BuyOrder o, string? world, IReadOnlyList<ItemSummary> items)
    {
        var board = o.BoardNote ?? (string.IsNullOrWhiteSpace(o.Request.City) ? "default board" : $"city {o.Request.City}");
        return $"ORDER {o.OrderId} {o.State}: world {world ?? "?"}, {board.TrimEnd('.')}, spent {o.TotalGilSpent} gil; "
               + string.Join("; ", items.Select(i => i.Describe()));
    }
}
