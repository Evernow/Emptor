using System;
using System.Linq;

namespace Emptor.Logging;

/// <summary>Small wording helpers for log lines. Pure.</summary>
public static class LogText
{
    /// <summary>"State - message" with the state in words, or just the message when it only restates the state ("QuantityMet" / "Quantity met.").</summary>
    public static string StateAndReason(string state, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return Capital(Readable(state)) + ".";
        // A reason that already starts by saying the state ("No listings for this item.") stands alone.
        var said = Squash(message);
        return said.StartsWith(Squash(state), StringComparison.Ordinal) || said.StartsWith(Squash(Readable(state)), StringComparison.Ordinal)
            ? message
            : $"{Capital(Readable(state))} - {message}";
    }

    /// <summary>
    /// An enum or game-condition name in words for a log line (never for API replies):
    /// "OccupiedInEvent" -> "you're busy (talking to an NPC, a menu or a cutscene)".
    /// </summary>
    public static string Readable(string state) => state switch
    {
        "QuantityMet" => "quantity met",
        "PriceExceeded" => "price above the limit",
        "NoListings" => "no listings",
        "BudgetExceeded" => "over the gil budget",
        "Overshoot" => "only stacks bigger than needed",
        "PromptMismatch" => "unexpected game prompt",
        "Indeterminate" => "purchase result unclear",
        "ItemUnresolved" => "item not found",
        "OpenFailed" => "the board didn't open",
        "SearchFailed" => "the search failed",
        "NoBoardInZone" => "no board in this zone",
        "TravelFailed" => "travel failed",
        "UniqueHeld" => "unique item already held",
        "InCombat" => "you're in combat",
        "Occupied" or "Occupied30" => "you're busy (a window or an action is in the way)",
        "OccupiedInEvent" => "you're busy (talking to an NPC, a menu or a cutscene)",
        "OccupiedInQuestEvent" => "you're in a quest event",
        "Crafting" => "you're crafting",
        "Gathering" => "you're gathering",
        _ => Words(state),
    };

    /// <summary>"BetweenAreas" -> "between areas".</summary>
    private static string Words(string s)
    {
        if (s.Length == 0 || s.Any(c => c == ' '))
            return s;
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i]) && !char.IsUpper(s[i - 1]))
                sb.Append(' ');
            sb.Append(char.ToLowerInvariant(s[i]));
        }
        return sb.ToString();
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Squash(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
