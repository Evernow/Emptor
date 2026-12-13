using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Emptor.Testing;

namespace Emptor.Gui;

/// <summary>The hidden "Self-test" tab (Settings → Advanced): built-in checks for every feature.</summary>
public sealed partial class ConfigWindow
{
    private string? sampleItemsText;
    private List<SelfTest>? allTests;
    private GameSelfTests.GearPrecheck? gearCheck;
    private volatile bool gearChecking;
    private string? drawError;

    /// <summary>The tab, with any exception shown here and logged once instead of reaching Dalamud every frame.</summary>
    private void DrawSelfTests()
    {
        if (drawError is { } shown)
        {
            ImGui.TextColored(Warn, "The Self-test tab hit an error (logged); press Retry to draw it again.");
            ImGui.TextWrapped(shown);
            if (ImGui.Button("Retry"))
                drawError = null;
            return;
        }
        try
        {
            DrawSelfTestsUnguarded();
        }
        catch (Exception ex)
        {
            drawError = $"{ex.GetType().Name}: {ex.Message}";
            Plugin.Log.Warning(ex, "[Emptor] Self-test tab draw failed");
            Logging.EmptorLog.Warn($"Self-test tab draw failed: {ex}");
        }
    }

    private void DrawSelfTestsUnguarded()
    {
        allTests ??= GameSelfTests.Everything().ToList();
        var runner = plugin.SelfTests;

        ImGui.TextWrapped("Checks every Emptor feature: list parsing, planning, region rules, game data, the IPC API and Universalis. "
                          + "Tests that move your character or spend gil only run when you allow them below.");
        if (gearCheck is { SwitchJobs: true } sw)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Warn);
            ImGui.TextWrapped(sw.Answer);
            ImGui.PopStyleColor();
        }

        sampleItemsText ??= string.Join('\n', Config.SelfTestItems);
        ImGui.TextDisabled("Sample items (cheap and always listed; one per line):");
        if (ImGui.InputTextMultiline("##sampleItems", ref sampleItemsText, 4096, new Vector2(260, 110)))
        {
            Config.SelfTestItems = sampleItemsText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            Config.Save();
        }
        ImGui.SameLine();
        ImGui.BeginGroup();
        var moves = Config.SelfTestAllowMoves;
        if (ImGui.Checkbox("Allow tests that move my character (walk, teleport, visit a world)", ref moves)) { Config.SelfTestAllowMoves = moves; Config.Save(); }
        var spend = Config.SelfTestAllowSpend;
        if (ImGui.Checkbox("Allow tests that buy (small amounts)", ref spend)) { Config.SelfTestAllowSpend = spend; Config.Save(); }
        if (Config.SelfTestAllowSpend)
        {
            ImGui.SetNextItemWidth(110);
            var cap = (int)Math.Clamp(Config.SelfTestSpendCap, 0, int.MaxValue);
            if (ImGui.InputInt("Gil limit for each buying test", ref cap, 0, 0)) { Config.SelfTestSpendCap = Math.Clamp(cap, 100, 1_000_000); Config.Save(); }
            var congested = Config.SelfTestCongestedWorld;
            if (ImGui.InputText("Congested world to test", ref congested, 32)) { Config.SelfTestCongestedWorld = congested.Trim(); Config.Save(); }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("For \"Congested world: skip it and buy elsewhere\", which runs only when ticked in Choose tests: "
                                 + "a world whose name is greyed out in the World Visit list right now.");
            var total = GameSelfTests.SpendSummary(Config.SelfTestAllowMoves, Config.SelfTestAllowSpend, Config.SelfTestSpendCap, Config.SelfTestLongOff);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Each buy a test makes stops before going over this, and each one gets the full amount: it is not "
                                 + "a budget for the whole run.\n" + total);
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 420);
            ImGui.TextDisabled(total);
            ImGui.PopTextWrapPos();
        }
        if (ImGui.Button("Reset sample items"))
        {
            Config.SelfTestItems = Configuration.DefaultSelfTestItems();
            sampleItemsText = string.Join('\n', Config.SelfTestItems);
            Config.Save();
        }
        ImGui.EndGroup();

        DrawLongTests(allTests);
        DrawSelection(allTests);

        var allowed = LongTests.ForRun(allTests.Where(t => t.AllowedBy(Config.SelfTestAllowMoves, Config.SelfTestAllowSpend)), Config.SelfTestLongOff);

        if (runner.IsRunning)
        {
            ImGui.TextColored(Info, $"Running: {runner.Current?.Test.Id ?? "…"}");
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) runner.Cancel();
        }
        else
        {
            if (ImGui.Button("Run offline tests"))
                _ = runner.RunAsync(allTests.Where(t => t.Kind == TestKind.Offline), "button: Run offline tests", RunContext(offlineOnly: true));
            ImGui.SameLine();
            // Read once: a click (or the check finishing on another thread) flips the flag mid-frame, and a
            // Begin/EndDisabled pair that reads it twice comes out unbalanced (an ImGui assert).
            var checking = gearChecking;
            if (checking)
                ImGui.BeginDisabled();
            if (ImGui.Button($"Run all allowed ({allowed.Count})"))
                _ = RunAllAllowed(allowed);
            ImGui.SameLine();
            var selected = SelectedRun(allTests);
            var noneTicked = selected.Count == 0;
            if (noneTicked)
                ImGui.BeginDisabled();
            if (ImGui.Button($"Run selected ({selected.Count})"))
                _ = RunSelected(selected);
            if (noneTicked)
                ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Check gear test"))
                _ = CheckGear();
            if (checking)
                ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Looks for cheap listed gear your current job can't wear, for the \"Buy gear your job can't wear\" test. Buys nothing.");
            ImGui.SameLine();
            var busy = plugin.Orders.IsBusy || plugin.Trips.IsBusy;
            if (busy) ImGui.TextColored(Warn, "An order or trip is running; in-game tests will skip.");
            if (checking)
                ImGui.TextColored(Info, "Checking the gear test...");
            else if (gearCheck is { SwitchJobs: false } gc)
                ImGui.TextWrapped($"Gear test: {gc.Answer}");
        }

        var results = runner.Results;
        if (results.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.Button("Copy results"))
                ImGui.SetClipboardText(SelfTestRunner.ResultsText(results));
            ImGui.TextUnformatted(SelfTestRunner.Summarize(results));
        }

        var shown = results.Count > 0
            ? results
            : allTests.Select(t => new TestResult { Test = t }).ToList();

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY;
        if (!ImGui.BeginTable("##selfTests", 5, flags, new Vector2(0, 0)))
            return;
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Area", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("Test", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("Result", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();
        foreach (var r in shown)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var (label, color) = r.Status switch
            {
                TestStatus.Passed => ("pass", Good),
                TestStatus.Warning => ("warn", Warn),
                TestStatus.Failed => ("FAIL", Bad),
                TestStatus.Skipped => ("skip", new Vector4(0.6f, 0.6f, 0.6f, 1f)),
                TestStatus.Running => ("…", Info),
                _ => (r.Test.Kind switch
                {
                    TestKind.Online => "online",
                    TestKind.MovesCharacter => "moves",
                    TestKind.SpendsGil => r.Test.AlsoMoves ? "moves, buys" : "buys",
                    _ => "",
                }, new Vector4(0.6f, 0.6f, 0.6f, 1f)),
            };
            ImGui.TextColored(color, label);
            ImGui.TableNextColumn();
            ImGui.TextDisabled(r.Test.Area);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(r.Test.Name);
            ImGui.TableNextColumn();
            if (r.Duration > TimeSpan.Zero)
                ImGui.TextDisabled(r.Duration.TotalSeconds < 1 ? $"{r.Duration.TotalMilliseconds:0} ms" : $"{r.Duration.TotalSeconds:0.0} s");
            ImGui.TableNextColumn();
            if (r.Status != TestStatus.NotRun && r.Message != "OK")
                ImGui.TextWrapped(r.Message);
            if (r.Notes.Count > 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join('\n', r.Notes.ToArray()));
            else if (r.Notes.Count > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("(i)");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join('\n', r.Notes.ToArray()));
            }
        }
        ImGui.EndTable();
    }

    /// <summary>One checkbox per slow test (on = included in "Run all allowed"), with a Run button for it alone.</summary>
    private void DrawLongTests(IReadOnlyList<SelfTest> allTests)
    {
        var runner = plugin.SelfTests;
        ImGui.TextDisabled("Long tests (untick to leave one out of \"Run all allowed\"; it shows as skipped):");
        foreach (var id in LongTests.Ids)
        {
            var test = allTests.FirstOrDefault(t => t.Id == id);
            if (test is null)
                continue;
            var on = !Config.SelfTestLongOff.Contains(id);
            if (ImGui.Checkbox($"{test.Name} ({LongTests.About(LongTests.Seconds(id, Config.SelfTestSeconds))})##long{id}", ref on))
            {
                Config.SelfTestLongOff.Remove(id);
                if (!on)
                    Config.SelfTestLongOff.Add(id);
                Config.Save();
            }
            if (id == LongTests.Tour && ImGui.IsItemHovered())
                ImGui.SetTooltip("Turned off, its unique-item and LootGoblin checks and the API buy still run once, on their own, at a board.");
            if (!runner.IsRunning && test.AllowedBy(Config.SelfTestAllowMoves, Config.SelfTestAllowSpend))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Run##run{id}"))
                    _ = runner.RunAsync(new[] { test }, $"button: Run {test.Name}", RunContext(offlineOnly: false)).ContinueWith(_ => SaveLongTimes());
            }
        }
    }

    /// <summary>
    /// The test tree: areas, their tests and the tests' parts, each with a box. An area's or a test's box ticks
    /// everything under it; "partly" marks one with only some of it ticked.
    /// </summary>
    private void DrawSelection(IReadOnlyList<SelfTest> tests)
    {
        if (!ImGui.CollapsingHeader($"Choose tests ({Config.SelfTestSelected.Count} ticked)"))
            return;
        var selected = Config.SelfTestSelected;
        var changed = false;
        if (ImGui.SmallButton("Select all")) { TestSelection.Set(selected, TestSelection.Leaves(tests), true); changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("Select none")) { selected.Clear(); changed = true; }
        ImGui.SameLine();
        var failed = TestSelection.Failed(plugin.SelfTests.Results);
        var noFailures = failed.Count == 0;
        if (noFailures)
            ImGui.BeginDisabled();
        if (ImGui.SmallButton($"Select failed from last run ({failed.Count})"))
        {
            selected.Clear();
            selected.AddRange(failed);
            changed = true;
        }
        if (noFailures)
            ImGui.EndDisabled();
        ImGui.TextDisabled("\"Run selected\" runs only what is ticked. Moving and buying still need their boxes above, and each buy keeps "
                           + "the gil limit; a ticked long test runs even when turned off under Long tests.");

        foreach (var area in tests.GroupBy(t => t.Area))
        {
            var areaLeaves = TestSelection.Leaves(area).ToList();
            changed |= GroupBox($"area:{area.Key}", areaLeaves, selected);
            if (!ImGui.TreeNode(GroupLabel(area.Key, $"area:{area.Key}", areaLeaves, selected)))
                continue;
            foreach (var t in area)
            {
                if (t.Parts.Count == 0)
                {
                    var on = selected.Contains(t.Id);
                    if (ImGui.Checkbox($"{t.Name}##sel{t.Id}", ref on)) { TestSelection.Set(selected, new[] { t.Id }, on); changed = true; }
                    continue;
                }
                var testLeaves = TestSelection.Leaves(t).ToList();
                changed |= GroupBox($"test:{t.Id}", testLeaves, selected);
                if (!ImGui.TreeNode(GroupLabel(t.Name, $"test:{t.Id}", testLeaves, selected)))
                    continue;
                foreach (var part in t.Parts)
                {
                    var key = TestSelection.Key(t, part);
                    var on = selected.Contains(key);
                    if (ImGui.Checkbox($"{part}##sel{key}", ref on)) { TestSelection.Set(selected, new[] { key }, on); changed = true; }
                }
                ImGui.TreePop();
            }
            ImGui.TreePop();
        }
        if (changed)
            Config.Save();
    }

    /// <summary>A box for a group of leaves, its tree node to follow on the same line. Returns whether it changed the selection.</summary>
    private static bool GroupBox(string id, List<string> leaves, List<string> selected)
    {
        var on = TestSelection.Of(leaves, selected) == TestSelection.State.On;
        var changed = ImGui.Checkbox($"##box{id}", ref on);
        if (changed)
            TestSelection.Click(selected, leaves);
        ImGui.SameLine();
        return changed;
    }

    private static string GroupLabel(string label, string id, List<string> leaves, List<string> selected)
        => $"{label}{(TestSelection.Of(leaves, selected) == TestSelection.State.Mixed ? " (partly)" : string.Empty)}##node{id}";

    /// <summary>The ticked tests for "Run selected": ticked overrides Long tests; moving and buying still need their opt-ins.</summary>
    private List<SelfTest> SelectedRun(IReadOnlyList<SelfTest> tests)
        => TestSelection.Gated(TestSelection.ForRun(tests, Config.SelfTestSelected), Config.SelfTestAllowMoves, Config.SelfTestAllowSpend);

    private async System.Threading.Tasks.Task RunSelected(List<SelfTest> run)
    {
        try
        {
            await plugin.SelfTests.RunAsync(run, "button: Run selected", RunContext(offlineOnly: false) + $"; selected: {TestSelection.Describe(run)}");
            SaveLongTimes();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Run selected failed");
            Logging.EmptorLog.Warn($"Run selected failed: {ex}");
        }
    }

    /// <summary>Keeps each long test's last real duration for its label.</summary>
    private void SaveLongTimes()
    {
        var runner = plugin.SelfTests;
        var changed = false;
        foreach (var r in runner.Results)
            if (LongTests.IsLong(r.Test.Id) && r.Test.RunParts is null
                && r.Status is TestStatus.Passed or TestStatus.Warning or TestStatus.Failed && r.Duration > TimeSpan.Zero)
            {
                Config.SelfTestSeconds[r.Test.Id] = Math.Round(r.Duration.TotalSeconds);
                changed = true;
            }
        if (changed)
            Config.Save();
    }

    private const string GearTestId = "Spends gil/Buy gear your job can't wear (capped)";

    /// <summary>The gear test's pre-check, at most 20 s; null when it couldn't finish.</summary>
    private async System.Threading.Tasks.Task<GameSelfTests.GearPrecheck?> CheckGear()
    {
        if (gearChecking)
            return null;
        gearChecking = true;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
            gearCheck = await GameSelfTests.CheckGearTest(Config.SelfTestSpendCap, Config.SelfTestAllowMoves, cts.Token);
        }
        catch (OperationCanceledException)
        {
            gearCheck = new("The gear pre-check took over 20 s; the test checks again when it runs.", false, null, null);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] gear pre-check failed");
            Logging.EmptorLog.Warn($"Gear pre-check failed: {ex}");
            gearCheck = new($"The gear pre-check failed: {ex.Message}", false, null, null);
        }
        finally
        {
            gearChecking = false;
        }
        return gearCheck;
    }

    /// <summary>With buying allowed, the gear pre-check first: its answer goes to the top of the tab and the run's start line.</summary>
    private async System.Threading.Tasks.Task RunAllAllowed(List<SelfTest> allowed)
    {
        try
        {
            var context = RunContext(offlineOnly: false);
            if (Config.SelfTestAllowSpend && allowed.Any(t => t.Id == GearTestId) && !Config.SelfTestLongOff.Contains(GearTestId))
            {
                if (await CheckGear() is { } pre)
                    context += $"; gear test: {pre.Answer}";
            }
            await plugin.SelfTests.RunAsync(allowed, "button: Run all allowed", context);
            SaveLongTimes();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Emptor] Run all allowed failed");
            Logging.EmptorLog.Warn($"Run all allowed failed: {ex}");
        }
    }

    /// <summary>The run's start line: build, opt-ins, gil limit, world. No character name, no paths.</summary>
    private string RunContext(bool offlineOnly)
    {
        var asm = typeof(Plugin).Assembly;
        var built = Plugin.BuildTime;
        var moves = !offlineOnly && Config.SelfTestAllowMoves;
        var spend = !offlineOnly && Config.SelfTestAllowSpend;
        var w = GameData.Worlds.CurrentWorld();
        return $"Emptor {asm.GetName().Version} built {built}; moves {(moves ? "on" : "off")}, buying {(spend ? "on" : "off")}; "
               + $"gil limit per buying test {Config.SelfTestSpendCap:N0}, {GameSelfTests.BuyingTestCount(moves, spend, Config.SelfTestLongOff)} buying test(s); "
               + $"world {w?.Name ?? "unknown"} ({w?.DcName ?? "?"})"
               + (offlineOnly || Config.SelfTestLongOff.Count == 0 ? string.Empty : $"; turned off: {string.Join(", ", Config.SelfTestLongOff)}");
    }
}
