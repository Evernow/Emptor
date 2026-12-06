using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace Emptor.GameData;

/// <summary>Read-only look at the player's bags (no retainers, no armoury).</summary>
public static class Inventory
{
    /// <summary>Shards, crystals and clusters (ids 2–19) live in their own crystal bag.</summary>
    public static bool IsCrystal(uint itemId) => itemId is >= 2 and <= 19;

    /// <summary>Units of an item in the bags + crystal bag. <paramref name="hq"/> null = NQ and HQ together.</summary>
    public static unsafe int Count(uint itemId, bool? hq = null)
    {
        try
        {
            var im = InventoryManager.Instance();
            if (im == null)
                return 0;
            return hq switch
            {
                true => im->GetInventoryItemCount(itemId, true, false, false),
                false => im->GetInventoryItemCount(itemId, false, false, false),
                null => im->GetInventoryItemCount(itemId, false, false, false)
                        + im->GetInventoryItemCount(itemId, true, false, false),
            };
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Inventory count for {itemId} failed.");
            return 0;
        }
    }

    /// <summary>
    /// Copies of an item the game counts against a unique item: bags, equipped
    /// gear and the armoury chest, NQ and HQ. The saddlebags don't count.
    /// </summary>
    public static unsafe int Held(uint itemId)
    {
        try
        {
            var im = InventoryManager.Instance();
            if (im == null)
                return 0;
            return im->GetInventoryItemCount(itemId, false, true, true) + im->GetInventoryItemCount(itemId, true, true, true);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Held count for {itemId} failed.");
            return 0;
        }
    }

    /// <summary>Copies in the chocobo saddlebags (which don't count toward a unique item).</summary>
    public static unsafe int InSaddlebags(uint itemId)
    {
        try
        {
            var im = InventoryManager.Instance();
            if (im == null)
                return 0;
            var n = 0;
            foreach (var bag in new[] { InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2 })
                n += im->GetItemCountInContainer(itemId, bag, false) + im->GetItemCountInContainer(itemId, bag, true);
            return n;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Saddlebag count for {itemId} failed.");
            return 0;
        }
    }

    /// <summary>Empty slots across the four main bags.</summary>
    public static unsafe int FreeBagSlots()
    {
        try
        {
            var im = InventoryManager.Instance();
            return im == null ? 0 : (int)im->GetEmptySlotsInBag();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Free-slot count failed.");
            return 0;
        }
    }

    /// <summary>The item's stack size (999 for most materials, 9999 for crystals, 1 for gear).</summary>
    public static int StackSize(uint itemId)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        return sheet.TryGetRow(itemId, out var row) ? (int)Math.Max(1, row.StackSize) : 1;
    }

    /// <summary>
    /// Extra bag slots buying <paramref name="units"/> more of an item needs, assuming
    /// existing stacks get topped up first. Crystals need none.
    /// </summary>
    public static int SlotsNeeded(uint itemId, bool hq, int units)
    {
        if (units <= 0 || IsCrystal(itemId))
            return 0;
        var stack = StackSize(itemId);
        var have = Count(itemId, hq);
        int Slots(int n) => n <= 0 ? 0 : (n + stack - 1) / stack;
        return Math.Max(0, Slots(have + units) - Slots(have));
    }
}
