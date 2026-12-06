using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Logging;
using Emptor.Planning;

namespace Emptor.Gui;

/// <summary>The "Settings" tab: travel regions, trip defaults, advanced switches.</summary>
public sealed partial class ConfigWindow
{
    private string excludedWorldsText = string.Empty;
    private bool excludedWorldsLoaded;
    private long logBytes = -1;
    private DateTime logBytesAt;
    private bool logBytesBusy;
    private string? logExportNote;

    private void DrawSettings()
    {
        // ---- regions -------------------------------------------------------
        ImGui.TextUnformatted("Travel regions");
        ImGui.TextDisabled("Where trips, the world picker and \"travel regions\" price lookups may go.");
        var home = Worlds.HomeWorld();
        if (home is null)
        {
            ImGui.TextDisabled("Log in to choose regions.");
        }
        else
        {
            foreach (var regionId in RegionRules.GameAllowed(home.RegionId))
            {
                var name = RegionRules.NameOf(regionId);
                var isHome = regionId == home.RegionId;
                var on = isHome || Config.TravelRegions.Contains(name, StringComparer.OrdinalIgnoreCase);
                if (isHome) ImGui.BeginDisabled();
                if (ImGui.Checkbox($"{name}{(isHome ? " (home)" : string.Empty)}##region{regionId}", ref on) && !isHome)
                {
                    Config.TravelRegions.RemoveAll(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase));
                    if (on) Config.TravelRegions.Add(name);
                    Config.Save();
                }
                if (isHome) ImGui.EndDisabled();
                ImGui.SameLine();
            }
            ImGui.NewLine();
            if (home.RegionId is RegionRules.NorthAmerica or RegionRules.Europe)
                ImGui.TextDisabled("North America ↔ Europe travel opened on 1 December 2026; Square Enix calls it temporary.");
        }

        ImGui.Separator();

        // ---- trip defaults ------------------------------------------------
        ImGui.TextUnformatted("Shopping trips");

        ImGui.SetNextItemWidth(160);
        var preset = (int)Config.TripPreset;
        if (Combo("Route style##setPreset", PresetLabels, ref preset)) { Config.TripPreset = (TripPreset)preset; Config.Save(); }

        ImGui.TextDisabled("Custom route style:");
        ImGui.SetNextItemWidth(110);
        var same = (int)Math.Clamp(Config.HopCostSameRegion, 0, int.MaxValue);
        if (ImGui.InputInt("Gil a hop in your region must save##hopSame", ref same, 0, 0)) { Config.HopCostSameRegion = Math.Max(0, same); Config.Save(); }
        ImGui.SetNextItemWidth(110);
        var cross = (int)Math.Clamp(Config.HopCostCrossRegion, 0, int.MaxValue);
        if (ImGui.InputInt("Gil a hop to another region must save##hopCross", ref cross, 0, 0)) { Config.HopCostCrossRegion = Math.Max(0, cross); Config.Save(); }
        ImGui.SetNextItemWidth(110);
        var minutes = Config.MaxTripMinutes;
        if (ImGui.InputInt("Max trip time in minutes (0 = no limit)##maxTripMin", ref minutes, 0, 0)) { Config.MaxTripMinutes = Math.Clamp(minutes, 0, 24 * 60); Config.Save(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Worlds that would push the estimated trip (travel, buying and the way back) past this are left out.\nHow many worlds a trip visits otherwise follows the hop costs, so long lists can visit more.");

        ImGui.SetNextItemWidth(110);
        var tol = Config.PriceTolerancePercent;
        if (ImGui.InputInt("Pay up to this % over the planned price##tol", ref tol, 0, 0)) { Config.PriceTolerancePercent = Math.Clamp(tol, 0, 500); Config.Save(); }
        ImGui.SetNextItemWidth(110);
        var age = Config.MaxListingAgeHours;
        if (ImGui.InputInt("Ignore Universalis listings older than (hours)##age", ref age, 0, 0)) { Config.MaxListingAgeHours = Math.Clamp(age, 0, 24 * 30); Config.Save(); }
        ImGui.SetNextItemWidth(110);
        var tax = (int)Math.Round(Config.MarketTaxPercent);
        if (ImGui.InputInt("Market tax % used for planning##tax", ref tax)) { Config.MarketTaxPercent = Math.Clamp(tax, 0, 50); Config.Save(); }
        ImGui.SetNextItemWidth(110);
        var replans = Config.MaxReplans;
        if (ImGui.InputInt("Re-plans when listings are gone##replans", ref replans, 0, 0)) { Config.MaxReplans = Math.Clamp(replans, 0, 10); Config.Save(); }

        var sub = Config.SubtractInventory;
        if (ImGui.Checkbox("Subtract what's in my bags from pasted lists##setSub", ref sub)) { Config.SubtractInventory = sub; Config.Save(); }

        ImGui.SetNextItemWidth(260);
        var end = (int)Config.TripEndLocation;
        if (Combo("When a trip ends##setEnd", EndLabels, ref end)) { Config.TripEndLocation = (TripEndLocation)end; Config.Save(); }
        if (Config.TripEndLocation is TripEndLocation.Home or TripEndLocation.FreeCompany or TripEndLocation.Apartment)
            ImGui.TextDisabled("Uses Lifestream's /li home, /li fc or /li apartment.");
        if (Config.TripEndLocation == TripEndLocation.StartLocation)
        {
            ImGui.SetNextItemWidth(110);
            var walk = Config.ReturnWalkYalms;
            if (ImGui.InputInt("Walk back to the exact spot, up to (yalms, 0 = don't)##retWalk", ref walk, 0, 0)) { Config.ReturnWalkYalms = Math.Clamp(walk, 0, 500); Config.Save(); }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("After teleporting back, walk the last stretch to where you stood when the trip started,\nif it's within this distance of where the teleport lands.");
            ImGui.SetNextItemWidth(260);
            var fb = (int)Config.ReturnFallback;
            if (Combo("If it can't get back there##retFallback", ReturnFallbackLabels, ref fb)) { Config.ReturnFallback = (Emptor.Planning.ReturnFallback)fb; Config.Save(); }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Emptor first tries the exact place, then the closest aetheryte, then the aetheryte the game links\nto that area, then the cheapest teleport from where you started. This is the last step after all that.");
        }

        if (!excludedWorldsLoaded)
        {
            excludedWorldsText = string.Join(", ", Config.ExcludedWorlds);
            excludedWorldsLoaded = true;
        }
        ImGui.SetNextItemWidth(320);
        if (ImGui.InputTextWithHint("Never visit these worlds##excl", "e.g. Gilgamesh, Ravana", ref excludedWorldsText, 512))
        {
            Config.ExcludedWorlds = excludedWorldsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            Config.Save();
        }
        var unknown = Config.ExcludedWorlds.Where(w => Worlds.Resolve(w) is null).ToList();
        if (unknown.Count > 0)
            ImGui.TextColored(Bad, $"Unknown world(s): {string.Join(", ", unknown)}");

        ImGui.Separator();

        DrawLogFiles();

        ImGui.Separator();

        // ---- advanced ------------------------------------------------------
        if (ImGui.TreeNode("Advanced##advanced"))
        {
            var show = Config.ShowSelfTests;
            if (ImGui.Checkbox("Show the Self-test tab", ref show)) { Config.ShowSelfTests = show; Config.Save(); }
            ImGui.TextDisabled("Built-in checks for every Emptor feature, for troubleshooting and bug reports.");
            ImGui.TreePop();
        }
    }

    private void DrawLogFiles()
    {
        ImGui.TextUnformatted("Log files");
        var o = EmptorLog.Options;
        if (o is null)
        {
            ImGui.TextDisabled("The log file isn't running.");
            return;
        }
        if (!logBytesBusy && DateTime.UtcNow - logBytesAt > TimeSpan.FromSeconds(10))
        {
            logBytesBusy = true;
            Task.Run(() =>
            {
                try { logBytes = Retention.TotalBytes(o); }
                catch { logBytes = -1; }
                logBytesAt = DateTime.UtcNow;
                logBytesBusy = false;
            });
        }
        ImGui.TextDisabled(logBytes < 0
            ? "Logs and captures: counting..."
            : $"Logs and captures: {logBytes / (1024.0 * 1024.0):0.0} MB of {o.CapBytes / (1024 * 1024)} MB (oldest files go first).");
        if (ImGui.Button("Open log folder##logs"))
        {
            try
            {
                Directory.CreateDirectory(o.Folder);
                Process.Start(new ProcessStartInfo { FileName = o.Folder, UseShellExecute = true });
            }
            catch (Exception ex) { logExportNote = $"Couldn't open the folder: {ex.Message}"; }
        }
        ImGui.SameLine();
        if (ImGui.Button("Export last 24 h as text##logs"))
        {
            logExportNote = "Exporting...";
            Task.Run(() =>
            {
                try
                {
                    var path = LogFiles.ExportText(o.Folder, TimeSpan.FromHours(24), DateTime.UtcNow);
                    logExportNote = path is null ? "No log files yet." : $"Saved {Path.GetFileName(path)} in the log folder.";
                }
                catch (Exception ex) { logExportNote = $"Export failed: {ex.Message}"; }
            });
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Writes the last day of the log as one .txt next to the log files, for sharing.");
        if (logExportNote is { } note)
            ImGui.TextDisabled(note);
    }
}
