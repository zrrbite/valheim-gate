using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ICanShowYouTheWorld.Core;
using UnityEngine;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// Zen's journal on the game side (docs/superpowers/specs/2026-12-09-zen-mode-design.md, phase 2):
    /// reads the world's boss keys, opens stages, takes baselines, measures quests and records them done,
    /// and lets the moments come. Owned by <see cref="Zen"/> and ticked by it only while Zen is on for the
    /// loaded world. Touches no run state.
    /// </summary>
    /// <remarks>
    /// What is decided lives in <see cref="ZenJournal"/> (tested). This only reads the game and writes the
    /// character's record, which lives in <c>Player.m_customData</c> under <c>ICSYTW_zen_*</c>, one key per
    /// concern, the way the saga's permanent record does. The game saves it with the character.
    ///
    /// Everything is caught here: a fault in the journal must never cost Zen its calm or a run its tick.
    /// </remarks>
    public class ZenJournalService
    {
        private const string Tag = "[ICanShowYouTheWorld] ";

        /// <summary>A tick after a pause this long starts a new session (Zen was off, or the world changed).</summary>
        private const float SessionGapSeconds = 3f;

        /// <summary>No moment in a session's first minute: arriving is busy enough (the game's own biome banner, the calm line).</summary>
        private const float SettleSeconds = 60f;

        /// <summary>A moment set off by something happening may still come this long after it.</summary>
        private const float EventWaitSeconds = 30f;

        /// <summary>A god's moment waits longer: the fight is rarely over the second the key appears.</summary>
        private const float GodWaitSeconds = 600f;

        /// <summary>How long the raven gets to come down before the line is shown plainly instead.</summary>
        private const float RavenWaitSeconds = 20f;

        /// <summary>Once he has come, how long he is left to be listened to before the moment counts as heard.</summary>
        private const float RavenTalkSeconds = 120f;

        /// <summary>A quest line just went up: a moment waits this long so the two are not on screen together.</summary>
        private const float AfterLineSeconds = 5f;

        /// <summary>"Still": moved less than this since the last poll.</summary>
        private const float StillMetres = 0.3f;

        /// <summary>"A moving ship": faster than a drift, in metres a second.</summary>
        private const float MovingShipSpeed = 1.5f;

        /// <summary>
        /// What a piece of each plain category a Built quest names IS: a COMPILED class (the saga's
        /// PieceCategories rule: a prefab name is asset data this build cannot verify, and a wrong one fails
        /// silently). A sign also wants words on it before it counts (<see cref="SignHasWords"/>); this is
        /// only what it is, which is also what the self-check asks of a prefab.
        /// </summary>
        private static readonly Dictionary<string, Func<Piece, bool>> BuildKinds = new Dictionary<string, Func<Piece, bool>>
        {
            ["Fire"] = p => p.GetComponentInChildren<Fireplace>(true) != null,
            ["Cooking"] = p => p.GetComponentInChildren<CookingStation>(true) != null,
            ["Bed"] = p => p.GetComponentInChildren<Bed>(true) != null,
            ["Chest"] = p => p.GetComponentInChildren<Container>(true) != null,
            ["Fermenter"] = p => p.GetComponentInChildren<Fermenter>(true) != null,
            // The windmill prefab carries a Smelter (the grinding) and a Windmill (the turning sails).
            ["Windmill"] = p => p.GetComponentInChildren<Windmill>(true) != null,
            [ZenJournal.BuildSign] = p => p.GetComponentInChildren<Sign>(true) != null,
        };

        /// <summary>
        /// Every category's test, resolved once: a plain one from <see cref="BuildKinds"/>, "Comfort:&lt;Group&gt;"
        /// from Piece.ComfortGroup by NAME (Enum.TryParse, never a number), and null for a name this build does
        /// not know, which the self-check reports.
        /// </summary>
        private static readonly Dictionary<string, Func<Piece, bool>> KindCache = new Dictionary<string, Func<Piece, bool>>();

        /// <summary>Raised once when a quest is recorded done, with its id. ZenPowers listens: a boon offer, and Hearth-strong for a homestead quest. Raised BEFORE the poll shows the quest's own line.</summary>
        public event Action<string> QuestCompleted;

        private readonly IConfiguration _cfg;
        private readonly HashSet<string> _loggedFailures = new HashSet<string>();

        // --- The character's record, cached for the Player it was read from ---
        private Player _player;
        private readonly List<string> _done = new List<string>();
        private readonly HashSet<string> _doneSet = new HashSet<string>();
        private readonly List<string> _heard = new List<string>();
        private readonly HashSet<string> _heardSet = new HashSet<string>();

        // --- The session: one stretch of Zen being on in one world ---
        private float _lastTickAt = float.NegativeInfinity;
        private float _nextPollAt;
        private float _lastPollAt;
        private float _sessionStart;
        private float? _lastMomentAt;
        private float _lastLineAt = float.NegativeInfinity;
        private readonly ZenHolds _holds = new ZenHolds();
        private readonly HashSet<string> _askedThisPoll = new HashSet<string>();
        private readonly Dictionary<string, bool> _conditionThisPoll = new Dictionary<string, bool>();
        private readonly Dictionary<string, float?> _lastStat = new Dictionary<string, float?>();
        private readonly Dictionary<string, float> _pendingUntil = new Dictionary<string, float>();
        private HashSet<string> _keysSeen;
        private readonly HashSet<string> _builtSeen = new HashSet<string>();
        private readonly List<Piece> _pieces = new List<Piece>();
        private readonly Dictionary<string, float> _progress = new Dictionary<string, float>();
        private PendingRaven _raven;

        // Movement, read once a poll.
        private Vector3? _lastPos;
        private float _moved = float.PositiveInfinity;
        private Ship _ship;
        private Vector3 _shipPos;
        private float _shipSpeed;

        // --- Names resolved once ---
        private readonly Dictionary<string, string> _tokens = new Dictionary<string, string>();
        private static readonly Dictionary<string, PlayerStatType?> StatTypes = new Dictionary<string, PlayerStatType?>();
        private static readonly Dictionary<string, Heightmap.Biome?> Biomes = new Dictionary<string, Heightmap.Biome?>();
        private static readonly Dictionary<string, Skills.SkillType?> SkillTypes = new Dictionary<string, Skills.SkillType?>();

        // --- The game's private bits, by reflection, each with a fallback ---
        private static readonly MethodInfo TakeInputMethod = typeof(Player).GetMethod("TakeInput",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo HudQueueField = typeof(MessageHud).GetField("m_msgQeue",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo HudBiomeField = typeof(MessageHud).GetField("m_biomeMsgInstance",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo HudBiomeQueueField = typeof(MessageHud).GetField("m_biomeFoundQueue",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class PendingRaven
        {
            public ZenMoment Moment;
            public string Key;
            public float StartedAt;
            public float? AppearBaseline;
            public bool Appeared;
        }

        public ZenJournalService(IConfiguration cfg)
        {
            _cfg = cfg;
        }

        // --- What the window reads ---

        /// <summary>The open stages, furthest first, as of the last poll; null before the first.</summary>
        public List<ZenStageView> View { get; private set; }

        /// <summary>The road line for the furthest open stage, as of the last poll.</summary>
        public string Road { get; private set; }

        /// <summary>
        /// The quest ids this character has done, read-only: the journal's own list when it was read for this Player,
        /// and otherwise the character's record itself. The journal reads its record on its first poll, which can come
        /// after the powers' first look (a world just entered, a respawn), and between worlds its list may still be
        /// the last character's. <see cref="Complete"/> writes the record before it tells anyone, so the two agree.
        /// </summary>
        public IReadOnlyList<string> DoneIds(Player player)
        {
            if (player == null) return Array.Empty<string>();   // Unity's ==: a destroyed Player has no record to read
            if (ReferenceEquals(player, _player)) return _done.AsReadOnly();

            var data = player.m_customData;
            return ZenJournal.ParseIds(data != null && data.TryGetValue(ZenJournal.DoneKey, out string raw) ? raw : null);
        }

        // --- Lifecycle ---

        /// <summary>A world arrived or left: forget the session and the character it was read for.</summary>
        public void Reset()
        {
            _lastTickAt = float.NegativeInfinity;
            _player = null;
            View = null;
            Road = null;
            _tokens.Clear();
        }

        /// <summary>Every frame while Zen is on. Looks once a second.</summary>
        public void Tick()
        {
            try
            {
                float now = Time.time;
                if (now - _lastTickAt > SessionGapSeconds) StartSession(now);
                _lastTickAt = now;

                if (now < _nextPollAt) return;
                _nextPollAt = now + ZenJournal.PollSeconds;

                Poll(now);
                _lastPollAt = now;
            }
            catch (Exception ex) { LogOnce("tick", ex); }
        }

        private void StartSession(float now)
        {
            _sessionStart = now;
            _nextPollAt = now;
            _lastPollAt = now;
            _lastMomentAt = null;
            _lastLineAt = float.NegativeInfinity;
            _holds.Clear();
            _lastStat.Clear();
            _pendingUntil.Clear();
            _keysSeen = null;
            _builtSeen.Clear();
            _raven = null;
            _lastPos = null;
            _moved = float.PositiveInfinity;
            _ship = null;
            _shipSpeed = 0f;
        }

        // --- The poll ---

        private void Poll(float now)
        {
            var player = Player.m_localPlayer;
            if (player == null || player.IsDead())               // Unity's ==: a destroyed Player reads null
            {
                // Nothing holds while dead: a fire sat by before dying is not still being sat by after.
                _holds.Clear();
                return;
            }
            if (!ReferenceEquals(player, _player)) LoadRecord(player);

            var zone = ZoneSystem.instance;
            if (zone == null) return;

            ReadMovement(player, now);
            _askedThisPoll.Clear();
            _conditionThisPoll.Clear();

            var keys = WorldKeys(zone);
            var open = ZenJournal.OpenStages(keys);

            try { EvaluateQuests(player, open, now); }
            catch (Exception ex) { LogOnce("quests", ex); }

            View = ZenJournal.BuildView(open, _doneSet, _progress);
            Road = open.Count > 0 ? open[open.Count - 1].Road : null;

            try { TickMoments(player, keys, now); }
            catch (Exception ex) { LogOnce("moments", ex); }

            _holds.RetainOnly(_askedThisPoll);
        }

        // --- Quests ---

        private void EvaluateQuests(Player player, List<ZenStage> open, float now)
        {
            _progress.Clear();
            var reads = new QuestReads { Open = open };
            var doneNow = new List<ZenQuest>();

            foreach (var stage in open)
            {
                foreach (var q in ZenJournal.QuestsOf(stage.Id))
                {
                    if (_doneSet.Contains(q.Id)) continue;

                    // Each quest on its own: one reading that throws must not stop the rest.
                    try
                    {
                        if (Measure(q, player, now, reads)) doneNow.Add(q);
                    }
                    catch (Exception ex) { LogOnce("quest-" + q.Id, ex); }
                }
            }

            if (doneNow.Count == 0) return;

            // A stage is said once, on the look that finished it, and after its quests.
            var stagesNow = doneNow.Select(q => q.Stage).Distinct()
                .Where(id => ZenJournal.StageComplete(id, _doneSet))
                .Select(ZenJournal.StageById).Where(st => st != null).ToList();
            foreach (var st in stagesNow) Debug.Log(Tag + $"Zen journal: stage '{st.Title}' complete.");

            foreach (var line in ZenJournal.DoneLines(doneNow, stagesNow))
                Show(player, MessageHud.MessageType.TopLeft, line);
            _lastLineAt = now;
        }

        /// <summary>What one poll has already read, so twenty Have quests walk the inventory once.</summary>
        private sealed class QuestReads
        {
            public List<ZenStage> Open;
            public Dictionary<string, int> Held;
            public bool ScannedBuilt;
        }

        /// <summary>Reads one open quest, records its progress, and records it done when reached. True when it was.</summary>
        private bool Measure(ZenQuest q, Player player, float now, QuestReads reads)
        {
            float? current;
            switch (q.Kind)
            {
                case ZenQuestKind.Stat:
                    current = ReadStat(q.Param);
                    break;
                case ZenQuestKind.Picked:
                    current = ReadPicked(q.Param);
                    break;
                case ZenQuestKind.Have:
                    if (reads.Held == null) reads.Held = CountHeld(player);
                    current = reads.Held.TryGetValue(q.Param, out int n) ? n : (float?)null;
                    break;
                case ZenQuestKind.Tame:
                    current = CountTames(player, q.Param);
                    break;
                case ZenQuestKind.Condition:
                    current = ConditionHeld(q.Param, player, now) ? 1f : 0f;
                    break;
                case ZenQuestKind.Built:
                    if (!reads.ScannedBuilt && !_builtSeen.Contains(q.Param))
                    {
                        ScanBuilt(player, reads.Open);
                        reads.ScannedBuilt = true;
                    }
                    current = _builtSeen.Contains(q.Param) ? 1f : 0f;
                    break;
                case ZenQuestKind.State:
                    current = ReadState(player, q.Param);
                    break;
                default:
                    current = null;
                    break;
            }

            // The baseline is taken THE POLL a quest first opens, and saved at once: a quest
            // measured without one would either count a lifetime's total or never move.
            float? baseline = null;
            if (ZenJournal.UsesBaseline(q.Kind))
            {
                baseline = ReadBaseline(q.Id);
                if (ZenJournal.NeedsBaseline(baseline, current))
                {
                    WriteBaseline(q.Id, current.Value);
                    baseline = current;
                }
            }

            _progress[q.Id] = ZenJournal.Progress(q.Kind, baseline, current, q.Count);
            if (!ZenJournal.Reached(q.Kind, baseline, current, q.Count)) return false;

            Complete(q);
            return true;
        }

        /// <summary>Records a quest done on the character, at once, and tells whoever listens.</summary>
        private void Complete(ZenQuest q)
        {
            _done.Add(q.Id);
            _doneSet.Add(q.Id);
            SaveIds(ZenJournal.DoneKey, _done);
            ForgetBaseline(q.Id);
            Debug.Log(Tag + $"Zen journal: '{q.Title}' done ({q.Id}).");

            // ZenPowers listens (the boon offer, Hearth-strong). A listener's fault is its own.
            try { QuestCompleted?.Invoke(q.Id); }
            catch (Exception ex) { LogOnce("quest-completed", ex); }
        }

        // --- Moments ---

        private void TickMoments(Player player, List<string> keys, float now)
        {
            float gap = _cfg != null ? _cfg.ZenMomentMinutes : 10f;

            if (_raven != null)
            {
                TickRaven(player, now);
                return;
            }

            // What happened since the last poll, noticed even when nothing may be said yet.
            NoticeEvents(keys, now);
            if (gap < 0f) return;

            var candidates = new List<ZenMoment>();
            foreach (var m in ZenJournal.Moments)
            {
                if (_heardSet.Contains(m.Id)) continue;

                bool ready;
                switch (m.Kind)
                {
                    case ZenMomentKind.Condition:
                        ready = ConditionHeld(m.Param, player, now);
                        break;
                    default:
                        ready = _pendingUntil.TryGetValue(m.Id, out float until) && now <= until;
                        break;
                }
                if (ready) candidates.Add(m);
            }

            if (candidates.Count == 0) return;
            if (now - _sessionStart < SettleSeconds) return;
            if (now - _lastLineAt < AfterLineSeconds) return;
            if (!PlayerFree(player) || HudBusy()) return;

            // A god first, then what just happened (it will not wait), then a condition (it can).
            var pick = candidates
                .OrderBy(m => m.Kind == ZenMomentKind.KeyAppears ? 0 : m.Kind == ZenMomentKind.StatRise ? 1 : 2)
                .FirstOrDefault(m => ZenJournal.MomentMayShow(m.Id, _heardSet, now, _lastMomentAt, gap));
            if (pick == null) return;

            _pendingUntil.Remove(pick.Id);
            Fire(pick, player, now);
        }

        /// <summary>Stat rises and keys appearing, turned into a short window in which their moment may come.</summary>
        private void NoticeEvents(List<string> keys, float now)
        {
            foreach (var m in ZenJournal.Moments)
            {
                if (m.Kind != ZenMomentKind.StatRise || _heardSet.Contains(m.Id)) continue;

                float? reading = ReadStat(m.Param);
                _lastStat.TryGetValue(m.Id, out float? before);
                if (ZenJournal.Rose(before, reading)) _pendingUntil[m.Id] = now + EventWaitSeconds;
                _lastStat[m.Id] = reading;
            }

            // The first poll of a session records what has already fallen: entering a late world is not
            // seven gods falling at once.
            if (_keysSeen == null)
            {
                _keysSeen = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                return;
            }

            foreach (var key in ZenJournal.KeysAppeared(_keysSeen, keys))
            {
                _keysSeen.Add(key);
                foreach (var m in ZenJournal.Moments.Where(m => m.Kind == ZenMomentKind.KeyAppears &&
                                                                string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)))
                    _pendingUntil[m.Id] = now + GodWaitSeconds;
            }
        }

        private void Fire(ZenMoment m, Player player, float now)
        {
            _lastMomentAt = now;

            if (m.Raven && Raven.m_tutorialsEnabled)
            {
                string key = ZenJournal.RavenKey(m.Id);

                // The game remembers raven texts on the character. Heard before (a record lost, a second
                // copy of the character): nothing to say, and nothing to say twice.
                if (player.HaveSeenTutorial(key))
                {
                    MarkHeard(m, "the raven said it before");
                    return;
                }

                if (TrySpawnRaven(key, m.Line))
                {
                    _raven = new PendingRaven { Moment = m, Key = key, StartedAt = now, AppearBaseline = ReadStat("RavenAppear") };
                    Debug.Log(Tag + $"Zen moment '{m.Id}': asked the raven.");
                    return;
                }
            }

            Show(player, MessageHud.MessageType.Center, m.Line);
            MarkHeard(m, "shown");
        }

        /// <summary>
        /// Waits on the raven. He may not come at all: he lands only on solid ground near the player's height,
        /// away from enemies and raids, and not with tutorials switched off. If he has not come in
        /// <see cref="RavenWaitSeconds"/>, the line is shown plainly and his copy is retired, so he does not
        /// turn up an hour later with a line about somewhere else.
        /// </summary>
        private void TickRaven(Player player, float now)
        {
            var r = _raven;
            if (player.HaveSeenTutorial(r.Key))
            {
                _raven = null;
                MarkHeard(r.Moment, "the raven said it");
                return;
            }

            // RavenAppear rises in Raven.Spawn, whichever text he came down for.
            if (!r.Appeared && ZenJournal.Rose(r.AppearBaseline, ReadStat("RavenAppear"))) r.Appeared = true;

            if (!r.Appeared && now - r.StartedAt >= RavenWaitSeconds)
            {
                // The plain line waits, as any moment does, for the player to be free to read it.
                if (!PlayerFree(player) || HudBusy()) return;
                _raven = null;
                player.SetSeenTutorial(r.Key);
                Show(player, MessageHud.MessageType.Center, r.Moment.Line);
                MarkHeard(r.Moment, "no raven came; shown plainly");
                return;
            }

            if (r.Appeared && now - r.StartedAt >= RavenTalkSeconds)
            {
                _raven = null;
                MarkHeard(r.Moment, "the raven came; left to be listened to");
            }
        }

        private void MarkHeard(ZenMoment m, string how)
        {
            if (_heardSet.Add(m.Id)) _heard.Add(m.Id);
            SaveIds(ZenJournal.HeardKey, _heard);
            Debug.Log(Tag + $"Zen moment '{m.Id}' heard ({how}).");
        }

        /// <summary>The saga's raven rule (RunService.TrySpawnRaven): one raven, the game's own prefab, Hugin's voice.</summary>
        private bool TrySpawnRaven(string key, string text)
        {
            try
            {
                if (!Raven.IsInstantiated())
                {
                    var prefab = Tutorial.instance != null ? Tutorial.instance.m_ravenPrefab : null;
                    if (prefab == null) return false;
                    UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
                }

                // label "" keeps it to a line over the bird's head, not a page in the lore book.
                Raven.AddTempText(key, "Hugin", text, string.Empty, false);
                return true;
            }
            catch (Exception ex)
            {
                LogOnce("raven", ex);
                return false;
            }
        }

        // --- Conditions ---

        /// <summary>
        /// Whether a condition has held for <see cref="ZenJournal.HoldSeconds"/>. Evaluated once per poll per
        /// name however many quests and moments ask, and remembered as asked, so a hold nobody asks about
        /// any more is dropped at the end of the poll.
        /// </summary>
        private bool ConditionHeld(string param, Player player, float now)
        {
            if (string.IsNullOrEmpty(param)) return false;
            _askedThisPoll.Add(param);

            if (!_conditionThisPoll.TryGetValue(param, out bool holds))
            {
                try { holds = EvaluateCondition(param, player); }
                catch (Exception ex)
                {
                    LogOnce("condition-" + param, ex);
                    holds = false;
                }
                _conditionThisPoll[param] = holds;
                _holds.Update(param, holds, now);
            }
            return _holds.Held(param, now);
        }

        private bool EvaluateCondition(string param, Player player)
        {
            ZenJournal.SplitCondition(param, out string name, out string arg);
            var env = EnvMan.instance;

            switch (name)
            {
                case ZenJournal.CondSunriseOutdoors:
                    return env != null && ZenJournal.IsSunrise(env.GetDayFraction()) && InBiome(player, arg) && Outdoors(player);

                case ZenJournal.CondSunsetAtSea:
                    return env != null && ZenJournal.IsSunset(env.GetDayFraction()) && _ship != null && _shipSpeed >= MovingShipSpeed;

                case ZenJournal.CondFireSitNight:
                    // Cheapest first: the fire search walks every Fireplace in the scene.
                    return EnvMan.IsNight() && Sitting(player) && FrozenOne.FireNear(player.transform.position);

                case ZenJournal.CondRainUnderRoof:
                    return EnvMan.IsWet() && !player.InInterior() && Zen.UnderRoof(player);

                case ZenJournal.CondHighAndStill:
                {
                    var zone = ZoneSystem.instance;
                    if (zone == null || _ship != null || !player.IsOnGround()) return false;
                    float above = player.transform.position.y - zone.m_waterLevel;
                    return above >= ZenJournal.HighPlaceMetres && _moved < StillMetres && Outdoors(player);
                }

                case ZenJournal.CondInBiome:
                    return arg != null && InBiome(player, arg);

                case ZenJournal.CondSitWithTame:
                    // Cheapest first: the tame search walks every character in the scene.
                    return Sitting(player) && CountTames(player, ZenJournal.AnyCreature, ZenJournal.QuietCompanyMetres) > 0f;

                default:
                    return false;
            }
        }

        private static bool Outdoors(Player p) => !p.InInterior() && !Zen.UnderRoof(p);

        /// <summary>
        /// Sitting: the sit emote (Humanoid.IsSitting reads the animator's "sitting" tag), or attached to
        /// something that is not a bed, a saddle or a ship's helm, which is a chair, a bench or a throne.
        /// </summary>
        private static bool Sitting(Player p)
        {
            if (p.IsSitting()) return true;
            return p.IsAttached() && !p.InBed() && !p.IsRiding() && p.GetControlledShip() == null;
        }

        private static bool InBiome(Player p, string biomeName)
        {
            if (biomeName == null) return true;
            var biome = ParseBiome(biomeName);
            return biome.HasValue && p.GetCurrentBiome() == biome.Value;
        }

        /// <summary>
        /// Where the player went since the last poll, and whether they are aboard a ship and how fast it goes.
        /// Ship.GetLocalShip is the ship whose deck volume the local player is in (Ship.OnTriggerEnter); its
        /// speed is measured from its own movement between polls rather than its rigidbody, which a client
        /// that does not own the ship does not drive.
        /// </summary>
        private void ReadMovement(Player player, float now)
        {
            Vector3 pos = player.transform.position;
            _moved = _lastPos.HasValue ? Vector3.Distance(pos, _lastPos.Value) : float.PositiveInfinity;
            _lastPos = pos;

            Ship ship = null;
            try
            {
                ship = Ship.GetLocalShip();
                if (ship != null && !ship.IsPlayerInBoat(player)) ship = null;
            }
            catch { ship = null; }

            if (ship == null)
            {
                _ship = null;
                _shipSpeed = 0f;
                return;
            }

            Vector3 shipPos = ship.transform.position;
            float dt = now - _lastPollAt;
            _shipSpeed = ReferenceEquals(ship, _ship) && dt > 0.05f
                ? Vector3.Distance(new Vector3(shipPos.x, 0f, shipPos.z), new Vector3(_shipPos.x, 0f, _shipPos.z)) / dt
                : 0f;
            _ship = ship;
            _shipPos = shipPos;
        }

        // --- Readings ---

        /// <summary>A lifetime stat ("A|B": the sum), from the raw copy at index 0 that every increment writes.</summary>
        private float? ReadStat(string names)
        {
            try
            {
                var all = Game.instance != null ? Game.instance.GetPlayerProfile()?.m_playerStats : null;
                var stats = all != null && all.Length > 0 ? all[0]?.m_stats : null;
                if (stats == null) return null;

                float sum = 0f;
                bool any = false;
                foreach (var name in ItemSources.Alternatives(names))
                {
                    var type = ParseStat(name);
                    if (!type.HasValue) continue;
                    any = true;
                    if (stats.TryGetValue(type.Value, out float v)) sum += v;
                }
                return any ? sum : (float?)null;
            }
            catch (Exception ex)
            {
                LogOnce("read-stat", ex);
                return null;
            }
        }

        /// <summary>
        /// Picks from pickables of these item prefabs ("A|B": the sum). Pickable.Interact raises the profile's
        /// per-item pickable stat, keyed by the item's prefab name, on every first pick.
        /// </summary>
        private float? ReadPicked(string names)
        {
            try
            {
                var all = Game.instance != null ? Game.instance.GetPlayerProfile()?.m_playerStats : null;
                var picked = all != null && all.Length > 0 ? all[0]?.m_pickableStats : null;
                if (picked == null) return null;

                float sum = 0f;
                foreach (var name in ItemSources.Alternatives(names))
                    if (picked.TryGetValue(name, out float v)) sum += v;
                return sum;
            }
            catch (Exception ex)
            {
                LogOnce("read-picked", ex);
                return null;
            }
        }

        /// <summary>
        /// How many of each Have quest's items are carried, keyed by the quest's parameter; a parameter none
        /// of whose prefabs resolve is absent. Counted by the item's $item_ token, as the game counts, and NOT
        /// through Inventory.CountItems, which skips any stack below the world's level (RunService.CountHeld).
        /// </summary>
        private Dictionary<string, int> CountHeld(Player player)
        {
            var byParam = new Dictionary<string, int>();
            var asks = new Dictionary<string, string>();   // quest param -> "token|token"

            foreach (var q in ZenJournal.Quests.Where(q => q.Kind == ZenQuestKind.Have))
            {
                if (asks.ContainsKey(q.Param)) continue;
                var tokens = ItemSources.Alternatives(q.Param).Select(Token).Where(t => t != null).Distinct().ToList();
                if (tokens.Count > 0) asks[q.Param] = string.Join("|", tokens.ToArray());
            }

            var items = player.GetInventory()?.GetAllItems();
            var held = items == null
                ? Enumerable.Empty<(string, int)>()
                : items.Where(i => i?.m_shared != null).Select(i => (i.m_shared.m_name, i.m_stack));
            var counts = ItemSources.CountWanted(held, asks.Values);

            foreach (var ask in asks)
                byParam[ask.Key] = counts.TryGetValue(ask.Value, out int n) ? n : 0;
            return byParam;
        }

        /// <summary>An item prefab's $item_ token, through ObjectDB. Null while it does not resolve.</summary>
        private string Token(string prefab)
        {
            if (string.IsNullOrEmpty(prefab)) return null;
            if (_tokens.TryGetValue(prefab, out string token)) return token;

            try
            {
                var go = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(prefab) : null;
                var drop = go != null ? go.GetComponent<ItemDrop>() : null;
                token = drop != null ? drop.m_itemData?.m_shared?.m_name : null;
            }
            catch { token = null; }

            if (token != null) _tokens[prefab] = token;   // a miss is tried again; ObjectDB may be late
            return token;
        }

        /// <summary>
        /// Tamed creatures of these prefabs ("A|B"; "*" for any) within <paramref name="radius"/> metres,
        /// <see cref="ZenJournal.TameRadius"/> unless said.
        /// </summary>
        private static float CountTames(Player player, string param, float radius = ZenJournal.TameRadius)
        {
            try
            {
                var all = Character.GetAllCharacters();
                if (all == null) return 0f;

                bool any = param == ZenJournal.AnyCreature;
                var names = new HashSet<string>(ItemSources.Alternatives(param));
                Vector3 here = player.transform.position;
                int count = 0;

                foreach (var c in all)
                {
                    if (c == null || c.IsPlayer() || !c.IsTamed() || c.IsDead()) continue;
                    if (Vector3.Distance(c.transform.position, here) > radius) continue;
                    if (any || names.Contains(PrefabNameOf(c))) count++;
                }
                return count;
            }
            catch { return 0f; }
        }

        private static string PrefabNameOf(Character c)
        {
            var go = c.gameObject;
            return go == null ? string.Empty : go.name.Replace("(Clone)", string.Empty).Trim();
        }

        /// <summary>
        /// One scan for pieces the player built near them (Piece.IsCreator: placed by this profile, so not a
        /// ruin and not a neighbour's house), latching each category seen for the session. Only the categories
        /// an open quest still asks for are tested, and the scan stops once every one of them is seen.
        /// </summary>
        private void ScanBuilt(Player player, List<ZenStage> open)
        {
            var wanted = new List<KeyValuePair<string, Func<Piece, bool>>>();
            foreach (var stage in open ?? new List<ZenStage>())
            {
                foreach (var q in ZenJournal.QuestsOf(stage.Id))
                {
                    if (q.Kind != ZenQuestKind.Built || _doneSet.Contains(q.Id) || _builtSeen.Contains(q.Param)) continue;
                    if (wanted.Any(w => w.Key == q.Param)) continue;
                    var kind = KindTest(q.Param);
                    if (kind != null) wanted.Add(new KeyValuePair<string, Func<Piece, bool>>(q.Param, kind));
                }
            }
            if (wanted.Count == 0) return;

            _pieces.Clear();
            try { Piece.GetAllPiecesInRadius(player.transform.position, ZenJournal.BuildRadius, _pieces); }
            catch (Exception ex)
            {
                LogOnce("scan-built", ex);
                return;
            }

            int left = wanted.Count;
            foreach (var piece in _pieces)
            {
                if (left == 0) break;
                try
                {
                    if (piece == null || !piece.IsCreator()) continue;
                }
                catch { continue; }

                foreach (var w in wanted)
                {
                    if (_builtSeen.Contains(w.Key)) continue;
                    try
                    {
                        if (!w.Value(piece)) continue;
                        if (w.Key == ZenJournal.BuildSign && !SignHasWords(piece)) continue;   // blank: not yet
                        _builtSeen.Add(w.Key);
                        left--;
                    }
                    catch { /* one odd piece must not hide the rest */ }
                }
            }
            _pieces.Clear();
        }

        /// <summary>
        /// A sign with words on it. Sign.GetText reads the sign's text widget, which shows the sign's
        /// m_defaultText until someone writes on it (Sign.UpdateText reads the ZDO's text with m_defaultText
        /// as the fallback, 1.0.32), so the default reads as blank too. Whitespace is blank.
        /// </summary>
        private static bool SignHasWords(Piece piece)
        {
            try
            {
                var sign = piece.GetComponentInChildren<Sign>(true);
                if (sign == null) return false;

                string text = sign.GetText()?.Trim();
                if (string.IsNullOrEmpty(text)) return false;

                string blank = sign.m_defaultText?.Trim();
                return !string.Equals(text, blank, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        /// <summary>The test for a Built category (what a piece of it is), or null for a name this build does not know.</summary>
        private static Func<Piece, bool> KindTest(string category)
        {
            if (string.IsNullOrEmpty(category)) return null;
            if (KindCache.TryGetValue(category, out var cached)) return cached;

            Func<Piece, bool> test = null;
            if (BuildKinds.TryGetValue(category, out var kind))
            {
                test = kind;
            }
            else
            {
                string groupName = ZenJournal.ComfortGroupOf(category);
                if (groupName != null &&
                    Enum.TryParse(groupName, false, out Piece.ComfortGroup group) &&
                    group.ToString() == groupName &&   // a name, not "3": TryParse takes numbers too
                    group != Piece.ComfortGroup.None)
                {
                    test = p => p.m_comfortGroup == group && p.m_comfort > 0;
                }
            }

            KindCache[category] = test;
            return test;
        }

        /// <summary>The player as they are now: foods eaten, a claimed bed, comfort, days lived in a row, or a skill's level.</summary>
        private float? ReadState(Player player, string param)
        {
            try
            {
                switch (param)
                {
                    case ZenJournal.StateFoodSlots:
                        return player.GetFoods()?.Count ?? 0;
                    case ZenJournal.StateSpawnPoint:
                        var profile = Game.instance != null ? Game.instance.GetPlayerProfile() : null;
                        return profile != null && profile.HaveCustomSpawnPoint() ? 1f : 0f;
                    case ZenJournal.StateComfort:
                        return player.GetComfortLevel();
                    case ZenJournal.StateDaysInARow:
                        // The stat itself, not a rise: a death sets it back to 0 (Player.OnDeath).
                        return ReadStat(ZenJournal.DaysInARowStat);
                }

                if (param != null && param.StartsWith(ZenJournal.StateSkillPrefix, StringComparison.Ordinal))
                {
                    var skill = ParseSkill(param.Substring(ZenJournal.StateSkillPrefix.Length));
                    return skill.HasValue ? player.GetSkillLevel(skill.Value) : (float?)null;
                }
                return null;
            }
            catch (Exception ex)
            {
                LogOnce("read-state-" + param, ex);
                return null;
            }
        }

        /// <summary>Which of the journal's keys (stages and gods) the world has.</summary>
        private static List<string> WorldKeys(ZoneSystem zone)
        {
            var keys = new List<string>();
            var wanted = ZenJournal.Stages.Select(s => s.OpensWith)
                .Concat(ZenJournal.Moments.Where(m => m.Kind == ZenMomentKind.KeyAppears).Select(m => m.Key))
                .Where(k => k != null).Distinct();

            foreach (var key in wanted)
            {
                try { if (zone.GetGlobalKey(key)) keys.Add(key); }
                catch { /* a key this version cannot read is a key the world does not have */ }
            }
            return keys;
        }

        // --- When a moment may speak ---

        /// <summary>
        /// The game's own "is the keyboard the player's" (Player.TakeInput, protected): false in a menu, the
        /// inventory, the map, chat, a cutscene, a teleport, or dead. The fallback covers the brief's three.
        /// </summary>
        private bool PlayerFree(Player player)
        {
            try
            {
                if (TakeInputMethod != null) return (bool)TakeInputMethod.Invoke(player, null);
            }
            catch (Exception ex) { LogOnce("take-input", ex); }

            try { return !player.IsDead() && !player.InCutscene() && !Menu.IsVisible() && !InventoryGui.IsVisible(); }
            catch { return false; }
        }

        /// <summary>
        /// Something else on screen: a top-left line queued, or the game's "biome discovered" banner up or
        /// queued (MessageHud's private fields). Unreadable fields read as not busy.
        /// </summary>
        private static bool HudBusy()
        {
            try
            {
                var hud = MessageHud.instance;
                if (hud == null) return false;

                if (HudQueueField?.GetValue(hud) is ICollection queue && queue.Count > 0) return true;
                if (HudBiomeQueueField?.GetValue(hud) is ICollection biomes && biomes.Count > 0) return true;
                return HudBiomeField?.GetValue(hud) is UnityEngine.Object banner && banner != null;
            }
            catch { return false; }
        }

        // --- The character's record ---

        private void LoadRecord(Player player)
        {
            _player = player;
            _done.Clear();
            _doneSet.Clear();
            _heard.Clear();
            _heardSet.Clear();
            _lastStat.Clear();
            _builtSeen.Clear();
            _holds.Clear();

            var data = player.m_customData;
            if (data == null) return;

            foreach (var id in ZenJournal.ParseIds(data.TryGetValue(ZenJournal.DoneKey, out string done) ? done : null))
                if (_doneSet.Add(id)) _done.Add(id);
            foreach (var id in ZenJournal.ParseIds(data.TryGetValue(ZenJournal.HeardKey, out string heard) ? heard : null))
                if (_heardSet.Add(id)) _heard.Add(id);
        }

        private void SaveIds(string key, List<string> ids)
        {
            try
            {
                var data = _player != null ? _player.m_customData : null;
                if (data != null) data[key] = ZenJournal.FormatIds(ids);
            }
            catch (Exception ex) { LogOnce("save-" + key, ex); }
        }

        private float? ReadBaseline(string questId)
        {
            var data = _player != null ? _player.m_customData : null;
            if (data == null) return null;
            return data.TryGetValue(ZenJournal.BaselineKey(questId), out string raw) ? ZenJournal.ParseNumber(raw) : null;
        }

        private void WriteBaseline(string questId, float value)
        {
            try
            {
                var data = _player != null ? _player.m_customData : null;
                if (data != null) data[ZenJournal.BaselineKey(questId)] = ZenJournal.FormatNumber(value);
            }
            catch (Exception ex) { LogOnce("save-baseline", ex); }
        }

        /// <summary>A done quest's baseline has nothing left to measure; the key goes so the record stays small.</summary>
        private void ForgetBaseline(string questId)
        {
            try { _player?.m_customData?.Remove(ZenJournal.BaselineKey(questId)); }
            catch { /* tidiness only */ }
        }

        // --- Self-check ---

        /// <summary>
        /// The third <c>Zen self-check:</c> line: every item, creature, stat, skill, biome, key, state and
        /// build category the journal names, resolved against the running game, with each one that fails
        /// named. A Picked item also needs a pickable that yields it, or its quest can never move. Then the
        /// raven and the two private fields the moments read. The fourth line names, for each build category,
        /// how many prefabs are of it and up to four of them, or MISSING.
        /// </summary>
        public void LogSelfCheck()
        {
            try
            {
                var missing = new List<string>();
                int total = 0;

                int Count(string what, IEnumerable<string> names, Func<string, bool> resolves)
                {
                    int ok = 0;
                    foreach (var n in names)
                    {
                        total++;
                        bool good;
                        try { good = resolves(n); }
                        catch { good = false; }
                        if (good) ok++;
                        else missing.Add($"{what} {n}");
                    }
                    return ok;
                }

                bool IsItem(string n)
                {
                    var go = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(n) : null;
                    return go != null && go.GetComponent<ItemDrop>() != null;
                }

                var pickSources = PickableSources();
                var items = ZenJournal.ItemNames();
                var picked = ZenJournal.PickedNames();
                var creatures = ZenJournal.CreatureNames();
                var stats = ZenJournal.StatNames().Concat(new[] { "RavenAppear" }).ToList();
                var skills = ZenJournal.SkillNames();
                var biomes = ZenJournal.BiomesNamed();
                var keys = ZenJournal.Stages.Select(s => s.OpensWith)
                    .Concat(ZenJournal.Moments.Where(m => m.Kind == ZenMomentKind.KeyAppears).Select(m => m.Key))
                    .Where(k => k != null).Distinct().ToList();
                var states = ZenJournal.StateNames();
                var builds = ZenJournal.BuildNames();
                var buildPrefabs = BuildPrefabs(builds);

                int itemsOk = Count("item", items, IsItem);
                int pickedOk = Count("picked", picked, n => IsItem(n) && pickSources.Contains(n));
                int creaturesOk = Count("creature", creatures, n =>
                {
                    var go = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(n) : null;
                    return go != null && go.GetComponent<Character>() != null;
                });
                int statsOk = Count("stat", stats, n => ParseStat(n).HasValue);
                int skillsOk = Count("skill", skills, n => ParseSkill(n).HasValue);
                int biomesOk = Count("biome", biomes, n => ParseBiome(n).HasValue);
                int keysOk = Count("key", keys, n => WorldModifiers.TryParseKey(n, out _));
                int statesOk = Count("state", states, ZenJournal.IsKnownState);
                int buildsOk = Count("build", builds, n => buildPrefabs.TryGetValue(n, out var found) && found != null && found.Count > 0);

                string line = Tag + "Zen self-check: journal names " +
                              $"{itemsOk}/{items.Count} items, {pickedOk}/{picked.Count} picked (with a pickable), " +
                              $"{creaturesOk}/{creatures.Count} creatures, {statsOk}/{stats.Count} stats, " +
                              $"{skillsOk}/{skills.Count} skills, {biomesOk}/{biomes.Count} biomes, {keysOk}/{keys.Count} keys, " +
                              $"{statesOk}/{states.Count} states, {buildsOk}/{builds.Count} builds";
                line += missing.Count == 0 ? $" - all {total} resolve" : " (MISSING: " + string.Join(", ", missing.ToArray()) + ")";

                bool ravenPrefab = Tutorial.instance != null && Tutorial.instance.m_ravenPrefab != null;
                line += $"; raven {(ravenPrefab ? "found" : "MISSING (moments show as plain lines)")}" +
                        (Raven.m_tutorialsEnabled ? "" : " but tutorials are off (plain lines)");
                line += $"; TakeInput {(TakeInputMethod != null ? "found" : "not found (fallback)")}";
                line += $"; hud fields {(HudQueueField != null && HudBiomeField != null && HudBiomeQueueField != null ? "found" : "partly missing (moments may overlap a message)")}.";
                Debug.Log(line);

                // What each Built category matches among the game's prefabs: which pieces carry a comfort
                // group is prefab data, so this line is the only place it can be seen.
                var parts = new List<string>();
                foreach (var b in builds)
                {
                    buildPrefabs.TryGetValue(b, out var found);
                    if (found == null) parts.Add($"{b} MISSING (not a category this build knows)");
                    else if (found.Count == 0) parts.Add($"{b} MISSING (no prefab)");
                    else
                        parts.Add($"{b} OK ({found.Count}: " + string.Join(", ", found.Take(4).ToArray()) +
                                  (found.Count > 4 ? ", ...)" : ")"));
                }
                Debug.Log(Tag + "Zen self-check: journal builds " + (parts.Count == 0 ? "none" : string.Join("; ", parts.ToArray())) + ".");
            }
            catch (Exception ex) { LogOnce("self-check", ex); }
        }

        /// <summary>
        /// For each Built category, the prefabs in ZNetScene's list whose Piece is of it (a comfort group's
        /// with comfort above 0); null for a category this build does not know. One pass over the prefabs.
        /// </summary>
        private static Dictionary<string, List<string>> BuildPrefabs(List<string> categories)
        {
            var result = new Dictionary<string, List<string>>();
            var tests = new List<KeyValuePair<string, Func<Piece, bool>>>();
            foreach (var c in categories)
            {
                var test = KindTest(c);
                result[c] = test != null ? new List<string>() : null;
                if (test != null) tests.Add(new KeyValuePair<string, Func<Piece, bool>>(c, test));
            }

            var scene = ZNetScene.instance;
            if (tests.Count == 0 || scene == null || scene.m_prefabs == null) return result;

            foreach (var go in scene.m_prefabs)
            {
                Piece piece;
                try { piece = go != null ? go.GetComponent<Piece>() : null; }
                catch { continue; }
                if (piece == null) continue;

                foreach (var t in tests)
                {
                    try { if (t.Value(piece)) result[t.Key].Add(go.name); }
                    catch { /* one odd prefab must not hide the rest */ }
                }
            }
            return result;
        }

        /// <summary>Every item prefab some pickable yields, from ZNetScene's prefab list.</summary>
        private static HashSet<string> PickableSources()
        {
            var names = new HashSet<string>();
            var scene = ZNetScene.instance;
            if (scene == null || scene.m_prefabs == null) return names;

            foreach (var go in scene.m_prefabs)
            {
                try
                {
                    var pick = go != null ? go.GetComponent<Pickable>() : null;
                    if (pick != null && pick.m_itemPrefab != null) names.Add(pick.m_itemPrefab.name);
                }
                catch { /* one odd prefab must not hide the rest */ }
            }
            return names;
        }

        // --- Helpers ---

        private static PlayerStatType? ParseStat(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (StatTypes.TryGetValue(name, out var cached)) return cached;
            PlayerStatType? result = Enum.TryParse(name, false, out PlayerStatType t) && Enum.IsDefined(typeof(PlayerStatType), t)
                ? t : (PlayerStatType?)null;
            StatTypes[name] = result;
            return result;
        }

        private static Heightmap.Biome? ParseBiome(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (Biomes.TryGetValue(name, out var cached)) return cached;
            Heightmap.Biome? result = Enum.TryParse(name, false, out Heightmap.Biome b) && Enum.IsDefined(typeof(Heightmap.Biome), b)
                ? b : (Heightmap.Biome?)null;
            Biomes[name] = result;
            return result;
        }

        private static Skills.SkillType? ParseSkill(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (SkillTypes.TryGetValue(name, out var cached)) return cached;
            Skills.SkillType? result = Enum.TryParse(name, true, out Skills.SkillType s) && Enum.IsDefined(typeof(Skills.SkillType), s)
                ? s : (Skills.SkillType?)null;
            SkillTypes[name] = result;
            return result;
        }

        private static void Show(Player player, MessageHud.MessageType type, string text)
        {
            try
            {
                if (player != null && !string.IsNullOrEmpty(text)) player.Message(type, text);
            }
            catch { /* a message is never worth a fault */ }
        }

        private void LogOnce(string site, Exception ex)
        {
            if (!_loggedFailures.Add(site)) return;
            Debug.LogError(Tag + $"Zen journal '{site}' failed (further occurrences suppressed): {ex}");
        }
    }
}
