using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ICanShowYouTheWorld.Core;
using UnityEngine;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// One world's Zen state on disk: <c>ICSYTW_zen_&lt;world&gt;.json</c> beside the config.
    /// </summary>
    /// <remarks>
    /// The originals are stored by key NAME. Valheim 1.0.32 inserted three values into the middle of
    /// GlobalKeys, so an int written under one game version names a different key under the next,
    /// and this file is meant to outlive game updates (a world can sit in Zen for months).
    /// </remarks>
    [Serializable]
    public class ZenSaveState
    {
        public string worldId;
        public string worldName;

        /// <summary>
        /// False once switched off. An "off" file still carries its originals until a world save has
        /// carried the restore to disk (see <see cref="Zen"/>), so a crash in between is put right on
        /// the next load.
        /// </summary>
        public bool enabled;

        public List<string> toggleIds;
        public List<bool> toggleStates;

        /// <summary>GlobalKeys names whose pre-Zen values are held; -1 means "the world did not have it".</summary>
        public List<string> originalKeys;
        public List<float> originalValues;

        /// <summary>The mod version that wrote the file, for whoever reads it by hand.</summary>
        public string writtenBy;
    }

    /// <summary>The one field of a run save that Zen reads. JsonUtility ignores every other field.</summary>
    [Serializable]
    internal class RunSaveWorldOnly
    {
        // Assigned by JsonUtility, which the compiler cannot see.
        public string worldId = null;
    }

    /// <summary>
    /// Zen mode (docs/superpowers/specs/2026-12-09-zen-mode-design.md): a per-world switch that sets
    /// Valheim's own world-modifier keys to a calm preset and gives the world back exactly what it
    /// had when switched off. Owned by <see cref="RunService"/>, which ticks it every frame, run or no
    /// run, and switches it off before a saga begins.
    /// </summary>
    /// <remarks>
    /// What is decided lives in <see cref="ZenPlan"/> (tested); this class carries it out. The world
    /// keys go through a <see cref="WorldModifiers"/> of Zen's own, which never sanitises: a low or
    /// zero original on one of Zen's keys can be the player's own choice, so what it found is what it
    /// restores.
    ///
    /// Crash safety, in order: every original is captured and written to the file BEFORE the first
    /// key changes. Switching off restores the world and marks the file off, keeping the originals;
    /// the file goes only once a world save that began after the restore has finished (or the world
    /// is left after one began, which is the logout's synchronous save). Until then every load of the
    /// world re-asserts the originals, because the world save that would carry the restore may not
    /// have happened before a crash.
    /// </remarks>
    public class Zen
    {
        private const string Tag = "[ICanShowYouTheWorld] ";

        private readonly IConfiguration _cfg;

        /// <summary>True while a saga is live on, or still owes its restore to, the loaded world.</summary>
        private readonly Func<bool> _runHoldsWorld;

        /// <summary>Re-writes a live run's own world keys, after a defensive switch-off restored shared ones.</summary>
        private readonly Action _reassertRun;

        private WorldModifiers _mods = NewMods();
        private Dictionary<string, bool> _toggles = ZenPlan.ReadToggles(null, null);

        /// <summary>The world this state belongs to; null between worlds. Set the moment a world is taken up.</summary>
        private string _world;
        private string _worldName;
        private bool _on;

        /// <summary>An "off" file is on disk, waiting for a world save to carry the restore.</summary>
        private bool _offFilePending;

        /// <summary>A world save has BEGUN since the restore, so the save that finishes next carries it.</summary>
        private bool _saveBegunSinceOff;

        // Kind weather's frost is a claim inside the powers' BoonEffects since phase 2b (HoldFrostClaim): it was
        // written here, a second writer on the player's damage modifiers beside the boons' one snapshot, and two
        // writers on one value corrupt each other. Wet is still taken off here.

        private static readonly FieldInfo UnderRoofField = FindUnderRoof();
        private readonly HashSet<string> _loggedFailures = new HashSet<string>();

        /// <summary>Why the last switch-on was refused, for the ZEN page. Null when there is nothing to say.</summary>
        public string Refusal { get; private set; }

        /// <summary>The road, the quests and the moments (phase 2). Ticked only while Zen is on.</summary>
        private readonly ZenJournalService _journal;

        /// <summary>
        /// Zen's powers (phase 2b): the saga's boons, the starting Packbrother, Homeward, Keen tools and the frost
        /// claim. Up while Zen is on; unwound FIRST on every way out, before the world keys go back.
        /// </summary>
        private readonly ZenPowers _powers;

        /// <param name="lightningFx">SagaItems' lightning effect, which the powers' BoonEffects asks for.</param>
        /// <param name="forceGmOff">The legacy GM toggles off, as StartRun does; run when Zen comes on.</param>
        public Zen(IConfiguration cfg, Func<bool> runHoldsWorld, Action reassertRun,
                   Func<GameObject> lightningFx = null, Action forceGmOff = null)
        {
            _cfg = cfg;
            _runHoldsWorld = runHoldsWorld ?? (() => false);
            _reassertRun = reassertRun;
            _journal = new ZenJournalService(cfg);
            _powers = new ZenPowers(cfg, _journal, lightningFx, forceGmOff);
            HookWorldSaves();
        }

        // --- What the window reads ---

        /// <summary>True while this world is in Zen.</summary>
        public bool IsOn => _on;

        /// <summary>The world Zen has read its state for, or null. The lobby waits for this to be the loaded world.</summary>
        public string SettledWorld => _world;

        /// <summary>The journal, for the ZEN page. Its view is empty until Zen has been on for a poll.</summary>
        public ZenJournalService Journal => _journal;

        /// <summary>The powers, for the offer card and the ability bar. Never null; <see cref="ZenPowers.Active"/> says whether they are up.</summary>
        public ZenPowers Powers => _powers;

        public bool IsToggleOn(string id) => id != null && _toggles.TryGetValue(id, out bool on) && on;

        /// <summary>The numbers the comfort toggles use, from the config.</summary>
        public ZenNumbers Numbers()
        {
            var n = new ZenNumbers();
            if (_cfg == null) return n;
            n.CarryWeight = _cfg.ZenCarryWeightRate;
            n.Food = _cfg.ZenFoodRate;
            n.Stamina = _cfg.ZenStaminaRate;
            n.MoveStamina = _cfg.ZenMoveStaminaRate;
            n.StaminaRegen = _cfg.ZenStaminaRegenRate;
            n.Resource = _cfg.ZenResourceRate;
            n.ToolDamage = _cfg.ZenToolDamage;
            return n;
        }

        // --- Tick ---

        /// <summary>
        /// Every frame, run or no run. Notices a world arriving or leaving by its identity changing
        /// (there is no event for it), and keeps Kind weather's player-side half and the powers going.
        /// </summary>
        public void Tick(string world, float dt)
        {
            if (world == null)
            {
                if (_world != null) LeaveWorld();
                return;
            }

            if (world != _world)
            {
                // The same signal the run's resume waits for: the world's keys are loaded once
                // ZoneSystem is up, and the player is the sign that loading is over.
                if (ZoneSystem.instance == null || Player.m_localPlayer == null) return;

                if (_world != null) LeaveWorld();
                EnterWorld(world);
                return;
            }

            if (!_on) return;

            // Never both on one world. StartRun switches Zen off before the run captures anything,
            // so this should never fire; if it does, the run's values win and the log says so.
            if (RunHoldsWorld())
            {
                Debug.LogWarning(Tag + $"Zen was on for '{_worldName}' while a saga is live there; Zen switched itself off.");
                if (SwitchOff("a saga is live on this world"))
                {
                    try { _reassertRun?.Invoke(); }
                    catch (Exception ex) { LogOnce("zen-reassert-run", ex); }
                }
                return;
            }

            TickKindWeather();

            // The powers come up with Zen (Begin is idempotent, and a Begin that failed is tried again), and are
            // ticked every frame: their engine, their effects, their keys and their once-a-second poll.
            try
            {
                _powers.Begin();
                _powers.Tick(dt, ZenPlan.ToolFactor(IsToggleOn(ZenPlan.KeenTools), Numbers()), IsToggleOn(ZenPlan.KindWeather));
            }
            catch (Exception ex) { LogOnce("zen-powers", ex); }

            // The journal's own try as well as the one inside it: a fault there must never cost the
            // world its calm.
            try { _journal.Tick(); }
            catch (Exception ex) { LogOnce("zen-journal", ex); }
        }

        // --- What the window asks for (always from a Layout pass) ---

        /// <summary>"Calm this world". Refuses, with <see cref="Refusal"/> set, rather than half-working.</summary>
        public void TrySwitchOn()
        {
            Refusal = null;
            if (_on) return;

            if (_world == null || ZoneSystem.instance == null)
            {
                Refusal = "Zen needs a loaded world.";
                return;
            }

            if (IsRemoteClient())
            {
                Refusal = "Zen needs a world of your own. On someone else's server, the world's settings are theirs.";
                return;
            }

            string block = ZenPlan.Blocker(_world, RunHoldsWorld(), ScanSavedRuns());
            if (block != null)
            {
                Refusal = block;
                Debug.Log(Tag + $"Zen refused on '{_worldName}': {block}");
                return;
            }

            if (!ApplySet(requireSave: true))
            {
                Refusal = "Zen could not write its file, so nothing was changed. See Player.log.";
                return;
            }

            _on = true;
            Debug.Log(Tag + $"Zen switched on for '{_worldName}': {EnabledLabels()}.");
            Say("The world grows calm.");

            try { _powers.Begin(); }
            catch (Exception ex) { LogOnce("zen-powers-begin", ex); }
        }

        /// <summary>"Let the world be wild again".</summary>
        public void SwitchOffByPlayer()
        {
            Refusal = null;
            if (!_on) return;
            if (SwitchOff("switched off from the menu")) Say("The world is wild again.");
        }

        /// <summary>
        /// Changes one toggle. While Zen is on it is applied at once, and from the PRISTINE world:
        /// everything is restored and the enabled set written again, never patched on top of the
        /// keys as they stand. Two writers on one value corrupt each other the moment either takes
        /// the other's output as its starting point. While Zen is off it is a preference for the
        /// next switch-on.
        /// </summary>
        public void SetToggle(string id, bool on)
        {
            if (!ZenPlan.IsToggle(id) || IsToggleOn(id) == on) return;

            _toggles[id] = on;
            Refusal = null;
            if (!_on) return;

            // Kind weather's frost and Keen tools follow the toggles on the powers' next frame and poll.

            if (!_mods.RestoreAll())
            {
                Debug.LogWarning(Tag + "Zen could not restore the world to change a toggle (world not loaded).");
                return;
            }

            if (!ApplySet(requireSave: true))
            {
                // The world is back as it was and nothing new was written; the file still holds the
                // previous set and its originals, which match the world, so the next load is safe.
                // Zen is off now, so its powers go too.
                _powers.Unwind("Zen could not write its file");
                _on = false;
                Refusal = "Zen could not write its file, so it switched off. See Player.log.";
                return;
            }

            Debug.Log(Tag + $"Zen on '{_worldName}': {LabelOf(id)} {(on ? "on" : "off")}.");
        }

        /// <summary>
        /// Called by StartRun before the run captures a single original: the saga takes the world as
        /// it was. Answers false only when Zen held the world and could not give it back, in which
        /// case the run must not start. <paramref name="wasOn"/> says whether there was anything to say.
        /// </summary>
        public bool SwitchOffForSaga(out bool wasOn)
        {
            wasOn = _on;
            if (!_on && !_mods.HoldsOriginals)
            {
                // Nothing is up when Zen is off, but the saga is about to read the character: make sure.
                _powers.Unwind("a saga begins on this world");
                return true;
            }
            // SwitchOff unwinds the powers before it gives the world back, and returns only after both: the run
            // reads weapons, fields and skills next, and must find the character's own.
            return SwitchOff("a saga begins on this world");
        }

        // --- World arrival and departure ---

        /// <summary>
        /// A world arrived. Zen reads its state (<see cref="SettleWorld"/>); then, the same frame and before a saga
        /// could resume, the powers come up if the world is calm, and otherwise any skill loans this character
        /// carries from a calm world are given back.
        /// </summary>
        private void EnterWorld(string world)
        {
            try { SettleWorld(world); }
            finally
            {
                try
                {
                    if (_on) _powers.Begin();
                    else _powers.GiveBackCarried();
                }
                catch (Exception ex) { LogOnce("zen-powers-enter", ex); }
            }
        }

        private void SettleWorld(string world)
        {
            // Taken up first, so a fault below cannot make this retry every frame.
            _world = world;
            _worldName = ReadableName(world);
            _mods = NewMods();
            _toggles = ZenPlan.ReadToggles(null, null);
            _on = false;
            _offFilePending = false;
            _saveBegunSinceOff = false;
            Refusal = null;
            _journal.Reset();

            LogSelfCheck();

            if (IsRemoteClient())
            {
                if (File.Exists(PathFor(world)))
                    Debug.Log(Tag + $"Zen: '{_worldName}' is someone else's server here; its Zen file is left alone.");
                return;
            }

            var state = Load(world);
            if (state == null) return;

            _toggles = ZenPlan.ReadToggles(state.toggleIds, state.toggleStates);
            // Originals first, so nothing below re-captures a key from a world that already carries
            // Zen's values: Valheim saves these keys with the world, so a wrong capture is forever.
            _mods.ImportOriginalsByName(state.originalKeys, state.originalValues);

            if (!state.enabled)
            {
                if (!_mods.HoldsOriginals)
                {
                    DeleteFile(world, "it was switched off and held nothing");
                    return;
                }

                if (_mods.RestoreAll())
                {
                    _offFilePending = true;
                    Debug.Log(Tag + $"Zen: '{_worldName}' was switched off in an earlier session; its own settings " +
                              "were asserted again, and Zen's file goes once a world save carries them.");
                }
                return;
            }

            // Defensive: a world in Zen should never have a saga on it. If one turns up, Zen gives
            // way before the run resumes (this tick runs before the run's), so the run reads the
            // world's own values.
            string block = ZenPlan.Blocker(world, RunHoldsWorld(), ScanSavedRuns());
            if (block != null)
            {
                Debug.LogWarning(Tag + $"Zen was on for '{_worldName}', but {block} Zen switched itself off.");
                SwitchOff("a saga holds this world");
                return;
            }

            ApplySet(requireSave: false);
            _on = true;
            Debug.Log(Tag + $"Zen re-applied on '{_worldName}': {EnabledLabels()}.");
        }

        private void LeaveWorld()
        {
            // The powers first, as on every exit: a world flickering out and back must not leave a boon's
            // loan recorded as the player's own. A world truly gone took the Player with it; what was lent
            // went to disk with it, beside the loans' originals, and the next world without Zen gives it back.
            try { _powers.Unwind("the world is gone"); }
            catch (Exception ex) { LogOnce("zen-powers-leave", ex); }

            // The logout save is synchronous and begins before the world goes away, so a save that
            // began after the restore has, by now, carried it to disk.
            if (_offFilePending && _saveBegunSinceOff && _world != null)
                DeleteFile(_world, "the world has saved its own settings");

            // The keys stay with the world: a world left in Zen is still calm, by design. What goes
            // is this session's hold on it.
            _world = null;
            _worldName = null;
            _mods = NewMods();
            _toggles = ZenPlan.ReadToggles(null, null);
            _on = false;
            _offFilePending = false;
            _saveBegunSinceOff = false;
            Refusal = null;
            _journal.Reset();
        }

        // --- Applying and restoring ---

        /// <summary>
        /// Writes the enabled toggles' keys: every original captured first, then the file written,
        /// and only then the world changed. <paramref name="requireSave"/> false is the re-apply on
        /// entering a world, whose file already holds those originals: a failed refresh of it is
        /// logged and the keys written anyway.
        /// </summary>
        private bool ApplySet(bool requireSave)
        {
            var keyed = new List<(ZenWrite write, GlobalKeys key)>();
            foreach (var w in ZenPlan.Writes(EnabledIds(), Numbers()))
            {
                if (WorldModifiers.TryParseKey(w.Key, out var key)) keyed.Add((w, key));
                else LogOnce("zen-key-" + w.Key, new InvalidOperationException($"world key '{w.Key}' is not in this game version; skipped"));
            }

            foreach (var (w, key) in keyed)
            {
                if (w.Kind == ZenKeyKind.Flag) _mods.CaptureFlag(key);
                else _mods.CaptureRate(key);
            }

            _mods.ExportOriginalsByName(out var names, out var values);
            if (!SaveFile(true, names, values) && requireSave) return false;
            _offFilePending = false;

            foreach (var (w, key) in keyed)
            {
                if (w.Kind == ZenKeyKind.Flag) _mods.SetFlag(key, true);
                else _mods.ApplyRate(key, w.Multiplier);
            }
            return true;
        }

        /// <summary>
        /// Gives the world back what Zen found, and marks the file off rather than deleting it (see
        /// the class remarks). Works whether or not Zen was on: the defensive paths call it with
        /// imported originals and nothing applied yet.
        /// </summary>
        private bool SwitchOff(string why)
        {
            // The powers FIRST: every effect, then the skill loans, then the world keys below. A saga that begins
            // next would otherwise capture boosted weapons and skills as the character's originals.
            try { _powers.Unwind(why); }
            catch (Exception ex) { LogOnce("zen-powers-unwind", ex); }

            _mods.ExportOriginalsByName(out var names, out var values);
            if (!_mods.RestoreAll())
            {
                Debug.LogWarning(Tag + $"Zen could not switch off on '{_worldName}' ({why}): the world is not loaded.");
                return false;
            }

            _on = false;
            if (names.Count > 0)
            {
                if (SaveFile(false, names, values))
                {
                    _offFilePending = true;
                    _saveBegunSinceOff = false;
                }
                else
                {
                    // An "on" file left behind would calm the world again on the next load, which is
                    // worse than losing the crash record: the world is restored in memory now.
                    DeleteFile(_world, "it could not be marked off");
                }
            }
            else
            {
                DeleteFile(_world, "it held nothing");
            }

            Debug.Log(Tag + $"Zen switched off on '{_worldName}' ({why}); {names.Count} key(s) given back.");
            return true;
        }

        // --- Kind weather ---

        /// <summary>
        /// Kind weather's drying off. Wet is taken off only under a roof, where the game itself stops
        /// re-adding it, so the two never fight frame by frame. The frost half (the game skips Cold and
        /// Freezing for a frost-resistant player, Player.UpdateEnvStatusEffects) is the powers'
        /// claim on the player's damage modifiers: BoonEffects.HoldFrostClaim, held every frame.
        /// </summary>
        private void TickKindWeather()
        {
            if (!IsToggleOn(ZenPlan.KindWeather)) return;

            var player = Player.m_localPlayer;
            if (player == null) return;   // dead or loading; the respawn is a new Player

            var seman = player.GetSEMan();
            if (seman != null && seman.HaveStatusEffect(SEMan.s_statusEffectWet) && UnderRoof(player))
                seman.RemoveStatusEffect(SEMan.s_statusEffectWet, quiet: true);
        }

        /// <summary>
        /// The game's own "under a roof" (Player.m_underRoof, private): exactly the condition under
        /// which it stops re-adding Wet. InShelter() is public but stricter (it also wants 80% cover),
        /// so it is only the fallback.
        /// </summary>
        internal static bool UnderRoof(Player p)
        {
            if (UnderRoofField != null)
            {
                try { return (bool)UnderRoofField.GetValue(p); }
                catch { /* fall through */ }
            }
            return p.InShelter();
        }

        private static FieldInfo FindUnderRoof()
        {
            try
            {
                var f = typeof(Player).GetField("m_underRoof", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return f != null && f.FieldType == typeof(bool) ? f : null;
            }
            catch { return null; }
        }

        // --- World saves ---

        /// <summary>
        /// Listens for the game's world saves, which is how an "off" file knows its restore has
        /// reached disk. ZNet's two static Actions, the same ones Hud and Menu combine into.
        /// </summary>
        private void HookWorldSaves()
        {
            try
            {
                ZNet.WorldSaveStarted += OnWorldSaveStarted;
                ZNet.WorldSaveFinished += OnWorldSaveFinished;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(Tag + $"Zen could not listen for world saves; an off file waits for the next load instead: {ex.Message}");
            }
        }

        private void OnWorldSaveStarted()
        {
            if (_offFilePending) _saveBegunSinceOff = true;
        }

        private void OnWorldSaveFinished()
        {
            try
            {
                if (!_offFilePending || !_saveBegunSinceOff || _world == null) return;
                DeleteFile(_world, "the world has saved its own settings");
                _offFilePending = false;
                _saveBegunSinceOff = false;
            }
            catch (Exception ex) { LogOnce("zen-save-finished", ex); }
        }

        // --- Files ---

        private static string PathFor(string world) =>
            Path.Combine(Application.persistentDataPath, ZenPlan.FileName(world));

        private ZenSaveState Load(string world)
        {
            string path = PathFor(world);
            try
            {
                if (!File.Exists(path)) return null;

                var state = JsonUtility.FromJson<ZenSaveState>(File.ReadAllText(path));
                if (state == null) throw new InvalidDataException("empty or not an object");

                // The file name is a sanitised world id, so two ids could in principle share one.
                if (!string.IsNullOrEmpty(state.worldId) && state.worldId != world)
                {
                    Debug.LogWarning(Tag + $"Zen file {path} belongs to world '{state.worldId}', not '{world}'; left alone.");
                    return null;
                }
                return state;
            }
            catch (Exception ex)
            {
                Debug.LogError(Tag + $"Zen file for '{_worldName}' could not be read: {ex.Message}");
                Quarantine(path);
                return null;
            }
        }

        /// <summary>
        /// Writes through a temporary file and swaps it in, so a crash mid-write cannot leave a
        /// truncated file where the only record of the world's own settings was.
        /// </summary>
        private bool SaveFile(bool enabled, List<string> names, List<float> values)
        {
            if (_world == null) return false;

            var state = new ZenSaveState
            {
                worldId = _world,
                worldName = _worldName,
                enabled = enabled,
                toggleIds = ZenPlan.Toggles.Select(t => t.Id).ToList(),
                toggleStates = ZenPlan.Toggles.Select(t => IsToggleOn(t.Id)).ToList(),
                originalKeys = names ?? new List<string>(),
                originalValues = values ?? new List<float>(),
                writtenBy = ModVersion.VERSION,
            };

            string path = PathFor(_world);
            string tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonUtility.ToJson(state, prettyPrint: true));
                if (!File.Exists(path))
                {
                    File.Move(tmp, path);
                }
                else
                {
                    try { File.Replace(tmp, path, null); }
                    catch
                    {
                        File.Delete(path);
                        File.Move(tmp, path);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError(Tag + $"Zen could not write {path}: {ex.Message}");
                return false;
            }
        }

        private void DeleteFile(string world, string why)
        {
            if (world == null) return;
            string path = PathFor(world);
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                Debug.Log(Tag + $"Zen file for '{ReadableName(world)}' removed: {why}.");
            }
            catch (Exception ex)
            {
                Debug.LogError(Tag + $"Zen could not remove {path}: {ex.Message}");
            }
        }

        /// <summary>An unreadable file is kept, renamed, never deleted: it may hold the world's only record of its own settings.</summary>
        private static void Quarantine(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                string target = path + ".corrupt";
                if (File.Exists(target)) target = path + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".corrupt";
                File.Move(path, target);
                Debug.LogWarning(Tag + $"Unreadable Zen file kept as {target}.");
            }
            catch (Exception ex)
            {
                Debug.LogError(Tag + $"Could not set the unreadable Zen file aside: {ex.Message}");
            }
        }

        /// <summary>
        /// (character, worldId) for every saved run on disk, reading only each file's worldId.
        /// Failed-resume copies and quarantined files are not runs (<see cref="ZenPlan.RunSaveCharacter"/>).
        /// A save that cannot be read is skipped: the run cannot resume from it either.
        /// </summary>
        private List<KeyValuePair<string, string>> ScanSavedRuns()
        {
            var runs = new List<KeyValuePair<string, string>>();
            try
            {
                string dir = Application.persistentDataPath;
                if (!Directory.Exists(dir)) return runs;

                foreach (string path in Directory.GetFiles(dir, "ICSYTW_run_*.json"))
                {
                    string character = ZenPlan.RunSaveCharacter(Path.GetFileName(path));
                    if (character == null) continue;

                    try
                    {
                        var s = JsonUtility.FromJson<RunSaveWorldOnly>(File.ReadAllText(path));
                        if (s == null) continue;
                        runs.Add(new KeyValuePair<string, string>(character, s.worldId));
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning(Tag + $"Zen skipped an unreadable run save {path}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce("zen-scan-runs", ex);
            }
            return runs;
        }

        // --- Self-check ---

        /// <summary>
        /// One line per world, read with <c>grep "Zen self-check" Player.log</c>: every key a toggle
        /// writes, parsed against this game version's GlobalKeys, with any that fail named. A second
        /// line covers what the key check cannot: the roof field Kind weather reads, and the game's
        /// "standalone" random events, which run on their own loop beside the raids. Peace pushes
        /// both apart with a high EventRate (<see cref="ZenPlan.PeaceEventRate"/>); the names are
        /// logged so an event that still turns up under Peace can be identified.
        /// </summary>
        private void LogSelfCheck()
        {
            try
            {
                var names = ZenPlan.AllKeyNames();
                var missing = names.Where(n => !WorldModifiers.TryParseKey(n, out _)).ToList();
                string line = Tag + $"Zen self-check: {names.Count - missing.Count} of {names.Count} keys resolve";
                if (missing.Count > 0) line += " (MISSING: " + string.Join(", ", missing) + ")";
                Debug.Log(line + ".");

                string roof = UnderRoofField != null ? "Player.m_underRoof" : "InShelter() (m_underRoof not found)";
                string standalone = "not read (no RandEventSystem yet)";
                var events = RandEventSystem.instance != null ? RandEventSystem.instance.m_events : null;
                if (events != null)
                {
                    var named = events.Where(e => e != null && e.m_enabled && e.m_standaloneInterval > 0f)
                                      .Select(e => e.m_name).ToList();
                    standalone = named.Count == 0 ? "none" : string.Join(", ", named) + " (watch these under Peace)";
                }
                Debug.Log(Tag + $"Zen self-check: roof via {roof}; standalone events: {standalone}.");
            }
            catch (Exception ex)
            {
                LogOnce("zen-self-check", ex);
            }

            // The third line: every name the journal uses. Logged on every world, calm or not, so a
            // renamed prefab is loud on the first launch rather than on the day its quest opens.
            _journal.LogSelfCheck();
        }

        // --- Helpers ---

        private static WorldModifiers NewMods() => new WorldModifiers("Zen", sanitizeOriginals: false);

        private bool RunHoldsWorld()
        {
            try { return _runHoldsWorld(); }
            catch (Exception ex)
            {
                // Read as "held": refusing Zen over a broken lookup is the side that cannot corrupt a world.
                LogOnce("zen-run-holds", ex);
                return true;
            }
        }

        private IEnumerable<string> EnabledIds() => ZenPlan.Toggles.Where(t => IsToggleOn(t.Id)).Select(t => t.Id);

        private string EnabledLabels()
        {
            var on = ZenPlan.Toggles.Where(t => IsToggleOn(t.Id)).Select(t => t.Label).ToList();
            return on.Count == 0 ? "no toggles" : string.Join(", ", on);
        }

        private static string LabelOf(string id) => ZenPlan.Toggles.FirstOrDefault(t => t.Id == id)?.Label ?? id;

        /// <summary>"&lt;uid&gt;:&lt;name&gt;" as the name a player knows the world by.</summary>
        private static string ReadableName(string world)
        {
            if (string.IsNullOrEmpty(world)) return "?";
            int colon = world.IndexOf(':');
            return colon >= 0 && colon < world.Length - 1 ? world.Substring(colon + 1) : world;
        }

        /// <summary>The run's rule: a remote client's world keys are the host's. Fails open, as the run's does.</summary>
        private static bool IsRemoteClient()
        {
            try
            {
                var znet = ZNet.instance;
                return znet != null && !znet.IsServer();
            }
            catch { return false; }
        }

        private static void Say(string text)
        {
            try
            {
                var player = Player.m_localPlayer;
                if (player != null) player.Message(MessageHud.MessageType.Center, text);
            }
            catch { /* a message is never worth a fault */ }
        }

        private void LogOnce(string site, Exception ex)
        {
            if (!_loggedFailures.Add(site)) return;
            Debug.LogError(Tag + $"Zen '{site}' failed (further occurrences suppressed): {ex}");
        }
    }
}
