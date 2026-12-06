using System;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace Emptor.GameData;

/// <summary>Where the player is in housing: ward, plot, apartment room, and house entrances.</summary>
public static class Housing
{
    /// <summary>EObjName rows of house entrances (the same ones Lifestream looks for).</summary>
    private static readonly uint[] EntranceDataIds = { 2002737, 2002739 };

    /// <summary>Warp row whose question is "Enter the estate hall?".</summary>
    private const uint EnterEstateWarp = 131148;

    public readonly record struct Place(bool Valid, int Ward, int Plot, int Room, bool Subdivision, bool Inside);

    /// <summary>1-based ward / plot / room from the game's housing manager (0 = not known).</summary>
    public static unsafe Place Current()
    {
        try
        {
            var h = HousingManager.Instance();
            if (h == null)
                return default;
            var ward = h->GetCurrentWard();
            if (ward < 0)
                return default;
            var plot = h->GetCurrentPlot();
            var inside = h->IsInside();
            // -128 / -127: an apartment in the main division / the subdivision.
            var apartment = plot is -128 or -127;
            var sub = apartment ? plot == -127 : h->GetCurrentDivision() == 2;
            return new Place(
                true,
                ward + 1,
                plot >= 0 ? plot + 1 : 0,
                apartment && inside ? h->GetCurrentRoom() : 0,
                sub,
                inside);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>Nearest targetable house entrance within <paramref name="range"/> yalms.</summary>
    public static IGameObject? NearestEntrance(float range)
    {
        var me = Plugin.ObjectTable.LocalPlayer?.Position;
        if (me is null)
            return null;
        return Plugin.ObjectTable
            .Where(o => o.IsTargetable && EntranceDataIds.Contains(o.BaseId))
            .Where(o => Vector3.Distance(me.Value, o.Position) <= range)
            .OrderBy(o => Vector3.Distance(me.Value, o.Position))
            .FirstOrDefault();
    }

    /// <summary>The game's "Enter the estate hall?" text, for matching the Yes/No prompt.</summary>
    public static string EnterPrompt()
    {
        try
        {
            return Plugin.DataManager.GetExcelSheet<Warp>().GetRowOrDefault(EnterEstateWarp)?.Question.ExtractText() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool IsEnterPrompt(string prompt)
    {
        var want = Normalize(EnterPrompt());
        return want.Length > 0 && Normalize(prompt).Contains(want, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
