using System;
using UnityEngine;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// Hearth-strong's damage and armour (<see cref="ZenHearth"/>): one SE_Stats of Zen's own on the local player,
    /// "Hearth-strong 24" on the HUD. The health half is a field loan in Zen's BoonEffects (SetHearthHealth), not here.
    /// ZenPowers decides when; this only puts the values on the player and takes them off.
    /// </summary>
    /// <remarks>
    /// Game facts (1.0.32): every player attack runs SEMan.ModifyAttack (Attack.FireProjectileBurst for bows, staffs
    /// and thrown things, DoMeleeAttack, DoAreaAttack), and SE_Stats.ModifyAttack multiplies the whole hit by
    /// m_damageModifier when m_modifyAttackSkill is All. That includes the chop and pickaxe channels, so a tree or a
    /// rock feels it too. Player.GetBodyArmor sums the worn armour and then runs SEMan.ApplyArmorMods, where
    /// SE_Stats.ModifyArmorMods does <c>armor *= 1 + m_armorMultiplier</c>; Character.RPC_Damage reads GetBodyArmor
    /// for a player, so the multiplier reaches the damage taken (and with nothing worn there is nothing to multiply).
    ///
    /// SEMan.AddStatusEffect(StatusEffect) MemberwiseClones what it is handed and keys on NameHash, the asset name's
    /// hash, so a second add of the same name is refused while one is live. A rank change therefore writes the LIVE
    /// clone's fields (the HUD reads m_name every frame); there is never a second one. The template is never destroyed:
    /// its clones share its native half (BoonEffects.HunterHush's rule). Nothing of a status effect is saved
    /// (Player.Save does not write them) and death clears them all (Player.OnDeath: RemoveAllStatusEffects), which is
    /// why ZenPowers puts it back after a respawn.
    /// </remarks>
    internal static class ZenHearthEffect
    {
        private const string Tag = "[ICanShowYouTheWorld] ";

        /// <summary>The asset name SEMan keys on. Prefixed so it can never collide with a vanilla effect's.</summary>
        internal const string EffectName = "ICSYTW_ZenHearth";

        private static readonly int EffectHash = EffectName.GetStableHashCode();

        /// <summary>The hearth piece, whose build icon is the first choice. An asset name, so it is checked (<see cref="IconSource"/>).</summary>
        private const string HearthPrefab = "hearth";

        private static SE_Stats _template;
        private static string _iconSource;

        /// <summary>Where the icon came from, for the self-check: "piece 'hearth'", "status effect 'CampFire'", or "none".</summary>
        internal static string IconSource => _iconSource ?? "none";

        internal static bool IconResolved => _template != null && _template.m_icon != null;

        /// <summary>
        /// Builds the template if it is not built yet and tries the icon again if it has none (ObjectDB and ZNetScene
        /// may not have been up the first time). Safe to call any time; the self-check calls it at rank 0 too.
        /// </summary>
        internal static void Prepare()
        {
            if (_template == null)
            {
                var se = ScriptableObject.CreateInstance<SE_Stats>();
                se.name = EffectName;
                se.m_name = ZenHearth.Name(0);
                se.m_tooltip = "";
                se.m_ttl = 0f;  // no ttl: IsDone never fires, so it lasts until Zen takes it off
                se.m_modifyAttackSkill = Skills.SkillType.All;
                se.m_damageModifier = 1f;
                se.m_armorMultiplier = 0f;
                _template = se;
            }

            if (_template.m_icon == null) _template.m_icon = ResolveIcon();
        }

        /// <summary>
        /// Puts these values on the player: the live effect is rewritten in place, or the template (filled first) is
        /// added. Values that change nothing take the effect off instead, so rank 0 shows no icon.
        /// </summary>
        internal static void Hold(Player player, ZenHearthValues values, string name, string tooltip)
        {
            if (player == null) return;   // Unity's ==: a destroyed player has nothing to hold
            var seman = player.GetSEMan();
            if (seman == null) return;

            if (values.IsIdentity)
            {
                if (seman.HaveStatusEffect(EffectHash)) seman.RemoveStatusEffect(EffectHash, quiet: true);
                return;
            }

            Prepare();
            Fill(_template, values, name, tooltip);

            var live = seman.GetStatusEffect(EffectHash);
            if (live is SE_Stats stats)
            {
                Fill(stats, values, name, tooltip);
                return;
            }

            // Something of our name that is not ours to write: off, then ours on.
            if (live != null) seman.RemoveStatusEffect(EffectHash, quiet: true);
            seman.AddStatusEffect(_template);
        }

        /// <summary>Takes the effect off the player, if it is on. True when it was.</summary>
        internal static bool Remove(Player player)
        {
            if (player == null) return false;
            var seman = player.GetSEMan();
            if (seman == null || !seman.HaveStatusEffect(EffectHash)) return false;
            return seman.RemoveStatusEffect(EffectHash, quiet: true);
        }

        private static void Fill(SE_Stats se, ZenHearthValues values, string name, string tooltip)
        {
            se.m_name = name ?? ZenHearth.Name(values.Rank);
            se.m_tooltip = tooltip ?? "";
            se.m_modifyAttackSkill = Skills.SkillType.All;
            se.m_damageModifier = values.DamageMultiplier;
            se.m_armorMultiplier = values.ArmorMultiplier;
            if (_template != null && !ReferenceEquals(se, _template)) se.m_icon = _template.m_icon;
        }

        /// <summary>
        /// The hearth's own build icon; then the game's fire (CampFire) and Rested effects' icons. None is acceptable:
        /// the effect works without one, the HUD only leaves it out (SEMan.GetHUDStatusEffects skips an icon-less one).
        /// </summary>
        private static Sprite ResolveIcon()
        {
            try
            {
                var prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(HearthPrefab) : null;
                var piece = prefab != null ? prefab.GetComponent<Piece>() : null;
                if (piece != null && piece.m_icon != null)
                {
                    _iconSource = $"piece '{HearthPrefab}'";
                    return piece.m_icon;
                }
            }
            catch (Exception ex) { Debug.LogWarning(Tag + $"Hearth-strong: the hearth's icon could not be read ({ex.Message})."); }

            foreach (var (hash, label) in new[] { (SEMan.s_statusEffectCampFire, "CampFire"), (SEMan.s_statusEffectRested, "Rested") })
            {
                try
                {
                    var se = ObjectDB.instance != null ? ObjectDB.instance.GetStatusEffect(hash) : null;
                    if (se != null && se.m_icon != null)
                    {
                        _iconSource = $"status effect '{label}' (piece '{HearthPrefab}' not found)";
                        return se.m_icon;
                    }
                }
                catch (Exception ex) { Debug.LogWarning(Tag + $"Hearth-strong: the {label} icon could not be read ({ex.Message})."); }
            }

            _iconSource = null;
            return null;
        }
    }
}
