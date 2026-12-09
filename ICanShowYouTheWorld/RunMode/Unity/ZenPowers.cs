using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ICanShowYouTheWorld.Core;
using ICanShowYouTheWorld.Services;
using UnityEngine;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// Zen's powers (docs/superpowers/specs/2026-12-09-zen-mode-design.md, "Phase 2b" and "2b in detail"): the saga's
    /// boons, hosted outside a run. A <see cref="BoonEngine"/> and a <see cref="BoonEffects"/> of Zen's own, its own
    /// skill-loan ledger, its own record on the character, input, Homeward, and the starting Packbrother. Owned by
    /// <see cref="Zen"/>, which ticks it every frame while the loaded world is calm.
    /// </summary>
    /// <remarks>
    /// Every boon runs only during a run in the saga because RunService.TickInner returns early without one; nothing in
    /// the engine or the effects needs a run. This is a second host for them. It is safe only because Zen and a run
    /// never share a world AND each side fully unwinds before the other starts: <see cref="Unwind"/> is the first thing
    /// every Zen exit does, before the world keys are given back, so a run that starts next captures the character's
    /// own weapons, fields and skills as its originals.
    ///
    /// What is persisted, per character, in <c>Player.m_customData</c> (<see cref="ZenBoons"/>): the held boons and
    /// their charges, how many offers wait, the skill loans' originals, the starting-kit flag and the ship fittings
    /// (part B: the saga's fittings, bought at a helm with Shift+E, priced for Zen). Skill levels are
    /// written into the character file at logout, before Zen notices the world has gone, so the loans' originals are
    /// written beside them on every change and travel in the same profile save. Entering any world where Zen is not on
    /// gives them back (<see cref="GiveBackCarried"/>). Cooldowns are not saved: they start at zero after a reload, which
    /// in a mode that scores nothing is a convenience, not an exploit.
    ///
    /// Everything here is caught: a fault in the powers must never cost the world its calm or a run its tick.
    /// </remarks>
    public class ZenPowers
    {
        private const string Tag = "[ICanShowYouTheWorld] ";
        private const float PollSeconds = 1f;

        private readonly IConfiguration _cfg;
        private readonly Func<GameObject> _lightningFx;
        private readonly Action _forceGmOff;
        private readonly HashSet<string> _loggedFailures = new HashSet<string>();

        private BoonEngine _engine;
        private BoonEffects _effects;

        /// <summary>The record has been read into the engine and the passives applied. Until then nothing ticks.</summary>
        private bool _restored;

        /// <summary>
        /// The Player whose record this is, by reference. A respawn is a new Player built from the profile's saved data,
        /// record included (Game._RequestRespawn saves it, SpawnPlayer loads it), with vanilla fields.
        /// </summary>
        private Player _player;

        private readonly ZenSkillLedger _loans = new ZenSkillLedger();

        /// <summary>Held entries this build's pool does not know: written back as they were, for a later build to read.</summary>
        private List<ZenHeldEntry> _unknownHeld = new List<ZenHeldEntry>();

        private float _nextPollAt;
        private int _defeated;

        /// <summary>The boss keys already down when this session began; a key appearing later is a god felled in Zen.</summary>
        private HashSet<string> _bossKeysSeen;

        /// <summary>Session state, like the run's: a reload that sends you home early is harmless.</summary>
        private float _homewardReadyAt = float.NegativeInfinity;

        private bool _killsHooked;

        // --- Hearth-strong (ZenHearth): damage, armour and health ranked by the homestead quests done ---

        /// <summary>The journal, whose done quests are the rank. Read, never written.</summary>
        private readonly ZenJournalService _journal;

        /// <summary>The rank last put on the player (capped); 0 when nothing is. Derived from the record every time.</summary>
        private int _hearthRank;

        /// <summary>The journal page's line for <see cref="_hearthRank"/>, built when the rank is applied.</summary>
        private string _hearthLine;

        /// <summary>
        /// A homestead quest raised the rank: "Hearth-strong 25." is said on the next tick. The journal raises
        /// QuestCompleted before its poll shows the quest's own line, and Zen ticks the powers before the journal, so
        /// the next tick is the first moment the line comes after the quest's.
        /// </summary>
        private bool _hearthAnnounce;

        // --- Ship fittings (part B): the saga's, on a Shipwright of Zen's own, priced for Zen ---

        /// <summary>The helm's card times out like the run's.</summary>
        private const float FittingCardSeconds = 30f;

        private readonly Shipwright _shipwright = new Shipwright();
        private readonly SagaWinds _winds = new SagaWinds();
        private readonly System.Random _seaRng = new System.Random();
        private SeaWatch _sea;
        private ShipFittingState _fittings = new ShipFittingState();
        private bool _fittingCardOpen;
        private float _fittingCardAge;
        private List<ShipFittingOffer> _fittingCard = new List<ShipFittingOffer>();
        private float _helmHoveredAt = float.NegativeInfinity;
        private float _hornBlownAt = float.NegativeInfinity;
        private static bool _priceCheckLogged;

        private static readonly MethodInfo TakeInputMethod = typeof(Player).GetMethod("TakeInput",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        /// <param name="journal">Its quests deal the offers: <see cref="ZenJournalService.QuestCompleted"/>.</param>
        /// <param name="lightningFx">SagaItems' lightning effect, as the run wires it (Thor's Wrath is not Zen's, but
        /// BoonEffects asks for it, and one answer is better than two).</param>
        /// <param name="forceGmOff">The run's StartRun pair (legacy cheats, then god mode), so Zen begins as fair as a
        /// saga does: Second Wind and Emberskin ride the legacy toggles, and a GM state left on would be theirs.</param>
        public ZenPowers(IConfiguration cfg, ZenJournalService journal, Func<GameObject> lightningFx, Action forceGmOff)
        {
            _cfg = cfg;
            _lightningFx = lightningFx;
            _forceGmOff = forceGmOff;
            _journal = journal;
            if (journal != null) journal.QuestCompleted += OnQuestCompleted;
        }

        // --- What the window reads ---

        /// <summary>True while the powers are up and restored for the loaded character.</summary>
        public bool Active => _engine != null && _restored;

        /// <summary>The engine, for the offer card and the ability bar; null while not <see cref="Active"/>.</summary>
        public BoonEngine Engine => Active ? _engine : null;

        public bool HomewardReady => Time.time >= _homewardReadyAt;

        public float HomewardCooldown => Mathf.Max(0f, _homewardReadyAt - Time.time);

        /// <summary>The full Homeward cooldown in seconds, for the slot's wipe.</summary>
        public float HomewardCooldownSeconds => Mathf.Max(1f, (_cfg?.ZenHomewardCooldownMinutes ?? 5f) * 60f);

        /// <summary>The helm's card is up. The window draws it in the offer's place.</summary>
        public bool FittingCardOpen => Active && _fittingCardOpen;

        /// <summary>What the card offers, fixed between purchases so every GUI pass of a frame agrees.</summary>
        public IReadOnlyList<ShipFittingOffer> FittingCard => _fittingCard;

        /// <summary>"Sail II · Hull I", or empty.</summary>
        public string FittedSummary => ShipFittings.Summary(_fittings);

        public bool WindHornOwned => Active && ShipFittings.HasWindHorn(_fittings);

        public float WindHornCooldown => SagaWind.HornCooldownLeft(Time.time, _hornBlownAt);

        /// <summary>Coins in the pack, counted as the prices are (every stack, whatever the world level it came from).</summary>
        public int CoinsCarried => Carried(ShipFittings.CoinsToken);

        /// <summary>"4/10 deer hide": what a line still wants, the saga's PriceProgress pattern.</summary>
        public string PriceProgress(ShipFittingOffer offer) => offer == null ? "" : ShipFittings.Progress(offer.Materials, Carried);

        public bool CanAfford(ShipFittingOffer offer) => offer != null && ShipFittings.CanPay(offer.Materials, Carried);

        /// <summary>"Hearth-strong 24: +48% damage, +36% armour, +24 health", for the journal page; null while not <see cref="Active"/>.</summary>
        public string HearthLine => Active ? _hearthLine : null;

        // --- Lifecycle (Zen calls these) ---

        /// <summary>
        /// Zen came on for this world (switched on, or a calm world entered): the engine and the effects are built and
        /// the character's record is read into them. Idempotent. With no player yet, the record is read on the first
        /// tick that has one.
        /// </summary>
        public void Begin()
        {
            if (_engine != null) return;

            try
            {
                var pool = ZenBoons.Pool(RunService.DefaultBoons());
                _engine = new BoonEngine(pool, new System.Random(), _cfg?.RunBoonOfferTimeoutSeconds ?? 45f);
                _effects = new BoonEffects(
                    HeldBoons, UndefeatedBossLocations, () => _defeated, LoanSkill,
                    grantItem: null,                // Windfall is not Zen's: nothing here hands out items
                    lightningFx: _lightningFx,
                    setFreeBuild: null,             // Master's Minute is not in the pool
                    stepBowElement: null, resetBowElement: null,
                    generalOnly: true);
                _engine.Gained += OnGained;
                _engine.Lost += OnLost;
                HookKills();

                // Once per Begin that took, never per retry: the GM toggles a calm world must not inherit.
                try { _forceGmOff?.Invoke(); }
                catch (Exception ex) { LogOnce("gm-off", ex); }

                _restored = false;
                _player = null;
                _nextPollAt = 0f;

                var player = Player.m_localPlayer;
                if (player != null) TryRestore(player);
            }
            catch (Exception ex)
            {
                LogOnce("begin", ex);
            }
        }

        /// <summary>
        /// Every exit, FIRST: every effect unapplied, then the skill loans given back, then (fittings) the ships; only
        /// after this does Zen give the world its keys back. The held boons stay on the character's record: Zen's powers
        /// are the character's, and come back the next time Zen is on. Safe to call when nothing is up.
        /// </summary>
        public void Unwind(string why)
        {
            UnhookKills();

            // Hearth-strong's status effect, whether or not the engine is up: a stray one must never ride into a saga
            // (SwitchOffForSaga calls this with Zen off). Its health half is a field loan, given back by UnapplyAll below.
            try { ZenHearthEffect.Remove(Player.m_localPlayer); }
            catch (Exception ex) { LogOnce("unwind-hearth", ex); }
            _hearthRank = 0;
            _hearthLine = null;
            _hearthAnnounce = false;

            if (_engine == null) return;

            // The record first, while the engine still holds what is held: an unwind must not lose a pick.
            SaveRecord();

            if (_effects != null)
            {
                try { _effects.UnapplyAll(); }
                catch (Exception ex) { LogOnce("unwind-effects", ex); }
            }

            try { GiveBackLoans(); }
            catch (Exception ex) { LogOnce("unwind-loans", ex); }

            // Then the ships: every one back to its own numbers and its helm to its own hover text, and the horn's
            // wind off the player. Nothing here is saved by the game; the fittings themselves stay on the record.
            try
            {
                _fittingCardOpen = false;
                _shipwright.Restore();
                // Only a horn Zen blew: the wind is a status effect by name, the run's horn wears the same one, and a
                // defensive switch-off beside a live run must not take the run's away.
                if (Time.time - _hornBlownAt < SagaWind.HornSeconds) _winds.Clear(Player.m_localPlayer);
                _sea?.Reset();
            }
            catch (Exception ex) { LogOnce("unwind-ships", ex); }

            try { _engine.Gained -= OnGained; _engine.Lost -= OnLost; }
            catch { /* the engine is going anyway */ }

            _engine = null;
            _effects = null;
            _restored = false;
            _player = null;
            _bossKeysSeen = null;
            _unknownHeld = new List<ZenHeldEntry>();
            _loans.Clear();
            _fittings = new ShipFittingState();
            _fittingCard = new List<ShipFittingOffer>();

            Debug.Log(Tag + $"Zen's powers unwound ({why}).");
        }

        /// <summary>
        /// Entering a world where Zen is NOT on: any skill loans the character carries from a calm world are given back
        /// before anything else reads the skills (Zen ticks before a saga resumes). The rest of the record stays.
        /// </summary>
        public void GiveBackCarried()
        {
            // A Hearth-strong effect on a player in a world without Zen is a stray: off it comes. (Status effects are
            // not saved, so one can only be here if this Player came from a calm world without an unwind.)
            try
            {
                if (ZenHearthEffect.Remove(Player.m_localPlayer))
                    Debug.Log(Tag + "Zen: a stray Hearth-strong effect taken off in a world that is not calm.");
            }
            catch (Exception ex) { LogOnce("give-back-hearth", ex); }

            try
            {
                var player = Player.m_localPlayer;
                var data = player != null ? player.m_customData : null;
                if (data == null || !data.TryGetValue(ZenBoons.LoansKey, out string raw) || string.IsNullOrEmpty(raw)) return;

                var loans = ZenBoons.ParseLoans(raw);
                var kept = new List<ZenSkillLoan>();
                int given = 0;
                foreach (var loan in loans)
                {
                    var skill = SkillObject(player, loan.Skill);
                    if (skill == null)
                    {
                        // A skill this game version cannot name: kept on the record, never invented.
                        kept.Add(loan);
                        continue;
                    }
                    float restored = ZenSkillLedger.GiveBack(loan, skill.m_level);
                    Debug.Log(Tag + $"Zen: {loan.Skill} given back, {skill.m_level:0.##} to {restored:0.##} " +
                              $"(was {loan.Original:0.##} before Zen, lent to {loan.Level:0.##}).");
                    skill.m_level = restored;
                    given++;
                }

                Write(data, ZenBoons.LoansKey, ZenBoons.FormatLoans(kept));
                if (given > 0)
                    Debug.Log(Tag + $"Zen gave back {given} skill loan(s) this character carried into a world that is not calm.");
            }
            catch (Exception ex) { LogOnce("give-back-carried", ex); }
        }

        // --- Tick ---

        /// <summary>
        /// Every frame while Zen is on. Frozen while there is no player (loading, or between death and respawn), as the
        /// run is. <paramref name="toolFactor"/> is Keen tools' (1 when off); <paramref name="kindWeather"/> holds the
        /// frost claim.
        /// </summary>
        public void Tick(float dt, float toolFactor, bool kindWeather)
        {
            if (_engine == null) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            try
            {
                if (!_restored)
                {
                    TryRestore(player);
                    if (!_restored) return;
                }

                if (!ReferenceEquals(player, _player)) OnRespawn(player);

                // After the quest's own line, which the journal showed last frame (see _hearthAnnounce).
                if (_hearthAnnounce)
                {
                    _hearthAnnounce = false;
                    Say(MessageHud.MessageType.TopLeft, ZenHearth.RankLine(_hearthRank));
                }

                try { _engine.Tick(dt); }
                catch (Exception ex) { LogOnce("engine-tick", ex); }

                try { _effects.Tick(dt); }
                catch (Exception ex) { LogOnce("effects-tick", ex); }

                try { _effects.HoldFrostClaim(kindWeather); }
                catch (Exception ex) { LogOnce("frost", ex); }

                // The run's order: the helm's card times out, Shift+E at a helm, a card's line, an active, the horn.
                TickFittingCard(dt);
                HandleHelmInput();

                // A choice taken this frame is not also an ability: on a laptop J, K and L are both.
                if (!HandleOfferInput()) HandleActivationInput();
                HandleHornInput();

                if (Time.time >= _nextPollAt)
                {
                    _nextPollAt = Time.time + PollSeconds;
                    Poll(toolFactor);
                }
            }
            catch (Exception ex) { LogOnce("tick", ex); }
        }

        /// <summary>Once a second: the world's gods, the Waystone, the ways' engines, Keen tools, and the record.</summary>
        private void Poll(float toolFactor)
        {
            _defeated = DefeatedBossCount();
            _engine.DefeatedBosses = _defeated;

            try { RechargeOnGods(); }
            catch (Exception ex) { LogOnce("waystone", ex); }

            // None of Zen's boons has a way engine; asked anyway, as the run asks, so a boon that grows one is ticked.
            try { _effects.TickWays(); }
            catch (Exception ex) { LogOnce("ways", ex); }

            // Every poll, so a tool (or a weapon) drawn since the last one is boosted within the second.
            try { _effects.SetToolFactor(toolFactor); }
            catch (Exception ex) { LogOnce("keen-tools", ex); }

            // The fittings onto every loaded ship, and every helm offers them: in Zen the card is always there.
            try { _shipwright.Tick(_fittings, true); }
            catch (Exception ex) { LogOnce("shipwright", ex); }

            // The Ward, through the sea's own watcher with the sea's danger off: only the pulse runs.
            try { Sea.Tick(Player.m_localPlayer, WardOnly()); }
            catch (Exception ex) { LogOnce("ward", ex); }

            // Hearth-strong, held: the rank read again from the record and the effect put back if anything took it off
            // (the game's own RemoveAllStatusEffects paths). Idempotent, so a second a poll costs nothing.
            HoldHearth(Player.m_localPlayer);

            SaveRecord();
        }

        // --- The record ---

        /// <summary>
        /// Reads the character's record into the engine, in the spec's order: the ledger (so a passive re-applied below
        /// finds its loan and does not snapshot a boosted level as an original), the held boons, the gods, the offers
        /// waiting, the passives, the loans. Then the starting kit, once per character.
        /// </summary>
        private void TryRestore(Player player)
        {
            _player = player;
            var data = player.m_customData;

            _loans.Load(ZenBoons.ParseLoans(Read(data, ZenBoons.LoansKey)));
            _fittings = ZenBoons.ParseFittings(Read(data, ZenBoons.ShipKey));

            var held = ZenBoons.ParseHeld(Read(data, ZenBoons.HeldKey));
            var known = held.Where(h => _engine.Definition(h.Id) != null).ToList();
            _unknownHeld = held.Where(h => _engine.Definition(h.Id) == null).ToList();

            // RestoreHeld is silent: nothing is applied by it. Cooldowns are not saved, so every one starts at zero,
            // Packbrother's included - summoned company never comes back with a reload.
            _engine.RestoreHeld(known.Select(h => new KeyValuePair<string, float>(h.Id, 0f)), known.Select(h => h.Charges));

            _defeated = DefeatedBossCount();
            _engine.DefeatedBosses = _defeated;

            // After the held set and the gods, so the deal sees what this character may be offered.
            _engine.RestoreWaiting(ZenBoons.ParseCount(Read(data, ZenBoons.OffersKey)));

            // Passives only. Re-running Apply("way") would hand out a free Waystone charge on every entry.
            ReapplyPassives();
            ReapplyLoans();

            _bossKeysSeen = new HashSet<string>(CurrentBossKeys());
            _restored = true;

            // Hearth-strong, after the passives: Hearty's health and the hearth's are two lenders on one ledger.
            HoldHearth(player);
            LogHearthSelfCheck(player);

            // The starting kit: Packbrother, once per character, on the first calm world it enters.
            if (!ZenBoons.ParseFlag(Read(data, ZenBoons.KitKey)))
            {
                bool granted = _engine.Grant(ZenBoons.Packbrother);
                if (data != null) data[ZenBoons.KitKey] = ZenBoons.FlagSet;
                if (granted)
                {
                    Say(MessageHud.MessageType.TopLeft,
                        $"Packbrother is yours: {BoonKeys.Label(ZenBoons.Packbrother)} calls your wolves to your side.");
                    Say(MessageHud.MessageType.TopLeft,
                        $"Homeward too: {BoonKeys.KeyLabel(SagaKey.Homeward)} takes you to your bed.");
                    Debug.Log(Tag + "Zen: the starting kit (Packbrother) granted.");
                }
            }

            SaveRecord();
            LogPriceCheck();
            Debug.Log(Tag + $"Zen's powers up: {_engine.Held.Count} held" +
                      (_unknownHeld.Count > 0 ? $" ({_unknownHeld.Count} unknown kept)" : "") +
                      $", {_engine.OffersWaiting} offer(s) waiting, {_loans.Count} skill loan(s), {_defeated} god(s) down" +
                      (string.IsNullOrEmpty(ShipFittings.Summary(_fittings)) ? "." : $", ship: {ShipFittings.Summary(_fittings)}.") +
                      MissingBoonsNote());
        }

        /// <summary>Writes the record. Only once restored, and only onto the Player it was read from.</summary>
        private void SaveRecord()
        {
            if (!_restored || _engine == null) return;

            var player = _player;
            if (player == null) return;   // Unity's ==: a destroyed Player took its record to disk with it
            var data = player.m_customData;
            if (data == null) return;

            try
            {
                var held = _engine.Held.Select(h => new ZenHeldEntry(h.Def.Id, h.Charges)).Concat(_unknownHeld);
                Write(data, ZenBoons.HeldKey, ZenBoons.FormatHeld(held));
                Write(data, ZenBoons.OffersKey, ZenBoons.FormatCount(_engine.OffersWaiting));
                Write(data, ZenBoons.LoansKey, ZenBoons.FormatLoans(_loans.Entries));
                Write(data, ZenBoons.ShipKey, ZenBoons.FormatFittings(_fittings));
            }
            catch (Exception ex) { LogOnce("save-record", ex); }
        }

        private static string Read(Dictionary<string, string> data, string key) =>
            data != null && data.TryGetValue(key, out string v) ? v : null;

        private static void Write(Dictionary<string, string> data, string key, string value)
        {
            if (string.IsNullOrEmpty(value)) data.Remove(key);
            else data[key] = value;
        }

        // --- Boons gained and lost ---

        private void OnGained(BoonDefinition def)
        {
            try { _effects?.Apply(def.Id); }
            catch (Exception ex) { LogOnce("apply-" + def.Id, ex); }
            Debug.Log(Tag + $"Zen boon gained: {def.Display} ({def.Id}).");
            SaveRecord();
        }

        private void OnLost(BoonDefinition def)
        {
            try { _effects?.Unapply(def.Id); }
            catch (Exception ex) { LogOnce("unapply-" + def.Id, ex); }
            SaveRecord();
        }

        /// <summary>Re-runs Apply for every held passive: after a restore, and after a respawn hands back vanilla fields.</summary>
        private void ReapplyPassives()
        {
            foreach (var h in _engine.Held.ToList())
            {
                if (!h.Def.IsPassive) continue;
                try { _effects.Apply(h.Def.Id); }
                catch (Exception ex) { LogOnce("reapply-" + h.Def.Id, ex); }
            }
        }

        /// <summary>
        /// A new Player while Zen is on: the respawn. Its fields are vanilla, its levels may have been lowered by the
        /// death, and its record came with it from the profile. Boons are NOT taken on death in Zen.
        /// </summary>
        private void OnRespawn(Player player)
        {
            _player = player;
            ReapplyPassives();
            ReapplyLoans();
            // Death took every status effect (Player.OnDeath) and the new Player's base health is vanilla.
            HoldHearth(player);
            SaveRecord();
            Debug.Log(Tag + "Zen: a new life; held passives, skill loans and Hearth-strong put back on.");
        }

        // --- Quests deal, kills feed ---

        /// <summary>
        /// A Zen quest done deals one offer, pick one of three. When nothing is left to deal, the quest gives its journal
        /// line and nothing more (the owner: "we will adjust as we go").
        /// </summary>
        private void OnQuestCompleted(string questId)
        {
            if (!Active) return;

            // Hearth-strong first, on its own: it does not wait on the deal, and the deal may have nothing left.
            try { OnHomeQuest(questId); }
            catch (Exception ex) { LogOnce("hearth-quest", ex); }

            try
            {
                _defeated = DefeatedBossCount();
                _engine.DefeatedBosses = _defeated;
                if (!_engine.CanDeal)
                {
                    Debug.Log(Tag + $"Zen: quest '{questId}' done; no boon left to deal.");
                    return;
                }

                _engine.CreateOffer();
                SaveRecord();
                Debug.Log(Tag + $"Zen: quest '{questId}' done; a boon offer dealt ({_engine.OffersWaiting} waiting).");
            }
            catch (Exception ex) { LogOnce("quest-offer", ex); }
        }

        private void HookKills()
        {
            if (_killsHooked) return;
            GameEvents.OnCharacterDied += OnCharacterDied;
            _killsHooked = true;
        }

        private void UnhookKills()
        {
            if (!_killsHooked) return;
            GameEvents.OnCharacterDied -= OnCharacterDied;
            _killsHooked = false;
        }

        /// <summary>Bloodthirst and Relentless: every death that is not a player's or a tame's, as the run counts them.</summary>
        private void OnCharacterDied(Character c)
        {
            try
            {
                if (!Active || c == null || c.IsPlayer() || c.IsTamed()) return;
                _effects.OnKill();
            }
            catch (Exception ex) { LogOnce("on-kill", ex); }
        }

        /// <summary>The Waystone recharges by one whenever a god falls while Zen is on, which fits the road.</summary>
        private void RechargeOnGods()
        {
            var now = CurrentBossKeys();
            if (_bossKeysSeen == null)
            {
                _bossKeysSeen = new HashSet<string>(now);
                return;
            }

            foreach (var key in now)
            {
                if (!_bossKeysSeen.Add(key)) continue;

                var way = _engine.Held.FirstOrDefault(h => h.Def.Id == "way");
                if (way == null) continue;
                way.Charges++;
                Say(MessageHud.MessageType.TopLeft, "The way opens again.");
                Debug.Log(Tag + $"Zen: '{key}' fell; Waystone recharged to {way.Charges}.");
                SaveRecord();
            }
        }

        // --- Hearth-strong (ZenHearth) ---

        private float HearthDamageRate => _cfg?.ZenHearthDamagePerRank ?? ZenHearth.DefaultDamagePerRank;
        private float HearthArmorRate => _cfg?.ZenHearthArmorPerRank ?? ZenHearth.DefaultArmorPerRank;
        private float HearthHealthRate => _cfg?.ZenHearthHealthPerRank ?? ZenHearth.DefaultHealthPerRank;

        /// <summary>The homestead quests this character has done, from the journal (or its record). Never stored.</summary>
        private int HearthCount(Player player) => ZenJournal.HomeQuestsDone(_journal?.DoneIds(player));

        /// <summary>
        /// Puts Hearth-strong at the character's current rank on the player: the health as Zen's BoonEffects' own loan
        /// on base health, the damage and armour as Zen's status effect, both rewritten rather than added to. Called on
        /// the restore, after a respawn, on a homestead quest, and every poll. Not on a dead player: death has just
        /// taken the effect off, and the respawn puts it on the new one.
        /// </summary>
        private void HoldHearth(Player player)
        {
            if (player == null || _effects == null || player.IsDead()) return;   // Unity's ==: a destroyed Player is null

            int count = HearthCount(player);
            var values = ZenHearth.Compute(count, HearthDamageRate, HearthArmorRate, HearthHealthRate);

            try { _effects.SetHearthHealth(values.HealthBonus); }
            catch (Exception ex) { LogOnce("hearth-health", ex); }

            try
            {
                ZenHearthEffect.Hold(player, values, ZenHearth.Name(values.Rank),
                    ZenHearth.Tooltip(values.Rank, HearthDamageRate, HearthArmorRate, HearthHealthRate));
            }
            catch (Exception ex) { LogOnce("hearth-effect", ex); }

            if (values.Rank != _hearthRank || _hearthLine == null)
                _hearthLine = ZenHearth.Describe(values.Rank, HearthDamageRate, HearthArmorRate, HearthHealthRate);
            _hearthRank = values.Rank;
        }

        /// <summary>
        /// A quest done: if it is a homestead quest the rank is put on at once, and "Hearth-strong 25." is said on the
        /// next tick, after the quest's own line. Only when the rank the player is given went up: past the cap it does not.
        /// </summary>
        private void OnHomeQuest(string questId)
        {
            var quest = ZenJournal.QuestById(questId);
            if (quest == null || !quest.Home) return;

            int before = _hearthRank;
            HoldHearth(Player.m_localPlayer);
            Debug.Log(Tag + $"Zen: homestead quest '{questId}' done; {_hearthLine ?? ZenHearth.Name(_hearthRank)}.");
            if (_hearthRank > before) _hearthAnnounce = true;
        }

        /// <summary>One line per calm world entered: <c>grep "Zen self-check" Player.log</c>.</summary>
        private void LogHearthSelfCheck(Player player)
        {
            try
            {
                ZenHearthEffect.Prepare();   // resolves the icon even at rank 0, which puts nothing on the player
                int count = HearthCount(player);
                var v = ZenHearth.Compute(count, HearthDamageRate, HearthArmorRate, HearthHealthRate);
                Debug.Log(Tag + $"Zen self-check: hearth-strong rank {v.Rank} ({count} of " +
                          $"{ZenJournal.Quests.Count(q => q.Home)} homestead quests done, cap {ZenHearth.MaxRank}): " +
                          $"damage x{v.DamageMultiplier:0.###}, armour multiplier +{v.ArmorMultiplier:0.###}, health +{v.HealthBonus:0.##} " +
                          $"(per rank {HearthDamageRate:0.####} / {HearthArmorRate:0.####} / {HearthHealthRate:0.####}); " +
                          $"icon {(ZenHearthEffect.IconResolved ? "OK from " + ZenHearthEffect.IconSource : "MISSING (the effect works, the HUD will not show it)")}.");
            }
            catch (Exception ex) { LogOnce("hearth-self-check", ex); }
        }

        // --- Skill loans (Zen's own ledger: RunService.LoanSkill's rule, see ZenSkillLedger) ---

        private void LoanSkill(Skills.SkillType type, float level)
        {
            try
            {
                var player = Player.m_localPlayer;
                var skill = SkillObject(player, type);
                if (skill == null) return;

                string name = type.ToString();
                if (!_loans.Lend(name, skill.m_level, level, out float? write)) return;

                if (write.HasValue) skill.m_level = write.Value;
                Debug.Log(Tag + $"Zen: {name} lent at {level:0} (original {_loans.Entries.First(l => l.Skill == name).Original:0.##}).");
                SaveRecord();
            }
            catch (Exception ex) { LogOnce("skill-loan", ex); }
        }

        private void ReapplyLoans()
        {
            var player = Player.m_localPlayer;
            foreach (var loan in _loans.Entries.ToList())
            {
                try
                {
                    var skill = SkillObject(player, loan.Skill);
                    if (skill == null) continue;
                    float? level = _loans.Reapply(loan.Skill, skill.m_level);
                    if (level.HasValue) skill.m_level = level.Value;
                }
                catch (Exception ex) { LogOnce("skill-reapply", ex); }
            }
        }

        /// <summary>
        /// Gives back what Zen lent, onto the Player the record belongs to, and clears the record's loans. With that
        /// Player gone (a logout: the world goes after the profile was saved), the loans stay on the record that went to
        /// disk beside the lent levels, and the next world entered without Zen gives them back.
        /// </summary>
        private void GiveBackLoans()
        {
            var player = _player;
            if (player == null || !ReferenceEquals(player, Player.m_localPlayer))
            {
                _loans.Clear();
                return;
            }

            var kept = new List<ZenSkillLoan>();
            foreach (var loan in _loans.Entries.ToList())
            {
                var skill = SkillObject(player, loan.Skill);
                if (skill == null)
                {
                    kept.Add(loan);
                    continue;
                }
                float restored = ZenSkillLedger.GiveBack(loan, skill.m_level);
                Debug.Log(Tag + $"Zen: {loan.Skill} given back, {skill.m_level:0.##} to {restored:0.##} " +
                          $"(was {loan.Original:0.##} before Zen, lent to {loan.Level:0.##}).");
                skill.m_level = restored;
            }

            _loans.Clear();
            if (player.m_customData != null)
                Write(player.m_customData, ZenBoons.LoansKey, ZenBoons.FormatLoans(kept));
        }

        private static Skills.Skill SkillObject(Player player, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (!Enum.TryParse(name, false, out Skills.SkillType type) || !Enum.IsDefined(typeof(Skills.SkillType), type)) return null;
            return SkillObject(player, type);
        }

        /// <summary>RunService.SkillObject without the way's mirror skill, which Zen never lends.</summary>
        private static Skills.Skill SkillObject(Player player, Skills.SkillType type)
        {
            if (player == null) return null;
            var skills = player.GetSkills();
            if (skills == null) return null;

            skills.GetSkillLevel(type);   // forces the entry to exist
            foreach (var skill in skills.GetSkillList())
            {
                if (skill != null && skill.m_info != null && skill.m_info.m_skill == type)
                    return skill;
            }
            return null;
        }

        // --- Input ---

        /// <summary>The card's lines: the boon offer's 1-3, or the helm's up to 5. True when a line was taken this frame.</summary>
        private bool HandleOfferInput()
        {
            if (!(_engine.OfferShown || _fittingCardOpen) || !PlayerInputLive()) return false;

            for (int i = 0; i < KeyLayout.Choices.Length; i++)
            {
                if (!BoonKeys.Pressed(KeyLayout.Choices[i])) continue;
                ChooseFromCard(i);
                return true;
            }
            return false;
        }

        /// <summary>
        /// The held actives and Homeward, from the same table the run reads (BoonKeys), so the key the bar prints and
        /// the key this reads cannot drift apart. Stands down while a card is up, while the keyboard is not the player's,
        /// and while a dev modifier is held in a dev session.
        /// </summary>
        private void HandleActivationInput()
        {
            if (_engine.OfferShown) return;
            if (!PlayerInputLive()) return;
            // Nor while the helm's card is up: its lines are the choice keys, and on the numpad its fourth and fifth are
            // Second Wind's and Emberskin's (on a laptop its first three are).
            if (_fittingCardOpen) return;
            if (DevMode && DevModifierHeld()) return;

            foreach (var binding in BoonKeys.Actives)
            {
                if (!Input.GetKeyDown(binding.Key)) continue;
                if (!_engine.Held.Any(h => h.Def.Id == binding.Id)) continue;

                TryActivate(binding.Id, binding.Reverse);
                return;
            }

            if (BoonKeys.Pressed(SagaKey.Homeward)) TryHomeward();
        }

        private void TryActivate(string boonId, bool reverse)
        {
            var held = _engine.Held.FirstOrDefault(h => h.Def.Id == boonId);
            if (held == null) return;

            bool ok;
            try { ok = _effects.Activate(boonId, reverse); }
            catch (Exception ex)
            {
                LogOnce("activate-" + boonId, ex);
                return;
            }

            if (!ok) Say(MessageHud.MessageType.Center, _effects.LastActivationMessage ?? $"{held.Def.Display} not ready.");
            else if (!string.IsNullOrEmpty(_effects.LastActivationMessage)) Say(MessageHud.MessageType.Center, _effects.LastActivationMessage);

            // Waystone spends a charge.
            SaveRecord();
        }

        /// <summary>
        /// The saga's Homeward (RunService.TryHomeward) without the run's guard or its charges: to the claimed bed, free,
        /// on <see cref="IConfiguration.ZenHomewardCooldownMinutes"/>. With no bed claimed it refuses and spends nothing.
        /// </summary>
        private void TryHomeward()
        {
            if (!HomewardReady)
            {
                Say(MessageHud.MessageType.Center, $"Homeward returns in {Countdown(HomewardCooldown)}.");
                return;
            }

            try
            {
                var profile = Game.instance != null ? Game.instance.GetPlayerProfile() : null;
                if (profile == null || !profile.HaveCustomSpawnPoint())
                {
                    Say(MessageHud.MessageType.Center, "Homeward has nowhere to go \u2014 claim a bed first.");
                    return;
                }

                var teleport = ServiceContainer.Instance.TryGet<ITeleportService>();
                if (teleport == null) return;

                // Lifted clear of the ground, as the run's is: arriving inside the terrain is how a teleport turns into
                // a death. Distance left to the service, as the run leaves it.
                teleport.TeleportTo(profile.GetCustomSpawnPoint() + Vector3.up * 2f);

                _homewardReadyAt = Time.time + Mathf.Max(0f, _cfg?.ZenHomewardCooldownMinutes ?? 5f) * 60f;
                Say(MessageHud.MessageType.Center, $"Homeward. Free again in {Countdown(HomewardCooldown)}.");
            }
            catch (Exception ex) { LogOnce("homeward", ex); }
        }

        // --- What the window asks for ---

        /// <summary>Line <paramref name="index"/> of the card that is up. Keys and clicks both come here.</summary>
        public void ChooseFromCard(int index)
        {
            try
            {
                if (index < 0 || !Active) return;
                if (_fittingCardOpen)
                {
                    if (index < _fittingCard.Count) BuyFitting(_fittingCard[index]);
                    return;
                }
                if (_engine.OfferShown && index < _engine.CurrentOffer.Count)
                {
                    _engine.Pick(index);
                    SaveRecord();
                }
            }
            catch (Exception ex) { LogOnce("choose", ex); }
        }

        /// <summary>End, with the menu shut: a waiting offer's card comes back. False when nothing waits.</summary>
        public bool RecallOffer()
        {
            if (!Active || !_engine.OfferStowed) return false;
            return _engine.Recall();
        }

        /// <summary>The menu opened over a card: it steps aside, the offer kept, as End does in a run.</summary>
        public void StowOffer()
        {
            if (Active) _engine.Stow();
        }

        /// <summary>The menu opened over the helm's card: it closes (Shift+E at the helm brings it back).</summary>
        public void CloseFittingCard() => _fittingCardOpen = false;

        // --- Ship fittings (part B) ---

        /// <summary>
        /// Zen's own watcher, built on first use. With the sea's danger off nothing is ever sent, so its first-encounter
        /// callback (the run's raven line, which also unlocks the run's Ward) has nothing to do here.
        /// </summary>
        private SeaWatch Sea => _sea ?? (_sea = new SeaWatch(text => Say(MessageHud.MessageType.Center, text), () => { }, () => _seaRng));

        /// <summary>
        /// The Ward and nothing else: sea danger off, so the sea sends nothing (and nothing pays coins for it); the Ward
        /// strikes from the ship while the player is aboard, as the saga's does for everyone but the Sæfari.
        /// </summary>
        private SeaSettings WardOnly() => new SeaSettings
        {
            Enabled = false,
            WardTier = _fittings.Ward,
            WardOnFoot = false,
            StormUntil = float.NegativeInfinity,
        };

        /// <summary>The card's lines: the saga's, with Zen's gates (the Ward after Bonemass, Fire-tar after the Queen) and prices.</summary>
        private List<ShipFittingOffer> FittingOffers()
        {
            var down = new HashSet<string>(CurrentBossKeys());
            return ShipFittings.Offers(_fittings, fireTarTold: down.Contains("defeated_queen"),
                wardTold: down.Contains("defeated_bonemass"), pricing: FittingPricing.Zen);
        }

        /// <summary>
        /// Shift+E at a helm opens the card, as in a run (RunService.HandleHelmInput, whose remarks say why the helm is
        /// remembered for a moment rather than read: the game takes the helm on the same press, and may run first).
        /// </summary>
        private void HandleHelmInput()
        {
            try
            {
                var player = Player.m_localPlayer;
                if (player == null || !_shipwright.Offering) return;

                var hover = player.GetHoverObject();
                if (player.IsAttachedToShip() || (hover != null && hover.GetComponentInParent<ShipControlls>() != null))
                    _helmHoveredAt = Time.time;

                bool use = ZInput.GetButtonDown("Use") || ZInput.GetButtonDown("JoyUse");
                if (!use) return;
                bool alt = ZInput.GetButton("AltPlace") || ZInput.GetButton("JoyAltPlace");
                if (!alt) return;

                if (Time.time - _helmHoveredAt <= 0.3f || player.IsAttachedToShip()) OpenFittingCard();
            }
            catch (Exception ex) { LogOnce("helm-input", ex); }
        }

        /// <summary>Opens the card, or closes it if it is up. Never over the boon offer: the keys would mean two things.</summary>
        private void OpenFittingCard()
        {
            if (_fittingCardOpen)
            {
                _fittingCardOpen = false;
                return;
            }
            if (_engine.OfferShown)
            {
                Say(MessageHud.MessageType.Center, "Not now - answer the card that is up first.");
                return;
            }

            _fittingCard = FittingOffers();
            if (_fittingCard.Count == 0)
            {
                Say(MessageHud.MessageType.Center, "The ship carries everything that can be fitted.");
                return;
            }

            _fittingCardOpen = true;
            _fittingCardAge = 0f;
        }

        /// <summary>Times the card out, and closes it the moment a boon offer wants the keys.</summary>
        private void TickFittingCard(float dt)
        {
            if (!_fittingCardOpen) return;
            _fittingCardAge += dt;
            if (_fittingCardAge >= FittingCardSeconds || _engine.OfferShown) _fittingCardOpen = false;
        }

        /// <summary>
        /// One line bought: the whole price taken (all of it or none, SagaSpeaker.TryPay's pattern), one tier more, and
        /// the ships fitted at once rather than at the next poll. The card stays open for the next tier.
        /// </summary>
        private void BuyFitting(ShipFittingOffer offer)
        {
            var inv = Player.m_localPlayer != null ? Player.m_localPlayer.GetInventory() : null;
            if (inv == null || offer == null) return;

            if (!TryPay(inv, offer.Materials))
            {
                Say(MessageHud.MessageType.Center, $"{offer.Name} wants {PriceProgress(offer)}.");
                return;
            }

            _fittings = ShipFittings.Bought(_fittings, offer.Kind);
            _shipwright.Tick(_fittings, true);
            Say(MessageHud.MessageType.Center, $"{offer.Name}: {offer.Effect}.");
            Debug.Log(Tag + $"Zen ship fitted: {offer.Name} for {PriceText(offer)} - now {ShipFittings.Summary(_fittings)}.");
            SaveRecord();

            _fittingCard = FittingOffers();
            _fittingCardAge = 0f;
            if (_fittingCard.Count == 0) _fittingCardOpen = false;
        }

        /// <summary>
        /// The Wind-horn: the up arrow at sea, then ten minutes to recover (RunService.HandleHornInput). The sea is not
        /// told: in Zen it sends nothing to answer the noise.
        /// </summary>
        private void HandleHornInput()
        {
            if (!BoonKeys.Pressed(SagaKey.WindHorn)) return;
            if (!ShipFittings.HasWindHorn(_fittings)) return;
            if (!PlayerInputLive()) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            if (Ship.GetLocalShip() == null)
            {
                Say(MessageHud.MessageType.Center, "The horn calls a wind for a sail. Blow it at sea.");
                return;
            }

            float left = WindHornCooldown;
            if (left > 0f)
            {
                Say(MessageHud.MessageType.Center, $"The horn has no breath in it yet. {Mathf.CeilToInt(left / 60f)} more minutes.");
                return;
            }

            _hornBlownAt = Time.time;
            _winds.BlowHorn(player);
            Say(MessageHud.MessageType.Center, "The horn sounds, and the wind comes round behind you.");
            Debug.Log(Tag + "Zen: the Wind-horn blown: two minutes of wind.");
        }

        /// <summary>
        /// How many of an item the pack holds, every stack counted. NOT Inventory.CountItems' default, which skips any
        /// stack below the world's level (RunService.CountHeld): a price asking for deer hide means deer hide, wherever
        /// it was picked up.
        /// </summary>
        private static int Carried(string token)
        {
            try
            {
                var inv = Player.m_localPlayer != null ? Player.m_localPlayer.GetInventory() : null;
                return inv == null ? 0 : inv.CountItems(token, -1, false);
            }
            catch { return 0; }
        }

        /// <summary>SagaSpeaker.TryPay, counting and taking every stack whatever its world level (see <see cref="Carried"/>).</summary>
        private static bool TryPay(Inventory inv, (string token, int amount, string label)[] price)
        {
            if (inv == null || price == null || price.Length == 0) return false;
            if (!price.All(p => inv.CountItems(p.token, -1, false) >= p.amount)) return false;

            foreach (var p in price) inv.RemoveItem(p.token, p.amount, -1, false);
            return true;
        }

        private static string PriceText(ShipFittingOffer offer) =>
            offer?.Materials == null ? "" : string.Join(", ", offer.Materials.Select(m => $"{m.amount} {m.label}").ToArray());

        /// <summary>
        /// Once a session: every item Zen's ship prices name, resolved against ObjectDB by its shared name, so a renamed
        /// item is loud on the first calm world rather than on the day a fitting cannot be bought.
        /// </summary>
        private void LogPriceCheck()
        {
            if (_priceCheckLogged) return;
            try
            {
                var odb = ObjectDB.instance;
                if (odb == null || odb.m_items == null) return;
                _priceCheckLogged = true;

                var names = new HashSet<string>();
                foreach (var go in odb.m_items)
                {
                    var drop = go != null ? go.GetComponent<ItemDrop>() : null;
                    var name = drop != null ? drop.m_itemData?.m_shared?.m_name : null;
                    if (name != null) names.Add(name);
                }

                var tokens = ShipFittings.ZenPriceTokens();
                var missing = tokens.Where(t => !names.Contains(t)).ToList();
                Debug.Log(Tag + $"Zen self-check: ship prices name {tokens.Count} items" +
                          (missing.Count == 0 ? ", all resolve." : $" (MISSING: {string.Join(", ", missing.ToArray())})."));
            }
            catch (Exception ex) { LogOnce("price-check", ex); }
        }

        // --- The world's gods (the saga's boss table) ---

        private IReadOnlyList<HeldBoon> HeldBoons() => _engine != null ? _engine.Held : (IReadOnlyList<HeldBoon>)Array.Empty<HeldBoon>();

        private static List<string> CurrentBossKeys()
        {
            var keys = new List<string>();
            var zone = ZoneSystem.instance;
            if (zone == null) return keys;
            foreach (var boss in RunService.BossTable)
            {
                try { if (!string.IsNullOrEmpty(boss.defeatKey) && zone.GetGlobalKey(boss.defeatKey)) keys.Add(boss.defeatKey); }
                catch { /* a key this version cannot read is a god not felled */ }
            }
            return keys;
        }

        private static int DefeatedBossCount() => CurrentBossKeys().Count;

        /// <summary>The Waystone's altars: the first god still standing, in the saga's order.</summary>
        private static IEnumerable<string> UndefeatedBossLocations()
        {
            var zone = ZoneSystem.instance;
            if (zone == null) yield break;
            foreach (var boss in RunService.BossTable)
            {
                bool down;
                try { down = zone.GetGlobalKey(boss.defeatKey); }
                catch { down = false; }
                if (!down) yield return boss.locName;
            }
        }

        // --- Helpers ---

        private bool DevMode => ModVersion.IsDevBuild && _cfg != null && _cfg.RunDevMode;

        private static bool DevModifierHeld() =>
            Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) ||
            Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ||
            Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);

        /// <summary>The game's own "is the keyboard the player's" (Player.TakeInput), as the run reads it. Unreadable: live.</summary>
        private bool PlayerInputLive()
        {
            var player = Player.m_localPlayer;
            if (player == null) return false;
            try { return TakeInputMethod == null || (bool)TakeInputMethod.Invoke(player, null); }
            catch (Exception ex)
            {
                LogOnce("take-input", ex);
                return true;
            }
        }

        private static string Countdown(float seconds)
        {
            int whole = Mathf.CeilToInt(Mathf.Max(0f, seconds));
            return $"{whole / 60}:{whole % 60:00}";
        }

        private static string MissingBoonsNote()
        {
            try
            {
                var missing = ZenBoons.MissingFrom(RunService.DefaultBoons());
                return missing.Count == 0 ? "" : " MISSING from the saga's pool: " + string.Join(", ", missing.ToArray()) + ".";
            }
            catch { return ""; }
        }

        private static void Say(MessageHud.MessageType type, string text)
        {
            try
            {
                var player = Player.m_localPlayer;
                if (player != null && !string.IsNullOrEmpty(text)) player.Message(type, text);
            }
            catch { /* a message is never worth a fault */ }
        }

        private void LogOnce(string site, Exception ex)
        {
            if (!_loggedFailures.Add(site)) return;
            Debug.LogError(Tag + $"Zen powers '{site}' failed (further occurrences suppressed): {ex}");
        }
    }
}
