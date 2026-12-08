using System;
using System.Linq;

namespace Emptor.Testing;

/// <summary>
/// Allagan Tools as an independent witness of what the self-tests buy. Optional: IPC by name only, no reference
/// or manifest dependency; anything missing or broken reads as unavailable. Call on the framework thread.
/// </summary>
public static class AllaganToolsCheck
{
    private const string InternalName = "InventoryTools";

    /// <summary>Allagan Tools' count for "every container" (its ItemCount inventoryType).</summary>
    public const int AllContainers = -1;

    /// <summary>Loaded and initialized.</summary>
    public static bool Available()
    {
        try
        {
            return Plugin.PluginInterface.InstalledPlugins.Any(p => p.IsLoaded && string.Equals(p.InternalName, InternalName, StringComparison.OrdinalIgnoreCase))
                   && Plugin.PluginInterface.GetIpcSubscriber<bool>("AllaganTools.IsInitialized").InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// NQ and HQ units of an item on the current character, in one container (a game InventoryType value) or in
    /// <see cref="AllContainers"/>; null when Allagan Tools doesn't answer.
    /// </summary>
    public static uint? Count(uint itemId, int inventoryType = AllContainers)
    {
        try
        {
            var character = Plugin.PluginInterface.GetIpcSubscriber<ulong>("AllaganTools.CurrentCharacter").InvokeFunc();
            if (character == 0)
                return null;
            return Plugin.PluginInterface.GetIpcSubscriber<uint, ulong, int, uint>("AllaganTools.ItemCount").InvokeFunc(itemId, character, inventoryType);
        }
        catch
        {
            return null;
        }
    }
}
