using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RandomSpawn.Tasks
{
    /// <summary>
    /// Starter tasks on the game side: looks once a second, counts progress, records tasks done, hands over rewards,
    /// keeps the raven's boon on the player, and answers the window key. The window itself is TaskTracker.Window.cs.
    /// </summary>
    /// <remarks>
    /// Progress counts only what happens while the character is ON that world. Each session (one world load) the
    /// vanilla per-name stats are read once as a starting point and only their rises are added to the world's stored
    /// progress. A plain lifetime baseline would let a character's play on another world finish this world's tasks.
    /// The stats read are the profile's raw copy, <c>m_playerStats[0]</c>, which every increment writes whatever the
    /// difficulty (PlayerProfile.IncrementStat*), and for kills <c>m_enemyStats[0]</c>, the all-kills total
    /// (KillModifiers.MixedAndTotal; IncrementStatEnemy always writes it). Their keys are the game's name tokens
    /// ("$item_wood", "$enemy_deer", "$piece_workbench"), resolved here from the table's prefab names.
    ///
    /// Everything is caught: a fault here must never cost the game a frame, and each kind of fault is logged once.
    /// </remarks>
    internal sealed partial class TaskTracker : MonoBehaviour
    {
        internal static TaskTracker Instance;

        private const float PollSeconds = 1f;

        /// <summary>Your bed counts as "near" within this many metres (the game's own base radius is 20).</summary>
        private const float HomeRadius = 20f;

        private static readonly MethodInfo TakeInputMethod = AccessTools.Method(typeof(Player), "TakeInput");

        // --- The session: one world load of one character ---
        private Game _game;
        private long _playerId;
        private long _worldUid;
        private readonly Dictionary<string, float> _lastReading = new Dictionary<string, float>(StringComparer.Ordinal);
        private float? _homeSince;
        private bool _offerReminded;
        private bool _loggedSession;

        // --- The record, read from the Player it belongs to (a respawn is a new Player) ---
        private Player _player;
        private TaskRecord _record;
        private bool _active;

        private float _nextPollAt;
        private bool _selfChecked;
        private readonly Dictionary<string, string> _tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _loggedFailures = new HashSet<string>();
        private readonly List<Piece> _pieces = new List<Piece>();

        /// <summary>Live progress per task as of the last poll, for the window (states and holds are not stored).</summary>
        private readonly Dictionary<string, float> _live = new Dictionary<string, float>(StringComparer.Ordinal);

        private void Awake()
        {
            Instance = this;
        }

        private void Update()
        {
            try
            {
                HandleKey();
                if (_chosenBoon != null)
                {
                    string id = _chosenBoon;
                    _chosenBoon = null;
                    ChooseBoon(id);
                }
            }
            catch (Exception e)
            {
                LogOnce("key", e);
            }

            if (Time.time < _nextPollAt) return;
            _nextPollAt = Time.time + PollSeconds;

            try
            {
                Poll();
            }
            catch (Exception e)
            {
                LogOnce("poll", e);
            }
        }

        // --- The poll ---

        private void Poll()
        {
            var player = Player.m_localPlayer;
            var game = Game.instance;
            var znet = ZNet.instance;
            if (player == null || game == null || znet == null || ObjectDB.instance == null || ZNetScene.instance == null)
            {
                _active = false;
                _open = false;
                return;
            }

            var profile = game.GetPlayerProfile();
            if (profile == null) return;

            long playerId = profile.GetPlayerID();
            long worldUid = znet.GetWorldUID();
            if (!ReferenceEquals(game, _game) || playerId != _playerId || worldUid != _worldUid)
                StartSession(game, playerId, worldUid);

            if (!_selfChecked)
            {
                _selfChecked = true;
                SelfCheck();
            }

            bool active = TaskModule.Enabled.Value &&
                          (TaskModule.AllWorlds.Value || (Plugin.Book != null && Plugin.Book.TryGet(playerId, worldUid, out _)));
            if (!active)
            {
                _active = false;
                _open = false;
                TaskBoons.Hold(player, null);
                return;
            }

            if (!ReferenceEquals(player, _player)) LoadRecord(player);
            _active = true;
            if (!_loggedSession)
            {
                _loggedSession = true;
                Log($"Starter tasks on '{znet.GetWorldName()}': {_record.Done.Count} of {TaskTable.Tasks.Count} done" +
                    (_record.Boon != null ? $", boon '{_record.Boon}'" : "") + ".");
            }

            if (player.IsDead())
            {
                _homeSince = null;
                return;
            }

            Measure(player, profile);

            try
            {
                if (TaskBoons.Hold(player, _record.Boon))
                    Log($"Boon '{_record.Boon}' put on the player.");
            }
            catch (Exception e)
            {
                LogOnce("boon", e);
            }

            Prompts(player);
            BuildView();
        }

        private void StartSession(Game game, long playerId, long worldUid)
        {
            _game = game;
            _playerId = playerId;
            _worldUid = worldUid;
            _lastReading.Clear();
            _homeSince = null;
            _offerReminded = false;
            _loggedSession = false;
            _player = null;
            _record = null;
            _active = false;
            _open = false;
            _tokens.Clear();
            _rows = null;
            _chosenBoon = null;
        }

        private void LoadRecord(Player player)
        {
            _player = player;
            _record = TaskRecord.Read(player.m_customData, _worldUid);

            // An offer naming boons this build no longer has would leave nothing to click: deal it again.
            int offered = _record.Offer.Count;
            _record.Offer.RemoveAll(id => TaskBoons.ById(id) == null);
            var raven = TaskTable.RavenTask;
            if (raven != null && raven.Boon && _record.IsDone(raven.Id) && _record.Boon == null && _record.Offer.Count == 0)
                _record.Offer.AddRange(TaskBoons.DrawOffer());
            if (_record.Offer.Count != offered) Save();
        }

        private void Save()
        {
            try
            {
                if (_player != null && _record != null) _record.Write(_player.m_customData, _worldUid);
            }
            catch (Exception e)
            {
                LogOnce("save", e);
            }
        }

        // --- Measuring ---

        private void Measure(Player player, PlayerProfile profile)
        {
            var finished = new List<StarterTask>();
            bool dirty = false;
            _live.Clear();

            foreach (var task in TaskTable.Tasks)
            {
                if (_record.IsDone(task.Id)) continue;
                try
                {
                    float progress = Progress(task, player, profile, ref dirty);
                    _live[task.Id] = progress;
                    if (progress >= task.Count) finished.Add(task);
                }
                catch (Exception e)
                {
                    LogOnce("task-" + task.Id, e);
                }
            }

            if (dirty) Save();
            if (finished.Count > 0) Complete(player, finished);
        }

        private float Progress(StarterTask task, Player player, PlayerProfile profile, ref bool dirty)
        {
            switch (task.Kind)
            {
                case TaskKind.Pickup:
                case TaskKind.Kill:
                case TaskKind.Craft:
                case TaskKind.Place:
                {
                    float? reading = ReadStat(task, profile);
                    if (reading.HasValue)
                    {
                        if (_lastReading.TryGetValue(task.Id, out float last) && reading.Value > last)
                        {
                            _record.Progress[task.Id] = _record.ProgressOf(task.Id) + (reading.Value - last);
                            dirty = true;
                        }
                        _lastReading[task.Id] = reading.Value;   // the first reading of a session is only a starting point
                    }
                    return _record.ProgressOf(task.Id);
                }

                case TaskKind.FoodSlots:
                    return player.GetFoods()?.Count ?? 0;

                case TaskKind.SpawnPoint:
                    return profile.HaveCustomSpawnPoint() ? 1f : 0f;

                case TaskKind.Home:
                    if (!AtHome(player, profile))
                    {
                        _homeSince = null;
                        return 0f;
                    }
                    if (!_homeSince.HasValue) _homeSince = Time.time;
                    return Time.time - _homeSince.Value;

                case TaskKind.Raven:
                    return _record.ProgressOf(task.Id);

                default:
                    return 0f;
            }
        }

        /// <summary>
        /// The task's stat summed over its prefabs, or null while none of them resolves (a wrong name: the self-check
        /// says which).
        /// </summary>
        private float? ReadStat(StarterTask task, PlayerProfile profile)
        {
            var all = profile.m_playerStats;
            var raw = all != null && all.Length > 0 ? all[0] : null;
            if (raw == null) return null;

            Dictionary<string, float> stats;
            switch (task.Kind)
            {
                case TaskKind.Pickup: stats = raw.m_itemPickupStats; break;
                case TaskKind.Craft: stats = raw.m_itemCraftStats; break;
                case TaskKind.Place: stats = raw.m_piecesPlacedStats; break;
                case TaskKind.Kill: stats = raw.m_enemyStats != null && raw.m_enemyStats.Length > 0 ? raw.m_enemyStats[0] : null; break;
                default: stats = null; break;
            }
            if (stats == null) return null;

            float sum = 0f;
            bool any = false;
            foreach (string name in TaskTable.Names(task.Param))
            {
                string token = Token(task.Kind, name);
                if (token == null) continue;
                any = true;
                if (stats.TryGetValue(token, out float v)) sum += v;
            }
            return any ? sum : (float?)null;
        }

        /// <summary>A prefab's name token for a kind's stat: an item's, a creature's or a piece's m_name. Null while it does not resolve.</summary>
        private string Token(TaskKind kind, string prefab)
        {
            string key = kind + ":" + prefab;
            if (_tokens.TryGetValue(key, out string token)) return token;
            token = ResolveToken(kind, prefab);
            if (token != null) _tokens[key] = token;   // a miss is tried again
            return token;
        }

        private static string ResolveToken(TaskKind kind, string prefab)
        {
            if (string.IsNullOrEmpty(prefab)) return null;
            switch (kind)
            {
                case TaskKind.Pickup:
                case TaskKind.Craft:
                {
                    var go = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(prefab) : null;
                    var drop = go != null ? go.GetComponent<ItemDrop>() : null;
                    return drop != null ? drop.m_itemData?.m_shared?.m_name : null;
                }
                case TaskKind.Kill:
                {
                    var go = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(prefab) : null;
                    var character = go != null ? go.GetComponent<Character>() : null;
                    return character != null ? character.m_name : null;
                }
                case TaskKind.Place:
                {
                    var go = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(prefab) : null;
                    var piece = go != null ? go.GetComponent<Piece>() : null;
                    return piece != null ? piece.m_name : null;
                }
                default:
                    return null;
            }
        }

        /// <summary>
        /// Home: the game's own "safe in home" (Player.UpdateEnvStatusEffects: resting by a fire, in shelter, in a base),
        /// with a bed of yours within <see cref="HomeRadius"/>: one you built, or the one you claimed.
        /// </summary>
        private bool AtHome(Player player, PlayerProfile profile)
        {
            if (!player.IsSafeInHome()) return false;

            Vector3 here = player.transform.position;
            if (profile.HaveCustomSpawnPoint() && Vector3.Distance(profile.GetCustomSpawnPoint(), here) <= HomeRadius) return true;

            _pieces.Clear();
            try
            {
                Piece.GetAllPiecesInRadius(here, HomeRadius, _pieces);
                foreach (var piece in _pieces)
                {
                    if (piece == null || !piece.IsCreator()) continue;
                    if (piece.GetComponentInChildren<Bed>(true) != null) return true;
                }
                return false;
            }
            finally
            {
                _pieces.Clear();
            }
        }

        // --- Completing ---

        private void Complete(Player player, List<StarterTask> finished)
        {
            foreach (var task in finished)
            {
                _record.MarkDone(task.Id);
                _lastReading.Remove(task.Id);
                if (task.Kind == TaskKind.Raven) _record.RavenHeard.Clear();
                if (task.Boon && _record.Boon == null && _record.Offer.Count == 0) _record.Offer.AddRange(TaskBoons.DrawOffer());
            }
            Save();   // before anything is handed over: a fault below must not hand it over twice

            string titles = string.Join(", ", finished.Select(t => t.Title).ToArray());
            Show(player, MessageHud.MessageType.Center,
                 (finished.Count == 1 ? "Starter task done: " : "Starter tasks done: ") + titles);

            foreach (var task in finished)
            {
                var given = new List<string>();
                foreach (var reward in task.Rewards)
                {
                    string where = null;
                    try
                    {
                        where = TaskRewards.Grant(player, reward.Item, reward.Count);
                    }
                    catch (Exception e)
                    {
                        LogOnce("grant-" + reward.Item, e);
                    }

                    if (where == null)
                    {
                        TaskModule.Log.LogWarning($"Starter task '{task.Title}': could not give {reward.Count} {reward.Item}.");
                        continue;
                    }
                    given.Add($"{reward.Count} {reward.Item} ({where})");
                    Show(player, MessageHud.MessageType.TopLeft, TaskRewards.Token(reward.Item), reward.Count, TaskBoons.Icon(reward.Item));
                }

                if (task.Boon)
                {
                    given.Add("a boon offer: " + string.Join(", ", _record.Offer.ToArray()));
                    Show(player, MessageHud.MessageType.TopLeft, $"The raven offers a boon: press {KeyName} to choose");
                    _offerReminded = true;
                }

                Log($"Starter task done: '{task.Title}' ({task.Id}); reward: " +
                    (given.Count > 0 ? string.Join(", ", given.ToArray()) : "none") + ".");
            }

            if (_record.Done.Count == TaskTable.Tasks.Count)
                Log("Every starter task is done on this world.");
        }

        /// <summary>The window's button: takes one of the offered boons, for good on this world.</summary>
        private void ChooseBoon(string id)
        {
            var player = Player.m_localPlayer;
            if (player == null || !ReferenceEquals(player, _player) || _record == null || player.IsDead()) return;
            if (!_record.Offer.Contains(id)) return;
            var boon = TaskBoons.ById(id);
            if (boon == null) return;

            _record.Boon = id;
            _record.Offer.Clear();
            Save();
            TaskBoons.Hold(player, id);
            Show(player, MessageHud.MessageType.Center, $"Boon: {boon.Name}. {boon.Description}");
            Log($"Boon chosen: '{boon.Name}' ({id}).");
            BuildView();
        }

        // --- The raven (TaskModule's postfix on Raven.Talk) ---

        /// <summary>The raven just spoke a text to the local player. Each different text counts once per world.</summary>
        internal void OnRavenSpoke(Raven.RavenText text)
        {
            try
            {
                var task = TaskTable.RavenTask;
                var player = Player.m_localPlayer;
                if (text == null || task == null || !_active || _record == null || player == null || !ReferenceEquals(player, _player)) return;
                if (_record.IsDone(task.Id)) return;

                string what = !string.IsNullOrEmpty(text.m_key) ? "key:" + text.m_key : "text:" + text.m_topic + "|" + text.m_text;
                if (!_record.RavenHeard.Add(what.GetStableHashCode())) return;

                float n = _record.ProgressOf(task.Id) + 1f;
                _record.Progress[task.Id] = n;
                Save();
                Log($"The raven spoke ({(string.IsNullOrEmpty(text.m_key) ? text.m_topic : text.m_key)}): {n:0} of {task.Count:0} for '{task.Title}'.");
                _nextPollAt = 0f;   // look again next frame
            }
            catch (Exception e)
            {
                LogOnce("raven", e);
            }
        }

        // --- Lines on screen ---

        private void Prompts(Player player)
        {
            bool offerWaits = _record.Offer.Count > 0 && !_offerReminded;
            if (_record.HintShown && !offerWaits) return;
            if (!PlayerFree(player) || player.InIntro()) return;

            // Once per character per world: the first arrival, after the Valkyrie has set them down.
            if (!_record.HintShown)
            {
                _record.HintShown = true;
                Save();
                Show(player, MessageHud.MessageType.TopLeft, $"Press {KeyName} for your starter tasks");
            }

            // Once per session while an offer waits (it survives logging out).
            if (offerWaits)
            {
                _offerReminded = true;
                Show(player, MessageHud.MessageType.TopLeft, $"A boon from the raven waits: press {KeyName} to choose");
            }
        }

        private static string KeyName => TaskModule.WindowKey.Value.ToString();

        private static void Show(Player player, MessageHud.MessageType type, string text, int amount = 0, Sprite icon = null)
        {
            try
            {
                if (player != null && !string.IsNullOrEmpty(text)) player.Message(type, text, amount, icon);
            }
            catch
            {
                // a message is never worth a fault
            }
        }

        // --- Input ---

        private void HandleKey()
        {
            var shortcut = TaskModule.WindowKey.Value;
            if (shortcut.MainKey == KeyCode.None || !ZInput.GetKeyDown(shortcut.MainKey, false)) return;
            foreach (var modifier in shortcut.Modifiers)
                if (!ZInput.GetKey(modifier, false)) return;

            var player = Player.m_localPlayer;
            if (player == null || !_active || !PlayerFree(player)) return;

            _open = !_open;
            if (_open) BuildView();
        }

        /// <summary>
        /// The game's own "is the keyboard the player's" (Player.TakeInput, protected): false in chat, the console, a
        /// text field, the inventory, a menu, the map, or while dead or teleporting.
        /// </summary>
        private bool PlayerFree(Player player)
        {
            try
            {
                if (TakeInputMethod != null) return (bool)TakeInputMethod.Invoke(player, null);
            }
            catch (Exception e)
            {
                LogOnce("take-input", e);
            }

            try
            {
                return !player.IsDead() && !Menu.IsVisible() && !InventoryGui.IsVisible() && !Minimap.IsOpen() &&
                       !(Chat.instance != null && Chat.instance.HasFocus()) && !global::Console.IsVisible();
            }
            catch
            {
                return false;
            }
        }

        // --- Self-check ---

        /// <summary>
        /// Once per game run, at the first world load: every item, creature and piece prefab a task, a reward or a boon
        /// icon names, OK or MISSING against ObjectDB and ZNetScene, so a wrong name shows on the first launch.
        /// </summary>
        private void SelfCheck()
        {
            try
            {
                var log = TaskModule.Log;
                log.LogInfo("RandomSpawn tasks self-check");
                int ok = 0, missing = 0;

                void Line(string what, string name, string token)
                {
                    if (token != null)
                    {
                        ok++;
                        log.LogInfo($"  {what} {name}: OK ({token})");
                    }
                    else
                    {
                        missing++;
                        log.LogWarning($"  {what} {name}: MISSING");
                    }
                }

                var seen = new HashSet<string>();
                foreach (var task in TaskTable.Tasks)
                {
                    foreach (string name in TaskTable.Names(task.Param))
                    {
                        string what = task.Kind == TaskKind.Kill ? "creature" : task.Kind == TaskKind.Place ? "piece" : "item";
                        if (seen.Add(what + ":" + name)) Line(what, name, ResolveToken(task.Kind, name));
                    }
                    foreach (var reward in task.Rewards)
                        if (seen.Add("item:" + reward.Item)) Line("item", reward.Item, ResolveToken(TaskKind.Pickup, reward.Item));
                }
                foreach (var boon in TaskBoons.Pool)
                    if (seen.Add("item:" + boon.IconItem)) Line("item", boon.IconItem, ResolveToken(TaskKind.Pickup, boon.IconItem));

                log.LogInfo($"  {ok} names OK, {missing} MISSING; {TaskTable.Tasks.Count} tasks, {TaskBoons.Pool.Count} boons; " +
                            $"TakeInput {(TakeInputMethod != null ? "found" : "not found (fallback)")}; " +
                            $"raven hook {(TaskModule.RavenHooked ? "on" : "OFF (the raven task cannot move)")}; " +
                            $"window key {KeyName}.");
            }
            catch (Exception e)
            {
                LogOnce("self-check", e);
            }
        }

        // --- Helpers ---

        private static void Log(string line) => TaskModule.Log.LogInfo(line);

        private void LogOnce(string site, Exception e)
        {
            if (!_loggedFailures.Add(site)) return;
            TaskModule.Log.LogError($"Starter tasks '{site}' failed (further occurrences suppressed): {e}");
        }

        private static string Number(float f) => Mathf.FloorToInt(f + 0.0001f).ToString(CultureInfo.InvariantCulture);
    }
}
