# Emptor

A Dalamud plugin that buys a shopping list off the FFXIV market board. For each
entry `(item, quantity, max unit price, quality)` it buys the cheapest acceptable
listings until the requested quantity is met, the price ceiling is hit, or
listings run out. Targets vanilla (retail) FFXIV.

- **In game** — `/emptor` opens a window with an editable shopping-list table
  and a **Start** button. The status panel narrates every step.
- **Shopping trips** — paste a list (Teamcraft, Artisan, or plain text) into the
  **Trip** tab (`/emptor trip`) and Emptor plans the cheapest set of worlds to buy
  it on, travels to each with Lifestream, buys, and goes back where you started.
  See [Shopping trips](#shopping-trips).
- **From another plugin** — a Dalamud IPC API (see below).

Current version: **0.3.0.0** (IPC API version 6). Travel needs
[Lifestream](https://github.com/NightmareXIV/Lifestream); walking to a nearby
board needs [vnavmesh](https://github.com/awgil/ffxiv_navmesh). Without them
Emptor only buys at a board you're already standing at.

Developed openly. Issues and PRs welcome.

## Install

Add this custom repository in **Dalamud Settings → Experimental → Custom Plugin
Repositories**:

```
https://raw.githubusercontent.com/Evernow/DalamudPlugins/main/pluginmaster.json
```

Then install **Emptor** from `/xlplugins`.

## Build from source

```
dotnet build -c Debug
```

Debug builds copy themselves to `%AppData%\XIVLauncher\devPlugins\Emptor\`; in
game, Dalamud Settings → Experimental → rescan dev plugins, then enable **Emptor**.
Needs the .NET 10 SDK and the XIVLauncher/Dalamud dev libraries at
`%AppData%\XIVLauncher\addon\Hooks\dev`.

Releases: publish a GitHub Release (tag `vX.Y.Z`). CI
([`.github/workflows/build.yml`](.github/workflows/build.yml)) builds it and
attaches `Emptor.zip` + `Emptor.json`; the
[DalamudPlugins](https://github.com/Evernow/DalamudPlugins) repo's sync job then
picks up the new version.

## How buying works

Per shopping-list item the runner:

1. Dismounts, finds a real **Market Board** object and interacts with it. If none
   is in range it will, when travel is allowed:
   - walk to one within ~60 y with **vnavmesh**. The board walker checks the
     route really reaches the board, watches progress along it, and when the
     walk stalls it rebuilds vnavmesh's map, jumps, and re-plans before giving
     up; and/or
   - use **Lifestream** to travel to a board — `/li mb` (Ul'dah) by default, or a
     specific city's board when the request pins one (see `city` below),
   then interact. It never opens the board UI "cold" — if it still can't reach a
   real board the order stops (`NoBoardInZone` / `TravelFailed`). With
   `skipTravel: true` it skips all of that and only uses a board it is already
   standing at (`OpenFailed` otherwise).
2. Focuses the search box and types the item name with real keystrokes, then
   presses Enter. (Nothing else triggers the client's search.)
3. Clicks the item in the results to open its listings.
4. Reads the listings, filters by quality and price ceiling, sorts cheapest
   first.
5. Buys whole listings cheapest-first (the market board sells whole stacks),
   confirming the "Purchase for X gil?" dialog, until the quantity is met.
   - **Gear your current job can't wear**: the game asks a second time ("You
     cannot currently equip this item") and greys out OK until you tick
     "Purchase despite being unable to equip". Emptor ticks it and confirms.
   - **Unique items**: if you already hold one (bags, armoury chest or
     equipped; the chocobo saddlebags don't count), the item stops with
     `UniqueHeld` instead of trying; a purchase the game refuses as unique stops
     it the same way.
   - A purchase dialog Emptor can't answer is cancelled and closed, never left
     open.
6. Records what it bought, the total gil, and the next-cheapest listing it did
   **not** buy.

Every step has a human-variable delay. Typing uses a per-keystroke model
calibrated to the Dhakal et al. 2018 typing study (log-normal inter-key
intervals, bigram effects, initiation latency). See `Buying/HumanTiming.cs` and
`Buying/TypingModel.cs`.

### Overshoot

If you need 20 and the cheapest listing is a stack of 50:

- **Buy anyway** (default) — takes it, ends at 50.
- **Skip big stacks** — only takes listings that fit the remaining need.
- **Limit %** — takes an overshooting stack only if it exceeds the remaining need
  by no more than the configured percentage of the requested quantity. (Before
  v0.3 this check let almost any stack through; it now does what it says.)

## Shopping trips

The **Trip** tab turns a shopping list into a route across worlds.

1. **Paste a list.** Accepted: Teamcraft "copy as text" and import links,
   Artisan list exports, CSV with an `item,quantity` header, and plain lines such
   as `3x Iron Ore`, `Iron Ore x3`, `Iron Ore 3`, `Iron Ore: 3`, `5057 3` (ids
   work too). HQ markers (`HQ`, `(HQ)`, the game's HQ glyph) and progress counts
   like `3/10` are understood. Teamcraft sections for crafted items ("Final
   items", "Pre crafts") are left out by default; the preview lets you switch any
   section back on. Ambiguous names show candidates to pick from. Lists can be
   saved and reloaded, and the **Buy** tab's list can be pulled in.
2. **Plan.** Emptor fetches per-listing data from Universalis for every world in
   your travel regions, subtracts what's already in your bags, and picks worlds
   with a greedy search plus swap/drop improvement. The cost of a plan is the gil
   for the stacks it would buy (including the 5% market tax), plus a penalty for
   stale listings, plus a fixed cost per hop:

   | Preset | Hop, same region | Hop, other region |
   |---|---|---|
   | Cheapest | 200 | 2,000 |
   | Balanced (default) | 500 | 8,000 |
   | Fewest stops | 5,000 | 30,000 |
   | Stay here | — | current world only |

   Hop cost is per **region**, not per data centre: since all of a region can be
   world-visited, hopping to another DC in your region counts as a plain world
   hop and costs the same as one within your DC. The Settings call these
   **Route style**, **Gil a hop in your region must save** and **Gil a hop to
   another region must save**.

   On each world Emptor uses the **cheapest board** to reach: it prices the
   teleports to the attuned city boards from where you stand, and remembers
   that Lifestream changes worlds only at Gridania, Limsa Lominsa or Ul'dah.
   Pin a city with **Travel to** if you'd rather always use one.

   There's no fixed number of stops: every extra world has to pay for itself,
   so a long list naturally earns more stops than a short one (a hidden safety
   cap of 15 stops a runaway route). To bound the trip instead, set **Max trip
   time** (Settings or the Trip tab; off by default). Worlds that would push the
   estimated trip (travel, boards, searches, purchases and the way back) past it
   are left out, and the plan says so.
3. **Estimate.** **Estimate & plan trip** shows a cost estimate before anything
   moves: items, market tax, expected total, a high figure in case stale
   listings have been bought out (stale stacks priced at the price tolerance
   above), what buying it all where you stand would cost, gil left afterwards,
   hops (in your region, to another region), searches and purchases, bag
   slots, a rough time for the whole trip including the way back, and how it
   will get back (with the teleport gil). The times start from measured
   defaults and learn from your own trips.
4. **Review.** The plan lists each stop, what to buy there, expected gil, the
   savings against buying everything where you stand, a confidence marker for
   stale data, items that can't be bought within your limits, and bag slots
   needed. Copy it as text or as a Teamcraft link if you'd rather shop by hand.
5. **Run.** Run the whole trip or one stop. While it runs, the tab shows the
   time left and an ETA. After each stop Emptor reconciles what it actually
   bought and re-plans the remainder if listings moved (**Re-plans when listings
   are gone**, default 2). Pause, resume and cancel at any point. When it's done
   it travels to the **end location** and prints a receipt in chat.
6. **Still missing.** Anything the trip couldn't get is listed in a **Still
   missing** box with the reason (for example, the cheapest listing a board
   showed was over your limit, and where). **Plan a trip for the missing items**
   starts a new plan for just those.

**End location** (Settings → **When a trip ends**): where you started
(default), stay where you finished, home world, your house, your FC house, or
your apartment — the last three through Lifestream (`/li home`, `/li fc`,
`/li apartment`).

Going back to where you started works from cities and fields, housing wards,
houses, apartments, inn rooms, the Firmament and the Island Sanctuary: Emptor
records the spot when the trip begins, travels back to that world and zone, and
walks the last stretch (**Walk back to the exact spot, up to** 120 yalms by
default; 0 = don't). A trip can't start where the game doesn't allow
teleporting out (duties, Eureka, PvP…). If the way back fails, **If it can't get
back there** decides: stay where it finished (default), or cast Return to your
home point.

**Travel regions** (Settings): only your home region by default. Tick other
regions to let plans cross into them. The game's own rules still apply: since
1 December 2026 NA ↔ EU travel is open and everyone can visit Oceania; Japan can
visit Oceania; Oceania stays in Oceania. Individual worlds can be excluded.
These settings are for trips only: the v5 calls (`SubmitOrder`'s `world`,
`GetReachableWorlds`, the `reachable` price scope) keep the v5 rule of your home
region plus Materia.

## IPC API

Prefix `Emptor.`. All payloads are JSON strings. Job-based: submit, then poll.

| Gate | Signature | Purpose |
|---|---|---|
| `Emptor.ApiVersion` | `Func<int>` | currently `8` |
| `Emptor.IsBusy` | `Func<bool>` | an order or a trip is running |
| `Emptor.GetCities` | `Func<string>` | JSON array of `{key, display, route}` — valid `city` values |
| `Emptor.GetReachableWorlds` | `Func<string>` | JSON: home/current world, region, and every DC + world the character can travel to |
| `Emptor.SubmitOrder` | `Func<string,string>` | request JSON → order JSON (queued) |
| `Emptor.SubmitTravel` | `Func<string,string>` | `{"world": "…"}` → order JSON: a world hop with no items (see [Travel only](#travel-only)) |
| `Emptor.GetOrder` | `Func<string,string>` | orderId → order JSON (live) |
| `Emptor.CancelOrder` | `Func<string,bool>` | request stop |
| `Emptor.OrderCompleted` | `Action<string>` | fires with the orderId on a terminal state |
| `Emptor.LookupPrices` | `Func<string,string>` | Universalis price lookup — no Market Board needed (see [Prices](#prices)) |
| `Emptor.GetCheapestPerWorld` | `Func<string,string>` | each world's cheapest listings of one item across a region (see [Cheapest listings per world](#cheapest-listings-per-world)) |
| `Emptor.ParseList` | `Func<string,string>` | pasted list text (or `{"text": "…"}`) → parsed items, sections, unresolved lines |
| `Emptor.PlanTrip` | `Func<string,string>` | trip request JSON → plan JSON, or `{"state":"pending"}` while prices load (call again) |
| `Emptor.EstimateTrip` | `Func<string,string>` | same input as `PlanTrip` (or `{"planId": "…"}`) → just the cost and time estimate; nothing is bought |
| `Emptor.SubmitTrip` | `Func<string,string>` | `{"planId": "…", "onlyLeg": n?}` or a full trip request → trip JSON |
| `Emptor.GetTrip` | `Func<string,string>` | tripId → trip JSON (live) |
| `Emptor.PauseTrip` / `ResumeTrip` / `CancelTrip` | `Func<string,bool>` | control a trip |
| `Emptor.TripCompleted` | `Action<string>` | fires with the tripId on a terminal state |

See [Trip API](#trip-api) for the trip payloads.

**Coming from v5 (v0.2.14.0)?** The v5 calls keep their request and reply
shapes and texts. `ApiVersion` now returns `6`, `IsBusy` is also `true` while a
trip runs, and orders get the buying fixes above: the board walker, the
corrected `limit` overshoot, unique items (`UniqueHeld`), the "can't equip"
tick, and closing a purchase dialog Emptor can't answer.

**v7** adds `Emptor.GetCheapestPerWorld`; nothing else changed.

**v8**: an order's `world` hop first walks (or takes the aethernet) to the nearest
World Visit aetheryte in the city you're in, as trips do, instead of Lifestream
teleporting to Ul'dah. Order replies add `failureReason`, `Emptor.SubmitTravel`
changes world without buying, and `GetCheapestPerWorld` adds
`visitorsRefusedUntilUnixMs`. Nothing else changed.

### Request

```json
{
  "clientRequestId": "optional",
  "totalGilBudget": 5000000,
  "skipTravel": false,
  "city": "kugane",
  "world": "Gilgamesh",
  "returnToHomeWorld": false,
  "items": [{
    "itemId": 44096,
    "itemName": "Grade 8 Tincture of Strength",
    "maxUnitPrice": 90000,
    "quantity": 20,
    "quality": "either",
    "overshoot": "allow",
    "overshootLimitPercent": 25
  }]
}
```

- Give `itemId` **or** `itemName` (exact, case-insensitive). `itemId` wins.
- `quality`: `"either"` (default) | `"nq"` | `"hq"`.
- `overshoot`: `"allow"` (default) | `"skip"` | `"limit"`.
- `quantity: 0` → **discovery only**: no purchases, but the result reports the
  full ranked listing set in `availableListings` plus `nextLowest*`.
- `skipTravel` omitted / `false` (default) → Emptor gets itself to a board:
  vnavmesh walk for one nearby, else Lifestream travel. Choosing the world / data
  centre is still the caller's job.
- `skipTravel: true` → the caller has already put the character at a Market Board.
  Emptor won't pathfind or travel — it interacts with a board already in range
  and stops with `OpenFailed` otherwise.
- `city` (optional) → pin travel to one city's Market Board instead of the `/li mb`
  default (Ul'dah). Accepts the key or the display name (case-insensitive), e.g.
  `"kugane"` or `"Kugane"`. Market Board listings are world-wide identical, so this
  only chooses **where Emptor travels** — a board already in reach is used as-is,
  and it is ignored when `skipTravel` is set. Valid values:

  | `city` key | Board | How Emptor travels there |
  |---|---|---|
  | `uldah` (default) | Ul'dah — Sapphire Avenue Exchange | Lifestream `/li mb` |
  | `limsa` | Limsa Lominsa | teleport to Limsa Lominsa Lower Decks, walk |
  | `gridania` | Old Gridania | teleport to New Gridania → aethernet to Leatherworkers' Guild & Shaded Bower |
  | `ishgard` | Foundation | teleport to Foundation → aethernet to The Jeweled Crozier |
  | `kugane` | Kugane | teleport to Kugane → aethernet to Kogane Dori Markets |
  | `crystarium` | The Crystarium | teleport to The Crystarium → aethernet to Musica Universalis Markets |
  | `sharlayan` | Old Sharlayan | teleport to Old Sharlayan, walk |
  | `tuliyollal` | Tuliyollal | teleport to Tuliyollal → aethernet to Bayside Bevy Marketplace |

  `Emptor.GetCities` returns this list as JSON: `[{ "key": "kugane", "display":
  "Kugane", "route": "AethernetHop" }, …]` where `route` is `LiMarketBoard`,
  `Teleport`, or `AethernetHop`.
- `world` (optional) → travel to this world first (name or numeric id). Must be a
  world the character can reach — every data centre in the character's **home**
  region, plus **Materia** (a Materia character can only reach Materia). Anything
  else is rejected at submit time. Requires Lifestream; ignored when `skipTravel`
  is set. `Emptor.GetReachableWorlds` lists exactly what's allowed. (Trips can go
  further: see **Travel regions** above.)
- `returnToHomeWorld` (optional, default `false`) → after a `world` hop, travel
  back to the home world once the order finishes.

If a teleport is cancelled (combat, movement, …) Emptor announces it in chat and
keeps retrying every 5 s for `TravelRetrySeconds` (default 30) before it gives up
with `TravelFailed`.

The three stop conditions a caller usually cares about map directly onto the
request: **max count** = `quantity`, **max total gil** = `totalGilBudget`, **max
price each** = `maxUnitPrice`. The result's `stoppedReason` says which one
triggered, and `nextLowestUnitPrice` is what the next unit would have cost.

### Order result

```json
{
  "orderId": "…",
  "state": "queued|running|completed|cancelled|rejected|failed",
  "message": "…",
  "city": "kugane",
  "world": "Gilgamesh",
  "totalGilSpent": 1750000,
  "items": [{
    "itemId": 44096,
    "itemName": "Grade 8 Tincture of Strength",
    "requestedQuantity": 20,
    "purchasedQuantity": 20,
    "totalGilSpent": 1750000,
    "purchases": [
      { "unitPrice": 85000, "quantity": 5, "hq": false, "totalGil": 425000, "retainerId": "…" }
    ],
    "nextLowestUnitPrice": 91000,
    "nextLowestQuantity": 12,
    "nextLowestHq": false,
    "listingsExhausted": false,
    "stoppedReason": "QuantityMet"
  }]
}
```

`failureReason` (v8) is only on a `failed` order that never reached its `world`:
`worldCongested` (the world turned visitors away, now or in the last hour) ·
`worldUnreachable` (not a world the character can reach, or full) ·
`lifestreamUnavailable` · `travelFailed` (the hop didn't happen: blocked, timed
out, refused) · `cancelled`.

### Errors & non-success responses

**No IPC gate throws.** Every failure comes back inside the JSON string you
already parse — inspect the discriminator, don't wrap calls in try/catch for
Emptor's sake. (Dalamud itself throws `IpcNotReadyError` if Emptor isn't loaded;
call `Emptor.ApiVersion` first, or check the installed-plugins list.)
`ApiVersion`, `IsBusy` and `GetCities` always return a value.

**`SubmitOrder` rejection** — `{ "state": "rejected", "message": "…" }` with **no
`orderId`**. Test for `orderId` / `state == "rejected"`. Causes:

| `message` | Meaning |
|---|---|
| `Invalid request JSON: …` | payload didn't parse |
| `Request had no items.` | `items` missing or empty |
| `Could not resolve item '…'.` | `itemName` matched no marketable item and no valid `itemId` given |
| `Item <id> is not marketable.` | the `itemId` exists but has no market-board category |
| `maxUnitPrice and quantity must be >= 0.` | negative number in an item |
| `Unknown city '…'. Known: …` | `city` isn't a key/name from `GetCities` |
| `Unknown world '…'.` | `world` isn't a real world name/id |
| `World '…' (…) is not reachable — …` | `world` is outside the character's home region + Materia |

**Order terminal `state`** — `queued` · `running` · `completed` · `cancelled` ·
`rejected` · `failed`.

- **`completed`** — the runner reached the end of the list. This does **not** mean
  everything was bought: check each item's `purchasedQuantity` and `stoppedReason`.
  A single-item order that never reached a board is still `completed` with
  `purchasedQuantity: 0`.
- **`failed`** — the whole order aborted (mostly world-travel problems or an
  internal error); `message` says why. E.g. `This order pins a world, but
  Lifestream is not installed.` · `<World> (<DC>) isn't reachable — …` · `Lifestream
  can't currently travel to <World> …` · `Still <condition> after retrying world
  travel for <N>s.` · `Timed out travelling to the target world.` · `Internal
  error: …` (a bug — please report).
- **`cancelled`** — `CancelOrder` was called, or the plugin unloaded mid-order.
- **`rejected`** — only ever from `SubmitOrder`; an order never becomes `rejected` later.

**Per-item `stoppedReason`** — the raw enum name, **PascalCase** (unlike `state`,
which is lowercased). Set on every item once the order is terminal. Match it
case-insensitively to be safe.

| group | values | check next |
|---|---|---|
| bought everything | `QuantityMet` | — |
| reached the board, bought 0–some | `PriceExceeded`, `NoListings`, `BudgetExceeded`, `Overshoot` | `purchasedQuantity`, `listingsExhausted`, `nextLowestUnitPrice` |
| unique item | `UniqueHeld` | you already hold one (saddlebags don't count) or the game refused a second |
| couldn't reach a board | `NoBoardInZone`, `TravelFailed`, `OpenFailed` | market unknown — retry later / elsewhere |
| purchase went wrong | `SearchFailed`, `PromptMismatch`, `Indeterminate` | usually transient — retry (for `Indeterminate`, check inventory first — a buy packet went out but wasn't confirmed) |
| precondition failed | `ItemUnresolved`, `Blocked` | bad name / stuck in a blocking condition too long |
| caller asked | `Cancelled` | — |
| `None` | item never ran (shouldn't happen on a terminal order) | |

**`GetOrder`** — unknown id → `{ "state": "rejected", "message": "No order with id
'…'." }`. Only the last ~50 finished orders are kept.

**`CancelOrder`** — `bool`: `true` if cancelled / stop requested, `false` if the id
is unknown or the order already finished.

**`GetReachableWorlds`** — `{ "error": "Not logged in." }` with no character loaded.

### Example caller

```csharp
var submit = pluginInterface.GetIpcSubscriber<string, string>("Emptor.SubmitOrder");
var get    = pluginInterface.GetIpcSubscriber<string, string>("Emptor.GetOrder");

var orderJson = submit.InvokeFunc("""
    { "items": [ { "itemName": "Fire Crystal", "maxUnitPrice": 20, "quantity": 999 } ] }
    """);
var orderId = JsonDocument.Parse(orderJson).RootElement.GetProperty("orderId").GetString();

// later / on Emptor.OrderCompleted:
var result = get.InvokeFunc(orderId);
```

### Travel only

`Emptor.SubmitTravel` (v8) changes world without buying anything:

```json
{ "world": "Gilgamesh", "clientRequestId": "optional" }
```

It queues like an order and replies with order JSON (with an empty `items`), so
poll it with `GetOrder`, stop it with `CancelOrder` and wait for
`OrderCompleted`; `IsBusy` covers it. Emptor first walks to the nearest World
Visit aetheryte in the city you're in, then Lifestream changes world. The
order is `completed` once you're on the world (at once if you already are), or
`failed` with a `failureReason`. `world` is a name or id of any world the
character can travel to (any region the game allows, like trips). Other fields
are ignored.

**Rejections** are `{"state":"rejected","message":"…"}`: `Invalid request JSON: …` ·
`Request had no world.` · `Unknown world '…'.` · `Not logged in.` · `World '…'
(…) is not reachable: your character can't travel to that region.`

## Trip API

**Request** (`PlanTrip`, or `SubmitTrip` to plan and start in one call):

```json
{
  "clientRequestId": "my-plugin-42",
  "items": [
    { "itemName": "Iron Ore", "quantity": 60 },
    { "itemId": 5, "quantity": 300, "maxUnitPrice": 80, "quality": "either",
      "overshoot": "limit", "overshootLimitPercent": 25, "pinWorld": "Gilgamesh" }
  ],
  "preset": "balanced",
  "regions": ["North-America"],
  "excludeWorlds": ["Halicarnassus"],
  "subtractInventory": true,
  "totalGilBudget": 200000,
  "endLocation": "startLocation",
  "ifCantReturn": "stay",
  "city": "limsa",
  "refresh": false
}
```

Everything but `items` is optional and falls back to the Settings values.
Also accepted: `hopCostSameRegion`, `hopCostCrossRegion` (override the
preset's values), `maxTripMinutes` (0 = no limit), `maxStops` (a hard cap on
extra worlds; default 15), `priceTolerancePercent`, `maxListingAgeHours`,
`city` (a board to use on every world, as in `GetCities`; omitted = the
cheapest board). `preset`: `cheapest` · `balanced` · `fewestStops` · `stayHere`
· `custom`. `endLocation`: `startLocation` · `stayWhereFinished` · `homeWorld` ·
`home` · `freeCompany` · `apartment`. `ifCantReturn`: `stay` · `homePoint`.
`regions` can only add regions the game allows (`North-America`, `Europe`,
`Japan`, `Oceania`).

**ParseList** — pasted text, or `{"text": "…"}` → `format`, `items[]`
(`itemId`, `itemName`, `quantity`, `hq`), `sections[]` (`name`,
`includedByDefault`, `itemLines`) and `lines[]` (`line`, `text`, `quantity`,
`hq`, `section`, `status`, `itemId`, `itemName`, `candidates[]`). Bad JSON →
`{ "error": "Invalid JSON: …" }`.

**Plan reply** — `state: "ready"`, `planId`, `startWorld`, `endLocation`,
`totalGil`, `stayHereGil`, `savings`, `stops`, `worldHops`, `crossRegionHops`,
`bagSlotsNeeded`, `legs[]` (each with `world`, `datacenter`, `region`,
`plannedGil`, `items[]`, and a ready-made `request` you can pass to
`SubmitOrder` if you'd rather drive the stops yourself; a world outside
`SubmitOrder`'s v5 world rule gets `requestNote` instead, pointing to
`SubmitTrip` with `onlyLeg`), `unplannable[]`,
`items[]` (requested / owned / toBuy per item), `warnings[]`. Plans are
remembered for the last 20 `planId`s. While Universalis data is still loading
the reply is `{ "state": "pending", "pending": [ids] }`: call again.

**Estimate** — every plan reply carries an `estimate` object, and
`EstimateTrip` returns only that plus `gilOnHand`, `gilAfter`, `canAfford`,
`bagSlotsNeeded`, per-item `plannedGil`, `unplannable` and `warnings`:

```json
"estimate": {
  "itemsGil": 41200, "taxGil": 2060, "totalGil": 43260, "highGil": 45100,
  "stayHereGil": 61800, "savings": 18540, "staleShare": 0.38,
  "stops": 2, "worldVisits": 3, "worldHops": 3, "crossRegionHops": 0,
  "itemSearches": 6, "purchases": 14,
  "missingItems": 0, "missingUnits": 0,
  "durationSeconds": 540, "durationText": "about 9 min",
  "returnRoute": "Teleport to Limsa Lominsa Lower Decks, then walk", "returnGil": 296
}
```

`worldHops` counts every hop inside your region (another world in your DC or
another DC: the game treats them alike); `crossRegionHops` the rest.
`returnRoute` says how the trip would get back to where you are now (or why it
can't start here) and `returnGil` what that costs. Example values are
illustrative.

An `EstimateTrip` result also gets a `planId`, so you can pass it straight to
`SubmitTrip`. The time is a rough guide (fixed allowances per hop, board,
search and purchase), not a promise.

**SubmitTrip** — run a plan you have, all of it or one stop (`onlyLeg`,
0-based), or send a full trip request to plan and start in one call:

```json
{ "planId": "3f9c2a…", "onlyLeg": 1 }
```

**Trip reply** (`SubmitTrip`, `GetTrip`):

```json
{
  "tripId": "b41e…", "clientRequestId": "my-plugin-42",
  "state": "running", "message": "Stop 2 of 3: Jenova",
  "remainingSeconds": 310, "etaUtc": "2026-12-06T18:42:10Z",
  "startedUtc": "2026-12-06T18:30:02Z", "finishedUtc": null,
  "endLocation": "startLocation",
  "startedAt": "Limsa Lominsa Lower Decks on Gilgamesh",
  "returnNote": "",
  "totalGilSpent": 18200, "plannedGil": 43260, "replans": 0,
  "legs": [
    { "world": "Gilgamesh", "datacenter": "Aether", "region": "North-America",
      "state": "done", "message": "", "orderId": "…", "plannedGil": 18000,
      "fromReplan": false, "items": [ … ] }
  ],
  "items": [
    { "itemId": 5111, "itemName": "Iron Ore", "quality": "either",
      "requested": 60, "owned": 0, "toBuy": 60, "bought": 40, "gilSpent": 3200,
      "plannedGil": 4800, "status": "…", "missingReason": null }
  ],
  "missing": [],
  "unplannable": [],
  "log": [ "18:30:02  …" ]
}
```

`state`: `queued` · `planning` · `running` · `paused` · `completed` ·
`cancelled` · `failed`; legs: `pending` · `running` · `done` · `skipped` ·
`failed`. `remainingSeconds` / `etaUtc` are the time left while it runs (null
when unknown). `startedAt` is where the trip began and `returnNote` how the way
back went. `missing[]` lists items still short (once the trip is over, or after
a re-plan): `itemId`, `name`, `wanted`, `bought`, `reason`, `cheapestSeenPrice`,
`cheapestSeenWorld`. A `completed` trip can still be short on items: check
`missing`, or each item's `bought` against `toBuy`. `log` holds the last 40
lines. Example values are illustrative.

`PauseTrip`, `ResumeTrip` and `CancelTrip` take a tripId and return `true` when
the request was taken. `TripCompleted` fires with the tripId when a trip
reaches `completed`, `cancelled` or `failed`.

Errors follow the order conventions: a `rejected` reply with a `message`
(`Invalid request JSON: …`, `Request had no items.`, `Unknown preset …`,
`Unknown endLocation …`, `Unknown ifCantReturn …`, `Unknown city …`, `Unknown
region …`, `Unknown world … in excludeWorlds.`, `Unknown world … in pinWorld.`,
`quantity and maxUnitPrice must be >= 0.`, `Could not resolve item …`, `Item …
is not marketable.`, `No plan with id …`, `No trip with id …`). Trips run one at
a time; further submits wait in a queue.

## Self-test

Settings → **Advanced** → **Show the Self-test tab** reveals an in-plugin test
suite (release builds included). It covers every feature, not just trips:

- **Offline** — list parsing, planner, region rules, overshoot rules, route
  order, Teamcraft links, log files, the "can't equip" dialog rules. Safe
  anywhere: **Run offline tests**.
- **Online** — Universalis lookups (aggregated and per-listing), the price
  service, trip planning on live data, the LootGoblin-shaped calls.
- **In game** — game data, item lookup, inventory reads, every IPC gate, the
  board checks, and (only with **Allow tests that move my character**) visits to
  boards and another world.
- **Spends gil** — only with **Allow tests that buy (small amounts)**. Each
  buying test stops before going over **Gil limit for each buying test**
  (default 5,000); the tab shows how many buying tests a run has and the most
  it could spend.

**Run all allowed** runs everything your switches allow. **Long tests** lets you
leave out the slow ones (each shows its usual time and has its own **Run**
button): visiting every market board, visiting another world and back, and the
two-item trip. A turned-off test shows as skipped.

**Buy gear your job can't wear** buys one cheap piece of gear your current job
can't wear (a gladiator/paladin sword or a blacksmith tool), so the game shows
its "You cannot currently equip this item" dialog and Emptor has to tick it.
Its pre-check looks for one on your world (and, with moves allowed, your data
centre). If only gear your job can wear is listed, it skips and names a job to
switch to. **Check gear test** runs just the pre-check, and **Run all allowed**
runs it first and shows a job-switch hint at the top of the tab. Its Universalis
requests are small and spaced out.

A typical run with buying on makes one or two purchases: the API buy picks
gear your job can't wear when it can, and then the gear test has nothing left
to buy. The two-item trip, when on, buys its own.

The default sample items are cheap, high-volume materials (the six elemental
shards, Copper Ore, Iron Ore, Maple Log, Cotton Boll) and can be edited.
**Copy results** puts a text report on the clipboard for bug reports, and every
run is written to the log file.

## Logs

Emptor writes its own log under
`%AppData%\XIVLauncher\pluginConfigs\Emptor\logs\`, one gzip-compressed file
per session, alongside the `captures\` folder. Logs and captures share a
200 MB cap; the oldest files go first. Settings → **Log files** shows the space
used and has **Open log folder** and **Export last 24 h as text** (a plain-text
copy saved in the log folder, handy for bug reports).

## Prices

`Emptor.LookupPrices` returns [Universalis](https://universalis.app) market data
for items **without needing a Market Board** — usable anywhere. Also available
in-game under the **Prices** tab of the `/emptor` window.

```json
{
  "scope": "datacenter",
  "target": "Aether",
  "refresh": false,
  "items": [ { "itemName": "Darksteel Ore" }, { "itemId": 5111 } ]
}
```

- `scope`: `"world"` | `"datacenter"` | `"region"` | `"reachable"`. Omitted → the
  configured default (data centre). `reachable` = the player's region **+ Materia**.
- `target`: for `world` / `datacenter` / `region`, which one (name or id). Omitted
  → the player's current world / DC / region. Ignored for `reachable`.
- `refresh`: bypass the 45-minute cache.

The reply carries cached items immediately and lists the rest as `pending` while a
background fetch runs — call again in ~1 s for those.

```json
{
  "scope": "datacenter",
  "pending": [ 5111 ],
  "items": [{
    "itemId": 12537, "itemName": "…", "scope": "datacenter",
    "fetchedUnixMs": 1787900000000,
    "levels": [
      { "level": "datacenter", "location": "Aether",
        "nq": { "minListing": { "price": 480, "world": "Gilgamesh", "age": "2h ago" },
                "recentPurchase": { "price": 500, "world": "Jenova", "age": "18m ago" },
                "averageSalePrice": 512.4, "dailySaleVelocity": 37.1 },
        "hq": { … } },
      { "level": "region", "location": "North-America", "nq": { … }, "hq": { … } }
    ]
  }]
}
```

A `world` query returns world + DC + region levels; a `datacenter` query returns
DC + region; `region` and `reachable` return the region level (`reachable` merges
the cheapest across the region and Materia).

**`LookupPrices` errors.** Reply-level `error` (whole call failed, no `items`):
`Invalid JSON: …` · `No items.` · `Item '…' is not a marketable item.` · `Unknown
world '…'` / `Unknown data centre '…'` / `Unknown region '…'` (bad `target` for the
scope) · `Not logged in.` (`reachable`/omitted scope with no character). A
per-**item** `error` means just that item resolved but has no data: `Universalis
unavailable.` (every HTTP call failed — retry) or `No market data for this item at
that scope.` `LookupPrices` never throws.

### Cheapest listings per world

`Emptor.GetCheapestPerWorld` (v7) returns each world's cheapest few listings of
one item across a region, from Universalis.

```json
{ "itemId": 17836, "region": "North-America", "perWorld": 3, "refresh": true }
```

- `itemId` (or `itemName`, the exact name): the item.
- `region`: `North-America`, `Europe`, `Japan` or `Oceania`. Omitted → the region
  of the world you are on.
- `perWorld`: how many listings per world, 1 to 20. Omitted → 3.
- `refresh`: refetch unless the data is under 30 seconds old, so you can keep
  sending the same request while you poll.

While Universalis answers, the reply is `{"state":"pending"}`; call again in about
a second.

```json
{
  "state": "ready",
  "itemId": 17836,
  "region": "North-America",
  "fetchedUnixMs": 1787900000000,
  "worlds": [
    { "world": "Adamantoise", "worldId": 73,
      "listings": [
        { "unitPrice": 54999, "quantity": 1, "hq": false, "gilWithTax": 57748, "lastReviewUnixMs": 1787890000000 }
      ] }
  ]
}
```

`visitorsRefusedUntilUnixMs` (v8) is only on a world that turned Emptor's visit
away for congestion in the last hour: until then, an order to it fails at once
with `worldCongested` and trips leave it out.

`worlds` holds only worlds with listings, cheapest world first. Each world's
`listings` are its cheapest by `unitPrice`. `gilWithTax` is what buying the whole
listing costs with the market tax from Settings (rounded down, like the game).
`fetchedUnixMs` is when Universalis answered. Emptor asks Universalis once per
data centre for its 500 cheapest listings. If some data centres don't answer, the
reply leaves their worlds out and `warnings` says which.

**Errors** are `{"state":"rejected","message":"…"}`: `Invalid request JSON: …` ·
`Request had no itemId.` · `Could not resolve item '…'.` · `Item … is not
marketable.` · `perWorld must be 1 to 20.` · `Unknown region '…'.` · `Not logged
in: name a region.` · `Universalis had no answer for …` (every data centre
failed; try again in a minute). `GetCheapestPerWorld` never throws.

## Status

Buying, shopping trips and the self-tests work end to end on retail. Rough edges
remain (timing calibration, unusual places to start a trip from). Behaviour is
recorded to `%AppData%\XIVLauncher\pluginConfigs\Emptor\captures\` when
"Capture" is enabled, for tuning the human emulation.
