using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>How a Zen quest is measured.</summary>
    public enum ZenQuestKind
    {
        /// <summary>A vanilla PlayerStatType, by NAME, risen by Count from a baseline.</summary>
        Stat,

        /// <summary>
        /// Things picked from pickables of an item prefab (the profile's per-item pickable stats), risen
        /// by Count from a baseline. "A|B" sums both.
        /// </summary>
        Picked,

        /// <summary>Count of an item prefab ("A|B": either) in the inventory.</summary>
        Have,

        /// <summary>
        /// Tamed creatures of a prefab ("A|B": either; <see cref="ZenJournal.AnyCreature"/>: any) within
        /// <see cref="ZenJournal.TameRadius"/>, Count of them.
        /// </summary>
        Tame,

        /// <summary>A condition held for <see cref="ZenJournal.HoldSeconds"/>.</summary>
        Condition,

        /// <summary>
        /// A piece the player built, seen near the player. Once seen it stays done. The category is a
        /// COMPILED component (Fire, Cooking, Bed, Chest, Fermenter, Windmill, Sign: a sign with words
        /// written on it), or "Comfort:&lt;Piece.ComfortGroup name&gt;" for a piece of that comfort group
        /// that gives comfort (<see cref="ZenJournal.IsKnownBuildCategory"/>).
        /// </summary>
        Built,

        /// <summary>
        /// A reading of the player as they are now, at least Count: FoodSlotsFilled, SpawnPointSet,
        /// Comfort, DaysInARow, or Skill:&lt;Skills.SkillType name&gt;.
        /// </summary>
        State,
    }

    /// <summary>What sets a Zen moment off.</summary>
    public enum ZenMomentKind
    {
        /// <summary>A condition held for <see cref="ZenJournal.HoldSeconds"/>.</summary>
        Condition,

        /// <summary>A stat (or any of "A|B") rose since the last poll: something just happened.</summary>
        StatRise,

        /// <summary>A world key appeared while Zen was on: a god just fell.</summary>
        KeyAppears,
    }

    /// <summary>One stage of the vanilla story, opened by a boss key.</summary>
    public sealed class ZenStage
    {
        public string Id;

        /// <summary>The page's heading, "The Black Forest".</summary>
        public string Title;

        /// <summary>The world key that opens it; null for always.</summary>
        public string OpensWith;

        /// <summary>The road: one line, the next god and what calls them. A hint, never ticked.</summary>
        public string Road;

        /// <summary>The word in "That's the {LivedIn} well lived in."</summary>
        public string LivedIn;
    }

    /// <summary>One Zen quest: a line in the journal, and (once a later batch grants it) its reward.</summary>
    public sealed class ZenQuest
    {
        public string Id;
        public string Stage;
        public string Title;

        /// <summary>One line: how to do it.</summary>
        public string How;

        public ZenQuestKind Kind;

        /// <summary>A stat name, item or creature prefab ("A|B"), or a condition (<see cref="ZenJournal"/>'s Cond* names).</summary>
        public string Param;

        public float Count = 1f;

        /// <summary>Shown after the progress ("km"); the reading is divided by <see cref="UnitScale"/> first.</summary>
        public string Unit;
        public float UnitScale = 1f;

        /// <summary>
        /// What finishing it grants. "boon" is a draw from the saga's boon pool; nothing grants it yet
        /// (owner, 2026-12-09: rewards come, built in a later batch). The journal only raises
        /// ZenJournalService.QuestCompleted with the quest's id.
        /// </summary>
        public string Reward = ZenJournal.DefaultReward;

        /// <summary>True for a quest borrowed from the saga's HEARTH track (the homestead steps). Always Home too.</summary>
        public bool FromHearth;

        /// <summary>
        /// A homestead quest: home, food, animals, garden, rest, comfort. The page draws these first, under
        /// "At home"; the rest (raw resources, foraging) are gathering, under "Out and about".
        /// </summary>
        public bool Home;
    }

    /// <summary>One Zen moment: a short line that comes unasked, once per character.</summary>
    public sealed class ZenMoment
    {
        public string Id;
        public ZenMomentKind Kind;

        /// <summary>A condition name, or the stat(s) whose rise sets it off ("A|B").</summary>
        public string Param;

        /// <summary>For a biome moment, the biome's NAME (Heightmap.Biome); for a god's, the world key. Null otherwise.</summary>
        public string Key;

        public string Line;

        /// <summary>Spoken by the game's raven when one can come; a centre line otherwise.</summary>
        public bool Raven;
    }

    /// <summary>One quest as the page draws it.</summary>
    public sealed class ZenQuestView
    {
        public ZenQuest Quest;
        public float Progress;
        public bool Done;

        /// <summary>"12 / 20", "1.2 / 3 km", or empty for a one-off.</summary>
        public string ProgressText;
    }

    /// <summary>One open stage as the page draws it.</summary>
    public sealed class ZenStageView
    {
        public ZenStage Stage;
        public bool Complete;
        public List<ZenQuestView> Quests = new List<ZenQuestView>();
    }

    /// <summary>
    /// Zen's journal, as data and rules (docs/superpowers/specs/2026-12-09-zen-mode-design.md, phase 2):
    /// the road, the quests, the moments, and the per-character record's text format.
    /// </summary>
    /// <remarks>
    /// Deliberately not the saga's ChallengeEngine. Its steps start at zero when a run begins, re-report
    /// a measure every poll against a run-scoped baseline and keep the maximum, all of which fit a run and
    /// none of which fit a journal kept for life by a character across worlds. This is smaller: a quest
    /// is done once, a baseline is taken once, a moment is heard once.
    ///
    /// Everything here is NAMES (stats, biomes, prefabs, world keys). This file is compiled into the
    /// tests, which have no game assemblies, and a game enum stored as a number names something else
    /// after the next update (1.0.32 inserted three GlobalKeys in the middle). The game side resolves the
    /// names, and its self-check says out loud when one no longer resolves.
    /// </remarks>
    public static class ZenJournal
    {
        // --- The record on the character (Player.m_customData) ---

        /// <summary>Comma-separated ids of the quests done.</summary>
        public const string DoneKey = "ICSYTW_zen_done";

        /// <summary>One key per quest: the reading its progress counts from, invariant culture.</summary>
        public const string BaselinePrefix = "ICSYTW_zen_base_";

        /// <summary>Comma-separated ids of the moments heard.</summary>
        public const string HeardKey = "ICSYTW_zen_heard";

        /// <summary>How long a condition must hold, so a step across a border or a flicker of rain is not a moment.</summary>
        public const float HoldSeconds = 5f;

        /// <summary>How often the game side looks. Conditions and moments want seconds, not frames.</summary>
        public const float PollSeconds = 1f;

        /// <summary>Tames are counted within this many metres.</summary>
        public const float TameRadius = 30f;

        /// <summary>A Tame quest with this parameter counts any tamed creature.</summary>
        public const string AnyCreature = "*";

        /// <summary>Built pieces are looked for within this many metres: the saga's default build scan.</summary>
        public const float BuildRadius = 20f;

        /// <summary>The reward a quest names unless it says otherwise.</summary>
        public const string DefaultReward = "boon";

        // --- Readings a State quest names. The game side reads them. ---

        public const string StateFoodSlots = "FoodSlotsFilled";
        public const string StateSpawnPoint = "SpawnPointSet";
        public const string StateComfort = "Comfort";

        /// <summary>
        /// Days lived in a row: the ABSOLUTE value of <see cref="DaysInARowStat"/>, not a rise from a
        /// baseline. Player.SurvivedOneDay raises it each morning (EnvMan.OnMorning) and Player.OnDeath sets
        /// it back to 0, so a death starts the count again (1.0.32).
        /// </summary>
        public const string StateDaysInARow = "DaysInARow";

        /// <summary>The vanilla stat <see cref="StateDaysInARow"/> reads, by name.</summary>
        public const string DaysInARowStat = "ConsecutiveDaysSurvived";

        /// <summary>"Skill:Fishing": that skill's level.</summary>
        public const string StateSkillPrefix = "Skill:";

        public static readonly IReadOnlyList<string> States = new[] { StateFoodSlots, StateSpawnPoint, StateComfort, StateDaysInARow };

        // --- Categories a Built quest names: each one a compiled component on the game side. ---

        /// <summary>A sign counts only once it has words on it: a blank one is not yet a name for the place.</summary>
        public const string BuildSign = "Sign";

        public static readonly IReadOnlyList<string> BuildCategories = new[]
        {
            "Fire", "Cooking", "Bed", "Chest", "Fermenter", "Windmill", BuildSign,
        };

        /// <summary>"Comfort:Carpet": a piece of that comfort group that gives comfort.</summary>
        public const string ComfortPrefix = "Comfort:";

        /// <summary>
        /// Piece.ComfortGroup's member names as Valheim 1.0.32 spells them, without None. NAMES, never the
        /// enum's numbers: an enum stored as a number names something else after an update that inserts
        /// a member (1.0.32's GlobalKeys).
        /// </summary>
        public static readonly IReadOnlyList<string> ComfortGroups = new[]
        {
            "Fire", "Bed", "Banner", "Chair", "Table", "Carpet", "Display", "Decor", "Garland", "Lantern", "Leisure",
        };

        /// <summary>"Comfort:Carpet" as "Carpet"; null for anything that is not a comfort category.</summary>
        public static string ComfortGroupOf(string category)
        {
            if (category == null || !category.StartsWith(ComfortPrefix, StringComparison.Ordinal)) return null;
            string group = category.Substring(ComfortPrefix.Length).Trim();
            return group.Length > 0 ? group : null;
        }

        /// <summary>True for a Built category the game side can recognise: a plain one, or a known comfort group.</summary>
        public static bool IsKnownBuildCategory(string category)
        {
            if (string.IsNullOrEmpty(category)) return false;
            if (BuildCategories.Contains(category)) return true;
            string group = ComfortGroupOf(category);
            return group != null && ComfortGroups.Contains(group);
        }

        /// <summary>"A high place": this far above the sea, in metres.</summary>
        public const float HighPlaceMetres = 120f;

        // --- Conditions, by name. The game side evaluates them. ---

        /// <summary>Outdoors as the sun comes up. "SunriseOutdoors:Mountain" also wants that biome.</summary>
        public const string CondSunriseOutdoors = "SunriseOutdoors";

        /// <summary>Aboard a moving ship as the sun goes down.</summary>
        public const string CondSunsetAtSea = "SunsetAtSea";

        /// <summary>Sitting (on the ground, a chair or a bench) by a burning fire at night.</summary>
        public const string CondFireSitNight = "FireSitNight";

        /// <summary>Under a roof while it rains.</summary>
        public const string CondRainUnderRoof = "RainUnderRoof";

        /// <summary>Outdoors, standing still, <see cref="HighPlaceMetres"/> above the sea.</summary>
        public const string CondHighAndStill = "HighAndStill";

        /// <summary>"InBiome:Swamp": in that biome.</summary>
        public const string CondInBiome = "InBiome";

        /// <summary>Sitting (as <see cref="CondFireSitNight"/> sits) with a tamed creature within <see cref="QuietCompanyMetres"/>.</summary>
        public const string CondSitWithTame = "SitWithTame";

        /// <summary>"Beside you": a tame this close counts as company.</summary>
        public const float QuietCompanyMetres = 10f;

        public static readonly IReadOnlyList<string> Conditions = new[]
        {
            CondSunriseOutdoors, CondSunsetAtSea, CondFireSitNight, CondRainUnderRoof, CondHighAndStill, CondInBiome,
            CondSitWithTame,
        };

        /// <summary>Heightmap.Biome's member names, as the game spells them (AshLands has a capital L).</summary>
        public static readonly IReadOnlyList<string> BiomeNames = new[]
        {
            "Meadows", "BlackForest", "Swamp", "Mountain", "Plains", "Ocean", "Mistlands", "AshLands", "DeepNorth",
        };

        // --- Sunrise and sunset, from EnvMan (read in 1.0.32) ---
        //
        // EnvMan.GetDayFraction is the RESCALED fraction (EnvMan.RescaleDayFraction): day is 0.25 to 0.75
        // (CalculateDay), night the rest. EnvMan.OnMorning fires as the fraction crosses 0.25 and OnEvening
        // as it crosses 0.75; the morning light is up from 0.24 to 0.34 (brightest at 0.26), the evening light
        // from 0.66 to 0.76 (brightest at 0.74; m_sunHorizonTransitionL/H). Waking from sleep lands exactly on 0.25
        // (SkipToMorning). Each window is a tenth of the raw day: two minutes at the 1200-second day EnvMan
        // declares in code, more if the scene sets a longer one.

        public const float SunriseStart = 0.25f;
        public const float SunriseEnd = 0.32f;
        public const float SunsetStart = 0.68f;
        public const float SunsetEnd = 0.75f;

        public static bool IsSunrise(float dayFraction) => dayFraction >= SunriseStart && dayFraction < SunriseEnd;

        public static bool IsSunset(float dayFraction) => dayFraction > SunsetStart && dayFraction <= SunsetEnd;

        // --- The road ---
        //
        // Every fact checked against docs/catalog/game-catalog.md (game data, 1.0.16) and the saga's act
        // table. Where the catalogue does not say (where a fragment lies, how many totems), the line does
        // not either.

        public static readonly IReadOnlyList<ZenStage> Stages = new List<ZenStage>
        {
            new ZenStage
            {
                Id = "meadows", Title = "The Meadows", OpensWith = null, LivedIn = "Meadows",
                Road = "A great stag waits at a stone altar in the Meadows. Two deer trophies call him.",
            },
            new ZenStage
            {
                Id = "blackforest", Title = "The Black Forest", OpensWith = "defeated_eikthyr", LivedIn = "Black Forest",
                Road = "The Elder sleeps in the Black Forest. Three ancient seeds, from greydwarf nests and brutes, call him.",
            },
            new ZenStage
            {
                Id = "swamp", Title = "The Swamp", OpensWith = "defeated_gdking", LivedIn = "Swamp",
                Road = "Bonemass lies in the swamp. Ten withered bones, from the sunken crypts, call him.",
            },
            new ZenStage
            {
                Id = "mountains", Title = "The Mountains", OpensWith = "defeated_bonemass", LivedIn = "Mountains",
                Road = "Moder nests on the peaks. Three of her dragon eggs, laid on her altar, call her.",
            },
            new ZenStage
            {
                Id = "plains", Title = "The Plains", OpensWith = "defeated_dragon", LivedIn = "Plains",
                Road = "Yagluth waits in the Plains, at an altar of stone hands. Fuling totems, which the berserkers carry, call him.",
            },
            new ZenStage
            {
                Id = "mistlands", Title = "The Mistlands", OpensWith = "defeated_goblinking", LivedIn = "Mistlands",
                Road = "The Queen waits under the mist, behind a sealed dvergr door. A sealbreaker opens it, made from fragments the infested mines keep.",
            },
            new ZenStage
            {
                Id = "ashlands", Title = "The Ashlands", OpensWith = "defeated_queen", LivedIn = "Ashlands",
                Road = "Fader waits beyond the boiling sea. Three bells call him, and the charred fortresses keep their pieces.",
            },
            new ZenStage
            {
                Id = "after", Title = "After the gods", OpensWith = "defeated_fader", LivedIn = "world",
                Road = "The gods are answered, all but one in the frozen north. The world is yours to wander.",
            },
        };

        // --- The quests ---
        //
        // Items and creatures by PREFAB name, every one in the catalogue; the game side turns an item into
        // its $item_ token through ObjectDB, because that token is what an inventory is counted by.
        //
        // Berries, mushrooms and crops are Picked, not the HarvestBerry / HarvestMushroom / HarvestCrop
        // stats the spec named. Those three are raised only through Pickable.m_harvestStat, a field set in
        // each prefab's data, so the decompile cannot show which pickables carry them. The per-item pickable
        // stat is raised by Pickable.Interact for every first pick, keyed by the item's prefab name, which
        // is a thing the code itself guarantees (1.0.32).
        //
        // The homestead quests (FromHearth) are the saga's HEARTH track, borrowed (owner, 2026-12-09) and
        // measured by Zen's own readers, not the saga's: those live on RunService and keep run state.
        // Where a HEARTH step and a Zen quest asked the same thing, one was kept: "Sleep through the night"
        // is "A bed of your own", "Tame a boar" is "A friend in the meadows", "Catch your first fish" is
        // "The first catch". The saga's thane and its fish haul stay the saga's; Zen keeps a larder of its
        // own in the swamp ("Smoked fish").
        //
        // Home (owner, 2026-12-09): the HEARTH steps stopped after the Black Forest, and from the swamp on
        // the journal was mostly "carry 20 X". Every stage now has homestead quests (home, food, animals,
        // garden, rest, comfort), marked Home and listed FIRST in their stage; the page draws them under
        // "At home". Gathering (two or three things to carry home from each land) comes after, under "Out
        // and about". The order here is the page's order. Ids never change: the record stores them.
        //
        // CraftFood is raised by InventoryGui for a crafted Consumable whose name has no "bait" in it, so
        // a cauldron's jam, soup or stew counts and meat grilled on a cooking station does not. It rises
        // once per craft, not per serving: a batch of jam that makes several jars is one (1.0.32).

        public static readonly IReadOnlyList<ZenQuest> Quests = new List<ZenQuest>
        {
            // The Meadows: at home
            H(Q("mw-forage", "meadows", "Forage the meadows", "Pick up 12 things you were not carrying yet: berries, flint, feathers, resin.",
                ZenQuestKind.Stat, "ItemsPickedUp", 12)),
            H(Q("mw-roof", "meadows", "Raise a roof", "Build 6 pieces: walls, and a roof over them.", ZenQuestKind.Stat, "Builds", 6)),
            H(Q("mw-fire", "meadows", "A fire of your own", "Build a fire. Not under a wooden floor.", ZenQuestKind.Built, "Fire", 1)),
            H(Q("mw-cook", "meadows", "Something to cook on", "Build a cooking station over your fire.", ZenQuestKind.Built, "Cooking", 1)),
            Home(Q("mw-supper", "meadows", "Supper", "Carry 5 cooked meat.", ZenQuestKind.Have, "CookedMeat|CookedDeerMeat", 5)),
            H(Q("mw-meal", "meadows", "A proper meal", "Eat three different foods, so all three are in you at once.",
                ZenQuestKind.State, StateFoodSlots, 3)),
            H(Q("mw-claim", "meadows", "Somewhere to wake", "Build a bed under a roof and claim it.", ZenQuestKind.State, StateSpawnPoint, 1)),
            Home(Q("mw-bed", "meadows", "A bed of your own", "Sleep the night in your own bed.", ZenQuestKind.Stat, "Sleep", 1)),
            Home(Q("mw-rug", "meadows", "Something soft underfoot", "Lay a rug in your home. Four deer hides make one.",
                ZenQuestKind.Built, ComfortPrefix + "Carpet", 1)),
            Home(Q("mw-wall", "meadows", "Something on the wall", "Put a trophy on an item stand.", ZenQuestKind.Stat, "ItemStandUses", 1)),
            Home(Q("mw-boar", "meadows", "A friend in the meadows", "Tame a boar, and keep it near.", ZenQuestKind.Tame, "Boar", 1)),
            // A commandable tame (a wolf) raises TamedCommand instead of TamedPetting (Tameable.Interact).
            Home(Q("mw-pet", "meadows", "A kind hand", "Pet your animals 10 times. Your wolves count.",
                ZenQuestKind.Stat, "TamedPetting|TamedCommand", 10)),
            Home(Q("mw-company", "meadows", "Quiet company", "Sit a while with one of your animals beside you.",
                ZenQuestKind.Condition, CondSitWithTame, 1)),

            // The Meadows: out and about
            Q("mw-berries", "meadows", "Raspberry season", "Pick 20 raspberries.", ZenQuestKind.Picked, "Raspberry", 20),
            Q("mw-wood", "meadows", "A woodpile", "Carry 50 wood.", ZenQuestKind.Have, "Wood", 50),
            Q("mw-stone", "meadows", "Stone for the hearth", "Carry 30 stone.", ZenQuestKind.Have, "Stone", 30),
            Q("mw-flint", "meadows", "Flint", "Carry 10 flint.", ZenQuestKind.Have, "Flint", 10),

            // The Black Forest: at home
            new ZenQuest
            {
                Id = "bf-home", Stage = "blackforest", Title = "Settle in",
                How = "Spend 2 minutes at home: under a roof, in the fire's warmth, near your bed or workbench.",
                Kind = ZenQuestKind.Stat, Param = "TimeInBase", Count = 120f, Unit = "min", UnitScale = 60f,
                FromHearth = true, Home = true,
            },
            H(Q("bf-comfort", "blackforest", "Make it comfortable", "Reach comfort 5: a chair and a table, under the roof, near the fire.",
                ZenQuestKind.State, StateComfort, 5)),
            H(Q("bf-chest", "blackforest", "A chest", "Build a chest, for what you bring home.", ZenQuestKind.Built, "Chest", 1)),
            Home(Q("bf-sign", "blackforest", "Name the place", "Put up a sign at home and write its name on it.",
                ZenQuestKind.Built, BuildSign, 1)),
            Home(Q("bf-banner", "blackforest", "Colour on the walls", "Hang a banner in your home.",
                ZenQuestKind.Built, ComfortPrefix + "Banner", 1)),
            Home(Q("bf-cauldron", "blackforest", "Something in the pot", "Cook at a cauldron 10 times: jam, soup or stew.",
                ZenQuestKind.Stat, "CraftFood", 10)),
            Home(Q("bf-garden", "blackforest", "A garden", "Harvest 10 crops you grew.", ZenQuestKind.Picked, "Carrot|Turnip|Onion", 10)),
            Home(Q("bf-hive", "blackforest", "A hive of your own", "Take honey from a beehive you built.", ZenQuestKind.Stat, "BeesHarvested", 1)),
            Home(Q("bf-catch", "blackforest", "The first catch", "Catch a fish.", ZenQuestKind.Stat, "FishCaught", 1)),
            H(Q("bf-angler", "blackforest", "An evening at the water", "Reach fishing skill 10.", ZenQuestKind.State, StateSkillPrefix + "Fishing", 10)),
            H(Q("bf-pen", "blackforest", "A pen of three", "Keep three tame animals near you. Two fed boar will raise a third.",
                ZenQuestKind.Tame, AnyCreature, 3)),

            // The Black Forest: out and about
            Q("bf-blueberries", "blackforest", "Blueberries in the dark wood", "Carry 20 blueberries.", ZenQuestKind.Have, "Blueberries", 20),
            Q("bf-mushrooms", "blackforest", "Mushrooms", "Pick 10 mushrooms.", ZenQuestKind.Picked, "Mushroom|MushroomYellow", 10),
            Q("bf-corewood", "blackforest", "Corewood", "Carry 20 corewood.", ZenQuestKind.Have, "RoundLog", 20),
            Q("bf-copper", "blackforest", "Copper", "Carry 20 copper ore.", ZenQuestKind.Have, "CopperOre", 20),
            Q("bf-tin", "blackforest", "Tin", "Carry 10 tin ore.", ZenQuestKind.Have, "TinOre", 10),

            // The Swamp: at home
            Home(Q("sw-brew", "swamp", "Something brewing", "Build a fermenter. Mead wants time.", ZenQuestKind.Built, "Fermenter", 1)),
            Home(Q("sw-mead", "swamp", "A mead of your own", "Carry a minor healing or stamina mead.", ZenQuestKind.Have, "MeadHealthMinor|MeadStaminaMinor", 1)),
            Home(Q("sw-stew", "swamp", "Turnip stew", "Carry a bowl of turnip stew.", ZenQuestKind.Have, "TurnipStew", 1)),
            Home(Q("sw-sausages", "swamp", "Sausages", "Carry 5 sausages.", ZenQuestKind.Have, "Sausages", 5)),
            Home(Q("sw-fish", "swamp", "Fish in murky water", "Catch 3 fish.", ZenQuestKind.Stat, "FishCaught", 3)),
            Home(Q("sw-larder", "swamp", "Smoked fish", "Carry 5 cooked fish.", ZenQuestKind.Have, "FishCooked", 5)),
            Home(Q("sw-rain", "swamp", "Rain on the roof", "Wait out a rain under your roof.", ZenQuestKind.Condition, CondRainUnderRoof, 1)),
            Home(Q("sw-days", "swamp", "Seven quiet days", "Live seven days in a row.", ZenQuestKind.State, StateDaysInARow, 7)),

            // The Swamp: out and about
            Q("sw-turnips", "swamp", "Turnips", "Carry 10 turnips.", ZenQuestKind.Have, "Turnip", 10),
            Q("sw-iron", "swamp", "Scrap iron", "Carry 20 scrap iron, from the sunken crypts.", ZenQuestKind.Have, "IronScrap", 20),
            Q("sw-bark", "swamp", "Ancient bark", "Carry 20 ancient bark.", ZenQuestKind.Have, "ElderBark", 20),
            Q("sw-guck", "swamp", "Guck", "Carry 10 guck.", ZenQuestKind.Have, "Guck", 10),

            // The Mountains: at home
            Home(Q("mt-comfort", "mountains", "A warm hall", "Reach comfort 7: a rug, a banner, a better bed, a finer seat.",
                ZenQuestKind.State, StateComfort, 7)),
            Home(Q("mt-armour", "mountains", "Your gear, on show", "Dress an armour stand.", ZenQuestKind.Stat, "ArmorStandUses", 1)),
            Home(Q("mt-trophies", "mountains", "A trophy wall", "Put 5 more things on item stands.", ZenQuestKind.Stat, "ItemStandUses", 5)),
            Home(Q("mt-onionsoup", "mountains", "Onion soup", "Carry a bowl of onion soup.", ZenQuestKind.Have, "OnionSoup", 1)),
            Home(Q("mt-skewers", "mountains", "Wolf skewers", "Carry 3 wolf skewers.", ZenQuestKind.Have, "WolfMeatSkewer", 3)),
            Home(Q("mt-wolf", "mountains", "A wolf at your side", "Tame a wolf, and keep it near.", ZenQuestKind.Tame, "Wolf", 1)),
            Home(Q("mt-view", "mountains", "The view from up here", "Stand still on a high peak and look out a while.",
                ZenQuestKind.Condition, CondHighAndStill, 1)),

            // The Mountains: out and about
            Q("mt-firstlight", "mountains", "First light on the peaks", "Be outdoors in the mountains as the sun comes up.",
              ZenQuestKind.Condition, CondSunriseOutdoors + ":Mountain", 1),
            Q("mt-silver", "mountains", "Silver", "Carry 20 silver ore.", ZenQuestKind.Have, "SilverOre", 20),
            Q("mt-obsidian", "mountains", "Obsidian", "Carry 20 obsidian.", ZenQuestKind.Have, "Obsidian", 20),
            Q("mt-pelts", "mountains", "Wolf pelts", "Carry 5 wolf pelts.", ZenQuestKind.Have, "WolfPelt", 5),

            // The Plains: at home
            Home(Q("pl-comfort", "plains", "A hall worth coming home to", "Reach comfort 8.", ZenQuestKind.State, StateComfort, 8)),
            Home(Q("pl-mill", "plains", "The mill turns", "Build a windmill, for flour.", ZenQuestKind.Built, "Windmill", 1)),
            Home(Q("pl-fields", "plains", "Fields of your own", "Harvest 20 barley or flax.", ZenQuestKind.Picked, "Barley|Flax", 20)),
            Home(Q("pl-bread", "plains", "Bread", "Carry 3 loaves of bread.", ZenQuestKind.Have, "Bread", 3)),
            Home(Q("pl-feast", "plains", "A feast", "Make a feast, and carry it home.", ZenQuestKind.Have,
                "FeastMeadows_Material|FeastBlackforest_Material|FeastSwamps_Material|FeastMountains_Material|FeastPlains_Material|" +
                "FeastMistlands_Material|FeastOceans_Material|FeastAshlands_Material|FeastDeepNorth_Material", 1)),
            Home(Q("pl-lox", "plains", "A lox to ride", "Tame a lox, and keep it near.", ZenQuestKind.Tame, "Lox", 1)),
            new ZenQuest
            {
                Id = "pl-voyage", Stage = "plains", Title = "A long voyage", How = "Sail 3 km at the helm.",
                Kind = ZenQuestKind.Stat, Param = "DistanceSailHelm", Count = 3000f, Unit = "km", UnitScale = 1000f,
                Home = true,
            },
            Home(Q("pl-sunset", "plains", "Into the sunset", "Be at sea, under sail, as the sun goes down.",
                ZenQuestKind.Condition, CondSunsetAtSea, 1)),

            // The Plains: out and about
            Q("pl-cloudberries", "plains", "Cloudberries", "Carry 20 cloudberries.", ZenQuestKind.Have, "Cloudberry", 20),
            Q("pl-blackmetal", "plains", "Black metal", "Carry 20 black metal scrap.", ZenQuestKind.Have, "BlackMetalScrap", 20),
            Q("pl-barley", "plains", "Barley", "Carry 20 barley.", ZenQuestKind.Have, "Barley", 20),
            Q("pl-flax", "plains", "Flax", "Carry 20 flax.", ZenQuestKind.Have, "Flax", 20),

            // The Mistlands: at home
            Home(Q("ml-comfort", "mistlands", "The warmest hall", "Reach comfort 10.", ZenQuestKind.State, StateComfort, 10)),
            Home(Q("ml-lantern", "mistlands", "A light in the mist", "Make a dvergr lantern.", ZenQuestKind.Have, "Lantern", 1)),
            Home(Q("ml-hen", "mistlands", "A hen of your own", "Keep a tame hen (or her chick) near you.", ZenQuestKind.Tame, "Hen|Chicken", 1)),
            Home(Q("ml-henhouse", "mistlands", "A full henhouse", "Keep five hens near you. Fed hens lay eggs, and warm eggs hatch.",
                ZenQuestKind.Tame, "Hen|Chicken", 5)),
            Home(Q("ml-chicken", "mistlands", "Honey-glazed chicken", "Carry one.", ZenQuestKind.Have, "HoneyGlazedChicken", 1)),
            Home(Q("ml-salad", "mistlands", "Salad", "Carry a bowl of salad.", ZenQuestKind.Have, "Salad", 1)),

            // The Mistlands: out and about
            Q("ml-marble", "mistlands", "Black marble", "Carry 20 black marble.", ZenQuestKind.Have, "BlackMarble", 20),
            Q("ml-yggdrasil", "mistlands", "Yggdrasil wood", "Carry 20 yggdrasil wood.", ZenQuestKind.Have, "YggdrasilWood", 20),
            Q("ml-sap", "mistlands", "Sap", "Draw sap from a sap collector 3 times.", ZenQuestKind.Stat, "SapHarvested", 3),

            // The Ashlands: at home
            new ZenQuest
            {
                Id = "al-home", Stage = "ashlands", Title = "Home, and cool air", How = "After the heat, spend 5 minutes at home.",
                Kind = ZenQuestKind.Stat, Param = "TimeInBase", Count = 300f, Unit = "min", UnitScale = 60f, Home = true,
            },
            Home(Q("al-asksvin", "ashlands", "An asksvin of your own", "Tame an asksvin, and keep it near.", ZenQuestKind.Tame, "Asksvin", 1)),
            Home(Q("al-tail", "ashlands", "Asksvin tail, grilled", "Carry 3 cooked asksvin tails.", ZenQuestKind.Have, "CookedAsksvinMeat", 3)),
            Home(Q("al-broth", "ashlands", "Sizzling berry broth", "Carry a bowl.", ZenQuestKind.Have, "SizzlingBerryBroth", 1)),

            // The Ashlands: out and about
            Q("al-ashwood", "ashlands", "Ashwood", "Carry 20 ashwood.", ZenQuestKind.Have, "Blackwood", 20),
            Q("al-grausten", "ashlands", "Grausten", "Carry 20 grausten.", ZenQuestKind.Have, "Grausten", 20),
            Q("al-flametal", "ashlands", "Flametal", "Carry 10 flametal ore.", ZenQuestKind.Have, "FlametalOreNew", 10),

            // After the gods: at home
            Home(Q("af-fire", "after", "The quiet after", "Sit by a fire at night.", ZenQuestKind.Condition, CondFireSitNight, 1)),
            Home(Q("af-nights", "after", "Ten nights' sleep", "Sleep ten nights in your own bed.", ZenQuestKind.Stat, "Sleep", 10)),
            Home(Q("af-quiet", "after", "A quiet fortnight", "Live fourteen days in a row.", ZenQuestKind.State, StateDaysInARow, 14)),
            Home(Q("af-comfort", "after", "A hall for the ages", "Reach comfort 12.", ZenQuestKind.State, StateComfort, 12)),
            Home(Q("af-gardener", "after", "A gardener's year", "Harvest 100 crops: carrots, turnips, onions, barley, flax.",
                ZenQuestKind.Picked, "Carrot|Turnip|Onion|Barley|Flax", 100)),
            Home(Q("af-fishing", "after", "A life by the water", "Reach fishing skill 50.", ZenQuestKind.State, StateSkillPrefix + "Fishing", 50)),

            // After the gods: out and about
            Q("af-lingonberries", "after", "Lingonberries", "Carry 20 lingonberries, from the frozen north.", ZenQuestKind.Have, "Lingonberry", 20),
            Q("af-moosehide", "after", "Moose hide", "Carry 5 moose hides.", ZenQuestKind.Have, "MooseHide", 5),
        };

        // --- The moments ---

        public static readonly IReadOnlyList<ZenMoment> Moments = new List<ZenMoment>
        {
            M("first-light", ZenMomentKind.Condition, CondSunriseOutdoors,
              "The sun comes up over the trees. Nothing is asked of you today."),
            M("by-the-fire", ZenMomentKind.Condition, CondFireSitNight,
              "Sit a while. The fire does not mind the quiet."),
            M("rain-roof", ZenMomentKind.Condition, CondRainUnderRoof,
              "Rain on the roof. A good sound."),
            M("high-place", ZenMomentKind.Condition, CondHighAndStill,
              "From up here the world looks finished. It isn't. That's the good part."),
            // A commandable tame (a wolf) raises TamedCommand instead of TamedPetting (Tameable.Interact).
            M("gentle-hand", ZenMomentKind.StatRise, "TamedPetting|TamedCommand",
              "It leans into your hand."),
            M("company", ZenMomentKind.Condition, CondSitWithTame,
              "No need to say anything. It knows."),
            M("line-tight", ZenMomentKind.StatRise, "FishCaught",
              "The line goes tight, and for a moment there is only you and the water."),
            M("golden-water", ZenMomentKind.Condition, CondSunsetAtSea,
              "The sea turns gold. Let the wind do the work."),
            // Sleep rises on waking (Player.SetSleeping), and a bed must be yours to sleep in it.
            M("rested", ZenMomentKind.StatRise, "Sleep",
              "You wake rested. The day can wait a little."),
            // CraftFood: a cauldron's dish (InventoryGui, for a crafted consumable that is not bait).
            M("warm-pot", ZenMomentKind.StatRise, "CraftFood",
              "Something warm in the pot. The whole house smells of it."),

            // A new land. The raven cannot land on water (Raven.FindSpawnPoint wants solid ground at the
            // player's height), so the ocean's line is a centre line.
            Land("BlackForest", "Old trees, and older paths under them.", true),
            Land("Swamp", "Mist, and the smell of deep water. Watch your step, then enjoy the frogs.", true),
            Land("Mountain", "Cold air, clear air. You can see your breath, and a long way.", true),
            Land("Plains", "Gold grass to the horizon. The wind has nowhere to be.", true),
            Land("Ocean", "Open water. The land can wait.", false),
            Land("Mistlands", "Even the light walks slowly here.", true),
            Land("AshLands", "Even here, something grows.", true),
            Land("DeepNorth", "Snow to the edge of the world, and a quiet to match.", true),

            // A god answered: each key as it appears while Zen is on.
            God("eikthyr", "defeated_eikthyr", "The stag is quiet now. The meadows breathe easier."),
            God("elder", "defeated_gdking", "The old tree is down. The forest will grow on without him."),
            God("bonemass", "defeated_bonemass", "The swamp is only a swamp now. Let it settle."),
            God("moder", "defeated_dragon", "The peaks are quiet. The wind is only wind again."),
            God("yagluth", "defeated_goblinking", "The fire in the plains is out. The grass will come back."),
            God("queen", "defeated_queen", "The mist is only mist now. Nothing waits under it."),
            God("fader", "defeated_fader", "The fire in the south has gone out. Rest. You have earned it."),
            God("frozenking", "defeated_frozenking", "The north lets go of its cold. Nothing more is asked of you."),
        };

        // --- Stages ---

        /// <summary>
        /// The stages open on a world with these keys, in story order. A stage opens with its own key OR
        /// any later stage's: a world where a god was skipped (Bonemass felled before the Elder) still has
        /// the earlier biomes to live in, and the journal should not hide them. Keys are compared ignoring
        /// case, as the game does since 1.0.32.
        /// </summary>
        public static List<ZenStage> OpenStages(IEnumerable<string> worldKeys)
        {
            var keys = new HashSet<string>(
                (worldKeys ?? Enumerable.Empty<string>()).Where(k => k != null), StringComparer.OrdinalIgnoreCase);

            int furthest = 0;
            for (int i = 0; i < Stages.Count; i++)
            {
                string key = Stages[i].OpensWith;
                if (key == null || keys.Contains(key)) furthest = i;
            }
            return Stages.Take(furthest + 1).ToList();
        }

        /// <summary>The furthest open stage: the one whose road the page shows.</summary>
        public static ZenStage FurthestOpen(IEnumerable<string> worldKeys) => OpenStages(worldKeys).Last();

        public static ZenStage StageById(string id) => Stages.FirstOrDefault(s => s.Id == id);

        public static ZenQuest QuestById(string id) => Quests.FirstOrDefault(q => q.Id == id);

        public static ZenMoment MomentById(string id) => Moments.FirstOrDefault(m => m.Id == id);

        public static IEnumerable<ZenQuest> QuestsOf(string stageId) => Quests.Where(q => q.Stage == stageId);

        /// <summary>A stage is complete when every one of its quests is done.</summary>
        public static bool StageComplete(string stageId, ICollection<string> done)
        {
            var quests = QuestsOf(stageId).ToList();
            return quests.Count > 0 && done != null && quests.All(q => done.Contains(q.Id));
        }

        /// <summary>
        /// How many of these done ids are Home quests this build knows: each counted once, unknown ids
        /// (a later build's, or junk) ignored. What a later batch will scale the player's power on.
        /// </summary>
        public static int HomeQuestsDone(IEnumerable<string> doneIds)
        {
            if (doneIds == null) return 0;

            var home = new HashSet<string>(Quests.Where(q => q.Home).Select(q => q.Id));
            var counted = new HashSet<string>();
            foreach (var id in doneIds)
                if (id != null && home.Contains(id)) counted.Add(id);
            return counted.Count;
        }

        // --- Quest progress ---

        /// <summary>True for the kinds that count from a baseline.</summary>
        public static bool UsesBaseline(ZenQuestKind kind) => kind == ZenQuestKind.Stat || kind == ZenQuestKind.Picked;

        /// <summary>
        /// Whether a baseline must be (re)taken: none yet, or one above the current reading. The second
        /// means the stats were reset under it (the game's achievements reset clears the per-difficulty
        /// copies; a damaged save could do worse), and a baseline nothing can reach would freeze the quest.
        /// </summary>
        public static bool NeedsBaseline(float? baseline, float? current)
        {
            if (!current.HasValue || !IsFinite(current.Value)) return false;   // nothing to take it from
            return !baseline.HasValue || !IsFinite(baseline.Value) || current.Value < baseline.Value;
        }

        /// <summary>
        /// How far a quest is, from 0 to its count. A Stat or Picked quest with no baseline has made no
        /// progress: counting a lifetime total from zero would hand out quests on the first look, which is
        /// exactly what the baseline is there to prevent. The game side takes the baseline the same poll.
        /// </summary>
        public static float Progress(ZenQuestKind kind, float? baseline, float? current, float count)
        {
            if (!current.HasValue || !IsFinite(current.Value)) return 0f;

            float value = current.Value;
            if (UsesBaseline(kind))
            {
                if (!baseline.HasValue || !IsFinite(baseline.Value)) return 0f;
                value -= baseline.Value;
            }

            if (value < 0f) return 0f;
            float cap = Math.Max(0f, count);
            return value > cap ? cap : value;
        }

        /// <summary>Whether the quest's count is reached.</summary>
        public static bool Reached(ZenQuestKind kind, float? baseline, float? current, float count)
        {
            if (count <= 0f) return true;
            return Progress(kind, baseline, current, count) >= count - 0.0001f;
        }

        /// <summary>"12 / 20", "1.2 / 3 km"; empty for a one-off quest, which is either done or not.</summary>
        public static string ProgressText(ZenQuest quest, float progress)
        {
            if (quest == null || quest.Count <= 1f) return string.Empty;

            float scale = quest.UnitScale > 0f ? quest.UnitScale : 1f;
            string have = (progress / scale).ToString(scale > 1f ? "0.#" : "0", CultureInfo.InvariantCulture);
            string want = (quest.Count / scale).ToString("0.#", CultureInfo.InvariantCulture);
            string unit = string.IsNullOrEmpty(quest.Unit) ? string.Empty : " " + quest.Unit;
            return $"{have} / {want}{unit}";
        }

        public static string QuestDoneLine(ZenQuest quest) => $"Journal: {quest?.Title}.";

        public static string StageDoneLine(ZenStage stage) => $"That's the {stage?.LivedIn} well lived in.";

        /// <summary>More lines than this from one look are said as one.</summary>
        public const int MaxLinesAtOnce = 4;

        /// <summary>
        /// The quiet lines for what one look found done: a line per quest, then a line per stage. More than
        /// <see cref="MaxLinesAtOnce"/> become one line. Switching Zen on in a lived-in world can find a dozen
        /// quests done at once (a fire already built, wood already carried), and a dozen lines queued in the
        /// corner is not quiet.
        /// </summary>
        public static List<string> DoneLines(IList<ZenQuest> quests, IList<ZenStage> stages)
        {
            int q = quests?.Count ?? 0, s = stages?.Count ?? 0;
            var lines = new List<string>();
            if (q + s == 0) return lines;

            if (q + s <= MaxLinesAtOnce)
            {
                if (quests != null) lines.AddRange(quests.Select(QuestDoneLine));
                if (stages != null) lines.AddRange(stages.Select(StageDoneLine));
                return lines;
            }

            string line = $"Journal: {q} {(q == 1 ? "entry" : "entries")}";
            if (s > 0) line += $", and {s} {(s == 1 ? "land" : "lands")} well lived in";
            lines.Add(line + ".");
            return lines;
        }

        /// <summary>
        /// The page: the open stages, FURTHEST first, each with its Home quests first and then the rest,
        /// each group in table order (the table is written that way; this keeps it so if an entry is
        /// misplaced). The window only puts a label over each group.
        /// <paramref name="progress"/> holds the last reading per quest id; a quest done reads full.
        /// </summary>
        public static List<ZenStageView> BuildView(IList<ZenStage> open, ICollection<string> done,
                                                   IDictionary<string, float> progress)
        {
            var view = new List<ZenStageView>();
            if (open == null) return view;

            for (int i = open.Count - 1; i >= 0; i--)
            {
                var stage = open[i];
                if (stage == null) continue;

                var sv = new ZenStageView { Stage = stage, Complete = StageComplete(stage.Id, done) };
                foreach (var q in QuestsOf(stage.Id).OrderBy(q => q.Home ? 0 : 1))   // stable: table order within a group
                {
                    bool isDone = done != null && done.Contains(q.Id);
                    float p = isDone ? q.Count
                        : progress != null && progress.TryGetValue(q.Id, out float read) ? read : 0f;
                    sv.Quests.Add(new ZenQuestView
                    {
                        Quest = q, Progress = p, Done = isDone, ProgressText = isDone ? string.Empty : ProgressText(q, p),
                    });
                }
                view.Add(sv);
            }
            return view;
        }

        // --- Moments ---

        /// <summary>
        /// Whether a moment may come now: not heard, and the gap since the last one has passed. A negative
        /// gap switches moments off; zero is no gap.
        /// </summary>
        public static bool MomentMayShow(string id, ICollection<string> heard, float now, float? lastMomentAt, float gapMinutes)
        {
            if (string.IsNullOrEmpty(id) || gapMinutes < 0f || float.IsNaN(gapMinutes)) return false;
            if (heard != null && heard.Contains(id)) return false;
            if (!lastMomentAt.HasValue) return true;
            return now - lastMomentAt.Value >= gapMinutes * 60f;
        }

        /// <summary>True when a reading went up since the last one. A first reading is not a rise.</summary>
        public static bool Rose(float? before, float? now) =>
            before.HasValue && now.HasValue && IsFinite(before.Value) && IsFinite(now.Value) && now.Value > before.Value + 0.0001f;

        /// <summary>The keys in <paramref name="now"/> that <paramref name="before"/> did not have, ignoring case.</summary>
        public static List<string> KeysAppeared(IEnumerable<string> before, IEnumerable<string> now)
        {
            var had = new HashSet<string>((before ?? Enumerable.Empty<string>()).Where(k => k != null), StringComparer.OrdinalIgnoreCase);
            return (now ?? Enumerable.Empty<string>()).Where(k => k != null && !had.Contains(k))
                                                       .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>The raven's key for a moment: fixed, so the character remembers having heard it.</summary>
        public static string RavenKey(string momentId) => "icsytw_zen_" + momentId;

        // --- Conditions ---

        /// <summary>"InBiome:Swamp" as ("InBiome", "Swamp"); "FireSitNight" as ("FireSitNight", null).</summary>
        public static void SplitCondition(string param, out string name, out string argument)
        {
            name = param ?? string.Empty;
            argument = null;
            int colon = name.IndexOf(':');
            if (colon < 0) return;

            argument = name.Substring(colon + 1).Trim();
            name = name.Substring(0, colon).Trim();
            if (argument.Length == 0) argument = null;
        }

        // --- The record's text ---

        /// <summary>
        /// A comma-separated id list as the character carries it. Tolerant: blanks and stray spaces are
        /// dropped, duplicates kept once, and ids this build does not know are KEPT, so a record written by
        /// a later build survives a session in this one.
        /// </summary>
        public static List<string> ParseIds(string raw)
        {
            var ids = new List<string>();
            if (string.IsNullOrEmpty(raw)) return ids;

            foreach (var part in raw.Split(','))
            {
                string id = part.Trim();
                if (id.Length == 0 || ids.Contains(id)) continue;
                ids.Add(id);
            }
            return ids;
        }

        public static string FormatIds(IEnumerable<string> ids) =>
            string.Join(",", (ids ?? Enumerable.Empty<string>())
                .Where(i => !string.IsNullOrEmpty(i))
                .Select(i => i.Trim())
                .Where(i => i.Length > 0 && i.IndexOf(',') < 0)
                .Distinct()
                .ToArray());

        /// <summary>A stored number, or null when it is missing, junk, or not a finite reading.</summary>
        public static float? ParseNumber(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            if (!float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) return null;
            return IsFinite(value) ? value : (float?)null;
        }

        public static string FormatNumber(float value) => value.ToString("R", CultureInfo.InvariantCulture);

        public static string BaselineKey(string questId) => BaselinePrefix + questId;

        // --- What the self-check resolves ---

        /// <summary>Every item prefab a Have quest names, once each.</summary>
        public static List<string> ItemNames() => NamesOf(ZenQuestKind.Have);

        /// <summary>Every item prefab a Picked quest names, once each.</summary>
        public static List<string> PickedNames() => NamesOf(ZenQuestKind.Picked);

        /// <summary>Every creature prefab a Tame quest names, once each ("any" is not a name).</summary>
        public static List<string> CreatureNames() => NamesOf(ZenQuestKind.Tame).Where(n => n != AnyCreature).ToList();

        /// <summary>Every skill a State quest reads ("Skill:Fishing" is "Fishing"), once each.</summary>
        public static List<string> SkillNames() =>
            Quests.Where(q => q.Kind == ZenQuestKind.State && q.Param != null && q.Param.StartsWith(StateSkillPrefix, StringComparison.Ordinal))
                  .Select(q => q.Param.Substring(StateSkillPrefix.Length).Trim())
                  .Where(n => n.Length > 0)
                  .Distinct()
                  .ToList();

        /// <summary>True for a State parameter the game side can read.</summary>
        public static bool IsKnownState(string param) =>
            param != null && (States.Contains(param) ||
                              (param.StartsWith(StateSkillPrefix, StringComparison.Ordinal) && param.Length > StateSkillPrefix.Length));

        /// <summary>
        /// Every stat name a Stat quest or a StatRise moment names, and every stat a State quest reads
        /// (DaysInARow is <see cref="DaysInARowStat"/>), once each.
        /// </summary>
        public static List<string> StatNames()
        {
            var names = NamesOf(ZenQuestKind.Stat);
            foreach (var m in Moments.Where(m => m.Kind == ZenMomentKind.StatRise))
                foreach (var n in ItemSources.Alternatives(m.Param))
                    if (!names.Contains(n)) names.Add(n);
            if (Quests.Any(q => q.Kind == ZenQuestKind.State && q.Param == StateDaysInARow) && !names.Contains(DaysInARowStat))
                names.Add(DaysInARowStat);
            return names;
        }

        /// <summary>Every category a Built quest names, once each, known or not (the self-check says which).</summary>
        public static List<string> BuildNames() =>
            Quests.Where(q => q.Kind == ZenQuestKind.Built && !string.IsNullOrEmpty(q.Param)).Select(q => q.Param).Distinct().ToList();

        /// <summary>Every reading a State quest names, once each, known or not (the self-check says which).</summary>
        public static List<string> StateNames() =>
            Quests.Where(q => q.Kind == ZenQuestKind.State && !string.IsNullOrEmpty(q.Param)).Select(q => q.Param).Distinct().ToList();

        /// <summary>Every biome name a condition or a moment names, once each.</summary>
        public static List<string> BiomesNamed()
        {
            var names = new List<string>();
            void Add(string param)
            {
                SplitCondition(param, out _, out string arg);
                if (arg != null && !names.Contains(arg)) names.Add(arg);
            }
            foreach (var q in Quests.Where(q => q.Kind == ZenQuestKind.Condition)) Add(q.Param);
            foreach (var m in Moments.Where(m => m.Kind == ZenMomentKind.Condition)) Add(m.Param);
            return names;
        }

        private static List<string> NamesOf(ZenQuestKind kind)
        {
            var names = new List<string>();
            foreach (var q in Quests.Where(q => q.Kind == kind))
                foreach (var n in ItemSources.Alternatives(q.Param))
                    if (!names.Contains(n)) names.Add(n);
            return names;
        }

        // --- Helpers ---

        private static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static ZenQuest Q(string id, string stage, string title, string how, ZenQuestKind kind, string param, float count) =>
            new ZenQuest { Id = id, Stage = stage, Title = title, How = how, Kind = kind, Param = param, Count = count };

        /// <summary>Marks a quest as borrowed from the saga's HEARTH track, and so a homestead quest.</summary>
        private static ZenQuest H(ZenQuest q)
        {
            q.FromHearth = true;
            q.Home = true;
            return q;
        }

        /// <summary>Marks a quest as a homestead quest of Zen's own.</summary>
        private static ZenQuest Home(ZenQuest q)
        {
            q.Home = true;
            return q;
        }

        private static ZenMoment M(string id, ZenMomentKind kind, string param, string line) =>
            new ZenMoment { Id = id, Kind = kind, Param = param, Line = line };

        private static ZenMoment Land(string biome, string line, bool raven) =>
            new ZenMoment
            {
                Id = "land-" + biome.ToLowerInvariant(), Kind = ZenMomentKind.Condition,
                Param = CondInBiome + ":" + biome, Key = biome, Line = line, Raven = raven,
            };

        private static ZenMoment God(string id, string key, string line) =>
            new ZenMoment { Id = "god-" + id, Kind = ZenMomentKind.KeyAppears, Param = key, Key = key, Line = line, Raven = true };
    }

    /// <summary>
    /// How long each named condition has held, for conditions that must hold a few seconds before they
    /// count. A condition not reported true on a poll has stopped holding.
    /// </summary>
    public sealed class ZenHolds
    {
        private readonly Dictionary<string, float> _since = new Dictionary<string, float>();

        /// <summary>Reports a condition's state now; returns how long it has held (0 when it does not).</summary>
        public float Update(string name, bool holds, float now)
        {
            if (string.IsNullOrEmpty(name)) return 0f;
            if (!holds)
            {
                _since.Remove(name);
                return 0f;
            }

            if (!_since.TryGetValue(name, out float since))
            {
                _since[name] = now;
                return 0f;
            }
            return now - since;
        }

        public bool Held(string name, float now) =>
            name != null && _since.TryGetValue(name, out float since) && now - since >= ZenJournal.HoldSeconds;

        public void Clear() => _since.Clear();

        /// <summary>
        /// Forgets every condition not looked at this poll. A condition only some polls ask about (its quest
        /// got done, its moment was heard) must not keep a start time from an hour ago and read as held the
        /// moment it is asked again.
        /// </summary>
        public void RetainOnly(ICollection<string> names)
        {
            var gone = _since.Keys.Where(k => names == null || !names.Contains(k)).ToList();
            foreach (var k in gone) _since.Remove(k);
        }
    }
}
