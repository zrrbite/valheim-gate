using System;
using System.Collections.Generic;
using System.Linq;
using ICanShowYouTheWorld.RunMode;

static class ZenBoonsTests
{
    public static void Run()
    {
        PoolTests();
        EngineTests();
        HeldRecordTests();
        CountAndFlagTests();
        LoanRecordTests();
        LedgerTests();
        KeenToolsTests();
        FittingRecordTests();
    }

    static void FittingRecordTests()
    {
        var state = new ShipFittingState { Sail = 2, Hull = 1, WindHorn = 1, Ward = 3, FireTar = 0 };
        string raw = ZenBoons.FormatFittings(state);
        Check.That(raw == "Sail:2,Hull:1,WindHorn:1,Ward:3", "fittings are written by NAME, bare ones left out");

        var back = ZenBoons.ParseFittings(raw);
        Check.That(back.Sail == 2 && back.Hull == 1 && back.WindHorn == 1 && back.Ward == 3 && back.FireTar == 0,
            "and read back exactly");

        var junk = ZenBoons.ParseFittings("sail:9,Hull:x,Ward:-1,FireTar:1,Sail:1,Kraken:2,3:1,WindHorn");
        Check.That(junk.Sail == 3 && junk.Hull == 0 && junk.Ward == 0 && junk.FireTar == 1 && junk.WindHorn == 0,
            "case is forgiven, a tier past the top is clamped, a duplicate keeps its first, junk and unknown names are dropped");
        Check.That(ZenBoons.FormatFittings(new ShipFittingState()) == "" && ZenBoons.FormatFittings(null) == "",
            "a bare ship writes nothing");
        var bare = ZenBoons.ParseFittings(null);
        Check.That(bare.Sail == 0 && bare.Hull == 0 && bare.Ward == 0 && bare.WindHorn == 0 && bare.FireTar == 0,
            "no record, a bare ship");
    }

    /// <summary>
    /// A stand-in for RunService.DefaultBoons (game-side, so not compiled here): every id the spec names, the excluded
    /// general boons, and a few way boons, with the saga's ClassIds and gates where they matter to the deal.
    /// </summary>
    static List<BoonDefinition> SagaPool()
    {
        var pool = new List<BoonDefinition>();
        foreach (var id in ZenBoons.Dealt)
            pool.Add(new BoonDefinition { Id = id, Display = id, IsPassive = id != "wind" && id != "ember" && id != "way" && id != "mend" && id != "farsight" });
        foreach (var id in ZenBoons.Excluded)
            pool.Add(new BoonDefinition { Id = id, Display = id, IsPassive = true });
        pool.Add(new BoonDefinition { Id = "brother", ClassId = "hunter", Display = "Packbrother", CooldownSeconds = 240f });
        pool.Add(new BoonDefinition { Id = "bonecaller", ClassId = "volva", Display = "Bonecaller", CooldownSeconds = 120f });
        pool.Add(new BoonDefinition { Id = "hirdman", ClassId = "huskarl", Display = "Hirdman", IsPassive = true });
        pool.First(d => d.Id == "miner").MinBosses = 1;
        pool.First(d => d.Id == "coldblood").MinBosses = 2;
        return pool;
    }

    static void PoolTests()
    {
        Check.That(ZenBoons.Dealt.Count == 23, "Zen deals twenty-three boons (the spec's twenty-four less Stuffed)");
        Check.That(ZenBoons.Dealt.Distinct().Count() == ZenBoons.Dealt.Count, "no boon is listed twice");
        Check.That(!ZenBoons.Dealt.Intersect(ZenBoons.Excluded).Any(), "nothing is both dealt and excluded");
        Check.That(!ZenBoons.Dealt.Contains(ZenBoons.Packbrother), "Packbrother is never on the dealt list (granted only)");
        foreach (var id in new[] { "windfall", "stoker", "slowburn", "forgefed", "kindling", "study", "bounty", "stuffed" })
            Check.That(ZenBoons.Excluded.Contains(id) && !ZenBoons.Dealt.Contains(id), $"{id} is out of Zen's deal");

        var pool = ZenBoons.Pool(SagaPool());
        var ids = pool.Select(d => d.Id).ToList();
        Check.That(ids.Count == 24 && ZenBoons.Dealt.All(ids.Contains) && ids.Contains("brother"),
            "Zen's pool is the dealt boons and Packbrother");
        Check.That(!ids.Intersect(ZenBoons.Excluded).Any(), "no excluded boon reaches Zen's pool");
        Check.That(!ids.Contains("bonecaller") && !ids.Contains("hirdman"), "no other way boon reaches Zen's pool");
        Check.That(pool.First(d => d.Id == "brother").ClassId != null, "Packbrother keeps its way, so the wheel never deals it");

        var doubled = SagaPool();
        doubled.Add(new BoonDefinition { Id = "fleet", Display = "second fleet" });
        doubled.Add(null);
        Check.That(ZenBoons.Pool(doubled).Count(d => d.Id == "fleet") == 1 && ZenBoons.Pool(doubled).First(d => d.Id == "fleet").Display == "fleet",
            "a duplicate id keeps its first definition; nulls are skipped");
        Check.That(ZenBoons.Pool(null).Count == 0, "no source pool, no Zen pool");

        var missing = ZenBoons.MissingFrom(SagaPool().Where(d => d.Id != "farsight"));
        Check.That(missing.Count == 1 && missing[0] == "farsight", "the self-check names a dealt id the saga's pool lost");
    }

    static void EngineTests()
    {
        var engine = new BoonEngine(ZenBoons.Pool(SagaPool()), new Random(7), 45f);

        bool dealtWrong = false;
        for (int i = 0; i < 200; i++)
        {
            engine.ClearOffer();
            engine.CreateOffer();
            foreach (var d in engine.CurrentOffer)
                if (!ZenBoons.Dealt.Contains(d.Id)) dealtWrong = true;
        }
        Check.That(!dealtWrong, "Zen's engine only ever deals from the dealt list (never Packbrother)");

        engine.ClearOffer();
        Check.That(engine.Grant("brother") && engine.Held.Any(h => h.Def.Id == "brother"), "Packbrother is reachable through Grant");
        Check.That(!engine.Grant("windfall"), "an excluded boon cannot even be granted: it is not in Zen's pool");

        engine.DefeatedBosses = 0;
        bool gated = false;
        for (int i = 0; i < 200; i++)
        {
            engine.ClearOffer();
            engine.CreateOffer();
            if (engine.CurrentOffer.Any(d => d.Id == "miner" || d.Id == "coldblood")) gated = true;
        }
        Check.That(!gated, "MinBosses gates Zen's deal from the world's boss count");

        // Run the pool dry: every dealable boon held.
        var dry = new BoonEngine(ZenBoons.Pool(SagaPool()), new Random(1), 45f) { DefeatedBosses = 9 };
        Check.That(dry.CanDeal, "a fresh Zen engine can deal");
        dry.RestoreHeld(ZenBoons.Dealt.Select(id => new KeyValuePair<string, float>(id, 0f)));
        Check.That(!dry.CanDeal, "with every dealt boon held, nothing is dealable");
        dry.CreateOffer();
        Check.That(dry.CurrentOffer.Count == 0 && dry.OffersWaiting == 0, "and an offer dealt anyway is empty, owing nothing");

        // CanDeal agrees with CreateOffer under the gate.
        var gate = new BoonEngine(new List<BoonDefinition> { new BoonDefinition { Id = "coldblood", MinBosses = 2 } }, new Random(1), 45f);
        Check.That(!gate.CanDeal, "a pool of gated boons cannot deal before its gods fall");
        gate.DefeatedBosses = 2;
        Check.That(gate.CanDeal, "and can once they have");
    }

    static void HeldRecordTests()
    {
        var held = new[] { new ZenHeldEntry("fleet", 0), new ZenHeldEntry("way", 2), new ZenHeldEntry("brother", 0) };
        string raw = ZenBoons.FormatHeld(held);
        Check.That(raw == "fleet,way:2,brother", "held boons are written as ids, with charges where there are any");

        var back = ZenBoons.ParseHeld(raw);
        Check.That(back.Count == 3 && back[1].Id == "way" && back[1].Charges == 2 && back[0].Charges == 0,
            "held boons read back with their charges");

        var junk = ZenBoons.ParseHeld(" fleet , ,way:x,way:5,:3,sharp:-2,fromthefuture:1,bad id");
        Check.That(junk.Count == 4, "blanks, empty ids and ids with spaces are dropped");
        Check.That(junk.First(h => h.Id == "way").Charges == 0, "unreadable charges read as 0, and a duplicate keeps its first");
        Check.That(junk.First(h => h.Id == "sharp").Charges == 0, "negative charges read as 0");
        Check.That(junk.Any(h => h.Id == "fromthefuture" && h.Charges == 1), "an id this build does not know is kept");

        Check.That(ZenBoons.ParseHeld(null).Count == 0 && ZenBoons.ParseHeld("").Count == 0, "no record, nothing held");
        Check.That(ZenBoons.FormatHeld(new[] { new ZenHeldEntry("a,b", 1), new ZenHeldEntry(null, 0), new ZenHeldEntry("ok", 0) }) == "ok",
            "an id the format cannot carry is never written");
    }

    static void CountAndFlagTests()
    {
        Check.That(ZenBoons.ParseCount(ZenBoons.FormatCount(3)) == 3, "offers waiting round-trip");
        Check.That(ZenBoons.FormatCount(0) == "", "no offers waiting writes nothing");
        Check.That(ZenBoons.ParseCount("junk") == 0 && ZenBoons.ParseCount("-4") == 0 && ZenBoons.ParseCount(null) == 0,
            "a junk or negative count reads as none");
        Check.That(ZenBoons.ParseCount("100000") == ZenBoons.MaxOffersWaiting, "a huge count is capped");

        Check.That(ZenBoons.ParseFlag(ZenBoons.FlagSet) && ZenBoons.ParseFlag(" true "), "the starting-kit flag reads back");
        Check.That(!ZenBoons.ParseFlag(null) && !ZenBoons.ParseFlag("0") && !ZenBoons.ParseFlag("yes please"),
            "anything else is no flag");

        Check.That(new[] { ZenBoons.HeldKey, ZenBoons.OffersKey, ZenBoons.LoansKey, ZenBoons.KitKey, ZenBoons.ShipKey }
                       .All(k => k.StartsWith("ICSYTW_zen_") && !k.StartsWith(ZenJournal.BaselinePrefix) &&
                                 k != ZenJournal.DoneKey && k != ZenJournal.HeardKey),
            "the powers' record keys are Zen's and collide with none of the journal's");
    }

    static void LoanRecordTests()
    {
        var loans = new[]
        {
            new ZenSkillLoan { Skill = "WoodCutting", Original = 10f, Level = 60f },
            new ZenSkillLoan { Skill = "Pickaxes", Original = 3.25f, Level = 50f },
        };
        string raw = ZenBoons.FormatLoans(loans);
        Check.That(raw == "WoodCutting:10:60,Pickaxes:3.25:50", "loans are written by skill NAME, original, level");

        var back = ZenBoons.ParseLoans(raw);
        Check.That(back.Count == 2 && back[1].Skill == "Pickaxes" && Math.Abs(back[1].Original - 3.25f) < 0.0001f &&
                   Math.Abs(back[1].Level - 50f) < 0.0001f, "loans read back exactly");

        var junk = ZenBoons.ParseLoans("Run:5:50,Run:1:2,Swim:50:50,Jump:-1:40,Blocking:NaN:50,Axes:1,Sneak:x:9,:1:2,Bows:2:30");
        Check.That(junk.Count == 2 && junk.Any(l => l.Skill == "Run" && l.Original == 5f) && junk.Any(l => l.Skill == "Bows"),
            "a loan that lent nothing, a negative or unreadable number and a short entry are dropped; a duplicate keeps its first");
        Check.That(ZenBoons.FormatLoans(new[] { new ZenSkillLoan { Skill = "Run", Original = 50f, Level = 40f } }) == "",
            "a loan below its original is never written");
        Check.That(ZenBoons.ParseLoans(null).Count == 0, "no record, no loans");
    }

    static void LedgerTests()
    {
        var ledger = new ZenSkillLedger();

        Check.That(!ledger.Lend("WoodCutting", 70f, 60f, out var none) && none == null && ledger.Count == 0,
            "nothing is lent to a skill already past the grant");

        Check.That(ledger.Lend("WoodCutting", 10f, 60f, out var write) && write == 60f, "a loan raises the skill to the grant");
        var loan = ledger.Entries.Single();
        Check.That(loan.Original == 10f && loan.Level == 60f, "and remembers what it was before");

        Check.That(!ledger.Lend("WoodCutting", 60f, 50f, out var lower) && lower == null && ledger.Entries.Single().Level == 60f,
            "a lower grant on a lent skill changes nothing");
        Check.That(ledger.Lend("WoodCutting", 60f, 80f, out var higher) && higher == 80f && ledger.Entries.Single().Original == 10f,
            "a higher grant raises the loan and keeps the first original");

        Check.That(ledger.Reapply("WoodCutting", 72f) == 80f, "after a death took levels, the loan goes straight back on");
        Check.That(ledger.Reapply("WoodCutting", 85f) == null, "a skill trained past its loan is left alone");
        Check.That(ledger.Reapply("Swim", 1f) == null, "a skill never lent is left alone");

        var lent = ledger.Entries.Single();
        Check.That(ZenSkillLedger.GiveBack(lent, 80f) == 10f, "given back untouched, the skill is its original again");
        Check.That(ZenSkillLedger.GiveBack(lent, 85f) == 15f, "levels earned on top of the loan are kept");
        Check.That(ZenSkillLedger.GiveBack(lent, 40f) == 10f, "and never drop below the original");

        // A record read back is the ledger's: a loan restored from it is not re-snapshotted from the boosted level.
        var fresh = new ZenSkillLedger();
        fresh.Load(ZenBoons.ParseLoans(ZenBoons.FormatLoans(ledger.Entries)));
        Check.That(!fresh.Lend("WoodCutting", 80f, 80f, out var again) && again == null && fresh.Entries.Single().Original == 10f,
            "re-applying a held boon over a restored ledger keeps the saved original");
        Check.That(fresh.Lend("WoodCutting", 55f, 80f, out var after) == false && after == null && fresh.Reapply("WoodCutting", 55f) == 80f,
            "a restored loan's level comes back through Reapply, not through a fresh snapshot");

        fresh.Clear();
        Check.That(fresh.Count == 0, "a cleared ledger holds nothing");
    }

    static void KeenToolsTests()
    {
        Check.That(WayRules.ToolProduct(1f, 2f) == 2f, "Keen tools alone doubles the tool channels");
        Check.That(Math.Abs(WayRules.ToolProduct(1.2f, 2f) - 2.4f) < 0.0001f, "and multiplies with the weapon boons");
        Check.That(WayRules.ToolProduct(1.5f, 2f) == WayRules.WeaponCeiling, "the product is capped at the ceiling");
        Check.That(WayRules.ToolProduct(WayRules.WeaponCeiling, 2f) == WayRules.WeaponCeiling, "a capped weapon product stays capped");
        Check.That(WayRules.ToolProduct(1.3f, 1f) == 1.3f, "with no Keen tools the tool channels follow the weapon product exactly");
        Check.That(WayRules.ToolProduct(1.3f, 0.5f) == 1.3f && WayRules.ToolProduct(1.3f, float.NaN) == 1.3f,
            "a factor below 1, or NaN, never weakens a tool");
    }
}
