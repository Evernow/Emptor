using Emptor.Buying;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>The order queue under long random use: past its memory cap, with many orders still open.</summary>
internal static class OrderQueueTests
{
    private const string A = "IPC contract";
    private const int Cap = 50;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "The order queue never hangs or forgets an open order", ctx =>
        {
            for (var seed = 1; seed <= 6; seed++)
            {
                var s = seed;
                var run = Task.Run(() => RandomRun(ctx, s));
                if (!run.Wait(TimeSpan.FromSeconds(20)))
                {
                    ctx.Check(false, $"seed {s}: the queue didn't return within 20 s (an endless loop)");
                    return;
                }
                if (run.IsFaulted)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(run.Exception!.InnerException!);
            }
        }, "Random submit, cancel, finish and poll sequences through the IPC, with more than 50 orders open at once: every call returns, no unfinished order is ever dropped, and GetOrder reports each known order's current state.");
    }

    private static void RandomRun(TestContext ctx, int seed)
    {
        var env = IpcHarness.NewEnv();
        IpcHarness.SetPlayer(63, 63);
        var rng = new Random(seed);
        var orders = new List<(string Id, BuyOrder Order)>();
        var maxOpen = 0;
        for (var step = 0; step < 600; step++)
        {
            var open = orders.Where(o => !o.Order.IsTerminal).ToList();
            var op = open.Count < 70 && rng.Next(10) < 6 ? 0 : rng.Next(1, 4);
            switch (op)
            {
                case 0:
                    var reply = env.Call("Emptor.SubmitOrder", $"{{\"items\":[{{\"itemId\":5111,\"quantity\":{rng.Next(1, 99)}}}]}}");
                    if (IpcHarness.TryOrderId(reply) is not { } id || env.Queue.Get(id) is not { } order)
                    {
                        ctx.Check(false, $"seed {seed}: SubmitOrder refused a valid order: {reply}");
                        return;
                    }
                    orders.Add((id, order));
                    // Right after a submit the queue has trimmed what it may: finished orders beyond the cap.
                    var kept = orders.Count(o => env.Queue.Get(o.Id) is not null);
                    var openNow = orders.Count(o => !o.Order.IsTerminal);
                    ctx.Check(kept <= Math.Max(Cap, openNow), $"seed {seed}: {kept} orders remembered with {openNow} open: finished ones aren't evicted");
                    break;
                case 1 when open.Count > 0:
                    env.Call("Emptor.CancelOrder", open[rng.Next(open.Count)].Id);
                    break;
                case 2 when open.Count > 0:
                    // The runner finishes an order the way it does in game: terminal state, then its event.
                    var done = open[rng.Next(open.Count)].Order;
                    done.State = rng.Next(2) == 0 ? OrderState.Completed : OrderState.Failed;
                    done.Message = done.Shown = "Done.";
                    done.FinishedUtc = DateTime.UtcNow;
                    env.FinishOrder(done);
                    break;
                default:
                    if (orders.Count > 0)
                        Poll(ctx, env, seed, orders[rng.Next(orders.Count)]);
                    break;
            }
            maxOpen = Math.Max(maxOpen, orders.Count(o => !o.Order.IsTerminal));
        }

        foreach (var o in orders)
            Poll(ctx, env, seed, o);
        var remembered = orders.Count(o => env.Queue.Get(o.Id) is not null);
        ctx.Check(maxOpen > Cap, $"seed {seed}: only {maxOpen} orders were open at once; the run must pass the cap of {Cap}");
        if (seed == 1)
            ctx.Note($"{orders.Count} orders, up to {maxOpen} open at once, {remembered} remembered at the end");
    }

    private static void Poll(TestContext ctx, IpcHarness.Env env, int seed, (string Id, BuyOrder Order) o)
    {
        var state = IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", o.Id)).Str("state");
        if (!o.Order.IsTerminal)
        {
            ctx.Check(env.Queue.Get(o.Id) is not null, $"seed {seed}: open order {o.Id} was dropped");
            ctx.Check(state == o.Order.State.ToString().ToLowerInvariant(), $"seed {seed}: GetOrder says '{state}' for open order {o.Id} ({o.Order.State})");
        }
        else if (env.Queue.Get(o.Id) is not null)
        {
            ctx.Check(state == o.Order.State.ToString().ToLowerInvariant(), $"seed {seed}: GetOrder says '{state}' for finished order {o.Id} ({o.Order.State})");
        }
        else
        {
            ctx.Check(state == "rejected", $"seed {seed}: GetOrder for evicted order {o.Id} says '{state}', not the unknown-order reply");
        }
    }
}
