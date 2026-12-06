using System.Reflection;
using System.Text.RegularExpressions;
using Dalamud.Game;
using Emptor.Buying;
using Emptor.Testing;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Issue 32: the purchase confirm prompt, over every Addon text in every client language.</summary>
internal static class GameDataConfirmPrompt
{
    private static readonly ClientLanguage[] Languages = { ClientLanguage.English, ClientLanguage.Japanese, ClientLanguage.German, ClientLanguage.French };

    // (node visible, parent visible): hidden, the plain prompt's hidden box that says visible, really shown.
    private static readonly (bool Node, bool Parent)[] BoxStates = { (false, false), (true, false), (true, true) };

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("ConfirmPrompt", "Every Addon text x checkbox x OK x dialog, all client languages", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var en = d.Sheet<Addon>();
            // Independent of ConfirmPrompt's row list: the rows whose English text is a can't-equip transaction prompt.
            var equipRows = en.Where(r => Regex.IsMatch(r.Text.ExtractText(), @"equip this item\.\s*Proceed with the transaction\?")).Select(r => r.RowId).ToList();
            var boxRow = en.Single(r => r.Text.ExtractText().StartsWith("Purchase despite being unable to equip", StringComparison.Ordinal)).RowId;
            ctx.Check(equipRows.Count >= 2, $"can't-equip prompts found in Addon: {TestContext.Names(equipRows)}");

            using var scope = GameDataHarness.Use(d);
            var cases = 0;
            foreach (var lang in Languages)
            {
                scope.Language = lang;
                var sheet = d.Sheet<Addon>(GameDataHarness.ToLumina(lang));
                var sheetPrompts = ConfirmPrompt.EquipPrompts();
                var box = ConfirmPrompt.EquipCheckBoxText();
                ctx.Equal(sheet.GetRow(boxRow).Text.ExtractText(), box, $"{lang}: checkbox label");
                var equipTexts = equipRows.Select(r => sheet.GetRow(r).Text.ExtractText()).ToList();
                var prompts = sheet.Select(r => r.Text.ExtractText()).ToList();
                cases += Table(ctx, lang.ToString(), prompts, equipTexts, sheetPrompts, box, new Random(32 + (int)lang));
            }
            ctx.Note($"{cases} prompt cases over {Languages.Length} languages.");
        }, "Equip prompts: OK greyed -> tick, enabled -> OK, in either dialog. Every other prompt: v0.2.14.0's decision, whatever the checkbox says.");

        yield return GeneralTests.T("ConfirmPrompt", "Generated prompts x checkbox x OK x dialog (fixture)", ctx =>
        {
            var rng = new Random(3232);
            var cases = 0;
            foreach (var lang in Languages)
            {
                var rows = GameDataConfirmPromptFixture.Rows.Where(r => r.Lang == lang).ToList();
                var equipTexts = rows.Where(r => r.Row != GameDataConfirmPromptFixture.CheckBoxRow).Select(r => r.Text).ToList();
                var box = rows.Single(r => r.Row == GameDataConfirmPromptFixture.CheckBoxRow).Text;
                // The sheet as ConfirmPrompt.EquipPrompts gives it: the prompt rows' texts, distinct.
                var sheetPrompts = equipTexts.Distinct().ToList();
                var prompts = Generated(rng, 3000).Concat(GameDataConfirmPromptFixture.Rows.Select(r => r.Text)).ToList();
                cases += Table(ctx, lang.ToString(), prompts, equipTexts, sheetPrompts, box, rng);
            }
            ctx.Note($"{cases} prompt cases.");
        }, "Every language's equip texts and label from the fixture, against each other and 3000 generated purchase / other prompts.");

        yield return GeneralTests.T("ConfirmPrompt", "Fixture still matches the game", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            using var scope = GameDataHarness.Use(d);
            foreach (var lang in Languages)
            {
                scope.Language = lang;
                var sheet = d.Sheet<Addon>(GameDataHarness.ToLumina(lang));
                foreach (var r in GameDataConfirmPromptFixture.Rows.Where(r => r.Lang == lang))
                    ctx.Equal(sheet.GetRow(r.Row).Text.ExtractText(), r.Text, $"{lang} Addon {r.Row}");
                var rows = GameDataConfirmPromptFixture.Rows.Where(r => r.Lang == lang && r.Row != GameDataConfirmPromptFixture.CheckBoxRow).Select(r => r.Text);
                ctx.Check(ConfirmPrompt.EquipPrompts().ToHashSet().SetEquals(rows.Where(t => t.Length > 0).Distinct()), $"{lang}: the fixture's prompt rows are ConfirmPrompt's rows");
                ctx.Equal(ConfirmPrompt.EquipCheckBoxText(), GameDataConfirmPromptFixture.Rows.Single(r => r.Lang == lang && r.Row == GameDataConfirmPromptFixture.CheckBoxRow).Text, $"{lang}: checkbox label row");
            }
        });
    }

    /// <summary>
    /// Every prompt x checkbox state x label x OK enabled, as both the first dialog (Classify) and the second
    /// (IsEquip, the only one MarketBuyRunner acts on after OK). Returns the case count.
    /// </summary>
    private static int Table(TestContext ctx, string lang, List<string> rawPrompts, List<string> equipRaw,
                             IReadOnlyCollection<string> sheetPrompts, string box, Random rng)
    {
        var looks = (Func<string, bool>)typeof(MarketBuyRunner).GetMethod("LooksLikePurchasePrompt", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate(typeof(Func<string, bool>));
        var equipTexts = equipRaw.Select(t => ConfirmPrompt.Normalize(Shown(t))).ToHashSet();
        foreach (var t in equipTexts)
            ctx.Check(sheetPrompts.Any(s => ConfirmPrompt.Normalize(s) == t), $"{lang}: can't-equip prompt \"{t}\" isn't recognised");
        var texts = rawPrompts.Select(Shown).Where(t => t.Length > 0).Distinct().ToList();
        var cases = 0;
        foreach (var prompt in texts)
        {
            var promptIsEquip = equipTexts.Contains(ConfirmPrompt.Normalize(prompt));
            var old = OldDecision(prompt);
            ctx.Check(looks(prompt) == OldLooksLikePurchasePrompt(prompt), $"{lang} \"{prompt}\": purchase-text test changed since v0.2.14.0");
            var other = texts[rng.Next(texts.Count)];
            foreach (var (node, parent) in BoxStates)
            {
                var shown = ConfirmPrompt.CheckBoxShown(node, parent);
                foreach (var label in new[] { "", box, other })
                {
                    // What GetYesNoState hands over: no label unless the box shows.
                    var cbText = shown ? label : string.Empty;
                    var equip = promptIsEquip || (node && parent && label == box);
                    var what = $"{lang} \"{prompt}\", checkbox node={node} parent={parent} label=\"{label}\"";
                    foreach (var ok in new[] { true, false })
                    {
                        var want = equip ? (ok ? ConfirmPrompt.Kind.Purchase : ConfirmPrompt.Kind.EquipCheckBox) : old;
                        var got = ConfirmPrompt.Classify(prompt, shown, cbText, ok, looks(prompt), sheetPrompts, box);
                        if (got != want)
                            throw new TestFailedException($"first dialog {what}, OK enabled={ok}: expected {want}" + (equip ? string.Empty : " (v0.2.14.0's decision)") + $", got {got}");
                        cases++;
                    }
                    if (ConfirmPrompt.IsEquip(prompt, shown, cbText, sheetPrompts, box) != equip)
                        throw new TestFailedException($"second dialog {what}: IsEquip should be {equip}");
                    cases++;
                }
            }
        }
        return cases;
    }

    // Purchase-like and other prompts: the words the v0.2.14.0 test keys on, in random cases and places.
    private static IEnumerable<string> Generated(Random rng, int n)
    {
        string[] words = { "Purchase", "purchase", "PURCHASE", "buy", "Buy", "gil", "Gil", "for", "the", "item", "Discard", "Leave", "duty",
                           "x99", "1,234", "Proceed", "transaction", "equip", "?", "Bronze Ingot", "Do", "not", "show", "again" };
        for (var i = 0; i < n; i++)
        {
            var len = rng.Next(1, 9);
            var parts = Enumerable.Range(0, len).Select(_ => words[rng.Next(words.Length)]);
            yield return string.Join(rng.Next(4) == 0 ? "\n" : " ", parts);
        }
    }

    // As GetYesNoState reads the prompt node.
    private static string Shown(string s) => s.Replace("\n", " ", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Trim();

    // ---- v0.2.14.0 (e6b2e88) MarketBuyRunner, kept as the oracle ----

    private static ConfirmPrompt.Kind OldDecision(string promptText)
        => OldLooksLikePurchasePrompt(promptText) ? ConfirmPrompt.Kind.Purchase : ConfirmPrompt.Kind.Other;

    private static bool OldLooksLikePurchasePrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return text.Contains("purchase", StringComparison.OrdinalIgnoreCase)
               || (text.Contains("buy", StringComparison.OrdinalIgnoreCase) && text.Contains("gil", StringComparison.OrdinalIgnoreCase));
    }
}
