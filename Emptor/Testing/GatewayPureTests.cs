using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Emptor.Planning;

namespace Emptor.Testing;

/// <summary>
/// The gateway detour's aethernet: asking Lifestream only in its range, and noticing when it didn't act.
/// Pure, so they run in the Self-test tab and offline.
/// </summary>
public static class GatewayPureTests
{
    // Lifestream's own rule (Utils.GetValidAetheryte): under 11 y on the flat and under 11 y in 3D.
    private static bool LifestreamUses(Vector3 player, Vector3 shard)
        => Vector2.Distance(new Vector2(player.X, player.Z), new Vector2(shard.X, shard.Z)) < 11f
           && Vector3.Distance(player, shard) < 11f;

    private const string A = "Gateway";

    private static SelfTest T(string name, Action<TestContext> body, string description)
        => new()
        {
            Area = A, Name = name, Description = description, Kind = TestKind.Offline, Pure = true,
            Timeout = TimeSpan.FromSeconds(120),
            Body = ctx => { body(ctx); return Task.CompletedTask; },
        };

    public static IEnumerable<SelfTest> All()
    {
        yield return T("Emptor asks for an aethernet only where Lifestream would take it", ctx =>
        {
            var rng = new Random(4711);
            int inRange = 0, outOfRange = 0;
            for (var n = 0; n < 200_000; n++)
            {
                var shard = new Vector3(R(rng, -900, 900), R(rng, -60, 120), R(rng, -900, 900));
                // Mostly around the shard (levels above and below included), some far away.
                var r = n % 10 == 0 ? 60f : 16f;
                var player = shard + new Vector3(R(rng, -r, r), R(rng, -r, r), R(rng, -r, r));
                var ours = BoardChooser.InShardRange(player, shard);
                var theirs = LifestreamUses(player, shard);
                if (ours)
                    inRange++;
                else
                    outOfRange++;
                ctx.Check(!ours || theirs, $"asks at {Show(player)} for a shard at {Show(shard)}, which Lifestream won't use");
                // Comfortably inside Lifestream's range (past the margin): Emptor asks.
                var flat = Vector2.Distance(new Vector2(player.X, player.Z), new Vector2(shard.X, shard.Z));
                var full = Vector3.Distance(player, shard);
                if (flat < BoardChooser.LifestreamShardRange - 0.6f && full < BoardChooser.LifestreamShardRange - 0.6f)
                    ctx.Check(ours, $"won't ask at {Show(player)} for a shard at {Show(shard)}, {flat:0.0}y flat and {full:0.0}y 3D away");
                // A walk that arrives (within its reach in 3D) can always ask.
                if (full <= BoardChooser.ShardUseFlat)
                    ctx.Check(ours, $"a walk arriving {full:0.0}y from the shard can't ask");
                // A level apart (height gap at Lifestream's range or more) is never in range, however close on the flat.
                if (MathF.Abs(player.Y - shard.Y) >= BoardChooser.LifestreamShardRange)
                    ctx.Check(!ours, $"asks {MathF.Abs(player.Y - shard.Y):0.0}y below or above the shard");
            }
            ctx.Equal(11f, BoardChooser.LifestreamShardRange, "Lifestream's range (Utils.GetValidAetheryte: d2d < 11 and d3d < 11)");
            ctx.Check(BoardChooser.ShardUseFlat < BoardChooser.LifestreamShardRange, "the walk's reach is outside Lifestream's range");
            ctx.Note($"{inRange:N0} positions in range, {outOfRange:N0} out of range");
        }, "200,000 random player and shard positions, levels above and below included: Emptor's range check never asks where Lifestream's own rule (under 11 y flat and 3D) would refuse, and always asks once comfortably inside it.");

        yield return T("An aethernet Lifestream didn't take is noticed early, and a taken one never is", ctx =>
        {
            foreach (var zoned in new[] { false, true })
            {
                foreach (var moved in new[] { 0f, 1f, 4.9f, 5f, 5.1f, 30f, 500f }.Concat(Enumerable.Range(0, 241).Select(i => i * 0.25f)))
                {
                    for (var quiet = 0.0; quiet <= 60.0; quiet += 0.25)
                    {
                        var notTaken = BoardChooser.AethernetNotTaken(zoned, moved, TimeSpan.FromSeconds(quiet));
                        var expected = !zoned && moved < 5f && quiet >= BoardChooser.GatewayQuiet.TotalSeconds;
                        ctx.Check(notTaken == expected,
                            $"zoned={zoned}, moved {moved:0.00}y, quiet {quiet:0.00}s: says {(notTaken ? "not taken" : "still waiting or taken")}");
                    }
                }
            }
            ctx.Check(BoardChooser.GatewayQuiet > TimeSpan.Zero, "the quiet limit isn't positive");
            ctx.Check(BoardChooser.GatewayQuiet <= TimeSpan.FromSeconds(15), "the quiet limit isn't well under the 45 s gateway timeout");
        }, "Every combination of zone change, distance moved (0-60 y, plus 500 y) and time without any sign from Lifestream (0-60 s): 'not taken' exactly when the character stayed in the zone, within 5 y, for the quiet limit, which is well under the 45 s timeout.");
    }

    private static float R(Random rng, float lo, float hi) => lo + (float)rng.NextDouble() * (hi - lo);

    private static string Show(Vector3 v) => $"({v.X:0.0},{v.Y:0.0},{v.Z:0.0})";
}
