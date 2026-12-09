using System.Collections.Generic;
using System.Linq;
using ICanShowYouTheWorld.RunMode;

static class ZenPlanTests
{
    public static void Run()
    {
        TogglesTests();
        WritesTests();
        ToggleOffTests();
        BlockerTests();
        FileTests();
    }

    static readonly ZenNumbers Numbers = new ZenNumbers
    {
        CarryWeight = 2f, Food = 0.5f, Stamina = 0.5f, MoveStamina = 0.5f, StaminaRegen = 1.5f,
        Resource = 2f, ToolDamage = 2f,
    };

    static IEnumerable<string> AllIds => ZenPlan.Toggles.Select(t => t.Id);

    static bool Has(List<ZenWrite> writes, string key, ZenKeyKind kind, float multiplier = 1f) =>
        writes.Any(w => w.Key == key && w.Kind == kind &&
                        (kind == ZenKeyKind.Flag || System.Math.Abs(w.Multiplier - multiplier) < 0.0001f));

    static void TogglesTests()
    {
        Check.That(ZenPlan.Toggles.Count == 10, "Zen has ten toggles (Plenty and Keen tools since phase 2b)");
        Check.That(ZenPlan.Toggles.All(t => t.DefaultOn), "every Zen toggle is on by default");
        Check.That(ZenPlan.Toggles.Select(t => t.Id).Distinct().Count() == 10, "toggle ids are unique");
        Check.That(ZenPlan.Toggles.All(t => !string.IsNullOrEmpty(t.Label) &&
                                            !string.IsNullOrEmpty(ZenPlan.Describe(t.Id, Numbers))),
            "every toggle has a label and a description");

        var defaults = ZenPlan.ReadToggles(null, null);
        Check.That(defaults.Count == 10 && defaults.Values.All(v => v), "no saved toggles reads as all on");

        var phase1 = ZenPlan.ReadToggles(
            new List<string> { ZenPlan.Peace, ZenPlan.SoftDeath, ZenPlan.OpenPortals, ZenPlan.LightPack,
                               ZenPlan.UnwornTools, ZenPlan.LongMeals, ZenPlan.EasyBreath, ZenPlan.KindWeather },
            new List<bool> { true, true, true, true, true, true, true, false });
        Check.That(phase1[ZenPlan.Plenty] && phase1[ZenPlan.KeenTools] && !phase1[ZenPlan.KindWeather],
            "a phase-1 state file reads the new toggles at their default, on, and keeps its own choices");

        var read = ZenPlan.ReadToggles(new List<string> { ZenPlan.Peace, "fromthefuture", ZenPlan.LongMeals },
                                       new List<bool> { false, false });
        Check.That(!read[ZenPlan.Peace] && read[ZenPlan.LongMeals] && !read.ContainsKey("fromthefuture"),
            "saved toggles are read as far as the lists agree; unknown ids are ignored");

        Check.That(ZenPlan.Describe(ZenPlan.LightPack, Numbers) == "Carry twice as much.",
            "Light pack's line is built from the configured number");
        Check.That(ZenPlan.Describe(ZenPlan.LightPack, new ZenNumbers { CarryWeight = 3f }) == "Carry three times as much.",
            "and follows the config when it changes");
        Check.That(ZenPlan.Describe(ZenPlan.LongMeals, Numbers) == "Food lasts twice as long.",
            "Long meals: food rate 0.5 is food lasting twice as long");
        Check.That(ZenPlan.Describe(ZenPlan.Plenty, Numbers) == "Trees, stone, ore and creatures give twice as much.",
            "Plenty's line is built from the configured number");
        Check.That(ZenPlan.Describe(ZenPlan.KeenTools, Numbers) == "Axes and pickaxes hit trees and rock twice as hard.",
            "Keen tools' line is built from the configured number");
        Check.That(ZenPlan.Describe(ZenPlan.KeenTools, new ZenNumbers { ToolDamage = 0.5f }) == "Axes and pickaxes hit as they always have.",
            "and says so plainly when the config asks for no more than the tools' own");
    }

    static void WritesTests()
    {
        var peace = ZenPlan.WritesFor(ZenPlan.Peace, Numbers);
        Check.That(peace.Count == 2 && Has(peace, "PassiveMobs", ZenKeyKind.Flag) && Has(peace, "EventRate", ZenKeyKind.Rate, ZenPlan.PeaceEventRate),
            "Peace: PassiveMobs flag and EventRate high (rarer), never 0");
        Check.That(ZenPlan.PeaceEventRate >= 100f,
            "Peace: EventRate is an interval multiplier, so 'no raids' is a large one; 0 would unleash standalone events");

        var soft = ZenPlan.WritesFor(ZenPlan.SoftDeath, Numbers);
        Check.That(soft.Count == 2 && Has(soft, "DeathKeepInventory", ZenKeyKind.Flag) &&
                   Has(soft, "SkillReductionRate", ZenKeyKind.Rate, 0f),
            "Soft death: DeathKeepInventory flag and SkillReductionRate 0");

        var portals = ZenPlan.WritesFor(ZenPlan.OpenPortals, Numbers);
        Check.That(portals.Count == 1 && Has(portals, "TeleportAll", ZenKeyKind.Flag), "Open portals: TeleportAll flag");

        var pack = ZenPlan.WritesFor(ZenPlan.LightPack, Numbers);
        Check.That(pack.Count == 1 && Has(pack, "CarryWeightRate", ZenKeyKind.Rate, 2f), "Light pack: CarryWeightRate x2");

        var tools = ZenPlan.WritesFor(ZenPlan.UnwornTools, Numbers);
        Check.That(tools.Count == 1 && Has(tools, "DurabilityRate", ZenKeyKind.Rate, 0f), "Unworn tools: DurabilityRate is rate 0");

        var meals = ZenPlan.WritesFor(ZenPlan.LongMeals, Numbers);
        Check.That(meals.Count == 1 && Has(meals, "FoodRate", ZenKeyKind.Rate, 0.5f), "Long meals: FoodRate x0.5");

        var breath = ZenPlan.WritesFor(ZenPlan.EasyBreath, Numbers);
        Check.That(breath.Count == 3 && Has(breath, "StaminaRate", ZenKeyKind.Rate, 0.5f) &&
                   Has(breath, "MoveStaminaRate", ZenKeyKind.Rate, 0.5f) &&
                   Has(breath, "StaminaRegenRate", ZenKeyKind.Rate, 1.5f),
            "Easy breath: StaminaRate x0.5, MoveStaminaRate x0.5, StaminaRegenRate x1.5");

        var weather = ZenPlan.WritesFor(ZenPlan.KindWeather, Numbers);
        Check.That(weather.Count == 1 && Has(weather, "NoHeavySnow", ZenKeyKind.Flag), "Kind weather: NoHeavySnow flag");

        var plenty = ZenPlan.WritesFor(ZenPlan.Plenty, Numbers);
        Check.That(plenty.Count == 1 && Has(plenty, "ResourceRate", ZenKeyKind.Rate, 2f), "Plenty: ResourceRate x2");
        Check.That(Has(ZenPlan.WritesFor(ZenPlan.Plenty, new ZenNumbers { Resource = 3f }), "ResourceRate", ZenKeyKind.Rate, 3f),
            "Plenty follows the config");
        Check.That(Has(ZenPlan.WritesFor(ZenPlan.Plenty, new ZenNumbers { Resource = 0f }), "ResourceRate", ZenKeyKind.Rate, 1f) &&
                   Has(ZenPlan.WritesFor(ZenPlan.Plenty, new ZenNumbers { Resource = float.NaN }), "ResourceRate", ZenKeyKind.Rate, 1f),
            "Plenty never writes less than the game's own rate: at 0 the drop tables would roll nothing");
        Check.That(ZenPlan.Describe(ZenPlan.Plenty, new ZenNumbers { Resource = 0.5f }) == "Trees, stone, ore and creatures give what they always have.",
            "and says so when the config asks for no more");

        Check.That(ZenPlan.WritesFor(ZenPlan.KeenTools, Numbers).Count == 0, "Keen tools writes no world key: it is the player's tools");
        Check.That(ZenPlan.ToolFactor(true, Numbers) == 2f && ZenPlan.ToolFactor(false, Numbers) == 1f,
            "Keen tools' factor is the config's while on, 1 while off");
        Check.That(ZenPlan.ToolFactor(true, new ZenNumbers { ToolDamage = 0.25f }) == 1f &&
                   ZenPlan.ToolFactor(true, new ZenNumbers { ToolDamage = float.NaN }) == 1f,
            "Keen tools never weakens a tool, whatever the config says");

        var custom = ZenPlan.WritesFor(ZenPlan.EasyBreath,
            new ZenNumbers { Stamina = 0.25f, MoveStamina = 0.75f, StaminaRegen = 2f });
        Check.That(Has(custom, "StaminaRate", ZenKeyKind.Rate, 0.25f) && Has(custom, "MoveStaminaRate", ZenKeyKind.Rate, 0.75f) &&
                   Has(custom, "StaminaRegenRate", ZenKeyKind.Rate, 2f),
            "the numbers come from what is passed in, not from constants");

        var negative = ZenPlan.WritesFor(ZenPlan.LightPack, new ZenNumbers { CarryWeight = -1f });
        Check.That(negative[0].Multiplier == 0f, "a negative configured number is floored at 0");

        var all = ZenPlan.Writes(AllIds, Numbers);
        Check.That(all.Count == 13, "all ten toggles write thirteen keys");
        Check.That(all.Select(w => w.Key).Distinct().Count() == 13, "no two toggles write the same key");
        Check.That(ZenPlan.AllKeyNames().Count == 13 && ZenPlan.AllKeyNames().All(k => all.Any(w => w.Key == k)),
            "the self-check's key list is exactly what the toggles write");

        Check.That(ZenPlan.Writes(new[] { "fromthefuture" }, Numbers).Count == 0, "an unknown toggle id writes nothing");
        Check.That(ZenPlan.Writes(null, Numbers).Count == 0, "no toggles, no writes");
    }

    static void ToggleOffTests()
    {
        var all = ZenPlan.Writes(AllIds, Numbers);
        foreach (var t in ZenPlan.Toggles)
        {
            var without = ZenPlan.Writes(AllIds.Where(id => id != t.Id), Numbers);
            var own = ZenPlan.WritesFor(t.Id, Numbers);
            bool exact = without.Count == all.Count - own.Count &&
                         all.Where(w => w.Toggle != t.Id).Select(w => w.ToString())
                            .SequenceEqual(without.Select(w => w.ToString()));
            Check.That(exact && without.All(w => w.Toggle != t.Id),
                $"turning {t.Label} off removes exactly its writes");
        }
    }

    static void BlockerTests()
    {
        const string here = "123:Midgard";
        const string there = "456:Elsewhere";

        Check.That(ZenPlan.Blocker(here, false, null) == null, "no run anywhere: Zen may switch on");
        Check.That(ZenPlan.Blocker(null, false, null) != null, "no world loaded: Zen may not switch on");
        Check.That(ZenPlan.Blocker("", false, null) != null, "an empty world id is no world");

        string live = ZenPlan.Blocker(here, true, null);
        Check.That(live != null && live.Contains("saga"), "a live run blocks Zen, and says so");

        var savedHere = new[] { new KeyValuePair<string, string>("Ragnar", here) };
        string reason = ZenPlan.Blocker(here, false, savedHere);
        Check.That(reason != null && reason.Contains("Ragnar"), "a saved run on this world blocks Zen and names the character");

        var savedThere = new[] { new KeyValuePair<string, string>("Ragnar", there) };
        Check.That(ZenPlan.Blocker(here, false, savedThere) == null, "a saved run on another world does not block");

        var legacy = new[] { new KeyValuePair<string, string>("Old", null) };
        Check.That(ZenPlan.Blocker(here, false, legacy) != null,
            "a saved run with no recorded world blocks, since it would resume on any world");

        var two = new[]
        {
            new KeyValuePair<string, string>("Ragnar", here),
            new KeyValuePair<string, string>("Astrid", there),
            new KeyValuePair<string, string>("Sigrid", here),
        };
        string both = ZenPlan.Blocker(here, false, two);
        Check.That(both != null && both.Contains("Ragnar and Sigrid") && !both.Contains("Astrid"),
            "every character with a run on this world is named, and only those");
    }

    static void FileTests()
    {
        Check.That(ZenPlan.RunSaveCharacter("ICSYTW_run_Ragnar.json") == "Ragnar", "a run save names its character");
        Check.That(ZenPlan.RunSaveCharacter("ICSYTW_run_Ragnar.failed-20261209-101500.json") == null,
            "a failed-resume copy is not a run save");
        Check.That(ZenPlan.RunSaveCharacter("ICSYTW_run_Ragnar.json.corrupt") == null, "a quarantined save is not a run save");
        Check.That(ZenPlan.RunSaveCharacter("ICSYTW_zen_123_Midgard.json") == null, "a Zen file is not a run save");
        Check.That(ZenPlan.RunSaveCharacter("ICSYTW_run_.json") == null, "a nameless run save is ignored");

        Check.That(ZenPlan.FileName("123:My World") == "ICSYTW_zen_123_My_World.json",
            "the Zen file is named for the world, made safe for a file name");
        Check.That(ZenPlan.FileName(null) == "ICSYTW_zen__.json", "a null world id still gives a safe name");
    }
}
