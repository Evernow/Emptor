using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using Emptor.Capture;
using Emptor.GameData;
using Emptor.Logging;
using Emptor.Planning;

namespace Emptor.Buying;

/// <summary>Live status snapshot for the UI.</summary>
public sealed record RunnerStatus(
    string Phase,
    string Activity,
    string? WaitReason,
    double WaitRemainingMs,
    double WaitTotalMs,
    int ItemNumber,
    int ItemCount,
    string ItemName,
    int Bought,
    int Requested,
    long GilSpent);

/// <summary>
/// Owns the single active buy order and drives the marketboard the way a person
/// would: dismount, walk to / interact with a real Market Board, type the search,
/// read the listings, buy — with human-variable think-time at each step.
/// </summary>
public sealed class MarketBuyRunner : IDisposable
{
    private enum Phase
    {
        Idle, ItemNext, ItemBegin, BlockedWait,
        WorldTravel, GatewayWalk, GatewayWait, WorldTravelWait, ReturnHome, ReturnHomeWait,
        Dismount, LocateBoard, TravelToBoard, TravelWait, ApproachAnchor, NavmeshWait, NavigateBoard, InteractBoard, BoardOpenWait,
        Think,
        PrepSearch, TypeSearch, SubmitSearch, SearchWait,
        OpenListings, ClickResultRow, ListingsWait, Read,
        ChooseAndStage, StageListing, ConfirmWait, ConfirmYes, ResultWait,
    }

    private static readonly TimeSpan BoardOpenTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan NavigateTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DismountTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(14);
    private static readonly TimeSpan ListingsTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(8);
    // Ticking the equip checkbox enables OK within a frame or two.
    private static readonly TimeSpan ConfirmTickTimeout = TimeSpan.FromSeconds(3);
    // Box ticked but OK still greyed this long after the tick: enable OK and press it.
    private static readonly TimeSpan EquipForceAfter = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan BlockedTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LifestreamTravelTimeout = TimeSpan.FromSeconds(150);
    // After we've clearly arrived (zone changed, settled), how long to let the
    // board object stream in before giving up on it.
    private static readonly TimeSpan TravelArriveSettle = TimeSpan.FromSeconds(6);
    // World / data-centre travel: the queue at the far end can be minutes.
    private static readonly TimeSpan WorldTravelTimeout = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan WorldTravelQuiet = TimeSpan.FromSeconds(35);
    // How long a single teleport attempt can show no progress before it counts
    // as failed (a real teleport cast is ~5 s of silence for "/li tp").
    private static readonly TimeSpan TravelAttemptQuiet = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan TravelRetryDelay = TimeSpan.FromSeconds(5);
    // Lifestream must look idle this long before we grab a board object — rides
    // out the gap between its teleport / aethernet / walk sub-tasks.
    private static readonly TimeSpan LifestreamSettle = TimeSpan.FromSeconds(2.5);
    // The zone navmesh takes a few seconds to build right after a teleport.
    private static readonly TimeSpan NavmeshBuildTimeout = TimeSpan.FromSeconds(30);
    // MappingTheRealm's first build of a zone can take minutes.
    private static readonly TimeSpan LongBuildTimeout = TimeSpan.FromMinutes(5);
    private DateTime mapBuildSeenUtc;
    internal static readonly TimeSpan GatewayTimeout = TimeSpan.FromSeconds(45);

    private readonly PurchaseConfirmationWatcher watcher = new();
    // The confirm dialog our purchase click raised, and the equip-checkbox steps on it.
    private string? confirmPrompt;
    private bool equipPrompt, equipTickSent, equipTicked, equipForce;
    private string? lastDumpedPrompt;

    private static int equipConfirms, equipSeen;

    /// <summary>How many "can't equip" dialogs Emptor has seen after its own purchase click since load. For the self-test.</summary>
    public static int EquipPromptsSeen => equipSeen;

    /// <summary>How many "can't equip" dialogs Emptor has ticked and confirmed since load. For the self-test.</summary>
    public static int EquipConfirms => equipConfirms;
    private readonly BehaviorRecorder recorder;
    private bool startedCaptureForThisOrder;

    private BuyOrder? order;
    private Phase phase = Phase.Idle;
    private DateTime phaseEnteredUtc;

    private DateTime thinkUntil;
    private DateTime thinkStartUtc;
    private double thinkTotalMs;
    private string thinkReason = string.Empty;
    private Phase thinkNext;

    private const float MovementGuardYalms = 6f;

    private IGameObject? board;
    private DateTime interactSentUtc;
    private Vector3 boardApproachStartPos;
    private int listingCountSeen;
    private DateTime listingCountChangedUtc;

    // Listing ids received since the listings were opened. OfferingsReceived may fire off the framework thread.
    private readonly HashSet<ulong> receivedListingIds = new();
    // The last read had every announced listing; only such a read becomes SeenListings.
    private bool listingsComplete;
    // One re-read per item after a staging failure.
    private bool listingsRereadUsed;
    private (int Listings, int Acceptable)? rereadBefore;

    // Walking to a board (route check, progress, recovery)
    private readonly BoardWalker walker = new();

    // Lifestream "/li ..." travel to a board
    private bool triedLifestreamThisItem;
    private bool lifestreamTravelActive;
    private string? travelDestLabel;
    private uint travelStartTerritory;
    private Vector3 travelLastPos;
    private DateTime travelLastSignalUtc;
    private DateTime travelArrivedUtc;
    private DateTime lifestreamLastBusyUtc;
    private Vector3 anchorTarget;

    // cheapest board and the aethernet before a world hop (order-scoped)
    private BoardChoice? chosenBoard;
    private bool boardChosen;
    private bool gatewayDone;
    private TravelFailure? travelFailure;
    private GatewayStep? gatewayStep;
    private bool gatewayRewalked;
    private Vector3 gatewayAskedFrom;
    private DateTime gatewayLastSignalUtc;

    // learned timings
    private DateTime hopStartUtc;
    private DateTime travelAskedUtc;
    private uint hopStartRegion;
    private DateTime boardTravelStartUtc;
    private string? boardTravelKind;
    private DateTime walkStartUtc;
    private DateTime openStartUtc;
    private DateTime searchStartUtc;
    private DateTime purchaseStartUtc;
    private bool purchaseVerified;

    // world / DC travel (order-scoped)
    private bool worldTravelDone;
    private bool worldHopped;
    private uint homeWorldId;
    private uint targetWorldId;
    private uint worldTravelStartWorld;
    private DateTime worldTravelLastSignalUtc;

    // teleport retry (per travel leg)
    private int travelAttempt;
    private DateTime travelDeadlineUtc;
    private DateTime travelRetryAtUtc;
    private bool travelBlockNoticeShown;

    // per-item working state
    private int itemIndex;
    private BuyRequestItem? item;
    private BuyItemResult? result;
    private uint resolvedItemId;
    private List<CandidateListing> acceptable = new();
    private List<CandidateListing> rejected = new();
    private readonly HashSet<ulong> boughtListingIds = new();
    private int boughtQty;
    private int retypeCount;
    private bool purchaseRetried;
    private long stagedGil;
    private int typedChars;
    private DateTime nextKeystrokeUtc;
    private TypingModel typing = new();
    private CandidateListing staged;

    public event Action<BuyOrder>? OrderFinished;
    /// <summary>Run messages: the log file and the window.</summary>
    public Action<string>? Log;

    /// <summary>The window only (Diag lines are already in the log file).</summary>
    public Action<string>? LogWindow;

    public MarketBuyRunner(BehaviorRecorder recorder)
    {
        this.recorder = recorder;
        Plugin.MarketBoard.PurchaseRequested += OnPurchaseRequested;
        Plugin.MarketBoard.ItemPurchased += OnItemPurchased;
        Plugin.MarketBoard.OfferingsReceived += OnOfferings;
        Plugin.Framework.Update += OnUpdate;
    }

    public bool IsBusy => order is not null;
    public BuyOrder? Active => order;

    /// <summary>Live, human-readable snapshot of what the runner is doing right now.</summary>
    public RunnerStatus GetStatus()
    {
        if (order is null)
            return new RunnerStatus("Idle", "Idle.", null, 0, 0, 0, 0, string.Empty, 0, 0, 0);

        var waiting = phase == Phase.Think;
        var remain = waiting ? Math.Max(0, (thinkUntil - DateTime.UtcNow).TotalMilliseconds) : 0;
        var reason = waiting ? FriendlyWait(thinkReason) : null;
        var activity = waiting ? DescribeThink(thinkReason, thinkNext) : DescribePhase(phase);

        return new RunnerStatus(
            waiting ? $"Think → {thinkNext}" : phase.ToString(),
            activity,
            reason,
            remain,
            waiting ? thinkTotalMs : 0,
            itemIndex < 0 ? 0 : itemIndex + 1,
            order.Request.Items.Count,
            result?.ItemName ?? item?.ItemName ?? string.Empty,
            boughtQty,
            item?.Quantity ?? 0,
            order.TotalGilSpent);
    }

    private string DescribePhase(Phase p) => p switch
    {
        Phase.ItemNext or Phase.ItemBegin => "Preparing…",
        Phase.BlockedWait => $"Waiting — {GameState.GetBlockReason() ?? "blocked"}",
        Phase.WorldTravel or Phase.WorldTravelWait =>
            $"Travelling to {Worlds.ById(targetWorldId)?.Name ?? "another world"}…",
        Phase.ReturnHome or Phase.ReturnHomeWait =>
            $"Returning to {Worlds.ById(homeWorldId)?.Name ?? "the home world"}…",
        Phase.Dismount => "Dismounting…",
        Phase.LocateBoard => "Looking for a Market Board…",
        Phase.TravelToBoard => travelDestLabel is null ? "Heading to a Market Board…" : $"Heading to {travelDestLabel}…",
        Phase.TravelWait => travelDestLabel is null ? "Travelling to a Market Board…" : $"Travelling to {travelDestLabel}…",
        Phase.ApproachAnchor => "Walking to the Market Board area…",
        Phase.NavmeshWait => $"Waiting for {Navigation.Name} to build the zone…",
        Phase.NavigateBoard => "Walking to the Market Board…",
        Phase.InteractBoard => "Opening the Market Board…",
        Phase.BoardOpenWait => "Waiting for the Market Board window…",
        Phase.PrepSearch => "Focusing the search box…",
        Phase.TypeSearch => $"Typing “{result?.ItemName}” ({typedChars}/{result?.ItemName.Length ?? 0})…",
        Phase.SubmitSearch => "Pressing Enter to search…",
        Phase.SearchWait => "Waiting for search results…",
        Phase.OpenListings or Phase.ClickResultRow => "Opening the item's listings…",
        Phase.ListingsWait => "Loading listings…",
        Phase.Read => "Reading the listings…",
        Phase.ChooseAndStage => "Choosing which listing to buy…",
        Phase.StageListing => "Selecting the listing…",
        Phase.ConfirmWait => "Waiting for the purchase dialog…",
        Phase.ConfirmYes => "Confirming the purchase…",
        Phase.ResultWait => "Waiting for the server to confirm the purchase…",
        _ => p.ToString(),
    };

    private static string DescribeThink(string reason, Phase next) => reason switch
    {
        "orient" => "Looking over the Market Board window…",
        "before-interact" => "Approaching the Market Board…",
        "decide-travel" => "No board here — deciding to head to one…",
        "click-search-field" => "Clicking into the search box…",
        "reach-for-search" => "Moving to the Search button…",
        "read-results" => "Reading the search results…",
        "reach-for-result" => "Picking the item from the results…",
        "scan-listings" => "Scanning the listings…",
        "reach-for-listing" => "Deciding which listing to take…",
        "read-prompt" => "Reading the purchase confirmation…",
        "between-purchases" => "Pausing before buying the next listing…",
        "after-last-purchase" => "Wrapping up this item…",
        "between-items" => "Moving on to the next item…",
        _ => $"Pausing before {next}…",
    };

    private static string FriendlyWait(string reason) => reason switch
    {
        "between-purchases" => "between-purchases pause",
        "between-items" => "between-items pause",
        "read-results" => "reading results",
        "scan-listings" => "scanning listings",
        "read-prompt" => "reading the prompt",
        "orient" => "orienting",
        "decide-travel" => "deciding to travel",
        _ => reason,
    };

    public string? TryStart(BuyOrder newOrder)
    {
        if (order is not null)
            return "An order is already running.";
        if (newOrder.Request.Items.Count == 0 && !newOrder.Request.TravelOnly)
            return "The order has no items.";

        order = newOrder;
        order.State = OrderState.Running;
        order.StartedUtc = DateTime.UtcNow;
        order.Message = order.Shown = "Running.";
        order.Items.Clear();
        itemIndex = -1;
        boughtListingIds.Clear();
        lifestreamTravelActive = false;
        travelDestLabel = null;
        worldTravelDone = false;
        worldHopped = false;
        chosenBoard = null;
        boardChosen = false;
        gatewayDone = false;
        gatewayStep = null;
        travelFailure = null;
        homeWorldId = Worlds.HomeWorld()?.Id ?? 0;
        travelAttempt = 0;
        travelDeadlineUtc = default;
        travelRetryAtUtc = default;
        ResetStepTimers();
        Goto(Phase.ItemNext);

        startedCaptureForThisOrder = false;
        if (Plugin.Instance.Configuration.CaptureAutomatedRuns && !recorder.IsRecording)
        {
            recorder.Start("automated");
            startedCaptureForThisOrder = true;
        }
        if (recorder.IsRecording)
            recorder.RunnerEvent("order-start", new() { ["orderId"] = order.OrderId, ["items"] = order.Request.Items.Count });

        var r = order.Request;
        var items = string.Join(", ", r.Items.Select(i =>
            $"{(i.ItemId != 0 ? i.ItemId.ToString() : i.ItemName)} x{i.Quantity} <={i.MaxUnitPrice}g {i.Quality}/{i.Overshoot}"));
        Plugin.Log.Information(
            $"[Emptor] ORDER {order.OrderId} start: {r.Items.Count} item(s) [{items}] "
            + $"budget={r.TotalGilBudget}g skipTravel={r.SkipTravel} city={r.City ?? "(default)"} world={r.World ?? "(current)"} "
            + $"returnHome={r.ReturnToHomeWorld} fromUi={order.FromUi}. {Snap()}");
        Log?.Invoke($"Order {order.OrderId} started with {order.Request.Items.Count} item(s).");
        return null;
    }

    public void RequestCancel()
    {
        if (order is not null)
        {
            order.CancelRequested = true;
            Log?.Invoke("Cancel requested.");
        }
    }

    public void Dispose()
    {
        Plugin.MarketBoard.PurchaseRequested -= OnPurchaseRequested;
        Plugin.MarketBoard.ItemPurchased -= OnItemPurchased;
        Plugin.MarketBoard.OfferingsReceived -= OnOfferings;
        Plugin.Framework.Update -= OnUpdate;
    }

    private void OnPurchaseRequested(IMarketBoardPurchaseHandler handler) => watcher.OnPurchaseRequested(handler);

    private void OnItemPurchased(IMarketBoardPurchase purchase) => watcher.OnItemPurchased(purchase, GameState.GetGil());

    private void OnOfferings(IMarketBoardCurrentOfferings offerings)
    {
        var wanted = resolvedItemId;
        lock (receivedListingIds)
            foreach (var l in offerings.ItemListings)
                if (l.ItemId == wanted)
                    receivedListingIds.Add(l.ListingId);
    }

    private int ReceivedListings()
    {
        lock (receivedListingIds)
            return receivedListingIds.Count;
    }

    // ---- state machine -------------------------------------------------

    private void OnUpdate(IFramework framework)
    {
        if (order is null)
            return;
        try
        {
            Step();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[Emptor] Runner step threw.");
            FailOrder($"Internal error: {ex.Message}");
        }
    }

    private bool CancelledNow() => order!.CancelRequested;

    private void Step()
    {
        switch (phase)
        {
            case Phase.ItemNext:
                itemIndex++;
                if (CancelledNow()) { FinishOrder(OrderState.Cancelled, "Cancelled."); return; }
                if (itemIndex >= order!.Request.Items.Count)
                {
                    if (order.Request.TravelOnly && !worldTravelDone && HopsWorld(order.Request))
                    {
                        BeginTravelRetries();
                        Goto(Phase.WorldTravel);
                        return;
                    }
                    if (order.Request.ReturnToHomeWorld && worldHopped && homeWorldId != 0 && Lifestream.Available
                        && (Worlds.CurrentWorld()?.Id ?? 0) != homeWorldId)
                    {
                        BeginTravelRetries();
                        Goto(Phase.ReturnHome);
                        return;
                    }
                    FinishOrder(OrderState.Completed, "Completed.");
                    return;
                }
                item = order.Request.Items[itemIndex];
                result = new BuyItemResult { ItemId = item.ItemId, RequestedQuantity = item.Quantity };
                order.Items.Add(result);
                acceptable = new();
                rejected = new();
                listingsRereadUsed = false;
                rereadBefore = null;
                boughtQty = 0;
                retypeCount = 0;
                triedLifestreamThisItem = false;
                purchaseRetried = false;
                Goto(Phase.ItemBegin);
                return;

            case Phase.ItemBegin:
            {
                resolvedItemId = item!.ItemId;
                if (resolvedItemId == 0 && !string.IsNullOrWhiteSpace(item.ItemName))
                    resolvedItemId = ItemResolver.ResolveExact(item.ItemName!);
                if (resolvedItemId == 0 || !ItemResolver.IsMarketable(resolvedItemId))
                {
                    StopItem(StopReason.ItemUnresolved, "Item name did not resolve to a single marketable item.");
                    return;
                }
                result!.ItemId = resolvedItemId;
                result.ItemName = ItemResolver.GetName(resolvedItemId);

                if (item.Quantity > 0 && ItemResolver.IsUnique(resolvedItemId))
                {
                    var held = Inventory.Held(resolvedItemId);
                    var note = UniqueRules.Note(result.ItemName, item.Quantity, held);
                    var cap = UniqueRules.Cap(item.Quantity, held);
                    if (cap == 0)
                    {
                        // One line: the note already says why it stops.
                        StopItem(StopReason.UniqueHeld, "Unique item: you already have one.", note);
                        return;
                    }
                    if (note is not null)
                        Log?.Invoke(note);
                    item.Quantity = cap;
                }

                // World / data-centre travel happens once, before anything
                // board-related. skipTravel means "use the board I'm at" — no hop.
                if (!worldTravelDone && HopsWorld(order!.Request))
                {
                    BeginTravelRetries();
                    Goto(Phase.WorldTravel);
                    return;
                }
                worldTravelDone = true;

                // Board still open at a real board (a multi-item order carrying
                // on): the "occupied in event" flags are just the open board, not
                // a real block — go straight to the next search. This check must
                // come BEFORE GetBlockReason(), which counts an open board as a
                // block and would otherwise strand a multi-item order.
                if (BoardReadyForNextSearch())
                {
                    ThinkThen(HumanTiming.OrientAfterOpen(), Phase.PrepSearch, "orient");
                    return;
                }

                if (GameState.GetBlockReason() is { } block && !PlayerActions.IsMounted)
                {
                    Log?.Invoke($"Blocked: {block}");
                    Goto(Phase.BlockedWait);
                    return;
                }

                Goto(PlayerActions.IsMounted ? Phase.Dismount : Phase.LocateBoard);
                return;
            }

            case Phase.BlockedWait:
            {
                if (CancelledNow()) { StopItem(StopReason.Cancelled, "Cancelled while blocked."); return; }
                // If the board opened / is still open at a real board and we're
                // not in combat, the block is just the board — carry on.
                if (BoardReadyForNextSearch())
                {
                    ThinkThen(HumanTiming.OrientAfterOpen(), Phase.PrepSearch, "orient");
                    return;
                }
                if (GameState.GetBlockReason() is null) { Goto(Phase.LocateBoard); return; }
                if (Elapsed > BlockedTimeout) StopItem(StopReason.Blocked, "Still blocked after waiting.");
                return;
            }

            case Phase.WorldTravel:
            {
                if (CancelledNow()) { FailTravel(TravelFailure.Cancelled, "Cancelled before world travel."); return; }

                if (!Lifestream.Available)
                {
                    FailTravel(TravelFailure.LifestreamUnavailable, "This order pins a world, but Lifestream is not installed.");
                    return;
                }

                var target = Worlds.Resolve(order!.Request.World);
                if (target is null)
                {
                    FailTravel(TravelFailure.WorldUnreachable, $"Unknown world \"{order.Request.World}\".");
                    return;
                }

                var cur = Worlds.CurrentWorld();
                if (cur is not null && cur.Id == target.Id)
                {
                    worldTravelDone = true;
                    Goto(AfterTravel);
                    return;
                }

                if (Lifestream.IsBusy())
                {
                    if (Elapsed > WorldTravelTimeout) FailTravel(TravelFailure.TravelFailed, "Lifestream stayed busy — could not start world travel.");
                    return;
                }

                if (order!.Request.V5WorldRule && !Worlds.IsReachableV5(target))
                {
                    FailTravel(TravelFailure.WorldUnreachable, $"{target.Name} ({target.DcName}) isn't reachable — data-centre travel only covers your home region's data centres and Materia.");
                    return;
                }
                if (!order.Request.V5WorldRule && !Worlds.IsReachable(target))
                {
                    FailTravel(TravelFailure.WorldUnreachable, $"{target.Name} ({target.DcName}, {target.RegionName}) isn't reachable: your character can't travel to that region.");
                    return;
                }
                if (!Lifestream.CanVisitSameDc(target.Name) && !Lifestream.CanVisitCrossDc(target.Name))
                {
                    FailTravel(TravelFailure.WorldUnreachable, $"Lifestream can't currently travel to {target.Name} (world full, or a new-character restriction).");
                    return;
                }
                if (WorldCongestion.IsAvoided(target.Id, DateTime.UtcNow))
                {
                    FailTravel(TravelFailure.WorldCongested, CongestedText(target.Name, recent: true));
                    return;
                }

                if (!TravelCanFire(out var whHard, out var whBlock))
                {
                    if (whHard)
                        FailTravel(TravelFailure.TravelFailed, $"Still {whBlock} after retrying world travel for {Plugin.Instance.Configuration.TravelRetrySeconds}s.");
                    return;
                }

                if (UsesGatewayDetour(order.Request) && !gatewayDone)
                {
                    gatewayDone = true;
                    if (StartGatewayDetour())
                        return;
                }

                if (!Lifestream.ChangeWorld(target.Name))
                {
                    FailTravel(TravelFailure.TravelFailed, $"Lifestream refused travel to {target.Name}.");
                    return;
                }

                travelAttempt++;
                targetWorldId = target.Id;
                worldTravelStartWorld = cur?.Id ?? 0;
                hopStartUtc = DateTime.UtcNow;
                travelAskedUtc = hopStartUtc;
                hopStartRegion = cur?.RegionId ?? 0;
                worldTravelLastSignalUtc = DateTime.UtcNow;
                travelArrivedUtc = default;
                travelRetryAtUtc = default;
                Log?.Invoke($"{(travelAttempt > 1 ? $"Retry {travelAttempt - 1}: t" : "T")}ravelling to world {target.Name}…");
                Goto(Phase.WorldTravelWait);
                return;
            }

            case Phase.GatewayWalk:
            {
                if (CancelledNow()) { walker.Stop(); FailTravel(TravelFailure.Cancelled, "Cancelled before world travel."); return; }
                var step = gatewayStep!;
                var dist = Vector3.Distance(GameState.PlayerPosition(), step.WalkTo.Position);
                switch (walker.Update(dist))
                {
                    case BoardWalker.Status.Arrived:
                        Navigation.Stop();
                        if (step.AethernetTo == 0)
                        {
                            Diag($"Gateway: within reach of {step.WalkTo.Name} -> WorldTravel");
                            Goto(Phase.WorldTravel);
                            return;
                        }

                        // Lifestream accepts the request from anywhere, then gives up without a word when no shard is
                        // in its range, so check the real shard first. (Not found: ask anyway; GatewayWait notices quickly.)
                        var me = GameState.PlayerPosition();
                        Aetherytes.GatewayWalkTarget(step.WalkTo, out var shard);
                        if (shard is not null && !BoardChooser.InShardRange(me, shard.Position))
                        {
                            if (!gatewayRewalked)
                            {
                                gatewayRewalked = true;
                                gatewayStep = step with { WalkTo = step.WalkTo with { Position = shard.Position } };
                                Diag($"Gateway: {ShardDistance(me, shard.Position, step.WalkTo.Name)}, outside Lifestream's range; walking to the shard itself");
                                walker.StartGateway(gatewayStep);
                                return;
                            }
                            Diag($"Gateway: {ShardDistance(me, shard.Position, step.WalkTo.Name)}, outside Lifestream's range; Lifestream will teleport instead. {Snap()}");
                            Goto(Phase.WorldTravel);
                            return;
                        }
                        if (!Lifestream.AethernetTo(step.AethernetTo))
                        {
                            Diag($"Gateway: Lifestream refused the aethernet to {Aetherytes.NameOf(step.AethernetTo)}; Lifestream will teleport instead.");
                            Goto(Phase.WorldTravel);
                            return;
                        }
                        Diag($"Gateway: aethernet {step.WalkTo.Name} -> {Aetherytes.NameOf(step.AethernetTo)}");
                        travelStartTerritory = GameState.TerritoryId;
                        gatewayAskedFrom = me;
                        gatewayLastSignalUtc = DateTime.UtcNow;
                        Goto(Phase.GatewayWait);
                        return;
                    case BoardWalker.Status.Failed:
                        Diag($"Gateway: walk failed ({walker.FailReason}); Lifestream will teleport instead.");
                        Goto(Phase.WorldTravel);
                        return;
                }
                return;
            }

            case Phase.GatewayWait:
            {
                if (CancelledNow()) { FailTravel(TravelFailure.Cancelled, "Cancelled before world travel."); return; }
                var gate = Aetherytes.Spot(gatewayStep!.AethernetTo);
                var there = gate is not null && GameState.TerritoryId == gate.TerritoryId && !GameState.IsBetweenAreas
                    && Vector3.Distance(GameState.PlayerPosition(), gate.Position) <= BoardChooser.GatewayWalkRange;
                var busy = Lifestream.IsBusy();
                if (there && !busy && Elapsed > LifestreamSettle)
                {
                    Diag($"Gateway: at {gate!.Name} -> WorldTravel");
                    Goto(Phase.WorldTravel);
                    return;
                }

                // Lifestream went idle and nothing happened: it didn't take the aethernet. Don't sit out the timeout.
                if (busy || GameState.IsBetweenAreas)
                    gatewayLastSignalUtc = DateTime.UtcNow;
                var zoned = GameState.TerritoryId != travelStartTerritory;
                var moved = ReturnPlanner.Flat(GameState.PlayerPosition(), gatewayAskedFrom);
                if (BoardChooser.AethernetNotTaken(zoned, moved, DateTime.UtcNow - gatewayLastSignalUtc))
                {
                    Diag($"Gateway: Lifestream didn't take the aethernet from {gatewayStep.WalkTo.Name} (no sign of it for "
                         + $"{BoardChooser.GatewayQuiet.TotalSeconds:0}s); Lifestream will teleport instead. {Snap()}");
                    Goto(Phase.WorldTravel);
                    return;
                }
                if (Elapsed > GatewayTimeout)
                {
                    Diag($"Gateway: no arrival after {GatewayTimeout.TotalSeconds:0}s; Lifestream will teleport instead. {Snap()}");
                    Goto(Phase.WorldTravel);
                }
                return;
            }

            case Phase.WorldTravelWait:
            {
                if (CancelledNow()) { Lifestream.Abort(); FailTravel(TravelFailure.Cancelled, "Cancelled during world travel."); return; }

                var nowWorld = Worlds.CurrentWorld()?.Id ?? 0;
                if (nowWorld == targetWorldId && !GameState.IsBetweenAreas && !Lifestream.IsBusy())
                {
                    if (travelArrivedUtc == default) travelArrivedUtc = DateTime.UtcNow;
                    if (DateTime.UtcNow - travelArrivedUtc > TravelArriveSettle)
                    {
                        worldTravelDone = true;
                        worldHopped = true;
                        travelArrivedUtc = default;
                        if (hopStartUtc != default && Worlds.ById(targetWorldId)?.RegionId == hopStartRegion)
                            LearnedTimings.Record(TimingLearner.WorldHop, DateTime.UtcNow - hopStartUtc);
                        hopStartUtc = default;
                        Log?.Invoke($"Arrived on {Worlds.ById(targetWorldId)?.Name ?? "the target world"}.");
                        Goto(AfterTravel);
                    }
                    return;
                }
                travelArrivedUtc = default;

                // Lifestream retries a refused visit forever; the refusal is the game's congestion message.
                if (WorldCongestion.LastSeenUtc > travelAskedUtc && nowWorld == worldTravelStartWorld)
                {
                    Lifestream.Abort();
                    MarketBoardUi.CloseWorldVisit();
                    var name = Worlds.ById(targetWorldId)?.Name ?? "The target world";
                    WorldCongestion.Refused(targetWorldId, DateTime.UtcNow);
                    Diag($"World travel: {name} refused the visit (congestion). {Snap()}");
                    FailTravel(TravelFailure.WorldCongested, CongestedText(name, recent: false));
                    return;
                }

                var inTransit = nowWorld != worldTravelStartWorld || GameState.IsBetweenAreas;
                if (Lifestream.IsBusy() || inTransit)
                    worldTravelLastSignalUtc = DateTime.UtcNow;

                if (Elapsed > WorldTravelTimeout)
                {
                    Lifestream.Abort();
                    FailTravel(TravelFailure.TravelFailed, "Timed out travelling to the target world.");
                    return;
                }

                // Once the world hop has actually begun, be patient (the DC queue
                // is slow). Before that, a short silence means the teleport was
                // cancelled — retry it.
                var quiet = inTransit ? WorldTravelQuiet : TravelAttemptQuiet;
                if (DateTime.UtcNow - worldTravelLastSignalUtc > quiet)
                {
                    Lifestream.Abort();
                    var why = GameState.GetTeleportBlock() ?? "the teleport didn't start";
                    if (!inTransit && TravelRetryOrGiveUp(LogText.Readable(why)))
                    {
                        Goto(Phase.WorldTravel);
                        return;
                    }
                    // The IPC reply keeps the raw condition name (frozen contract); chat and trips get words.
                    FailTravel(TravelFailure.TravelFailed, $"World travel failed ({LogText.Readable(why)}).", reply: $"World travel failed ({why}).");
                    return;
                }
                return;
            }

            case Phase.ReturnHome:
            {
                if (CancelledNow()) { FinishOrder(OrderState.Completed, "Completed (return-home cancelled)."); return; }
                if (Lifestream.IsBusy())
                {
                    if (Elapsed > WorldTravelTimeout)
                        FinishOrder(OrderState.Completed, "Completed (Lifestream busy — did not return home).");
                    return;
                }

                if (!TravelCanFire(out var rhHard, out _))
                {
                    if (rhHard)
                        FinishOrder(OrderState.Completed, "Completed (could not return home — kept getting blocked).");
                    return;
                }

                var home = Worlds.ById(homeWorldId);
                if (home is null || !Lifestream.ChangeWorld(home.Name))
                {
                    FinishOrder(OrderState.Completed, "Completed (could not start the return-home trip).");
                    return;
                }

                travelAttempt++;
                targetWorldId = homeWorldId;
                worldTravelStartWorld = Worlds.CurrentWorld()?.Id ?? 0;
                worldTravelLastSignalUtc = DateTime.UtcNow;
                travelRetryAtUtc = default;
                Log?.Invoke($"Returning to home world {home.Name}…");
                Goto(Phase.ReturnHomeWait);
                return;
            }

            case Phase.ReturnHomeWait:
            {
                var nowWorld = Worlds.CurrentWorld()?.Id ?? 0;
                if (nowWorld == homeWorldId && !GameState.IsBetweenAreas && !Lifestream.IsBusy())
                {
                    FinishOrder(OrderState.Completed, "Completed.");
                    return;
                }

                var rhTransit = nowWorld != worldTravelStartWorld || GameState.IsBetweenAreas;
                if (Lifestream.IsBusy() || rhTransit)
                    worldTravelLastSignalUtc = DateTime.UtcNow;

                if (Elapsed > WorldTravelTimeout)
                {
                    Lifestream.Abort();
                    FinishOrder(OrderState.Completed, "Completed (the return-home trip did not finish).");
                    return;
                }
                if (DateTime.UtcNow - worldTravelLastSignalUtc > (rhTransit ? WorldTravelQuiet : TravelAttemptQuiet))
                {
                    Lifestream.Abort();
                    if (!rhTransit && TravelRetryOrGiveUp(LogText.Readable(GameState.GetTeleportBlock() ?? "the teleport didn't start")))
                    {
                        Goto(Phase.ReturnHome);
                        return;
                    }
                    FinishOrder(OrderState.Completed, "Completed (the return-home trip did not finish).");
                    return;
                }
                return;
            }

            case Phase.Dismount:
            {
                if (!PlayerActions.IsMounted) { Goto(Phase.LocateBoard); return; }
                PlayerActions.Dismount();
                if (Elapsed > DismountTimeout) StopItem(StopReason.Blocked, "Could not dismount.");
                return;
            }

            case Phase.LocateBoard:
            {
                var skip = order!.Request.SkipTravel;
                Diag($"LocateBoard: {Snap()}");

                // Only ever look for a board we could actually reach. With
                // skipTravel we require one we're basically standing at — never
                // pathfind, never open the board UI "cold".
                board = MarketBoardLocator.FindNearest(
                    skip ? MarketBoardLocator.InteractDistance + 1.5f : MarketBoardLocator.NavigateSearchRadius);

                if (board is null)
                {
                    Diag($"LocateBoard: no board within {(skip ? "interact" : "200y")} range "
                         + $"(triedLifestream={triedLifestreamThisItem}, skip={skip})");
                    // Nothing in range. If travel is allowed and Lifestream is
                    // here, ride it to the (optionally pinned) city's board, then
                    // come back through LocateBoard to interact with it.
                    if (!skip
                        && !triedLifestreamThisItem
                        && Plugin.Instance.Configuration.UseLifestreamTravel
                        && Lifestream.Available)
                    {
                        BeginTravelRetries();
                        ThinkThen(HumanTiming.DecideToTravel(), Phase.TravelToBoard, "decide-travel");
                        return;
                    }

                    StopItem(
                        skip ? StopReason.OpenFailed
                        : triedLifestreamThisItem ? StopReason.TravelFailed
                        : StopReason.NoBoardInZone,
                        skip ? "Not standing at a Market Board (the caller disabled travel)."
                        : triedLifestreamThisItem ? "Lifestream did not reach a Market Board."
                        : Lifestream.Available ? "No Market Board nearby."
                        : "No Market Board nearby — install Lifestream or walk to one.");
                    return;
                }

                var dist = MarketBoardLocator.DistanceTo(board) ?? 999f;
                Diag($"LocateBoard: board \"{board.Name.TextValue}\" is {dist:0}y away (interact<={MarketBoardLocator.InteractDistance:0.#})");

                if (dist <= MarketBoardLocator.InteractDistance)
                {
                    // Standing at a real board. If its window is already up (a
                    // multi-item order), don't re-interact — that can toggle it
                    // shut. Otherwise interact to open it.
                    if (MarketBoardUi.IsBoardOpen())
                    {
                        Diag("LocateBoard: at the board, window already open -> search");
                        ThinkThen(HumanTiming.OrientAfterOpen(), Phase.PrepSearch, "orient");
                        return;
                    }
                    Diag("LocateBoard: at the board -> interact");
                    boardApproachStartPos = GameState.PlayerPosition();
                    ThinkThen(HumanTiming.BeforeInteractBoard(), Phase.InteractBoard, "before-interact");
                    return;
                }

                if (skip)
                {
                    StopItem(StopReason.OpenFailed, $"A Market Board is {dist:0}y away — too far to reach without travelling.");
                    return;
                }

                if (Plugin.Instance.Configuration.UseNavigation && Navigation.Available)
                {
                    if (!Navigation.IsReady())
                    {
                        // Right after a teleport the zone navmesh is still
                        // building — wait for it rather than giving up.
                        Diag($"LocateBoard: board {dist:0}y away, {Navigation.Name} not ready -> NavmeshWait");
                        Goto(Phase.NavmeshWait);
                        return;
                    }
                    Diag($"LocateBoard: board {dist:0}y away, {Navigation.Name} ready -> walk (NavigateBoard)");
                    boardApproachStartPos = GameState.PlayerPosition();
                    walker.Diag = Diag;
                    walker.Log = m => Log?.Invoke(m);
                    walker.Start(board.Position, MarketBoardLocator.InteractDistance);
                    walkStartUtc = DateTime.UtcNow;
                    Goto(Phase.NavigateBoard);
                    return;
                }

                Diag($"LocateBoard: board {dist:0}y away, navigation unavailable/disabled -> openFailed");
                StopItem(StopReason.OpenFailed, $"Nearest Market Board is {dist:0}y away — walk to it or enable navigation.");
                return;
            }

            case Phase.NavmeshWait:
            {
                if (CancelledNow()) { StopItem(StopReason.Cancelled, $"Cancelled while waiting for {Navigation.Name}."); return; }

                // Lifestream may still be finishing its walk in the background —
                // if it gets us there, don't also start our own navigation.
                if (BoardReadyForNextSearch())
                {
                    Diag("NavmeshWait: board is open at a real board -> search");
                    ThinkThen(HumanTiming.OrientAfterOpen(), Phase.PrepSearch, "orient");
                    return;
                }
                if (Lifestream.IsBusy())
                {
                    Heartbeat("Lifestream still working — holding");
                    phaseEnteredUtc = DateTime.UtcNow; // don't time out while Lifestream works
                    return;
                }
                if (MarketBoardLocator.FindNearest(MarketBoardLocator.InteractDistance) is not null)
                {
                    Diag("NavmeshWait: a board came into interact range -> LocateBoard");
                    Goto(Phase.LocateBoard);
                    return;
                }
                if (Navigation.IsReady())
                {
                    Diag($"NavmeshWait: {Navigation.Name} ready after {(long)Elapsed.TotalSeconds}s -> LocateBoard");
                    Goto(Phase.LocateBoard);
                    return;
                }
                Heartbeat($"{Navigation.Name} not ready yet. {Snap()}");
                if (Navigation.Building)
                    mapBuildSeenUtc = DateTime.UtcNow;
                if (MapWaitOver(Elapsed, DateTime.UtcNow - mapBuildSeenUtc))
                {
                    Diag($"NavmeshWait: {Navigation.Name} never ready after {Elapsed.TotalSeconds:0}s. {Snap()}");
                    StopItem(StopReason.OpenFailed, $"{Navigation.Name} never became ready — walk to the Market Board.");
                }
                return;
            }

            case Phase.TravelToBoard:
            {
                if (CancelledNow()) { StopItem(StopReason.Cancelled, "Cancelled before travelling."); return; }

                var wanted = order!.Request.City;
                var city = MarketCities.Resolve(wanted);
                if (!string.IsNullOrWhiteSpace(wanted) && city is null)
                {
                    StopItem(StopReason.TravelFailed,
                        $"Unknown city \"{wanted}\" — known: {MarketCities.KnownKeys()}.");
                    return;
                }
                if (city is null && order.Request.CheapestBoard)
                {
                    ChooseBoard();
                    city = MarketCities.Resolve(chosenBoard?.Option.Key);
                }

                // Let any prior Lifestream action (e.g. the caller's world hop)
                // wind down before we issue our own command.
                if (Lifestream.IsBusy())
                {
                    if (Elapsed > LifestreamTravelTimeout)
                        StopItem(StopReason.TravelFailed, "Lifestream stayed busy — could not start travel to a board.");
                    return;
                }

                // Wait out the retry backoff and any teleport-blocking condition.
                if (!TravelCanFire(out var hardBlock, out var blockReason))
                {
                    if (hardBlock)
                        StopItem(StopReason.TravelFailed,
                            $"Still {blockReason} after retrying for {Plugin.Instance.Configuration.TravelRetrySeconds}s.");
                    return;
                }

                var arg = city?.LifestreamArg ?? "mb";
                var dest = city is null ? "a Market Board (\"/li mb\")" : BoardName(city.Display);
                travelDestLabel = city is null ? null : $"{city.Display}";

                Diag($"TravelToBoard: city={city?.Key ?? "(default)"} route={city?.RouteKind.ToString() ?? "LiMarketBoard"} "
                     + $"cmd=\"/li {arg}\" attempt={travelAttempt + 1}. {Snap()}");

                if (!Lifestream.RunLiCommand(arg))
                {
                    StopItem(StopReason.TravelFailed, $"Could not dispatch \"/li {arg}\" (is Lifestream loaded?).");
                    return;
                }

                travelAttempt++;
                triedLifestreamThisItem = true;
                lifestreamTravelActive = true;
                travelStartTerritory = GameState.TerritoryId;
                travelLastPos = GameState.PlayerPosition();
                travelLastSignalUtc = DateTime.UtcNow;
                lifestreamLastBusyUtc = DateTime.UtcNow;
                travelArrivedUtc = default;
                travelRetryAtUtc = default;
                boardTravelStartUtc = DateTime.UtcNow;
                boardTravelKind = BoardTravelKind(city);
                Log?.Invoke($"{(travelAttempt > 1 ? $"Retry {travelAttempt - 1}: " : "No board nearby — ")}travelling to {dest}.");
                Goto(Phase.TravelWait);
                return;
            }

            case Phase.TravelWait:
            {
                if (CancelledNow())
                {
                    if (lifestreamTravelActive) Lifestream.Abort();
                    lifestreamTravelActive = false;
                    StopItem(StopReason.Cancelled, "Cancelled while travelling.");
                    return;
                }

                if (Lifestream.IsBusy())
                    lifestreamLastBusyUtc = DateTime.UtcNow;

                Heartbeat($"lsIdle={(long)(DateTime.UtcNow - lifestreamLastBusyUtc).TotalMilliseconds}ms. {Snap()}");

                // "/li mb" opens the board itself — take it the moment it's up.
                if (MarketBoardUi.IsBoardOpen()
                    && MarketBoardLocator.FindNearest(MarketBoardLocator.InteractDistance + 3f) is not null)
                {
                    Diag("TravelWait: board opened at a real board -> LocateBoard");
                    lifestreamTravelActive = false;
                    LearnBoardTravel();
                    Goto(Phase.LocateBoard);
                    return;
                }

                // Otherwise wait for Lifestream to have been idle a moment (it
                // teleports, then aethernet-hops, then walks — grabbing the board
                // object between those sub-tasks strands us 100+ y away with no
                // navmesh path). "/li tp" routes never set IsBusy, so they clear
                // this after ~2.5 s and LocateBoard does the walk.
                if (DateTime.UtcNow - lifestreamLastBusyUtc > LifestreamSettle
                    && MarketBoardLocator.FindNearest(MarketBoardLocator.NavigateSearchRadius) is { } arrivedBoard)
                {
                    Diag($"TravelWait: Lifestream idle {LifestreamSettle.TotalSeconds:0.#}s, board \"{arrivedBoard.Name.TextValue}\" "
                         + $"{MarketBoardLocator.DistanceTo(arrivedBoard) ?? -1f:0}y away -> LocateBoard. {Snap()}");
                    lifestreamTravelActive = false;
                    LearnBoardTravel();
                    Goto(Phase.LocateBoard);
                    return;
                }

                if (Elapsed > LifestreamTravelTimeout)
                {
                    if (lifestreamTravelActive) Lifestream.Abort();
                    lifestreamTravelActive = false;
                    Diag($"TravelWait: timed out after {LifestreamTravelTimeout.TotalSeconds:0}s. {Snap()}");
                    StopItem(StopReason.TravelFailed, "Timed out travelling to a Market Board.");
                    return;
                }

                // "Travel is happening" — key off anything observable, not just
                // Lifestream.IsBusy (a plain "/li tp" teleport never sets it).
                var here = GameState.PlayerPosition();
                var moving = Vector3.Distance(here, travelLastPos) > 0.3f;
                travelLastPos = here;
                var zoned = GameState.TerritoryId != travelStartTerritory;
                if (Lifestream.IsBusy() || GameState.IsBetweenAreas || zoned || moving)
                    travelLastSignalUtc = DateTime.UtcNow;

                // Clearly arrived: zone changed, not zoning, Lifestream idle.
                // Give the board object a few seconds to stream in.
                if (zoned && !GameState.IsBetweenAreas && !Lifestream.IsBusy())
                {
                    if (travelArrivedUtc == default)
                        travelArrivedUtc = DateTime.UtcNow;
                    if (DateTime.UtcNow - travelArrivedUtc <= TravelArriveSettle)
                        return;

                    lifestreamTravelActive = false;

                    // Still nothing loaded — if we have a known board spot for this
                    // city and can walk, head there and let it stream in.
                    var city = MarketCities.Resolve(order!.Request.City) ?? MarketCities.Resolve(chosenBoard?.Option.Key);
                    if (city?.Anchor is { } anchor
                        && GameState.TerritoryId == city.AnchorTerritory
                        && Plugin.Instance.Configuration.UseNavigation
                        && Navigation.Available && (Navigation.IsReady() || Navigation.Building))
                    {
                        if (!Navigation.IsReady())
                        {
                            Heartbeat($"arrived, waiting for {Navigation.Name} to build the zone");
                            return; // LifestreamTravelTimeout still applies
                        }
                        anchorTarget = anchor;
                        Navigation.MoveCloseTo(anchor, 6f);
                        Diag($"TravelWait: arrived, no board loaded — walking to the known {city.Display} anchor. {Snap()}");
                        Goto(Phase.ApproachAnchor);
                        return;
                    }

                    Diag($"TravelWait: arrived, no board loaded, no usable anchor. {Snap()}");
                    StopItem(StopReason.TravelFailed,
                        $"Reached {travelDestLabel ?? "the destination"} but no Market Board is in reach — "
                        + $"the landing spot is too far from the board (needs a board anchor), or {Navigation.Name} isn't ready.");
                    return;
                }
                travelArrivedUtc = default;

                // This attempt shows no sign of travel — treat it as failed and
                // retry (combat / movement can cancel the teleport cast).
                if (DateTime.UtcNow - travelLastSignalUtc > TravelAttemptQuiet)
                {
                    if (lifestreamTravelActive) Lifestream.Abort();
                    lifestreamTravelActive = false;
                    var why = LogText.Readable(GameState.GetTeleportBlock() ?? "the teleport didn't start");
                    Diag($"TravelWait: no travel signal for {TravelAttemptQuiet.TotalSeconds:0}s ({why}). {Snap()}");
                    if (TravelRetryOrGiveUp(why))
                    {
                        Goto(Phase.TravelToBoard);
                        return;
                    }
                    StopItem(StopReason.TravelFailed, $"Travel to a Market Board kept failing ({why}).");
                    return;
                }

                return;
            }

            case Phase.ApproachAnchor:
            {
                if (CancelledNow())
                {
                    Navigation.Stop();
                    StopItem(StopReason.Cancelled, "Cancelled while walking to the board.");
                    return;
                }

                // Board streamed in while walking — hand to LocateBoard.
                if (MarketBoardLocator.FindNearest(MarketBoardLocator.NavigateSearchRadius) is not null)
                {
                    Navigation.Stop();
                    Goto(Phase.LocateBoard);
                    return;
                }

                var d = Vector3.Distance(GameState.PlayerPosition(), anchorTarget);
                if (d <= 8f || (!Navigation.IsRunning() && Elapsed > TimeSpan.FromSeconds(4)))
                {
                    Navigation.Stop();
                    StopItem(StopReason.TravelFailed,
                        $"Walked to {BoardName(travelDestLabel ?? "city")} spot but no board object appeared — the anchor may be wrong.");
                    return;
                }
                if (Elapsed > NavigateTimeout)
                {
                    Navigation.Stop();
                    StopItem(StopReason.TravelFailed, "Timed out walking to the Market Board.");
                    return;
                }
                return;
            }

            case Phase.NavigateBoard:
            {
                if (CancelledNow()) { walker.Stop(); StopItem(StopReason.Cancelled, "Cancelled while walking."); return; }
                var dist = board is null ? 999f : MarketBoardLocator.DistanceTo(board) ?? 999f;
                Heartbeat($"walking — {dist:0}y to go, navRunning={Navigation.IsRunning()}");
                switch (walker.Update(dist))
                {
                    case BoardWalker.Status.Arrived:
                        Navigation.Stop();
                        if (walkStartUtc != default)
                            LearnedTimings.Record(TimingLearner.Walk, DateTime.UtcNow - walkStartUtc);
                        walkStartUtc = default;
                        Diag($"NavigateBoard: reached the board ({dist:0}y) -> interact");
                        boardApproachStartPos = GameState.PlayerPosition(); // reset guard baseline after the walk
                        ThinkThen(HumanTiming.BeforeInteractBoard(), Phase.InteractBoard, "before-interact");
                        return;

                    case BoardWalker.Status.Failed:
                        var why = walker.FailReason ?? "Couldn't walk to the Market Board.";
                        if (!order!.Request.SkipTravel && !triedLifestreamThisItem
                            && Plugin.Instance.Configuration.UseLifestreamTravel && Lifestream.Available)
                        {
                            Diag($"NavigateBoard: walk failed ({why}) -> travel with Lifestream. {Snap()}");
                            Log?.Invoke($"{why} Travelling with Lifestream instead.");
                            BeginTravelRetries();
                            ThinkThen(HumanTiming.DecideToTravel(), Phase.TravelToBoard, "decide-travel");
                            return;
                        }
                        Diag($"NavigateBoard: giving up. {why} {Snap()}");
                        StopItem(StopReason.OpenFailed, why);
                        return;
                }
                return;
            }

            case Phase.InteractBoard:
            {
                if (board is not null)
                {
                    Diag($"InteractBoard: interacting with \"{board.Name.TextValue}\" @ {MarketBoardLocator.DistanceTo(board) ?? -1f:0}y");
                    MarketBoardLocator.Interact(board);
                }
                interactSentUtc = DateTime.UtcNow;
                Goto(Phase.BoardOpenWait);
                return;
            }

            case Phase.BoardOpenWait:
            {
                if (MarketBoardUi.IsBoardOpen())
                {
                    Diag("BoardOpenWait: board window is open -> search");
                    if (openStartUtc != default)
                        LearnedTimings.Record(TimingLearner.OpenBoard, DateTime.UtcNow - openStartUtc);
                    openStartUtc = default;
                    ThinkThen(HumanTiming.OrientAfterOpen(), Phase.PrepSearch, "orient");
                    return;
                }

                // Safety: if interacting made the character run off (wrong object,
                // out-of-range auto-approach), abort rather than travel blindly.
                var drift = Vector3.Distance(GameState.PlayerPosition(), boardApproachStartPos);
                if (boardApproachStartPos != default && drift > MovementGuardYalms)
                {
                    Diag($"BoardOpenWait: drifted {drift:0}y from interact spot — aborting. {Snap()}");
                    StopItem(StopReason.OpenFailed, $"Character moved {drift:0}y while opening the board — aborting.");
                    return;
                }

                if (DateTime.UtcNow - interactSentUtc > TimeSpan.FromSeconds(2.5) && board is not null && Elapsed < BoardOpenTimeout)
                {
                    Diag("BoardOpenWait: window not open after 2.5s — re-interacting");
                    MarketBoardLocator.Interact(board);
                    interactSentUtc = DateTime.UtcNow;
                    return;
                }
                if (Elapsed > BoardOpenTimeout)
                {
                    Diag($"BoardOpenWait: window never opened after {BoardOpenTimeout.TotalSeconds:0}s. {Snap()}");
                    StopItem(StopReason.OpenFailed, "The Market Board window did not open.");
                }
                return;
            }

            case Phase.Think:
            {
                if (CancelledNow())
                    thinkUntil = DateTime.UtcNow;
                if (DateTime.UtcNow >= thinkUntil)
                    Goto(thinkNext);
                return;
            }

            case Phase.PrepSearch:
            {
                if (!SearchInput.Ready())
                {
                    if (Elapsed > SearchTimeout) StopItem(StopReason.SearchFailed, "Search box never became ready.");
                    return;
                }
                if (!Keyboard.Available)
                {
                    StopItem(StopReason.SearchFailed, "Could not find the game window to send keystrokes.");
                    return;
                }
                if (!SearchInput.Prepare())
                    return; // one prep step per tick (mode / focus / clear)
                typedChars = 0;
                typing = new TypingModel();
                nextKeystrokeUtc = DateTime.UtcNow + typing.Initiation();
                ThinkThen(HumanTiming.ClickIntoField(), Phase.TypeSearch, "click-search-field");
                return;
            }

            case Phase.TypeSearch:
            {
                if (DateTime.UtcNow < nextKeystrokeUtc)
                    return;

                var name = result!.ItemName;
                SearchInput.TypeChar(name[typedChars]);
                typedChars++;

                if (typedChars >= name.Length)
                {
                    if (recorder.IsRecording)
                        recorder.RunnerEvent("typed", new() { ["boxText"] = SearchInput.Observe().Text });
                    ThinkThen(HumanTiming.ReachForButton(), Phase.SubmitSearch, "reach-for-search");
                }
                else
                {
                    nextKeystrokeUtc = DateTime.UtcNow + typing.NextInterval(name[typedChars - 1], name[typedChars]);
                }
                return;
            }

            case Phase.SubmitSearch:
            {
                SearchInput.Submit();
                if (recorder.IsRecording)
                    recorder.RunnerEvent("submit-enter", new() { ["boxText"] = SearchInput.Observe().Text });
                Goto(Phase.SearchWait);
                return;
            }

            case Phase.SearchWait:
            {
                var p = MarketBoardUi.GetSearchProgress(resolvedItemId);
                if (p.ExactItemPresent && p.ExactRowRendered && !p.Working)
                {
                    Diag($"SearchWait: results ready for \"{result!.ItemName}\" -> open listings");
                    ThinkThen(HumanTiming.ReadResultsAndPickItem(), Phase.OpenListings, "read-results");
                    return;
                }
                var obs = SearchInput.Observe();
                Heartbeat($"box=\"{obs.Text}\" working={obs.Working} agentItems={obs.AgentItems} exactPresent={p.ExactItemPresent} rowRendered={p.ExactRowRendered} retype={retypeCount}");
                if (Elapsed > TimeSpan.FromSeconds(3) && !obs.Working && obs.AgentItems == 0)
                {
                    if (retypeCount >= 3)
                    {
                        Diag($"SearchWait: search never ran after {retypeCount} retries (box=\"{obs.Text}\")");
                        StopItem(StopReason.SearchFailed, $"Search never ran (box shows \"{obs.Text}\").");
                        return;
                    }
                    retypeCount++;
                    Diag($"SearchWait: no results — retype/re-enter attempt {retypeCount}");
                    // alternate: re-press Enter, then re-type
                    if (retypeCount % 2 == 1)
                        SearchInput.Submit();
                    else
                        Goto(Phase.PrepSearch);
                    phaseEnteredUtc = DateTime.UtcNow;
                }
                return;
            }

            case Phase.OpenListings:
            {
                var p = MarketBoardUi.GetSearchProgress(resolvedItemId);
                if (p.ExactItemPresent && p.ExactRowRendered)
                {
                    ThinkThen(HumanTiming.ReachForRow(), Phase.ClickResultRow, "reach-for-result");
                    return;
                }
                if (Elapsed > SearchTimeout)
                    StopItem(StopReason.SearchFailed, "Could not open the item's listings.");
                return;
            }

            case Phase.ClickResultRow:
            {
                var p = MarketBoardUi.GetSearchProgress(resolvedItemId);
                if (p.ExactIndex >= 0 && MarketBoardUi.OpenListingsForResultRow(p.ExactIndex))
                {
                    lock (receivedListingIds)
                        receivedListingIds.Clear();
                    listingCountSeen = -1;
                    listingCountChangedUtc = DateTime.UtcNow;
                    Goto(Phase.ListingsWait);
                    return;
                }
                if (Elapsed > TimeSpan.FromSeconds(5))
                    Goto(Phase.OpenListings); // re-acquire and retry
                return;
            }

            case Phase.ListingsWait:
            {
                var s = MarketBoardUi.GetListingsState();
                var received = ReceivedListings();
                Heartbeat($"listings avail={s.Available} itemId={s.ItemId} count={s.ListingCount} received={received}");
                if (s.Available && s.ItemId == resolvedItemId)
                {
                    if (s.ListingCount != listingCountSeen)
                    {
                        listingCountSeen = s.ListingCount;
                        listingCountChangedUtc = DateTime.UtcNow;
                    }
                    switch (ListingsGate.Decide(s.ListingCount, received, DateTime.UtcNow - listingCountChangedUtc, Elapsed))
                    {
                        case ListingsDecision.Read:
                            listingsComplete = true;
                            Goto(Phase.Read);
                            return;
                        case ListingsDecision.ReadFallback:
                            listingsComplete = false;
                            Diag($"ListingsWait: only {received} of {s.ListingCount} listings arrived in {ListingsGate.Fallback.TotalSeconds:0}s "
                                 + "-> reading what arrived; not kept as seen listings");
                            Goto(Phase.Read);
                            return;
                        case ListingsDecision.NoListings:
                            RecordNextLowest();
                            result!.SeenListings = new();
                            StopItem(StopReason.NoListings, "No listings for this item.");
                            return;
                    }
                }
                if (Elapsed > ListingsTimeout)
                {
                    Diag($"ListingsWait: listings never loaded (avail={s.Available} itemId={s.ItemId} count={s.ListingCount})");
                    StopItem(StopReason.SearchFailed, "Listings never loaded.");
                }
                return;
            }

            case Phase.Read:
            {
                List<ulong> ids;
                lock (receivedListingIds)
                    ids = receivedListingIds.ToList();
                var raw = ListingsGate.FromThisSearch(ListingReader.ReadRaw(resolvedItemId), l => l.ListingId, ids, out var skipped);
                var ranked = ListingReader.RankByPrice(raw, item!.Quality);
                acceptable = ranked.Where(l => l.UnitPrice <= item.MaxUnitPrice && !boughtListingIds.Contains(l.ListingId)).ToList();
                if (listingsComplete)
                    result!.SeenListings = ranked.Where(l => !boughtListingIds.Contains(l.ListingId))
                        .Select(l => new SeenListing(l.ListingId, l.UnitPrice, l.Quantity, l.Hq)).ToList();
                rejected = ranked.Where(l => l.UnitPrice > item.MaxUnitPrice).ToList();
                Diag($"Read: {ranked.Count} listings, {acceptable.Count} <= {item.MaxUnitPrice}g ceiling, {rejected.Count} over. "
                     + $"cheapest={(ranked.Count > 0 ? ranked.Min(l => l.UnitPrice) + "g" : "n/a")}"
                     + (skipped > 0 ? $"; skipped {skipped} cached row(s) from an earlier search" : string.Empty)
                     + (listingsComplete ? string.Empty : "; incomplete, not kept as seen listings"));
                if (rereadBefore is { } before)
                {
                    Diag($"Re-read: before {before.Listings} listings, {before.Acceptable} acceptable; after {ranked.Count} listings, {acceptable.Count} acceptable");
                    rereadBefore = null;
                    Goto(Phase.ChooseAndStage);
                    return;
                }

                if (item.Quantity <= 0)
                {
                    result!.AvailableListings = ranked.Select(l => new PurchaseRecord
                    {
                        UnitPrice = l.UnitPrice, Quantity = l.Quantity, Hq = l.Hq, TotalGil = l.StackCost,
                    }).ToList();
                    RecordNextLowest();
                    StopItem(ranked.Count == 0 ? StopReason.NoListings : StopReason.QuantityMet, "Discovery only.",
                        $"{result.ItemName}: {(ranked.Count == 0 ? "no listings" : $"read {ranked.Count} listing(s)")}; a look-only order buys nothing.");
                    return;
                }

                ThinkThen(HumanTiming.ScanListings(ranked.Count), Phase.ChooseAndStage, "scan-listings");
                return;
            }

            case Phase.ChooseAndStage:
            {
                if (CancelledNow()) { RecordNextLowest(); StopItem(StopReason.Cancelled, "Cancelled."); return; }
                if (boughtQty >= item!.Quantity) { RecordNextLowest(); StopItem(StopReason.QuantityMet, "Quantity met."); return; }

                var pick = PickListing();
                if (pick is null)
                {
                    RecordNextLowest();
                    var reason = acceptable.Count(l => !boughtListingIds.Contains(l.ListingId)) == 0
                        ? (rejected.Count > 0 ? StopReason.PriceExceeded : StopReason.NoListings)
                        : StopReason.Overshoot;
                    StopItem(reason, "No acceptable listing left to buy.");
                    return;
                }

                var chosen = pick.Value;
                var gil = GameState.GetGil();
                if (gil < chosen.StackCost)
                {
                    RecordNextLowest();
                    StopItem(StopReason.BudgetExceeded, $"Not enough gil ({gil:N0} on hand, need {chosen.StackCost:N0}).");
                    return;
                }
                if (order!.TotalGilBudget > 0 && order.TotalGilSpent + chosen.StackCost > order.TotalGilBudget)
                {
                    RecordNextLowest();
                    StopItem(StopReason.BudgetExceeded, "Order gil budget would be exceeded.");
                    return;
                }

                staged = chosen;
                stagedGil = gil;
                ThinkThen(HumanTiming.ReachForRow(), Phase.StageListing, "reach-for-listing");
                return;
            }

            case Phase.StageListing:
            {
                var diag = MarketBoardUi.BeginPurchase(staged);
                if (diag is not null)
                {
                    acceptable.Remove(staged);
                    if (!listingsRereadUsed)
                    {
                        // The cache moved under us: read it again rather than dropping one row at a time.
                        listingsRereadUsed = true;
                        Log?.Invoke($"Stage failed: {diag} Reading the listings again.");
                        rereadBefore = (acceptable.Count + rejected.Count + 1, acceptable.Count + 1);
                        listingCountSeen = -1;
                        listingCountChangedUtc = DateTime.UtcNow;
                        Goto(Phase.ListingsWait);
                        return;
                    }
                    Diag($"Stage failed again: {diag}");
                    Goto(Phase.ChooseAndStage);
                    return;
                }

                watcher.Arm(staged, stagedGil);
                confirmPrompt = lastDumpedPrompt = null;
                equipPrompt = equipTickSent = equipTicked = equipForce = false;
                Goto(Phase.ConfirmWait);
                return;
            }

            case Phase.ConfirmWait:
            {
                var yn = MarketBoardUi.GetYesNoState();
                if (yn.Visible)
                {
                    confirmPrompt = yn.PromptText;
                    DumpYesNo(yn.PromptText);
                    var kind = ConfirmPrompt.Classify(yn.PromptText, yn.CheckBoxShown, yn.CheckBoxText, yn.YesEnabled, LooksLikePurchasePrompt(yn.PromptText),
                        ConfirmPrompt.EquipPrompts(), ConfirmPrompt.EquipCheckBoxText());
                    if (yn.CheckBoxShown || kind == ConfirmPrompt.Kind.EquipCheckBox)
                        Diag($"Confirm prompt with a checkbox: \"{yn.PromptText}\" / \"{yn.CheckBoxText}\" (ticked={yn.CheckBoxChecked}, OK enabled={yn.YesEnabled}) -> {kind}");
                    if (kind == ConfirmPrompt.Kind.Purchase)
                    {
                        ThinkThen(HumanTiming.ReadConfirmPrompt() + HumanTiming.ReachForButton(), Phase.ConfirmYes, "read-prompt");
                    }
                    else if (kind == ConfirmPrompt.Kind.EquipCheckBox)
                    {
                        System.Threading.Interlocked.Increment(ref equipSeen);
                        // Same phase as a plain prompt (status texts unchanged); ConfirmYes ticks first.
                        equipPrompt = true;
                        ThinkThen(HumanTiming.ReadConfirmPrompt() + HumanTiming.ReachForButton(), Phase.ConfirmYes, "read-prompt");
                    }
                    else
                    {
                        MarketBoardUi.AnswerYesNo(false);
                        watcher.Disarm();
                        RecordNextLowest();
                        StopItem(StopReason.PromptMismatch, $"Unexpected confirm prompt: {yn.PromptText}");
                    }
                    return;
                }

                // confirmation disabled in the client -> the event resolves it
                if (watcher.Outcome != PurchaseOutcome.Pending || watcher.RequestObserved)
                {
                    Goto(Phase.ResultWait);
                    return;
                }
                if (Elapsed > ConfirmTimeout)
                {
                    watcher.Disarm();
                    RecordNextLowest();
                    // The game refuses a second unique item before any prompt.
                    if (ItemResolver.IsUnique(resolvedItemId) && Inventory.Held(resolvedItemId) > 0)
                    {
                        MarketBoardUi.ClearStagedPurchase();
                        StopItem(StopReason.UniqueHeld, "The game refused it: you can hold only one of this unique item.");
                        return;
                    }
                    StopItem(StopReason.Indeterminate, "Purchase confirm dialog never appeared.");
                }
                return;
            }

            case Phase.ConfirmYes:
            {
                var yn = MarketBoardUi.GetYesNoState();
                if (equipPrompt && !equipTicked && yn.Visible)
                {
                    // "You cannot currently equip this item": OK is greyed out until the checkbox is ticked.
                    if (yn.CheckBoxChecked && yn.YesEnabled)
                    {
                        equipTicked = true;
                        ThinkThen(HumanTiming.ReachForButton(), Phase.ConfirmYes, "read-prompt");
                        return;
                    }
                    if (!yn.CheckBoxChecked && !equipTickSent)
                    {
                        equipTickSent = MarketBoardUi.TickConfirmCheckBox();
                        return;
                    }
                    if (yn.CheckBoxChecked && equipTickSent && Elapsed > EquipForceAfter)
                    {
                        Diag($"Equip checkbox ticked but OK still greyed; enabling OK: {MarketBoardUi.DescribeYesNo()}");
                        equipTicked = equipForce = true;
                        ThinkThen(HumanTiming.ReachForButton(), Phase.ConfirmYes, "read-prompt");
                        return;
                    }
                    if (Elapsed > ConfirmTickTimeout)
                    {
                        Diag($"Equip checkbox didn't take: {MarketBoardUi.DescribeYesNo()}");
                        CancelOurConfirmPrompt();
                        watcher.Disarm();
                        MarketBoardUi.ClearStagedPurchase();
                        RecordNextLowest();
                        StopItem(StopReason.PromptMismatch, "Couldn't tick the game's \"can't equip\" checkbox.",
                            $"{result!.ItemName}: couldn't tick 'buy even though you can't equip it' (ticked={yn.CheckBoxChecked}, OK enabled={yn.YesEnabled}); cancelled the purchase.");
                    }
                    return;
                }
                if (yn.Visible)
                {
                    if (equipForce)
                        MarketBoardUi.ForceYesWithBoxTicked();
                    else
                        MarketBoardUi.AnswerYesNo(true);
                }
                if (equipTicked)
                {
                    watcher.RestartDeadline();
                    System.Threading.Interlocked.Increment(ref equipConfirms);
                    Log?.Invoke($"{result!.ItemName}: ticked 'buy even though you can't equip it' and confirmed "
                                + (equipForce ? "(OK stayed greyed after the tick; enabled it and pressed it)." : "(the tick enabled OK)."));
                }
                Goto(Phase.ResultWait);
                return;
            }

            case Phase.ResultWait:
            {
                // OK on the plain prompt can raise a second dialog, "You cannot currently equip this item",
                // whose OK is greyed out until its checkbox is ticked. Only that one is handled here.
                if (!equipPrompt && watcher.Outcome == PurchaseOutcome.Pending)
                {
                    var next = MarketBoardUi.GetYesNoState();
                    if (next.Visible && next.PromptText != confirmPrompt)
                    {
                        DumpYesNo(next.PromptText);
                        if (ConfirmPrompt.IsEquip(next.PromptText, next.CheckBoxShown, next.CheckBoxText,
                                ConfirmPrompt.EquipPrompts(), ConfirmPrompt.EquipCheckBoxText()))
                        {
                            confirmPrompt = next.PromptText;
                            equipPrompt = true;
                            System.Threading.Interlocked.Increment(ref equipSeen);
                            ThinkThen(HumanTiming.ReadConfirmPrompt() + HumanTiming.ReachForButton(), Phase.ConfirmYes, "read-prompt");
                            return;
                        }
                    }
                }
                watcher.Tick();
                switch (watcher.Outcome)
                {
                    case PurchaseOutcome.Pending:
                        return;

                    case PurchaseOutcome.Verified:
                    {
                        var qty = watcher.QuantityConfirmed > 0 ? watcher.QuantityConfirmed : staged.Quantity;
                        boughtQty += qty;
                        boughtListingIds.Add(staged.ListingId);
                        acceptable.Remove(staged);
                        result!.SeenListings?.RemoveAll(x => x.ListingId == staged.ListingId);
                        result!.PurchasedQuantity = boughtQty;
                        result.TotalGilSpent += watcher.GilSpent;
                        result.Purchases.Add(new PurchaseRecord
                        {
                            UnitPrice = staged.UnitPrice, Quantity = qty, Hq = staged.Hq,
                            TotalGil = watcher.GilSpent, RetainerId = staged.RetainerId.ToString(),
                        });
                        order!.TotalGilSpent += watcher.GilSpent;
                        purchaseVerified = true;
                        Log?.Invoke($"Bought {qty}x {result.ItemName} @ {staged.UnitPrice:N0} ({watcher.GilSpent:N0} gil).");
                        watcher.Disarm();
                        MarketBoardUi.DismissDialogs();
                        MarketBoardUi.ClearStagedPurchase();

                        // Only take the long "between purchases" pause if there is
                        // actually another listing to buy — otherwise finish promptly.
                        var moreToBuy = MoreToBuy(acceptable, boughtListingIds, item!, boughtQty);
                        ThinkThen(
                            moreToBuy
                                ? HumanTiming.AfterPurchaseSettle() + HumanTiming.BetweenPurchases()
                                : HumanTiming.AfterPurchaseSettle(),
                            Phase.ChooseAndStage,
                            moreToBuy ? "between-purchases" : "after-last-purchase");
                        return;
                    }

                    case PurchaseOutcome.Rejected:
                        watcher.Disarm(); MarketBoardUi.ClearStagedPurchase(); RecordNextLowest();
                        StopItem(StopReason.PriceExceeded, "Server rejected the purchase. " + watcher.Message);
                        return;

                    case PurchaseOutcome.Conflicted:
                        watcher.Disarm(); MarketBoardUi.ClearStagedPurchase(); RecordNextLowest();
                        StopItem(StopReason.PromptMismatch, watcher.Message);
                        return;

                    default:
                        CancelOurConfirmPrompt();
                        watcher.Disarm(); MarketBoardUi.ClearStagedPurchase(); RecordNextLowest();
                        StopItem(StopReason.Indeterminate, watcher.Message);
                        return;
                }
            }
        }
    }

    // ---- helpers -------------------------------------------------------

    private TimeSpan Elapsed => DateTime.UtcNow - phaseEnteredUtc;

    /// <summary>
    /// The Market Board window is open, a real board object is right next to us,
    /// and we're not in combat — so the runner can go straight to a search
    /// without re-interacting. An open board sets Occupied* condition flags that
    /// <see cref="GameState.GetBlockReason"/> would otherwise treat as a block.
    /// </summary>
    private static bool BoardReadyForNextSearch()
        => !GameState.InCombat
           && MarketBoardUi.IsBoardOpen()
           && MarketBoardLocator.FindNearest(MarketBoardLocator.InteractDistance + 1.5f) is not null;

    private void Goto(Phase next)
    {
        if (next != phase)
        {
            if (recorder.IsRecording)
                recorder.RunnerEvent("phase", new() { ["from"] = phase.ToString(), ["to"] = next.ToString() });
            Plugin.Log.Information($"[Emptor] phase {phase} -> {next}  ({(long)Elapsed.TotalMilliseconds}ms in {phase})");
        }
        TimeSteps(next);
        phase = next;
        phaseEnteredUtc = DateTime.UtcNow;
        heartbeatUtc = DateTime.UtcNow;
    }

    private DateTime heartbeatUtc;

    /// <summary>Search and purchase timings for the estimate: a search runs from PrepSearch to the listings read, a purchase from one ChooseAndStage to the next.</summary>
    private void TimeSteps(Phase next)
    {
        var now = DateTime.UtcNow;
        if (next == Phase.PrepSearch && searchStartUtc == default)
            searchStartUtc = now;
        if (next != Phase.ChooseAndStage)
            return;
        if (searchStartUtc != default)
            LearnedTimings.Record(TimingLearner.PerItemSearch, now - searchStartUtc);
        searchStartUtc = default;
        if (purchaseVerified && purchaseStartUtc != default)
            LearnedTimings.Record(TimingLearner.PerPurchase, now - purchaseStartUtc);
        purchaseVerified = false;
        purchaseStartUtc = now;
    }

    /// <summary>"the Ul'dah Market Board", "The Crystarium Market Board" (no "the The").</summary>
    public static string BoardName(string city)
        => city.StartsWith("The ", StringComparison.Ordinal) ? $"{city} Market Board" : $"the {city} Market Board";

    /// <summary>A search or purchase timing never spans two items or two orders (a read-only order would leave one running).</summary>
    private void ResetStepTimers()
    {
        searchStartUtc = default;
        purchaseStartUtc = default;
        purchaseVerified = false;
    }

    /// <summary>Teleport-only and aethernet-only trips to a board teach those steps; mixed ones teach nothing.</summary>
    private string? BoardTravelKind(MarketCity? city)
    {
        if (chosenBoard is null || city is null || chosenBoard.Option.Key != city.Key)
            return null;
        var o = chosenBoard.Option;
        var here = GameState.TerritoryId == o.AetheryteTerritory || GameState.TerritoryId == o.BoardTerritory;
        if (here)
            return o.NeedsAethernet && GameState.TerritoryId != o.BoardTerritory ? TimingLearner.Aethernet : null;
        return o.NeedsAethernet ? null : TimingLearner.Teleport;
    }

    private void LearnBoardTravel()
    {
        if (boardTravelKind is not null && boardTravelStartUtc != default)
            LearnedTimings.Record(boardTravelKind, DateTime.UtcNow - boardTravelStartUtc);
        boardTravelKind = null;
        boardTravelStartUtc = default;
    }

    /// <summary>Once per order: the cheapest board from here, logged with why.</summary>
    private void ChooseBoard()
    {
        if (boardChosen)
            return;
        boardChosen = true;
        chosenBoard = BoardPicker.Pick(order!.Request.MoreHopsAfter, LearnedTimings.Current());
        if (chosenBoard is null)
        {
            Diag("TravelToBoard: no attuned city board could be priced -> \"/li mb\"");
            return;
        }
        order.BoardNote = chosenBoard.Reason + ".";
        Log?.Invoke(order.BoardNote);
    }

    /// <summary>
    /// Before a world hop in Gridania, Limsa Lominsa or Ul'dah but out of Lifestream's
    /// walking range of the world-change aetheryte: walk to the nearest spot and take
    /// the free aethernet there, so Lifestream doesn't pay for a teleport.
    /// </summary>
    /// <summary>
    /// Every world hop first walks (or rides the aethernet) to this city's World Visit aetheryte: Lifestream only
    /// leaves from one within its reach, and otherwise teleports to its gateway setting (Ul'dah) first.
    /// </summary>
    public static bool UsesGatewayDetour(BuyRequest request) => HopsWorld(request);

    /// <summary>The order changes world before buying: a world is named and the caller didn't place the character itself.</summary>
    public static bool HopsWorld(BuyRequest request) => !request.SkipTravel && !string.IsNullOrWhiteSpace(request.World);

    /// <summary>The reply's failureReason: only for a failed order that hops world and never arrived.</summary>
    public static TravelFailure? FailureReasonFor(OrderState state, bool hopsWorld, bool arrived, TravelFailure? kind)
        => state == OrderState.Failed && hopsWorld && !arrived ? kind ?? TravelFailure.TravelFailed : null;

    private Phase AfterTravel => order!.Request.TravelOnly ? Phase.ItemNext : Phase.ItemBegin;

    private void FailTravel(TravelFailure why, string message, string? reply = null)
    {
        travelFailure = why;
        FailOrder(message, reply);
    }

    /// <summary>Give up on a zone's map: it isn't coming (nothing being built for a while), or the build takes too long.</summary>
    public static bool MapWaitOver(TimeSpan waited, TimeSpan sinceBuilding)
        => waited > LongBuildTimeout || (waited > NavmeshBuildTimeout && sinceBuilding > NavmeshBuildTimeout);

    private bool StartGatewayDetour()
    {
        var step = BoardChooser.GatewayDetour(GameState.PlayerPosition(), Aetherytes.InTerritory(GameState.TerritoryId));
        if (step is null)
            return false;
        if (!Plugin.Instance.Configuration.UseNavigation || !Navigation.Available || !Navigation.IsReady())
        {
            Diag($"Gateway: {step.WalkTo.Name} is the way to a world-change aetheryte, but navigation is unavailable; Lifestream will teleport.");
            return false;
        }
        // With no height the map search picks a standing spot on the wrong level, out of Lifestream's range.
        var target = Aetherytes.GatewayWalkTarget(step.WalkTo, out var live);
        if (live is not null && Vector3.Distance(target, step.WalkTo.Position) > 1f)
            Diag($"Gateway: {step.WalkTo.Name} is at ({target.X:0},{target.Y:0},{target.Z:0}), {Vector3.Distance(target, step.WalkTo.Position):0}y from its map position");
        step = step with { WalkTo = step.WalkTo with { Position = target } };
        gatewayStep = step;
        gatewayRewalked = false;
        walker.Diag = Diag;
        walker.Log = m => Log?.Invoke(m);
        walker.StartGateway(step);
        Diag($"Gateway: walking to {step.WalkTo.Name} ({Vector3.Distance(GameState.PlayerPosition(), step.WalkTo.Position):0}y)"
             + (step.AethernetTo == 0 ? "" : $" for the aethernet to {Aetherytes.NameOf(step.AethernetTo)}"));
        Log?.Invoke(step.AethernetTo == 0
            ? $"Walking to {step.WalkTo.Name} for the world hop."
            : $"Taking the aethernet to {Aetherytes.NameOf(step.AethernetTo)} for the world hop (free).");
        Goto(Phase.GatewayWalk);
        return true;
    }

    private static string ShardDistance(Vector3 me, Vector3 shard, string name)
        => $"{name} is {ReturnPlanner.Flat(me, shard):0.0}y away on the flat, {Vector3.Distance(me, shard):0.0}y in 3D";

    /// <summary>Log to both the Dalamud log (persisted) and the config-window log.</summary>
    private void Diag(string msg)
    {
        Plugin.Log.Information($"[Emptor] {msg}");
        EmptorLog.Diag(msg);
        LogWindow?.Invoke(msg);
    }

    /// <summary>Once every ~4s inside a polling phase, so a stall leaves a trail.</summary>
    private void Heartbeat(string msg)
    {
        if (DateTime.UtcNow - heartbeatUtc < TimeSpan.FromSeconds(4))
            return;
        heartbeatUtc = DateTime.UtcNow;
        Plugin.Log.Information($"[Emptor] {phase} +{(long)Elapsed.TotalSeconds}s  {msg}");
    }

    /// <summary>Everything relevant to a travel / board-locate decision, one line.</summary>
    private static string Snap()
    {
        var p = GameState.PlayerPosition();
        var near = MarketBoardLocator.FindNearest(999f);
        var nearStr = near is null
            ? "none<=999y"
            : $"\"{near.Name.TextValue}\"@{MarketBoardLocator.DistanceTo(near) ?? -1f:0}y";
        var cfg = Plugin.Instance.Configuration;
        return $"terr={GameState.TerritoryId} pos=({p.X:0},{p.Y:0},{p.Z:0}) mounted={PlayerActions.IsMounted} "
             + $"between={GameState.IsBetweenAreas} boardOpen={MarketBoardUi.IsBoardOpen()} "
             + $"ls[avail={Lifestream.Available} busy={Lifestream.IsBusy()}] "
             + $"nav[avail={Navigation.Available} ready={Navigation.IsReady()} running={Navigation.IsRunning()}] "
             + $"cfg[useNav={cfg.UseNavigation} useLi={cfg.UseLifestreamTravel}] nearestBoard={nearStr}";
    }

    // ---- teleport retry -----------------------------------------------

    /// <summary>Start a fresh retry budget for one travel leg (city, world, or return-home).</summary>
    private void BeginTravelRetries()
    {
        travelAttempt = 0;
        travelRetryAtUtc = default;
        travelBlockNoticeShown = false;
        travelDeadlineUtc = DateTime.UtcNow
            + TimeSpan.FromSeconds(Math.Max(0, Plugin.Instance.Configuration.TravelRetrySeconds));
    }

    /// <summary>
    /// In a "fire the travel command" phase: returns true when the caller may
    /// dispatch now. Returns false while backing off from a retry or waiting out
    /// a teleport-blocking condition (combat, occupied, …). Sets
    /// <paramref name="hardBlock"/> when the budget is spent and the caller
    /// should fail.
    /// </summary>
    private bool TravelCanFire(out bool hardBlock, out string blockReason)
    {
        hardBlock = false;
        blockReason = string.Empty;

        if (travelRetryAtUtc != default && DateTime.UtcNow < travelRetryAtUtc)
            return false;

        var block = GameState.GetTeleportBlock();
        if (block is null)
        {
            travelBlockNoticeShown = false;
            return true;
        }

        blockReason = block;
        if (travelAttempt > 0 && DateTime.UtcNow >= travelDeadlineUtc)
        {
            hardBlock = true;
            return false;
        }

        if (!travelBlockNoticeShown)
        {
            travelBlockNoticeShown = true;
            Plugin.ChatGui.Print($"[Emptor] Can't teleport while {LogText.Readable(block)} — waiting…");
            Log?.Invoke($"Travel waits: {LogText.Readable(block)}.");
        }
        return false;
    }

    /// <summary>
    /// In a travel "wait" phase, once an attempt is judged to have failed:
    /// announces + schedules a 5s retry and returns true, or returns false when
    /// the retry budget is spent (caller fails terminally).
    /// </summary>
    private bool TravelRetryOrGiveUp(string reason)
    {
        if (DateTime.UtcNow >= travelDeadlineUtc)
            return false;

        var secs = (int)TravelRetryDelay.TotalSeconds;
        Plugin.ChatGui.Print($"[Emptor] Teleport failed ({reason}) — retrying in {secs}s…");
        Log?.Invoke($"Travel attempt {travelAttempt} failed ({reason}); retrying in {secs}s.");
        travelRetryAtUtc = DateTime.UtcNow + TravelRetryDelay;
        return true;
    }

    private void ThinkThen(TimeSpan delay, Phase next, string reason)
    {
        thinkStartUtc = DateTime.UtcNow;
        thinkUntil = thinkStartUtc + delay;
        thinkTotalMs = delay.TotalMilliseconds;
        thinkReason = reason;
        thinkNext = next;
        if (next == Phase.InteractBoard)
            openStartUtc = thinkStartUtc;
        if (recorder.IsRecording)
            recorder.RunnerEvent("think", new() { ["reason"] = reason, ["ms"] = (long)delay.TotalMilliseconds, ["then"] = next.ToString() });
        Goto(Phase.Think);
    }

    private CandidateListing? PickListing() => PickFrom(acceptable, boughtListingIds, item!, boughtQty);

    /// <summary>After a purchase: another listing will be bought for this item (the quantity isn't met and one fits).</summary>
    public static bool MoreToBuy(IEnumerable<CandidateListing> acceptable, IReadOnlySet<ulong> boughtIds, BuyRequestItem item, int boughtQty)
        => boughtQty < item.Quantity && PickFrom(acceptable, boughtIds, item, boughtQty) is not null;

    /// <summary>The next listing to buy: cheapest first, honouring the overshoot policy.</summary>
    public static CandidateListing? PickFrom(IEnumerable<CandidateListing> acceptable, IReadOnlySet<ulong> boughtListingIds, BuyRequestItem item, int boughtQty)
    {
        var remaining = item.Quantity - boughtQty;
        foreach (var l in acceptable.OrderBy(x => x.UnitPrice).ThenBy(x => x.Quantity))
        {
            if (boughtListingIds.Contains(l.ListingId))
                continue;
            switch (item.Overshoot)
            {
                case OvershootPolicy.Allow:
                    return l;
                case OvershootPolicy.Skip:
                    if (l.Quantity <= remaining) return l;
                    continue;
                case OvershootPolicy.Limit:
                    if (OvershootRules.LimitAllows(l.Quantity, remaining, item.Quantity, item.OvershootLimitPercent)) return l;
                    continue;
            }
        }
        return null;
    }

    private void RecordNextLowest()
    {
        var pool = acceptable.Where(l => !boughtListingIds.Contains(l.ListingId)).ToList();
        CandidateListing? next = pool.Count > 0
            ? pool.OrderBy(l => l.UnitPrice).First()
            : (rejected.Count > 0 ? rejected.OrderBy(l => l.UnitPrice).First() : (CandidateListing?)null);
        if (next is { } n)
        {
            result!.NextLowestUnitPrice = n.UnitPrice;
            result.NextLowestQuantity = n.Quantity;
            result.NextLowestHq = n.Hq;
            result.ListingsExhausted = false;
        }
        else
        {
            result!.ListingsExhausted = true;
        }
    }

    private static readonly HashSet<StopReason> RetryableStopReasons = new()
    {
        StopReason.SearchFailed,
        StopReason.PromptMismatch,
        StopReason.Indeterminate,
        StopReason.OpenFailed,
    };

    /// <param name="logLine">The log line instead of "item: reason - message"; the order's reply is unchanged.</param>
    private void StopItem(StopReason reason, string message, string? logLine = null)
    {
        ResetStepTimers();
        result!.StoppedReason = reason;
        Plugin.Log.Information($"[Emptor] STOP item {itemIndex + 1}/{order!.Request.Items.Count} \"{result.ItemName}\": {reason} — {message} (bought {boughtQty}/{item?.Quantity})");
        Log?.Invoke(logLine ?? $"{result.ItemName}: {LogText.StateAndReason(reason.ToString(), message)}");

        if (!purchaseRetried && !CancelledNow() && RetryableStopReasons.Contains(reason))
        {
            purchaseRetried = true;
            retypeCount = 0;
            Plugin.Log.Information($"[Emptor] Retrying \"{result.ItemName}\" once after {reason}.");
            Log?.Invoke($"{result.ItemName}: retrying after {LogText.Readable(reason.ToString())}.");
            MarketBoardUi.DismissDialogs();
            MarketBoardUi.HideBoard();
            ThinkThen(HumanTiming.AfterFailedPurchase(), Phase.ItemBegin, "retry-purchase");
            return;
        }

        var more = itemIndex + 1 < order.Request.Items.Count && !CancelledNow();
        if (more)
        {
            // Close the board so the next item starts from a clean state — an
            // open board keeps the character "occupied in event", which the
            // block check would otherwise read as stuck.
            MarketBoardUi.DismissDialogs();
            MarketBoardUi.HideBoard();
            ThinkThen(HumanTiming.BetweenItems(), Phase.ItemNext, "between-items");
        }
        else
            Goto(Phase.ItemNext);
    }

    /// <param name="reply">The IPC reply text when it must differ from <paramref name="message"/> (frozen v0.2.14.0 wording).</param>
    private void FinishOrder(OrderState state, string message, string? reply = null)
    {
        ResetStepTimers();
        order!.State = state;
        order.FailureReason = FailureReasonFor(state, HopsWorld(order.Request), worldTravelDone, travelFailure);
        order.Message = reply ?? message;
        order.Shown = message;
        order.FinishedUtc = DateTime.UtcNow;
        Cleanup();
        var done = order;
        order = null;
        phase = Phase.Idle;

        var summary = OrderSummary.Items(done);
        if (recorder.IsRecording)
            recorder.RunnerEvent("order-finish", new()
            {
                ["orderId"] = done.OrderId, ["state"] = state.ToString(), ["gilSpent"] = done.TotalGilSpent,
                ["world"] = Worlds.CurrentWorld()?.Name, ["board"] = done.BoardNote ?? done.Request.City,
                ["items"] = summary.Select(s => s.ToCapture()).ToList(),
            });
        EmptorLog.Summary(OrderSummary.Line(done, Worlds.CurrentWorld()?.Name, summary));
        if (startedCaptureForThisOrder && recorder.IsRecording)
            Log?.Invoke(recorder.Stop());
        startedCaptureForThisOrder = false;

        Plugin.Log.Information($"[Emptor] ORDER {done.OrderId} {state} — {message} (spent {done.TotalGilSpent:N0} gil over {done.Items.Count} item(s))");
        Log?.Invoke($"Order {done.OrderId}: {LogText.StateAndReason(state.ToString(), message)}");
        OrderFinished?.Invoke(done);
    }

    private void FailOrder(string message, string? reply = null) => FinishOrder(OrderState.Failed, message, reply);

    /// <summary>Why an order didn't visit a congested world.</summary>
    public static string CongestedText(string world, bool recent)
        => recent
            ? $"{world} turned visitors away for congestion in the last {(int)WorldCongestion.Remember.TotalMinutes} min; not trying again yet."
            : $"{world} is congested and isn't taking visitors right now.";

    private void Cleanup()
    {
        watcher.Disarm();
        Navigation.Stop();
        if (lifestreamTravelActive && Lifestream.IsBusy())
            Lifestream.Abort();
        lifestreamTravelActive = false;
        MarketBoardUi.DismissDialogs();
        MarketBoardUi.ClearStagedPurchase();
        SearchInput.RestorePartialMatch();
        if (Plugin.Instance.Configuration.HideBoardWhenFinished)
            MarketBoardUi.HideBoard();
    }

    /// <summary>
    /// No answer to our purchase: if the confirm dialog we saw is still up (OK never took), press Cancel
    /// so nothing is left on screen. Only that dialog; any other is left alone.
    /// </summary>
    private void CancelOurConfirmPrompt()
    {
        var yn = MarketBoardUi.GetYesNoState();
        if (!yn.Visible || confirmPrompt is null || yn.PromptText != confirmPrompt)
            return;
        MarketBoardUi.AnswerYesNo(false);
        var still = MarketBoardUi.GetYesNoState();
        if (still.Visible && still.PromptText == confirmPrompt)
            MarketBoardUi.CloseYesNo();
        Diag($"Purchase confirm left open (ticked={yn.CheckBoxChecked}, OK enabled={yn.YesEnabled}): cancelled it{(still.Visible ? " and closed the window" : "")}.");
    }

    /// <summary>One DIAG line per dialog: what the game is actually showing.</summary>
    private void DumpYesNo(string prompt)
    {
        if (prompt == lastDumpedPrompt)
            return;
        lastDumpedPrompt = prompt;
        Diag($"Purchase dialog: {MarketBoardUi.DescribeYesNo()}");
    }

    private static bool LooksLikePurchasePrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return text.Contains("purchase", StringComparison.OrdinalIgnoreCase)
               || (text.Contains("buy", StringComparison.OrdinalIgnoreCase) && text.Contains("gil", StringComparison.OrdinalIgnoreCase));
    }
}
