using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Emptor.GameData;
using Emptor.Planning;

namespace Emptor.Buying;

/// <summary>
/// Takes the player back to where a trip started: tries each <see cref="ReturnOption"/>
/// in order (Lifestream address, teleport + aethernet, inn, island...), checks the
/// arrival, switches instance, goes in through a house door, and walks the last
/// stretch with <see cref="BoardWalker"/>. Never silent: <see cref="Outcome"/> says
/// what it did and why. Drive <see cref="Update"/> every frame on the game thread.
/// </summary>
public sealed class ReturnRunner
{
    public enum Status { Working, Done }

    private enum Step
    {
        NextOption, Travel, TravelWait, Aethernet, AethernetWait, Arrived,
        Instance, InstanceWait, EnterFind, EnterWalk, EnterInteract, EnterConfirm, EnterWait,
        Walk, WalkWait, Done,
    }

    private static readonly TimeSpan TeleportTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan LiCommandTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan AethernetTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InstanceTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NoStartGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan EnterTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2.5);
    private const float ArriveNearYalms = 40f;
    private const float WalkReach = 2f;
    private const float DoorSearchYalms = 40f;
    private const float DoorReach = 3f;

    public Action<string>? Log;
    public Action<string>? Diag;

    /// <summary>What happened, for the trip summary.</summary>
    public string Outcome { get; private set; } = string.Empty;

    /// <summary>Ended at the start spot (or as close as the start kind allows).</summary>
    public bool BackAtStart { get; private set; }

    public string Activity { get; private set; } = string.Empty;

    private readonly BoardWalker walker = new();
    private StartAnchor anchor = new();
    private ReturnSettings settings = new();
    private List<ReturnOption> options = new();
    private readonly List<string> failures = new();
    private int index = -1;
    private ReturnOption? cur;
    private Step step = Step.Done;
    private DateTime stepAt;
    private DateTime settleSince;
    private bool sawBusy;
    private uint departTerritory;
    private Vector3 departPos;
    private string? shortOf;
    private IGameObject? door;
    private int doorTries;

    public bool IsRunning => step != Step.Done;

    public void Start(StartAnchor a, List<ReturnOption> ways, ReturnSettings s)
    {
        anchor = a;
        options = ways;
        settings = s;
        failures.Clear();
        index = -1;
        cur = null;
        Outcome = string.Empty;
        BackAtStart = false;
        walker.Diag = m => Diag?.Invoke(m);
        walker.Log = m => Log?.Invoke(m);
        Diag?.Invoke($"Return: start was {a.Describe()} ({a.Kind}); {ways.Count} way(s) back: "
                     + string.Join(" | ", ways.Select(w => $"{w.Tier}: {w.Label}")));
        Go(Step.NextOption);
    }

    public void Cancel()
    {
        if (step == Step.Done)
            return;
        walker.Stop();
        if (Lifestream.IsBusy())
            Lifestream.Abort();
        Outcome = "Cancelled on the way back.";
        Go(Step.Done);
    }

    private TimeSpan Elapsed => DateTime.UtcNow - stepAt;

    private void Go(Step s)
    {
        step = s;
        stepAt = DateTime.UtcNow;
        settleSince = default;
    }

    private static Vector3 Me => GameState.PlayerPosition();

    private static bool Busy => Lifestream.IsBusy() || GameState.IsBetweenAreas || Plugin.Condition[ConditionFlag.Casting];

    public Status Update()
    {
        switch (step)
        {
            case Step.Done:
                return Status.Done;

            case Step.NextOption:
            {
                index++;
                if (index >= options.Count)
                {
                    var why = failures.Count > 0 ? $" ({failures[0]})" : string.Empty;
                    Outcome = options.Count == 0
                        ? $"No way back to {anchor.Describe()} is known; stayed where the trip finished."
                        : $"Couldn't get back to {anchor.Describe()}{why}; stayed where the trip finished.";
                    Go(Step.Done);
                    return Status.Done;
                }
                cur = options[index];
                shortOf = null;
                door = null;
                doorTries = 0;
                Activity = $"Heading back: {cur.Label}...";
                Log?.Invoke($"Heading back: {cur.Label}.");
                Go(cur.WalkOnly ? Step.Arrived : Step.Travel);
                return Status.Working;
            }

            case Step.Travel:
            {
                var o = cur!;
                // Right after an order the board window is still closing (OccupiedInEvent): Lifestream refuses until it has.
                if (Busy || GameState.GetTeleportBlock() is not null)
                {
                    if (Elapsed > TeleportTimeout)
                        return FailOption(GameState.GetTeleportBlock() is { } b ? $"still busy ({Emptor.Logging.LogText.Readable(b)})" : "Lifestream stayed busy");
                    return Status.Working;
                }
                departTerritory = GameState.TerritoryId;
                departPos = Me;
                sawBusy = false;

                if (o.HomePoint)
                {
                    if (!PlayerActions.CanReturn())
                        return FailOption("Return isn't available (recast or blocked)");
                    if (!PlayerActions.Return())
                        return FailOption("Return couldn't be used");
                    Go(Step.TravelWait);
                    return Status.Working;
                }

                if (!Lifestream.Available)
                    return FailOption("Lifestream isn't loaded");

                if (o.LiCommand is { } cmd)
                {
                    if (!Lifestream.RunLiCommand(cmd))
                        return FailOption($"\"/li {cmd}\" was not accepted");
                    Diag?.Invoke($"Return: sent \"/li {cmd}\" from zone {departTerritory}");
                    Go(Step.TravelWait);
                    return Status.Working;
                }

                if (o.TeleportTo != 0)
                {
                    // Already standing at that aetheryte (say, the last board was in this city)?
                    var master = Aetherytes.Spot(o.TeleportTo);
                    if (master is not null && GameState.TerritoryId == master.TerritoryId
                        && ReturnPlanner.Flat(Me, master.Position) <= 30f)
                    {
                        Go(o.AethernetTo != 0 ? Step.Aethernet : Step.Arrived);
                        return Status.Working;
                    }
                    if (!Lifestream.Teleport(o.TeleportTo))
                        return FailOption($"Lifestream wouldn't teleport to {Aetherytes.NameOf(o.TeleportTo)}");
                    Diag?.Invoke($"Return: teleporting to {Aetherytes.NameOf(o.TeleportTo)} from zone {departTerritory}");
                    Go(Step.TravelWait);
                    return Status.Working;
                }

                Go(Step.Arrived);
                return Status.Working;
            }

            case Step.TravelWait:
            case Step.AethernetWait:
            {
                var o = cur!;
                var timeout = step == Step.AethernetWait ? AethernetTimeout
                    : o.LiCommand is not null ? LiCommandTimeout : TeleportTimeout;
                var busy = Busy;
                if (busy) { sawBusy = true; settleSince = default; }
                var moved = GameState.TerritoryId != departTerritory || ReturnPlanner.Flat(Me, departPos) > 30f;
                if (!busy && (sawBusy || moved))
                {
                    if (settleSince == default) settleSince = DateTime.UtcNow;
                    if (DateTime.UtcNow - settleSince < Settle) return Status.Working;
                    if (step == Step.TravelWait && o.TeleportTo != 0 && o.AethernetTo != 0)
                        Go(Step.Aethernet);
                    else
                        Go(Step.Arrived);
                    return Status.Working;
                }
                if (!sawBusy && !moved && Elapsed > NoStartGrace)
                    return FailOption(step == Step.AethernetWait ? "the aethernet didn't start" : "the travel didn't start");
                if (Elapsed > timeout)
                {
                    if (Lifestream.IsBusy()) Lifestream.Abort();
                    return FailOption("the travel timed out");
                }
                return Status.Working;
            }

            case Step.Aethernet:
            {
                var o = cur!;
                if (Busy)
                {
                    if (Elapsed > AethernetTimeout) return FailOption("Lifestream stayed busy");
                    return Status.Working;
                }
                var shard = Aetherytes.Spot(o.AethernetTo);
                if (shard is not null && GameState.TerritoryId == shard.TerritoryId && ReturnPlanner.Flat(Me, shard.Position) <= 15f)
                {
                    Go(Step.Arrived);
                    return Status.Working;
                }
                departTerritory = GameState.TerritoryId;
                departPos = Me;
                sawBusy = false;
                if (!Lifestream.AethernetTo(o.AethernetTo))
                    return FailOption($"Lifestream wouldn't take the aethernet to {Aetherytes.NameOf(o.AethernetTo)}");
                Diag?.Invoke($"Return: aethernet to {Aetherytes.NameOf(o.AethernetTo)}");
                Go(Step.AethernetWait);
                return Status.Working;
            }

            case Step.Arrived:
            {
                var o = cur!;
                if (Busy) return Status.Working;
                if (o.HomePoint)
                    return Finish(null);
                if (o.ExpectTerritory != 0 && GameState.TerritoryId != o.ExpectTerritory)
                    return FailOption($"ended up in zone {GameState.TerritoryId}, not {o.ExpectTerritory}");
                if (o.ExpectNear is { } near && ReturnPlanner.Flat(Me, near) > ArriveNearYalms)
                    return FailOption($"ended up {ReturnPlanner.Flat(Me, near):0} y from where it should be");
                if (o.ExpectWard > 0 || o.ExpectRoom > 0)
                {
                    var place = Housing.Current();
                    if (o.ExpectWard > 0 && place.Ward != o.ExpectWard)
                        return FailOption($"ended up in ward {place.Ward}, not ward {o.ExpectWard}");
                    if (o.ExpectRoom > 0 && place.Room != o.ExpectRoom)
                        return FailOption($"ended up in room {place.Room}, not room {o.ExpectRoom}");
                }
                {
                    var here = Housing.Current();
                    Diag?.Invoke($"Return: arrived in zone {GameState.TerritoryId}"
                                 + (here.Valid ? $", ward {here.Ward}{(here.Plot > 0 ? $" plot {here.Plot}" : string.Empty)}{(here.Subdivision ? " (subdivision)" : string.Empty)}" : string.Empty)
                                 + $", {ReturnPlanner.Flat(Me, anchor.Position):0} y flat from the start spot");
                }
                Go(Step.Instance);
                return Status.Working;
            }

            case Step.Instance:
            {
                var o = cur!;
                if (o.Instance <= 0 || !Lifestream.Available || Lifestream.InstanceCount() <= 1
                    || Lifestream.CurrentInstance() == o.Instance)
                {
                    Go(o.EnterHouse ? Step.EnterFind : Step.Walk);
                    return Status.Working;
                }
                if (!Lifestream.CanChangeInstance() || !Lifestream.ChangeInstance(o.Instance))
                {
                    Note($"couldn't switch to instance {o.Instance}");
                    Go(o.EnterHouse ? Step.EnterFind : Step.Walk);
                    return Status.Working;
                }
                Log?.Invoke($"Switching to instance {o.Instance}.");
                Go(Step.InstanceWait);
                return Status.Working;
            }

            case Step.InstanceWait:
            {
                var o = cur!;
                var busy = Busy;
                if (!busy && Lifestream.CurrentInstance() == o.Instance)
                {
                    if (settleSince == default) settleSince = DateTime.UtcNow;
                    if (DateTime.UtcNow - settleSince >= Settle) Go(o.EnterHouse ? Step.EnterFind : Step.Walk);
                    return Status.Working;
                }
                settleSince = default;
                if (Elapsed > InstanceTimeout)
                {
                    if (Lifestream.IsBusy()) Lifestream.Abort();
                    Note($"couldn't switch to instance {o.Instance}");
                    Go(o.EnterHouse ? Step.EnterFind : Step.Walk);
                }
                return Status.Working;
            }

            case Step.EnterFind:
            {
                door = Housing.NearestEntrance(DoorSearchYalms);
                if (door is null)
                    return Finish("couldn't find the house door");
                walker.Start(door.Position, DoorReach, "the house door");
                Activity = "Walking to the house door...";
                Go(Step.EnterWalk);
                return Status.Working;
            }

            case Step.EnterWalk:
            {
                if (door is null) return Finish("lost sight of the house door");
                switch (walker.Update(Vector3.Distance(Me, door.Position)))
                {
                    case BoardWalker.Status.Arrived:
                        Go(Step.EnterInteract);
                        break;
                    case BoardWalker.Status.Failed:
                        return Finish($"couldn't walk to the house door: {walker.FailReason}");
                }
                return Status.Working;
            }

            case Step.EnterInteract:
            {
                if (door is null) return Finish("lost sight of the house door");
                if (PlayerActions.IsMounted)
                {
                    PlayerActions.Dismount();
                    if (Elapsed > TimeSpan.FromSeconds(5)) return Finish("couldn't dismount at the door");
                    return Status.Working;
                }
                doorTries++;
                departTerritory = GameState.TerritoryId;
                MarketBoardLocator.Interact(door);
                Go(Step.EnterConfirm);
                return Status.Working;
            }

            case Step.EnterConfirm:
            {
                var yesNo = MarketBoardUi.GetYesNoState();
                if (yesNo.Visible && Housing.IsEnterPrompt(yesNo.PromptText))
                {
                    MarketBoardUi.AnswerYesNo(true);
                    Go(Step.EnterWait);
                    return Status.Working;
                }
                if (GameState.IsBetweenAreas)
                {
                    Go(Step.EnterWait);
                    return Status.Working;
                }
                if (Elapsed > ConfirmTimeout)
                {
                    if (doorTries < 2) { Go(Step.EnterInteract); return Status.Working; }
                    return Finish("the house door didn't open (it may be locked)");
                }
                return Status.Working;
            }

            case Step.EnterWait:
            {
                var inside = GameState.TerritoryId != departTerritory && !GameState.IsBetweenAreas;
                if (inside)
                {
                    if (settleSince == default) settleSince = DateTime.UtcNow;
                    if (DateTime.UtcNow - settleSince >= Settle) Go(Step.Walk);
                    return Status.Working;
                }
                if (Elapsed > EnterTimeout)
                    return Finish("going in through the door timed out");
                return Status.Working;
            }

            case Step.Walk:
            {
                var o = cur!;
                if (o.WalkTo is not { } target)
                    return Finish(null);
                var cap = settings.WalkYalms;
                var flat = ReturnPlanner.Flat(Me, target);
                Diag?.Invoke($"Return: {flat:0} y flat to the start spot, walk limit {cap * 1.5f:0} y ({cap:0} y setting x 1.5)");
                if (DistanceTo(target) <= WalkReach)
                    return Finish(null);
                if (cap <= 0 || flat > cap * 1.5f)
                    return Finish($"{flat:0} y from the exact spot (too far to walk)");
                walker.Start(target, WalkReach, "your start spot", anchor.Airborne ? 60f : 5f);
                Activity = "Walking back to your start spot...";
                Go(Step.WalkWait);
                return Status.Working;
            }

            case Step.WalkWait:
            {
                var target = cur!.WalkTo!.Value;
                switch (walker.Update(DistanceTo(target)))
                {
                    case BoardWalker.Status.Arrived:
                        return Finish(null);
                    case BoardWalker.Status.Failed:
                        return Finish($"stopped {ReturnPlanner.Flat(Me, target):0} y short of the exact spot: {walker.FailReason}");
                }
                return Status.Working;
            }
        }
        return Status.Working;
    }

    /// <summary>3D distance, or flat when the start was in mid-air.</summary>
    private float DistanceTo(Vector3 target) => anchor.Airborne ? ReturnPlanner.Flat(Me, target) : Vector3.Distance(Me, target);

    private void Note(string what) => shortOf = shortOf is null ? what : $"{shortOf}; {what}";

    private Status FailOption(string why)
    {
        walker.Stop();
        Diag?.Invoke($"Return: '{cur?.Label}' failed: {why}");
        failures.Add($"{cur?.Label}: {why}");
        Log?.Invoke($"That didn't work ({why}).");
        Go(Step.NextOption);
        return Status.Working;
    }

    private Status Finish(string? problem)
    {
        walker.Stop();
        var o = cur!;
        if (problem is not null)
            Note(problem);
        if (problem is null && o.EnterHouse && anchor.Kind == StartKind.HouseRoom)
            Note("in the house's main hall; the chambers or workshop are behind another door");
        var extra = shortOf is null ? string.Empty : $" ({shortOf})";
        var tried = failures.Count > 0 ? $" Couldn't get closer: {failures[0]}." : string.Empty;

        switch (o.Tier)
        {
            case ReturnTier.Exact when shortOf is null:
                BackAtStart = true;
                Outcome = $"Back where the trip started: {anchor.Describe()}.";
                break;
            case ReturnTier.Exact:
                Outcome = $"Back near where the trip started{extra}.";
                break;
            case ReturnTier.Nearest:
                Outcome = $"Back close to where the trip started ({o.Label}){extra}.{tried}";
                break;
            case ReturnTier.HomePoint:
                Outcome = $"Couldn't get back to {anchor.Describe()}; used Return to go to your home point.{tried}";
                break;
            default:
                Outcome = $"Couldn't get back to {anchor.Describe()}; went to {Trim(o.Label)} instead{extra}.{tried}";
                break;
        }
        // A trip's end line carries Outcome; this is the step record.
        Diag?.Invoke($"Return: finished with '{o.Label}': {Outcome}");
        Activity = string.Empty;
        Go(Step.Done);
        return Status.Done;
    }

    private static string Trim(string label) => label.StartsWith("teleport to ", StringComparison.Ordinal) ? label["teleport to ".Length..] : label;
}
