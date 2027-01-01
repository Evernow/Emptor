using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Emptor.GameData;

/// <summary>
/// Walking through a navigation plugin: MappingTheRealm when it's loaded, else vnavmesh (obsolete, replaced by it).
/// No-ops when neither is.
/// </summary>
public static class Navigation
{
    private const string Internal = "vnavmesh";

    /// <summary>MappingTheRealm does the walking. It wins when both are loaded.</summary>
    public static bool UsesMappingTheRealm => MappingTheRealm.Present;

    /// <summary>The plugin that does (or should do) the walking, for messages.</summary>
    public static string Name => UsesMappingTheRealm || !VnavmeshLoaded ? MappingTheRealm.Name : Internal;

    public static bool Available => UsesMappingTheRealm || VnavmeshLoaded;

    private static bool VnavmeshLoaded => Plugin.PluginInterface.InstalledPlugins.Any(p =>
        p.IsLoaded && string.Equals(p.InternalName, Internal, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// MappingTheRealm is building this zone's map. The first visit to a zone can take minutes, so it's worth
    /// waiting for. Always false with vnavmesh.
    /// </summary>
    public static bool Building => UsesMappingTheRealm && MappingTheRealm.IsBuilding();

    /// <summary>A walk we stopped still has the character. vnavmesh stops at once.</summary>
    public static bool Stopping => MappingTheRealm.Stopping;

    /// <summary>MappingTheRealm's word on our last walk; null with vnavmesh, which only counts waypoints.</summary>
    public static WalkState? Walk() => UsesMappingTheRealm ? MappingTheRealm.State() : null;

    public static bool IsReady()
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.IsReady();
        try { return Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").InvokeFunc(); }
        catch { return false; }
    }

    public static bool IsRunning()
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.IsRunning;
        try { return Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").InvokeFunc(); }
        catch { return false; }
    }

    public static bool MoveCloseTo(Vector3 dest, float range)
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.MoveTo(MappingTheRealm.NearestPoint(dest, range, 5f) ?? dest);
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo")
                .InvokeFunc(dest, false, range);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] vnavmesh move IPC failed.");
            return false;
        }
    }

    public static void Stop()
    {
        MappingTheRealm.Stop();
        if (UsesMappingTheRealm)
            return; // its vnavmesh bridge would stop other plugins' walks too
        try { Plugin.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction(); }
        catch { /* ignore */ }
    }

    /// <summary>Start a ground path query. Null when the IPC isn't there.</summary>
    public static Task<List<Vector3>>? Pathfind(Vector3 from, Vector3 to)
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.Pathfind(from, to);
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>>("vnavmesh.Nav.Pathfind")
                .InvokeFunc(from, to, false);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] vnavmesh Pathfind IPC failed.");
            return null;
        }
    }

    /// <summary>Closest point on the navmesh within the given box, or null.</summary>
    public static Vector3? NearestPoint(Vector3 p, float halfExtentXZ, float halfExtentY)
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.NearestPoint(p, halfExtentXZ, halfExtentY);
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint")
                .InvokeFunc(p, halfExtentXZ, halfExtentY);
        }
        catch { return null; }
    }

    /// <summary>
    /// Whether a polygon lies directly above or below <paramref name="p"/> (no
    /// sideways search) within plus or minus <paramref name="halfExtentY"/>. Null if the IPC isn't there.
    /// </summary>
    public static bool? IsPointOnMesh(Vector3 p, float halfExtentY)
    {
        if (UsesMappingTheRealm)
            return null; // no such call, and its routes never leave the map
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<Vector3, float, bool, bool>("vnavmesh.Query.Mesh.IsPointOnMesh")
                .InvokeFunc(p, halfExtentY, true);
        }
        catch { return null; }
    }

    /// <summary>Follow these waypoints (MappingTheRealm: walk its own route to the last one, which is the same query).</summary>
    public static bool MoveAlong(List<Vector3> waypoints)
    {
        if (UsesMappingTheRealm)
            return waypoints.Count > 0 && MappingTheRealm.MoveTo(waypoints[^1]);
        try
        {
            Plugin.PluginInterface.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo").InvokeAction(waypoints, false);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] vnavmesh Path.MoveTo IPC failed.");
            return false;
        }
    }

    /// <summary>Waypoints the follower still has to reach (-1 if unknown).</summary>
    public static int NumWaypoints()
    {
        if (UsesMappingTheRealm)
            return -1; // see Walk()
        try { return Plugin.PluginInterface.GetIpcSubscriber<int>("vnavmesh.Path.NumWaypoints").InvokeFunc(); }
        catch { return -1; }
    }

    /// <summary>
    /// Rebuild this zone's navmesh from what is loaded right now, ignoring and
    /// replacing vnavmesh's saved copy (which can be from another housing ward,
    /// or out of date). Watch <see cref="IsReady"/> for the end.
    /// MappingTheRealm keeps a map per ward and updates it as the zone changes, so there is nothing to rebuild: true
    /// only when its map is still being built, and a better one is worth waiting for.
    /// </summary>
    public static bool Rebuild()
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.IsBuilding() || !MappingTheRealm.IsReady();
        try { return Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.Rebuild").InvokeFunc(); }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] vnavmesh Rebuild IPC failed.");
            return false;
        }
    }

    public static float BuildProgress()
    {
        if (UsesMappingTheRealm)
            return MappingTheRealm.BuildProgress();
        try { return Plugin.PluginInterface.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress").InvokeFunc(); }
        catch { return -1f; }
    }
}
