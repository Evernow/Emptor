using System;
using System.Linq;

namespace Emptor.GameData;

/// <summary>
/// Thin Lifestream bridge — reaching a Market Board (<c>/li mb</c> and friends)
/// and, when a buy order pins a <c>world</c>, world / data-centre travel.
/// </summary>
public static class Lifestream
{
    private const string Internal = "Lifestream";

    /// <summary>Lifestream is installed and loaded.</summary>
    public static bool Available => Plugin.PluginInterface.InstalledPlugins.Any(p =>
        p.IsLoaded && string.Equals(p.InternalName, Internal, StringComparison.OrdinalIgnoreCase));

    /// <summary>Lifestream is mid-travel (teleporting / walking / zoning).</summary>
    public static bool IsBusy()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc(); }
        catch { return false; }
    }

    /// <summary>
    /// Run <c>/li &lt;args&gt;</c> (e.g. <c>"mb"</c>, <c>"Kogane Dori"</c>,
    /// <c>"tp Old Sharlayan"</c>). Returns false only if the command could not be
    /// dispatched at all (Lifestream not registered). A person parking at a board
    /// does exactly this.
    /// </summary>
    public static bool RunLiCommand(string args)
    {
        try
        {
            var ok = Plugin.CommandManager.ProcessCommand("/li " + args);
            Plugin.Log.Information($"[Emptor] dispatched \"/li {args}\" -> handled={ok}, IsBusy={IsBusy()}");
            return ok;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] \"/li {args}\" dispatch failed.");
            return false;
        }
    }

    /// <summary>Fire <c>/li mb</c> — Lifestream's built-in "go to a Market Board" (Ul'dah).</summary>
    public static bool GoToMarketBoard() => RunLiCommand("mb");

    /// <summary>Stop whatever Lifestream is doing (only used to undo a travel Emptor started).</summary>
    public static void Abort()
    {
        try { Plugin.PluginInterface.GetIpcSubscriber<object>("Lifestream.Abort").InvokeAction(); }
        catch { /* ignore */ }
    }

    // ---- aetherytes, aethernet and instances ----------------------------

    /// <summary>Teleport to this aetheryte (Aetheryte row id). False if Lifestream refused.</summary>
    public static bool Teleport(uint aetheryteId, byte subIndex = 0)
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport").InvokeFunc(aetheryteId, subIndex); }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Lifestream.Teleport({aetheryteId}) failed.");
            return false;
        }
    }

    /// <summary>Take the aethernet to this shard (Aetheryte row id). Must be standing at an aetheryte of that city.</summary>
    public static bool AethernetTo(uint shardId)
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById").InvokeFunc(shardId); }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Lifestream.AethernetTeleportById({shardId}) failed.");
            return false;
        }
    }

    /// <summary>Entrance of a plot (0-based, 30-59 = subdivision) in a housing district, from Lifestream's data.</summary>
    public static System.Numerics.Vector3? PlotEntrance(uint territory, int plotIndex)
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<uint, int, System.Numerics.Vector3?>("Lifestream.GetPlotEntrance").InvokeFunc(territory, plotIndex); }
        catch { return null; }
    }

    /// <summary>Current zone instance (1-3), 0 when the zone has none or Lifestream can't tell.</summary>
    public static int CurrentInstance()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<int>("Lifestream.GetCurrentInstance").InvokeFunc(); }
        catch { return 0; }
    }

    public static int InstanceCount()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<int>("Lifestream.GetNumberOfInstances").InvokeFunc(); }
        catch { return 0; }
    }

    /// <summary>True when standing at an aetheryte in a zone with instances.</summary>
    public static bool CanChangeInstance()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<bool>("Lifestream.CanChangeInstance").InvokeFunc(); }
        catch { return false; }
    }

    public static bool ChangeInstance(int number)
    {
        try
        {
            Plugin.PluginInterface.GetIpcSubscriber<int, object>("Lifestream.ChangeInstance").InvokeAction(number);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Lifestream.ChangeInstance({number}) failed.");
            return false;
        }
    }

    // ---- world / data-centre travel ------------------------------------

    /// <summary>Can the character world-visit this world (same data centre)?</summary>
    public static bool CanVisitSameDc(string world)
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC").InvokeFunc(world); }
        catch { return false; }
    }

    /// <summary>Can the character data-centre-travel to this world?</summary>
    public static bool CanVisitCrossDc(string world)
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitCrossDC").InvokeFunc(world); }
        catch { return false; }
    }

    /// <summary>Start travel to another world (same-DC visit or DC travel). False if refused.</summary>
    public static bool ChangeWorld(string world)
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.ChangeWorld").InvokeFunc(world); }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[Emptor] Lifestream.ChangeWorld(\"{world}\") failed.");
            return false;
        }
    }
}
