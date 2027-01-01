using System;
using System.Collections.Generic;
using System.Numerics;

namespace Emptor.GameData;

/// <summary>Game-free geometry for following a path. Used by the board walker and the self-tests.</summary>
public static class WalkMath
{
    /// <summary>Length of a polyline.</summary>
    public static float Length(IReadOnlyList<Vector3> path)
    {
        var len = 0f;
        for (var i = 1; i < path.Count; i++)
            len += Vector3.Distance(path[i - 1], path[i]);
        return len;
    }

    /// <summary>
    /// Path still to walk: from <paramref name="pos"/> to the next waypoint, then
    /// along the rest. <paramref name="waypointsLeft"/> is vnavmesh's
    /// Path.NumWaypoints (the follower drops waypoints as it reaches them).
    /// </summary>
    public static float Remaining(Vector3 pos, IReadOnlyList<Vector3> path, int waypointsLeft)
    {
        if (path.Count == 0 || waypointsLeft <= 0)
            return 0f;
        var next = Math.Clamp(path.Count - waypointsLeft, 0, path.Count - 1);
        var len = Vector3.Distance(pos, path[next]);
        for (var i = next + 1; i < path.Count; i++)
            len += Vector3.Distance(path[i - 1], path[i]);
        return len;
    }

    /// <summary>Evenly spaced points strictly between a and b, at most <paramref name="step"/> apart.</summary>
    public static IEnumerable<Vector3> Samples(Vector3 a, Vector3 b, float step)
    {
        var d = Vector3.Distance(a, b);
        if (d <= step)
            yield break;
        var n = (int)MathF.Ceiling(d / step);
        for (var i = 1; i < n; i++)
            yield return Vector3.Lerp(a, b, i / (float)n);
    }
}

/// <summary>
/// Path still to walk when the follower doesn't say which waypoint it's at (MappingTheRealm): how far along the path
/// the player has got. Looks only a little way ahead of the furthest point reached, so a path that winds back past
/// itself isn't cut short.
/// </summary>
public sealed class PathTracker
{
    private const float LookAhead = 3f;

    private readonly IReadOnlyList<Vector3> path;
    private readonly float length;
    private float done;

    /// <param name="fullPath">The path from where the player stands.</param>
    public PathTracker(IReadOnlyList<Vector3> fullPath)
    {
        path = fullPath;
        length = WalkMath.Length(fullPath);
    }

    public float Remaining(Vector3 pos)
    {
        var start = 0f;
        var (best, at) = (float.MaxValue, done);
        for (var i = 1; i < path.Count && start <= done + LookAhead; i++)
        {
            var (a, b) = (path[i - 1], path[i]);
            var len = Vector3.Distance(a, b);
            if (len > 0 && start + len >= done)
            {
                var to = Math.Min(len, done + LookAhead - start);
                var from = Math.Min(Math.Max(0, done - start), to);
                var t = Math.Clamp(Vector3.Dot(pos - a, b - a) / len, from, to);
                var d = Vector3.DistanceSquared(pos, Vector3.Lerp(a, b, t / len));
                if (d < best)
                    (best, at) = (d, start + t);
            }
            start += len;
        }
        done = Math.Max(done, at);
        return Math.Max(0, length - done);
    }
}

/// <summary>
/// "Are we getting anywhere?" Progress is measured as the distance still to
/// walk along the path, so a route that winds away from the target doesn't
/// look like being stuck. Stuck = it hasn't dropped by <see cref="MinProgress"/>
/// within <see cref="Window"/>.
/// </summary>
public sealed class WalkProgress
{
    public float MinProgress { get; init; } = 2f;
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(6);

    public float Best { get; private set; } = float.MaxValue;
    private DateTime lastProgressUtc;

    public void Reset(float remaining, DateTime now)
    {
        Best = remaining;
        lastProgressUtc = now;
    }

    /// <summary>Feed the current remaining distance; true when stuck.</summary>
    public bool Update(float remaining, DateTime now)
    {
        if (remaining < Best - MinProgress)
        {
            Best = remaining;
            lastProgressUtc = now;
        }
        return now - lastProgressUtc > Window;
    }
}
