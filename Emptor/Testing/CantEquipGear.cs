using System;
using System.Collections.Generic;
using System.Linq;

namespace Emptor.Testing;

/// <summary>
/// The "can't equip" self-test's gear list and its pure decisions: which listed gear a job can't wear,
/// which job to suggest when every listed piece fits, and when the API buy already covered the test.
/// </summary>
public static class CantEquipGear
{
    // Two jobs' gear, so every job has some it can't wear: GLA/PLD swords (no one else) and BSM tools
    // (no gladiator or paladin). The best sellers of each, from a 2026-12-05 survey of crafted, tradeable,
    // non-unique gear at equip level <= 50: Universalis daily NQ sales summed over North-America, Europe,
    // Japan and Oceania, lowest NQ listing <= 300 gil. Few items keep the pre-check to one small request.
    public static readonly (uint Id, string Category)[] List =
    {
        (1602, "GLA PLD"), // Bronze Bastard Sword, lv 5, 5.3/day, lowest <= 130 gil
        (1627, "GLA PLD"), // Elm Macuahuitl, lv 28, 4.5/day, lowest <= 25 gil
        (1604, "GLA PLD"), // Ash Macuahuitl, lv 10, 2.4/day, lowest <= 36 gil
        (2341, "BSM"), // Bronze Cross-pein Hammer, lv 8, 4.7/day, lowest <= 94 gil
        (2355, "BSM"), // Amateur's File, lv 5, 1.8/day, lowest <= 30 gil
        (2342, "BSM"), // Amateur's Cross-pein Hammer, lv 11, 1.1/day, lowest <= 198 gil
    };

    /// <summary>Wrong job, too low, or the race/sex rule says no.</summary>
    public static bool CantWear(bool jobInCategory, int levelEquip, int playerLevel, bool raceAllows)
        => !(raceAllows && Emptor.GameData.EquipRules.CanEquip(jobInCategory, levelEquip, playerLevel));

    /// <summary>
    /// A job to switch to: unlocked, not the current one, and unable to wear at least one of the listed
    /// items. The highest-level one wins (it's the one most likely played). Null when none qualifies.
    /// </summary>
    public static string? SuggestJob(IEnumerable<(uint Id, string Name, int Level)> unlocked, uint currentJob,
                                     IReadOnlyCollection<uint> listed, Func<uint, int, uint, bool> cantWear)
        => unlocked.Where(j => j.Id != currentJob && j.Level > 0 && listed.Any(i => cantWear(j.Id, j.Level, i)))
            .OrderByDescending(j => j.Level).ThenBy(j => j.Id)
            .Select(j => j.Name).FirstOrDefault();

    public static string SwitchMessage(string suggested, string currentJob)
        => $"Switch to {suggested} to run this test: the only cheap gear listed here is gear your {currentJob} can wear.";

    /// <summary>The API buy bought gear this job can't wear, and Emptor ticked the dialog: the gear test is covered.</summary>
    public sealed record ApiBuy(string RunId, uint ItemId, string Name, int Ticked);

    public static ApiBuy? LastApiBuy { get; set; }

    public static bool CanReuse(ApiBuy? buy, string? runId) => buy is { Ticked: > 0 } && runId is not null && buy.RunId == runId;
}
