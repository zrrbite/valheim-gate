using System;
using System.Collections.Generic;
using System.Linq;
using ICanShowYouTheWorld.Core;
using UnityEngine;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// Applies Run Mode's empowerment baseline and heat scaling via Valheim's built-in
    /// world-modifier global keys (ZoneSystem.SetGlobalKey), and restores them afterward.
    /// </summary>
    public class WorldModifiers
    {
        /// <summary>
        /// Sentinel original meaning "this world had no value for the key before the run", which is
        /// restored by removing the key rather than by writing a number. Rates are never negative,
        /// so it cannot collide with a real one — and unlike NaN it survives a round trip through
        /// JsonUtility, which writes NaN as a bare token no JSON parser will read back.
        /// </summary>
        private const float KeyWasAbsent = -1f;

        /// <summary>
        /// The lowest stored percentage that could have come from the game itself. Valheim's own
        /// world-modifier presets sit between 50 and 300; anything below this is damage from a
        /// pre-alpha17 build of this mod. See <see cref="Sanitize"/>.
        /// </summary>
        private const float MinSaneRatePercent = 5f;

        private readonly Dictionary<GlobalKeys, float> _originalValues = new Dictionary<GlobalKeys, float>();

        /// <summary>Who holds these keys, for the restore and import log lines: "Run Mode" or "Zen".</summary>
        private readonly string _label;

        /// <summary>What a flag is set FOR in the log: the run sets its one flag for a boon.</summary>
        private readonly string _flagFor;

        /// <summary>
        /// Whether a captured or imported original under <see cref="MinSaneRatePercent"/> is treated
        /// as damage. True for the run, whose keys are rates no player can set that low. False for
        /// Zen, whose keys (raids, durability, skill loss on death, ...) are ones a player or another
        /// tool may legitimately have set low or to 0, so its instance must hand back exactly what it
        /// found.
        /// </summary>
        private readonly bool _sanitize;

        /// <summary>The run's instance: labelled "Run Mode", sanitising originals, exactly as before Zen.</summary>
        public WorldModifiers() : this(null, sanitizeOriginals: true) { }

        /// <param name="owner">Names the holder in the log; null is the run.</param>
        /// <param name="sanitizeOriginals">See <see cref="_sanitize"/>.</param>
        public WorldModifiers(string owner, bool sanitizeOriginals)
        {
            _label = owner ?? "Run Mode";
            _flagFor = owner ?? "a boon";
            _sanitize = sanitizeOriginals;
        }

        /// <summary>True while any original is held, which is what a restore would put back.</summary>
        public bool HoldsOriginals => _originalValues.Count > 0;

        /// <summary>
        /// Writes a rate key as the PERCENTAGE the game expects, not as a bare multiplier.
        ///
        /// This is the single most important line in the file. Game.UpdateWorldRates reads each of
        /// these keys through a helper that does <c>rate = parsed / 100</c> (verified in the IL:
        /// <c>Game.&lt;UpdateWorldRates&gt;g__trySetScalarKey</c>, whose "defaultValue 1, multiplier
        /// 100" arguments mean an absent key is 1.0x and a stored 100 is also 1.0x). Writing a bare
        /// 3 for "triple resources" therefore asked for 0.03x, and every empowerment this mode
        /// grants was silently inverted into a crippling penalty: 3x resources became 3% (Mathf.Ceil
        /// floored every drop to one — the field-reported "I chop a tree and get 1 wood"), 1.5x
        /// stamina regen became 1.5% (stamina that never came back), and heat's enemy scaling made
        /// enemies WEAKER as the run got hotter.
        /// </summary>
        private static void SetRate(GlobalKeys key, float multiplier)
        {
            ZoneSystem.instance.SetGlobalKey(key, multiplier * 100f);
        }

        /// <summary>
        /// Applies the run's baseline resource/skill/stamina rates. Saves each key's
        /// pre-run value the first time it is touched.
        /// </summary>
        public void ApplyBaseline(IConfiguration cfg)
        {
            if (ZoneSystem.instance == null) return;

            SaveOriginal(GlobalKeys.ResourceRate);
            SaveOriginal(GlobalKeys.SkillGainRate);
            SaveOriginal(GlobalKeys.MoveStaminaRate);
            SaveOriginal(GlobalKeys.StaminaRegenRate);
            SaveOriginal(GlobalKeys.StaminaRate);

            SetRate(GlobalKeys.ResourceRate, cfg.RunResourceRate);
            SetRate(GlobalKeys.SkillGainRate, cfg.RunSkillGainRate);
            SetRate(GlobalKeys.MoveStaminaRate, cfg.RunMoveStaminaRate);
            SetRate(GlobalKeys.StaminaRegenRate, cfg.RunStaminaRegenRate);
            SetRate(GlobalKeys.StaminaRate, cfg.RunStaminaRate);
            RefreshRates();

            Debug.Log("[ICanShowYouTheWorld] Run Mode baseline world modifiers applied " +
                $"(resource={cfg.RunResourceRate}, skill={cfg.RunSkillGainRate}, " +
                $"moveStamina={cfg.RunMoveStaminaRate}, staminaRegen={cfg.RunStaminaRegenRate}, " +
                $"stamina={cfg.RunStaminaRate}).");
        }

        /// <summary>
        /// Writes one rate key as a BASELINE times a boon multiplier (1 for "no boon held"). Used by
        /// every boon whose effect is a world rate — Quick Study on SkillGainRate, Bountiful on
        /// ResourceRate — and by the host's refresh after its own baseline pass.
        ///
        /// <paramref name="baseRate"/> must be the pristine CONFIG value, never the key's current
        /// contents. That is the whole safety of this method sitting beside <see cref="ApplyBaseline"/>:
        /// two writers on one value corrupt each other the moment either treats the other's output as
        /// its starting point, and this mode has paid for that lesson three times. Recomputed from the
        /// baseline on every call, so order and repetition stop mattering entirely.
        ///
        /// The pre-run original is saved as usual, so RestoreAll still hands the world back exactly
        /// what it had.
        /// </summary>
        public void ApplyBoostedRate(GlobalKeys key, float baseRate, float boonMultiplier)
        {
            if (ZoneSystem.instance == null) return;

            SaveOriginal(key);
            SetRate(key, baseRate * Mathf.Max(0.01f, boonMultiplier));
            RefreshRates();
        }

        /// <summary>
        /// Writes one rate key as a plain multiplier, saving the world's original first. Zen's door:
        /// it has no baseline or boon to compose, only the number its toggle asks for, and 0 is a
        /// legitimate one (no durability loss, no raids), so unlike <see cref="ApplyBoostedRate"/>
        /// nothing is floored.
        /// </summary>
        public void ApplyRate(GlobalKeys key, float multiplier)
        {
            if (ZoneSystem.instance == null) return;

            SaveOriginal(key);
            SetRate(key, Mathf.Max(0f, multiplier));
            RefreshRates();
        }

        /// <summary>
        /// Records a rate key's original WITHOUT writing it. Zen captures every original it will
        /// need, writes them to its file, and only then changes the world, so that a crash between
        /// the two can never leave a changed world with no record of what it was.
        /// </summary>
        public void CaptureRate(GlobalKeys key)
        {
            if (ZoneSystem.instance == null) return;
            SaveOriginal(key);
        }

        /// <summary>
        /// The flag half of <see cref="CaptureRate"/>: records a flag as ours-to-remove when the
        /// world does not already have it, under the same rule as <see cref="SetFlag"/> (a flag the
        /// world already has is the world's, and nothing is recorded for it). Answers whether the
        /// flag is ours. A later SetFlag(key, true) then sets it.
        /// </summary>
        public bool CaptureFlag(GlobalKeys key)
        {
            var zone = ZoneSystem.instance;
            if (zone == null) return false;

            if (_originalValues.TryGetValue(key, out float original)) return original < 0f;
            if (zone.GetGlobalKey(key)) return false;

            _originalValues[key] = KeyWasAbsent;
            return true;
        }

        /// <summary>
        /// Scales enemy damage and level-up chance with the run's current heat.
        /// Called on every heat change; does not log each call.
        /// </summary>
        public void ApplyHeat(float heat, IConfiguration cfg)
        {
            if (ZoneSystem.instance == null) return;

            SaveOriginal(GlobalKeys.EnemyDamage);
            SaveOriginal(GlobalKeys.EnemyLevelUpRate);

            SetRate(GlobalKeys.EnemyDamage,
                HeatEffects.EnemyDamageMultiplier(heat, cfg.RunHeatEnemyDamageWeight));
            // (RefreshRates below keeps the live caches in step with the key writes.)
            SetRate(GlobalKeys.EnemyLevelUpRate,
                HeatEffects.EnemyLevelUpMultiplier(heat, cfg.RunHeatEnemyLevelUpWeight));
            RefreshRates();
        }

        /// <summary>
        /// Switches a FLAG key (one with no value, such as NoBuildCost) on or off for a boon, and
        /// answers whether it acted.
        ///
        /// Only ever a key the world did NOT already have: that is the only case whose original is
        /// unambiguous. A flag carries no number, so <see cref="SaveOriginal"/>'s float read would
        /// report a key the world HAS as absent (GetGlobalKey(key, out float) fails to parse an
        /// empty value), and RestoreAll would then remove the world's own setting at run end. So
        /// the world's own flag is left alone - the answer is false and nothing is recorded - and
        /// ours is recorded as absent, which RestoreAll undoes by removing it. The record rides the
        /// run save with the rate originals, so a crash with the flag on is still put right.
        /// </summary>
        public bool SetFlag(GlobalKeys key, bool on)
        {
            var zone = ZoneSystem.instance;
            if (zone == null) return false;

            bool ours = _originalValues.TryGetValue(key, out float original) && original < 0f;

            if (on)
            {
                if (!ours)
                {
                    if (zone.GetGlobalKey(key)) return false;   // the world's own
                    _originalValues[key] = KeyWasAbsent;
                }
                zone.SetGlobalKey(key);
                Debug.Log($"[ICanShowYouTheWorld] World key '{key}' set for {_flagFor}.");
                return true;
            }

            if (!ours) return false;
            zone.RemoveGlobalKey(key);
            Debug.Log($"[ICanShowYouTheWorld] World key '{key}' cleared.");
            return true;
        }

        /// <summary>
        /// Clears a flag this run set, if it is still set - for a resume, where the window that set
        /// it did not survive the reload (pending timers are not saved) and nothing else would ever
        /// switch it off before the run ended.
        /// </summary>
        public void ReleaseFlag(GlobalKeys key)
        {
            var zone = ZoneSystem.instance;
            if (zone == null) return;

            if (_originalValues.TryGetValue(key, out float original) && original < 0f && zone.GetGlobalKey(key))
            {
                zone.RemoveGlobalKey(key);
                Debug.Log($"[ICanShowYouTheWorld] World key '{key}' was left on by an interrupted window; cleared.");
            }
        }

        /// <summary>
        /// Restores every world-modifier key touched by this instance back to its pre-run value —
        /// and REMOVES any key the world did not have before, rather than inventing a value for it.
        /// Returns false if the world is not loaded, in which case the saved originals are
        /// deliberately kept so the caller can retry once ZoneSystem comes back.
        /// </summary>
        public bool RestoreAll()
        {
            if (_originalValues.Count == 0) return true;
            if (ZoneSystem.instance == null) return false;

            foreach (var kv in _originalValues)
            {
                if (kv.Value < 0f) ZoneSystem.instance.RemoveGlobalKey(kv.Key);
                else ZoneSystem.instance.SetGlobalKey(kv.Key, kv.Value);
            }

            Debug.Log($"[ICanShowYouTheWorld] {_label} world modifiers restored ({_originalValues.Count} key(s)).");

            _originalValues.Clear();
            RefreshRates();
            return true;
        }

        /// <summary>Enum values of every key whose pre-run value has been captured.</summary>
        public List<int> ExportOriginalKeys() => _originalValues.Keys.Select(k => (int)k).ToList();

        /// <summary>Pre-run values, in the same order as <see cref="ExportOriginalKeys"/>.</summary>
        public List<float> ExportOriginalValues() => _originalValues.Values.ToList();

        /// <summary>
        /// Seeds the saved-originals dictionary from a previous session WITHOUT reading the
        /// live world. This is what stops a resumed run from mistaking its own inflated rates
        /// for the world's originals and baking them in permanently — Valheim persists valued
        /// global keys with the world save, so a wrong capture here is forever. Keys seeded
        /// this way make later SaveOriginal calls no-ops, exactly as if we had captured them
        /// ourselves before the run started.
        /// </summary>
        public void ImportOriginals(List<int> keys, List<float> values)
        {
            if (keys == null || values == null) return;

            int n = Math.Min(keys.Count, values.Count);
            for (int i = 0; i < n; i++)
            {
                var key = (GlobalKeys)keys[i];
                if (_originalValues.ContainsKey(key)) continue;
                // Sanitised on the way in as well: a save written by a pre-alpha17 build carries
                // that build's bad originals, and importing them unchecked would restore the
                // damage this run is meant to undo.
                _originalValues[key] = values[i] < 0f ? KeyWasAbsent : Checked(key, values[i]);
            }

            Debug.Log($"[ICanShowYouTheWorld] {_label} world modifier originals imported ({n} key(s)).");
        }

        /// <summary>
        /// The originals as key NAMES, for a file that must outlive the enum's numbering. Valheim
        /// 1.0.32 inserted three values into the middle of GlobalKeys and shifted every value after
        /// them, so an int written by one game version can name a different key in the next. The run
        /// still saves ints (every key it touches sits before the insertion); Zen saves names.
        /// </summary>
        public void ExportOriginalsByName(out List<string> names, out List<float> values)
        {
            names = new List<string>(_originalValues.Count);
            values = new List<float>(_originalValues.Count);
            foreach (var kv in _originalValues)
            {
                names.Add(kv.Key.ToString());
                values.Add(kv.Value);
            }
        }

        /// <summary>
        /// <see cref="ImportOriginals"/> by key name. A name this game version no longer has is
        /// skipped and logged rather than guessed at: there is no key left to restore it to.
        /// </summary>
        public void ImportOriginalsByName(List<string> names, List<float> values)
        {
            if (names == null || values == null) return;

            int n = Math.Min(names.Count, values.Count);
            int imported = 0;
            for (int i = 0; i < n; i++)
            {
                if (!TryParseKey(names[i], out var key))
                {
                    Debug.LogWarning($"[ICanShowYouTheWorld] {_label}: world key '{names[i]}' does not exist in this " +
                                     "game version; its original was skipped.");
                    continue;
                }
                if (_originalValues.ContainsKey(key)) continue;
                _originalValues[key] = values[i] < 0f ? KeyWasAbsent : Checked(key, values[i]);
                imported++;
            }

            Debug.Log($"[ICanShowYouTheWorld] {_label} world modifier originals imported ({imported} key(s)).");
        }

        /// <summary>
        /// A GlobalKeys name, exactly as the enum spells it. Enum.TryParse alone would also take a
        /// bare number ("3"), which is the very ambiguity names are stored to avoid.
        /// </summary>
        public static bool TryParseKey(string name, out GlobalKeys key)
        {
            key = default(GlobalKeys);
            if (string.IsNullOrEmpty(name)) return false;
            return Enum.TryParse(name, false, out key) && Enum.IsDefined(typeof(GlobalKeys), key) &&
                   key.ToString() == name;
        }


        /// <summary>
        /// Valheim CACHES every world-modifier rate as a static on Game (m_resourceRate,
        /// m_skillGainRate, m_enemyDamageRate, ...), refreshed only by UpdateWorldRates —
        /// normally at world load. SetGlobalKey alone therefore changes what's SAVED but not
        /// what's LIVE: drops, skill gain and heat's enemy scaling all kept reading stale
        /// caches (field-found: a 3x resource run yielding vanilla 1-wood trees). Call this
        /// after every batch of key writes.
        /// </summary>
        private static void RefreshRates()
        {
            try { ZoneSystem.instance?.UpdateWorldRates(); }
            catch (System.Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[ICanShowYouTheWorld] UpdateWorldRates failed: {ex.Message}");
            }
        }

        private void SaveOriginal(GlobalKeys key)
        {
            if (_originalValues.ContainsKey(key)) return;

            _originalValues[key] = ZoneSystem.instance.GetGlobalKey(key, out float v)
                ? Checked(key, v)
                : KeyWasAbsent;
        }

        /// <summary><see cref="Sanitize"/> for the run's instance; the value untouched for Zen's.</summary>
        private float Checked(GlobalKeys key, float rawPercent) =>
            _sanitize ? Sanitize(key, rawPercent) : rawPercent;

        /// <summary>
        /// A stored rate that no world setting could have produced is treated as damage from an
        /// earlier build of this mod, not as the world's own value — so it is restored by REMOVING
        /// the key rather than by writing the nonsense back.
        ///
        /// Builds before alpha17 wrote raw multipliers into keys the game reads as percentages,
        /// and restored an untouched key as "1" — which is 1%, not 1x. A world that has finished a
        /// run under one of those builds is therefore sitting on resourcerate=1: one wood per tree,
        /// forever, in and out of Run Mode. Nothing in Valheim's own options can set a rate that
        /// low (its presets are 50-300), so anything under <see cref="MinSaneRatePercent"/> is
        /// unambiguously ours to clean up.
        /// </summary>
        private static float Sanitize(GlobalKeys key, float rawPercent)
        {
            if (rawPercent >= MinSaneRatePercent) return rawPercent;

            Debug.LogWarning($"[ICanShowYouTheWorld] World modifier '{key}' was {rawPercent:0.##}% — " +
                             "far below anything the game can set, so it is being treated as damage " +
                             "from an earlier build and will be cleared when this run ends.");
            return KeyWasAbsent;
        }
    }
}
