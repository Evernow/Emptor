using System;

namespace Emptor.Planning;

/// <summary>The game lets a character hold only one of a unique item.</summary>
public static class UniqueRules
{
    /// <summary>
    /// How many of a unique item can still be bought: at most one, none when one
    /// is already held. A wanted quantity of 0 (a read-only listing check) stays 0.
    /// </summary>
    public static int Cap(int wanted, int held) => wanted <= 0 ? wanted : Math.Min(wanted, Math.Max(0, 1 - held));

    /// <summary>Why a unique item's quantity was lowered, or null when it wasn't.</summary>
    public static string? Note(string name, int wanted, int held)
    {
        var cap = Cap(wanted, held);
        if (cap == wanted)
            return null;
        return cap == 0
            ? $"{name} is unique and you already have one, so it is skipped."
            : $"{name} is unique: you can hold only one, so it buys 1 instead of {wanted}.";
    }
}
