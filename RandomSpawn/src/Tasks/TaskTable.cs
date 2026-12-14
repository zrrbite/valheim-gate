using System.Collections.Generic;
using System.Linq;

namespace RandomSpawn.Tasks
{
    /// <summary>How a starter task is measured. Code only: the record stores task ids, never these numbers.</summary>
    internal enum TaskKind
    {
        /// <summary>Items of an item prefab ("A|B": either) entering the pack for the first time (PlayerStats.m_itemPickupStats).</summary>
        Pickup,

        /// <summary>Kills of a creature prefab credited to this player (PlayerStats.m_enemyStats[0], the all-kills total).</summary>
        Kill,

        /// <summary>Crafts of an item prefab ("A|B": any), one per craft, upgrades not counted (PlayerStats.m_itemCraftStats).</summary>
        Craft,

        /// <summary>Pieces of a piece prefab placed by this player (PlayerStats.m_piecesPlacedStats).</summary>
        Place,

        /// <summary>Foods in you right now (Player.GetFoods). Read as it is, no counting.</summary>
        FoodSlots,

        /// <summary>A bed claimed on this world (PlayerProfile.HaveCustomSpawnPoint). Read as it is.</summary>
        SpawnPoint,

        /// <summary>Seconds in a row "safe in home" (Player.IsSafeInHome) with your own bed within reach.</summary>
        Home,

        /// <summary>Different things the raven said to you on this world (a postfix on Raven.Talk counts them).</summary>
        Raven,
    }

    /// <summary>A reward: Count of an item prefab, and how the window names it.</summary>
    internal sealed class Reward
    {
        public string Item;
        public int Count;
        public string Label;

        public override string ToString() => Count + " " + Label;
    }

    /// <summary>One starter task: a row in the window. Ids never change: the character's record stores them.</summary>
    internal sealed class StarterTask
    {
        public string Id;
        public string Group;
        public string Title;

        /// <summary>One short line: how to do it.</summary>
        public string How;

        public TaskKind Kind;

        /// <summary>A prefab name ("A|B" sums both) for Pickup, Kill, Craft and Place; unused otherwise.</summary>
        public string Param;

        public float Count = 1f;

        /// <summary>Shown after the progress, "s" for seconds.</summary>
        public string Unit = "";

        public Reward[] Rewards = new Reward[0];

        /// <summary>The reward is a boon: three are offered and the player picks one in the window.</summary>
        public bool Boon;
    }

    /// <summary>
    /// The Meadows starter tasks and their rewards, as data. Borrowed in spirit from the saga's Zen journal
    /// (ICanShowYouTheWorld/RunMode/ZenJournal.cs), much smaller, and measured differently: progress counts only
    /// what happened while the character was on that world (see TaskTracker).
    /// </summary>
    /// <remarks>
    /// Every prefab named here is checked against the running game at the first world load, under
    /// "RandomSpawn tasks self-check" in the log. Names checked against docs/catalog/game-catalog.md (game data).
    /// Rewards are deliberately small: food, ammunition, a few materials, coins. Nothing that skips a tier.
    /// </remarks>
    internal static class TaskTable
    {
        public const string Gather = "Gather";
        public const string Hunt = "Hunt";
        public const string Craft = "Craft";
        public const string Build = "Build";
        public const string Lore = "Raven";

        public static readonly string[] Groups = { Gather, Hunt, Craft, Build, Lore };

        public static readonly IReadOnlyList<StarterTask> Tasks = new List<StarterTask>
        {
            // --- Gather ---
            T("g-wood", Gather, "A woodpile", "Pick up 30 wood.", TaskKind.Pickup, "Wood", 30, R("Resin", 5, "resin")),
            T("g-stone", Gather, "Stones for the hearth", "Pick up 20 stone.", TaskKind.Pickup, "Stone", 20, R("CookedMeat", 2, "cooked boar meat")),
            T("g-flint", Gather, "Flint from the shore", "Pick up 5 flint, by rivers and the sea.", TaskKind.Pickup, "Flint", 5, R("Feathers", 5, "feathers")),
            T("g-berries", Gather, "Raspberry season", "Pick up 15 raspberries.", TaskKind.Pickup, "Raspberry", 15, R("Honey", 3, "honey")),
            T("g-mushrooms", Gather, "Mushrooms", "Pick up 8 mushrooms, under the trees.", TaskKind.Pickup, "Mushroom", 8, R("Coins", 10, "coins")),
            T("g-resin", Gather, "Sticky stuff", "Pick up 5 resin, from trees and greylings.", TaskKind.Pickup, "Resin", 5, R("Coins", 15, "coins")),
            T("g-hides", Gather, "Hides and scraps", "Pick up 5 deer hides or leather scraps.", TaskKind.Pickup, "DeerHide|LeatherScraps", 5,
              R("CookedDeerMeat", 2, "cooked deer meat")),
            T("g-meal", Gather, "A proper meal", "Have three different foods in you at once.", TaskKind.FoodSlots, null, 3, R("Coins", 20, "coins")),

            // --- Hunt ---
            T("h-deer", Hunt, "Deer hunt", "Kill 3 deer.", TaskKind.Kill, "Deer", 3, R("ArrowFlint", 10, "flinthead arrows")),
            T("h-boar", Hunt, "Boar", "Kill 3 boar.", TaskKind.Kill, "Boar", 3, R("LeatherScraps", 5, "leather scraps")),
            T("h-neck", Hunt, "Necks by the water", "Kill 2 necks.", TaskKind.Kill, "Neck", 2, R("NeckTailGrilled", 3, "grilled neck tails")),
            T("h-greyling", Hunt, "Greylings", "Kill 3 greylings.", TaskKind.Kill, "Greyling", 3, R("Resin", 10, "resin")),
            T("h-eikthyr", Hunt, "The stag at the altar", "Defeat Eikthyr. Two deer trophies call him.", TaskKind.Kill, "Eikthyr", 1,
              R("Coins", 50, "coins"), R("CookedDeerMeat", 5, "cooked deer meat")),

            // --- Craft ---
            T("c-axe", Craft, "A flint axe", "Craft a flint axe at a workbench.", TaskKind.Craft, "AxeFlint", 1, R("Coins", 10, "coins")),
            T("c-bow", Craft, "A crude bow", "Craft a crude bow.", TaskKind.Craft, "Bow", 1, R("ArrowWood", 20, "wood arrows")),
            T("c-shield", Craft, "A wooden shield", "Craft a wood shield.", TaskKind.Craft, "ShieldWood", 1, R("Resin", 5, "resin")),
            T("c-leather", Craft, "Dressed in leather", "Craft 2 leather pieces: tunic, trousers or helmet.", TaskKind.Craft,
              "ArmorLeatherChest|ArmorLeatherLegs|HelmetLeather", 2, R("Honey", 2, "honey")),

            // --- Build ---
            T("b-bench", Build, "A workbench", "Build a workbench.", TaskKind.Place, "piece_workbench", 1, R("Wood", 10, "wood")),
            T("b-fire", Build, "A campfire", "Build a campfire.", TaskKind.Place, "fire_pit", 1, R("CookedMeat", 2, "cooked boar meat")),
            T("b-chest", Build, "A chest", "Build a chest.", TaskKind.Place, "piece_chest_wood", 1, R("Coins", 10, "coins")),
            T("b-bed", Build, "Somewhere to wake", "Build a bed under a roof and claim it.", TaskKind.SpawnPoint, null, 1, R("Coins", 10, "coins")),
            new StarterTask
            {
                Id = "b-house", Group = Build, Title = "A roof over your head",
                How = "Rest by a fire under your roof, your bed near, 20 s.",
                Kind = TaskKind.Home, Count = 20f, Unit = " s",
                Rewards = new[] { R("CookedDeerMeat", 5, "cooked deer meat") },
            },

            // --- The raven (owner, 2026-12-14: "talk to raven x times", with a boon) ---
            new StarterTask
            {
                Id = "r-raven", Group = Lore, Title = "Hear the raven out",
                How = "Talk to the raven: 5 different things he tells you.",
                Kind = TaskKind.Raven, Count = 5f, Boon = true,
            },
        };

        /// <summary>The raven's task, or null if the table has none.</summary>
        public static readonly StarterTask RavenTask = Tasks.FirstOrDefault(t => t.Kind == TaskKind.Raven);

        public static StarterTask ById(string id) => Tasks.FirstOrDefault(t => t.Id == id);

        private static StarterTask T(string id, string group, string title, string how, TaskKind kind, string param, float count,
                                     params Reward[] rewards) =>
            new StarterTask { Id = id, Group = group, Title = title, How = how, Kind = kind, Param = param, Count = count, Rewards = rewards };

        private static Reward R(string item, int count, string label) => new Reward { Item = item, Count = count, Label = label };

        /// <summary>The prefabs of "A|B".</summary>
        public static string[] Names(string param) =>
            string.IsNullOrEmpty(param) ? new string[0] : param.Split('|').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
    }
}
