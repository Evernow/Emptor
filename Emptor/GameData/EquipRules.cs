using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Lumina.Excel.Sheets;

namespace Emptor.GameData;

/// <summary>Whether the current job can wear an item: the game's ClassJobCategory and equip level.</summary>
public static class EquipRules
{
    // ClassJobCategory's job columns, in ClassJob row order (ADV = 0, GLA = 1, ... PCT = 42, BST = 43).
    // Lumina names BST's column "Unknown0".
    private static readonly PropertyInfo[] JobColumns = typeof(ClassJobCategory).GetProperties()
        .Where(p => p.PropertyType == typeof(bool) && (!p.Name.StartsWith("Unknown", StringComparison.Ordinal) || p.Name == "Unknown0"))
        .OrderBy(p => p.MetadataToken)
        .ToArray();

    /// <summary>The job is in the item's category and at or above its equip level.</summary>
    public static bool CanEquip(bool jobInCategory, int levelEquip, int playerLevel) => jobInCategory && playerLevel >= levelEquip;

    /// <summary>The column a job reads, e.g. 19 -> "PLD". For the self-test.</summary>
    public static string ColumnName(uint jobId) => jobId < JobColumns.Length ? JobColumns[jobId].Name : string.Empty;

    public static bool JobInCategory(ClassJobCategory category, uint jobId)
        => jobId < JobColumns.Length && (bool)JobColumns[jobId].GetValue(category)!;

    /// <summary>The current job and level, e.g. (19 "paladin", 100). Null when not logged in.</summary>
    public static (uint JobId, string Job, int Level)? CurrentJob()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me is null)
            return null;
        return (me.ClassJob.RowId, me.ClassJob.Value.Name.ExtractText(), me.Level);
    }

    /// <summary>Gear this character can't wear on that job and level: job, level, or race/sex. False for anything that isn't gear.</summary>
    public static bool CantWear(uint jobId, int level, uint itemId)
    {
        var item = Plugin.DataManager.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        if (item is not { } it || it.EquipSlotCategory.RowId == 0 || it.ClassJobCategory.RowId == 0)
            return false;
        return Emptor.Testing.CantEquipGear.CantWear(JobInCategory(it.ClassJobCategory.Value, jobId), it.LevelEquip, level, RaceAllows(it.EquipRestriction.RowId));
    }

    /// <summary>The item's race/sex rule (EquipRaceCategory) allows this character. Row 1 is everyone.</summary>
    public static bool RaceAllows(uint equipRaceCategory)
    {
        if (equipRaceCategory <= 1)
            return true;
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me is null || Plugin.DataManager.GetExcelSheet<EquipRaceCategory>().GetRowOrDefault(equipRaceCategory) is not { } rule)
            return true;
        return RaceAllows(rule, me.Customize[0], me.Customize[1] == 1);
    }

    /// <summary>The rule allows this race (1-based, Customize[0]) and sex.</summary>
    public static bool RaceAllows(EquipRaceCategory rule, byte race, bool female)
    {
        var races = new[] { rule.Hyur, rule.Elezen, rule.Lalafell, rule.Miqote, rule.Roegadyn, rule.AuRa, rule.Hrothgar, rule.Viera };
        return race >= 1 && race <= races.Length && races[race - 1] && (female ? rule.Female : rule.Male);
    }

    /// <summary>Every class and job this character has levelled: (ClassJob id, name, level).</summary>
    public static unsafe List<(uint Id, string Name, int Level)> UnlockedJobs()
    {
        var list = new List<(uint, string, int)>();
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        if (ps == null)
            return list;
        foreach (var cj in Plugin.DataManager.GetExcelSheet<ClassJob>())
        {
            if (cj.RowId == 0 || cj.ExpArrayIndex < 0 || cj.ExpArrayIndex >= ps->ClassJobLevels.Length)
                continue;
            var level = ps->ClassJobLevels[cj.ExpArrayIndex];
            if (level > 0)
                list.Add((cj.RowId, cj.Name.ExtractText(), level));
        }
        return list;
    }
}
