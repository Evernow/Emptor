using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Emptor.GameData;

/// <summary>
/// MappingTheRealm IPC (github.com/PunishXIV/MappingTheRealm), the successor of vnavmesh. Used through
/// <see cref="Navigation"/>. Its own calls, not its vnavmesh bridge: the bridge has no map rebuild or point check
/// and can be turned off.
/// </summary>
public static class MappingTheRealm
{
    public const string Name = "MappingTheRealm";

    /// <summary>The longest a path query may take: it can wait for the map, or redo a housing plot first.</summary>
    public static readonly TimeSpan QueryLimit = TimeSpan.FromSeconds(60);

    /// <summary>The fields of MappingTheRealm's MovementOptions that Emptor sets; Dalamud converts by name.</summary>
    public sealed record MoveOptions
    {
        public bool? ReplaceOwnRoute { get; init; }
    }

    /// <summary>The walk we last asked for. It ends when the player is there, or with the reason it stopped.</summary>
    private static Task? walk;
    private static CancellationTokenSource? query;
    private static bool stopAsked;

    public static bool Present
    {
        get
        {
            try { return Plugin.PluginInterface.GetIpcSubscriber<int>("MappingTheRealm.ApiVersion").HasFunction; }
            catch { return false; }
        }
    }

    private static (uint Territory, bool Ground, bool Flight, bool Jumps, bool Building, float Progress) Mesh()
    {
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<(uint, bool, bool, bool, bool, float)>("MappingTheRealm.GetMeshStatus").InvokeFunc();
        }
        catch { return default; }
    }

    public static bool IsReady()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsReady").InvokeFunc() && Mesh().Ground; }
        catch { return false; }
    }

    public static bool IsBuilding() => Mesh().Building;

    public static float BuildProgress() => Mesh() is { Building: true } m ? Math.Max(0f, m.Progress) : -1f;

    public static Vector3? NearestPoint(Vector3 p, float halfExtentXZ, float halfExtentY)
    {
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<Vector3, float, float, Vector3?>("MappingTheRealm.GetNearestPointOnMesh")
                .InvokeFunc(p, halfExtentXZ, halfExtentY);
        }
        catch { return null; }
    }

    /// <summary>The ground route <see cref="MoveTo"/> takes. Empty when there is none: it never returns part of one.</summary>
    public static Task<List<Vector3>>? Pathfind(Vector3 from, Vector3 to)
    {
        try { return Query(from, to); }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] MappingTheRealm CalculatePath IPC failed.");
            return null;
        }
    }

    private static Task<List<Vector3>> Query(Vector3 from, Vector3 to)
    {
        var limit = query = new CancellationTokenSource(QueryLimit);
        var asked = Plugin.PluginInterface
            .GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculatePath")
            .InvokeFunc(from, to, false, limit.Token);
        return Finish();

        async Task<List<Vector3>> Finish()
        {
            using (limit)
                return (await asked.ConfigureAwait(false)).ToList();
        }
    }

    /// <summary>
    /// Walk to a spot on the map. MappingTheRealm plans the route itself rather than following ours, because the
    /// waypoints alone don't say where it has to jump or drop.
    /// </summary>
    public static bool MoveTo(Vector3 spot)
    {
        try
        {
            stopAsked = false;
            walk = Plugin.PluginInterface
                .GetIpcSubscriber<Vector3, bool, MoveOptions?, Task>("MappingTheRealm.MoveToWithOptions")
                .InvokeFunc(spot, false, new MoveOptions { ReplaceOwnRoute = true });
            // Read every failure, so one we stopped waiting for isn't reported as unobserved.
            walk?.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return walk is not null;
        }
        catch (Exception ex)
        {
            walk = null;
            Plugin.Log.Warning(ex, "[Emptor] MappingTheRealm move IPC failed.");
            return false;
        }
    }

    public static bool IsRunning => walk is { IsCompleted: false };

    /// <summary>We asked it to stop and it hasn't let go of the character yet (takes a frame or two).</summary>
    public static bool Stopping => stopAsked && IsRunning;

    public static WalkState State() => walk switch
    {
        null => new(WalkOutcome.Failed, "no walk was started"),
        { IsCompletedSuccessfully: true } => new(WalkOutcome.Arrived, null),
        { IsCanceled: true } => new(WalkOutcome.Cancelled, null),
        { IsFaulted: true } t => new(WalkOutcome.Failed, t.Exception?.GetBaseException().Message),
        _ => new(WalkOutcome.Walking, null),
    };

    /// <summary>Stops only our walk and route query: the player's own travel with MappingTheRealm goes on.</summary>
    public static void Stop()
    {
        try { query?.Cancel(); }
        catch { /* it had its answer */ }
        query = null;
        if (!IsRunning || stopAsked)
            return;
        stopAsked = true;
        try { Plugin.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop").InvokeAction(); }
        catch { /* unloaded: it stopped with it */ }
    }
}

public enum WalkOutcome { Walking, Arrived, Cancelled, Failed }

/// <summary>What a navigation plugin says about the walk it was asked for.</summary>
public readonly record struct WalkState(WalkOutcome Outcome, string? Problem);
