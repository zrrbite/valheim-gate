using System.Collections.Generic;
using System.Linq;
using ICanShowYouTheWorld.RunMode;

/// <summary>
/// Zen's journal (phase 2): the stages the world's keys open, quest progress from baselines, moments once
/// each with a gap, and the per-character record's text, which has to survive junk and a later build.
/// </summary>
static class ZenJournalTests
{
    public static void Run()
    {
        TableTests();
        StageTests();
        ProgressTests();
        ViewTests();
        MomentTests();
        HoldTests();
        RecordTests();
    }

    static bool SafeId(string id) =>
        !string.IsNullOrEmpty(id) && id.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-');

    static void TableTests()
    {
        var stageIds = ZenJournal.Stages.Select(s => s.Id).ToList();
        Check.That(stageIds.Distinct().Count() == stageIds.Count, "Zen stage ids are unique");
        Check.That(ZenJournal.Stages[0].OpensWith == null, "the Meadows stage is always open");
        Check.That(ZenJournal.Stages.Skip(1).All(s => s.OpensWith != null && s.OpensWith.StartsWith("defeated_")),
            "every later stage opens with a boss key");
        Check.That(ZenJournal.Stages.All(s => !string.IsNullOrEmpty(s.Road) && !string.IsNullOrEmpty(s.Title) &&
                                              !string.IsNullOrEmpty(s.LivedIn)),
            "every stage has a road line, a title and a name for its last line");
        Check.That(ZenJournal.Stages.All(s => ZenJournal.QuestsOf(s.Id).Count() >= 2),
            "every stage has quests");
        Check.That(!ZenJournal.Stages.Any(s => s.Road.Contains("torn spirit")),
            "the Plains road names the fuling totem, not Yagluth's own drop (the Torn Spirit)");

        var ids = ZenJournal.Quests.Select(q => q.Id).ToList();
        Check.That(ids.Distinct().Count() == ids.Count, "Zen quest ids are unique");
        Check.That(ids.All(SafeId), "Zen quest ids fit a comma list and a customData key (a-z, 0-9, '-')");
        Check.That(ZenJournal.Quests.All(q => stageIds.Contains(q.Stage)), "every quest belongs to a stage");
        Check.That(ZenJournal.Quests.All(q => q.Count > 0f && !string.IsNullOrEmpty(q.Param) &&
                                              !string.IsNullOrEmpty(q.Title) && !string.IsNullOrEmpty(q.How)),
            "every quest has a count, a parameter, a title and a how-line");
        Check.That(ZenJournal.Quests.All(q => q.Reward == ZenJournal.DefaultReward),
            "every quest names a reward, the boon pool by default");

        Check.That(ZenJournal.Quests.Where(q => q.Kind == ZenQuestKind.Condition).All(q =>
        {
            ZenJournal.SplitCondition(q.Param, out string name, out string arg);
            return ZenJournal.Conditions.Contains(name) && (arg == null || ZenJournal.BiomeNames.Contains(arg));
        }), "every condition quest names a known condition (and a known biome)");
        Check.That(ZenJournal.Quests.Where(q => q.Kind == ZenQuestKind.State).All(q => ZenJournal.IsKnownState(q.Param)),
            "every state quest names a reading the game side has");
        Check.That(ZenJournal.Quests.Where(q => q.Kind == ZenQuestKind.Built).All(q => ZenJournal.BuildCategories.Contains(q.Param)),
            "every built quest names a category the game side can recognise");

        // The things the spec's first draft and the HEARTH borrow had in common, kept once.
        Check.That(ZenJournal.Quests.Count(q => q.Kind == ZenQuestKind.Tame && q.Param == "Boar") == 1, "one 'tame a boar'");
        Check.That(ZenJournal.Quests.Count(q => q.Param == "FishCaught" && q.Count == 1f) == 1, "one 'first fish'");
        Check.That(ZenJournal.Quests.Count(q => q.Param == "Sleep" && q.Count == 1f) == 1, "one 'sleep a night'");
        Check.That(ZenJournal.Quests.Where(q => q.FromHearth).All(q => q.Stage == "meadows" || q.Stage == "blackforest"),
            "the borrowed HEARTH quests sit in the Meadows and the Black Forest");
        Check.That(ZenJournal.Quests.Count(q => q.FromHearth) == 11, "eleven HEARTH steps were borrowed");

        // Picked, not the HarvestBerry / HarvestMushroom / HarvestCrop stats: those are prefab data.
        Check.That(!ZenJournal.StatNames().Any(n => n.StartsWith("Harvest")),
            "no quest leans on a Harvest* stat, which only prefab data raises");
        Check.That(!ZenJournal.StatNames().Contains("FoodEaten"), "no quest counts FoodEaten, which counts refused meals");
        Check.That(ZenJournal.CreatureNames().All(n => n != ZenJournal.AnyCreature), "'any creature' is not a creature name");
        Check.That(ZenJournal.SkillNames().SequenceEqual(new[] { "Fishing" }), "the only skill read is fishing");

        var momentIds = ZenJournal.Moments.Select(m => m.Id).ToList();
        Check.That(momentIds.Distinct().Count() == momentIds.Count && momentIds.All(SafeId), "Zen moment ids are unique and safe");
        Check.That(ZenJournal.Moments.All(m => !string.IsNullOrEmpty(m.Line)), "every moment has a line");
        var lands = ZenJournal.Moments.Where(m => m.Id.StartsWith("land-")).ToList();
        Check.That(lands.Count >= 7 && lands.All(m => ZenJournal.BiomeNames.Contains(m.Key) && m.Param == "InBiome:" + m.Key),
            "each 'new land' moment names a real biome as its key");
        Check.That(lands.Single(m => m.Key == "Ocean").Raven == false, "the ocean's line is not the raven's: he cannot land on water");
        var gods = ZenJournal.Moments.Where(m => m.Kind == ZenMomentKind.KeyAppears).ToList();
        Check.That(gods.All(m => m.Key != null && m.Key.StartsWith("defeated_") && m.Raven),
            "each god moment names its key and is the raven's");
        Check.That(ZenJournal.Stages.Skip(1).All(s => gods.Any(g => g.Key == s.OpensWith)),
            "every god whose fall opens a stage has a moment");
        Check.That(ZenJournal.BiomesNamed().All(b => ZenJournal.BiomeNames.Contains(b)), "every biome named resolves to a known name");
    }

    static void StageTests()
    {
        var none = ZenJournal.OpenStages(null);
        Check.That(none.Count == 1 && none[0].Id == "meadows", "a new world opens the Meadows only");

        var eik = ZenJournal.OpenStages(new[] { "defeated_eikthyr" });
        Check.That(eik.Select(s => s.Id).SequenceEqual(new[] { "meadows", "blackforest" }), "Eikthyr's key opens the Black Forest");
        Check.That(ZenJournal.FurthestOpen(new[] { "defeated_eikthyr" }).Id == "blackforest", "and its road is the furthest");

        var shouted = ZenJournal.OpenStages(new[] { "DEFEATED_EIKTHYR", "defeated_gdking" });
        Check.That(shouted.Count == 3, "keys are read ignoring case, as the game does since 1.0.32");

        var skipped = ZenJournal.OpenStages(new[] { "defeated_bonemass" });
        Check.That(skipped.Select(s => s.Id).SequenceEqual(new[] { "meadows", "blackforest", "swamp", "mountains" }),
            "a god skipped does not hide the stages before the furthest one");

        var all = ZenJournal.OpenStages(ZenJournal.Stages.Where(s => s.OpensWith != null).Select(s => s.OpensWith)
                                         .Concat(new[] { "nomap", "unrelated" }));
        Check.That(all.Count == ZenJournal.Stages.Count && all.Last().Id == "after", "every key opens every stage; others are ignored");

        var done = new HashSet<string>(ZenJournal.QuestsOf("swamp").Select(q => q.Id));
        Check.That(ZenJournal.StageComplete("swamp", done), "a stage with every quest done is complete");
        done.Remove(done.First());
        Check.That(!ZenJournal.StageComplete("swamp", done), "one quest short is not complete");
        Check.That(!ZenJournal.StageComplete("nowhere", done), "an unknown stage is never complete");
    }

    static void ProgressTests()
    {
        Check.That(ZenJournal.Progress(ZenQuestKind.Stat, null, 500f, 20f) == 0f,
            "a stat quest with no baseline has made no progress (a lifetime total is not progress)");
        Check.That(ZenJournal.Progress(ZenQuestKind.Stat, 500f, 512f, 20f) == 12f, "a stat quest counts from its baseline");
        Check.That(ZenJournal.Progress(ZenQuestKind.Picked, 3f, 40f, 20f) == 20f, "progress is capped at the count");
        Check.That(ZenJournal.Progress(ZenQuestKind.Stat, 10f, 4f, 5f) == 0f, "a reading below the baseline is no progress");
        Check.That(ZenJournal.Progress(ZenQuestKind.Have, null, 3f, 5f) == 3f, "a have quest reads what is carried, no baseline");
        Check.That(ZenJournal.Progress(ZenQuestKind.Tame, 99f, 1f, 1f) == 1f, "a tame quest ignores any baseline");
        Check.That(ZenJournal.Progress(ZenQuestKind.State, null, 3f, 3f) == 3f, "a state quest reads the player now");
        Check.That(ZenJournal.Progress(ZenQuestKind.Stat, 0f, null, 5f) == 0f, "an unreadable stat is no progress");
        Check.That(ZenJournal.Progress(ZenQuestKind.Stat, 0f, float.NaN, 5f) == 0f, "a NaN reading is no progress");

        Check.That(ZenJournal.Reached(ZenQuestKind.Stat, 100f, 101f, 1f), "one more sleep than the baseline is reached");
        Check.That(!ZenJournal.Reached(ZenQuestKind.Stat, 100f, 100f, 1f), "the baseline itself is not");
        Check.That(ZenJournal.Reached(ZenQuestKind.Stat, 0f, 2999.99999f, 3000f), "a float a hair short of the count is reached");

        Check.That(ZenJournal.NeedsBaseline(null, 12f), "no baseline yet: take one");
        Check.That(!ZenJournal.NeedsBaseline(10f, 12f), "a baseline below the reading stands");
        Check.That(ZenJournal.NeedsBaseline(50f, 12f), "a baseline above the reading (stats reset) is taken again");
        Check.That(!ZenJournal.NeedsBaseline(null, null), "nothing to take a baseline from: wait");
        Check.That(ZenJournal.UsesBaseline(ZenQuestKind.Stat) && ZenJournal.UsesBaseline(ZenQuestKind.Picked) &&
                   !ZenJournal.UsesBaseline(ZenQuestKind.Have) && !ZenJournal.UsesBaseline(ZenQuestKind.Built),
            "only Stat and Picked count from a baseline");

        var berries = ZenJournal.QuestById("mw-berries");
        Check.That(ZenJournal.ProgressText(berries, 12f) == "12 / 20", "progress reads '12 / 20'");
        var voyage = ZenJournal.QuestById("pl-voyage");
        Check.That(ZenJournal.ProgressText(voyage, 1234f) == "1.2 / 3 km", "the voyage reads in km");
        Check.That(ZenJournal.ProgressText(ZenJournal.QuestById("mw-boar"), 0f) == "", "a one-off quest shows no count");

        Check.That(ZenJournal.QuestDoneLine(ZenJournal.QuestById("mw-supper")) == "Journal: Supper.", "the quest line");
        Check.That(ZenJournal.StageDoneLine(ZenJournal.StageById("meadows")) == "That's the Meadows well lived in.", "the stage line");

        var two = ZenJournal.DoneLines(new[] { ZenJournal.QuestById("mw-supper") }, new[] { ZenJournal.StageById("meadows") });
        Check.That(two.SequenceEqual(new[] { "Journal: Supper.", "That's the Meadows well lived in." }),
            "a few done at once: a line each, the stage last");
        var many = ZenJournal.DoneLines(ZenJournal.QuestsOf("meadows").ToList(), new[] { ZenJournal.StageById("meadows") });
        Check.That(many.Count == 1 && many[0] == $"Journal: {ZenJournal.QuestsOf("meadows").Count()} entries, and 1 land well lived in.",
            "a lived-in world found all at once is one line, not a dozen");
        Check.That(ZenJournal.DoneLines(null, null).Count == 0, "nothing done, nothing said");
    }

    static void ViewTests()
    {
        var open = ZenJournal.OpenStages(new[] { "defeated_eikthyr" });
        var done = new HashSet<string> { "mw-boar" };
        var progress = new Dictionary<string, float> { ["mw-berries"] = 7f, ["bf-mushrooms"] = 2f };
        var view = ZenJournal.BuildView(open, done, progress);

        Check.That(view.Count == 2 && view[0].Stage.Id == "blackforest" && view[1].Stage.Id == "meadows",
            "the page shows the furthest stage first");
        var boar = view[1].Quests.Single(q => q.Quest.Id == "mw-boar");
        Check.That(boar.Done && boar.ProgressText == "", "a done quest is ticked, with no count");
        var berries = view[1].Quests.Single(q => q.Quest.Id == "mw-berries");
        Check.That(!berries.Done && berries.ProgressText == "7 / 20", "an open quest shows its reading");
        Check.That(view[0].Quests.Select(q => q.Quest.Id).SequenceEqual(ZenJournal.QuestsOf("blackforest").Select(q => q.Id)),
            "quests keep the table's order");
        Check.That(ZenJournal.BuildView(null, null, null).Count == 0, "nothing open, nothing drawn");
    }

    static void MomentTests()
    {
        var heard = new HashSet<string> { "rested" };
        Check.That(ZenJournal.MomentMayShow("first-light", heard, 100f, null, 10f), "the first moment of a session may come");
        Check.That(!ZenJournal.MomentMayShow("rested", heard, 100f, null, 10f), "a moment heard never comes again");
        Check.That(!ZenJournal.MomentMayShow("first-light", heard, 100f + 599f, 100f, 10f), "not inside the gap");
        Check.That(ZenJournal.MomentMayShow("first-light", heard, 100f + 600f, 100f, 10f), "after the gap");
        Check.That(ZenJournal.MomentMayShow("first-light", heard, 101f, 100f, 0f), "a zero gap is no gap");
        Check.That(!ZenJournal.MomentMayShow("first-light", heard, 9999f, null, -1f), "a negative gap switches moments off");

        Check.That(ZenJournal.Rose(3f, 4f) && !ZenJournal.Rose(4f, 4f) && !ZenJournal.Rose(null, 4f),
            "a rise needs an earlier reading; a first reading is not a rise");

        var appeared = ZenJournal.KeysAppeared(new[] { "defeated_eikthyr" }, new[] { "DEFEATED_EIKTHYR", "defeated_gdking" });
        Check.That(appeared.SequenceEqual(new[] { "defeated_gdking" }), "only new keys appear, ignoring case");

        Check.That(ZenJournal.RavenKey("god-eikthyr") == "icsytw_zen_god-eikthyr", "the raven's key is fixed per moment");

        Check.That(ZenJournal.IsSunrise(0.25f) && ZenJournal.IsSunrise(0.3f) && !ZenJournal.IsSunrise(0.4f) && !ZenJournal.IsSunrise(0.2f),
            "sunrise: from 0.25 (waking lands exactly there) for a few minutes");
        Check.That(ZenJournal.IsSunset(0.7f) && ZenJournal.IsSunset(0.75f) && !ZenJournal.IsSunset(0.6f) && !ZenJournal.IsSunset(0.8f),
            "sunset: the last few minutes before 0.75");

        ZenJournal.SplitCondition("InBiome:Swamp", out string name, out string arg);
        Check.That(name == "InBiome" && arg == "Swamp", "a condition splits into its name and biome");
        ZenJournal.SplitCondition("FireSitNight", out name, out arg);
        Check.That(name == "FireSitNight" && arg == null, "a bare condition has no argument");
    }

    static void HoldTests()
    {
        var holds = new ZenHolds();
        Check.That(holds.Update("fire", true, 10f) == 0f, "a condition starts holding at zero");
        Check.That(holds.Update("fire", true, 13f) == 3f && !holds.Held("fire", 13f), "three seconds is not yet held");
        Check.That(holds.Update("fire", true, 15f) == 5f && holds.Held("fire", 15f), "five seconds is held");
        holds.Update("fire", false, 16f);
        Check.That(!holds.Held("fire", 30f) && holds.Update("fire", true, 31f) == 0f, "stopping resets the hold");
        holds.Update("rain", true, 0f);
        holds.Clear();
        Check.That(!holds.Held("rain", 100f), "clearing forgets every hold");

        holds.Update("rain", true, 0f);
        holds.Update("high", true, 0f);
        holds.RetainOnly(new HashSet<string> { "high" });
        Check.That(holds.Held("high", 10f) && holds.Update("rain", true, 3600f) == 0f,
            "a condition not asked about this poll is forgotten, not held from an hour ago");
    }

    static void RecordTests()
    {
        var ids = ZenJournal.ParseIds(" mw-bed,,mw-boar , mw-bed,from-a-later-build, ");
        Check.That(ids.SequenceEqual(new[] { "mw-bed", "mw-boar", "from-a-later-build" }),
            "ids parse past blanks, spaces and repeats, and unknown ids are kept");
        Check.That(ZenJournal.FormatIds(ids) == "mw-bed,mw-boar,from-a-later-build", "and format back as they were");
        Check.That(ZenJournal.ParseIds(null).Count == 0 && ZenJournal.ParseIds("").Count == 0, "nothing parses to nothing");
        Check.That(ZenJournal.FormatIds(new[] { "a", null, " ", "b,c", "a" }) == "a", "formatting drops junk and anything with a comma");

        Check.That(ZenJournal.ParseNumber("12.5") == 12.5f, "a baseline reads in invariant culture");
        Check.That(ZenJournal.ParseNumber("12,5") == null, "a comma decimal is junk, not 125");
        Check.That(ZenJournal.ParseNumber("NaN") == null && ZenJournal.ParseNumber("Infinity") == null && ZenJournal.ParseNumber("x") == null,
            "NaN, infinity and junk read as missing");
        Check.That(ZenJournal.ParseNumber(ZenJournal.FormatNumber(1234.567f)) == 1234.567f, "a baseline round-trips exactly");
        Check.That(ZenJournal.BaselineKey("mw-berries") == "ICSYTW_zen_base_mw-berries", "one key per baseline");
    }
}
