using Dalamud.Game;

namespace Emptor.Tests.General;

/// <summary>
/// The Addon rows of the "can't equip" purchase prompts (1939, 1962, 2436, 2437, 11502, 11503) and their checkbox
/// label (11504) in the four client languages, as Addon.Text.ExtractText() gives them; extracted 2026-12-06.
/// Checked against the game by "ConfirmPrompt/Fixture still matches the game" whenever game files are present.
/// </summary>
internal static class GameDataConfirmPromptFixture
{
    public const uint CheckBoxRow = 11504;

    public static readonly (ClientLanguage Lang, uint Row, string Text)[] Rows =
    {
        (ClientLanguage.Japanese, 1939, "\u5C02\u7528\u88C5\u5099\u306E\u305F\u3081\u3001\u3053\u306E\u30A2\u30A4\u30C6\u30E0\u3092\u88C5\u5099\u3059\u308B\u3053\u3068\u306F\u3067\u304D\u307E\u305B\u3093\u304C\u8CFC\u5165\u3057\u307E\u3059\u304B\uFF1F"),
        (ClientLanguage.Japanese, 1962, "\u30AF\u30E9\u30B9\u3084\u30EC\u30D9\u30EB\u3001\u88C5\u5099\u72B6\u614B\u304C\u3042\u308F\u306A\u3044\u305F\u3081\u3053\u306E\u30A2\u30A4\u30C6\u30E0\u3092\u88C5\u5099\u3059\u308B\u3053\u3068\u306F\u3067\u304D\u307E\u305B\u3093\u3002\u8CFC\u5165\u3057\u307E\u3059\u304B\uFF1F"),
        (ClientLanguage.Japanese, 2436, "\u30AF\u30E9\u30B9\u3084\u30EC\u30D9\u30EB\u3001\u88C5\u5099\u72B6\u614B\u304C\u3042\u308F\u306A\u3044\u305F\u3081\u3053\u306E\u30A2\u30A4\u30C6\u30E0\u3092\u88C5\u5099\u3059\u308B\u3053\u3068\u306F\u3067\u304D\u307E\u305B\u3093\u3002\u4EA4\u63DB\u3057\u307E\u3059\u304B\uFF1F"),
        (ClientLanguage.Japanese, 2437, "\u5C02\u7528\u88C5\u5099\u306E\u305F\u3081\u3001\u3053\u306E\u30A2\u30A4\u30C6\u30E0\u3092\u88C5\u5099\u3059\u308B\u3053\u3068\u306F\u3067\u304D\u307E\u305B\u3093\u304C\u4EA4\u63DB\u3057\u307E\u3059\u304B\uFF1F"),
        (ClientLanguage.Japanese, 11502, "\u30AF\u30E9\u30B9\u3084\u30EC\u30D9\u30EB\u3001\u88C5\u5099\u72B6\u614B\u304C\u3042\u308F\u306A\u3044\u305F\u3081\u3053\u306E\u30A2\u30A4\u30C6\u30E0\u3092\u88C5\u5099\u3059\u308B\u3053\u3068\u306F\u3067\u304D\u307E\u305B\u3093\u3002\u8CFC\u5165\u3057\u307E\u3059\u304B\uFF1F"),
        (ClientLanguage.Japanese, 11503, "\u5C02\u7528\u88C5\u5099\u306E\u305F\u3081\u3001\u3053\u306E\u30A2\u30A4\u30C6\u30E0\u3092\u88C5\u5099\u3059\u308B\u3053\u3068\u306F\u3067\u304D\u307E\u305B\u3093\u304C\u8CFC\u5165\u3057\u307E\u3059\u304B\uFF1F"),
        (ClientLanguage.Japanese, 11504, "\u88C5\u5099\u3067\u304D\u306A\u304F\u3066\u3082\u8CFC\u5165\u3059\u308B"),
        (ClientLanguage.English, 1939, "You will never be able to equip this item.\u000D\u000AProceed with the transaction?"),
        (ClientLanguage.English, 1962, "You currently cannot equip this item.\u000D\u000AProceed with the transaction?"),
        (ClientLanguage.English, 2436, "You cannot currently equip this item.\u000D\u000AProceed with the transaction?"),
        (ClientLanguage.English, 2437, "You will never be able to equip this item.\u000D\u000AProceed with the transaction?"),
        (ClientLanguage.English, 11502, "You cannot currently equip this item.\u000D\u000AProceed with the transaction?"),
        (ClientLanguage.English, 11503, "You will never be able to equip this item.\u000D\u000AProceed with the transaction?"),
        (ClientLanguage.English, 11504, "Purchase despite being unable to equip."),
        (ClientLanguage.German, 1939, "Du wirst diesen Gegenstand nie anlegen k\u00F6nnen. Trotzdem kaufen?"),
        (ClientLanguage.German, 1962, "Du erf\u00FCllst nicht die Voraussetzungen zum Anlegen dieses Gegenstands. Trotzdem kaufen?"),
        (ClientLanguage.German, 2436, "Du erf\u00FCllst nicht die Voraussetzungen zum Anlegen dieses Gegenstands. Trotzdem kaufen?"),
        (ClientLanguage.German, 2437, "Du wirst diesen Gegenstand nie anlegen k\u00F6nnen. Trotzdem kaufen?"),
        (ClientLanguage.German, 11502, "Du kannst den Gegenstand momentan nicht anlegen, da du nicht die richtige Klasse/Job bzw. Stufe hast.\u000D\u000ATrotzdem fortfahren?"),
        (ClientLanguage.German, 11503, "Du kannst den Gegenstand nicht anlegen.\u000D\u000ATrotzdem fortfahren?"),
        (ClientLanguage.German, 11504, "Fortfahren"),
        (ClientLanguage.French, 1939, "Vous ne pourrez jamais vous \u00E9quiper de cet objet. Continuer\u00A0?"),
        (ClientLanguage.French, 1962, "Vous ne pouvez pas vous \u00E9quiper de cet objet. Continuer\u00A0?"),
        (ClientLanguage.French, 2436, "Votre classe/niveau ou \u00E9tat ne vous permet pas de vous \u00E9quiper de cet objet.\u000D\u000AProc\u00E9der tout de m\u00EAme \u00E0 l'\u00E9change\u00A0?"),
        (ClientLanguage.French, 2437, "Vous ne pourrez pas vous \u00E9quiper de cet objet.\u000D\u000AProc\u00E9der quand m\u00EAme \u00E0 l'\u00E9change\u00A0?"),
        (ClientLanguage.French, 11502, "Votre classe, job, niveau ou \u00E9tat ne vous permet pas de vous \u00E9quiper de cet objet.\u000D\u000AProc\u00E9der tout de m\u00EAme \u00E0 l'achat\u00A0?"),
        (ClientLanguage.French, 11503, "Vous ne pourrez pas vous \u00E9quiper de cet objet.\u000D\u000AProc\u00E9der quand m\u00EAme \u00E0 l'achat\u00A0?"),
        (ClientLanguage.French, 11504, "Confirmer"),
    };
}
