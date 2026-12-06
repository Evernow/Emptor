using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;

namespace Emptor.Buying;

/// <summary>What the confirm dialog after Emptor's own purchase click is asking.</summary>
public static class ConfirmPrompt
{
    public enum Kind
    {
        /// <summary>Not a purchase prompt: answer No and stop.</summary>
        Other,
        /// <summary>A purchase prompt: press OK.</summary>
        Purchase,
        /// <summary>"You cannot currently equip this item": OK stays greyed out until its checkbox is ticked.</summary>
        EquipCheckBox,
    }

    // Addon rows: "You cannot currently equip this item. / will never be able to equip..." in their
    // market board (11502/11503) and shop (2436/2437, 1962/1939) forms; 11504 is the checkbox label.
    private static readonly uint[] EquipPromptRows = { 11502, 11503, 2436, 2437, 1962, 1939 };
    private const uint EquipCheckBoxRow = 11504;

    private static List<string>? equipPrompts;
    private static string? equipCheckBox;

    /// <summary>The equip prompts in the client language.</summary>
    public static IReadOnlyList<string> EquipPrompts()
        => equipPrompts ??= EquipPromptRows.Select(AddonText).Where(s => s.Length > 0).Distinct().ToList();

    /// <summary>"Purchase despite being unable to equip." in the client language.</summary>
    public static string EquipCheckBoxText() => equipCheckBox ??= AddonText(EquipCheckBoxRow);

    private static string AddonText(uint row)
    {
        try
        {
            return Plugin.DataManager.GetExcelSheet<Addon>().GetRowOrDefault(row)?.Text.ExtractText() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// The equip prompt is recognised by the game's own text (the prompt, or the label of a checkbox that is
    /// really showing) in any client language; it needs ticking only while OK is greyed out. Every other
    /// prompt is decided as before, whatever its checkbox node says: the plain purchase prompt has a hidden
    /// one that still reports visible.
    /// </summary>
    public static Kind Classify(string prompt, bool checkBoxShown, string checkBoxText, bool yesEnabled, bool looksLikePurchase,
                                IReadOnlyCollection<string> sheetPrompts, string sheetCheckBox)
    {
        if (IsEquip(prompt, checkBoxShown, checkBoxText, sheetPrompts, sheetCheckBox))
            return yesEnabled ? Kind.Purchase : Kind.EquipCheckBox;
        return looksLikePurchase ? Kind.Purchase : Kind.Other;
    }

    /// <summary>
    /// The "can't equip" prompt, by the game's own text. The game shows it as a second dialog, right after
    /// OK on the plain purchase prompt; nothing else matches, so no other dialog is ever touched.
    /// </summary>
    public static bool IsEquip(string prompt, bool checkBoxShown, string checkBoxText,
                               IReadOnlyCollection<string> sheetPrompts, string sheetCheckBox)
    {
        var p = Normalize(prompt);
        return sheetPrompts.Any(s => s.Length > 0 && Normalize(s) == p)
               || (sheetCheckBox.Length > 0 && checkBoxShown && Normalize(checkBoxText) == Normalize(sheetCheckBox));
    }

    /// <summary>The checkbox shows only when its node and its parent are both visible.</summary>
    public static bool CheckBoxShown(bool nodeVisible, bool parentVisible) => nodeVisible && parentVisible;

    public static string Normalize(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
