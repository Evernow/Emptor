using Emptor.Buying;
using Emptor.GameData;
using Emptor.Testing;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Congested worlds: the game's refusal is recognised, and a world that refused stays out of plans.</summary>
internal static class WorldCongestionTests
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Congestion", "Every watched LogMessage row is a World-congestion refusal", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var sheet = d.Sheet<LogMessage>();
            foreach (var id in WorldCongestion.MessageIds)
            {
                var text = sheet.GetRowOrDefault(id)?.Text.ExtractText() ?? "";
                ctx.Check(text.Contains("World", StringComparison.Ordinal) && text.Contains("congestion", StringComparison.OrdinalIgnoreCase),
                    $"LogMessage {id} is \"{text}\", not a World-congestion message (rows renumbered?)");
            }
            var missed = sheet.Where(r => r.Text.ExtractText() is var t
                                          && t.Contains("World", StringComparison.Ordinal)
                                          && t.Contains("congestion", StringComparison.OrdinalIgnoreCase)
                                          && !WorldCongestion.MessageIds.Contains(r.RowId))
                .Select(r => $"{r.RowId} \"{r.Text.ExtractText()}\"").ToList();
            ctx.Check(missed.Count == 0, $"World-congestion messages not watched: {string.Join("; ", missed)}");
        });

        yield return GeneralTests.T("Congestion", "On-request self-tests never run in \"Run all allowed\", and run when ticked", ctx =>
        {
            var registry = GameSelfTests.Everything().ToList();
            foreach (var id in LongTests.OnRequest)
            {
                var t = registry.SingleOrDefault(x => x.Id == id);
                ctx.Check(t is not null, $"on-request test \"{id}\" isn't in the registry (renamed?)");
                if (t is null)
                    continue;
                foreach (var moves in new[] { false, true })
                    foreach (var spend in new[] { false, true })
                    {
                        var all = LongTests.ForRun(registry.Where(x => x.AllowedBy(moves, spend)), new List<string>());
                        ctx.Check(all.All(x => x.Id != id), $"{id}: in \"Run all allowed\" (moves={moves}, spend={spend})");
                    }
                var picked = TestSelection.Gated(TestSelection.ForRun(registry, new List<string> { id }), true, true);
                ctx.Check(picked.Count == 1 && picked[0].Id == id && picked[0].SkipReason is null, $"{id}: ticked alone, it doesn't run");
                ctx.Check(!t.AllowedBy(false, true) && !t.AllowedBy(false, false), $"{id}: runs without the move opt-in");
                if (t.Kind == TestKind.SpendsGil)
                    ctx.Check(!t.AllowedBy(true, false), $"{id}: spends gil without the buy opt-in");
            }
            var offline = registry.Where(x => x.Kind == TestKind.Offline).Select(x => x.Id);
            ctx.Check(!offline.Intersect(LongTests.OnRequest).Any(), "an on-request test runs with \"Run offline tests\"");
        });

        yield return GeneralTests.T("Congestion", "A world that turned a visit away is left out of every plan for an hour", ctx =>
        {
            IpcHarness.Install();
            WorldCongestion.Clear();
            try
            {
                var balmung = Worlds.Resolve("Balmung")!;
                var other = Worlds.Resolve("Halicarnassus")!;
                var now = DateTime.UtcNow;
                ctx.Check(!TripPlanningService.OptionsFor(new TripRequest()).ExcludedWorldIds.Contains(balmung.Id),
                    "a world that never refused is excluded");

                WorldCongestion.Refused(balmung.Id, now);
                var o = TripPlanningService.OptionsFor(new TripRequest());
                ctx.Check(o.ExcludedWorldIds.Contains(balmung.Id), "a world that just refused a visit is still planned");
                ctx.Check(!o.ExcludedWorldIds.Contains(other.Id), "another world is excluded too");
                ctx.Check(WorldCongestion.IsAvoided(balmung.Id, now + WorldCongestion.Remember - TimeSpan.FromSeconds(1)),
                    "the refusal is forgotten before the hour is up");
                ctx.Check(!WorldCongestion.IsAvoided(balmung.Id, now + WorldCongestion.Remember),
                    "the refusal is never forgotten");

                WorldCongestion.Refused(balmung.Id, now - WorldCongestion.Remember);
                ctx.Check(!TripPlanningService.OptionsFor(new TripRequest()).ExcludedWorldIds.Contains(balmung.Id),
                    "a refusal over an hour old still excludes the world");

                var text = MarketBuyRunner.CongestedText(balmung.Name, recent: false);
                ctx.Check(text.Contains(balmung.Name, StringComparison.Ordinal) && text.Contains("congest", StringComparison.Ordinal),
                    $"the failure reason doesn't name the world and congestion: \"{text}\"");
            }
            finally
            {
                WorldCongestion.Clear();
            }
        });
    }
}
