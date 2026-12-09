using System;
using System.Collections.Generic;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// The ways' numbers and rules (2026-10-08, class balance; docs/superpowers/specs/2026-10-08-class-balance-design.md).
    /// Pure, so every number is tested; BoonEffects applies them.
    /// </summary>
    public static class WayRules
    {
        /// <summary>Stacked weapon bonuses stop here (spec, "The damage ceiling"): x4.5 was reachable.</summary>
        public const float WeaponCeiling = 2.5f;

        /// <summary>The product of the live weapon factors, capped at <see cref="WeaponCeiling"/>.</summary>
        public static float WeaponProduct(IEnumerable<float> factors) => Math.Min(WeaponCeiling, RawProduct(factors));

        /// <summary>True when the live weapon factors multiply PAST the ceiling, so the BOONS page can say a further
        /// damage card adds nothing.</summary>
        public static bool WeaponCeilingReached(IEnumerable<float> factors) => RawProduct(factors) > WeaponCeiling;

        /// <summary>
        /// What the chop and pickaxe channels are multiplied by: the weapon product times Zen's Keen tools factor, under
        /// the same ceiling (docs/superpowers/specs/2026-12-09-zen-mode-design.md, phase 2b). A factor below 1 (or NaN)
        /// is read as 1, so with no Keen tools this is exactly <paramref name="weaponProduct"/>.
        /// </summary>
        /// <param name="weaponProduct">The capped product, <see cref="WeaponProduct"/>. Once that is at the ceiling,
        /// the tool channels are too.</param>
        public static float ToolProduct(float weaponProduct, float toolFactor) =>
            Math.Min(WeaponCeiling, weaponProduct * (toolFactor >= 1f ? toolFactor : 1f));

        private static float RawProduct(IEnumerable<float> factors)
        {
            float p = 1f;
            if (factors != null)
                foreach (var f in factors) p *= f;
            return p;
        }

        /// <summary>Gods felled for each tempering: Bonemass, Moder, Yagluth, the Queen (spec, "Tempering"). Read-only,
        /// since every tempering reads it.</summary>
        public static readonly IReadOnlyList<int> TemperGods = Array.AsReadOnly(new[] { 3, 4, 5, 6 });

        public static bool Tempered(int gods, TemperSlot slot) => gods >= TemperGods[(int)slot];

        /// <summary>Shown once its god is the next to fall: naming a later act's god would spoil it.</summary>
        public static bool TemperShown(int gods, TemperSlot slot) => gods >= TemperGods[(int)slot] - 1;

        private static readonly Dictionary<string, string[]> TemperLines = new Dictionary<string, string[]>
        {
            { "hunter",    new[] { "Packbrother calls three", "Thor's bow's element strikes half again as hard",
                                   "Unseen lasts 30 s", "your pack mends 2 a second" } },
            { "volva",     new[] { "Bonecaller raises three", "Mending every 60 s", "Thor's Wrath reaches 9 m",
                                   "Hearthlight mends up to 12 a second" } },
            { "berserker", new[] { "Rend reaches half again as far", "Blood Rage holds 25 s", "Warcry reaches 12 m",
                                   "Fury to +75% (fifteen hits)" } },
            { "huskarl",   new[] { "Shield Bash reaches 6 m", "Shield Wall stands 30 s", "Last Stand lasts 10 s",
                                   "Guard mends double" } },
            { "skald",     new[] { "the Marching Song: +30%", "the War Song: +35%", "Bragi's saga mends up to 9 a second",
                                   "two songs at once" } },
            { "saefari",   new[] { "Undertow reaches 9 m", "Stormcaller lasts 30 s", "Sea Legs lasts 10 min",
                                   "your Ward on land is as strong as at sea" } },
            { "smidr",     new[] { "two watch-posts at once", "the Field Forge stands 3 min", "the Master's Minute lasts 2 min",
                                   "Forge-skin: armour doubled" } },
        };

        /// <summary>What a tempering does, for the HUD's BOONS page. Empty for an unknown way.</summary>
        public static string TemperLine(string classId, TemperSlot slot) =>
            classId != null && TemperLines.TryGetValue(classId, out var lines) ? lines[(int)slot] : "";

        /// <summary>
        /// Menagerie's beasts by biome (spec, "The Hunter"): it rolled from all six from Act II, so a Hunter rerolled every
        /// 90 s until a Lox (1000 health) came.
        /// </summary>
        public static IList<string> MenagerieBeasts(int gods)
        {
            var beasts = new List<string> { "Boar", "Hen", "Chicken" };
            if (gods >= 3) beasts.Add("Wolf");
            if (gods >= 4) beasts.Add("Lox");
            if (gods >= 6) beasts.Add("Asksvin");
            return beasts;
        }

        // --- The Hunter ---
        public static int PackSize(int gods) => Tempered(gods, TemperSlot.Rung1) ? 3 : 2;
        public static float BowElementScale(int gods) => Tempered(gods, TemperSlot.Rung2) ? 1.5f : 1f;
        public static float UnseenSeconds(int gods) => Tempered(gods, TemperSlot.Rung3) ? 30f : 20f;
        public static float PackRegenPerSecond(int gods) => Tempered(gods, TemperSlot.Engine) ? 2f : 0f;

        // --- The Völva ---
        /// <summary>3 a second, +1 per god, to 8; the Queen's tempering lifts it to 12 at once, so "Hearthlight mends up to
        /// 12 a second" is true the moment its line turns green (3 + gods reached only 9 at the Queen).</summary>
        public static float HearthlightPerSecond(int gods) =>
            Tempered(gods, TemperSlot.Engine) ? 12f : Math.Min(8f, 3f + Math.Max(0, gods));
        public static int BoneCount(int gods) => Tempered(gods, TemperSlot.Rung1) ? 3 : 2;

        /// <summary>
        /// How many a Packbrother or Bonecaller call brings: the ranks topped up to <paramref name="size"/> (PackSize,
        /// BoneCount), the <paramref name="standing"/> left where they are. Zero is a refusal that spends no cooldown
        /// (2026-10-08, the final review): the cards' 240 s and 120 s were never spent, so a call could be pressed again
        /// at once.
        /// </summary>
        public static int RanksToFill(int size, int standing) => Math.Max(0, size - Math.Max(0, standing));

        /// <summary>
        /// Which follower goes home to make room at the retinue's cap: the oldest one not in <paramref name="keep"/> (the
        /// caller's own ranks), or -1 when there is none. A top-up that sent its own wolf home to call a wolf would call
        /// nobody, so a retinue that is all the caller's own refuses instead.
        /// </summary>
        public static int SendHomeIndex<T>(IList<T> retinue, ICollection<T> keep)
        {
            if (retinue == null) return -1;
            for (int i = 0; i < retinue.Count; i++)
                if (keep == null || !keep.Contains(retinue[i])) return i;
            return -1;
        }
        public static float MendingCooldown(int gods) => Tempered(gods, TemperSlot.Rung2) ? 60f : 90f;
        public static float WrathRadius(int gods) => Tempered(gods, TemperSlot.Rung3) ? 9f : 6f;

        // --- The Berserker ---
        public const float BloodiedShare = 0.1f;
        public static int FuryMax(int gods) => Tempered(gods, TemperSlot.Engine) ? 15 : 10;
        public static float RageSeconds(int gods) => Tempered(gods, TemperSlot.Rung2) ? 25f : 15f;
        public static float RendRadius(int gods) => Tempered(gods, TemperSlot.Rung1) ? 7.5f : 5f;
        public static float WarcryRadius(int gods) => Tempered(gods, TemperSlot.Rung3) ? 12f : 8f;

        // --- The Húskarl ---
        public const float GuardStaminaRefund = 0.5f;
        private static float GuardFactor(int gods, bool wall) => (wall ? 2f : 1f) * (Tempered(gods, TemperSlot.Engine) ? 2f : 1f);
        public static float GuardBlockHeal(int gods, bool wall) => 4f * GuardFactor(gods, wall);
        public static float GuardParryHeal(int gods, bool wall) => 10f * GuardFactor(gods, wall);
        public static float BashRadius(int gods) => Tempered(gods, TemperSlot.Rung1) ? 6f : 4f;
        public static float WallSeconds(int gods) => Tempered(gods, TemperSlot.Rung2) ? 30f : 20f;
        public static float LastStandSeconds(int gods) => Tempered(gods, TemperSlot.Rung3) ? 10f : 6f;

        // --- The Skald ---
        public const float CrescendoSeconds = 5f;
        public const float CrescendoEvery = 20f;
        public static float MarchSpeed(int gods) => Tempered(gods, TemperSlot.Rung1) ? 0.3f : 0.2f;
        public static float WarDamage(int gods) => Tempered(gods, TemperSlot.Rung2) ? 1.35f : 1.25f;
        /// <summary>3 a second, +1 per god, to 6; Yagluth's tempering lifts it to 9 at once, so "Bragi's saga mends up to
        /// 9 a second" is true the moment its line turns green (3 + gods was 8 at Yagluth).</summary>
        public static float BragiPerSecond(int gods) =>
            Tempered(gods, TemperSlot.Rung3) ? 9f : Math.Min(6f, 3f + Math.Max(0, gods));
        public static bool CrescendoDue(float now, float last) => now - last >= CrescendoEvery;
        public static int SongsAtOnce(int gods) => Tempered(gods, TemperSlot.Engine) ? 2 : 1;

        // --- The Sæfari ---
        public const int SaefariCoinFactor = 2;
        public static int SaefariPrice(int price) => (price + 1) / 2;
        /// <summary>Her ship sails a tier above what is fitted, to the top tier.</summary>
        public static int SeaShipTier(int bought) => Math.Min(ShipFittings.MaxTier(FittingKind.Sail), Math.Max(0, bought) + 1);
        public static int SeaWardTier(int bought) => SeaShipTier(bought);
        /// <summary>On land her Ward is one tier weaker than at sea, never below I; the Queen's tempering lifts the penalty.</summary>
        public static int LandWardTier(int bought, int gods) =>
            Tempered(gods, TemperSlot.Engine) ? SeaWardTier(bought) : Math.Max(1, SeaWardTier(bought) - 1);
        public static float UndertowRadius(int gods) => Tempered(gods, TemperSlot.Rung1) ? 9f : 6f;
        public static float StormcallerSeconds(int gods) => Tempered(gods, TemperSlot.Rung2) ? 30f : 20f;
        public static float SeaLegsSeconds(int gods) => Tempered(gods, TemperSlot.Rung3) ? 600f : 300f;

        // --- The Smiðr ---
        public static float ArmourFactor(int gods) => Tempered(gods, TemperSlot.Engine) ? 2f : 1.5f;
        public static int WatchPosts(int gods) => Tempered(gods, TemperSlot.Rung1) ? 2 : 1;
        public static string WatchPostBolt(int gods) => gods >= 6 ? "TurretBoltFlametal" : gods >= 3 ? "TurretBolt" : "TurretBoltWood";
        public static float FieldForgeSeconds(int gods) => Tempered(gods, TemperSlot.Rung2) ? 180f : 90f;
        public static float MastersMinuteSeconds(int gods) => Tempered(gods, TemperSlot.Rung3) ? 120f : 60f;
    }

    /// <summary>What a god tempers: a way's three rungs, then its engine.</summary>
    public enum TemperSlot { Rung1 = 0, Rung2 = 1, Rung3 = 2, Engine = 3 }

    /// <summary>The Skald's standing songs, one per rung.</summary>
    public enum SkaldSong { None, March, War, Bragi }
}
