using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace RandomSpawn.Tasks
{
    /// <summary>A boon: a modest, permanent power for one character on one world, made of SE_Stats fields only.</summary>
    internal sealed class BoonDef
    {
        public string Id;
        public string Name;
        public string Description;

        /// <summary>The item prefab whose icon the status effect borrows.</summary>
        public string IconItem;

        public Action<SE_Stats> Fill;
    }

    /// <summary>
    /// The raven's boons (the saga's Zen boons, ICanShowYouTheWorld/RunMode/ZenBoons.cs, borrowed by name and idea and
    /// made smaller), and the one status effect that carries the chosen one.
    /// </summary>
    /// <remarks>
    /// Game facts (1.0.32, decompiled): SEMan.AddStatusEffect(StatusEffect) clones what it is handed and keys on the
    /// asset name's stable hash, so a template made with ScriptableObject.CreateInstance needs no ObjectDB entry when it
    /// is added on the owner (the local player). Nothing of a status effect is saved with the character, and a death
    /// clears them all (Player.OnDeath: RemoveAllStatusEffects), so TaskTracker puts it back on every poll it is
    /// missing. Only SE_Stats' own modifier fields are used; each is read by the game where it says (Player.CheckRun,
    /// Player.RaiseSkill, Humanoid.BlockAttack, Character.ApplyDamage, ...). An effect with no icon would still work
    /// but would not show on the HUD (SEMan.GetHUDStatusEffects skips it).
    ///
    /// Left out on purpose: frost resistance, because ANY frost resistance switches off Cold and Freezing entirely
    /// (Player.UpdateEnvStatusEffects), which would skip the Mountain's gate; and max health, which SE_Stats cannot give.
    /// </remarks>
    internal static class TaskBoons
    {
        /// <summary>Every boon's effect name starts with this; one boon per character per world.</summary>
        private const string EffectPrefix = "RandomSpawn_boon_";

        public const int OfferSize = 3;

        public static readonly IReadOnlyList<BoonDef> Pool = new List<BoonDef>
        {
            B("fleet", "Fleet-footed", "You move 10% faster.", "TrophyDeer", se => se.m_speedModifier = 0.10f),
            B("mule", "Packmule", "You carry 50 more.", "BeltStrength", se => se.m_addMaxCarryWeight = 50f),
            B("tireless", "Tireless", "Stamina comes back 25% faster.", "MeadStaminaMinor", se => se.m_staminaRegenMultiplier = 1.25f),
            B("mend", "Mending", "Health comes back 25% faster.", "MeadHealthMinor", se => se.m_healthRegenMultiplier = 1.25f),
            B("wayfarer", "Wayfarer", "Running and jumping cost 15% less stamina.", "ArmorLeatherLegs", se =>
            {
                se.m_runStaminaDrainModifier = -0.15f;
                se.m_jumpStaminaUseModifier = -0.15f;
            }),
            B("surefoot", "Sure-footed", "Falls hurt half as much.", "Feathers", se => se.m_fallDamageModifier = -0.5f),
            B("steady", "Steady Hands", "Blocking costs 20% less stamina.", "ShieldWood", se => se.m_blockStaminaUseModifier = -0.2f),
            B("thickskin", "Thick-skinned", "Blunt blows hurt you a little less.", "TrophyBoar", se =>
                se.m_mods.Add(new HitData.DamageModPair { m_type = HitData.DamageType.Blunt, m_modifier = HitData.DamageModifier.SlightlyResistant })),
            B("irongut", "Irongut", "Poison hurts you a little less.", "MeadPoisonResist", se =>
                se.m_mods.Add(new HitData.DamageModPair { m_type = HitData.DamageType.Poison, m_modifier = HitData.DamageModifier.SlightlyResistant })),
            B("study", "Quick Study", "Every skill rises 20% faster.", "TrophyNeck", se =>
            {
                se.m_raiseSkill = Skills.SkillType.All;
                se.m_raiseSkillModifier = 0.2f;
            }),
            B("sharp", "Sharpened", "Everything you swing or shoot hits 10% harder.", "KnifeFlint", se =>
            {
                se.m_modifyAttackSkill = Skills.SkillType.All;
                se.m_damageModifier = 1.1f;
            }),
        };

        private static readonly Dictionary<string, SE_Stats> Templates = new Dictionary<string, SE_Stats>();
        private static readonly System.Random Rng = new System.Random();

        public static BoonDef ById(string id) => Pool.FirstOrDefault(b => b.Id == id);

        /// <summary>Three different boons, at random.</summary>
        public static List<string> DrawOffer() =>
            Pool.Select(b => b.Id).OrderBy(_ => Rng.Next()).Take(OfferSize).ToList();

        private static int Hash(string id) => (EffectPrefix + id).GetStableHashCode();

        /// <summary>
        /// Keeps the boon <paramref name="id"/> on the player, and no other of ours; null keeps none. Cheap when nothing
        /// changes: a few hash lookups. Returns true when it added the effect just now.
        /// </summary>
        public static bool Hold(Player player, string id)
        {
            if (player == null) return false;   // Unity's ==: a destroyed player holds nothing
            var seman = player.GetSEMan();
            if (seman == null) return false;

            var keep = id != null ? ById(id) : null;
            foreach (var b in Pool)
            {
                if (keep != null && b.Id == keep.Id) continue;
                int h = Hash(b.Id);
                if (seman.HaveStatusEffect(h)) seman.RemoveStatusEffect(h, quiet: true);
            }

            if (keep == null || seman.HaveStatusEffect(Hash(keep.Id))) return false;
            var template = Template(keep);
            if (template == null) return false;
            return seman.AddStatusEffect(template) != null;
        }

        /// <summary>The boon's template, built once; its icon is looked up again while it has none (ObjectDB may be late).</summary>
        private static SE_Stats Template(BoonDef b)
        {
            if (!Templates.TryGetValue(b.Id, out var se) || se == null)
            {
                se = ScriptableObject.CreateInstance<SE_Stats>();
                se.hideFlags = HideFlags.DontUnloadUnusedAsset;   // its clones on the player share it: keep it across scene loads
                se.name = EffectPrefix + b.Id;
                se.m_name = b.Name;
                se.m_tooltip = b.Description + "\nA boon from the raven, for this world.";
                se.m_ttl = 0f;   // no ttl: it lasts until taken off (or a death, after which it is put back)
                b.Fill(se);
                Templates[b.Id] = se;
            }
            if (se.m_icon == null) se.m_icon = Icon(b.IconItem);
            return se;
        }

        /// <summary>An item prefab's icon, or null.</summary>
        public static Sprite Icon(string itemPrefab)
        {
            try
            {
                var go = ObjectDB.instance != null && !string.IsNullOrEmpty(itemPrefab) ? ObjectDB.instance.GetItemPrefab(itemPrefab) : null;
                var drop = go != null ? go.GetComponent<ItemDrop>() : null;
                return drop != null && drop.m_itemData != null ? drop.m_itemData.GetIcon() : null;
            }
            catch
            {
                return null;
            }
        }

        private static BoonDef B(string id, string name, string description, string iconItem, Action<SE_Stats> fill) =>
            new BoonDef { Id = id, Name = name, Description = description, IconItem = iconItem, Fill = fill };
    }
}
