using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Emptor.GameData;
using Emptor.Planning;

namespace Emptor.Buying;

/// <summary>
/// Walks to a Market Board (or any spot) with the navigation plugin, checking the route first and
/// recovering when the walk stalls. Zone-agnostic: it doesn't know or care why
/// a route fails (a stale map, a fence the map doesn't have, a kerb), only
/// whether it's getting closer along the path.
///
/// 1. Find a standing spot on the map within reach of the board.
/// 2. Ask for a path and check it really gets there. vnavmesh returns a
///    partial path plus a straight line to the target when the target can't be
///    reached; that last line leaves the map, which we detect.
/// 3. Walk it, measuring progress as distance left along the path (winding
///    routes are fine).
/// 4. When the route is missing or progress stalls: rebuild vnavmesh's map
///    from what's loaded now (its saved copy can be from another housing ward or
///    out of date) and re-plan; then jump and re-plan; then give up.
///
/// MappingTheRealm never returns a partial path and keeps its map current itself, so with it step 4 only
/// waits for a map that is still being built. Its nearest spot can be one nothing leads to (the top of an
/// aetheryte's base): then other spots within reach are tried.
/// </summary>
public sealed class BoardWalker
{
    public enum Status { Working, Arrived, Failed }

    private enum Step { FindSpot, Pathfind, Walk, RebuildStart, RebuildWait, JumpSettle, StopWait, Done }

    /// <summary>
    /// How long to wait for a route. MappingTheRealm answers "no route" itself; until then it's still working
    /// (the first route at a housing plot takes it about 15 s).
    /// </summary>
    public static TimeSpan PathfindTimeout => Navigation.UsesMappingTheRealm ? MappingTheRealm.QueryLimit : TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RebuildStartTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RebuildTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan JumpSettleTime = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);
    private const float SpotSearchXZ = 5f;
    private const float SpotSearchY = 5f;
    private const float SampleStep = 0.5f;
    private const float OnMeshHalfY = 3f;

    public Action<string>? Diag;
    public Action<string>? Log;

    public string? FailReason { get; private set; }
    public float? PathLength { get; private set; }

    private Vector3 board;
    private float reach;
    private string what = "the board";
    private float spotSearchY = SpotSearchY;
    private float spotSearchFlat = SpotSearchXZ;
    private Vector3 spot;
    private Queue<Vector3>? otherSpots;
    private Step step;
    private DateTime stepStartedUtc;
    private DateTime startedUtc;
    private Task<List<Vector3>>? pathTask;
    private List<Vector3>? path;
    private PathTracker? tracker;
    private readonly WalkProgress progress = new();
    private bool rebuilt;
    private bool mapUnfinished;
    private bool jumped;

    /// <summary>
    /// Walk to within <paramref name="reachDistance"/> of <paramref name="boardPos"/>.
    /// <paramref name="label"/> names the target in messages ("the board", "your start spot").
    /// </summary>
    public void Start(Vector3 boardPos, float reachDistance, string label = "the board", float searchHeight = SpotSearchY,
        float searchFlat = SpotSearchXZ)
    {
        board = boardPos;
        reach = reachDistance;
        what = label;
        spotSearchY = searchHeight;
        spotSearchFlat = searchFlat;
        rebuilt = false;
        jumped = false;
        FailReason = null;
        PathLength = null;
        path = null;
        pathTask = null;
        startedUtc = DateTime.UtcNow;
        Go(Step.FindSpot);
    }

    public void Stop()
    {
        Navigation.Stop();
        pathTask = null;
        step = Step.Done;
    }

    /// <summary>Drive one frame. <paramref name="distToBoard"/> is the live distance to the target.</summary>
    public Status Update(float distToBoard)
    {
        if (step == Step.Done)
            return FailReason is null ? Status.Arrived : Status.Failed;

        if (distToBoard <= reach && step is Step.Walk or Step.Pathfind or Step.JumpSettle)
            return Arrive();

        if (DateTime.UtcNow - startedUtc > TotalTimeout)
            return Fail($"Still not at {what} after {TotalTimeout.TotalMinutes:0} minutes.");

        var since = DateTime.UtcNow - stepStartedUtc;
        switch (step)
        {
            case Step.FindSpot:
            {
                mapUnfinished = Navigation.UsesMappingTheRealm && Navigation.Rebuild();
                if (StandingSpot(board, reach, spotSearchY, spotSearchFlat) is not { } p)
                    return Unreachable($"{Navigation.Name}'s map has no standing spot within reach of {what}");
                spot = p;
                otherSpots = null;
                Go(Step.Pathfind);
                return Status.Working;
            }

            case Step.Pathfind:
            {
                if (pathTask is null)
                {
                    pathTask = Navigation.Pathfind(GameState.PlayerPosition(), spot);
                    if (pathTask is null)
                        return Fail($"{Navigation.Name}'s path query isn't available.");
                    return Status.Working;
                }
                if (!pathTask.IsCompleted)
                {
                    if (since > PathfindTimeout)
                        return Unreachable($"{Navigation.Name} didn't find a path within {PathfindTimeout.TotalSeconds:0}s");
                    return Status.Working;
                }

                List<Vector3>? result = null;
                try { if (pathTask.IsCompletedSuccessfully) result = pathTask.Result; }
                catch { /* faulted */ }
                pathTask = null;

                if (result is not { Count: > 0 })
                    return Unreachable($"{Navigation.Name} found no path to {what}", tryOtherSpots: Navigation.UsesMappingTheRealm);
                if (!ReachesSpot(result, out var why))
                    return Unreachable(why);

                path = result;
                var full = Prepend(GameState.PlayerPosition(), path);
                PathLength = WalkMath.Length(full);
                tracker = new PathTracker(full);
                Diag?.Invoke($"Walker: path ok, {path.Count} waypoints, {PathLength:0}y");
                if (!Navigation.MoveAlong(path))
                    return Fail($"{Navigation.Name} wouldn't start walking.");
                progress.Reset(WalkMath.Remaining(GameState.PlayerPosition(), path, path.Count), DateTime.UtcNow);
                Go(Step.Walk);
                return Status.Working;
            }

            case Step.Walk:
            {
                var pos = GameState.PlayerPosition();
                float remaining;
                bool ended;
                if (Navigation.Walk() is { } walk)
                {
                    if (walk.Outcome == WalkOutcome.Cancelled)
                        return Fail($"{Navigation.Name}'s walk to {what} was stopped.");
                    if (walk.Problem is { } problem)
                        Diag?.Invoke($"Walker: {Navigation.Name} stopped walking: {problem}");
                    ended = walk.Outcome != WalkOutcome.Walking;
                    remaining = walk.Outcome == WalkOutcome.Arrived || tracker is null ? 0f : tracker.Remaining(pos);
                }
                else
                {
                    var left = Navigation.NumWaypoints();
                    remaining = left >= 0 && path is not null ? WalkMath.Remaining(pos, path, left) : distToBoard;
                    ended = since > TimeSpan.FromSeconds(1) && left == 0;
                }
                var stalled = progress.Update(remaining, DateTime.UtcNow);
                var flat = ArrivalDistance(pos, board);
                var end = EndOfWalk(ended, stalled, remaining, flat, reach);
                if (end == WalkEnd.Walking)
                    return Status.Working;
                Navigation.Stop();
                Diag?.Invoke($"Walker: {(ended ? "path ended" : $"no progress for {progress.Window.TotalSeconds:0}s")} "
                             + $"with {remaining:0.0}y left along the path, {distToBoard:0.0}y from {what} ({flat:0.0}y flat, reach {reach:0.0}y), at ({pos.X:0.0},{pos.Y:0.0},{pos.Z:0.0})");
                switch (end)
                {
                    case WalkEnd.Arrived:
                        return Arrive();
                    case WalkEnd.SpotOutOfReach:
                        // The map's closest standing spot: rebuilding or jumping changes nothing.
                        return Fail($"The closest standing spot {Navigation.Name}'s map has is {flat:0.0}y from {what}, outside the {reach:0.0}y reach.");
                    default:
                        return Stuck(distToBoard);
                }
            }

            case Step.RebuildStart:
            {
                // Rebuild is async: wait for it to visibly start (progress >= 0 or
                // the mesh dropped), then for it to finish.
                if (Navigation.BuildProgress() >= 0 || !Navigation.IsReady())
                {
                    Go(Step.RebuildWait);
                }
                else if (since > RebuildStartTimeout)
                {
                    // Too quick to catch, or it didn't start; either way the mesh is usable.
                    Go(Step.FindSpot);
                }
                return Status.Working;
            }

            case Step.RebuildWait:
            {
                if (Navigation.BuildProgress() < 0 && Navigation.IsReady())
                {
                    Diag?.Invoke($"Walker: map rebuilt in {since.TotalSeconds:0}s");
                    // A spot from the old map may be gone, and one may exist now that didn't.
                    Go(Step.FindSpot);
                    return Status.Working;
                }
                if (since > RebuildTimeout)
                    return Fail($"{Navigation.Name}'s map rebuild didn't finish within {RebuildTimeout.TotalSeconds:0}s.");
                return Status.Working;
            }

            case Step.JumpSettle:
            {
                if (since > JumpSettleTime)
                    Go(Step.Pathfind);
                return Status.Working;
            }

            case Step.StopWait:
            {
                if (Navigation.Stopping && since < StopTimeout)
                    return Status.Working;
                step = Step.Done;
                return Status.Arrived;
            }
        }
        return Status.Working;
    }

    /// <summary>There. Arrived is only reported once the character is let go: what follows interacts, or has Lifestream walk.</summary>
    private Status Arrive()
    {
        Navigation.Stop();
        if (Navigation.Stopping)
        {
            Go(Step.StopWait);
            return Status.Working;
        }
        step = Step.Done;
        return Status.Arrived;
    }

    /// <summary>The route doesn't get there on the current map.</summary>
    private Status Unreachable(string why, bool tryOtherSpots = false)
    {
        Diag?.Invoke($"Walker: {why}");
        if (TryRebuild(why))
            return Status.Working;
        if (tryOtherSpots)
        {
            otherSpots ??= new(OtherSpots(GameState.PlayerPosition(), board, reach, spot, spotSearchY));
            if (otherSpots.TryDequeue(out var other))
            {
                Diag?.Invoke($"Walker: trying another standing spot, ({other.X:0.0},{other.Y:0.0},{other.Z:0.0})");
                spot = other;
                Go(Step.Pathfind);
                return Status.Working;
            }
        }
        return Fail(Sentence(why) + (!rebuilt ? "." : Navigation.UsesMappingTheRealm ? ", even with its map finished." : ", even after rebuilding vnavmesh's map."));
    }

    /// <summary>The route exists but the walk stalled <paramref name="distance"/> from the target.</summary>
    private Status Stuck(float distance)
    {
        if (TryRebuild(StuckText(distance, what)))
            return Status.Working;
        if (!jumped)
        {
            jumped = true;
            Log?.Invoke($"Stuck on the way to {what}. Jumping and trying again.");
            PlayerActions.Jump();
            Go(Step.JumpSettle);
            return Status.Working;
        }
        return Fail(Sentence(StuckText(distance, what)) + (Navigation.UsesMappingTheRealm ? " (jumped and tried again; still blocked)." : " (rebuilt vnavmesh's map and jumped; still blocked)."));
    }

    public enum WalkEnd { Walking, Arrived, SpotOutOfReach, Stuck }

    /// <summary>Path left within this of its end counts as at the standing spot.</summary>
    public const float AtSpotSlack = 1.5f;

    /// <summary>
    /// How a walk ends. The standing spot is chosen by flat distance, so at the path's end the flat
    /// distance decides; a raised target (an aethernet shard on its plinth) is further away in 3D.
    /// Only a walk that stops short of its spot can be the map's fault.
    /// </summary>
    public static WalkEnd EndOfWalk(bool pathEnded, bool stalled, float leftAlongPath, float flatToTarget, float reach)
    {
        if (!pathEnded && !stalled)
            return WalkEnd.Walking;
        if (leftAlongPath <= AtSpotSlack)
            return flatToTarget <= reach ? WalkEnd.Arrived : WalkEnd.SpotOutOfReach;
        return WalkEnd.Stuck;
    }

    /// <summary>Where a walk to <paramref name="target"/> heads: the map's nearest standing spot within reach, or null.</summary>
    public static Vector3? StandingSpot(Vector3 target, float reach, float searchHeight = SpotSearchY, float searchFlat = SpotSearchXZ)
        => Navigation.NearestPoint(target, searchFlat, searchHeight) is { } p && !SpotOutOfReach(p, target, reach) ? p : null;

    /// <summary>
    /// Standing spots around <paramref name="target"/> to try when nothing leads to <paramref name="nearest"/>: the
    /// side facing <paramref name="from"/> first, then round to the far side. All within reach in 3D, so none is on
    /// another floor.
    /// </summary>
    public static List<Vector3> OtherSpots(Vector3 from, Vector3 target, float reach, Vector3 nearest, float searchHeight = SpotSearchY)
    {
        var tried = new List<Vector3> { nearest };
        var facing = MathF.Atan2(from.Z - target.Z, from.X - target.X);
        foreach (var (degrees, part) in new[] { (0f, 0.5f), (0f, 0.8f), (60f, 0.7f), (-60f, 0.7f), (120f, 0.7f), (-120f, 0.7f), (180f, 0.7f) })
        {
            var angle = facing + degrees * MathF.PI / 180f;
            var around = target + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * (reach * part);
            if (Navigation.NearestPoint(around, reach * 0.2f, searchHeight) is { } p && !SpotOutOfReach(p, target, reach)
                && Vector3.Distance(p, target) <= reach && tried.All(t => Vector3.Distance(t, p) > 0.5f))
                tried.Add(p);
        }
        return tried.Skip(1).ToList();
    }

    /// <summary>
    /// A world hop's gateway walk to <paramref name="step"/>'s spot. To a main aetheryte any ground within the reach will
    /// do (Lifestream walks the rest; the crystal's base can be wider than the usual search); to a shard, close by.
    /// </summary>
    public void StartGateway(GatewayStep step)
        => Start(step.WalkTo.Position, BoardChooser.GatewayReach(step), step.WalkTo.Name, SpotSearchY, GatewaySearchFlat(step));

    /// <summary>Where <see cref="StartGateway"/> heads, without walking.</summary>
    public static Vector3? GatewaySpot(GatewayStep step)
        => StandingSpot(step.WalkTo.Position, BoardChooser.GatewayReach(step), SpotSearchY, GatewaySearchFlat(step));

    private static float GatewaySearchFlat(GatewayStep step) => step.AethernetTo == 0 ? BoardChooser.GatewayReach(step) : SpotSearchXZ;

    /// <summary>Spot selection: a standing spot farther than this on the flat is out of reach.</summary>
    public static bool SpotOutOfReach(Vector3 spot, Vector3 target, float reach) => Horizontal(spot, target) > reach - 0.3f;

    /// <summary>What the end of a walk is judged by: the flat distance, as the spot was chosen.</summary>
    public static float ArrivalDistance(Vector3 pos, Vector3 target) => Horizontal(pos, target);

    /// <summary>Straight-line distance to the target, not what was left of the path.</summary>
    public static string StuckText(float distance, string what) => $"got stuck {distance:0}y from {what}";

    private bool TryRebuild(string why)
    {
        if (rebuilt)
            return false;
        if (Navigation.UsesMappingTheRealm)
        {
            // Only a map that wasn't finished when we searched it can get better (it may have finished since).
            var building = Navigation.Rebuild();
            if (!building && !mapUnfinished)
                return false;
            rebuilt = true;
            Log?.Invoke($"{Navigation.Name} was still building its map here ({why}). Trying again on the finished map.");
            Navigation.Stop();
            Go(building ? Step.RebuildWait : Step.FindSpot);
            return true;
        }
        rebuilt = true;
        Log?.Invoke($"vnavmesh's map may be out of date here ({why}). Rebuilding it and trying again.");
        Navigation.Stop();
        if (!Navigation.Rebuild())
            return false;
        Go(Step.RebuildStart);
        return true;
    }

    private Status Fail(string reason)
    {
        Navigation.Stop();
        FailReason = reason;
        step = Step.Done;
        Diag?.Invoke($"Walker failed: {reason}");
        return Status.Failed;
    }

    private void Go(Step s)
    {
        step = s;
        stepStartedUtc = DateTime.UtcNow;
        if (s == Step.Pathfind)
            pathTask = null;
    }

    /// <summary>
    /// A complete path ends at our spot with its last leg on the map. A partial
    /// one stops at the nearest reachable polygon and vnavmesh tacks a straight
    /// line to the target on, which crosses ground that isn't on the map.
    /// </summary>
    private bool ReachesSpot(List<Vector3> waypoints, out string why)
    {
        why = RouteProblem(waypoints, GameState.PlayerPosition(), spot, board, reach, what) ?? string.Empty;
        return why.Length == 0;
    }

    /// <summary>
    /// Why a route to <paramref name="spot"/> won't do, or null. Its last leg can be a straight line off the
    /// map (to a spot on an island, a garden behind a wall): that only matters before the walk is within
    /// <paramref name="reach"/> of <paramref name="target"/>, where the walker stops anyway.
    /// </summary>
    public static string? RouteProblem(List<Vector3> waypoints, Vector3 from, Vector3 spot, Vector3 target, float reach, string what)
    {
        var last = waypoints[^1];
        if (Vector3.Distance(last, spot) > 1f)
            return $"{Navigation.Name}'s path ends {Vector3.Distance(last, spot):0}y short of {what}";
        var prev = waypoints.Count >= 2 ? waypoints[^2] : from;
        foreach (var p in WalkMath.Samples(prev, last, SampleStep))
        {
            if (Vector3.Distance(p, target) <= reach)
                return null;
            if (Navigation.IsPointOnMesh(p, OnMeshHalfY) == false)
                return $"{Navigation.Name} has no walkable way to {what} (its route cuts off the map {Vector3.Distance(p, last):0}y before {what})";
        }
        return null;
    }

    private static float Horizontal(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private static List<Vector3> Prepend(Vector3 p, List<Vector3> rest) => new[] { p }.Concat(rest).ToList();

    /// <summary>Capitalised, except vnavmesh, which is always written lower-case.</summary>
    public static string Sentence(string s)
        => s.Length == 0 || s.StartsWith("vnavmesh", StringComparison.Ordinal) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
