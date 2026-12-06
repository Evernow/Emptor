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
    /// Flat distance to walk to before Lifestream takes an aethernet shard. Lifestream uses one
    /// within 11 y flat and 15 y in 3D (Utils.GetValidAetheryte); 8 leaves room for a shard's
    /// sheet position being off from its model.
    /// </summary>
    public const float ShardUseFlat = 8f;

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
