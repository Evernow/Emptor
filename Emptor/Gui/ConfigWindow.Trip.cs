using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Planning;

namespace Emptor.Gui;

/// <summary>The "Trip" tab: paste a list → review → plan → run, with a live checklist.</summary>
public sealed partial class ConfigWindow
{
    private static readonly string[] PresetLabels = { "Cheapest", "Balanced", "Fewest stops", "Stay here", "Custom (Settings)" };
    internal static readonly string[] EndLabels =
    {
        "Back where I started", "Stay where it finishes", "Home world", "Home world, then my house",
        "Home world, then FC house", "Home world, then my apartment",
    };
    internal static readonly string[] ReturnFallbackLabels = { "Stay where the trip finished", "Return to my home point" };
    private static readonly string[] LineQualityLabels = { "Either", "NQ", "HQ" };

    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Bad = new(0.9f, 0.5f, 0.4f, 1f);
    private static readonly Vector4 Warn = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Info = new(0.55f, 0.85f, 1f, 1f);

    private ParseResult? tripParsed;
    private readonly Dictionary<int, uint> chosenCandidates = new();
    private readonly Dictionary<string, bool> sectionChoice = new();
    private readonly Dictionary<string, (long Max, int Quality)> lineOverrides = new();
    private TripRequest? tripRequest;
    private PlanOutcome? tripOutcome;
    private string? shownTripId;
    private string saveListName = string.Empty;
    private int loadListIdx;

    private void DrawTrip()
    {
        var active = plugin.Trips.Active;
        if (active is not null)
            shownTripId = active.TripId;

        if (shownTripId is not null && plugin.Trips.Get(shownTripId) is { } shown)
        {
            DrawTripRun(shown);
            return;
        }

        ImGui.TextWrapped("Paste a shopping list (Teamcraft, Artisan, \"3x Item\" lines, CSV, item ids or a Teamcraft import link). "
                          + "Emptor finds the cheapest worlds you can travel to and plans the route.");
        DrawPasteBox();
        ImGui.Separator();

        if (tripParsed is null)
            return;

        DrawParsePreview();
        ImGui.Separator();
        DrawTripOptions();
        ImGui.Separator();
        DrawPlan();
    }

    // ---- paste + saved lists ---------------------------------------------------

    private void DrawPasteBox()
    {
        var text = Config.TripListText;
        if (ImGui.InputTextMultiline("##tripPaste", ref text, 65536, new Vector2(-1, 140)))
        {
            Config.TripListText = text;
            Config.Save();
        }

        if (ImGui.Button("Read list"))
            ParseTripText();
        ImGui.SameLine();
        if (ImGui.Button("Paste from clipboard"))
        {
            Config.TripListText = ImGui.GetClipboardText() ?? string.Empty;
            Config.Save();
            ParseTripText();
        }
        ImGui.SameLine();
        if (ImGui.Button("Use Buy tab list"))
        {
            Config.TripListText = string.Join('\n', Config.ShoppingList
                .Where(r => r.Enabled && r.Quantity > 0 && r.ItemId != 0)
                .Select(r => $"{r.Quantity}x {ItemResolver.GetName(r.ItemId)}{(r.Quality == QualityFilter.HqOnly ? " HQ" : string.Empty)}"));
            Config.Save();
            ParseTripText();
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear"))
        {
            Config.TripListText = string.Empty;
            Config.Save();
            ResetTrip();
        }

        // Saved lists
        if (Config.SavedLists.Count > 0)
        {
            ImGui.SetNextItemWidth(220);
            var names = Config.SavedLists.Select(l => l.Name).ToArray();
            loadListIdx = Math.Clamp(loadListIdx, 0, names.Length - 1);
            Combo("##savedLists", names, ref loadListIdx);
            ImGui.SameLine();
            if (ImGui.Button("Load"))
            {
                Config.TripListText = Config.SavedLists[loadListIdx].Text;
                Config.Save();
                ParseTripText();
            }
            ImGui.SameLine();
            if (ImGui.Button("Delete"))
            {
                Config.SavedLists.RemoveAt(loadListIdx);
                loadListIdx = 0;
                Config.Save();
            }
            ImGui.SameLine();
        }
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("##saveListName", "name to save this list as", ref saveListName, 64);
        ImGui.SameLine();
        var canSave = saveListName.Trim().Length > 0 && Config.TripListText.Trim().Length > 0;
        if (!canSave) ImGui.BeginDisabled();
        if (ImGui.Button("Save list"))
        {
            var name = saveListName.Trim();
            var existing = Config.SavedLists.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is null) Config.SavedLists.Add(new SavedList { Name = name, Text = Config.TripListText });
            else existing.Text = Config.TripListText;
            Config.Save();
            saveListName = string.Empty;
        }
        if (!canSave) ImGui.EndDisabled();
    }

    private void ResetTrip()
    {
        tripParsed = null;
        tripRequest = null;
        tripOutcome = null;
        chosenCandidates.Clear();
        sectionChoice.Clear();
        lineOverrides.Clear();
    }

    private void ParseTripText()
    {
        ResetTrip();
        tripParsed = ListParser.Parse(Config.TripListText, GameItemLookup.Instance);
        foreach (var s in tripParsed.Sections)
            sectionChoice[s.Name] = s.IncludedByDefault;
    }

    // ---- preview -----------------------------------------------------------------

    private void DrawParsePreview()
    {
        var r = tripParsed!;
        var matched = r.Count(MatchStatus.Matched);
        ImGui.TextUnformatted($"Read {r.Lines.Count} line(s) as {r.Format}: {matched} matched"
            + (r.Count(MatchStatus.Ambiguous) > 0 ? $", {r.Count(MatchStatus.Ambiguous)} need a choice" : string.Empty)
            + (r.Count(MatchStatus.NotFound) > 0 ? $", {r.Count(MatchStatus.NotFound)} not found" : string.Empty)
            + (r.Count(MatchStatus.NotMarketable) > 0 ? $", {r.Count(MatchStatus.NotMarketable)} untradeable" : string.Empty) + ".");

        if (r.Sections.Count > 0)
        {
            ImGui.TextDisabled("Sections:");
            foreach (var s in r.Sections)
            {
                ImGui.SameLine();
                var on = sectionChoice.GetValueOrDefault(s.Name, s.IncludedByDefault);
                if (ImGui.Checkbox($"{s.Name} ({s.ItemLines})##sec{s.Name}", ref on))
                {
                    sectionChoice[s.Name] = on;
                    tripOutcome = null;
                }
            }
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY;
        if (!ImGui.BeginTable("##tripPreview", 6, flags, new Vector2(0, 170)))
            return;
        ImGui.TableSetupColumn("Line", ImGuiTableColumnFlags.WidthFixed, 36);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("Need", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("Quality", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Max each", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableHeadersRow();

        foreach (var l in r.Lines)
        {
            ImGui.TableNextRow();
            ImGui.PushID(l.LineNumber);
            var included = l.Section is null || sectionChoice.GetValueOrDefault(l.Section, true);

            ImGui.TableNextColumn();
            ImGui.TextDisabled(l.LineNumber.ToString(CultureInfo.InvariantCulture));

            ImGui.TableNextColumn();
            if (!included) ImGui.BeginDisabled();
            switch (l.Match.Status)
            {
                case MatchStatus.Matched:
                    ImGui.TextUnformatted(l.Match.Name + (l.Hq ? " (HQ)" : string.Empty));
                    break;
                case MatchStatus.Ambiguous:
                {
                    var cands = l.Match.Candidates ?? Array.Empty<(uint, string)>();
                    var labels = new[] { $"\"{l.Text}\": pick one…" }.Concat(cands.Select(c => c.Name)).ToArray();
                    var sel = 0;
                    if (chosenCandidates.TryGetValue(l.LineNumber, out var chosen))
                        sel = Math.Max(0, cands.ToList().FindIndex(c => c.Id == chosen) + 1);
                    ImGui.SetNextItemWidth(-1);
                    if (Combo("##cand", labels, ref sel))
                    {
                        if (sel == 0) chosenCandidates.Remove(l.LineNumber);
                        else chosenCandidates[l.LineNumber] = cands[sel - 1].Id;
                        tripOutcome = null;
                    }
                    break;
                }
                case MatchStatus.NotMarketable:
                    ImGui.TextColored(Bad, $"{l.Match.Name}: can't be sold on the market board");
                    break;
                default:
                    ImGui.TextColored(Bad, $"\"{l.Text}\": no such item");
                    break;
            }

            var id = ResolvedId(l);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(l.Quantity.ToString("N0", CultureInfo.CurrentCulture));
            ImGui.TableNextColumn();
            if (id != 0)
            {
                var have = Inventory.Count(id, l.Hq ? true : null);
                if (have > 0) ImGui.TextColored(have >= l.Quantity ? Good : Warn, have.ToString("N0", CultureInfo.CurrentCulture));
                else ImGui.TextDisabled("0");
            }

            var key = $"{l.LineNumber}";
            var ov = lineOverrides.GetValueOrDefault(key, (0L, l.Hq ? 2 : 0));
            ImGui.TableNextColumn();
            if (id != 0)
            {
                ImGui.SetNextItemWidth(-1);
                var q = ov.Item2;
                if (Combo("##q", LineQualityLabels, ref q)) { lineOverrides[key] = (ov.Item1, q); tripOutcome = null; }
            }
            ImGui.TableNextColumn();
            if (id != 0)
            {
                ImGui.SetNextItemWidth(-1);
                var max = (int)Math.Clamp(ov.Item1, 0, int.MaxValue);
                if (ImGui.InputInt("##max", ref max, 0, 0)) { lineOverrides[key] = (Math.Max(0, max), lineOverrides.GetValueOrDefault(key, ov).Item2); tripOutcome = null; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Your own ceiling per unit (0 = none).");
            }
            if (!included) ImGui.EndDisabled();
            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    private uint ResolvedId(ParsedLine l)
        => l.Match.Status == MatchStatus.Matched ? l.Match.ItemId
            : l.Match.Status == MatchStatus.Ambiguous && chosenCandidates.TryGetValue(l.LineNumber, out var c) ? c
            : 0;

    private TripRequest BuildTripRequest()
    {
        var req = new TripRequest { ClientRequestId = "ui" };
        foreach (var l in tripParsed!.Lines)
        {
            if (l.Section is not null && !sectionChoice.GetValueOrDefault(l.Section, true))
                continue;
            var id = ResolvedId(l);
            if (id == 0 || l.Quantity <= 0)
                continue;
            var ov = lineOverrides.GetValueOrDefault($"{l.LineNumber}", (0L, l.Hq ? 2 : 0));
            req.Items.Add(new TripRequestItem
            {
                ItemId = id,
                ItemName = ItemResolver.GetName(id),
                Quantity = l.Quantity,
                Quality = (QualityFilter)ov.Item2,
                MaxUnitPrice = ov.Item1,
            });
        }
        return req;
    }

    // ---- options -----------------------------------------------------------------

    private void DrawTripOptions()
    {
        ImGui.SetNextItemWidth(160);
        var preset = (int)Config.TripPreset;
        if (Combo("Route style##preset", PresetLabels, ref preset))
        {
            Config.TripPreset = (TripPreset)preset;
            Config.Save();
            if (tripRequest is not null) tripOutcome = null; // re-plan from cached listings
        }
        if (ImGui.IsItemHovered())
        {
            var o = PlannerOptions.ForPreset(Config.TripPreset == TripPreset.Custom ? TripPreset.Custom : Config.TripPreset);
            if (Config.TripPreset == TripPreset.Custom) { o.HopCostSameRegion = Config.HopCostSameRegion; o.HopCostCrossRegion = Config.HopCostCrossRegion; }
            ImGui.SetTooltip(Config.TripPreset == TripPreset.StayHere
                ? "Buy everything on the world you're on."
                : $"A hop must save more than {o.HopCostSameRegion:N0} gil within your region, "
                  + $"{o.HopCostCrossRegion:N0} gil into another region."
                  + (Config.MaxTripMinutes > 0 ? $" Trips are kept under {Config.MaxTripMinutes} min." : string.Empty));
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(230);
        var end = (int)Config.TripEndLocation;
        if (Combo("End at##end", EndLabels, ref end)) { Config.TripEndLocation = (TripEndLocation)end; Config.Save(); tripOutcome = null; }

        var sub = Config.SubtractInventory;
        if (ImGui.Checkbox("Subtract what's in my bags", ref sub)) { Config.SubtractInventory = sub; Config.Save(); tripOutcome = null; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(130);
        var budget = (int)Math.Clamp(Config.TripGilBudget, 0, int.MaxValue);
        if (ImGui.InputInt("Gil budget (0 = gil on hand)##tripBudget", ref budget, 0, 0)) { Config.TripGilBudget = Math.Max(0, budget); Config.Save(); }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(80);
        var minutes = Config.MaxTripMinutes;
        if (ImGui.InputInt("Max minutes (0 = no limit)##tripMinutes", ref minutes, 0, 0)) { Config.MaxTripMinutes = Math.Clamp(minutes, 0, 24 * 60); Config.Save(); tripOutcome = null; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Leave out worlds that would push the estimated trip past this many minutes.");

        var home = Worlds.HomeWorld();
        if (home is not null)
            ImGui.TextDisabled($"Searching: {string.Join(", ", Worlds.ReachableRegions(home))} (change in Settings)"
                               + $"  ·  you have {GameState.GetGil():N0} gil, {Inventory.FreeBagSlots()} free bag slots");
    }

    // ---- estimate --------------------------------------------------------------------

    private static void DrawEstimate(TripEstimate e, long gilOnHand, int slotsNeeded, int freeSlots)
    {
        if (!ImGui.CollapsingHeader("Cost estimate###tripEstimate", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        if (!ImGui.BeginTable("##estimate", 2, ImGuiTableFlags.SizingFixedFit))
            return;
        ImGui.TableSetupColumn("what");
        ImGui.TableSetupColumn("value");

        void Row(string label, string value, Vector4? color = null)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextDisabled(label);
            ImGui.TableNextColumn();
            if (color is { } c) ImGui.TextColored(c, value);
            else ImGui.TextUnformatted(value);
        }

        Row("Items", $"{e.ItemsGil:N0} gil");
        Row("Market tax", $"{e.TaxGil:N0} gil");
        Row("Expected total", $"{e.TotalGil:N0} gil");
        if (e.HighGil > e.TotalGil)
            Row("If stale listings moved", $"up to {e.HighGil:N0} gil ({e.StaleShare:P0} of it rests on listings older than a couple of hours)", Warn);
        if (e.StayHereGil is { } stay)
            Row("Buying it all here", e.Savings is > 0 ? $"{stay:N0} gil (trip saves {e.Savings:N0})" : $"{stay:N0} gil");
        Row("Gil after the trip", $"{gilOnHand - e.TotalGil:N0} of {gilOnHand:N0}", gilOnHand >= e.TotalGil ? null : Bad);
        Row("Route", $"{e.WorldVisits} board(s): {e.WorldHops} world hop(s), {e.CrossRegionHops} region hop(s)");
        Row("Buying", $"{e.ItemSearches} search(es), {e.Purchases} purchase(s)");
        Row("Time", TripEstimator.FormatDuration(e.Duration) + " (rough)");
        LearnedTooltip();
        if (!string.IsNullOrEmpty(e.ReturnRoute))
            Row("Trip back", e.ReturnGil is > 0 ? $"{e.ReturnRoute} (about {e.ReturnGil:N0} gil)" : e.ReturnRoute,
                e.ReturnRoute.StartsWith("Can't", StringComparison.Ordinal) ? Bad : null);
        Row("Bag slots", $"{slotsNeeded} needed, {freeSlots} free", slotsNeeded > freeSlots ? Bad : null);
        if (e.MissingUnits > 0)
            Row("Not covered", $"{e.MissingUnits:N0} unit(s) of {e.MissingItems} item(s) aren't in this total", Warn);
        ImGui.EndTable();
    }

    // ---- plan ----------------------------------------------------------------------

    private void DrawPlan()
    {
        var anyItem = tripParsed!.Lines.Any(l => ResolvedId(l) != 0);
        if (!anyItem) ImGui.BeginDisabled();
        if (ImGui.Button(tripRequest is null ? "Estimate & plan trip" : "Re-plan"))
        {
            tripRequest = BuildTripRequest();
            tripOutcome = null;
        }
        if (!anyItem) ImGui.EndDisabled();
        if (tripRequest is not null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Refresh prices"))
            {
                tripRequest = BuildTripRequest();
                tripRequest.Refresh = true;
                tripOutcome = null;
            }
        }

        if (tripRequest is null)
            return;

        // Keep asking until the listings arrive; switching the preset re-plans from cache.
        if (tripOutcome is null || tripOutcome.State == PlanOutcomeState.Pending)
            tripOutcome = plugin.TripPlanner.Plan(tripRequest);

        switch (tripOutcome.State)
        {
            case PlanOutcomeState.Pending:
                ImGui.TextColored(Info, $"Fetching listings from Universalis… ({tripOutcome.Pending.Count} item(s) left)");
                return;
            case PlanOutcomeState.Error:
                ImGui.TextColored(Bad, tripOutcome.Error ?? "Could not plan.");
                return;
        }

        var plan = tripOutcome.Plan!;
        var owned = tripOutcome.Items.Values.Where(i => i.Owned > 0).ToList();
        if (owned.Count > 0)
            ImGui.TextDisabled($"Already in your bags: {string.Join(", ", owned.Select(o => $"{o.Name} {o.Owned:N0}/{o.Requested:N0}"))}");

        if (plan.Legs.Count == 0)
        {
            ImGui.TextColored(Warn, tripOutcome.Items.Values.All(i => i.ToBuy == 0)
                ? "You already have everything on this list."
                : "Nothing on this list can be bought within your limits.");
        }
        else
        {
            var saved = plan.StayHereGil is { } stay && stay > plan.TotalGil ? $", saves {stay - plan.TotalGil:N0} gil vs. buying it all here" : string.Empty;
            ImGui.TextColored(Info, $"{plan.Legs.Count} stop(s) ({plan.Stops} away from {plan.StartWorld.Name}), about {plan.TotalGil:N0} gil incl. tax{saved}.");
            var slots = TripPlanningService.SlotsNeeded(plan);
            var free = Inventory.FreeBagSlots();
            if (slots > free) ImGui.TextColored(Bad, $"Needs about {slots} free bag slots; you have {free}.");
            var gil = GameState.GetGil();
            if (plan.TotalGil > gil) ImGui.TextColored(Warn, $"Costs more than the {gil:N0} gil you have; the trip stops when it runs out.");
            foreach (var w in plan.Warnings) ImGui.TextColored(Warn, w);
            if (tripOutcome.Estimate is { } est)
                DrawEstimate(est, gil, slots, free);
        }

        var busy = plugin.Trips.IsBusy || plugin.Orders.IsBusy;
        if (plan.Legs.Count > 0)
        {
            if (busy) ImGui.BeginDisabled();
            if (ImGui.Button("Run trip"))
                shownTripId = plugin.Trips.Submit(tripOutcome.Request, tripOutcome, fromUi: true).TripId;
            if (busy) ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Copy as text"))
                ImGui.SetClipboardText(PlanAsText(tripOutcome));
            ImGui.SameLine();
            if (ImGui.Button("Copy Teamcraft link"))
                ImGui.SetClipboardText(ListParser.ToTeamcraftLink(tripOutcome.Items.Values.Where(i => i.ToBuy > 0).Select(i => (i.ItemId, i.ToBuy))));
        }

        for (var i = 0; i < plan.Legs.Count; i++)
        {
            var leg = plan.Legs[i];
            ImGui.PushID($"leg{i}");
            var here = leg.World.Id == plan.StartWorld.Id ? " (you are here)" : string.Empty;
            var open = ImGui.CollapsingHeader($"{i + 1}. {leg.World.Name}  ·  {leg.World.Datacenter}{here}  ·  {leg.Items.Count} item(s)  ·  {leg.PlannedGil:N0} gil###leghdr", ImGuiTreeNodeFlags.DefaultOpen);
            if (open)
            {
                if (busy) ImGui.BeginDisabled();
                if (ImGui.SmallButton("Run this stop only"))
                    shownTripId = plugin.Trips.Submit(tripOutcome.Request, tripOutcome, fromUi: true, onlyLeg: i).TripId;
                if (busy) ImGui.EndDisabled();
                DrawLegTable(leg, null);
            }
            ImGui.PopID();
        }

        if (plan.Unplannable.Count > 0)
        {
            ImGui.TextColored(Warn, "Can't be bought on this trip:");
            foreach (var u in plan.Unplannable)
                ImGui.TextWrapped($"  • {u.Name} ×{u.MissingQuantity:N0}: {u.Reason}");
        }
    }

    private static void DrawLegTable(TripLeg leg, Trip? running)
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("##legItems", running is null ? 6 : 7, flags))
            return;
        if (running is not null) ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 22);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Price each", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("Up to", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Gil", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Data", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableHeadersRow();
        foreach (var it in leg.Items)
        {
            ImGui.TableNextRow();
            if (running is not null)
            {
                ImGui.TableNextColumn();
                var key = $"{it.ItemId}:{(int)TripPlanningService.ToBuy(it.Quality)}";
                if (running.Items.TryGetValue(key, out var p))
                {
                    if (p.Remaining == 0) ImGui.TextColored(Good, "✓");
                    else if (p.Bought > 0) ImGui.TextColored(Warn, "…");
                    else ImGui.TextDisabled("○");
                }
            }
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(it.Name + (it.Quality == PlanQuality.HqOnly ? " (HQ)" : string.Empty));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(it.ExpectedUnits > it.Quantity ? $"{it.Quantity:N0} (+{it.ExpectedUnits - it.Quantity:N0})" : it.Quantity.ToString("N0", CultureInfo.CurrentCulture));
            if (it.ExpectedUnits > it.Quantity && ImGui.IsItemHovered())
                ImGui.SetTooltip("The cheapest stack is bigger than you need; the extra comes with it.");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(it.CheapestUnitPrice == it.HighestUnitPrice ? $"{it.CheapestUnitPrice:N0}" : $"{it.CheapestUnitPrice:N0}–{it.HighestUnitPrice:N0}");
            ImGui.TableNextColumn();
            ImGui.TextDisabled(it.MaxUnitPrice.ToString("N0", CultureInfo.CurrentCulture));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(it.PlannedGil.ToString("N0", CultureInfo.CurrentCulture));
            ImGui.TableNextColumn();
            var age = it.OldestAgeHours < 1 ? $"{it.OldestAgeHours * 60:0}m" : $"{it.OldestAgeHours:0}h";
            ImGui.TextColored(it.Confidence switch { ListingConfidence.Fresh => Good, ListingConfidence.Aging => Warn, _ => Bad }, age);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Oldest listing used was seen {age} ago ({it.Confidence})."
                                 + (it.BackupWorldId != 0 ? $" Backup: {Worlds.ById(it.BackupWorldId)?.Name}." : string.Empty));
        }
        ImGui.EndTable();
    }

    private static string PlanAsText(PlanOutcome o)
    {
        var p = o.Plan!;
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Emptor trip: {p.Legs.Count} stop(s), ~{p.TotalGil:N0} gil");
        if (o.Estimate is { } est)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Estimate: {est.ItemsGil:N0} items + {est.TaxGil:N0} tax{(est.HighGil > est.TotalGil ? $", up to {est.HighGil:N0} if stale listings moved" : string.Empty)}, {TripEstimator.FormatDuration(est.Duration)}");
        foreach (var leg in p.Legs)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"\n{leg.World.Name} ({leg.World.Datacenter}) — {leg.PlannedGil:N0} gil");
            foreach (var it in leg.Items)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [ ] {it.Quantity}x {it.Name}{(it.Quality == PlanQuality.HqOnly ? " HQ" : "")} @ {it.CheapestUnitPrice:N0}{(it.HighestUnitPrice != it.CheapestUnitPrice ? $"–{it.HighestUnitPrice:N0}" : "")}");
        }
        if (p.Unplannable.Count > 0)
        {
            sb.AppendLine("\nNot available:");
            foreach (var u in p.Unplannable)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {u.MissingQuantity}x {u.Name} — {u.Reason}");
        }
        return sb.ToString();
    }

    // ---- running / receipt ----------------------------------------------------------------

    private void DrawTripRun(Trip t)
    {
        var color = t.State switch
        {
            TripState.Completed => Good,
            TripState.Failed => Bad,
            TripState.Cancelled => Warn,
            _ => Info,
        };
        ImGui.TextColored(color, t.IsTerminal ? $"Trip {t.State.ToString().ToLowerInvariant()}: {t.Message}" : plugin.Trips.Activity);
        var want = t.Items.Values.Sum(i => i.ToBuy);
        var got = t.Items.Values.Sum(i => Math.Min(i.Bought, i.ToBuy));
        ImGui.TextDisabled($"{got:N0}/{want:N0} bought  ·  {t.TotalGilSpent:N0} gil spent (planned {t.Plan?.TotalGil ?? 0:N0})"
                           + (t.Replans is > 0 and < 99 ? $"  ·  re-planned {t.Replans}×" : string.Empty));
        if (want > 0)
            ImGui.ProgressBar(Math.Clamp(got / (float)want, 0f, 1f), new Vector2(-1, 0), $"{got:N0}/{want:N0}");
        if (plugin.Trips.RemainingSeconds(t) is { } left)
        {
            var done = DateTime.Now.AddSeconds(left);
            ImGui.TextDisabled($"{TripEstimator.FormatDuration(TimeSpan.FromSeconds(left))} left, done around {done:HH:mm}");
            LearnedTooltip();
        }

        if (!t.IsTerminal)
        {
            if (t.State == TripState.Paused || t.PauseRequested)
            {
                if (ImGui.Button("Resume")) plugin.Trips.Resume(t.TripId);
            }
            else if (ImGui.Button("Pause after this stop"))
            {
                plugin.Trips.Pause(t.TripId);
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel trip")) plugin.Trips.Cancel(t.TripId);

            var s = plugin.Runner.GetStatus();
            if (plugin.Runner.Active is not null)
                ImGui.TextDisabled($"  {s.Activity}");
        }
        else
        {
            if (ImGui.Button("Back to the list"))
            {
                shownTripId = null;
                tripOutcome = null;
            }
            ImGui.SameLine();
            if (ImGui.Button("Copy receipt"))
                ImGui.SetClipboardText(Receipt(t));
            DrawStillMissing(t);
        }

        ImGui.Separator();
        for (var i = 0; i < t.Legs.Count; i++)
        {
            var leg = t.Legs[i];
            ImGui.PushID($"run{i}");
            var mark = leg.State switch
            {
                LegState.Done => "✓",
                LegState.Running => "▶",
                LegState.Failed => "✗",
                LegState.Skipped => "–",
                _ => "○",
            };
            var label = $"{mark} {i + 1}. {leg.Leg.World.Name} ({leg.Leg.World.Datacenter}){(leg.FromReplan ? "  [added]" : string.Empty)}"
                        + (leg.Message.Length > 0 ? $"  ·  {leg.Message}" : string.Empty) + "###runleg";
            if (ImGui.CollapsingHeader(label, leg.State is LegState.Running or LegState.Pending ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
                DrawLegTable(leg.Leg, t);
            ImGui.PopID();
        }

        if (ImGui.TreeNode("Items##tripItems"))
        {
            foreach (var p in t.Items.Values)
            {
                var c = p.Remaining == 0 ? Good : p.Bought > 0 ? Warn : (t.IsTerminal ? Bad : Info);
                ImGui.TextColored(c, $"{p.Name}: {p.Bought:N0}/{p.ToBuy:N0}"
                                     + (p.Owned > 0 ? $" (had {p.Owned:N0})" : string.Empty)
                                     + $"  ·  {p.GilSpent:N0} gil  ·  {p.Status}");
            }
            ImGui.TreePop();
        }

        if (ImGui.TreeNode("Trip log##tripLog"))
        {
            foreach (var line in t.Log.TakeLast(60))
                ImGui.TextUnformatted(line);
            ImGui.TreePop();
        }
    }

    private static string Receipt(Trip t)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Emptor trip {t.State}: {t.Message}");
        foreach (var p in t.Items.Values)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {p.Name}: {p.Bought}/{p.ToBuy}, {p.GilSpent:N0} gil (planned {p.PlannedGil:N0}) — {p.Status}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Total: {t.TotalGilSpent:N0} gil");
        return sb.ToString();
    }

    /// <summary>The "Still missing" box after a trip: each short item, why, and a new plan for just those.</summary>
    private void DrawStillMissing(Trip t)
    {
        var missing = TripRunner.Missing(t);
        if (missing.Count == 0)
            return;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.35f, 0.18f, 0.12f, 0.55f));
        var height = ImGui.GetTextLineHeightWithSpacing() * (missing.Count + 2) + ImGui.GetFrameHeightWithSpacing() + 8;
        if (ImGui.BeginChild("##stillMissing", new Vector2(-1, Math.Min(height, 260)), true))
        {
            ImGui.TextColored(Bad, "Still missing");
            foreach (var (p, reason) in missing)
                ImGui.TextWrapped($"{p.Remaining:N0}x {p.Name}{(p.Quality == QualityFilter.HqOnly ? " (HQ)" : string.Empty)}: {reason}");
            if (ImGui.Button("Plan a trip for the missing items"))
                PlanMissing(t, missing.Select(m => m.Item).ToList());
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Starts a new plan with only these items and fresh prices. Raise \"Max each\" there if the price was the problem.");
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();
    }

    private void PlanMissing(Trip t, List<TripItemProgress> items)
    {
        Config.TripListText = string.Join('\n', items.Select(i => $"{i.Remaining}x {i.Name}{(i.Quality == QualityFilter.HqOnly ? " HQ" : string.Empty)}"));
        Config.Save();
        shownTripId = null;
        ParseTripText();
        foreach (var l in tripParsed!.Lines)
        {
            var p = items.FirstOrDefault(i => i.ItemId == ResolvedId(l));
            if (p is null)
                continue;
            var own = t.Request.Items.Where(r => r.Key == p.Key).Select(r => r.MaxUnitPrice).DefaultIfEmpty(0).Max();
            lineOverrides[$"{l.LineNumber}"] = (own, (int)p.Quality);
        }
        tripRequest = BuildTripRequest();
        tripRequest.Refresh = true;
        tripOutcome = null;
    }

    /// <summary>Hover note on a time estimate: which steps come from your own runs.</summary>
    private static void LearnedTooltip()
    {
        if (!ImGui.IsItemHovered())
            return;
        LearnedTimings.Current(out var learned);
        ImGui.SetTooltip(learned.Count == 0
            ? "Uses default step times until Emptor has timed a few of your own runs."
            : $"This estimate uses your own runs for: {string.Join(", ", learned)} (median of the last {TimingLearner.Keep}). "
              + $"Other steps use defaults until they have {TimingLearner.MinSamples} samples.");
    }
}
