using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Emptor.Planning;

/// <summary>A city board the chooser may pick, with what reaching it from here costs.</summary>
public sealed record BoardOption(
    string Key,
    string Display,
    uint AetheryteId,
    uint AetheryteTerritory,
    uint BoardTerritory,
    bool NeedsAethernet,
    long? TeleportGil);

/// <summary>The chooser's pick and the line that explains it.</summary>
public sealed record BoardChoice(BoardOption Option, long Gil, double Seconds, string Reason);

/// <summary>Where to walk before a world hop so Lifestream doesn't pay for a teleport. Aethernet 0 = walk only.</summary>
public sealed record GatewayStep(AetherSpot WalkTo, uint AethernetTo);

/// <summary>
/// Picks the cheapest Market Board for a trip leg. Pure: the caller passes the
/// teleport prices from where the player stands. Lifestream changes worlds only
/// at Gridania, Limsa Lominsa or Ul'dah (it teleports to one otherwise), so a
/// leg followed by a world hop also pays for that teleport unless the board is
/// in one of those cities.
/// </summary>
public static class BoardChooser
{
    /// <summary>Lifestream's world-change aetherytes: Gridania, Limsa Lominsa, Ul'dah.</summary>
    public static readonly IReadOnlySet<uint> Gateways = new HashSet<uint> { 2, 8, 9 };

    /// <summary>Lifestream walks to a world-change aetheryte within this range; farther, it teleports.</summary>
    public const float GatewayWalkRange = 30f;

    /// <summary>
    /// Lifestream only uses an aetheryte or shard within this on the flat and in 3D
    /// (Utils.GetValidAetheryte: d2d &lt; 11 and d3d &lt; 11).
    /// </summary>
    public const float LifestreamShardRange = 11f;

    /// <summary>
    /// Flat distance to walk to before Lifestream takes an aethernet shard. 8 leaves room for a
    /// shard's sheet position being off from its model; <see cref="InShardRange"/> checks the real one.
    /// </summary>
    public const float ShardUseFlat = 8f;

    /// <summary>
    /// How far (flat) a loaded aetheryte object may be from a shard's sheet position and still be that
    /// shard. Map-marker positions are a few yalms off; a city's shards are much farther apart.
    /// </summary>
    public const float LiveShardMatchFlat = 15f;

    /// <summary>How close a gateway walk gets: in Lifestream's own walk range of an aetheryte, at a shard's use distance.</summary>
    public static float GatewayReach(GatewayStep step) => step.AethernetTo == 0 ? GatewayWalkRange - 8f : ShardUseFlat;

    /// <summary>After asking Lifestream for the aethernet: this long without any sign of it means it wasn't taken.</summary>
    public static readonly TimeSpan GatewayQuiet = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Lifestream will use the shard at <paramref name="shard"/> from <paramref name="player"/>: inside its range
    /// on the flat and in 3D, less <paramref name="margin"/>. Lifestream accepts an aethernet request from
    /// anywhere and only then looks for a shard in range, so asking from farther away silently does nothing.
    /// This is Lifestream's city rule only (it uses 4.6 y in housing districts and a per-zone limit for custom
    /// aethernets); gateway detours only happen in cities.
    /// </summary>
    public static bool InShardRange(Vector3 player, Vector3 shard, float margin = 0.5f)
        => Vector2.Distance(new Vector2(player.X, player.Z), new Vector2(shard.X, shard.Z)) < LifestreamShardRange - margin
           && Vector3.Distance(player, shard) < LifestreamShardRange - margin;

    /// <summary>
    /// Lifestream didn't take the aethernet it accepted: no sign of it (busy, a loading screen) for
    /// <paramref name="quiet"/>, and the character is still in the same zone, near where it asked.
    /// </summary>
    public static bool AethernetNotTaken(bool zoned, float movedFlat, TimeSpan quiet)
        => !zoned && movedFlat < 5f && quiet >= GatewayQuiet;

    public static BoardChoice? Choose(IReadOnlyList<BoardOption> options, uint currentTerritory,
        bool moreHopsAfter, long? gatewayTeleportGil, EstimatorTimings timings)
    {
        BoardChoice? best = null;
        foreach (var o in options)
        {
            var here = currentTerritory != 0
                && (currentTerritory == o.AetheryteTerritory || currentTerritory == o.BoardTerritory);
            if (!here && o.TeleportGil is null)
                continue;
            var gil = here ? 0 : o.TeleportGil!.Value;
            var seconds = (here ? 0 : timings.Teleport)
                + (o.NeedsAethernet && currentTerritory != o.BoardTerritory ? timings.Aethernet : 0)
                + timings.Walk;
            var gate = 0L;
            if (moreHopsAfter && !Gateways.Contains(o.AetheryteId))
            {
                if (gatewayTeleportGil is null)
                    continue;
                gate = gatewayTeleportGil.Value;
                seconds += timings.Teleport;
            }
            var total = gil + gate;
            if (best is null || total < best.Gil || (total == best.Gil && seconds < best.Seconds))
                best = new BoardChoice(o, total, seconds, Reason(o, here, gil, gate));
        }
        return best;
    }

    /// <summary>How the estimate reaches a chosen board from <paramref name="currentTerritory"/>.</summary>
    public static StartBoard StartBoardFor(BoardOption o, uint currentTerritory)
    {
        var here = currentTerritory == o.AetheryteTerritory || currentTerritory == o.BoardTerritory;
        return new StartBoard
        {
            Teleport = !here,
            Aethernet = o.NeedsAethernet && currentTerritory != o.BoardTerritory,
            Gateway = Gateways.Contains(o.AetheryteId),
        };
    }

    private static string Reason(BoardOption o, bool here, long gil, long gate)
    {
        var how = here ? "free from here" : $"{gil:N0} gil teleport";
        var board = o.Display.StartsWith("The ", StringComparison.Ordinal) ? o.Display : $"the {o.Display}";
        return gate > 0
            ? $"Using {board} board: {how}, then {gate:N0} gil to a world-change city"
            : $"Using {board} board: {how}";
    }

    /// <summary>
    /// Before a world hop: in Gridania, Limsa Lominsa or Ul'dah but farther than
    /// Lifestream walks from the world-change aetheryte (Steps of Thal, Upper
    /// Decks, Old Gridania, or just across town), go to the nearest unlocked
    /// spot of that city first, and take the free aethernet when it is a shard.
    /// Null when Lifestream would walk anyway or this isn't one of those cities.
    /// </summary>
    public static GatewayStep? GatewayDetour(Vector3 position, IReadOnlyList<AetherSpot> spotsHere)
    {
        var city = spotsHere.Where(s => Gateways.Contains(s.MasterId)).ToList();
        if (city.Count == 0)
            return null;
        var gate = city.FirstOrDefault(s => !s.IsShard);
        if (gate is not null && Vector3.Distance(position, gate.Position) <= GatewayWalkRange)
            return null;
        var nearest = city.Where(s => s.Unlocked || !s.IsShard)
            .OrderBy(s => Vector3.DistanceSquared(position, s.Position)).FirstOrDefault();
        if (nearest is null)
            return null;
        return new GatewayStep(nearest, nearest.IsShard ? nearest.MasterId : 0);
    }
}
