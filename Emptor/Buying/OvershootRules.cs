using System;

namespace Emptor.Buying;

/// <summary>Whether a listing's stack fits an order line's overshoot limit.</summary>
public static class OvershootRules
{
    /// <summary>
    /// Limit policy: the stack may exceed what's still needed by at most Limit % of
    /// the line's quantity. (v5 also counted units already bought, so after a first
    /// buy it refused stacks the limit allows.)
    /// </summary>
    public static bool LimitAllows(int stack, int remaining, int quantity, int limitPercent)
        => stack <= remaining + Allowance(quantity, limitPercent);

    /// <summary>ceil(quantity x percent / 100) in exact integers (doubles overshoot: 25 x 0.28 = 7.000000000000001).</summary>
    public static long Allowance(int quantity, int limitPercent)
    {
        var p = (long)quantity * limitPercent;
        return p >= 0 ? (p + 99) / 100 : -(-p / 100);
    }
}
