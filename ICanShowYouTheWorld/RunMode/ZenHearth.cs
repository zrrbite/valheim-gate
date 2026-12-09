using System;
using System.Collections.Generic;
using System.Globalization;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>What Hearth-strong gives at one rank, sanitised and capped (<see cref="ZenHearth.Compute"/>).</summary>
    public struct ZenHearthValues
    {
        /// <summary>The rank the values are for: the homestead quests done, capped at <see cref="ZenHearth.MaxRank"/>.</summary>
        public int Rank;

        /// <summary>Every attack's damage is multiplied by this: SE_Stats.m_damageModifier, 1 being none.</summary>
        public float DamageMultiplier;

        /// <summary>
        /// The ADDED fraction of body armour, as SE_Stats.m_armorMultiplier wants it (ModifyArmorMods does
        /// <c>armor *= 1 + m_armorMultiplier</c>): 0.36 is +36%, 0 is none.
        /// </summary>
        public float ArmorMultiplier;

        /// <summary>Added to base health (Player.m_baseHP), through the field ledger. 0 is none.</summary>
        public float HealthBonus;

        /// <summary>True when the values change nothing: rank 0, or every rate 0.</summary>
        public bool IsIdentity => DamageMultiplier == 1f && ArmorMultiplier == 0f && HealthBonus == 0f;
    }

    /// <summary>
    /// Hearth-strong (Zen, 2026-12-09): a permanent, growing strength ranked by the homestead quests done
    /// (<see cref="ZenJournal.HomeQuestsDone"/>). The owner: "The hope is that doing hearth quests makes you
    /// powerful enough that it's kind of zen to kill bosses." Zen's boons run dry in the early Black Forest;
    /// this does not.
    /// </summary>
    /// <remarks>
    /// The rank is DERIVED from the character's done quest ids every time it is read, never stored, so it is
    /// retroactive (a character with quests done before this existed is already strong) and cannot drift from
    /// the journal. Each rate is per rank and comes from the config; a non-finite or negative rate counts as
    /// 0, and the rank's effect stops at <see cref="MaxRank"/> so a later build that adds quests cannot make
    /// the curve run away. Pure and tested; ZenPowers carries it out.
    /// </remarks>
    public static class ZenHearth
    {
        /// <summary>The rank past which nothing more is given. Well above the homestead quests this build has.</summary>
        public const int MaxRank = 80;

        public const float DefaultDamagePerRank = 0.02f;
        public const float DefaultArmorPerRank = 0.015f;
        public const float DefaultHealthPerRank = 1f;

        /// <summary>The rank whose effect is given: 0 to <see cref="MaxRank"/>.</summary>
        public static int EffectiveRank(int rank) => rank < 0 ? 0 : rank > MaxRank ? MaxRank : rank;

        /// <summary>A rate as it is used: a non-finite or negative one (or a config typo read as NaN) is 0.</summary>
        public static float SanitizeRate(float rate) =>
            float.IsNaN(rate) || float.IsInfinity(rate) || rate < 0f ? 0f : rate;

        /// <summary>The three values at <paramref name="rank"/>, sanitised and capped.</summary>
        public static ZenHearthValues Compute(int rank, float damagePerRank, float armorPerRank, float healthPerRank)
        {
            int r = EffectiveRank(rank);
            return new ZenHearthValues
            {
                Rank = r,
                DamageMultiplier = Finite(1f + r * SanitizeRate(damagePerRank), 1f),
                ArmorMultiplier = Finite(r * SanitizeRate(armorPerRank), 0f),
                HealthBonus = Finite(r * SanitizeRate(healthPerRank), 0f),
            };
        }

        /// <summary>The status effect's name on the HUD: "Hearth-strong 24".</summary>
        public static string Name(int rank) => "Hearth-strong " + EffectiveRank(rank).ToString(CultureInfo.InvariantCulture);

        /// <summary>The top-left line when a homestead quest raises the rank: "Hearth-strong 25."</summary>
        public static string RankLine(int rank) => Name(rank) + ".";

        /// <summary>
        /// "+48% damage, +36% armour, +24 health". A part whose RATE is 0 is left out (it would read +0% for
        /// ever); at rank 0 the others read +0, which says what the line is for. See <see cref="Parts"/>.
        /// </summary>
        public static string Effects(int rank, float damagePerRank, float armorPerRank, float healthPerRank) =>
            Parts(rank, damagePerRank, armorPerRank, healthPerRank, armour: true);

        /// <summary>
        /// The one line the journal shows: "Hearth-strong 24: +48% damage, +36% armour, +24 health". With every
        /// rate 0, the name alone.
        /// </summary>
        public static string Describe(int rank, float damagePerRank, float armorPerRank, float healthPerRank)
        {
            string parts = Effects(rank, damagePerRank, armorPerRank, healthPerRank);
            return parts.Length == 0 ? Name(rank) : Name(rank) + ": " + parts;
        }

        /// <summary>
        /// The status effect's tooltip. Armour is left out: SE_Stats' own tooltip prints m_armorMultiplier as
        /// "$item_armor: +36%" under it, and the damage modifier and the health it does not print at all.
        /// </summary>
        public static string Tooltip(int rank, float damagePerRank, float armorPerRank, float healthPerRank)
        {
            string parts = Parts(rank, damagePerRank, armorPerRank, healthPerRank, armour: false);
            const string Lead = "Every homestead quest you finish makes you stronger.";
            return parts.Length == 0 ? Lead : Lead + "\n" + parts;
        }

        /// <summary>
        /// Whole percents and health to one decimal, rounded half away from zero. The products are taken to four
        /// places first: 0.015f is a hair under 0.015, and 3 x 0.015f x 100 must read 5 (4.5 rounded), not 4.
        /// </summary>
        private static string Parts(int rank, float damagePerRank, float armorPerRank, float healthPerRank, bool armour)
        {
            int r = EffectiveRank(rank);
            float d = SanitizeRate(damagePerRank), a = SanitizeRate(armorPerRank), h = SanitizeRate(healthPerRank);

            var parts = new List<string>();
            if (d > 0f) parts.Add("+" + Rounded(r * (double)d * 100.0, 0, "0") + "% damage");
            if (armour && a > 0f) parts.Add("+" + Rounded(r * (double)a * 100.0, 0, "0") + "% armour");
            if (h > 0f) parts.Add("+" + Rounded(r * (double)h, 1, "0.#") + " health");
            return string.Join(", ", parts.ToArray());
        }

        private static string Rounded(double value, int digits, string format)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return "?";
            // Math.Round(double, 4) leaves a value past 1e16 as it is, which is the right answer there too.
            double clean = Math.Round(value, 4, MidpointRounding.AwayFromZero);
            return Math.Round(clean, digits, MidpointRounding.AwayFromZero).ToString(format, CultureInfo.InvariantCulture);
        }

        private static float Finite(float value, float fallback) =>
            float.IsNaN(value) || float.IsInfinity(value) ? fallback : value;
    }
}
