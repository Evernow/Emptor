using System;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Emptor.GameData;

/// <summary>Small read-only helpers over game state that the buy runner needs.</summary>
public static class GameState
{
    /// <summary>
    /// Conditions under which the game refuses (or it is unsafe) to drive the
    /// marketboard. Mirrors MarketMafioso's PurchaseBlockingConditions.
    /// </summary>
    private static readonly ConditionFlag[] BlockingConditions =
    {
        ConditionFlag.Emoting,
        ConditionFlag.Mounted,
        ConditionFlag.Crafting,
        ConditionFlag.Gathering,
        ConditionFlag.PlayingMiniGame,
        ConditionFlag.Occupied,
        ConditionFlag.InCombat,
        ConditionFlag.Occupied30,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.OccupiedInQuestEvent,
    };

    /// <summary>
    /// Conditions that abort or block an aetheryte teleport (the thing Lifestream
    /// does to reach a board / world). Returns the flag name, or null if clear.
    /// </summary>
    private static readonly ConditionFlag[] TeleportBlockingConditions =
    {
        ConditionFlag.InCombat,
        ConditionFlag.Occupied,
        ConditionFlag.Occupied30,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.Crafting,
        ConditionFlag.Gathering,
    };

    public static string? GetTeleportBlock()
    {
        if (!Plugin.ClientState.IsLoggedIn)
            return "not logged in";
        foreach (var flag in TeleportBlockingConditions)
            if (Plugin.Condition[flag])
                return flag.ToString();
        return null;
    }

    /// <summary>Null when it is fine to act, otherwise a human-readable reason.</summary>
    public static string? GetBlockReason()
    {
        if (!Plugin.ClientState.IsLoggedIn)
            return "Not logged in.";

        foreach (var flag in BlockingConditions)
        {
            if (Plugin.Condition[flag])
                return $"Cannot use the marketboard while {Emptor.Logging.LogText.Readable(flag.ToString())}.";
        }

        return null;
    }

    public static unsafe long GetGil()
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0 : (long)manager->GetGil();
    }

    public static System.Numerics.Vector3 PlayerPosition()
        => Plugin.ObjectTable.LocalPlayer?.Position ?? default;

    /// <summary>Zoning between areas (aetheryte teleport, world hop, city transition).</summary>
    public static bool IsBetweenAreas
        => Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51];

    /// <summary>Current territory (zone) id. 0 when not in the world.</summary>
    public static uint TerritoryId => Plugin.ClientState.TerritoryType;

    /// <summary>
    /// True in combat. The only <see cref="GetBlockReason"/> condition that is a
    /// real blocker once the Market Board is already open — the various
    /// Occupied* flags are just the open board itself.
    /// </summary>
    public static bool InCombat => Plugin.Condition[ConditionFlag.InCombat];

    public static unsafe bool IsAddonReady(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon != null && addon->IsReady && addon->IsVisible;
    }
}
