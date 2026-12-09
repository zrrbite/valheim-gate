using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using ICanShowYouTheWorld.Core;
using ICanShowYouTheWorld.GameAPI;
using ICanShowYouTheWorld.Services;
using UnityEngine;
using Random = System.Random;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// Central orchestrator for Run Mode. Owns the heat model, challenge engine, boon engine
    /// and world modifiers, and is the only Run Mode component that talks to the live game:
    /// it polls boss global keys, player altitude, inventory and armor, drives autosave, and
    /// restores an interrupted run after a reload.
    ///
    /// Every code path that can be reached from the Unity game loop swallows its exceptions —
    /// a broken run must never take the game down with it.
    /// </summary>
    public class RunService : IRunService
    {
        // --- Boss table: (location prefab name, display name, global defeat key) ---
        private static readonly (string locName, string display, string defeatKey)[] Bosses =
        {
            ("Eikthyrnir",  "Eikthyr",   "defeated_eikthyr"),
            ("GDKing",      "The Elder", "defeated_gdking"),
            ("Bonemass",    "Bonemass",  "defeated_bonemass"),
            ("Dragonqueen", "Moder",     "defeated_dragon"),
            ("GoblinKing",  "Yagluth",   "defeated_goblinking"),
            // Valheim's own order continues: the Queen, Fader, and since 1.0 the Deep North's boss.
            // The run ends at runFinalBossKey (config), Fader by default since 2026-10-06. The Deep North is
            // the epilogue (decision #3, reaffirmed 2026-10-06), reachable only with the key moved past Fader.
            //
            // The Deep North's names were read out of 1.0.16's asset bundles on 2026-10-06, along
            // with the Queen's and Fader's keys (which match). The Frozen King is fought in three
            // forms: FrozenKing (chained) sets defeated_frozenking, FrozenKing_p2 summons the
            // earlier gods, FrozenKing_p3 sets defeated_frozenking_p3 - the key the Deep North's
            // raids stop on. The act ends on the THIRD; the first would end it mid-fight. A
            // Vegvisir pins DN_Bossroom. The self-check's "god" lines confirm all of it per launch.
            ("Mistlands_DvergrBossEntrance1", "The Queen",       "defeated_queen"),
            ("FaderLocation",                 "Fader",           "defeated_fader"),
            ("DN_Bossroom",                   "The Frozen King", "defeated_frozenking_p3"),
        };

        /// <summary>Used when <see cref="IConfiguration.RunFinalBossKey"/> names something that isn't a boss.</summary>
        // Fader since 2026-10-06 (owner): Act VII is the written ending, and Acts VI-VII were voiced the
        // day before. It was Yagluth while five acts were the whole saga.
        private const string DefaultFinalBossKey = "defeated_fader";

        /// <summary>
        /// The boss table's altars and keys, for Zen's powers (the Waystone's altars, MinBosses, the Waystone's
        /// recharge, Packbrother's pack size): one table, so Zen and the saga cannot disagree about which gods exist.
        /// </summary>
        internal static IEnumerable<(string locName, string defeatKey)> BossTable =>
            Bosses.Select(b => (b.locName, b.defeatKey));

        /// <summary>
        /// Boon offered in slot 1 of a fresh run's FIRST offer. Stamina is what an early Valheim
        /// run is actually short of — everything from running away to chopping the opening chain's
        /// trees is gated on it — so the opening pick is steered there rather than left to the rng.
        /// The other two options are random, and the player is free to take one instead.
        ///
        /// Follows the stamina merge: this named "enduring" until alpha34 folded the five stamina
        /// boons into Tireless. A pin naming a boon that no longer exists is not an error — the
        /// engine simply ignores it — so this would have gone on quietly un-steering every opening
        /// offer with nothing to show for it. Worth remembering that the pin fails SILENTLY.
        /// </summary>
        private const string FirstBoonPin = "tireless";

        private const float BossPollIntervalSeconds = 1f;
        private const float AutosaveIntervalSeconds = 5f;
        private const int ConsecutiveFailuresBeforeNotice = 5;

        /// <summary>
        /// How long ZNet must report no world at all before an active run is suspended rather than
        /// merely frozen. Loading screens produce brief gaps that must not tear a live run down; a
        /// genuine trip to the main menu never comes back inside this window.
        /// </summary>
        private const float WorldGoneSuspendSeconds = 5f;

        /// <summary>
        /// How long the world must be CONTINUOUSLY present before the outage clock is cleared.
        /// Without this hysteresis a world identity that flickered once a frame would reset the
        /// clock forever and the run would never suspend — the exact failure suspending exists
        /// to prevent.
        /// </summary>
        private const float WorldPresentResetSeconds = 1f;

        private const string FrozenNotice = "Run paused — world not loaded.";
        private const string RespawnNotice = "Run paused — waiting for respawn.";
        private const string WrongWorldNotice = "Run paused — this is not the world the run started in.";
        private const string AbandonWrongWorldNotice = "Load the run's world to abandon it.";
        private const string MultiplayerNotice = "The saga supports local/hosted worlds only.";
        private const string CorruptSaveNotice =
            "Run save could not be read — file kept as .corrupt; run cannot be resumed.";

        private readonly IGameAPI _game;
        private readonly IConfiguration _cfg;
        private readonly WorldModifiers _worldModifiers = new WorldModifiers();
        private readonly HashSet<string> _loggedFailures = new HashSet<string>();

        /// <summary>
        /// Zen mode, the saga's opposite (docs/superpowers/specs/2026-12-09-zen-mode-design.md). Owned
        /// here because the two write the same world keys and must never share a world: this is the
        /// one place that knows both, ticks Zen before the run, and switches it off before a run starts.
        /// </summary>
        private readonly Zen _zen;

        /// <summary>For the lobby's ZEN page.</summary>
        internal Zen Zen => _zen;

        // --- Boon effect seams, wired to BoonEffects in the constructor below. ---
        internal Action<string> ApplyBoonEffect = _ => { };
        internal Action<string> UnapplyBoonEffect = _ => { };
        internal Action UnapplyAllBoonEffects = () => { };

        private readonly BoonEffects _boonEffects;
        private readonly BossVigor _bossVigor = new BossVigor();

        /// <summary>
        /// PlayerStatType parsed from a StatDelta challenge's Param, cached per param string.
        /// A null value is a REMEMBERED FAILURE: the name doesn't exist in this build's enum, so
        /// the pool needs fixing, and there is nothing to gain from re-parsing it every second for
        /// the rest of the run.
        /// </summary>
        private readonly Dictionary<string, PlayerStatType?> _statTypes = new Dictionary<string, PlayerStatType?>();

        /// <summary>
        /// Stand-in for NaN in the saved baseline list. JsonUtility writes float.NaN as a bare
        /// <c>NaN</c> token, which is not legal JSON and would make the file unreadable to anything
        /// but Unity — including a human repairing it, which is the whole reason a corrupt run save
        /// is quarantined rather than deleted. Every stat these challenges measure counts upward
        /// from zero, so no real baseline is ever negative and the sentinel can't collide.
        /// </summary>
        private const float NoBaselineSentinel = -1f;

        // --- Run state ---
        private HeatModel _heat = new HeatModel();
        private ChallengeEngine _challenges;
        private BoonEngine _boons;
        private Random _rng;
        private int _rngSeed;
        private string _worldId;

        /// <summary>
        /// The boss whose defeat key ends the run, resolved from config once per run
        /// (see <see cref="ResolveFinalBossKey"/>) so a typo can't silently make the run unfinishable.
        /// </summary>
        private string _finalBossKey = DefaultFinalBossKey;

        private bool _active;
        private float _elapsed;
        private float _pollTimer;

        /// <summary>Bitmask of Heightmap.Biome values the player has stood in during THIS run.
        /// Feeds the engine's ExternalFilter so biome-gated quests (ghosts, wolves, fulings…)
        /// are only dealt once the player has actually been where they live. Meadows is seeded
        /// at run start.</summary>
        private int _visitedBiomes;

        /// <summary>
        /// Categories of building piece the player has been seen to have built during THIS run —
        /// the vocabulary of <see cref="ChallengeKind.BuildPiece"/> and
        /// <see cref="ChallengeDefinition.RequiresBuilt"/>. Feeds the questline's build steps and
        /// the ExternalFilter gate, and is persisted with the run.
        ///
        /// LATCHED, never removed from. The scan can only see what is near the player right now,
        /// so a set that could shrink would un-earn a finished step the moment the player left
        /// home, and would make a gated task flicker in and out of the draw pool depending on where
        /// they were standing when a slot refilled. Tearing the piece down again does not undo the
        /// fact that they built it.
        /// </summary>
        private readonly HashSet<string> _builtSeen = new HashSet<string>();

        /// <summary>
        /// The run's stash — things put aside that follow the player between bases and acts. See
        /// <see cref="RunStash"/> for why it is run state rather than a chest in the world.
        /// </summary>
        private readonly RunStash _stash = new RunStash();

        /// <summary>Act I's deer: stars, the Herald, and what a kill draws. See <see cref="DeerHerd"/>.</summary>
        private DeerHerd _deer;
        private HuntersShade _shade;

        /// <summary>
        /// Thjalfi, who raises the Storm-Anvil. Act I only, like the shade - but he stands day and
        /// night, and the altar he leaves behind outlives him.
        /// </summary>
        private Thjalfi _thjalfi;

        /// <summary>
        /// The thane, who teaches the ways. Met in Act I but polled in EVERY act: a way is chosen or
        /// laid down at his graves. Rungs are taught where the god falls since 2026-10-05. See PollThane.
        /// </summary>
        private Thane _thane;

        /// <summary>
        /// Act II's speaker, at the burial chamber's door: wants one rescued light, teaches the
        /// Stormsworn helm. The first speaker on SagaSpeaker. See PollBarrowKeeper.
        /// </summary>
        private BarrowKeeper _keeper;

        /// <summary>Haldor's Act II voice: the couriers' road, for a troll's head. See PollHaldor.</summary>
        private readonly TraderVoice _haldor = HaldorVoice.Create();

        /// <summary>The Bog Witch's Act III voice: preparation, and the Stormward's reforge. See PollWitch.</summary>
        private readonly TraderVoice _witch = BogWitchVoice.Create();

        /// <summary>Act III's speaker at the sunken crypt: teaches the cuirass, then asks to be let go.</summary>
        private DrownedOne _drowned;

        /// <summary>Where the drowned one fell, while his light waits for the dark. Session state.</summary>
        private Vector3? _drownedLightAt;

        /// <summary>Act IV's speaker at the treeline: woken by fire, paid an egg, teaches the greaves.</summary>
        private FrozenOne _frozenOne;

        /// <summary>Hildir's Act IV voice: the cold keeps. Her errand is her own vanilla chest quest.</summary>
        private readonly TraderVoice _hildir = HildirVoice.Create();

        /// <summary>The Howling Cavern chest's world key, read off Hildir's own give entries once she is near.</summary>
        private string _hildirChestKey;
        private bool _hildirChestMissingLogged;

        /// <summary>The Sealed Tower chest's key (Act V), read the same way.</summary>
        private string _hildirTowerKey;
        private bool _hildirTowerMissingLogged;

        /// <summary>Which act's talk Hildir's voice carries now, so it is only re-set on a change.</summary>
        private int _hildirTalkAct = -1;

        /// <summary>Act V's speaker at a plains stone ring: wants to see someone eat from the field.</summary>
        private Harvester _harvester;

        /// <summary>Act VI's speaker at a dvergr site: one light set free, the Borrowed Light taught.</summary>
        private LanternKeeper _lantern;

        /// <summary>Act VII's speaker at the landing: the pyre that makes Last Light.</summary>
        private CharredOne _charred;
        private bool _flametalLogged;

        /// <summary>The real light the Borrowed Light casts while equipped, on the player. See PollBorrowedLight.</summary>
        private GameObject _borrowedGlow;
        private SpiritChase _spirit;
        private StolenLights _lights;
        private TheGatherer _gatherer;
        private TheBreaker _breaker;
        private ForestWatch _forest;
        private FenWatch _fen;

        /// <summary>
        /// Creature names the questline reports that are NOT Valheim prefabs, and which the name
        /// validator must therefore not look up.
        ///
        /// The Herald and the Gatherer. Each is an ordinary prefab wearing a name — a Deer and a
        /// Greydwarf_Elite respectively — so their steps cannot match on the prefab, which any
        /// member of the species would finish. The host matches the one creature by ZDOID and
        /// reports a synthetic name instead when it dies. Looking that name up in ZNetScene would
        /// correctly report that no such creature exists, which is a false alarm every launch.
        ///
        /// ADD TO THIS SET when a named creature is added. The Gatherer was not, and spent its
        /// first three builds being reported as a broken kill quest that in fact worked perfectly —
        /// which is precisely the "validator that cries wolf" failure this whole check exists to
        /// avoid. See <see cref="SagaNames"/> for the full vocabulary of synthetic names.
        /// </summary>
        private static readonly HashSet<string> SyntheticCreatureNames =
            new HashSet<string>
            {
                DeerHerd.HeraldKillName, TheGatherer.KillName, SagaNames.DrownedKill,
                // Reported by us when a deer falls in daylight. No prefab is called this, and the
                // validator would otherwise report the act’s opening step as a dead quest.
                DeerHerd.DayDeerKillName,
            };

        /// <summary>The saga's acts, built once per service. Pure content — see <see cref="Acts"/>.</summary>
        private readonly List<ActDefinition> _acts = Acts();

        /// <summary>The saga's own crafting recipes, present only while a run is live. See <see cref="SagaRecipes"/>.</summary>
        private readonly SagaRecipes _recipes = new SagaRecipes();
        private readonly CraftingSort _craftSort = new CraftingSort();

        /// <summary>The saga's own items — present whenever the mod is, run or no run. See <see cref="SagaItems"/>.</summary>
        private readonly SagaItems _items = new SagaItems();

        /// <summary>What the player dreams while a run is live. See <see cref="SagaDreams"/>.</summary>
        private readonly SagaDreams _dreams = new SagaDreams();

        /// <summary>The game's raids, forced at the saga's beats. See <see cref="SagaRaids"/>.</summary>
        private readonly SagaRaids _raids = new SagaRaids();

        /// <summary>
        /// Index into <see cref="_acts"/>. Not persisted: <see cref="CurrentActIndex"/> derives it
        /// from the world's defeated bosses, and this only caches that between polls so
        /// <see cref="RefreshAct"/> can tell a transition from a no-op.
        /// </summary>
        private int _actIndex;

        /// <summary>
        /// Reused across polls: <see cref="Piece.GetAllPiecesInRadius"/> fills a caller-owned list,
        /// and this runs once a second for the life of a run.
        /// </summary>
        private readonly List<Piece> _pieceBuffer = new List<Piece>();

        private float _saveTimer;
        private float _noArmorSeconds;
        private bool _frozen;

        /// <summary>
        /// Seconds ZNet has reported NO world under an active run. Cleared only after the world
        /// has been continuously present for <see cref="WorldPresentResetSeconds"/>, so it measures
        /// one real outage rather than the gaps between flickers — see
        /// <see cref="WorldGoneSuspendSeconds"/>.
        /// </summary>
        private float _worldGoneSeconds;

        /// <summary>Seconds the world has been continuously present; drives the hysteresis on <see cref="_worldGoneSeconds"/>.</summary>
        private float _worldPresentSeconds;

        /// <summary>
        /// Set on every playable tick, cleared by the one save taken when the world goes away.
        /// While set, that save is retried on each outage tick — a single attempt could silently
        /// no-op (no player profile on that exact frame) and lose everything played since the last
        /// autosave.
        /// </summary>
        private bool _outageSaveOwed;

        /// <summary>
        /// Character the current run belongs to, captured when the run starts or resumes. Used for
        /// the suspend log line: <see cref="CharacterName"/> at suspend time may already be a
        /// DIFFERENT character (that is precisely the case suspending exists to handle).
        /// </summary>
        private string _runCharacter;

        /// <summary>
        /// Player.m_localPlayer as of the last tick. Death recreates the Player component with
        /// fresh fields, silently wiping fleet's speed boost and sharp's item snapshots even
        /// though the boon is still held — a reference change here (while active) is a respawn,
        /// and triggers a re-apply of every held passive against the new player.
        /// </summary>
        private Player _trackedPlayer;

        /// <summary>The homestead's answer to splits — see <see cref="HearthRecords"/>.</summary>
        private readonly HearthRecords _records = new HearthRecords();

        /// <summary>
        /// One line per main-quest step finished, in order, for the BOOK page.
        /// </summary>
        /// <remarks>
        /// Written here rather than read back off the tracks because the tracks cannot answer it:
        /// they are re-seated when an act flips, so Act I's chain has gone by the time Act II
        /// starts. A saga that can only show you the act you are standing in is a quest list; one
        /// that keeps the whole run is a book, which is what was asked for.
        /// </remarks>
        /// <summary>
        /// How many times the Stormward has discharged this run, and the stamp that proves the last
        /// one. Persisted: measures keep their maximum, so a counter that restarted at zero on
        /// resume would stall a half-finished step until the player beat the old total in one sitting.
        /// </summary>
        private int _stormwardAnswers;
        private float _stormwardLastAttack;
        private bool _stormwardSeen;

        /// <summary>How many things Thor's bow has brought down this run. Persisted; see BowKillsStat.</summary>
        private int _thorsBowKills;

        /// <summary>Debounce on saving the two saga counters, which can both tick several times a second.</summary>
        private float _counterSaveAt;

        /// <summary>The shade's return visits already heard, by id. Persisted.</summary>
        private readonly HashSet<string> _shadeRemarksSaid = new HashSet<string>();

        /// <summary>The remark currently owed, or null. Announced once when it becomes owed.</summary>
        private string _shadeRemarkOwed;

        /// <summary>
        /// Which step each of the shade's return visits waits on.
        /// </summary>
        /// <remarks>
        /// A table rather than two if-statements, because the next one is a row. Order is the order
        /// they are checked in, so a player who somehow finishes both before going home hears the
        /// earlier beat first - which is the order they happened in.
        /// </remarks>
        private static readonly (string id, string stepId)[] ShadeRemarks =
        {
            (HuntersShade.RemarkBreaker, SagaNames.BreakerStepId),
            (HuntersShade.RemarkEikthyr, "mq-eikthyr"),
        };

        private readonly List<string> _chronicle = new List<string>();

        private readonly List<string> _splitLabels = new List<string>();
        private readonly List<float> _splitTimes = new List<float>();

        /// <summary>Ids of the NoArmorMinutes challenges currently active, so a newly drawn one starts from zero.</summary>
        private readonly HashSet<string> _noArmorChallengeIds = new HashSet<string>();

        /// <summary>Boss keys that must not produce a split: already true when the run began, or already recorded.</summary>
        private readonly HashSet<string> _accountedBossKeys = new HashSet<string>();

        private bool _resumeAttempted;
        private RunSaveState _pendingResume;

        /// <summary>
        /// What the last look at the disk found, in one sentence, for the lobby and the log.
        /// </summary>
        /// <remarks>
        /// Resuming is AUTOMATIC and silent, which is the right behaviour and was also the reason a
        /// failure to resume had no symptom: the lobby offered "Begin the saga" whether a run was
        /// waiting, missing, or belonged to somebody else. Run state is keyed by CHARACTER and then
        /// matched on world, so the two ways to miss it are ordinary mistakes - a different
        /// character, or the same character in a different world - and neither said anything.
        /// </remarks>
        private string _savedRunSummary;

        /// <summary>One sentence on the saved run for the current character; null before any look.</summary>
        internal string SavedRunSummary => _savedRunSummary;
        private bool _restorePending;

        /// <summary>
        /// World + character seen on the previous inactive tick. A change in either re-arms the
        /// one-shot resume: <see cref="_resumeAttempted"/> used to latch for the whole process, so
        /// once a character switch had consumed it, going back to the run's own character and world
        /// never looked at the disk again.
        /// </summary>
        private string _idleWorld;
        private string _idleCharacter;

        /// <summary>
        /// World the deferred restore belongs to. World modifiers are global keys saved WITH the
        /// world, so a restore owed to world A must never be flushed into world B — the retry in
        /// <see cref="TickInner"/> waits for this world to come back. Survives <see cref="EndRun"/>
        /// (which clears <see cref="_worldId"/>) precisely because the debt outlives the run.
        /// Null means "unknown world" (legacy state), which is allowed to restore anywhere.
        /// </summary>
        private string _restoreWorldId;

        private int _consecutiveTickFailures;

        /// <summary>Score of the most recently finished run; surfaced by the HUD until dismissed.</summary>
        internal float LastScore;

        /// <summary>Transient notice for the HUD. Null when there is nothing to say.</summary>
        internal string HudNotice;

        public RunService(IGameAPI game, IConfiguration cfg)
        {
            _game = game;
            _cfg = cfg;
            BoonKeys.UseLayout(_cfg?.RunKeyLayout);

            // _boons doesn't exist yet at construction time — captured by reference, resolved
            // lazily whenever BoonEffects actually needs the held set.
            _boonEffects = new BoonEffects(
                () => _boons?.Held, UndefeatedBossLocations, DefeatedBossCount, LoanSkill, GrantItem,
                lightningFx: _items.Lightning,
                // Master's Minute. A world key, so it is written where the run's other world keys
                // are, and its original is saved and restored with theirs.
                setFreeBuild: on => _worldModifiers.SetFlag(GlobalKeys.NoBuildCost, on),
                // Elemental Arrows. SagaItems holds the element beside the bow's numbers; the run
                // saves it the moment it changes, because a quit straight after the key press
                // would otherwise resume the bow on whatever the last autosave caught.
                stepBowElement: StepBowElement,
                resetBowElement: () => _items.SetThorsBowElement(ICanShowYouTheWorld.RunMode.BowElement.Lightning));
            // Thor's bow is a weapon the damage boons multiply: its element and tempering are written through their
            // originals, or their next refresh writes the old element back (the final review, 2026-10-08).
            _items.RebaseWeapon = _boonEffects.RebaseWeapon;
            ApplyBoonEffect = _boonEffects.Apply;
            UnapplyBoonEffect = _boonEffects.Unapply;
            UnapplyAllBoonEffects = _boonEffects.UnapplyAll;

            // Subscribed for the lifetime of the service; the handler no-ops while inactive.
            GameEvents.OnCharacterDied += OnCharacterDied;

            // Zen's powers borrow the lightning effect the run wires into its own BoonEffects, and the run's
            // StartRun pair that forces the legacy GM toggles off: Zen begins as fair as a saga does.
            _zen = new Zen(cfg, RunHoldsThisWorld, ReassertRunWorldModifiers,
                lightningFx: _items.Lightning,
                forceGmOff: () =>
                {
                    ForceLegacyCheatsOff();
                    ForceGodModeOff();
                });
        }

        /// <summary>
        /// True while a run is live, or still owes the loaded world its restore. Zen may not hold a
        /// world in either case: the run's originals and Zen's would be two records of one value.
        /// A debt with no recorded world may be flushed anywhere, so it counts as this one.
        /// </summary>
        private bool RunHoldsThisWorld()
        {
            if (_active) return true;
            if (!_restorePending) return false;
            return _restoreWorldId == null || _restoreWorldId == WorldIdentifier();
        }

        /// <summary>
        /// Writes the live run's world keys again from its own originals and config. Only for Zen's
        /// defensive switch-off, which restores keys the two share (the stamina rates) to the values
        /// Zen found, and would otherwise leave a live run without its baseline.
        /// </summary>
        private void ReassertRunWorldModifiers()
        {
            if (!_active) return;
            _worldModifiers.ApplyBaseline(_cfg);
            RefreshRateBoons();
            OnHeatChanged();
        }

        // --- IRunService ---

        public bool IsRunActive => _active;

        /// <summary>
        /// The GM keys are dead (Cheat.cs's gate): while a run is live, as always, and while the loaded world is in Zen,
        /// whose powers are pressed with the saga's keys, several of which the GM mod binds outside a run (Keypad 7 and 9,
        /// Up). A saga-only build registers no GM keys, so this changes nothing there.
        /// </summary>
        public bool GmKeysGated => _active || (_zen != null && _zen.IsOn);

        /// <summary>Exposed for the HUD, which must hide reroll controls while frozen (see RunWindow).</summary>
        internal bool IsFrozen => _frozen;

        /// <summary>
        /// True when a saved run for THIS character has been read from disk but cannot be resumed
        /// right now — almost always because it belongs to another world. The lobby offers to
        /// discard it (see <see cref="DiscardPendingRun"/>), which is the only way out when that
        /// world is gone for good.
        /// </summary>
        internal bool HasPendingResume => _pendingResume != null;

        /// <summary>Human-readable world name the parked run belongs to, or null when nothing is parked.</summary>
        internal string PendingResumeWorldName =>
            _pendingResume == null ? null : ReadableWorldName(_pendingResume.worldId);

        public float ElapsedSeconds => _active ? _elapsed : 0f;
        public float Heat => _active ? _heat.Heat : 0f;
        public ChallengeEngine Challenges => _active ? _challenges : null;
        public BoonEngine Boons => _active ? _boons : null;

        /// <summary>
        /// True when the sky is awake: rain, or a storm. The game's own test, which is what Thjalfi
        /// stands in - see <see cref="Thjalfi"/> for why the pair of him and the shade are gated on
        /// weather and dark respectively.
        /// </summary>
        private static bool IsRaining
        {
            get
            {
                try
                {
                    // Static, despite reading world state - the game keeps the answer in a static
                    // field that FixedUpdate refreshes. Still guarded on the instance, because it is
                    // that instance's update which puts a value there at all.
                    return EnvMan.instance != null && EnvMan.IsWet();
                }
                catch { return false; }
            }
        }

        /// <summary>
        /// A finished sentence pointing at whatever the questline currently wants found, or null
        /// when it wants nothing findable. The HUD prints it verbatim under the strip.
        ///
        /// Two things qualify. The Herald — a named creature somewhere in a 250m radius with no
        /// direction is a search rather than a hunt. And the biome an act opens on: "Reach the
        /// Black Forest" was the last step in the saga that told you WHAT to find and nothing
        /// about WHERE, which on a world where the forest happens to lie behind you is a step
        /// that gets solved by walking in circles.
        ///
        /// The Herald wins when both apply: it moves, it expires with the act, and it is the
        /// only one of the two you can lose.
        /// </summary>
        public string QuestBearing
        {
            get
            {
                if (!_active) return null;

                var player = Player.m_localPlayer;
                if (player == null) return null;

                // A WARNING, not a bearing, and the difference is the whole of this ordering.
                //
                // It used to return outright, above everything. That was right while the only other
                // candidate was a biome direction, and wrong the moment a second track could want a
                // PLACE: the tracks advance in parallel, so the hunt can be waiting for night while
                // the craft track is a walk to the coast, and the strip has exactly one line to say
                // it in. The owner hit it head-on - standing on "the one who waits" and reading
                // "wait for dark", which belonged to a step on another track entirely ("no two hints
                // can be active at the same time").
                //
                // So it now brackets the dark-gated bearings instead of pre-empting all of them:
                //
                //   ABOVE the spirit, the Herald and the light race, because those three point at
                //   the dark-gated things THEMSELVES. In daylight the spirit is not standing and
                //   SpiritChase.Bearing still answers from its last known target - a confident
                //   direction to nothing, which is worse than a warning.
                //
                //   BELOW Thjalfi and the shade, who are walks rather than hunts. Whatever the sky
                //   is doing, the player can be closing that distance while they wait for the dark,
                //   and a bearing to work that CAN be done outranks a notice about work that cannot.
                //
                // It still beats the biome bearing, which is the fallback and never urgent.
                bool waitingForDark = ActIsMeadows && DarkStepWanted && !IsNight;

                if (!waitingForDark)
                {
                    if (_spirit != null && ActIsMeadows && (SpiritWanted || _strayOut))
                    {
                        string rumour = _spirit.Bearing(player);
                        if (!string.IsNullOrEmpty(rumour)) return rumour;
                    }

                    if (_deer != null && ActIsMeadows && HeraldWanted)
                    {
                        string herald = _deer.HeraldBearing(player);
                        if (!string.IsNullOrEmpty(herald)) return $"The Herald\u2019s tracks lead {herald}";
                    }

                    // The light race with nothing burning: point at the herd, because a light only
                    // rises where a deer falls. Strays and the Herald outrank this above; a burning
                    // light needs no bearing, the player can see it.
                    if (_deer != null && ActIsMeadows && LightRaceWanted && IsNight && (_lights == null || _lights.Burning == 0))
                    {
                        string herd = _deer.HerdBearing(player);
                        return herd != null
                            ? $"No light burns. The herd is {herd}."
                            : "No light burns, and no deer near. They graze the open meadows; walk.";
                    }
                }

                // The shade only while it is to be FOUND: once spoken to, the player knows where it
                // stands, and the strip goes back to pointing at things that move.
                // Thjalfi first: he is the only quest-giver in the act who is a WALK rather than a
                // wait, and a bearing is the whole of how he is found.
                if (_thjalfi != null && ActIsMeadows && _challenges != null &&
                    StepPredicates.Thjalfi(_challenges.Tracks))
                {
                    string waiting = _thjalfi.Bearing(
                        player, IsRaining || !StepPredicates.ThjalfiFind(_challenges.Tracks));
                    if (!string.IsNullOrEmpty(waiting)) return waiting;
                }

                // The thane: a walk, like Thjalfi, so below the dark bracket and the light race and
                // after Thjalfi (whose track the act's craft hangs on). Live while his step is, and
                // again - in any act - while a rung is due, which is the only reason to walk back.
                //
                // At night the step says why he is not there, because an unmet speaker with no line
                // reads as a missing one. A DUE rung at night says nothing and lets the strip point
                // at the biome instead: in Act III that bearing is the act's own work, and the HUD's
                // way block already says a skill awaits at the graves.
                if (_thane != null && _challenges != null)
                {
                    bool toFind = StepPredicates.Thane(_challenges.Tracks);
                    bool toLearn = !toFind && _classId != null && ClassDue().Any();
                    if (toFind || (toLearn && !IsNight))
                    {
                        string graves = _thane.Bearing(player, !IsNight, toLearn);
                        if (!string.IsNullOrEmpty(graves)) return graves;
                    }
                }

                // The charred one while he is to be found or his pyre is live.
                if (_charred != null && _challenges != null &&
                    (StepPredicates.CharredFind(_challenges.Tracks) || StepPredicates.StepLive(_challenges.Tracks, "as-lastlight")))
                {
                    string pyre = _charred.Bearing(player, "Someone waits at the landing");
                    if (!string.IsNullOrEmpty(pyre)) return pyre;
                }

                // The lantern-keeper while he is to be found or paid.
                if (_lantern != null && _challenges != null && StepPredicates.Lantern(_challenges.Tracks))
                {
                    string site = _lantern.Bearing(player, "A dvergr waits with a lantern");
                    if (!string.IsNullOrEmpty(site)) return site;
                }

                // The harvester while he is to be found or fed.
                if (_harvester != null && _challenges != null && StepPredicates.Harvester(_challenges.Tracks))
                {
                    string ring = _harvester.Bearing(player, "Someone waits by the standing stones");
                    if (!string.IsNullOrEmpty(ring)) return ring;
                }

                // The frozen one while he is to be woken or paid.
                if (_frozenOne != null && _challenges != null && StepPredicates.Frozen(_challenges.Tracks))
                {
                    string ice = _frozenOne.Bearing(player, "Someone stands in the ice at the treeline");
                    if (!string.IsNullOrEmpty(ice)) return ice;
                }

                // The drowned one while he is to be found or let go.
                if (_drowned != null && _challenges != null && ActIsSwamp &&
                    (StepPredicates.DrownedFind(_challenges.Tracks) || StepPredicates.DrownedLetGo(_challenges.Tracks)))
                {
                    string crypt = _drowned.Bearing(player, "Someone waits at the sunken crypt");
                    if (!string.IsNullOrEmpty(crypt)) return crypt;
                }

                // The barrow-keeper while one of his steps is live: a walk to a door, like the thane.
                if (_keeper != null && _challenges != null && StepPredicates.Keeper(_challenges.Tracks))
                {
                    string door = _keeper.Bearing(player, "Someone waits at the burial chambers");
                    if (!string.IsNullOrEmpty(door)) return door;
                }

                if (_shade != null && ActIsMeadows && _challenges != null && StepPredicates.ShadeFind(_challenges.Tracks))
                {
                    string shade = _shade.Bearing(player, IsNight);
                    if (!string.IsNullOrEmpty(shade)) return shade;
                }

                return BiomeBearing(player);
            }
        }

        /// <summary>
        /// The one thing the strip says that is not a direction: a step in play can only be
        /// finished in the dark, and the sun is up.
        /// </summary>
        /// <remarks>
        /// SEPARATE from <see cref="QuestBearing"/> on purpose, and the reason is worth keeping.
        ///
        /// It used to be the first branch of the bearing cascade, returning outright. That made it
        /// compete for a line it was never the best use of: the questline runs THREE tracks at once,
        /// so the hunt can be waiting for night while the craft track is a walk to the coast, and
        /// the player standing on "the one who waits" read "wait for dark" - a true sentence about
        /// a step on another track entirely (owner: "no two hints can be active at the same time").
        ///
        /// The fix is not to pick a winner. Both are true, and they are different KINDS of thing:
        /// one is somewhere to go, the other is something to wait for, and a player can do the
        /// first while the second is pending. So the HUD draws both, the bearing bright and first
        /// because it is actionable, the notice small and muted beneath it. Two lines of six words
        /// is not the crowding that took the spoken hints away; that was large centre text
        /// interrupting the game, and this is a standing line you glance at.
        ///
        /// It stays out of the cascade in the other direction too: <see cref="QuestBearing"/> now
        /// suppresses the spirit, Herald and herd bearings while this is true, because those three
        /// point at the dark-gated things THEMSELVES and in daylight they answer from a last known
        /// position - a confident direction to nothing, which is worse than a warning.
        /// </remarks>
        public string QuestNotice
        {
            get
            {
                if (!_active) return null;
                if (Player.m_localPlayer == null) return null;

                return ActIsMeadows && DarkStepWanted && !IsNight
                    ? "Nothing you seek walks in the light. Wait for dark."
                    : null;
            }
        }

        /// <summary>
        /// Every saga recipe with live counts, rebuilt at most a few times a second.
        /// </summary>
        /// <remarks>
        /// CACHED, and not as an optimisation for its own sake: OnGUI runs more than once per frame -
        /// a Layout pass and a Repaint pass at minimum - so a property the window reads while drawing
        /// is called several times per frame, and this one walks the anvil's conversions and counts
        /// the pack for each ingredient. The window must also see the SAME list in both passes, or
        /// IMGUI's layout and repaint disagree about how many controls exist, which throws.
        /// </remarks>
        public System.Collections.Generic.IReadOnlyList<SagaRecipeCard> Recipes
        {
            get
            {
                if (!_active || _items == null) return EmptyRecipes;

                if (_recipeCards != null && Time.time - _recipeCardsAt < RecipeCacheSeconds)
                    return _recipeCards;

                _recipeCardsAt = Time.time;
                _recipeCards = _items.DescribeRecipes(
                    id => _challenges != null && StepPredicates.StepDone(_challenges.Tracks, id),
                    _classId,
                    _recipes.IsTaught,
                    // An anvil shape's step has opened: live now, or done in this act or an earlier one.
                    id => _challenges != null && (StepPredicates.StepLive(_challenges.Tracks, id) || RecipeStepDone(id)));

                return _recipeCards;
            }
        }

        private static readonly List<SagaRecipeCard> EmptyRecipes = new List<SagaRecipeCard>();
        private List<SagaRecipeCard> _recipeCards;
        private float _recipeCardsAt = float.NegativeInfinity;
        private const float RecipeCacheSeconds = 0.4f;

        /// <summary>Whether the world is in night. Static on EnvMan; false when it is not loaded.</summary>
        private static bool IsNight
        {
            get
            {
                try { return EnvMan.IsNight(); }
                catch { return false; }
            }
        }

        /// <summary>
        /// Act I's opening mystery: a light that knows where Eikthyr is.
        ///
        /// Ticked only while its step is the one in play, so nothing drifts about the meadows
        /// before the saga has asked for it or after it has been found.
        /// </summary>
        /// <summary>When the next stray light may kindle, and whether one is out. See PollStrays.</summary>
        private float _strayReadyAt;
        private bool _strayOut;

        /// <summary>
        /// Strays: while the race step is live, at night, another free light occasionally kindles
        /// out in the dark — same rumour, same bar, same touch as the opening chase, and taking
        /// one COUNTS TOWARD THE RACE. The step can be fed two ways: rip lights from the forest
        /// at a carcass, or find the rare ones still loose in the night.
        ///
        /// It reuses the chase machinery by re-arming it once the scripted chase is done — the
        /// opening stays singular ("the one the forest never found"), and the strays are the ones
        /// the forest has not caught YET. It also gives the forfeit a mercy: a player losing the
        /// carcass races can still make the count by wandering and finding.
        /// </summary>
        private void PollStrays()
        {
            if (_spirit == null || !ActIsMeadows || _challenges == null) return;
            if (SpiritWanted) return;               // The scripted chase owns the machinery first.

            bool raceWanted = _challenges.Tracks.Any(t =>
                t.Current != null && !t.Blocked &&
                t.Current.Def.Kind == ChallengeKind.PlayerEvent &&
                t.Current.Def.Param == StolenLights.TakenEvent);

            if (!raceWanted || !IsNight)
            {
                // A stray that outlives its welcome (dawn, step done) is quietly forgotten; the
                // next one re-arms fresh. Nothing here should nag outside its moment.
                if (_strayOut) { _spirit.Rearm(); _strayOut = false; }
                return;
            }

            var player = Player.m_localPlayer;
            if (player == null) return;

            try
            {
                if (!_strayOut)
                {
                    if (Time.time < _strayReadyAt) return;

                    _spirit.Rearm();
                    _strayOut = true;
                    Message("Somewhere out in the dark, a stray light kindles.");
                    return;
                }

                if (_spirit.Tick(player))
                {
                    _strayOut = false;
                    _strayReadyAt = Time.time + Mathf.Max(60f, _cfg.RunStrayLightMinutes * 60f);

                    // A found stray IS a light taken back — the race counts it, and so must the
                    // scoreboard, or the two numbers the player sees disagree.
                    _lights?.CreditTaken();
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, StolenLights.TakenEvent);
                    GrantRescuedLight(1);
                    Message(_lights != null
                        ? $"A stray light, safe. The forest never had it. (you {_lights.Taken} — forest {_lights.Lost})"
                        : "A stray light, safe. The forest never had it.");
                }
            }
            catch (Exception ex) { LogOnce("stray-lights", ex); }
        }

        private void PollSpirit()
        {
            if (_spirit == null || !ActIsMeadows || _challenges == null) return;

            if (!SpiritWanted) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            // The act's one rule, kept by the thing that taught it: the light neither spawns nor
            // can be touched by day. Without this the bar was hidden but the chase quietly
            // completable in sunlight, which is the same lie one layer deeper.
            if (!IsNight) return;

            try
            {
                bool wasVisible = _spirit.Spawned;

                if (_spirit.Tick(player))
                {
                    // The act's opening mystery resolves — worth a story beat, not a status line.
                    // It also TEACHES the race that follows, at the moment the player is most
                    // ready to hear it: they just learned lights exist by finding one.
                    Announce("The pale light goes out.");
                    TrySpawnRaven("spirit",
                        "So you found one still burning. There were more, once. " +
                        "Watch what the forest does with the rest.");
                    Message("It was one of the herd's \u2014 the one the forest never found.");
                    Message("The deer give up their light when they fall, and the forest is always collecting. Hunt after dark, and take back what you can.");
                }

                // Said the moment it exists, so nobody walks into it unaware. It is placed at the
                // edge of vision at night, which is atmospheric right up until you finish the step
                // without ever noticing what you were walking toward.
                if (!wasVisible && _spirit.Spawned)
                    Announce("A pale light kindles ahead.");

                if (_spirit.Found)
                    _challenges.ReportMeasure(ChallengeKind.PlayerState, SpiritChase.FoundMeasure, 1f);
            }
            catch (Exception ex) { LogOnce("spirit-chase", ex); }
        }

        /// <summary>
        /// True while a step that only the DARK can finish is in play — the pale light, the night
        /// hunt, the Herald.
        ///
        /// A player has no way to know a step is night-gated by reading it, and a hunt that
        /// silently refuses to count is indistinguishable from a broken one. So the strip says so
        /// outright and the whispers say it in the act's own voice.
        /// </summary>
        private bool DarkStepWanted =>
            _challenges != null && StepPredicates.DarkStep(_challenges.Tracks);

        /// <summary>
        /// Steps whose reward has been forfeited. Completing one still ADVANCES the track — a
        /// blocked track is the worst thing this design can do, and losing a race should cost the
        /// prize, not the campaign.
        /// </summary>
        private readonly HashSet<string> _forfeited = new HashSet<string>();

        /// <summary>Whether the Gatherer's coming has been announced this appearance of its step.</summary>
        private bool _gathererForetold;

        /// <summary>
        /// Ends the light race badly, if the forest has taken enough.
        ///
        /// The hunt completes anyway and pays NOTHING. What is lost is deer trophies — Eikthyr's
        /// summoning items — so the run is not stuck, it is just doing the rest the hard way. That
        /// is the whole shape of a good failure here: expensive, visible, and survivable (owner:
        /// "just the step then, not the whole run. Maybe you just wont get the reward").
        /// </summary>
        private void PollLightForfeit()
        {
            if (_lights == null || _challenges == null || !ActIsMeadows) return;
            if (_lights.Lost < Mathf.Max(1, _cfg.RunLightForfeitLost)) return;

            var step = _challenges.Tracks
                .Select(t => t.Current)
                .FirstOrDefault(c => c != null &&
                                     c.Def.Kind == ChallengeKind.PlayerEvent &&
                                     c.Def.Param == StolenLights.TakenEvent);

            if (step == null || _forfeited.Contains(step.Def.Id)) return;

            _forfeited.Add(step.Def.Id);

            Announce("The forest took more than you did.");
            Message("The lights are gone, and the trophies with them. Hunt your own.");

            // Advance by reporting the remainder. The completion path is the ordinary one, so
            // nothing downstream needs to know this was a loss — except the reward grant, which
            // checks the forfeit set.
            int remaining = Mathf.CeilToInt(step.Def.Target - step.Progress);
            for (int i = 0; i < remaining; i++)
                _challenges.ReportEvent(ChallengeKind.PlayerEvent, StolenLights.TakenEvent);
        }

        private bool _raceMusicPlayed;

        /// <summary>
        /// Fires the race's music cue through the game's own trigger-music path.
        ///
        /// The name is ASSET DATA (the music table is configured in Unity, invisible to this
        /// assembly), so run-start validation logs whether it resolves — see the probe beside the
        /// fish and spirit checks. TriggerMusic is fire-and-forget: a wrong name plays nothing and
        /// throws nothing, which without the probe would be indistinguishable from working.
        /// </summary>
        private void PlayRaceMusic()
        {
            string cue = _cfg.RunLightMusic;
            if (string.IsNullOrEmpty(cue)) return;

            try { MusicMan.instance?.TriggerMusic(cue); }
            catch (Exception ex) { LogOnce("race-music", ex); }
        }

        /// <summary>
        /// Hands the music back to the game.
        ///
        /// The old comment here said "trigger music ends on its own, which is why there is no stop
        /// call". It does not. MusicMan.HandleTriggerMusic latches: TriggerMusic sets
        /// m_triggerMusic, the next update moves it to m_triggeredMusic, and from then on the
        /// handler returns true — claiming the music slot — for as long as the same track is
        /// current. Boss cues loop, so the drums simply never stopped (owner: "the music should
        /// stop in act2 once we're done with the couriers").
        ///
        /// Clearing both fields drops the claim. That alone was NOT ENOUGH, and alpha82 shipped
        /// with the drums still playing (owner: "the music didnt stop after finding the last
        /// courier"). Releasing the slot only stops MusicMan CLAIMING the track; it never tells
        /// the player to stop one. UpdateCurrentMusic fades out on `m_queuedMusic != null ||
        /// m_stopMusic`, and with neither set a cue whose NamedMusic.m_loop is true — every boss
        /// cue — simply keeps looping on the AudioSource forever.
        ///
        /// So the claim is dropped AND the game's own StopMusic() is called, which is the private
        /// one-liner (m_queuedMusic = null; m_stopMusic = true) that the game itself uses in nine
        /// places, Reset() included, whenever it means it. Every name here was read out of this
        /// build's IL rather than remembered, which is the only way a private-member reflection is
        /// allowed to be load-bearing in this mode.
        /// </summary>
        private void StopRaceMusic()
        {
            try
            {
                var mm = MusicMan.instance;
                if (mm == null) return;

                const System.Reflection.BindingFlags Private =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                typeof(MusicMan).GetField("m_triggerMusic", Private)?.SetValue(mm, null);
                typeof(MusicMan).GetField("m_triggeredMusic", Private)?.SetValue(mm, null);

                // The half that actually silences it. Null-conditional on purpose: if a future
                // build renames this, the claim-drop above still runs and the failure is a track
                // that outstays its welcome, not an exception in the middle of a run.
                typeof(MusicMan).GetMethod("StopMusic", Private)?.Invoke(mm, null);
            }
            catch (Exception ex) { LogOnce("race-music-stop", ex); }
        }

        /// <summary>
        /// What the race made of the Gatherer, in one line at its arrival. Each band is a real
        /// difficulty tier — +15% health per light the forest took — so the words and the fight
        /// describe the same creature.
        /// </summary>
        private static string GathererArrivalLine(int fed)
        {
            if (fed <= 0)
                return $"{TheGatherer.Name} comes lean and furious. You left it nothing.";
            if (fed <= 2)
                return $"{TheGatherer.Name} has fed a little \u2014 {fed} light{(fed == 1 ? "" : "s")} you let go. It is stronger for them.";
            if (fed <= 4)
                return $"{TheGatherer.Name} comes swollen with stolen light \u2014 {fed} of them. This will be a hard fight.";
            return $"{TheGatherer.Name} is glutted on {fed} lights. It can barely fit between the trees. Beware.";
        }

        /// <summary>
        /// Sends the Gatherer in once its step is in play.
        ///
        /// Unlike the Herald there is no bearing and no search: it spawns beside the player, which
        /// also means it can never be placed somewhere unloaded — the bug that made the Herald
        /// unfindable for two versions.
        /// </summary>
        /// <summary>
        /// Act I's troll step. Four places ask about it now: the spawner, the death hook, the clock
        /// and the shield's recipe gate — so the id lives in SagaNames with the rest of them.
        /// </summary>
        private const string BreakerStepId = SagaNames.BreakerStepId;

        private bool _breakerForetold;

        /// <summary>
        /// Brings the Breaker through, once, at night, while its step is the one in play.
        ///
        /// Foretold the moment the step opens even in daylight, for the Gatherer's reason: a named
        /// thing arriving unannounced reads as a random spawn rather than as an event. Arriving at
        /// night only, because a troll walking out of the trees is a different thing in the dark.
        /// </summary>
        /// <summary>
        /// When the Gatherer may come through, or negative infinity before the forest has moved.
        /// </summary>
        /// <remarks>
        /// See PollGatherer: the raid and the arrival were simultaneous and the arrival was lost in
        /// it. Session state on purpose - a reload between the two costs the player nothing but a
        /// repeat of the announcement on the next night.
        /// </remarks>
        private float _gathererDueAt = float.NegativeInfinity;

        /// <summary>
        /// How long the forest gets to itself before its oldest splinter arrives. Long enough for
        /// the player to be committed to the fight, short enough that it is plainly the same event.
        /// </summary>
        private const float GathererDelayAfterRaidSeconds = 45f;

        private void PollBreaker()
        {
            if (_breaker == null || !ActIsMeadows || _challenges == null) return;

            bool wanted = _challenges.Tracks.Any(t =>
                t.Current != null && !t.Blocked && t.Current.Def.Id == BreakerStepId);

            if (!wanted) { _breakerForetold = false; return; }

            if (!_breakerForetold)
            {
                _breakerForetold = true;
                Announce("Something came out of the forest, and it is not collecting.");
                Message("That one was never fed. It stopped carrying light a long time ago, and " +
                        "started breaking it.");
            }

            var player = Player.m_localPlayer;
            if (player == null || !IsNight) return;

            try
            {
                // The claimed bed, which is what Homeward already treats as home and what the
                // questline made them build. Null when there is none, and then the troll comes for
                // the player as it always did.
                Vector3? home = null;
                var profile = Game.instance?.GetPlayerProfile();
                if (profile != null && profile.HaveCustomSpawnPoint()) home = profile.GetCustomSpawnPoint();

                if (_breaker.TryArrive(player, home))
                {
                    Announce($"{TheBreaker.Name} is here.");

                    if (_breaker.CameOutAtHome)
                        Message("It came out by the house. Trolls do not go around things.");

                    // The allies of convenience, said plainly so the player does not read it as a
                    // bug when the forest stops chasing them. They are not helping; there is simply
                    // something here they hate more, and they will remember the player afterwards.
                    Message("The forest turns on it. They are not helping you \u2014 there is just " +
                            "something here they hate more. Stay clear of both.");
                }
            }
            catch (Exception ex) { LogOnce("breaker", ex); }
        }

        private void PollGatherer()
        {
            if (_gatherer == null || !ActIsMeadows || _challenges == null) return;

            bool wanted = _challenges.Tracks.Any(t =>
                t.Current != null && !t.Blocked &&
                t.Current.Def.Kind == ChallengeKind.KillPrefab &&
                t.Current.Def.Param == TheGatherer.KillName);

            if (!wanted) { _gathererForetold = false; _gathererDueAt = float.NegativeInfinity; return; }

            // Foretold ONCE, the moment its step opens — even by day, when it will not come yet.
            // The Herald's fall and the arrival can be hours apart, and a named enemy nobody has
            // heard of arriving unannounced reads as a random spawn rather than a reckoning
            // (owner: "there was no intro message for the harvester").
            if (!_gathererForetold)
            {
                _gathererForetold = true;
                _gathererDueAt = float.NegativeInfinity;
                Announce($"{TheGatherer.Name} knows what you have taken.");
                Message("It gathers only in the dark. Be ready when night falls.");
            }

            var player = Player.m_localPlayer;
            if (player == null) return;

            // It comes through the trees, never over the sea (2026-10-08; the owner, chased "into the deep ocean":
            // "maybe not ideal"). Aboard a ship at sea it turns back if it is out, and neither it nor its raid
            // comes until you are ashore. Swimming is not escaping: only a ship takes you out of its reach.
            var ship = Ship.GetLocalShip();
            if (ship != null && SeaWatch.OverOpenWater(ship.transform.position))
            {
                if (_gatherer.Alive && _gatherer.SendBack())
                {
                    Announce($"{TheGatherer.Name} will not follow you onto the sea.");
                    Message("It will be waiting.");
                }
                return;
            }

            // The Gatherer keeps the act's rule too: it has been following the hunt, and the hunt
            // happens in the dark. Arriving at noon would also squander the arrival — a heavy
            // shape coming through the trees is a different event at night.
            if (!IsNight) return;

            // The raid FIRST, and the Gatherer a while after it.
            //
            // Both used to land on the same tick, and the oldest splinter walked in wearing the same
            // shape as thirty of its children (owner: "I almost didnt see the gatherer in the huge
            // battle. Maybe he spawns too soon? Delay him a bit?"). The forest arriving first gives
            // the fight a shape it did not have: the raid is the weather, and the thing the raid was
            // announcing comes through it once the player already has their hands full.
            //
            // The delay is session state, not run state. Being caught by a reload between the raid
            // and the arrival means the arrival simply happens on the next night the step is still
            // wanted, which is the same forgiveness every other staged encounter here has.
            if (float.IsNegativeInfinity(_gathererDueAt))
            {
                _gathererDueAt = Time.time + GathererDelayAfterRaidSeconds;

                Announce("The forest is moving. All of it.");
                _raids.Trigger(SagaRaids.ForestMoving, player.transform.position);
                return;
            }

            if (Time.time < _gathererDueAt) return;

            try
            {
                if (_gatherer.TryArrive(player, _lights?.Lost ?? 0))
                {
                    Announce("Something heavy is coming through the trees.");

                    // The arrival reads out the race: what the hunt ended at, and what that has
                    // made of the thing arriving. The player has already watched both numbers —
                    // this is the moment they find out what the numbers BOUGHT, said before the
                    // fight rather than discovered halfway through its health bar.
                    int kept = _lights?.Taken ?? 0;
                    int fed = _lights?.Lost ?? 0;
                    Message($"The hunt ended: you {kept} \u2014 forest {fed}.");
                    Message(GathererArrivalLine(fed));
                }
            }
            catch (Exception ex) { LogOnce("gatherer", ex); }
        }

        /// <summary>
        /// The race at the carcass. Reaching a light takes it back; letting it fade gives it to
        /// the forest, which is the whole story of the act said in one line at the moment it
        /// stings.
        /// </summary>
        private void PollLights()
        {
            // Acts I and II both race for lights now — the deer's in the meadows, the couriers'
            // in the forest. Everything downstream (take, fade, music, convergers) is shared.
            if (_lights == null || _challenges == null) return;

            // Take and fade run in ANY act while a light burns: later acts free lights too (the
            // drowned one's, the lantern-keeper's), and a light nobody ticks can never be taken
            // or fade. The race - its music and its convergers - stays Acts I and II.
            bool raceActs = ActIsMeadows || ActIsBlackForest;
            if (!raceActs && _lights.Burning == 0) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            try
            {
                // The race gets its own music, on the 0 -> some edge, so one cue per engagement
                // rather than one per deer — and it is handed BACK on the way down. The music is
                // the race; when nothing is burning there is no race, and drums over a quiet
                // forest are just a bug that sounds like a mood.
                if (raceActs && _lights.Burning > 0 && !_raceMusicPlayed)
                {
                    _raceMusicPlayed = true;
                    PlayRaceMusic();
                }
                else if (_lights.Burning == 0 && _raceMusicPlayed)
                {
                    _raceMusicPlayed = false;
                    StopRaceMusic();
                }

                // The forest walks in on whatever burns — but only while the hunt is live, the
                // same gate as the pack, and for the same reason.
                if (raceActs && (DeerHuntWanted || LightRaceWanted)) _lights.TickConvergers();

                int lost, freedGuttered;
                int taken = _lights.Tick(player, out lost, out freedGuttered);

                for (int i = 0; i < taken; i++)
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, StolenLights.TakenEvent);

                if (taken > 0) GrantRescuedLight(taken);

                // The score rides in the messages ONLY while the race step is live. It kept
                // announcing "you N — forest N" through the Herald and Gatherer fights (owner:
                // "it still notified me about the current score me vs forest") — a contest
                // already decided, narrated as if it were still running.
                bool raceLive = _challenges.Tracks.Any(t =>
                    t.Current != null && !t.Blocked &&
                    t.Current.Def.Kind == ChallengeKind.PlayerEvent &&
                    t.Current.Def.Param == StolenLights.TakenEvent);

                if (taken > 0)
                    Message(raceLive
                        ? $"You take the light back. (you {_lights.Taken} \u2014 forest {_lights.Lost})"
                        : "You take the light back.");
                if (lost > 0)
                    Message(raceLive
                        ? $"The forest takes it. (you {_lights.Taken} \u2014 forest {_lights.Lost})"
                        : "The forest takes it.");

                // A freed light guttering is cleanup, not a loss — its collector is dead.
                if (freedGuttered > 0) Message("A freed light gutters out.");
            }
            catch (Exception ex) { LogOnce("stolen-lights", ex); }
        }

        /// <summary>When the premise line is owed, or -inf. Set by the Act II transition.</summary>
        private float _premiseWhisperAt = float.NegativeInfinity;

        private float _whisperAt;

        /// <summary>
        /// Lines for the wait, and lines for the hunt.
        ///
        /// NONE of them may contain a direction or a place. "Something moves between the trees"
        /// sent a player looking through the trees, because that is what it says — atmosphere that
        /// sounds like a hint is worse than no atmosphere at all. These carry mood and a rule
        /// (wait for dark); the bearing and the bar carry position, and they are the only things
        /// that do.
        /// </summary>
        private static readonly string[] DaylightWhispers =
        {
            "The meadows are bright and empty. Whatever you want is asleep.",
            "Nothing answers in daylight.",
            "The antlered one keeps his own hours.",
            "You will find nothing until the sun is down.",
        };

        private static readonly string[] NightWhispers =
        {
            "The dark is awake.",
            "You are not the only thing hunting tonight.",
            "The forest is counting.",
            "Something is owed, and it is being collected.",
            "They are quicker than you in the dark.",
        };

        /// <summary>
        /// Builds every per-act system: the herd, the chase, the lights, the Gatherer, and the two
        /// biome watchers.
        ///
        /// ONE method, called from both StartRun and the resume path. It was two lists, and the
        /// resume one had only the herd — so a run continued after quitting had no pale light, no
        /// deer lights, no Gatherer and no atmosphere in any act. All of them are null-guarded at
        /// every call site, so nothing threw; the act simply went quiet, which is the worst way for
        /// this to fail because it looks like a design choice.
        ///
        /// Anything added here must be reachable from a resume, or it only exists for players who
        /// never close the game.
        /// </summary>
        private void BuildActSystems()
        {
            _deer = new DeerHerd(_cfg, _rng);
            _shade = new HuntersShade(_rng);
            _thjalfi = new Thjalfi(_rng);
            _thane = new Thane(_rng);
            _keeper = new BarrowKeeper(_rng);
            _drowned = new DrownedOne(_rng);
            _frozenOne = new FrozenOne(_rng);
            _harvester = new Harvester(_rng);
            _lantern = new LanternKeeper(_rng);
            _charred = new CharredOne(_rng);
            _witch.AltAction = ReforgeAtWitch;
            _witch.AltProgress = ReforgeProgress;
            _spirit = new SpiritChase(_cfg, _rng);
            _lights = new StolenLights(_cfg);
            _gatherer = new TheGatherer(_cfg, _rng);
            _breaker = new TheBreaker(_cfg, _rng);
            _forest = new ForestWatch(_cfg, _rng);
            _fen = new FenWatch(_cfg, _rng);

            // Built here rather than at run start so a RESUME gets a fresh one, whose first
            // observation is a silent baseline — otherwise continuing a run would open with the
            // opening line of a step you have been working on for an hour.
            _openings = new StepOpenings();
            _owedLines.Clear();
            _lineCursor = 0f;
        }

        private StepOpenings _openings = new StepOpenings();

        /// <summary>
        /// Lines waiting their turn, each with the earliest time it may be said.
        /// </summary>
        /// <remarks>
        /// Valheim's centre message REPLACES itself, so two lines said in one frame are one line
        /// plus a flicker. That was already true of three tracks advancing on the same kill, and it
        /// became unavoidable once a step could owe both an opening and a hint. So every line goes
        /// through here and they are spoken one at a time, spaced.
        /// </remarks>
        private readonly List<(float at, string text)> _owedLines = new List<(float at, string text)>();

        /// <summary>The earliest a newly queued line may be spoken; see <see cref="OweLine"/>.</summary>
        private float _lineCursor;

        /// <summary>Long enough to read a sentence and notice the next one is different.</summary>
        private const float LineSpacingSeconds = 9f;

        /// <summary>
        /// How many lines may be waiting at once.
        /// </summary>
        /// <remarks>
        /// Three tracks can open a step in the same second, and a boss falling reseats all of them -
        /// so without a cap the player can be handed a minute of uninterruptible narration. Past this
        /// the oldest owed line is dropped rather than the newest refused, because what just happened
        /// is always more relevant than what happened four steps ago, and nothing is lost either way:
        /// the BOOK keeps the openings and the HEARD page keeps everything that was said.
        /// </remarks>
        private const int MaxOwedLines = 3;

        /// <summary>
        /// Queues a line behind whatever is already owed. Null and empty are ordinary.
        /// </summary>
        private void OweLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            float at = Mathf.Max(Time.time, _lineCursor);
            _owedLines.Add((at, text));
            _lineCursor = at + LineSpacingSeconds;

            // Drop from the FRONT, and re-time what is left so the queue does not also inherit the
            // old backlog's schedule.
            if (_owedLines.Count > MaxOwedLines)
            {
                _owedLines.RemoveRange(0, _owedLines.Count - MaxOwedLines);

                float when = Time.time;
                for (int i = 0; i < _owedLines.Count; i++)
                {
                    _owedLines[i] = (when, _owedLines[i].text);
                    when += LineSpacingSeconds;
                }
                _lineCursor = when;
            }
        }

        /// <summary>
        /// Hugin, the moment a bench learns one of the saga's shapes.
        /// </summary>
        /// <remarks>
        /// A raven rather than a plain message, and this is the beat that earns one. The recipe
        /// unlock is the saga's only event that changes what the WORLD can do rather than what the
        /// player is being asked to do, and it happened in total silence: ObjectDB gained the
        /// recipe, Player.log gained a line, and the player — whose step opened minutes earlier,
        /// before the ingredients were in hand — had nothing to tell them the bench was ready.
        ///
        /// Falls back to the plain message if the bird cannot be had (no Tutorial instance, which
        /// happens if the prefab is missing), because the words matter more than the messenger.
        /// </remarks>
        private void AnnounceRecipe(SagaRecipeDefinition def)
        {
            if (def == null || string.IsNullOrEmpty(def.TaughtLine)) return;

            if (!TrySpawnRaven("recipe-" + def.Id, def.TaughtLine)) Message(def.TaughtLine);

            Debug.Log($"[ICanShowYouTheWorld] Saga recipe taught: {def.Id}.");
        }

        /// <summary>
        /// Says a step's lines the moment it becomes the step in play — what it is, and then what
        /// it needs.
        ///
        /// This is where the saga's remaining SEPARATE kills earn being separate. Combining an
        /// act's plain kills into one list made every kill left standing alone a claim — the
        /// Brutes, the Troll, the Abomination, the Golems, the Berserkers are not populations,
        /// they are answers the world gave to the shortage — and a claim with no line attached is
        /// just a smaller number (owner: "It would also be a shame if we just scrunged everything
        /// into a kill list").
        /// </summary>
        private void PollStepOpenings()
        {
            if (_challenges == null) return;

            try
            {
                // One due line per pass, oldest first. The queue is appended in non-decreasing
                // time order, so the front is always the next thing owed.
                if (_owedLines.Count > 0 && Time.time >= _owedLines[0].at)
                {
                    Message(_owedLines[0].text);
                    _owedLines.RemoveAt(0);
                }

                foreach (var def in _openings.Observe(StepPredicates.Live(_challenges.Tracks)))
                {
                    // ONE line per step, and it is the opening. The hint is written down instead.
                    //
                    // This is the second half of a fix whose first half shipped without it. Hints
                    // were taken out of HasSomethingToSay, which stopped a hint-only step from
                    // speaking - but a step with BOTH still queued two lines from right here, so the
                    // longest hints in the game were still filling the screen (owner: "the hints
                    // 'Block twice....' and 'At an IMPROVED workbench...' they take up the whole
                    // screen").
                    //
                    // A hint is a shopping list: written to be RE-read, at the player's pace, which
                    // is the opposite of what centre text does. It is already on the HUD's step row
                    // and on the QUESTS page, and it now goes into the transcript as well, so the
                    // HEARD page is a complete record of what the saga told you.
                    OweLine(StepOpenings.LineFor(def));
                    RecordHint(def);
                }
            }
            catch (Exception ex) { LogOnce("step-openings", ex); }
        }

        /// <summary>
        /// Files a step's hint where it can be re-read, and says once in the run where that is.
        /// </summary>
        /// <remarks>
        /// The owner's suggestion was a "Rumour updated" notice on screen in place of the hint
        /// itself. Not done per step, and the reason is the complaint it came from: three tracks can
        /// open a step in the same second, so a notice per hint is three more lines of centre text -
        /// the crowding again, only now saying nothing. Said ONCE per run instead, the first time
        /// there is anything to read, which is the only time a player needs telling where to look.
        ///
        /// The hint still reaches the screen unprompted in one case: a step with no opening at all
        /// speaks nothing, and LineFor returns null, so such a step announces itself only on the
        /// step row. That is correct - a step whose only line is a shopping list is not news.
        /// </remarks>
        private void RecordHint(ChallengeDefinition def)
        {
            if (def == null || string.IsNullOrEmpty(def.Hint)) return;

            SagaTranscript.Record(HintSpeaker, def.Hint);

            if (_hintPointerSaid) return;
            _hintPointerSaid = true;
            OweLine("What a task needs is written down \u2014 press End, then HEARD.");
        }

        /// <summary>Who the HEARD page credits a hint to. Not a character; the saga itself.</summary>
        private const string HintSpeaker = "Rumour";

        /// <summary>Whether the run has already said where hints are kept.</summary>
        private bool _hintPointerSaid;

        /// <summary>
        /// Occasional atmosphere while a dark step is in play, day or night.
        ///
        /// Rare on purpose — roughly once a minute and a half. A line every few seconds stops
        /// being unsettling and becomes chatter, and the strip is already carrying the rule.
        /// </summary>
        private void PollWhispers()
        {
            // The one scripted whisper: the story bible's premise, owed since the Act II card.
            if (!float.IsNegativeInfinity(_premiseWhisperAt) && Time.time >= _premiseWhisperAt)
            {
                _premiseWhisperAt = float.NegativeInfinity;
                Message("Nothing here makes its own light. Remember that.");
            }


            if (!ActIsMeadows || !DarkStepWanted) return;
            if (Time.time < _whisperAt) return;

            _whisperAt = Time.time + Mathf.Max(30f, _cfg.RunWhisperSeconds);

            // When a light is actually being chased, the whisper carries the distance band rather
            // than a random mood. Atmosphere that looks like information and is not is worse than
            // silence — it was read as a proximity hint, because that is what it sounds like.
            if (IsNight && _spirit != null && SpiritWanted)
            {
                var player = Player.m_localPlayer;
                string rumour = player == null ? null : _spirit.Bearing(player);
                if (!string.IsNullOrEmpty(rumour)) { Message(rumour); return; }
            }

            var lines = IsNight ? NightWhispers : DaylightWhispers;
            Message(lines[_rng.Next(lines.Length)]);

            // The vigil is measured in whispers, because the whispers were already what the dark does
            // to you and had no job beyond mood. Night only: a daylight line says the opposite of what
            // the step is for.
            if (IsNight) _challenges?.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.NightWatch);
        }

        /// <summary>True while a deer-hunt step is the one in play, day or night.</summary>
        /// <summary>Whether this death was a branded courier's; forgets it either way.</summary>
        private bool IsCourier(Character c)
        {
            try
            {
                var view = c.GetComponent<ZNetView>();
                var zdo = view != null && view.IsValid() ? view.GetZDO() : null;
                return zdo != null && _couriers.Remove(zdo.m_uid);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Branded couriers, by identity. Being on this list IS carrying cargo.</summary>
        private readonly HashSet<ZDOID> _couriers = new HashSet<ZDOID>();
        private bool _courierForetold;
        private float _courierBrandAt;
        private int _courierDryScans;

        /// <summary>
        /// Makes the couriers VISIBLE. The intercept began as a hidden coin-flip — any greydwarf
        /// might drop cargo, so the player killed blindly — while the story claimed couriers
        /// existed. Now they do: at night, while the step is live, a nearby greydwarf is
        /// occasionally branded (a star, and a name on its health bar), and the BRAND is the
        /// cargo — branded always drop, unbranded never. The coin-flip became a hunt for a
        /// visible target, and the story and the world stopped disagreeing.
        ///
        /// Branded at full health only: SetLevel recomputes max health from the current value —
        /// the deer-starring rule, third time it has mattered.
        /// </summary>
        private void PollCouriers()
        {
            if (!ActIsBlackForest || _challenges == null) { _courierForetold = false; return; }

            bool wanted = _challenges.Tracks.Any(t =>
                t.Current != null && !t.Blocked && t.Current.Def.Id == "bf-intercept");

            if (!wanted) { _courierForetold = false; return; }

            // The introduction, once, the moment the step opens — the Gatherer's foretelling
            // pattern. Before this the step simply appeared in the tracker.
            if (!_courierForetold)
            {
                _courierForetold = true;
                Announce("The forest moves its harvest at night.");
                // "Laden" was true when couriers glowed. It now tells the player to look for
                // something they will not see, which is worse than saying nothing \u2014 so the line
                // teaches the actual tell instead: warmth, and only by comparison.
                Message("Watch for the couriers \u2014 one of them will be carrying it, and the light warms whatever holds it. Cut that one down and its cargo rises.");
            }

            if (!IsNight || Time.time < _courierBrandAt) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            try
            {
                _courierBrandAt = Time.time + 20f;

                // Forget couriers the world no longer holds, so the cap below can never wedge.
                //
                // _couriers otherwise only shrinks when a courier dies where we can see it. One
                // that died in an unloaded zone, or was culled, would hold a slot for the rest of
                // the run — and since the step wants FOUR lights, two stuck slots would leave it
                // permanently unfinishable. A ZDO that ZDOMan cannot produce is gone for good;
                // one merely unloaded still resolves, and still counts, which is correct: it is
                // out there wearing the brand.
                PruneCouriers();

                int live;
                Character candidate = null;

                var all = Character.GetAllCharacters();
                foreach (var c in all)
                {
                    if (c == null || c.IsTamed() || c.IsPlayer()) continue;
                    if (!IsForestCourier(PrefabNameOf(c))) continue;

                    var view = c.GetComponent<ZNetView>();
                    var zdo = view != null && view.IsValid() ? view.GetZDO() : null;
                    if (zdo == null) continue;

                    if (_couriers.Contains(zdo.m_uid)) continue;

                    if (candidate == null &&
                        c.GetHealth() >= c.GetMaxHealth() &&
                        Vector3.Distance(c.transform.position, player.transform.position) < 45f)
                        candidate = c;
                }

                // Two at large keeps couriers an event, not a skin every greydwarf wears.
                //
                // Counted from _couriers, NOT from how many are currently loaded. That was the
                // bug: a branded courier that wandered off or whose zone unloaded vanished from
                // Character.GetAllCharacters(), the loaded count fell below two, and twenty
                // seconds later the nearest healthy greydwarf was branded to replace one that was
                // never gone. Walk a forest at night and the forest turns into couriers behind
                // you — reported as "mobs turn into couriers as they come close", which is
                // exactly what it looked like from the inside.
                //
                // _couriers only ever loses an entry when a courier DIES (see IsCourier), so this
                // is the honest count of branded-and-still-out-there. The cap now means what its
                // comment always claimed: two at large, and no more until you cut one down.
                live = _couriers.Count;
                if (live >= 2) return;

                if (candidate == null)
                {
                    // Empty roads are SAID after a few dry scans — a hunt that might be broken
                    // and a hunt with nothing on the road tonight must not look identical.
                    if (++_courierDryScans == 3)
                        Message("The roads are empty tonight. They will come.");
                    return;
                }

                var cview = candidate.GetComponent<ZNetView>();
                var czdo = cview != null && cview.IsValid() ? cview.GetZDO() : null;
                if (czdo == null) return;

                try { candidate.SetLevel(Mathf.Max(2, candidate.GetLevel())); } catch { }
                candidate.m_name = "Courier of the Elder";

                // Carrying a light, and now visibly so. The brand IS the cargo, and until this
                // the brand was a star and a hover name — neither of which you can see from
                // forty metres away in a night forest, which is exactly where couriers live.
                // The point light is the part that does the work: it announces one through the
                // trees, the way a thing carrying stolen light ought to.
                CreatureDressing.ApplyWhenSettled(candidate.gameObject, CreatureDressing.Courier());
                MakeCourierPassive(candidate);

                _couriers.Add(czdo.m_uid);
                _courierDryScans = 0;

                // Say roughly where, and no more.
                //
                // This used to give an eight-point bearing and a distance to the nearest ten
                // metres, because the couriers of the time were nearly invisible and the text was
                // the only way anyone found one. Both halves have since moved the other way: the
                // brand is now a deliberate near-miss of a hue, meant to be suspected rather than
                // spotted, and against that a map reference gives the whole thing away — walk to
                // the stated spot, kill the one greydwarf standing on it.
                //
                // A heading with no range asks the player to search a direction and then work out
                // which of the things they find is the wrong colour, which is the hunt. Guessing
                // badly costs nothing: a misjudged greydwarf is one swing, and killing the real
                // one releases a light, so the world confirms the answer without the tracker
                // having to.
                Vector3 delta = candidate.transform.position - player.transform.position;
                delta.y = 0f;
                Message($"Something moves {BiomeCompass.Coarse(delta)} of here, carrying more light than it should.");
            }
            catch (Exception ex) { LogOnce("courier-brand", ex); }
        }

        /// <summary>
        /// Drops branded couriers whose ZDO the world can no longer produce — killed out of
        /// sight, or culled. See the call site in <see cref="PollCouriers"/> for why it matters.
        /// </summary>
        private void PruneCouriers()
        {
            if (_couriers.Count == 0) return;

            try
            {
                var man = ZDOMan.instance;
                if (man == null) return;

                // Collected first: removing from a HashSet while enumerating it throws.
                List<ZDOID> gone = null;
                foreach (var id in _couriers)
                {
                    if (man.GetZDO(id) != null) continue;
                    (gone ?? (gone = new List<ZDOID>())).Add(id);
                }

                if (gone != null)
                    foreach (var id in gone) _couriers.Remove(id);
            }
            catch (Exception ex) { LogOnce("courier-prune", ex); }
        }

        /// <summary>The forest's porters: anything that carries harvest to the Elder.</summary>
        private static bool IsForestCourier(string prefabName) =>
            prefabName == "Greyling" || prefabName == "Greydwarf" ||
            prefabName == "Greydwarf_Elite" || prefabName == "Greydwarf_Shaman";

        /// <summary>
        /// A courier is on an ERRAND, not a hunt. It should hurry through the dark carrying its
        /// cargo and let the player be the one who closes the distance (owner: "make them less
        /// agressive? i have to come to them, not the other way around") — which is also the only
        /// version of this that matches the fiction. A porter running its harvest to the Elder has
        /// somewhere to be.
        ///
        /// Three public MonsterAI fields do it, and none of them make the creature harmless: being
        /// struck sets a target regardless of alert range, so a courier you attack still turns and
        /// fights. What changes is that it will not pick the fight, and will not follow you across
        /// the forest once you break off.
        ///
        /// Safe to write per-creature: MonsterAI is a component, so these are instance fields
        /// copied from the prefab at spawn — not the species-wide state that makes sharedMaterials
        /// dangerous a few files over.
        /// </summary>
        private void MakeCourierPassive(Character courier)
        {
            try
            {
                var ai = courier.GetComponent<MonsterAI>();
                if (ai == null) return;

                ai.m_alertRange = 4f;           // notices you only if you are already on top of it
                ai.m_enableHuntPlayer = false;  // never goes looking
                ai.m_maxChaseDistance = 20f;    // and gives up rather than chasing you home
            }
            catch (Exception ex) { LogOnce("courier-passive", ex); }
        }

        /// <summary>True while ANY light-race step is in play, whichever act owns it.</summary>
        private bool LightRaceWanted =>
            _challenges != null && StepPredicates.LightRace(_challenges.Tracks);

        private bool DeerHuntWanted =>
            _challenges != null && StepPredicates.DeerHunt(_challenges.Tracks);

        /// <summary>
        /// True while the pale-light step is the one in play.
        ///
        /// Every spirit-facing surface — the rumour, the closeness bar, the whispers — keys on
        /// THIS, never on SpiritChase.Found. The two can disagree: a dev-skip completes the STEP
        /// without the spirit ever being reached, and every surface keyed on Found then kept
        /// pointing at a chase that no longer ticks. On the Herald step that shadowed the
        /// Herald's own bearing entirely, showed "It is here. Very close." with a full bar, and
        /// there was nothing there.
        /// </summary>
        private bool SpiritWanted =>
            _challenges != null && StepPredicates.SpiritChase(_challenges.Tracks);

        private bool HeraldWanted =>
            _challenges != null && StepPredicates.Herald(_challenges.Tracks);

        /// <summary>Cache for the biome search; see <see cref="NearestBiome"/>.</summary>
        private Heightmap.Biome _bearingBiome = (Heightmap.Biome)(-1);
        private Vector3 _bearingFrom;
        private float _bearingAt = float.NegativeInfinity;
        private Vector3? _bearingResult;
        private const float BearingRefreshSeconds = 5f;
        private const float BearingMoveThreshold = 40f;

        /// <summary>Direction and distance to the biome an open ReachBiome step names.</summary>
        private string BiomeBearing(Player player)
        {
            if (_challenges == null) return null;

            var step = _challenges.Tracks
                .Select(t => t.Current)
                .FirstOrDefault(c => c != null && c.Def.Kind == ChallengeKind.ReachBiome);
            if (step == null) return null;

            Heightmap.Biome target;
            if (!Enum.TryParse(step.Def.Param, out target)) return null;

            Vector3 here = player.transform.position;

            try
            {
                // Standing in it already: the step is about to tick over on its own, and
                // "The Black Forest lies north, 60m" while surrounded by black forest reads as a bug.
                if (WorldGenerator.instance != null && WorldGenerator.instance.GetBiome(here) == target)
                    return null;
            }
            catch
            {
                return null;
            }

            var found = NearestBiome(here, target);
            if (found == null) return null;

            Vector3 delta = found.Value - here;
            delta.y = 0f;

            float distance = delta.magnitude;
            if (distance < 1f) return null;

            string line = $"{BiomeCompass.FriendlyName(target)} lies {BiomeCompass.Compass(delta)}, " +
                          $"{Mathf.Round(distance / 10f) * 10f:0}m";

            // If the act's altar is in a DIFFERENT patch of the same biome, say so rather than
            // leaving the map and the strip to argue.
            //
            // This replaces alpha80's fix for "the boss marker and the directions didn't match",
            // which pointed the bearing AT the altar. That was wrong in a way one play session
            // found immediately: the Elder's forest can be anywhere, so it read "the Black Forest
            // lies north, 2500m" while there was black forest twenty seconds away. It also
            // contradicted the step it serves — ReachBiome matches the BIOME, not the instance,
            // so any black forest completes it, and a bearing that sends you past the one that
            // would finish the step is worse than no bearing.
            //
            // So the arrow goes back to the nearest patch, which is the honest answer to "where is
            // the Black Forest", and the disagreement gets EXPLAINED instead of hidden.
            try
            {
                var altar = BossAltarIn(target);
                if (altar != null)
                {
                    Vector3 toAltar = altar.Value - here;
                    toAltar.y = 0f;

                    // Only when it is a genuinely different place: twice as far, and at least
                    // half a kilometre further. Otherwise it is the same forest and the note is
                    // noise.
                    if (toAltar.magnitude > distance * 2f && toAltar.magnitude - distance > 500f)
                    {
                        string boss = Bosses.FirstOrDefault(
                            b => b.defeatKey == _acts[_actIndex].BossDefeatKey).display;

                        if (!string.IsNullOrEmpty(boss))
                            line += $". {boss}\u2019s own lies further {BiomeCompass.Compass(toAltar)}";
                    }
                }
            }
            catch (Exception ex) { LogOnce("altar-aside", ex); }

            return line;
        }

        /// <summary>
        /// The cached nearest-biome search.
        ///
        /// The search costs a couple of thousand noise lookups and this is read from OnGUI, so it
        /// must not run per frame. What it caches is a PLACE, not a direction — the place stays
        /// true while you walk toward it, and the bearing recomputes from it every frame for
        /// free. That is the same fix the Herald needed: a remembered target is stable, whereas
        /// re-deciding where to point every few seconds is what makes a bearing jump.
        /// </summary>
        private Vector3? NearestBiome(Vector3 from, Heightmap.Biome target)
        {
            bool stale = target != _bearingBiome
                || Time.time - _bearingAt > BearingRefreshSeconds
                || (from - _bearingFrom).sqrMagnitude > BearingMoveThreshold * BearingMoveThreshold;

            if (stale)
            {
                _bearingBiome = target;
                _bearingAt = Time.time;
                _bearingFrom = from;

                // The NEAREST patch, always. See BiomeBearing for why this stopped preferring
                // the act's altar: any patch of the named biome completes a ReachBiome step, so a
                // bearing aimed at a distant altar points away from the thing that would finish
                // the step the bearing exists to serve.
                try { _bearingResult = BiomeCompass.Nearest(from, target); }
                catch { _bearingResult = null; }
            }

            return _bearingResult;
        }

        private Vector3? _altarResult;
        private float _altarAt = float.NegativeInfinity;
        private Heightmap.Biome _altarBiome = (Heightmap.Biome)(-1);
        private int _altarActIndex = -1;

        /// <summary>
        /// The act's boss altar, when it stands in <paramref name="biome"/> — otherwise null.
        ///
        /// It resolves the SAME instance the map pin does: RefreshActPin calls
        /// DiscoverClosestLocation and this calls FindClosestLocation, both with the boss's
        /// LOCATION name and the player's position, so the two cannot name different altars. That
        /// is what lets the strip talk about the pin without guessing (owner: "The boss marker for
        /// bonemass and the directions for swamp didn't match").
        ///
        /// What it must NOT do is become the bearing's target — see BiomeBearing. It is an aside,
        /// not an arrow.
        ///
        /// CACHED, and that is not an optimisation: FindClosestLocation scans every generated
        /// location in the world, and this is reached from QuestBearing, which the HUD reads every
        /// frame. Five seconds is well inside the time it takes to walk anywhere that would change
        /// the answer.
        /// </summary>
        private Vector3? BossAltarIn(Heightmap.Biome biome)
        {
            bool fresh = biome == _altarBiome
                         && _actIndex == _altarActIndex
                         && Time.time - _altarAt <= BearingRefreshSeconds;

            if (fresh) return _altarResult;

            _altarBiome = biome;
            _altarActIndex = _actIndex;
            _altarAt = Time.time;
            _altarResult = FindBossAltarIn(biome);
            return _altarResult;
        }

        private Vector3? FindBossAltarIn(Heightmap.Biome biome)
        {
            var zone = ZoneSystem.instance;
            var world = WorldGenerator.instance;
            var player = Player.m_localPlayer;
            if (zone == null || world == null || player == null) return null;
            if (_actIndex < 0 || _actIndex >= _acts.Count) return null;

            string key = _acts[_actIndex].BossDefeatKey;
            var boss = Bosses.FirstOrDefault(b => b.defeatKey == key);
            if (boss.locName == null) return null;

            if (!zone.FindClosestLocation(boss.locName, player.transform.position, out ZoneSystem.LocationInstance loc))
                return null;

            return world.GetBiome(loc.m_position) == biome ? (Vector3?)loc.m_position : null;
        }

        /// <summary>The light race's scoreboard, for the HUD. Null outside a run.</summary>
        public int LightsTaken => _active && _lights != null ? _lights.Taken : 0;
        public int LightsLost => _active && _lights != null ? _lights.Lost : 0;

        /// <summary>
        /// How close the pale light is, 0 (far) to 1 (on top of it), or -1 when nothing is being
        /// chased. Drawn as a bar, because the rumour text is deliberately vague and vague prose
        /// cannot tell warm from cold.
        /// </summary>
        public float SpiritCloseness
        {
            get
            {
                // Not by day. The strip says "nothing you seek walks in the light" while this
                // bar cheerfully filled as you walked — two instruments disagreeing about
                // whether the hunt is on (owner: "the bar moves when it's day time").
                if (!IsNight) return -1f;
                if (!_active || _spirit == null || !ActIsMeadows || !(SpiritWanted || _strayOut)) return -1f;

                var player = Player.m_localPlayer;
                if (player == null) return -1f;

                float d = _spirit.DistanceFrom(player);
                return d < 0f ? -1f : 1f - Mathf.Clamp01(d / SpiritChase.Reach);
            }
        }

        /// <summary>Fraction of burn time left on the most urgent light, or -1 when none burns.</summary>
        public float LightUrgency
        {
            get
            {
                if (!_active || _lights == null || _lights.Burning == 0) return -1f;

                float span = Mathf.Max(1f, _cfg.RunLightFadeSeconds);
                return Mathf.Clamp01(_lights.Soonest / span);
            }
        }

        public int LightsBurning => _active && _lights != null ? _lights.Burning : 0;

        /// <summary>
        /// Raises the offer once per world entered, while no run is running.
        /// </summary>
        /// <remarks>
        /// The null-player case is a RETURN and not a reset, and that is the whole care in this
        /// method. Outside a run a death leaves Player.m_localPlayer null for about ten seconds while
        /// Game.RequestRespawn works, and the world never moves - so resetting on a null player would
        /// re-offer the saga every time the player died, which is the one moment nobody wants a menu.
        /// Only a world actually going away re-arms it.
        /// </remarks>
        private void OfferLobbyOnWorldEntry()
        {
            string world = WorldIdentifier();

            if (world == null)
            {
                _lobbyOfferedForWorld = null;
                return;
            }

            if (Player.m_localPlayer == null) return;
            if (world == _lobbyOfferedForWorld) return;

            _lobbyOfferedForWorld = world;
            _lobbyOfferPending = true;
        }

        /// <summary>The world the lobby has already been offered for, so it is offered once.</summary>
        private string _lobbyOfferedForWorld;

        /// <summary>Set when the lobby should open itself; cleared once the window has taken it.</summary>
        private bool _lobbyOfferPending;

        /// <summary>
        /// True when the saga menu should open itself, unbidden.
        /// </summary>
        /// <remarks>
        /// The same argument that moved the mod's entry point off the Credits menu: a mode you have
        /// to remember to open is a mode that gets forgotten (owner: "I'd also like to trigger the
        /// Saga menu on char spawn instead of having to press END. User can always CANCEL instead of
        /// starting the saga run").
        ///
        /// Keyed to entering a WORLD, deliberately, and not to a fresh Player instance. The player
        /// reference is the signal already sitting there in DetectRespawnAndReapplyPassives, and
        /// using it would have re-opened the lobby every time the player died OUTSIDE a run - which
        /// is precisely the moment nobody wants a menu. One offer per world identity, and
        /// WorldIdentifier() is the same signal the suspend logic trusts for "this process still has
        /// this world open".
        ///
        /// Never while a run is live: then the HUD is the right window and an offer to begin is a
        /// question already answered.
        /// </remarks>
        /// <summary>
        /// The window opens the lobby when this is true. It waits out a cutscene - a new character's
        /// Valkyrie intro, sleep, a cinematic - because the player exists from the intro's first frame,
        /// and the lobby once opened over the intro (2026-10-06). Gated HERE, where the window reads,
        /// not where the offer is made, so an offer made the frame before the intro began waits too.
        /// </summary>
        public bool WantsLobbyShown =>
            LobbyOffer.Shows(_lobbyOfferPending, _active, PlayerInCutscene()) && ZenLetsLobbyOpen();

        /// <summary>
        /// The lobby waits until Zen has read this world's state, and does not open at all on a Zen
        /// world: someone who chose a calm world did not ask to be offered a saga every time they
        /// arrive. <see cref="SayZenWorldOnEntry"/> takes the offer instead.
        /// </summary>
        private bool ZenLetsLobbyOpen()
        {
            string world = WorldIdentifier();
            return world != null && _zen.SettledWorld == world && !_zen.IsOn;
        }

        /// <summary>
        /// On a Zen world the entry offer becomes one line, said once, after any cutscene, exactly
        /// where the lobby would otherwise have opened.
        /// </summary>
        private void SayZenWorldOnEntry()
        {
            if (!_lobbyOfferPending || !_zen.IsOn || PlayerInCutscene()) return;

            string world = WorldIdentifier();
            if (world == null || _zen.SettledWorld != world) return;

            _lobbyOfferPending = false;
            try { _game?.ShowMessage("This world is calm. End opens the menu.", MessageType.Center); }
            catch { /* a message is never worth a fault */ }
        }

        private static bool PlayerInCutscene()
        {
            try { return Player.m_localPlayer != null && Player.m_localPlayer.InCutscene(); }
            catch { return false; }
        }

        /// <summary>
        /// Called by the window once it has opened itself, so the offer is made once per world and
        /// a CANCEL stays cancelled.
        /// </summary>
        public void LobbyOfferTaken() => _lobbyOfferPending = false;

        /// <summary>True when testing shortcuts are live. The HUD says so; see HandleDevInput.</summary>
        /// <remarks>
        /// GM builds only (owner, 2026-10-05): a saga-only build is the one handed to somebody else,
        /// who never needs step-skips, slay or the kit - and owns the config file, so the setting
        /// alone cannot be the lock. This reverses the 2026-09-20 ruling that kept dev mode as a
        /// tester's switch in both flavours. Every dev path reads THIS, so the HUD's red line goes too.
        /// </remarks>
        public bool DevMode => ModVersion.IsDevBuild && _cfg != null && _cfg.RunDevMode;

        public HearthRecords Records => _records;

        public int HomewardCharges => _active ? _homewardCharges : 0;

        public int DefeatedBosses => _active && _boons != null ? _boons.DefeatedBosses : 0;

        public string ClassId => _active ? _classId : null;

        /// <summary>What Thor's bow looses now: "lightning", "fire" or "frost". See SagaItems.</summary>
        public string BowElement => SagaItems.ElementName(_items.ThorsBowElement);

        /// <summary>The Skald's standing songs: whether this one is being sung now. See BoonEffects.IsSung.</summary>
        public bool IsSung(string boonId) => _active && _boonEffects != null && _boonEffects.IsSung(boonId);

        /// <summary>
        /// Elemental Arrows' key: the bow one element along (<paramref name="step"/> +1 or -1),
        /// saved at once, and the new element's name for the success line.
        /// </summary>
        private string StepBowElement(int step)
        {
            const int count = 3;   // Lightning, Fire, Frost - the enum's order is the cycle's
            int next = (((int)_items.ThorsBowElement + step) % count + count) % count;
            _items.SetThorsBowElement((ICanShowYouTheWorld.RunMode.BowElement)next);
            SaveState();
            return SagaItems.ElementName(_items.ThorsBowElement);
        }
        public bool ClassChoicePending => _active && _classChoicePending;
        public IReadOnlyList<ClassDefinition> Classes => _classCatalog;

        /// <summary>
        /// Built once: the catalog is static content, and the HUD reads it every frame.
        /// </summary>
        private static readonly IReadOnlyList<ClassDefinition> _classCatalog = ClassLadder.Catalog();

        public string ClassNotice
        {
            get
            {
                if (!_active || _classId == null || _boons == null) return null;
                return ClassDue().Any() ? "A skill awaits you at the graves." : null;
            }
        }

        /// <summary>What the held way owes now, at the world's own boss count.</summary>
        private IEnumerable<string> ClassDue() => ClassDue(_boons?.DefeatedBosses ?? 0);

        private IEnumerable<string> ClassDue(int defeatedBosses)
        {
            var cls = ClassLadder.Find(_classId);
            if (cls == null || _boons == null) return Enumerable.Empty<string>();
            return ClassLadder.Due(cls, defeatedBosses, _boons.Held.Select(h => h.Def.Id)).ToList();
        }

        /// <summary>
        /// Points the wheel's tilt at the held way: its favoured boons draw at double weight (class balance,
        /// 2026-10-08). Follow every write of <c>_classId</c> with it, and every new <see cref="BoonEngine"/>,
        /// which starts with none; a null way (or no engine) leaves the wheel even.
        /// </summary>
        private void SetFavoured()
        {
            if (_boons == null) return;
            _boons.Favoured.Clear();
            foreach (var id in ClassLadder.Find(_classId)?.Favoured ?? new string[0]) _boons.Favoured.Add(id);
        }

        public void ChooseClass(string classId)
        {
            if (!_active || _boons == null) return;
            if (_classId != null)
            {
                Message($"You have taken up the way of {ClassLadder.Find(_classId)?.Display ?? _classId} already. A run holds one.");
                return;
            }
            var cls = ClassLadder.Find(classId);
            if (cls == null)
            {
                Debug.LogWarning($"[ICanShowYouTheWorld] ChooseClass: no way called '{classId}'.");
                return;
            }

            _classId = cls.Id;
            SetFavoured();
            _classChoicePending = false;
            LearnDueClassBoons();
            Message($"You take up the way of the {cls.Display}, as {cls.Title} walked it.");
            SaveState();
        }

        /// <summary>
        /// A pick from THE WAY card: take the way up, and let the thane and the BOOK say so.
        /// </summary>
        /// <remarks>
        /// The speech and the chronicle live HERE rather than in <see cref="ChooseClass"/>, because
        /// ChooseClass is also the dev cycle's door, and a tester flicking through the three ways
        /// should not fill the BOOK with graves they never stood at.
        /// </remarks>
        private void TakeUpWay(ClassDefinition cls)
        {
            _classChoicePending = false;
            if (cls == null) return;

            ChooseClass(cls.Id);
            if (_classId != cls.Id) return;   // refused (a way already held) - ChooseClass said why

            // Once, here: ChooseClass is also the dev cycle's door, and a resume never comes
            // through this at all - which is right, because a granted item is in the pack and the
            // pack is in the save.
            foreach (var (prefab, count) in cls.GrantItems ?? new (string, int)[0])
            {
                GrantItem(prefab, count);
                Debug.Log($"[ICanShowYouTheWorld] The thane: {count}x {prefab} handed over with the way of the {cls.Display}.");
            }

            Thane.Say(Thane.ChosenLine(cls.Id));

            string book = Thane.BookLine(cls.Id);
            if (!string.IsNullOrEmpty(book))
            {
                try
                {
                    // The chronicle's encoding (see RecordInChronicle): numeral|step|line. "The way"
                    // is the step because it is not one - choosing is optional, the chain already
                    // moved on when he was spoken to, and this is the line the choice earns.
                    _chronicle.Add((CurrentAct?.Numeral ?? string.Empty) + "|The way|" + book);
                }
                catch (Exception ex) { LogOnce("chronicle-way", ex); }
            }

            Debug.Log($"[ICanShowYouTheWorld] The thane: the way of the {cls.Display} taken up.");
            SaveState();
        }

        /// <summary>Opens THE WAY card, or reopens it with a fresh clock.</summary>
        private void OpenClassCard()
        {
            if (_classId != null) return;
            _classChoicePending = true;
            _classCardAge = 0f;
        }

        /// <summary>
        /// Times THE WAY card out like a boon offer, and deals any boon offer it held back.
        /// </summary>
        /// <remarks>
        /// Timing out is not declining for good. Choosing is optional and the step completed on
        /// speaking, so the card only closes; speaking to him again reopens it.
        /// </remarks>
        private void TickClassCard(float dt)
        {
            if (_classChoicePending)
            {
                _classCardAge += dt;
                float timeout = _cfg != null ? _cfg.RunBoonOfferTimeoutSeconds : 45f;
                if (_classCardAge >= timeout) _classChoicePending = false;
                return;
            }

            if (_boonOfferOwed)
            {
                _boonOfferOwed = false;
                _boons?.CreateOffer();
            }
        }

        /// <summary>
        /// Grants every boon the held way owes at the current boss count. Returns how many.
        ///
        /// Through <see cref="BoonEngine.Grant"/>, the one door in — so Gained fires and the effect
        /// applies exactly as an offered boon's would.
        /// </summary>
        private int LearnDueClassBoons() => LearnDueClassBoons(_boons?.DefeatedBosses ?? 0);

        private int LearnDueClassBoons(int defeatedBosses)
        {
            if (_boons == null) return 0;
            int learned = 0;
            foreach (var id in ClassDue(defeatedBosses))
                if (_boons.Grant(id)) learned++;
            if (learned > 0) SaveState();
            return learned;
        }
        public float EarnedHealth => _active ? _taskHealthReward : 0f;

        /// <summary>The transition card: the window draws it large for a few seconds. See RefreshAct.</summary>
        public string ActCardTitle { get; private set; }
        public string ActCardEpigraph { get; private set; }
        public float ActCardShownAt { get; private set; } = float.NegativeInfinity;

        public ActDefinition CurrentAct =>
            _active && _actIndex >= 0 && _actIndex < _acts.Count ? _acts[_actIndex] : null;

        /// <summary>
        /// The act with this numeral, or null.
        /// </summary>
        /// <remarks>
        /// Not gated on a live run, unlike <see cref="CurrentAct"/>: the chronicle outlives the act
        /// it records, and the whole point of the BOOK is reading Act I's chapter while standing in
        /// Act IV. The act table is static content, so there is nothing here a finished run
        /// invalidates.
        /// </remarks>
        public ActDefinition ActByNumeral(string numeral) =>
            string.IsNullOrEmpty(numeral)
                ? null
                : _acts.FirstOrDefault(a => a != null && a.Numeral == numeral);

        public float CurrentScore =>
            _active
                ? RunScore.Compute(_cfg.RunParTimeMinutes * 60f, _elapsed, _heat.Heat, _cfg.RunHeatScoreWeight)
                : LastScore;

        public IReadOnlyList<string> Splits
        {
            get
            {
                var list = new List<string>(_splitLabels.Count);
                for (int i = 0; i < _splitLabels.Count; i++)
                {
                    float t = i < _splitTimes.Count ? _splitTimes[i] : 0f;
                    list.Add($"{_splitLabels[i]}  {FormatTime(t)}");
                }
                return list;
            }
        }

        /// <summary>
        /// Whether kill challenges can make progress. Answered by reading Character.OnDeath's IL
        /// (once, cached) rather than by waiting to see whether anything dies: the old grace clock
        /// declared the hook dead after 60 quiet seconds, so a peaceful opening minute produced a
        /// false warning on a perfectly working install. HookInstalled is still checked first —
        /// if the hook has already fired, no probe is needed.
        /// </summary>
        public bool KillHookAvailable => GameEvents.HookInstalled || GameEvents.ProbeHookInstalled();

        public string LobbySummary()
        {
            try
            {
                return PermanentRecord.GetSummary(Player.m_localPlayer);
            }
            catch (Exception ex)
            {
                LogOnce("lobby-summary", ex);
                return "Bosses: —  Best: —  Runs: —";
            }
        }

        public void StartRun()
        {
            try
            {
                // --- Validate first: a refused start must change nothing. ---
                if (_active)
                {
                    Message("A run is already in progress.");
                    return;
                }

                // A loaded-but-unresumed run belongs to another world, and its save file holds the
                // ONLY copy of that world's original modifier values. Run state is per-character,
                // so starting here would overwrite it and strand those rates permanently.
                if (_pendingResume != null)
                {
                    string pendingWorld = ReadableWorldName(_pendingResume.worldId);
                    string busy = $"An unfinished run exists on world '{pendingWorld}' — " +
                                  "load that world to resume or abandon it first.";
                    Announce(busy);
                    HudNotice = busy;
                    return;
                }

                // v1 is single-machine only: the run owns the world's global keys outright, and on
                // a remote server those are the host's to set. Refuse rather than half-work.
                if (IsRemoteClient())
                {
                    Announce(MultiplayerNotice);
                    HudNotice = MultiplayerNotice;
                    return;
                }

                var player = Player.m_localPlayer;
                if (player == null)
                {
                    // ShowMessage routes through the local player, so it would go nowhere here.
                    Announce("The saga needs a spawned character.");
                    return;
                }

                var zone = ZoneSystem.instance;
                if (zone == null)
                {
                    Announce("The saga could not reach the world (ZoneSystem missing).");
                    return;
                }

                string finalBossKey = ResolveFinalBossKey();

                // A used world may already have kills. Those bosses are excluded from splits;
                // if the FINAL boss is already down there is no run to be had.
                var preDefeated = new HashSet<string>();
                foreach (var boss in Bosses)
                {
                    if (SafeGetGlobalKey(zone, boss.defeatKey)) preDefeated.Add(boss.defeatKey);
                }

                if (preDefeated.Contains(finalBossKey))
                {
                    Message("The final boss is already dead on this world — begin the saga on a fresh one.");
                    return;
                }

                // Zen must have read this world before the run reads it: a Zen world not yet
                // re-asserted would hand the run Zen's values as the world's originals, and the run
                // would put them back at its end. Zen settles on the first frame with a player, so
                // this is a frame's wait at most.
                string zenWorld = WorldIdentifier();
                if (zenWorld == null || _zen.SettledWorld != zenWorld)
                {
                    Message("The world is still settling. Try again in a moment.");
                    return;
                }

                // The saga takes the world as it was. Zen goes off BEFORE the run captures a single
                // original (ApplyBaseline, below), because both write the same keys and the run must
                // record the world's own values, not Zen's. The last step that may still refuse.
                if (!_zen.SwitchOffForSaga(out bool zenWasOn))
                {
                    Message("Zen could not give this world back its own settings, so the saga did not begin. See the log.");
                    return;
                }
                if (zenWasOn)
                {
                    // Top-left, so the saga's opening line in the centre does not erase it.
                    try { _game?.ShowMessage("Zen is off for this world: the saga takes it as it was.", MessageType.TopLeft); }
                    catch { /* a message is never worth a fault */ }
                }

                // --- Committed: from here on we mutate state. ---
                // Legacy cheats first: Immunity/Gift's OFF toggles gate on CheatCommands.GodMode
                // and are bracketed to run with it temporarily on if needed (see
                // ForceLegacyCheatsOff) — ForceGodModeOff must come after so the final state is
                // god-mode-off either way.
                ForceLegacyCheatsOff();
                ForceGodModeOff();

                _loggedFailures.Clear();
                _consecutiveTickFailures = 0;
                _frozen = false;
                ResetOutageTracking();
                HudNotice = null;

                _worldId = WorldIdentifier();
                _runCharacter = CharacterName();
                _finalBossKey = finalBossKey;

                _rngSeed = Environment.TickCount;
                _rng = new Random(_rngSeed);
                BuildActSystems();

                BuildEngines(BuildChallengePool(), freshRun: true);

                // Gate the pool to this world's progression before the first Tick deals anything.
                // preDefeated is the same snapshot _accountedBossKeys is seeded from, so the
                // ceiling and the splits can never disagree about what was already dead.
                _challenges.MaxTier = MaxTierForDefeatedCount(preDefeated.Count);

                _heat = new HeatModel();
                _elapsed = 0f;
                _pollTimer = 0f;
                _saveTimer = 0f;
                _noArmorSeconds = 0f;
                _noArmorChallengeIds.Clear();
                _chronicle.Clear();
            _shadeRemarksSaid.Clear();
            _shadeRemarkOwed = null;
            _stormwardAnswers = 0;
            _stormwardLastAttack = 0f;
            _stormwardSeen = false;
            _thorsBowKills = 0;
            _anvilRaised = false;
            _fittings = new ShipFittingState();
            _fittingsTold = false;
            _fireTarTold = false;
            _fittingCardOpen = false;
            _godWindTold = false;
            _seaRavenTold = false;
            _sea?.Reset();
            _hornBlownAt = float.NegativeInfinity;
            _actAltarAt = null;
            _altarForAct = -1;
            SagaTranscript.Clear();
            _splitLabels.Clear();
                _splitTimes.Clear();
                _accountedBossKeys.Clear();
                foreach (var key in preDefeated) _accountedBossKeys.Add(key);
                LastScore = 0f;

                _visitedBiomes = (int)Heightmap.Biome.Meadows;
                try { if (Player.m_localPlayer != null) _visitedBiomes |= (int)Player.m_localPlayer.GetCurrentBiome(); } catch { }

                // Clears state from any earlier run in this session; it does NOT stop an existing
                // house from being credited, and is not trying to.
                //
                // KNOWN AND ACCEPTED: start a run standing in a base you already built and the
                // fire/bed/chest steps complete within a second of being dealt, rewards and all.
                // Distinguishing "built during this run" needs a per-piece ZDO snapshot taken at
                // run start, which still misses anything outside its radius — real machinery for
                // half a fix. Anyone running at an established base has skipped far more than three
                // steps' worth of progression already; the mode is built for a fresh start.
                _builtSeen.Clear();
                _stash.Clear();
                _deer.Reset();
                _shade?.Reset();
                _thjalfi?.Reset();
                _thane?.Reset();
                _keeper?.Reset();
                _drowned?.Reset();
                _drownedLightAt = null;
                _frozenOne?.Reset();
                _haldor.Detach();
                _witch.Detach();
                _hildir.Detach();
                _hildirChestKey = null;
                _hildirChestMissingLogged = false;
                _hildirTowerKey = null;
                _hildirTowerMissingLogged = false;
                _hildirTalkAct = -1;
                _harvester?.Reset();
                _lantern?.Reset();
                _charred?.Reset();
                // A key from a run that crashed before it could end would otherwise answer "already
                // told" the first time this run asks him.
                TraderVoice.ClearKeys(SagaNames.IsHaldorKey);
                // Their spots were just forgotten, so their pins mark nowhere now. Re-drawn on the
                // first poll that wants them, at the new spots.
                SagaPins.HideAll();
                _spirit?.Reset();
                _strayOut = false;
                _strayReadyAt = Time.time + 120f;
                _couriers.Clear();
                _courierForetold = false;
                _lights?.Reset();
                _gatherer?.Reset();
                _breaker?.Reset();
                _forest?.Reset();
                _fen?.Reset();
                _unbaselinedSeen.Clear();
                _warnedUnbaselined.Clear();
                _taskHealthReward = 0f;
                _homewardCharges = 0;
                _classId = null;
                SetFavoured();
                _classChoicePending = false;
                _boonOfferOwed = false;
                // Nobody holds Elemental Arrows at a run's first second, so the bow is its own.
                _items.SetThorsBowElement(ICanShowYouTheWorld.RunMode.BowElement.Lightning);
                _discovered.Clear();
                _pinnedActIndex = -1;
                _worldModifiers.ApplyBaseline(_cfg);
                RefreshRateBoons();   // baseline first, then whatever a rate boon adds on top
                // Free melee/tool stamina is baseline empowerment: the early game's stamina tax
                // is tedium, not difficulty. Re-run on the poll tick for newly crafted gear.
                _boonEffects.ApplyPugilist();

                // Fresh run: take new snapshots, so clear any stale ones first. Nothing is
                // loaned here — skill is the questline's to pay out (owner, alpha17: WoodCutting
                // starts at the axe step's 25 and grows from there, rather than opening at the
                // cap), so this run starts with the character's own levels.
                _skillLoans.Clear();
                _worldModifiers.ApplyHeat(0f, _cfg);
                _restorePending = true;
                _restoreWorldId = _worldId;

                _trackedPlayer = player;

                _active = true;
                _resumeAttempted = true;
                _pendingResume = null;

                // Deal the three random slots BEFORE the first save rather than waiting for the
                // first Tick: the save is what a crash or a hard quit in the opening seconds
                // resumes from, and an empty active list there would resume with nothing in play
                // until the refill cooldowns elapsed. A zero dt only runs the top-up; nothing is
                // timed yet. (The questline's step is already seated — SetMainChain deals it.)
                _challenges.Tick(0f);
                SyncStatDeltaBaselines();

                SaveState();

                Debug.Log($"[ICanShowYouTheWorld] Run Mode started (seed={_rngSeed}, world={_worldId}, " +
                          $"pre-defeated={_accountedBossKeys.Count}).");
                Message("The saga begins. Good luck.");
            }
            catch (Exception ex)
            {
                LogOnce("start-run", ex);
                Announce("The saga failed to start — see the log.");
            }
        }

        public void AbandonRun()
        {
            try
            {
                if (!_active) return;

                // Abandoning is a write to the WORLD: RestoreAll pushes the run's captured
                // originals back into global keys, which Valheim saves with whatever world is
                // loaded. Doing that from a different world would stamp world A's rates onto
                // world B and then delete the only record of them. Refuse and stay frozen —
                // the run (and its state file) survive until its own world is loaded.
                string world = WorldIdentifier();
                if (_worldId != null && (world == null || world != _worldId))
                {
                    HudNotice = AbandonWrongWorldNotice;
                    Announce(AbandonWrongWorldNotice);
                    return;
                }

                _restorePending = !_worldModifiers.RestoreAll();
                _restoreWorldId = _restorePending ? _worldId : null;
                SafeUnapplyAllBoonEffects();
                RestoreLoanedSkills();  // before EndRun: the snapshots are run state EndRun clears
                DeleteState();
                EndRun();

                Debug.Log("[ICanShowYouTheWorld] Run Mode run abandoned.");
                Message("Run abandoned.");
            }
            catch (Exception ex)
            {
                LogOnce("abandon-run", ex);
            }
        }

        public void RerollChallenge(int slot)
        {
            try
            {
                if (!_active || _frozen || _challenges == null) return;

                // An above-tier challenge is a dead slot: content the world hasn't unlocked, so
                // it can't be completed, and at 0 heat the cost check below would trap the player
                // with it forever. Clearing it is free, and can't be farmed into cheap rerolls:
                // every draw and reroll is tier-filtered, so a fresh one is never above tier.
                // Reaching this at all takes a challenge dealt before the current gating applied —
                // a save predating the ladder, or a world whose progression was rolled back.
                bool free = _challenges.IsAboveTier(slot);

                if (!free && _heat.Heat < _cfg.RunRerollHeatCost)
                {
                    HudNotice = $"Not enough heat to reroll (need {_cfg.RunRerollHeatCost:0.#}).";
                    return;
                }

                // Charge only on a reroll that actually happened — a rejected slot index
                // or an exhausted pool should not cost heat.
                if (!_challenges.Reroll(slot)) return;

                if (!free)
                {
                    RemoveHeat(_cfg.RunRerollHeatCost);
                }

                SaveState();
            }
            catch (Exception ex)
            {
                LogOnce("reroll", ex);
            }
        }

        public void Tick(float dt)
        {
            try
            {
                // Before anything else, every frame, run or no run: a saga item in a pack must
                // resolve the moment the world's registries exist, and Thor's bow arms its arrows
                // whether or not a saga is running. Both are cheap when nothing changed.
                _items.Ensure();
                _items.TickStrikes(dt);
                _items.TickStormAltar(dt);

                // Alphabetical crafting lists, which has nothing to do with a saga and everything to
                // do with the late acts. See CraftingSort: it asks the GAME to sort its own list.
                _craftSort.Ensure(_cfg);

                // Zen before the run, every frame, run or no run. Before, because on entering a world
                // it must have read its state before two things in TickInner: the lobby deciding
                // whether to open itself (it does not on a Zen world), and a saved run resuming (Zen
                // gives way first, so the run reads the world's own values). Its own try, so a fault
                // in Zen never costs the run its tick.
                try { _zen.Tick(WorldIdentifier(), dt); }
                catch (Exception ex) { LogOnce("zen-tick", ex); }

                TickInner(dt);
                _consecutiveTickFailures = 0;
            }
            catch (Exception ex)
            {
                LogOnce("tick", ex);

                _consecutiveTickFailures++;
                if (_consecutiveTickFailures >= ConsecutiveFailuresBeforeNotice)
                {
                    HudNotice = "Run Mode error — check Player.log.";
                }
            }
        }

        // --- Tick internals ---

        private void TickInner(float dt)
        {
            if (!_active)
            {
                // A restore deferred because the world was gone still owes the world its
                // original rates; keep trying until THAT world is back. Flushing it into
                // whichever world happens to load next would write one world's rates into
                // another's save permanently.
                if (_restorePending && RestoreWorldLoaded())
                {
                    if (_worldModifiers.RestoreAll())
                    {
                        _restorePending = false;
                        _restoreWorldId = null;
                    }
                }

                RearmResumeOnIdentityChange();
                TryResume();

                // Entering a world with no run offers the saga once. It belongs in THIS branch and
                // nowhere else: everything below returns early when no run is active, which is
                // precisely the state the offer exists for. The first version of this sat down there
                // and could never have fired.
                OfferLobbyOnWorldEntry();
                SayZenWorldOnEntry();
                TickAfterword(dt);
                return;
            }

            // WORLD IDENTITY, and nothing else, decides whether a run is suspended. A null player
            // or a null ZoneSystem while the identity still matches is a state the run comes back
            // from inside its own world — and death is exactly that: Character.OnDeath hands the
            // player to Game.RequestRespawn on a ten-second timer, so Player.m_localPlayer is null
            // for longer than the suspend threshold on EVERY death while the world never moves.
            // Suspending there would tear the run down and rebuild it from disk mid-death (a
            // spurious "resumed" toast, the pending boon offer dropped, the no-armor timer reset,
            // a restore-debt round trip) and would leave DetectRespawnAndReapplyPassives with
            // nothing to detect. Those states freeze, indefinitely, and thaw when the player
            // returns.
            //
            // WorldIdentifier() is ZNet-driven (instance + a non-empty world name), so it is the
            // one signal that means "this game process still has this world open"; ZoneSystem and
            // the player both lag it during a load and both vanish for reasons that aren't a world
            // change. Suspension is therefore keyed to the identity alone.
            string world = WorldIdentifier();

            if (world != null && _worldId != null && world != _worldId)
            {
                // A different world is fully up: no grace period, and deliberately no save —
                // SaveState keys the file by the CURRENT profile, which after a character switch
                // is not the run's, and would stamp this run onto the wrong character.
                SuspendRun($"'{ReadableWorldName(world)}' loaded instead");
                return;
            }

            // Floored so a zero dt can't stall either accumulator.
            float step = Mathf.Max(dt, 0.001f);
            if (world == null)
            {
                _worldPresentSeconds = 0f;
                _worldGoneSeconds += step;
            }
            else
            {
                // Hysteresis: a single world-present frame does NOT clear the outage clock. A
                // flickering ZNet would otherwise reset it every other tick and hold the run
                // frozen at the menu forever, which is the fault suspending exists to prevent.
                _worldPresentSeconds += step;
                if (_worldPresentSeconds >= WorldPresentResetSeconds) _worldGoneSeconds = 0f;
            }

            bool playable = world != null && ZoneSystem.instance != null && Player.m_localPlayer != null;

            if (!playable)
            {
                // One flush of the seconds played since the last autosave, retried on every
                // outage tick until it lands: on the first tick of a logout the player profile is
                // often already gone, and a single silent no-op there is how a whole resumed
                // session used to vanish. Guarded on the run's OWN character, because during a
                // world switch the next profile can be up before ZNet reports the next world —
                // saving then would stamp this run onto somebody else's file.
                if (_outageSaveOwed && CharacterName() == _runCharacter && SaveState())
                {
                    _outageSaveOwed = false;
                }

                if (world == null && _worldGoneSeconds >= WorldGoneSuspendSeconds)
                {
                    SuspendRun("world unloaded");
                    return;
                }

                SetFrozen(true, world == null ? FrozenNotice : RespawnNotice);
                return;
            }

            _outageSaveOwed = true;
            SetFrozen(false, null);
            DetectRespawnAndReapplyPassives();

            _elapsed += dt;
            _challenges?.Tick(dt);

            // Immediately after the Tick that may have dealt one, not on the next poll: a
            // stat-delta slot baselined a second late would silently credit the player with
            // whatever they did in that second (and, on a slot dealt mid-sprint, could hand over
            // a chunk of "Run 800m" for free).
            SyncStatDeltaBaselines();

            _boons?.Tick(dt);
            _boonEffects.Tick(dt);
            TickBossVigor(dt);

            // Named creatures are dressed two frames after they spawn; this is what gets them
            // there. See CreatureDressing for why it cannot be done at spawn.
            CreatureDressing.Tick();

            TickClassCard(dt);
            TickFittingCard(dt);
            HandleHelmInput();
            HandleBoonOfferInput();
            HandleBoonActivationInput();
            HandleHornInput();
            HandleDevInput();
            if (DevMode) _devShip?.Tick(Player.m_localPlayer);   // MACBOOK-TEMP
            TickDevClock();

            _pollTimer += dt;
            if (_pollTimer >= BossPollIntervalSeconds)
            {
                float pollDt = _pollTimer;
                _pollTimer = 0f;
                PollBosses();

                // PollBosses may have finished the run.
                if (_active) PollMeasures(pollDt);
                if (_active) _boonEffects.ApplyPugilist();
                // Re-checked every poll because a world load rebuilds ObjectDB and drops them.
                // The gate is derived from the tracks, so a resume re-teaches what was taught.
                if (_active) _recipes.Ensure(RecipeStepDone, AnnounceRecipe, _classId);
                if (_active) _dreams.Ensure();
                if (_active) PollShipwright();
                if (_active) PollWinds();
                if (_active) PollSea();
                if (_active) PollCompanionPassives();
            }

            if (!_active) return;

            _saveTimer += dt;
            if (_saveTimer >= AutosaveIntervalSeconds)
            {
                _saveTimer = 0f;
                SaveState();
            }
        }

        private void SetFrozen(bool frozen, string notice)
        {
            if (frozen == _frozen) return;

            _frozen = frozen;
            if (frozen)
            {
                HudNotice = notice;
                Debug.Log($"[ICanShowYouTheWorld] Run Mode frozen: {notice}");
            }
            else if (HudNotice == FrozenNotice || HudNotice == RespawnNotice ||
                     HudNotice == WrongWorldNotice || HudNotice == AbandonWrongWorldNotice)
            {
                HudNotice = null;
            }
        }

        /// <summary>How many lines a card can have keys for: THE WAY's seven graves. The card prints "1-N" from this.</summary>
        internal static int ChoiceKeyCount => KeyLayout.Choices.Length;

        private void HandleBoonOfferInput()
        {
            if (!PlayerInputLive()) return;

            for (int i = 0; i < KeyLayout.Choices.Length; i++)
            {
                if (!BoonKeys.Pressed(KeyLayout.Choices[i])) continue;
                ChooseFromCard(i);
                return;
            }
        }

        /// <summary>
        /// Line <paramref name="index"/> of whichever card is up. Keys and clicks (TAB, then the card's
        /// button: 2026-10-06, for a keyboard with no numpad) both come here, so they cannot disagree.
        /// </summary>
        /// <remarks>
        /// The helm's card is only ever opened with nothing else up, and closes the moment anything
        /// else opens (TickFittingCard). THE WAY outranks a boon offer, and no boon offer is dealt
        /// while it is up (see OnChallengeCompleted). So a line means one thing at a time. Choice keys
        /// past the first three are also ability keys, but activation stands down while any card is
        /// up (HandleBoonActivationInput), so here they can only mean a line.
        /// </remarks>
        public void ChooseFromCard(int index)
        {
            if (index < 0) return;

            if (_fittingCardOpen)
            {
                if (index < _fittingCard.Count) BuyFitting(_fittingCard[index]);
                return;
            }

            if (_classChoicePending)
            {
                if (index < _classCatalog.Count) TakeUpWay(_classCatalog[index]);
                return;
            }

            // Only a SHOWN offer: a stowed one waits behind the strip's flag while J K L are actives again.
            if (_boons != null && _boons.OfferShown && index < _boons.CurrentOffer.Count) _boons.Pick(index);
        }

        /// <summary>
        /// End opened the run window: a waiting boon offer's card comes back (2026-10-08, the owner: "be able to call
        /// it back up"). Never over THE WAY's card, which owns the choice keys while it is up.
        /// </summary>
        public void RecallBoonOffer()
        {
            if (!_active || _boons == null || _classChoicePending) return;
            _boons.Recall();
        }

        /// <summary>End closed the run window: the boon card steps aside with it, the offer kept.</summary>
        public void StowBoonOffer()
        {
            if (_active) _boons?.Stow();
        }

        private static MethodInfo _takeInput;

        /// <summary>
        /// The game's own answer to "is the keyboard the player's?" - Player.TakeInput, false while
        /// chat, the console, a text field, a shop, the inventory, the menu or the map is up.
        /// Letters became saga keys with the laptop layout (2026-10-06), and a letter typed into chat
        /// must not fire an ability. Protected, hence reflection; if it cannot be read the keys stay
        /// live, which is how they always were.
        /// </summary>
        private bool PlayerInputLive()
        {
            var player = Player.m_localPlayer;
            if (player == null) return false;

            try
            {
                if (_takeInput == null)
                    _takeInput = typeof(Player).GetMethod("TakeInput",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                return _takeInput == null || (bool)_takeInput.Invoke(player, null);
            }
            catch (Exception ex)
            {
                LogOnce("take-input", ex);
                return true;
            }
        }

        /// <summary>
        /// Narrower than <see cref="PlayerInputLive"/>, for dev keys: not while typing, but the map may
        /// be open (Home teleports to the map's cursor).
        /// </summary>
        private static bool Typing()
        {
            try
            {
                return (Chat.instance != null && Chat.instance.HasFocus()) ||
                       global::Console.IsVisible() || TextInput.IsVisible();
            }
            catch { return false; }
        }

        /// <summary>
        /// Keypad4/5/6/7/8 activate held wind/ember/way/brother/windfall while a run is active.
        /// Gated on there being no boon offer pending, matching the brief; the offer keys (1/2/3)
        /// don't overlap with these anyway, so this is a UX choice, not a conflict-avoidance one.
        /// </summary>
        /// <summary>
        /// Everything a dev kit needs and nothing a run should ever hand out. Names taken from the
        /// reward tables, so every one has already been vetted by the run-start validator — a dev
        /// tool that silently grants nothing wastes more time than it saves.
        /// </summary>
        private static readonly (string prefab, int count)[] DevKit =
        {
            ("Wood", 200), ("Stone", 200), ("Flint", 100), ("Resin", 100),
            ("DeerHide", 100), ("LeatherScraps", 100), ("TrophyDeer", 5),
            ("CopperOre", 100), ("TinOre", 100), ("Coal", 100), ("SurtlingCore", 30),
            ("BronzeNails", 100), ("IronNails", 100),
            ("CookedMeat", 30), ("ArrowFlint", 200), ("FishingRod", 1), ("FishingBait", 200),
            ("CarrotSeeds", 30), ("Carrot", 30), ("Honey", 50), ("Raspberry", 50), ("Mushroom", 50),
            // Gold for the helm's fittings, so the card can be tried without farming trolls.
            ("Coins", 500),
        };

        /// <summary>
        /// The fighter's half of the dev kit: bronze arms, and the best food the spoils tables
        /// know — top-tier food is where Valheim HP actually comes from, so "more hp" means
        /// eating better, not a bigger chestpiece.
        ///
        /// The bronze names are the one place the kit steps outside the vetted reward tables.
        /// That is acceptable ONLY because GrantItem fails loudly on an unknown name — a dev tool
        /// that silently grants nothing wastes more time than it saves, but one that says so in
        /// the log is a one-word fix.
        /// </summary>
        private static readonly (string prefab, int count)[] DevArmory =
        {
            ("SwordBronze", 1), ("MaceBronze", 1), ("ShieldBronzeBuckler", 1),
            ("ArmorBronzeChest", 1), ("ArmorBronzeLegs", 1), ("HelmetBronze", 1),
            ("CapeDeerHide", 1), ("BowFineWood", 1), ("ArrowBronze", 200),
            ("SerpentStew", 10), ("BloodPudding", 10), ("Sausages", 10),
            ("MeadHealthMedium", 10),
        };

        /// <summary>
        /// Testing shortcuts, behind <see cref="IConfiguration.RunDevMode"/>.
        ///
        /// The keypad's digits are all spoken for by boon offers, boon activations and Homeward,
        /// so these live on the operators and the Home/End cluster. Two of them are shared with a
        /// boon and want a modifier - Shift, Ctrl or Alt, whichever is to hand:
        ///
        ///   mod + Keypad +   complete the step in play on every track
        ///   mod + Keypad -   push the clock forward two hours, for the night-gated hunt
        ///   Keypad *         a chest's worth of materials
        ///   Keypad .         drop a deer's light at your feet
        ///   Keypad /         god mode + armory (toggle)
        ///   Keypad Enter     gate to the claimed bed, free
        ///   Delete           slay everything hostile within 10m
        ///   Home             teleport to the map cursor (map open)
        ///   PageUp           probe the creature in view
        ///
        /// The last one matters more than it looks: the light race is the hardest thing in the act
        /// to reach — kill a deer, at night, while a step is active — and testing the bar, the
        /// timer and the pickup should not require all three.
        /// </summary>
        /// <summary>
        /// The dev speed boost: originals captured once, restored on demand.
        ///
        /// A loan like everything else this mode lends, just a hand-rolled one — the fields
        /// re-initialise from the prefab on relog, so even a leaked loan self-heals, but restoring
        /// properly is what keeps a dev session honest with itself. NOT the legacy SetSpeed, which
        /// writes absolute values over walk, run and jump with no way back.
        /// </summary>
        private bool _devSpeedOn;
        private float _devRunSpeed, _devWalkSpeed;

        private const float DevSpeedFactor = 1.75f;

        private void DevApplySpeed(Player player)
        {
            if (_devSpeedOn || player == null) return;

            _devRunSpeed = player.m_runSpeed;
            _devWalkSpeed = player.m_walkSpeed;
            player.m_runSpeed *= DevSpeedFactor;
            player.m_walkSpeed *= DevSpeedFactor;
            _devSpeedOn = true;
        }

        private void DevRestoreSpeed()
        {
            if (!_devSpeedOn) return;

            var player = Player.m_localPlayer;
            if (player != null)
            {
                player.m_runSpeed = _devRunSpeed;
                player.m_walkSpeed = _devWalkSpeed;
            }

            _devSpeedOn = false;
        }

        /// <summary>
        /// The dev keys, as the dev keys window lists them (Shift+End): a group, the key as pressed in
        /// the current layout, and what it does.
        /// </summary>
        /// <remarks>
        /// It lives HERE, three lines from the handler that reads those keys, because the drift
        /// between the two cost a whole play session: the keys went behind a modifier and the help
        /// line did not, so the tester pressed them bare, got nothing, and reported the layer as
        /// broken - "Oh we changed it to shift + ? I didnt know... Its just that the help text
        /// didnt reflect that". The keys were working perfectly. Nothing on screen said how.
        ///
        /// Adding a dev key and telling the tester about it are edits to the same screenful of code.
        /// That is the same medicine as BoonKeys, which exists because a boon that activated perfectly
        /// and never named its key had already happened once.
        ///
        /// Until 2026-10-07 this was six red lines on the HUD, above QUESTS; the owner found them
        /// "clogging up the run-ui" and asked for a window that can be toggled, centre screen.
        /// </remarks>
        public static (string group, string keys, string does)[] DevKeyTable
        {
            get
            {
                string K(SagaKey key) => BoonKeys.KeyLabel(key);
                string M(SagaKey key) => "Shift + " + BoonKeys.KeyLabel(key);
                const string Bare = "Keys";
                const string Mod = "With Shift, Ctrl or Alt";
                const string Temp = "Temporary, for testing on a MacBook";
                return new[]
                {
                    (Bare, K(SagaKey.DevStar),   "Materials and 500 coins, into the stash"),
                    (Bare, K(SagaKey.DevSlash),  "God mode, a fighter's kit and +75% speed (again: off)"),
                    (Bare, K(SagaKey.DevDot),    "A deer's light at your feet, and the pack it draws"),
                    (Bare, K(SagaKey.DevEnter),  "Gate home to your bed, free"),
                    (Bare, K(SagaKey.DevDelete), "Slay everything hostile within 10 m"),
                    (Bare, K(SagaKey.DevHome),   "Teleport to the map cursor (with the map open)"),
                    (Bare, K(SagaKey.DevPageUp), "Probe the creature in view, or the held item, to ICSYTW_probe.txt"),
                    (Mod,  M(SagaKey.DevPlus),   "Complete the current step on every track"),
                    (Mod,  M(SagaKey.DevMinus),  "+2 hours, and cycle the weather: fair, rain, storm"),
                    (Mod,  M(SagaKey.DevStar),   "Cycle the way through all seven, then none"),
                    (Mod,  M(SagaKey.DevSlash),  "Learn every rung of the held way"),
                    (Mod,  M(SagaKey.DevDelete), "Thor's bow, the Stormward and five rescued lights"),
                    (Mod,  M(SagaKey.DevBackspace), "Plant a Storm-Anvil, with the bow, the shield and the combine's makings"),
                    (Temp, K(SagaKey.DevGoTo),   "Go to the next of the saga's places (Shift: the one before)"),
                    (Temp, M(SagaKey.DevShip),   "A Karve on the nearest sea, you at its helm; aboard at sea: the sea answers now"),
                };
            }
        }

        /// <summary>
        /// Takes the held way back: every boon it taught, through <see cref="BoonEngine.Revoke"/> so
        /// each is repaid on the Lost path exactly as a death's would be, then the way itself.
        /// Returns how many boons went. Shared by the thane's respec and the dev cycle, the only two
        /// doors a way ever leaves by mid-run.
        /// </summary>
        /// <remarks>
        /// Gifts stay: they are items, in the pack and in the save, and taking them out of a pack is
        /// a confiscation the saga does nowhere else. The Berserker's bench recipe goes by itself,
        /// through the class filter that shows it. The bow goes back to lightning here as well as
        /// through Elemental Arrows' own undo, because a Hunter who never reached rung 2 has no
        /// boon to undo and the bow must still ship as it came.
        /// </remarks>
        private int RevokeWay()
        {
            int revoked = 0;
            if (_classId != null && _boons != null)
            {
                foreach (var h in _boons.Held.Where(h => h.Def.ClassId == _classId).ToList())
                    if (_boons.Revoke(h.Def.Id)) revoked++;
            }
            if (_classId == "hunter")
                _items.SetThorsBowElement(ICanShowYouTheWorld.RunMode.BowElement.Lightning);

            _classId = null;
            SetFavoured();
            _classChoicePending = false;
            return revoked;
        }

        /// <summary>
        /// The respec: the held way laid down at the thane's graves, for <see cref="Thane.RespecHeat"/>
        /// heat, and the card straight back up so the next stone can be chosen while standing there.
        /// </summary>
        /// <remarks>
        /// Owner, 2026-09-28: "would it be possible to respec? ... Heat cost, go ahead." Choosing again
        /// is the ordinary pick - ChooseClass learns every rung already due at once, and TakeUpWay
        /// hands over the new way's gifts - so a respec after Bonemass is a whole new kit for three
        /// heat, which is the point: the cost is the world's attention, not the climb again.
        ///
        /// Nothing here is new save data. The way is null, the boons are gone, the heat is heat; the
        /// open card is not saved, and a run resumed in that gap reopens it at the next word to him.
        /// </remarks>
        private void LayDownWay()
        {
            var cls = ClassLadder.Find(_classId);
            if (cls == null) return;

            int revoked = RevokeWay();
            SetLoanedSkillLevel(WaySkill, 0f);   // the mirror follows at once, not a poll later
            _waySkillLevel = 0;

            // Through AddHeat like every other rise, so Slow Burn and Stoker weigh it as they weigh
            // the rest; the line says the price as the thane's hover text states it.
            AddHeat(Thane.RespecHeat);
            Message($"You lay down the way of the {cls.Display}. +{Thane.RespecHeat:0} heat.");

            try
            {
                // The chronicle's encoding, as TakeUpWay writes the taking-up: numeral|step|line.
                _chronicle.Add((CurrentAct?.Numeral ?? string.Empty) + "|The way|" +
                               $"At the graves you laid down the way of {cls.Title}.");
            }
            catch (Exception ex) { LogOnce("chronicle-respec", ex); }

            Debug.Log($"[ICanShowYouTheWorld] The thane: the way of the {cls.Display} laid down " +
                      $"({revoked} boon{(revoked == 1 ? "" : "s")} given back, +{Thane.RespecHeat:0} heat).");
            SaveState();
            OpenClassCard();
        }

        /// <summary>
        /// Dev: none → each way in card order → none. Gives back the old way's boons first (see
        /// <see cref="RevokeWay"/>), and pays no heat - that price is the thane's respec.
        /// </summary>
        private void DevCycleClass()
        {
            if (_boons == null) return;

            var ids = _classCatalog.Select(c => c.Id).ToList();
            int at = _classId == null ? -1 : ids.IndexOf(_classId);
            string next = at + 1 < ids.Count ? ids[at + 1] : null;

            // No heat: the dev cycle is a tester's lever, not a respec, and the price is the player's.
            int revoked = RevokeWay();

            if (next == null)
            {
                SaveState();
                DevMessage($"DEV: no way ({revoked} boon{(revoked == 1 ? "" : "s")} given back).");
                return;
            }

            ChooseClass(next);
            DevMessage($"DEV: way now {ClassLadder.Find(next)?.Display} ({revoked} given back, " +
                       $"{_boons.Held.Count(h => h.Def.ClassId == next)} held).");
        }

        /// <summary>
        /// Shift, Ctrl or Alt - any of the three. Only the two dev keys the player's own boons
        /// also use ask for one; see HandleDevInput for why the other seven do not.
        /// </summary>
        private static bool DevModifierHeld() =>
            Input.GetKey(KeyCode.LeftShift)   || Input.GetKey(KeyCode.RightShift) ||
            Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ||
            Input.GetKey(KeyCode.LeftAlt)     || Input.GetKey(KeyCode.RightAlt);

        /// <summary>
        /// A dev report, on screen AND in the log.
        /// </summary>
        /// <remarks>
        /// The log half earns its keep the first time a dev key is reported as not working:
        /// "did it fire at all" becomes a grep rather than a guess. It was exactly what was
        /// missing when the Shift layer was reported broken - the log could neither confirm nor
        /// deny a single press, which is why the fix above had to reason from the keymap instead
        /// of from evidence.
        /// </remarks>
        private void DevMessage(string text)
        {
            Message(text);
            Debug.Log("[ICanShowYouTheWorld] " + text);
        }

        // MACBOOK-TEMP (2026-10-06) from here to HandleDevInput: the dev "go to" key (see DevTour) and
        // the dev ship (see DevShip).
        private string _devTourLast;
        private DevShip _devShip;
        private DevShip DevShipYard => _devShip ?? (_devShip = new DevShip(DevMessage));

        /// <summary>
        /// MACBOOK-TEMP: every place the go-to key can reach now, and where it is. A speaker counts once
        /// it has a spot, which it chooses when its step first wants it; the act's altar and the three
        /// traders are looked up the way the saga's own pins find them, so they are always there.
        /// </summary>
        private List<(DevTour.Stop stop, Vector3 at)> DevTourStops()
        {
            var found = new List<(DevTour.Stop stop, Vector3 at)>();
            void Add(string name, int act, Vector3? at)
            {
                if (at.HasValue) found.Add((new DevTour.Stop(name, act), at.Value));
            }

            Add(HuntersShade.Name, 0, _shade?.Spot());
            Add(Thjalfi.Name, 0, _thjalfi?.Position() ?? _thjalfi?.Spot());
            Add(Thane.Name, 0, _thane?.Position() ?? _thane?.Spot());

            var speakers = new (SagaSpeaker who, int act)[]
            {
                (_keeper, 1), (_drowned, 2), (_frozenOne, 3), (_harvester, 4), (_lantern, 5), (_charred, 6),
            };
            foreach (var (who, act) in speakers)
                if (who != null) Add(who.Name, act, who.Position() ?? who.Spot());

            var player = Player.m_localPlayer;
            var zone = ZoneSystem.instance;
            if (player != null && zone != null)
            {
                Vector3? Closest(string location)
                {
                    try
                    {
                        return zone.FindClosestLocation(location, player.transform.position, out ZoneSystem.LocationInstance loc)
                            ? loc.m_position : (Vector3?)null;
                    }
                    catch { return null; }
                }

                if (_actIndex >= 0 && _actIndex < _acts.Count)
                {
                    var boss = Bosses.FirstOrDefault(b => b.defeatKey == _acts[_actIndex].BossDefeatKey);
                    if (boss.locName != null) Add(boss.display + "'s altar", _actIndex, Closest(boss.locName));
                }

                Add("Haldor's camp", 1, Closest("Vendor_BlackForest"));
                Add("the Bog Witch's hut", 2, Closest("BogWitch_Camp"));
                Add("Hildir's camp", 3, Closest("Hildir_camp"));
            }

            return found;
        }

        /// <summary>
        /// MACBOOK-TEMP: teleport to the next place on the tour (the previous one with <paramref name="back"/>).
        /// The list is built again on every press, so a speaker who has just chosen his spot is on it.
        /// </summary>
        private void DevGoTo(bool back)
        {
            var teleport = ModBootstrap.GetService<ITeleportService>();
            if (Player.m_localPlayer == null || teleport == null)
            {
                DevMessage("DEV: no player or no teleport service.");
                return;
            }

            var stops = DevTourStops();
            var ordered = DevTour.Order(stops.Select(s => s.stop), _actIndex);
            var names = ordered.Select(s => s.Name).ToList();
            int next = DevTour.Next(names, _devTourLast, back);
            if (next < 0)
            {
                DevMessage("DEV: nowhere to go - no speaker has a spot yet, and no altar or trader was found.");
                return;
            }

            string name = names[next];
            Vector3 at = stops.First(s => s.stop.Name == name).at;
            _devTourLast = name;

            // A few metres to one side and lifted, facing the place: landing inside a speaker, a
            // trader's tent or an altar's stone is how a teleport becomes a shove or a fall. The game
            // finds the floor from there, and waits for the zones to load when it is far.
            var side = new Vector3(4f, 0f, 4f);
            teleport.TeleportTo(at + side + Vector3.up * 2f, Quaternion.LookRotation(-side));
            DevMessage($"DEV: \u2192 {name} ({next + 1} of {names.Count})");
        }

        private void HandleDevInput()
        {
            if (!DevMode || !_active || _frozen) return;

            // The laptop layout puts dev keys on letters (Z, B, 0, Backspace), and a letter typed into
            // chat must not slay or teleport. The map may be open: Home teleports to its cursor.
            if (Typing()) return;

            // A modifier on TWO keys, not on nine.
            //
            // The first attempt put every dev key behind Shift, reasoning that dev and the
            // player's actives share this handler and this mode, so a modifier was the only thing
            // that could separate them. That is true of the two keys which actually collide and
            // wrong about the other seven: nothing in the saga binds Keypad * / . Enter, Delete,
            // Home or PageUp, so a modifier there bought nothing and cost a tester their muscle
            // memory - the report was "the dev mode commands dont seem to work * / - +, etc."
            //
            // The rule now says only what is true. The two keys the player's own boons took -
            // Keypad + for Shaman's Mercy, Keypad - for Unseen - want a modifier; the rest are
            // bare. Shift, Ctrl and Alt are all accepted, because which one a tester reaches for
            // is not worth being precious about, and a dev layer nobody can reach is a worse
            // fault than an over-generous modifier.
            //
            // The ways freed + and - (Mending and Unseen moved into them: Mending is the Völva's [0]
            // since 2026-10-08, Unseen the Hunter's [Ins]) and the same day
            // they were taken again, by two GENERAL actives - Mending Hands on +, Farsight on - - so
            // the modifier guards what it was written to guard. HandleBoonActivationInput stands
            // down while it is held, which is what keeps Shift+[+] a dev key. And * and / gained a
            // SECOND, modified layer of their own (the ways) - there a modifier separates dev from
            // dev, which is the one other place it can earn its keep.
            bool mod = DevModifierHeld();

            if (mod && BoonKeys.Pressed(SagaKey.DevPlus))
            {
                _challenges?.DevCompleteCurrent();
                DevMessage("DEV: current steps completed.");
            }
            else if (mod && BoonKeys.Pressed(SagaKey.DevMinus))
            {
                DevAdvanceClock();
                DevCycleWeather();
            }
            // The ways. Modifier variants of two BARE dev keys, not player keys — the only
            // modifier layer here that separates dev from dev. They come before the bare branches,
            // and those are guarded with !mod as well, so the order of this chain is not the only
            // thing standing between Shift+* and a stash full of wood.
            else if (mod && BoonKeys.Pressed(SagaKey.DevStar))
            {
                try { DevCycleClass(); }
                catch (Exception ex) { LogOnce("dev-class", ex); }
            }
            else if (mod && BoonKeys.Pressed(SagaKey.DevSlash))
            {
                try
                {
                    if (_classId == null) DevMessage("DEV: no way chosen - Shift + [*] first.");
                    else
                    {
                        // Every rung, not just those due: the point is testing rung 3 without
                        // killing three gods first.
                        int learned = LearnDueClassBoons(int.MaxValue);
                        DevMessage($"DEV: learned {learned} of the {ClassLadder.Find(_classId)?.Display} way's boons (all rungs).");
                    }
                }
                catch (Exception ex) { LogOnce("dev-class-learn", ex); }
            }
            else if (!mod && BoonKeys.Pressed(SagaKey.DevStar))
            {
                // Into the STASH, not the inventory. The kit's raw materials alone are several
                // hundred weight — granted to the pockets it left the tester over-encumbered on
                // the spot, which is the opposite of a convenience key. The stash is also simply
                // where a pile of materials belongs; take out what the moment needs.
                foreach (var entry in DevKit) _stash.Deposit(entry.prefab, entry.count, 1, 0);
                SaveState();
                DevMessage($"DEV: {DevKit.Length} materials in the stash.");
            }
            else if (!mod && BoonKeys.Pressed(SagaKey.DevSlash))
            {
                // God mode, plus a fighter's kit. GM commands are gated off during a run
                // (InputManager.Gate), which is correct for play and wrong for testing — so the
                // dev key calls the service directly rather than un-gating the whole cheat
                // window. Toggle, so it can be turned OFF to test dying too.
                try
                {
                    var combat = ModBootstrap.GetService<ICombatService>();
                    if (combat != null)
                    {
                        combat.SetGodMode(!combat.GodMode);
                        if (combat.GodMode)
                        {
                            foreach (var entry in DevArmory) GrantItem(entry.prefab, entry.count);

                            // Faster legs belong to the god, not the quartermaster — one key for
                            // "make me untouchable", one for "fill my pockets", and the toggle
                            // gives the speed loan its natural way back.
                            DevApplySpeed(Player.m_localPlayer);
                            DevMessage("DEV: god mode ON \u2014 armory granted, +75% speed.");
                        }
                        else
                        {
                            DevRestoreSpeed();
                            DevMessage("DEV: god mode OFF, speed restored.");
                        }
                    }
                }
                catch (Exception ex) { LogOnce("dev-god", ex); }
            }
            else if (mod && BoonKeys.Pressed(SagaKey.DevDelete))
            {
                // The finished things, no lever. Backspace plants the anvil and the BILLS and still
                // makes the tester pull the lever in weather, which is right for testing the anvil
                // and wrong for testing everything downstream of the bow (owner, 2026-09-29: "a dev
                // key so I can just have those items without further ado"). Five lights on top, so
                // the anvil's own bills can be paid too. Modifier because bare Delete slays.
                GrantItem(SagaItems.ThorsBowPrefab, 1);
                GrantItem(SagaItems.StormwardPrefab, 1);
                GrantItem(SagaItems.RescuedLightPrefab, 5);
                DevMessage("DEV: Thor's bow, the Stormward and five rescued lights are in the pack.");
            }
            else if (!mod && BoonKeys.Pressed(SagaKey.DevDelete))
            {
                // Clears a 10m circle, through the ordinary damage path ON PURPOSE: deaths fire
                // the kill hook, so a nuked deer still drops its light, still counts its quest,
                // still draws the pack — the fast path tests the same machinery as the slow one.
                // Tamed animals and the player are exempt, as in the GM version this mirrors.
                try
                {
                    var player = Player.m_localPlayer;
                    if (player != null)
                    {
                        var list = new List<Character>();
                        Character.GetCharactersInRange(player.transform.position, 10f, list);

                        int killed = 0;
                        foreach (var c in list)
                        {
                            if (c == null || c.IsPlayer() || c.IsTamed()) continue;
                            c.Damage(new HitData { m_damage = { m_damage = 1e10f } });
                            killed++;
                        }

                        DevMessage($"DEV: {killed} nearby creature{(killed == 1 ? "" : "s")} slain.");
                    }
                }
                catch (Exception ex) { LogOnce("dev-slay", ex); }
            }
            else if (!mod && BoonKeys.Pressed(SagaKey.DevEnter))
            {
                // Homeward without the charge or the cooldown. Testing the homestead half of the
                // act means bouncing between the house and the hunt constantly, and the real
                // Homeward's economy is not the thing under test.
                try
                {
                    var profile = Game.instance?.GetPlayerProfile();
                    if (profile == null || !profile.HaveCustomSpawnPoint())
                    {
                        DevMessage("DEV: no claimed bed to gate to.");
                    }
                    else
                    {
                        var teleport = ModBootstrap.GetService<ITeleportService>();
                        // Lifted clear of the ground, same as the real Homeward: arriving inside
                        // the terrain is how a teleport becomes a death.
                        teleport?.TeleportTo(profile.GetCustomSpawnPoint() + Vector3.up * 2f);
                        DevMessage("DEV: home.");
                    }
                }
                catch (Exception ex) { LogOnce("dev-home", ex); }
            }
            else if (BoonKeys.Pressed(SagaKey.DevGoTo))
            {
                // MACBOOK-TEMP: hop to the next of the saga's places, or with a modifier the one before.
                try { DevGoTo(back: mod); }
                catch (Exception ex) { LogOnce("dev-goto", ex); }
            }
            else if (mod && BoonKeys.Pressed(SagaKey.DevShip))
            {
                // MACBOOK-TEMP: a Karve on the nearest deep water, with you at its helm. The light's key
                // with a modifier; the light's own branch below is guarded with !mod as well.
                // MACBOOK-TEMP: aboard at sea, B calls the sea instead of building another ship.
                try { if (!Sea.Force(Player.m_localPlayer, SeaSettingsNow())) DevShipYard.Launch(Player.m_localPlayer); }
                catch (Exception ex) { LogOnce("dev-ship", ex); }
            }
            else if (BoonKeys.Pressed(SagaKey.DevHome))
            {
                // The GM mod's map-cursor teleport, reachable during a run (owner: "It would be
                // helpful to have a teleport option like i do in my original mod").
                //
                // Home rather than Insert, which is what the GM mod binds it to: Insert is a
                // way's third ability during a run. Home is the GM mod's other
                // teleport key and does nothing in run mode, so it is both free and familiar.
                //
                // DEV ONLY, deliberately. Free travel is not a small change to a mode whose score
                // divides by time and whose acts are partly about the distance between biomes —
                // Waystone and Homeward are the in-play answers, and both cost something. This is
                // for testing content that is 2km away, which is the problem it was asked for.
                try
                {
                    var teleport = ModBootstrap.GetService<ITeleportService>();
                    if (teleport == null) DevMessage("DEV: no teleport service.");
                    else if (!(_game?.IsMapOpen ?? false)) DevMessage("DEV: open the map, then Home.");
                    else teleport.TeleportToMapCursor();
                }
                catch (Exception ex) { LogOnce("dev-teleport", ex); }
            }
            else if (BoonKeys.Pressed(SagaKey.DevPageUp))
            {
                // Dumps what the creature in view is actually made of — renderers, materials,
                // shader slots and their live values, plus the rig. Groundwork for giving the
                // saga's named things a look of their own: CreatureDressing can currently shift
                // four shader properties read out of LevelEffects, and every step beyond that
                // depends on facts that live in Unity data, where a wrong guess is not an error
                // but SILENCE. Cheaper to measure once than to debug an invisible texture.
                //
                // PageUp because it is the only key in the Home/End cluster this mode binds
                // nowhere — Home, End, Insert and Delete are all spoken for, and PageDown belongs
                // to a GM command that the run's input gate blocks rather than frees.
                try
                {
                    // The creature in view, or - looking at nothing - the thing in your hands.
                    // The fallback is how the saga's own ITEMS get measured: a tint and a glow on
                    // Thor's bow needs its shader property NAMES, and a wrong one there fails
                    // silently rather than loudly. Same reason the probe exists for creatures.
                    var target = CreatureProbe.FindTarget() ?? CreatureProbe.FindHeldItemPrefab();
                    if (target == null)
                    {
                        DevMessage("DEV: nothing to probe - look at a creature, or hold an item.");
                    }
                    else
                    {
                        string path = CreatureProbe.WriteReport(target);
                        DevMessage(path == null
                            ? "DEV: probe failed — see the player log."
                            : $"DEV: probed {CreatureProbe.Describe(target)} → ICSYTW_probe.txt");
                    }
                }
                catch (Exception ex) { LogOnce("dev-probe", ex); }
            }
            else if (mod && BoonKeys.Pressed(SagaKey.DevBackspace))
            {
                // THE THIRD KEY THAT WANTS A MODIFIER, and for a reason the other two do not have.
                //
                // Keypad + and Keypad - need one because they COLLIDE - they are the player's own
                // boons. Backspace collides with nothing. It asks for one because it is the only dev
                // key that LEAVES SOMETHING BEHIND: every other one is transient (a toggle, a
                // teleport, a dump, a light that burns out), and this one raises a permanent, claimed
                // building in the world. An accidental press of the others costs nothing; an
                // accidental press of this one has to be cleaned up, and Backspace is a large key
                // sitting next to ones used in ordinary play (owner, with a world full of them: "oK,
                // BACKSPACE, should be mod + backspace, heh. Ive got anvils all over").
                //
                // So the rule gains a second clause, and it is narrow on purpose: a modifier where a
                // key collides, AND where an accident persists. Nothing else in the dev layer builds.
                DevPlantStormAnvil();
            }
            else if (!mod && BoonKeys.Pressed(SagaKey.DevDot))
            {
                var player = Player.m_localPlayer;
                if (_lights != null && player != null)
                {
                    Vector3 at = player.transform.position + player.transform.forward * 6f;
                    _lights.Release(at);

                    // WITH the pack, exactly as a real deer kill fires it. The key exists to test
                    // the race, and the race is light-versus-greydwarves — dropping the light
                    // alone tested a footrace against nobody.
                    if (_deer != null)
                    {
                        _deer.ContestEnabled = true;
                        _deer.Contest(at);
                    }

                    DevMessage("DEV: a light rises, and the forest answers.");
                }
            }
        }

        /// <summary>
        /// When to report what the sky is doing, or negative infinity when nothing is owed.
        /// </summary>
        private float _devClockReportAt = float.NegativeInfinity;

        /// <summary>
        /// Pushes the world clock forward two game hours.
        /// </summary>
        /// <remarks>
        /// A fixed step per press, which is what it was before and what the owner wants back: "Bring
        /// back the +2 hr thing. The new jump to night doesnt work and the previous thing was fine."
        /// The step was never the problem.
        ///
        /// What WAS the problem, and is fixed here instead, is that it read `IsNight` in the same
        /// frame as the write and so reported the state BEFORE the jump - twenty-six consecutive
        /// "still light" lines in the play log while the clock moved perfectly well. The answer now
        /// comes a second and a half later, from TickDevClock, by which time EnvMan's FixedUpdate has
        /// recomputed s_isNight from a day fraction it lerps toward at 0.01 a step.
        ///
        /// The replacement I tried - wind forward until the game says it is night - is what did not
        /// work, and the reason is the same lag seen from the other side. Adding 60 net-seconds a
        /// frame is about an hour of game time per frame, so the loop blew through its three-day cap
        /// in a second and a half of real time while the SMOOTHED fraction was still catching up with
        /// the first step. It then reported giving up, having moved the clock three days. A slow
        /// chase would have worked and would also have been a worse test aid than a key you press
        /// twice. Recorded so nobody rebuilds it.
        /// </remarks>
        /// <summary>
        /// Plants a Storm-Anvil in front of the player and hands over exactly what it wants.
        /// </summary>
        /// <remarks>
        /// The combine cannot otherwise be tested where it matters. The Obliterator needs a Thunder
        /// Stone from Haldor, Haldor lives in the Black Forest, and the shield whose combine this is
        /// belongs to Act I - so "does the anvil work" was a question the Meadows could not ask
        /// ("so how do i test the obliterator in this act1?").
        ///
        /// One press gives the whole test: the altar, the five things it asks for, and the two finished
        /// items themselves - so the lever and the shield can be judged in either order, without one
        /// waiting on the other. It plants by PREFAB found through the Incinerator component, which
        /// means this works without anybody knowing what the piece is called.
        ///
        /// Dev-only and bare-keyed, like the other seven: Backspace collides with nothing the player
        /// or the game uses in the field.
        /// </remarks>
        private void DevPlantStormAnvil()
        {
            var player = Player.m_localPlayer;
            if (player == null) return;

            var prefab = _items?.StormAnvilPrefab();
            if (prefab == null)
            {
                DevMessage("DEV: no Incinerator prefab in the scene - no anvil to plant.");
                return;
            }

            // Instantiated here rather than through ISpawnService, which opens with
            // RequireGodMode and returns VOID - so with god mode off, as it is in a saga run, the
            // spawn silently did nothing and this method cheerfully reported success. That is the
            // failure the owner saw: "No obliterator was placed... I pressed backspace a few times",
            // with a DEV line in the log claiming it had been planted. A call whose failure cannot be
            // detected is not a call worth making.
            var player2 = player;
            Vector3 at = player2.transform.position + player2.transform.forward * 4f + Vector3.up * 0.5f;
            if (Physics.Raycast(at + Vector3.up * 3f, Vector3.down, out var hit, 12f))
                at.y = hit.point.y;

            var planted = UnityEngine.Object.Instantiate(prefab, at, Quaternion.identity);
            if (planted == null)
            {
                DevMessage("DEV: the anvil would not instantiate.");
                return;
            }

            // Claim it, so the built-piece scan counts it and mq-anvil can complete. The scan tests
            // IsCreator() on purpose - to exclude world ruins and other players' houses - and a dev
            // key that plants an unclaimed one could test the lever but never the step.
            var piece = planted.GetComponent<Piece>();
            var profile = Game.instance?.GetPlayerProfile();
            if (piece != null && profile != null)
                piece.SetCreator(profile.GetPlayerID(), default(Splatform.PlatformUserID));

            // The combine's own bill, so the lever is the only thing left to do. Granted rather than
            // stashed: the altar takes what is in the player's pack.
            int given = 0;
            foreach (var (item, amount) in StormAnvilTestKit)
            {
                GrantItem(item, amount);
                given++;
            }

            // And the finished pair, so the shield can be tested without first winning the combine.
            int items = 0;
            foreach (var (item, amount) in SagaItemTestKit)
            {
                GrantItem(item, amount);
                items++;
            }

            DevMessage($"DEV: Storm-Anvil planted ('{prefab.name}') and claimed, {given} materials " +
                       $"and {items} saga items granted.");
        }

        /// <summary>
        /// What BOTH anvil combines ask for, for the dev key above - enough to forge the shield and
        /// the bow in a single pull.
        /// </summary>
        /// <remarks>
        /// Deliberately a SECOND list rather than a reference to SagaItems.AnvilCombines: this one is
        /// a tester's convenience and the other is the recipe. If they drift the test stops working
        /// and somebody notices, whereas sharing them would let a broken combine be tested with
        /// exactly the materials it was broken into wanting.
        ///
        /// IT HELD ONLY THE SHIELD'S BILL UNTIL NOW, and that is why Thor's bow had never once been
        /// forged after days of testing: the bow wants ten FLINT, the kit granted a hundred
        /// ArrowFlint, and those are different items. The one ingredient unique to the bow was the one
        /// ingredient the fast path could not supply, so every session that reached the anvil tested
        /// the shield and stopped. A test kit that cannot exercise the thing under test is worse than
        /// no kit, because it looks like coverage.
        ///
        /// Both bills at once is deliberate and safe. Incinerator's coroutine sums AttemptCraft over
        /// EVERY conversion, each removing its own requirements as it goes, so a box holding both
        /// bills produces both items from one lever pull. That halves the test and exercises the
        /// subset problem at the same time - if the two bills were ever confusable again, this is the
        /// press that would show it.
        /// </remarks>
        private static readonly (string item, int amount)[] StormAnvilTestKit =
        {
            // The union of the two bills. Shield: wood 20, resin 20, troll hide 10, deer hide 10.
            // Bow: wood 10, resin 10, deer hide 6, flint 10. Lights: three each.
            ("Wood", 30), ("Resin", 30), ("TrollHide", 10), ("DeerHide", 16), ("Flint", 10),
            (SagaItems.RescuedLightPrefab, SagaItems.StormwardLightCost + SagaItems.ThorsBowLightCost),
        };

        /// <summary>
        /// The finished saga items, handed over alongside the anvil and its makings.
        /// </summary>
        /// <remarks>
        /// The combine materials alone test the LEVER; these test the two things the lever is for
        /// (owner: "make sure that both bow and shield and obliterator spawn on backspace, that'll
        /// give me a chance to test fast"). Both, not either, because the two questions are separate:
        /// does the anvil hand back a shield, and does the shield then do what it claims.
        ///
        /// Arrows because a bow without them tests nothing, and a spare rescued light on top of the
        /// combine's three so the bow's own recipe is also visible at the bench - the bench will not
        /// list it until a light has been HELD, which is the trap this saga has already paid for once.
        /// </remarks>
        private static readonly (string item, int amount)[] SagaItemTestKit =
        {
            (SagaItems.ThorsBowPrefab, 1),
            (SagaItems.StormwardPrefab, 1),
            ("ArrowFlint", 100),

            // A spare light beyond the combine's three, so the bow's bench recipe is visible too -
            // the bench will not list it until a light has been HELD.
            (SagaItems.RescuedLightPrefab, 1),

            // And Thjalfi's price, double, so paying him needs no mining trip. He asks twenty stone
            // and one light; the light above covers the light. Granted here rather than in the
            // combine kit because it buys a different thing: the combine kit tests the LEVER, and
            // this tests the man.
            ("Stone", 40),
        };

        /// <summary>
        /// Steps the forced weather: fair, then rain, then a storm, then fair again.
        /// </summary>
        /// <remarks>
        /// Bolted onto the clock key because that is where it is wanted (owner: "It wont start
        /// raining, when i press cmd + - to advance time can you also make it rain?"). Two gates in
        /// this act now wait on the sky - Thjalfi on rain, the storm vigil on a thunderstorm - and
        /// neither can be tested by waiting patiently at a desk.
        ///
        /// A CYCLE rather than a switch, and that is the part worth keeping. Forcing rain on and
        /// leaving it there would make the thunderstorm untestable and normal weather unreachable, so
        /// three presses walk through everything the act cares about and hand the sky back.
        ///
        /// The environment is FOUND, not named. EnvMan.m_environments is public and EnvSetup carries
        /// m_isWet, so the game is asked which of its own environments are wet instead of this build
        /// guessing at asset names - the mistake that cost an evening on the Obliterator and very
        /// nearly cost the shield its lightning. Only "is it a thunderstorm" falls back to matching
        /// the name, because there is no flag for thunder to read.
        /// </remarks>
        private void DevCycleWeather()
        {
            var env = EnvMan.instance;
            if (env == null) return;

            _devWeather = (_devWeather + 1) % 3;

            try
            {
                LogWetEnvironmentsOnce(env);

                if (_devWeather == 0)
                {
                    env.SetForceEnvironment(string.Empty);
                    env.ForceInstantEnvironmentSwitch();
                    DevMessage("DEV: +2h. Weather released \u2014 the sky is its own again.");
                    return;
                }

                bool wantThunder = _devWeather == 2;
                string name = FindEnvironment(env, wantThunder);
                if (name == null)
                {
                    DevMessage("DEV: +2h. No " + (wantThunder ? "storm" : "wet") +
                               " environment found to force \u2014 see the log.");
                    Debug.LogWarning("[ICanShowYouTheWorld] DEV: no matching environment in EnvMan.m_environments.");
                    return;
                }

                env.SetForceEnvironment(name);
                env.ForceInstantEnvironmentSwitch();
                DevMessage($"DEV: +2h. Weather forced to '{name}'.");
            }
            catch (Exception ex)
            {
                LogOnce("dev-weather", ex);
            }
        }

        /// <summary>
        /// The game's own name for a wet environment, or a thunderstorm when one is asked for.
        /// </summary>
        /// <remarks>
        /// Swamp and Ashlands rain are skipped for the plain-wet case: they are wet, so they would
        /// satisfy the gate, but forcing the Meadows to look like the Swamp while testing a Meadows
        /// beat is a confusing way to be technically correct.
        /// </remarks>
        private static string FindEnvironment(EnvMan env, bool thunder)
        {
            var all = env.m_environments;
            if (all == null) return null;

            string fallback = null;

            foreach (var setup in all)
            {
                if (setup == null || string.IsNullOrEmpty(setup.m_name) || !setup.m_isWet) continue;

                bool isThunder = setup.m_name.IndexOf("thunder", StringComparison.OrdinalIgnoreCase) >= 0;
                if (thunder && isThunder) return setup.m_name;
                if (thunder) continue;

                bool offBiome =
                    setup.m_name.IndexOf("swamp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    setup.m_name.IndexOf("ash", StringComparison.OrdinalIgnoreCase) >= 0;

                if (fallback == null) fallback = setup.m_name;
                if (!isThunder && !offBiome) return setup.m_name;
            }

            // A storm was asked for and none is named that way: any wet one still opens Thjalfi's
            // door, which is better than reporting failure.
            return fallback;
        }

        /// <summary>
        /// Prints every wet environment the running game actually has, once.
        /// </summary>
        /// <remarks>
        /// Written down for the same reason the Obliterator's prefab name was: these are asset names
        /// this assembly cannot see, two quest gates now depend on them, and an evening was spent on
        /// exactly this class of unknown. One line in the log ends the guessing permanently.
        /// </remarks>
        private void LogWetEnvironmentsOnce(EnvMan env)
        {
            if (_wetEnvsLogged) return;
            _wetEnvsLogged = true;

            try
            {
                var all = env.m_environments;
                if (all == null) return;

                var wet = all.Where(e => e != null && e.m_isWet && !string.IsNullOrEmpty(e.m_name))
                             .Select(e => e.m_name)
                             .ToArray();

                Debug.Log($"[ICanShowYouTheWorld] Wet environments this build has ({wet.Length}): " +
                          string.Join(", ", wet));
            }
            catch { }
        }

        private bool _wetEnvsLogged;

        /// <summary>Where the dev weather cycle is: 0 fair, 1 wet, 2 storm. Not persisted.</summary>
        private int _devWeather;

        private void DevAdvanceClock()
        {
            try
            {
                // Valheim's day is 1800 seconds, so an in-game hour is 75 of them.
                const double TwoHours = 150.0;

                var net = ZNet.instance;
                if (net == null) return;

                net.SetNetTime(net.GetTimeSeconds() + TwoHours);

                // Deliberately says only what it DID. What the sky is doing follows, once it is
                // knowable; see the remarks.
                DevMessage("DEV: +2h.");
                _devClockReportAt = Time.time + DevClockReportDelaySeconds;
            }
            catch (Exception ex)
            {
                LogOnce("dev-clock", ex);
            }
        }

        /// <summary>
        /// Long enough for EnvMan to have recomputed. Its smoothing is 0.01 a fixed step, so a
        /// two-hour jump settles well inside this.
        /// </summary>
        private const float DevClockReportDelaySeconds = 1.5f;

        /// <summary>Says what the sky is doing, once that is a thing this frame can know.</summary>
        private void TickDevClock()
        {
            if (float.IsNegativeInfinity(_devClockReportAt) || Time.time < _devClockReportAt) return;

            _devClockReportAt = float.NegativeInfinity;
            DevMessage(IsNight ? "DEV: it is night." : "DEV: still light.");
        }

        private void HandleBoonActivationInput()
        {
            if (_boons == null || _boons.OfferShown) return;

            if (!PlayerInputLive()) return;

            // Nor while THE WAY card is up. Keypad0 is a class key, and nothing of a way is held
            // before one is chosen, but a card that is being read should not have its keys fire
            // anything else in the same press.
            if (_classChoicePending) return;

            // Nor while the helm's card is up: its fourth line (Fire-tar) is Keypad4, Second Wind's key.
            if (_fittingCardOpen) return;

            // A modifier held, in a dev session, means the tester is addressing the dev layer.
            // Keypad + and - are the player's (Mending Hands and Farsight since 2026-09-27; Shaman's
            // Mercy and Unseen when this was written), and without this Ctrl+KeypadPlus would
            // complete the step AND mend. A modified key is never the player's.
            if (DevMode && DevModifierHeld()) return;

            // Walked from BoonKeys rather than spelled out here, so the key the HUD PRINTS and the
            // key this READS cannot drift apart. Adding an active is one row in that table.
            foreach (var binding in BoonKeys.Actives)
            {
                if (!Input.GetKeyDown(binding.Key)) continue;

                // Several ids share a key now — the ways' rungs sit on the same three slots — so
                // the row whose id is HELD is the one that fires. Returning on the first match
                // would have the Völva's [7] try the Hunter's wolf and stop. A run holds one way,
                // so at most one row per key is held.
                if (!Holds(binding.Id)) continue;

                TryActivateHeldBoon(binding.Id, binding.Reverse);
                return;
            }

            // Keypad 9 is not a boon: Homeward is a run mechanic earned from bosses, so it sits
            // beside the boon keys rather than among them.
            if (BoonKeys.Pressed(SagaKey.Homeward)) TryHomeward();

            // PageDown, because the keypad is full. It is a GM binding (cycle prefab backward) that
            // InputManager.Gate makes dead during a run, which is exactly the reuse the key-scoping
            // rule allows - and the HUD names it, which is the condition attached to that rule.
            else if (BoonKeys.Pressed(SagaKey.GateBack)) TryCorpseGate();
        }

        private void TryActivateHeldBoon(string boonId, bool reverse = false)
        {
            var held = _boons.Held.FirstOrDefault(h => h.Def.Id == boonId);
            if (held == null) return; // Not held — key does nothing.

            if (!_boonEffects.Activate(boonId, reverse))
            {
                Message(_boonEffects.LastActivationMessage ?? $"{held.Def.Display} not ready.");
            }
            // A SUCCESS line, when the effect set one. Windfall, Menagerie, Bonecaller, Mending Hands
            // and Farsight all report what they did ("7 pieces made whole."), and until 2026-09-27
            // nobody saw it: only the failure branch read the message. Activate clears the field
            // before every attempt, so a stale refusal cannot leak into a later success.
            else if (!string.IsNullOrEmpty(_boonEffects.LastActivationMessage))
            {
                Message(_boonEffects.LastActivationMessage);
            }
        }

        /// <summary>
        /// Death recreates Player.m_localPlayer with fresh fields — fleet's speed boost and
        /// sharp's item snapshots vanish even though the boon is still held. A reference change
        /// while a run is active (as opposed to null→player at start/resume, which isn't a
        /// respawn) re-applies every held PASSIVE boon against the new player/gear. Actives
        /// (wind/ember/way) carry no player-field state, so they're excluded — see
        /// <see cref="ReapplyPassiveBoonEffects"/>.
        /// </summary>
        private void DetectRespawnAndReapplyPassives()
        {
            var player = Player.m_localPlayer;

            // Deliberately ReferenceEquals, not ==: Player derives from UnityEngine.Object, whose
            // overloaded == treats a destroyed-but-not-yet-null-in-C#-terms object as "== null".
            // By the time a fresh Player exists, _trackedPlayer holds exactly that — a destroyed
            // object — so Unity's == would report "still the same (null) player" and this would
            // never fire. ReferenceEquals compares the actual C# reference, which is what "did the
            // component instance change" really means here.
            if (ReferenceEquals(player, _trackedPlayer)) return;

            bool isRespawn = !ReferenceEquals(_trackedPlayer, null);
            _trackedPlayer = player;
            if (!isRespawn || player == null) return;

            ReapplyPassiveBoonEffects();

            // The per-completion health is a loan too, and NOT a boon, so the passive loop above
            // does not reach it. A respawn hands back a Player with vanilla fields, so without this
            // every point of health the run had earned would quietly vanish on death.
            ApplyTaskHealthReward();

            // Valheim applies skill LOSS on death (Skills.OnDeath → LowerAllSkills), which this
            // mode accepts as vanilla rather than suppressing — but the LOAN is not the player's
            // skill to lose, so it goes straight back on. The snapshot is untouched: the original
            // is still what gets given back at the end of the run.
            ReapplyLoanedSkills();
        }

        /// <summary>Re-runs Apply for every held passive boon (fleet/sharp/pack/mule/hearty/enduring) — used after a respawn and NOT after a resume (way's charge is persisted separately; re-running Apply("way") there would grant a free charge). Iterates the held set by its IsPassive flag, so a new passive joins simply by being one.</summary>
        private void ReapplyPassiveBoonEffects()
        {
            if (_boons == null) return;

            foreach (var h in _boons.Held.ToList())
            {
                if (!h.Def.IsPassive) continue;

                try { ApplyBoonEffect?.Invoke(h.Def.Id); }
                catch (Exception ex) { LogOnce("boon-reapply-passive", ex); }
            }
        }

        private void PollBosses()
        {
            var zone = ZoneSystem.instance;
            if (zone == null) return;

            bool finished = false;
            bool progressed = false;

            foreach (var boss in Bosses)
            {
                if (_accountedBossKeys.Contains(boss.defeatKey)) continue;
                if (!SafeGetGlobalKey(zone, boss.defeatKey)) continue;

                _accountedBossKeys.Add(boss.defeatKey);
                progressed = true;
                _splitLabels.Add(boss.display);
                _splitTimes.Add(_elapsed);

                try { PermanentRecord.RecordBossKill(Player.m_localPlayer, boss.defeatKey); }
                catch (Exception ex) { LogOnce("record-boss", ex); }

                Message($"{boss.display} down — {FormatTime(_elapsed)}");
                GrantBossSpoils();
                RechargeWaystone();

                // The way back. Waystone's charge got you here; this one gets you home.
                _homewardCharges++;
                Message($"Homeward charge earned — {BoonKeys.KeyLabel(SagaKey.Homeward)} to return to your bed. ({_homewardCharges} held)");

                if (boss.defeatKey == _finalBossKey) finished = true;
            }

            // A boss just fell — the next biome's challenges become drawable from here on.
            // Existing actives are untouched; only future draws and rerolls see the new ceiling.
            if (progressed) RefreshMaxTier();

            // ...and the saga moves to the next act. Safe to do here, AFTER the questline has had
            // its say: _challenges.Tick runs every frame while this poll runs once a second, so the
            // boss step's own completion (and its reward) has already fired many times over by the
            // time the key is read here. Do not move this into the per-frame path without
            // rechecking that — swapping the chain out from under an uncompleted final step would
            // silently eat the act's last reward.
            if (progressed) RefreshAct(announce: true);

            // ...and boons gated on progression become offerable. Resistances are the reason this
            // exists: frost resistance in the Meadows is a wasted pick out of only three options.
            if (progressed) RefreshBoonGate();

            // ...and the held way may have a rung come due, which is taught on the spot. Every
            // poll rather than only when progressed, so a resume (or a save from when rungs were
            // learned at the thane) catches up without a walk. After RefreshBoonGate, which is
            // what moves the count Due reads.
            TeachClassRung();

            if (finished) FinishRun();
        }

        private void PollMeasures(float pollDt)
        {
            var biomePlayer = Player.m_localPlayer;
            if (biomePlayer != null)
            {
                try { _visitedBiomes |= (int)biomePlayer.GetCurrentBiome(); } catch { }
            }

            var player = Player.m_localPlayer;
            if (player == null || _challenges == null) return;

            _challenges.ReportMeasure(ChallengeKind.ReachAltitude, string.Empty, player.transform.position.y);

            var inventory = player.GetInventory();
            if (inventory != null)
            {
                // Only the item names actually being asked for; they are counted in a single pass.
                // Drawn from BOTH a simple challenge's own Kind/Param and a composite's Subs:
                // a composite's top-level Kind/Param are unused filler (see
                // ChallengeDefinition.Subs), so a "hold 25 wood" SUB would never be polled if this
                // only looked at the top level.
                // The questline's reserved slot is included for the same reason: it measures
                // through the very same reports, so anything it asks for has to be polled too.
                var wanted = MeasuredChallenges()
                    .SelectMany(CollectItemParams)
                    .Distinct()
                    .ToList();

                var held = CountHeld(inventory, wanted);
                foreach (var itemName in wanted)
                {
                    int count;
                    _challenges.ReportMeasure(ChallengeKind.CollectItem, itemName,
                        held.TryGetValue(itemName, out count) ? count : 0);
                }

                if (MeasuredChallenges().Any(HasCollectFood))
                {
                    _challenges.ReportMeasure(ChallengeKind.CollectFood, string.Empty, CountFood(inventory));
                }
            }

            // A newly drawn no-armor challenge must not inherit a timer the player banked
            // before it existed, or it completes the moment it is dealt.
            var noArmorNow = _challenges.Active
                .Where(a => a.Def.Kind == ChallengeKind.NoArmorMinutes)
                .Select(a => a.Def.Id)
                .ToList();

            if (noArmorNow.Any(id => !_noArmorChallengeIds.Contains(id))) _noArmorSeconds = 0f;

            _noArmorChallengeIds.Clear();
            foreach (var id in noArmorNow) _noArmorChallengeIds.Add(id);

            // GetBodyArmor() is the aggregate of every equipped item's m_shared.m_armor,
            // so "no armor" is simply a zero total.
            bool noArmor = player.GetBodyArmor() <= 0f;
            _noArmorSeconds = noArmor ? _noArmorSeconds + pollDt : 0f;
            _challenges.ReportMeasure(ChallengeKind.NoArmorMinutes, string.Empty, _noArmorSeconds / 60f);

            PollStatDeltas();
            PollBuiltPieces();
            PollReachedBiomes();
            PollDeerHerd();

            // Outside PollDeerHerd, which is Act I only: the shade's return visits are owed after
            // Eikthyr, by which time the act has flipped. See PollShade.
            var shadePlayer = Player.m_localPlayer;
            if (shadePlayer != null) PollShade(shadePlayer);
            if (shadePlayer != null && ActIsMeadows) PollThjalfi(shadePlayer);
            // He is not polled past the Meadows, so nothing there would ever say "not wanted" to
            // his pin; he goes when the act does, and his mark on the map goes with him.
            else if (!ActIsMeadows) SagaPins.Hide(PinThjalfi);
            // EVERY act, unlike Thjalfi: a way can be chosen or laid down at his graves in any act.
            // Rungs are no longer learned here - they are taught where the god falls (TeachClassRung).
            if (shadePlayer != null) PollThane(shadePlayer);
            // Act II's two voices. The keeper in every act from his chamber on, like the thane;
            // Haldor only while Act II is current.
            if (shadePlayer != null) PollBarrowKeeper(shadePlayer);
            PollHaldor(shadePlayer);
            // Act III's two, and the drowned one's light if it is still waiting for the dark.
            if (shadePlayer != null) PollDrownedOne(shadePlayer);
            PollDrownedLight();
            PollWitch(shadePlayer);
            // Act IV's two.
            if (shadePlayer != null) PollFrozenOne(shadePlayer);
            PollHildir(shadePlayer);
            // Act V.
            if (shadePlayer != null) PollHarvester(shadePlayer);
            if (shadePlayer != null) PollFeast(shadePlayer);
            // Act VI.
            if (shadePlayer != null) PollLanternKeeper(shadePlayer);
            PollBorrowedLight(shadePlayer);
            // Act VII.
            if (shadePlayer != null) PollCharredOne(shadePlayer);
            // After the thane, so a lesson or a respec he just gave shows in the same second.
            if (shadePlayer != null) PollWaySkill(shadePlayer);
            PollDiscoveries();
            PollPlayerState();
            ReassertDevGod();
            PollMeals();
            PollRavenErrand();
            PollSpirit();
            PollStrays();
            PollLights();
            PollLightForfeit();
            PollGatherer();
            PollBreaker();
            PollCouriers();
            // AFTER the CollectItem measuring above, never before it. The exemption already keeps
            // a wanted item in the pack, so this is belt and braces — but an ordering that only
            // works because of a filter elsewhere is one refactor away from a step that cannot be
            // completed by doing what it says.
            AutoStashMaterials();
            SweepStrayLights();
            PollWhispers();
            PollStepOpenings();
            PollForest();
            RefreshActPin();
        }

        /// <summary>
        /// Feeds the homestead records from what the poll can already see.
        ///
        /// Everything here is a MAXIMUM the run reached, latched by HearthRecords, so losing the
        /// fish to a death or tearing the house down does not take the record with it.
        /// </summary>
        private void PollHearthRecords(Player player)
        {
            try
            {
                _records.Report(HearthRecords.Comfort, player.GetComfortLevel());
                _records.Report(HearthRecords.LargestPen, CountTamedNearby(player));

                // The stats are lifetime totals for the character, not this run's — but these are
                // records rather than scores, and "the most trophies this homestead ever had" is
                // the truer reading of the row anyway.
                _records.Report(HearthRecords.Trophies, ReadPlayerStat("ItemStandUses") ?? 0f);
                _records.Report(HearthRecords.NightsSlept, ReadPlayerStat("Sleep") ?? 0f);
                _records.Report(HearthRecords.Foraged, ReadPlayerStat("ItemsPickedUp") ?? 0f);

                var caught = FishHeld(player);
                if (caught.Total > 0) _records.Report(HearthRecords.BestHaul, caught.Total);

                // Marked here rather than at run end, so the star appears the moment the record
                // is beaten — which is when it means something.
                _records.MarkPersonalBests(PermanentRecord.GetRecordBests(player));

            }
            catch
            {
                // Flavour must never be the thing that breaks a poll.
            }
        }

        /// <summary>
        /// Reports the level of any skill a step asks about, as PlayerState "Skill:Name".
        ///
        /// Generic rather than fishing-specific because the game keeps a level for all of them and
        /// there is nothing fishing-shaped about the question — "Woodcutting 20" or "Bows 15" would
        /// work the same way the day someone wants them.
        ///
        /// Only the skills actually named by a step are read, so an unused skill costs nothing.
        /// </summary>
        private void ReportSkillLevels(Player player)
        {
            if (_challenges == null) return;

            foreach (var param in _skillParams)
            {
                Skills.SkillType type;
                if (!_skillTypes.TryGetValue(param, out type)) continue;

                try
                {
                    _challenges.ReportMeasure(ChallengeKind.PlayerState,
                        SkillParamPrefix + param, player.GetSkillLevel(type));
                }
                catch
                {
                    // A skill the build does not have simply goes unreported.
                }
            }
        }

        private const string SkillParamPrefix = "Skill:";

        /// <summary>Skill names any step asks for, resolved once. See <see cref="ReportSkillLevels"/>.</summary>
        private readonly List<string> _skillParams = new List<string>();
        private readonly Dictionary<string, Skills.SkillType> _skillTypes = new Dictionary<string, Skills.SkillType>();

        /// <summary>
        /// Works out which skills the content asks about, once per run.
        ///
        /// A name this build has no skill for is reported LOUDLY rather than silently skipped —
        /// that is the failure mode this mode keeps rediscovering, most recently with a step that
        /// was valid, measurable and impossible.
        /// </summary>
        private void ResolveSkillParams()
        {
            _skillParams.Clear();
            _skillTypes.Clear();

            foreach (var def in AllChallengeDefinitions())
            {
                if (def.Kind != ChallengeKind.PlayerState || string.IsNullOrEmpty(def.Param)) continue;
                if (!def.Param.StartsWith(SkillParamPrefix)) continue;

                string name = def.Param.Substring(SkillParamPrefix.Length);
                if (_skillTypes.ContainsKey(name)) continue;

                try
                {
                    _skillTypes[name] = (Skills.SkillType)Enum.Parse(typeof(Skills.SkillType), name, true);
                    _skillParams.Add(name);
                }
                catch
                {
                    Debug.LogError($"[ICanShowYouTheWorld] '{def.Display}' names skill '{name}', which this " +
                                   "build of Valheim does not have — the step can never complete.");
                }
            }
        }

        /// <summary>
        /// Things whose prefab name contains "Fish" but which are not a fish you caught.
        ///
        /// The tackle (rod, bait), and — less obviously — the PREPARED DISHES. A run-start dump of
        /// the real registry settled what is actually in there:
        ///
        ///     FishAndBread(1), FishAndBreadUncooked(1), FishAnglerRaw(0.5),
        ///     FishCooked(0.5), FishRaw(0.5), FishWraps(1)
        ///
        /// Three of those six are cooking recipes. Counting fish wraps as a catch would have let
        /// the larder finish a fishing step, and it inflated the species count enough that the
        /// impossible "3 species" step passed validation.
        /// </summary>
        private static bool IsFishingGear(string prefabName) =>
            prefabName.IndexOf("Rod", StringComparison.OrdinalIgnoreCase) >= 0 ||
            prefabName.IndexOf("Bait", StringComparison.OrdinalIgnoreCase) >= 0 ||
            prefabName.IndexOf("Trophy", StringComparison.OrdinalIgnoreCase) >= 0 ||
            prefabName.IndexOf("AndBread", StringComparison.OrdinalIgnoreCase) >= 0 ||
            prefabName.IndexOf("Wraps", StringComparison.OrdinalIgnoreCase) >= 0 ||
            // HelmetFishingHat. It is a HAT, and it weighs 3 — more than any fish in the game,
            // which top out at 2. Left in, it becomes the "heaviest fish" the world reports, so a
            // future "land a big one (3.0)" step would pass validation and then be unreachable
            // forever, because the only thing that heavy is worn rather than caught. The check
            // that exists to catch impossible thresholds would have certified one.
            prefabName.IndexOf("Helmet", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>What the player is carrying, fish-wise. One scan, four questions.</summary>
        private struct FishCatch
        {
            public int Total;
            public int Species;
            public int Cooked;
            public float Heaviest;
            public string HeaviestName;
        }

        /// <summary>
        /// Is the player carrying one of these, by PREFAB name?
        ///
        /// The reading behind <see cref="ChallengeDefinition.RequiresItem"/>. Prefab name rather
        /// than Inventory.HaveItem, which compares the localised shared name — the same distinction
        /// the fishing scan makes, and the reward tables are written in prefab names throughout.
        ///
        /// Answers FALSE when there is no player or no inventory, which is the safe direction: the
        /// gate then withholds the task rather than dealing one it cannot vouch for.
        /// </summary>
        private static bool PlayerCarries(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return true;

            try
            {
                var items = Player.m_localPlayer?.GetInventory()?.GetAllItems();
                if (items == null) return false;

                // Alternatives, "A|B": either one carried opens the gate (both storm shields deal
                // the Stormward tasks since 2026-10-05).
                var wanted = new HashSet<string>(NameManifest.Alternatives(prefabName));
                foreach (var item in items)
                {
                    var prefab = item?.m_dropPrefab;
                    if (prefab != null && wanted.Contains(prefab.name)) return true;
                }
            }
            catch
            {
                // Unreadable inventory: withhold rather than guess.
            }

            return false;
        }

        /// <summary>
        /// Reads the inventory for everything the fishing steps ask about.
        ///
        /// There is no fish stat and no trade stat, so matching the PREFAB name is the only honest
        /// measure. It covers every species and both raw and cooked without naming asset data the
        /// assembly cannot verify — the oldest landmine in this mode. The food test keeps the rod
        /// and the bait out: neither is edible.
        ///
        /// Species are counted by distinct prefab, because that is what a species IS here.
        /// </summary>
        private static FishCatch FishHeld(Player player)
        {
            var catch_ = new FishCatch { HeaviestName = string.Empty };

            try
            {
                var items = player.GetInventory()?.GetAllItems();
                if (items == null) return catch_;

                var species = new HashSet<string>();

                foreach (var item in items)
                {
                    if (item?.m_shared == null) continue;

                    var prefab = item.m_dropPrefab;
                    if (prefab == null || prefab.name.IndexOf("Fish", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    // NOT filtered on m_food, which is what broke this: raw fish cannot be eaten in
                    // Valheim, so every fish actually caught scored zero and only cooked ones ever
                    // counted (owner: "catching a fish didn't register"). The food test was there to
                    // exclude the rod and the bait; excluding them by name is what it should always
                    // have done, since neither is a fish.
                    if (IsFishingGear(prefab.name)) continue;

                    catch_.Total += item.m_stack;
                    species.Add(prefab.name);

                    if (prefab.name.IndexOf("Cooked", StringComparison.OrdinalIgnoreCase) >= 0)
                        catch_.Cooked += item.m_stack;

                    if (item.m_shared.m_weight > catch_.Heaviest)
                    {
                        catch_.Heaviest = item.m_shared.m_weight;
                        try { catch_.HeaviestName = Localization.instance.Localize(item.m_shared.m_name); }
                        catch { catch_.HeaviestName = prefab.name; }
                    }
                }

                catch_.Species = species.Count;
            }
            catch
            {
                // A poll that cannot read the inventory reports nothing, not a wrong number.
            }

            return catch_;
        }

        /// <summary>
        /// Tamed creatures penned near the player.
        ///
        /// Counted within a radius rather than world-wide because the step is "a pen of three" —
        /// three boar scattered across the map is not a homestead. The radius is generous enough
        /// for a real enclosure and mean enough to exclude one wandering off.
        /// </summary>
        private static float CountTamedNearby(Player player)
        {
            try
            {
                var all = Character.GetAllCharacters();
                if (all == null) return 0f;

                Vector3 here = player.transform.position;
                int count = 0;

                foreach (var c in all)
                {
                    if (c == null || !c.IsTamed()) continue;
                    if (Vector3.Distance(c.transform.position, here) > TamedPenRadius) continue;
                    count++;
                }

                return count;
            }
            catch
            {
                return 0f;
            }
        }

        private const float TamedPenRadius = 40f;

        /// <summary>Remaining burn time per active food, as of the last poll; see <see cref="PollMeals"/>.</summary>
        private readonly Dictionary<string, float> _foodTimes = new Dictionary<string, float>();
        private bool _foodSeeded;

        /// <summary>
        /// Detects meals actually eaten, by watching the food slots rather than the game's counter.
        ///
        /// Valheim's own FoodEaten stat is incremented on exactly one branch of Player.EatFood —
        /// the one where the meal was REFUSED because all three slots were full and nothing was
        /// depleted enough to replace. Both successful branches return without touching it. So
        /// "Eat 3 meals" measured meals not eaten, and eating normally moved nothing.
        ///
        /// A food's burn time only ever counts DOWN, so a slot whose remaining time went up is a
        /// meal just eaten — and that catches all three cases: a new food, a food replacing a
        /// depleted one, and topping the same food up again. Matched by name rather than slot
        /// index, since an expiring food shifts every index after it.
        /// </summary>
        private void PollMeals()
        {
            var player = Player.m_localPlayer;
            if (player == null) return;

            List<Player.Food> foods;
            try { foods = player.GetFoods(); }
            catch { return; }
            if (foods == null) return;

            int meals = 0;

            foreach (var food in foods)
            {
                if (food == null || string.IsNullOrEmpty(food.m_name)) continue;

                float previous;
                bool known = _foodTimes.TryGetValue(food.m_name, out previous);

                // A whole second of slack: burn time falls every frame, so anything rising past
                // that is an actual meal rather than float noise.
                if (!known || food.m_time > previous + 1f) meals++;

                _foodTimes[food.m_name] = food.m_time;
            }

            // Drop foods that have expired, so eating them again later reads as new.
            var gone = _foodTimes.Keys.Where(name => !foods.Any(f => f != null && f.m_name == name)).ToList();
            foreach (var name in gone) _foodTimes.Remove(name);

            // The first poll of a run establishes what is already burning; a player who loaded in
            // with a full food bar has not just eaten three meals.
            if (!_foodSeeded) { _foodSeeded = true; return; }

            for (int i = 0; i < meals; i++)
                _challenges?.ReportEvent(ChallengeKind.PlayerEvent, "MealEaten");
        }

        /// <summary>
        /// Act II's atmosphere: the Black Forest notices the axe.
        ///
        /// Driven by the lifetime chop count rising, because the mod's only injected hook is
        /// Character.OnDeath and a tree is not a character. See <see cref="ForestWatch"/>.
        /// </summary>
        private void PollForest()
        {
            if (_forest == null || !ActIsBlackForest) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            float? chops = ReadPlayerStat("TreeChops");
            if (chops == null) return;

            try { _forest.OnChopped(player, chops.Value); }
            catch (Exception ex) { LogOnce("forest-watch", ex); }
        }

        /// <summary>
        /// Reports plain facts about the player that the game keeps but never counts.
        ///
        /// Only "have you claimed a bed" so far, which is what makes a bed YOURS — building one and
        /// claiming one are different acts, and the questline was only ever checking the first.
        /// </summary>
        /// <summary>
        /// A raven marks the story's beats — Odin's eyes, come to look at what you did. Pure
        /// flavour: it completes nothing and blocks nothing.
        ///
        /// Sourced from Tutorial.m_ravenPrefab, its REAL home: the raven is a client-side
        /// creature, absent from ZNetScene entirely, which is why the candidate-name probe found
        /// nothing and the old spawn destroyed the bird for lacking a ZDO it never has. No
        /// network view is the correct state for a thing only this player is meant to see.
        ///
        /// Two rules here belong to the GAME rather than to us, and both were paid for by "there
        /// were still 2 hugins most of the time":
        ///
        ///   - Raven is a singleton by CONVENTION. Awake() overwrites the static m_instance
        ///     without destroying the previous bird, and the two places the game spawns one
        ///     (Tutorial.SpawnRaven, GuidePoint.Start) each guard themselves with
        ///     Raven.IsInstantiated(). Instantiating unconditionally left two live Ravens sharing
        ///     one static text list, each running its own CheckSpawn — so both flew in for the
        ///     same line. Destroying OUR previous bird could never have fixed that: the duplicate
        ///     was the game's, and the guard is the whole fix.
        ///   - Position is ignored. Awake() teleports the raven to (0, 100000, 0) and CheckSpawn
        ///     places it near the player once a second — but only when GetBestText() has something
        ///     for it to say. A raven summoned with nothing to say never comes down at all, which
        ///     is why a beat is now a LINE rather than a location.
        ///
        /// Keys are scoped to the run's seed. Raven drops a temp text as soon as
        /// Player.HaveSeenTutorial reports it seen, and that set persists on the character — a
        /// fixed key would let each beat land once per CHARACTER, and the saga is meant to be
        /// played again.
        ///
        /// A spoken beat also feeds the "speak with Hugin" task: Raven.Talk increments the
        /// RavenTalk player stat, which is exactly what that challenge measures.
        /// </summary>
        /// <summary>
        /// Odin's audit, stated once, as a step rather than as decoration.
        ///
        /// The saga's frame is that the ravens are his audit and that the gods keep being in the way
        /// of the answer — but Hugin only ever commented on act transitions, which is the one
        /// moment the player is already being told something. This puts the errand in the chain: the
        /// hunt does not begin until the bird has said why there is a hunt.
        ///
        /// With a FLOOR, because a chain step must never be unfinishable and this one depends on a
        /// prefab the mod does not own. After enough failed attempts the line is delivered plainly and
        /// the step completes regardless: a missing raven costs the staging, not the saga.
        /// </summary>
        private const int RavenErrandAttempts = 20;

        private static readonly string RavenErrand =
            "He did not send you for the antlered one. He sent you to find where the light is going.";

        private bool _ravenErrandDone;
        private int _ravenErrandTries;

        private void PollRavenErrand()
        {
            if (_ravenErrandDone || _challenges == null || !ActIsMeadows) return;
            if (Player.m_localPlayer == null) return;

            bool wanted = _challenges.Tracks.Any(t =>
                t.Current != null && !t.Blocked &&
                t.Current.Def.Kind == ChallengeKind.PlayerEvent &&
                t.Current.Def.Param == SagaNames.RavenHeard);

            if (!wanted) return;

            _ravenErrandTries++;
            bool spoken = TrySpawnRaven("errand", RavenErrand);

            if (!spoken && _ravenErrandTries < RavenErrandAttempts) return;

            if (!spoken)
            {
                // Message, not Announce. Announce reaches the console and the log - neither of which
                // a player is looking at - so on the frame no raven could be found, the line that
                // tells you what you were actually sent here to do was delivered to nobody.
                Debug.Log("[ICanShowYouTheWorld] Raven errand: no raven available, delivering it plainly.");
                Message(RavenErrand);
            }

            _ravenErrandDone = true;
            _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.RavenHeard);
        }

        /// <summary>True while the daylight-kill step is the one in play.</summary>
        private bool DayDeerKillWanted =>
            _challenges != null && _challenges.Tracks.Any(t =>
                t.Current != null && !t.Blocked &&
                t.Current.Def.Kind == ChallengeKind.KillPrefab &&
                t.Current.Def.Param == DeerHerd.DayDeerKillName);

        /// <summary>Returns true when a line was actually put over a raven's head.</summary>
        private bool TrySpawnRaven(string beat, string text)
        {
            try
            {
                if (!Raven.IsInstantiated())
                {
                    var prefab = Tutorial.instance != null ? Tutorial.instance.m_ravenPrefab : null;
                    if (prefab == null) return false;

                    UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
                }

                if (string.IsNullOrEmpty(text)) return false;

                // munin:false — Hugin is the one who explains things, and Munin's texts are only
                // shown by a raven whose own m_isMunin matches. label:"" keeps this to a line over
                // the bird's head; a label opens the parchment reader on top of the moment it is
                // commenting on.
                Raven.AddTempText($"icsytw_{_rngSeed}_{beat}", "Hugin", text, string.Empty, false);

                // And into the record. Every other speaking part in the saga lands on the HEARD page
                // and Hugin did not, which made HIS lines the only ones that could be lost for good -
                // the act's opening errand and every recipe announcement among them. Recorded on the
                // success path only, because the fallbacks below route through Message, which records
                // for itself; the transcript dedupes on speaker AND text, so it would keep both.
                SagaTranscript.Record("Hugin", text);
                return true;
            }
            catch (Exception ex) { LogOnce("raven", ex); return false; }
        }

        /// <summary>
        /// Re-asserts dev god mode on the LIVE player, once a second, while the service says it
        /// is on.
        ///
        /// The real flag lives on the Player instance; the service caches a bool; nothing synced
        /// them across a player change. Die or relog and the fresh Player spawned MORTAL while
        /// everything reported god — and the toggle key, reading the stale true, turned god OFF
        /// when pressed to fix it. The owner met this as "I think I died in god mode."
        ///
        /// Idempotent push rather than divergence detection: SetGodMode(true) on a player already
        /// in god mode is free, and a reassertion loop cannot itself drift.
        /// </summary>
        private void ReassertDevGod()
        {
            if (!DevMode) return;

            try
            {
                var combat = ModBootstrap.GetService<ICombatService>();
                if (combat != null && combat.GodMode) combat.SetGodMode(true);
            }
            catch (Exception ex) { LogOnce("dev-god-reassert", ex); }
        }

        private void PollPlayerState()
        {
            if (_challenges == null) return;

            try
            {
                PollCorpse(Player.m_localPlayer);

                var profile = Game.instance?.GetPlayerProfile();
                if (profile != null && profile.HaveCustomSpawnPoint())
                    _challenges.ReportMeasure(ChallengeKind.PlayerState, "SpawnPointSet", 1f);

                var player = Player.m_localPlayer;
                if (player == null) return;

                // Comfort is the game's own measure of how much of a HOME a shelter is: a fire, a
                // bed, a chair, a table, each adding one under a roof. Valheim never puts a quest
                // on it, so most players never learn the system exists.
                _challenges.ReportMeasure(ChallengeKind.PlayerState, "Comfort", player.GetComfortLevel());

                // Three foods at once is roughly triple the health of one, and is the single most
                // useful thing a new player can learn before the Black Forest.
                var foods = player.GetFoods();
                if (foods != null)
                    _challenges.ReportMeasure(ChallengeKind.PlayerState, "FoodSlotsFilled", foods.Count);

                _challenges.ReportMeasure(ChallengeKind.PlayerState, "TamedNearby", CountTamedNearby(player));
                var fish = FishHeld(player);
                _challenges.ReportMeasure(ChallengeKind.PlayerState, "FishHeld", fish.Total);
                _challenges.ReportMeasure(ChallengeKind.PlayerState, "CookedFishHeld", fish.Cooked);

                ReportSkillLevels(player);

                PollStormward(player);

                PollHearthRecords(player);
            }
            catch
            {
                // Cosmetic to miss a poll; the next one will catch it.
            }
        }

        /// <summary>
        /// Keeps Thjalfi standing while he is wanted, and raises the Storm-Anvil when he is paid.
        /// </summary>
        /// <remarks>
        /// The altar is instantiated HERE rather than inside Thjalfi, because this is the class that
        /// can reach the prefab (through SagaItems, which finds it by its Incinerator component) and
        /// the class that must claim it. Claiming matters: the built-piece scan tests
        /// <c>Piece.IsCreator()</c> on purpose, to exclude world ruins and other players' houses, so
        /// an altar raised by a ghost would satisfy nothing unless the ghost raises it in the player's
        /// name. Which, in the fiction, is exactly what he is doing.
        ///
        /// He is NOT dismissed once it stands. The point of him is that the altar has somebody at it -
        /// a place with a person in it, rather than a machine in a field - and his last line is only
        /// reachable if he is still there to say it. He goes when the act does.
        /// </remarks>
        private void PollThjalfi(Player player)
        {
            if (_thjalfi == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;

                bool wanted = StepPredicates.Thjalfi(tracks) || _anvilRaised;
                var phase = StepPredicates.ThjalfiPayment(tracks) ? Thjalfi.Phase.Pay
                          : StepPredicates.ThjalfiFind(tracks) ? Thjalfi.Phase.Find
                          : Thjalfi.Phase.Done;

                // The weather gates FINDING him, not knowing him. Once the Find step is behind the
                // player he stands whatever the sky is doing - because the whole craft track now sits
                // behind him, and a dry spell that stalls an act is a worse bargain than a mystery
                // that happens once. The rain is the introduction, not the relationship.
                bool metHim = phase != Thjalfi.Phase.Find;

                bool spoken, paid;
                _thjalfi.Tick(player, phase, wanted, IsRaining || metHim, out spoken, out paid);
                RefreshNpcPin(PinThjalfi, wanted, _thjalfi.Spot(), "Thjalfi");

                if (spoken)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.ThjalfiFound);
                    Message("He has been waiting a long time. He wants stone, and one of the lights.");
                }

                if (paid)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.ThjalfiPaid);
                    RaiseStormAnvil(player);
                }
            }
            catch (Exception ex)
            {
                LogOnce("thjalfi", ex);
            }
        }

        /// <summary>
        /// The thane: standing by day once the bed is claimed, and in every act after the first.
        /// </summary>
        /// <remarks>
        /// WANTED once <c>mq-bed</c> is behind the player, or while his own step is live - and in
        /// any act past the Meadows, because StepDone reads the CURRENT act's chains and Act I's bed
        /// step is not in Act II's. Past the Meadows the bed was necessarily claimed long ago.
        ///
        /// The phase is the way's state, not the step's. Choose with no way held (whether or not
        /// the step is done: a player who declined can come back), Teach while a rung is due,
        /// otherwise Idle.
        ///
        /// Speaking completes <c>mq-thane</c> whatever is chosen, so the HEARTH chain never waits on
        /// a decision the design lets the player refuse.
        /// </remarks>
        private void PollThane(Player player)
        {
            if (_thane == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;

                bool wanted = !ActIsMeadows
                              || StepPredicates.StepDone(tracks, "mq-bed")
                              || StepPredicates.Thane(tracks);

                var cls = ClassLadder.Find(_classId);
                bool due = cls != null && ClassDue().Any();
                var phase = cls == null ? Thane.Phase.Choose
                          : due ? Thane.Phase.Teach
                          : Thane.Phase.Idle;

                bool exhausted = cls != null && _boons != null &&
                                 ClassLadder.NextThreshold(cls, _boons.DefeatedBosses,
                                                           _boons.Held.Select(h => h.Def.Id)) == null;

                bool spoken, taught, respec;
                _thane.Tick(player, phase, exhausted, cls != null, wanted, !IsNight,
                            out spoken, out taught, out respec);
                RefreshNpcPin(PinThane, wanted, _thane.Spot(), "The thane");

                // Before `spoken`: laying the way down is what makes the card's "no way held" true,
                // and LayDownWay opens the card itself, so the spoken branch below only restarts its
                // clock. A respec with no way held cannot be raised (ThaneTalk gates it), but the
                // guard is here too because the flag and the way are read a tick apart.
                if (respec && _classId != null) LayDownWay();

                if (spoken)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.ThaneFound);
                    if (_classId == null) OpenClassCard();
                }

                if (taught)
                {
                    int learned = LearnDueClassBoons();
                    if (learned > 0)
                        Debug.Log($"[ICanShowYouTheWorld] The thane taught {learned} of the {cls?.Display} way's boons.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("thane", ex);
            }
        }

        /// <summary>
        /// The barrow-keeper: standing at the nearest burial chamber's door from the moment cores
        /// have been taken (<c>bf-crypt</c> done) until the run ends.
        /// </summary>
        /// <remarks>
        /// Polled in every act past the Meadows, like the thane, because StepDone reads only the
        /// current act's chains: past Act II the cores were necessarily taken long ago. After the
        /// Elder he has one remark and then an idle line.
        /// </remarks>
        private void PollBarrowKeeper(Player player)
        {
            if (_keeper == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;
                bool pastForest = _actIndex >= 2;
                bool wanted = !ActIsMeadows &&
                              (pastForest || StepPredicates.Keeper(tracks) || StepPredicates.StepDone(tracks, "bf-crypt"));

                var phase = StepPredicates.KeeperFind(tracks) ? BarrowKeeper.Phase.Speak
                          : StepPredicates.KeeperPayment(tracks) ? BarrowKeeper.Phase.Pay
                          : pastForest ? BarrowKeeper.Phase.After
                          : BarrowKeeper.Phase.Idle;

                bool spoken, paid;
                _keeper.Tick(player, phase, wanted, out spoken, out paid);
                RefreshNpcPin(PinKeeper, wanted, _keeper.Spot(), BarrowKeeper.KeeperName);

                if (spoken && phase == BarrowKeeper.Phase.Speak)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.KeeperFound);
                    Message("He wants one of the couriers' lights carried down to him.");
                }

                if (paid)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.KeeperPaid);
                    Debug.Log("[ICanShowYouTheWorld] The barrow-keeper took a light; the Stormsworn helm is taught.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("keeper", ex);
            }
        }

        /// <summary>
        /// Haldor's Act II voice: attached while Act II is current, detached otherwise; and his ask
        /// completes when the run's key appears in the world.
        /// </summary>
        private void PollHaldor(Player player)
        {
            try
            {
                bool actTwo = _active && _actIndex == 1;
                string key = SagaNames.HaldorKey(_rngSeed);
                bool askLive = actTwo && _challenges != null && StepPredicates.HaldorAsk(_challenges.Tracks);
                _haldor.Tick(player, actTwo, TraderVoice.KeySet(key), key, askLive);

                if (askLive && TraderVoice.KeySet(key))
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.HaldorTold);
                    Debug.Log("[ICanShowYouTheWorld] Haldor took the troll's head and told where the couriers go.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("haldor", ex);
            }
        }

        /// <summary>
        /// The drowned one: at the sunken crypt from the moment the scrap step is current until he
        /// has been let go. Act III only.
        /// </summary>
        private void PollDrownedOne(Player player)
        {
            if (_drowned == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;
                // From his own step on - not from the scrap step, where he would have had nothing true
                // to say ("make the coat first" before any coat was mentioned).
                bool reached = StepPredicates.DrownedFind(tracks) || StepPredicates.StepDone(tracks, "sw-drowned");
                bool wanted = ActIsSwamp && reached && !StepPredicates.StepDone(tracks, "sw-letgo");

                var phase = StepPredicates.DrownedFind(tracks) ? DrownedOne.Phase.Speak
                          : StepPredicates.DrownedLetGo(tracks) ? DrownedOne.Phase.LetGo
                          : DrownedOne.Phase.Wait;

                var was = _drowned.Current;
                bool spoken;
                _drowned.Tick(player, phase, wanted, out spoken);
                RefreshNpcPin(PinDrowned, wanted, _drowned.Spot(), DrownedOne.DrownedName);

                if (spoken && phase == DrownedOne.Phase.Speak)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.DrownedFound);
                    Message("He gave you what he wore. Make it at an improved forge.");
                }

                if (wanted && phase == DrownedOne.Phase.LetGo && was != DrownedOne.Phase.LetGo)
                    Message("The drowned one is waiting at the crypt. He asked to be let go.");
            }
            catch (Exception ex)
            {
                LogOnce("drowned", ex);
            }
        }

        /// <summary>Releases the drowned one's light once it is dark, where he fell.</summary>
        private void PollDrownedLight()
        {
            if (_drownedLightAt == null || !IsNight) return;

            // Only where the player can see it: a light made in an unloaded zone is gone at once.
            var player = Player.m_localPlayer;
            if (player == null || Vector3.Distance(player.transform.position, _drownedLightAt.Value) > 60f) return;

            try
            {
                _lights?.Release(_drownedLightAt.Value, 120f, "A Kept Light");
                Message("The light he kept rises out of the water.");
            }
            catch (Exception ex) { LogOnce("drowned-light", ex); }
            _drownedLightAt = null;
        }

        /// <summary>The Bog Witch's Act III voice, and her proximity step.</summary>
        private void PollWitch(Player player)
        {
            try
            {
                var tracks = _challenges?.Tracks;
                bool reforged = tracks != null && StepPredicates.StepDone(tracks, "sw-reforge");
                // Her act, OR one of her steps still live: MARSH is a third track and carries into the
                // next act unfinished, and a step that needs her must not strand there.
                bool wanted = _active && (ActIsSwamp || (tracks != null &&
                              (StepPredicates.WitchFind(tracks) || StepPredicates.StepLive(tracks, "sw-reforge"))));
                // The reforge is offered only while its step is live: before, it is not yet asked of
                // the player; after, the hover would outlive its answer.
                _witch.AltHover = tracks != null && StepPredicates.StepLive(tracks, "sw-reforge") ? "Reforge the Stormward" : null;
                _witch.Tick(player, wanted, reforged, null, false);

                if (_witch.Near && tracks != null && StepPredicates.WitchFind(tracks))
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.WitchMet);
                    Message("She has lived in the marsh longer than anything in it has been dead.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("witch", ex);
            }
        }

        /// <summary>The Bog Witch's alt action: the Stormward, ten iron, ten ancient bark - the Ironbound Stormward.</summary>
        private bool ReforgeAtWitch(Humanoid user)
        {
            var player = user as Player;
            var inv = player?.GetInventory();
            if (inv == null) return false;

            if (!BogWitchVoice.ReforgePrice.All(p => inv.CountItems(p.token) >= p.amount))
            {
                _witch.SayBubble(BogWitchVoice.ReforgeShortLine);
                return true;
            }

            // The shield first, by the item itself: unequipped before it goes, or the hand keeps a
            // reference to an item that is no longer in the pack.
            var shield = inv.GetAllItems().FirstOrDefault(i => i?.m_shared != null && i.m_shared.m_name == SagaItems.StormwardName);
            if (shield == null)
            {
                _witch.SayBubble(BogWitchVoice.ReforgeShortLine);
                return true;
            }
            if (player.IsItemEquiped(shield)) player.UnequipItem(shield, false);
            inv.RemoveItem(shield);

            foreach (var p in BogWitchVoice.ReforgePrice.Where(p => p.token != SagaItems.StormwardName))
                inv.RemoveItem(p.token, p.amount);

            GrantItem(SagaItems.IronboundPrefab, 1);
            _witch.SayBubble(BogWitchVoice.ReforgeLine);
            Debug.Log("[ICanShowYouTheWorld] The Bog Witch reforged the Stormward into the Ironbound Stormward.");
            return true;
        }

        /// <summary>" (1/1 Stormward, 4/10 iron, 0/10 ancient bark)" for the witch's alt hover.</summary>
        private static string ReforgeProgress(Player player)
        {
            var inv = player?.GetInventory();
            if (inv == null) return string.Empty;
            return " (" + string.Join(", ", BogWitchVoice.ReforgePrice
                .Select(p => $"{Mathf.Min(inv.CountItems(p.token), p.amount)}/{p.amount} {p.label}").ToArray()) + ")";
        }

        /// <summary>
        /// The frozen one: at the treeline from the moment the mountains are reached, in every act
        /// after. Ice until a fire burns within reach of him; then he talks.
        /// </summary>
        private void PollFrozenOne(Player player)
        {
            if (_frozenOne == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;
                bool pastMountain = _actIndex >= 4;
                bool wanted = _actIndex >= 3 &&
                              (pastMountain || StepPredicates.Frozen(tracks) || StepPredicates.StepDone(tracks, "mt-arrive"));

                Vector3? at = _frozenOne.Position() ?? _frozenOne.Spot();
                bool near = at != null && Vector3.Distance(player.transform.position, at.Value) < 40f;
                var phase = StepPredicates.FrozenWake(tracks)
                              ? (near && FrozenOne.FireNear(at.Value) ? FrozenOne.Phase.Waking : FrozenOne.Phase.Frozen)
                          : StepPredicates.FrozenPayment(tracks) ? FrozenOne.Phase.Pay
                          : pastMountain ? FrozenOne.Phase.After
                          : StepPredicates.StepDone(tracks, "mt-egg") ? FrozenOne.Phase.Idle
                          : FrozenOne.Phase.Between;

                bool woken, paid;
                _frozenOne.Tick(player, phase, wanted, out woken, out paid);
                RefreshNpcPin(PinFrozen, wanted, _frozenOne.Spot(), FrozenOne.FrozenName);

                // Not gated on the phase AT POLL TIME: he only raises "woken" from the Waking phase, and
                // a fire that went out between the Use and this poll must not eat his first speech.
                if (woken && StepPredicates.FrozenWake(tracks))
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.FrozenWoken);
                    Message("He wants to hold a dragon egg before he believes the light is gone.");
                }
                if (paid)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.FrozenPaid);
                    Debug.Log("[ICanShowYouTheWorld] The frozen one took the egg; the Stormsworn greaves are taught.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("frozen", ex);
            }
        }

        /// <summary>
        /// Hildir's Act IV voice, her proximity step, and her own chest quest: the Howling Cavern
        /// chest's key is read off her give entries the first time she is near, and the step completes
        /// when the world has that key.
        /// </summary>
        private void PollHildir(Player player)
        {
            try
            {
                var tracks = _challenges?.Tracks;
                bool plains = _actIndex >= 4;
                bool returned = tracks != null && StepPredicates.StepDone(tracks, plains ? "st-chest" : "pk-chest");
                // Acts IV and V, OR one of her steps still live: PEAK and STEADING carry unfinished.
                bool wanted = _active && (_actIndex == 3 || _actIndex == 4 || (tracks != null &&
                              (StepPredicates.HildirFind(tracks) || StepPredicates.HildirChest(tracks) ||
                               StepPredicates.HildirTowerChest(tracks))));
                int talkAct = plains ? 4 : 3;
                if (_hildirTalkAct != talkAct)
                {
                    _hildirTalkAct = talkAct;
                    if (plains) _hildir.SetTalk(HildirVoice.PlainsTalk, HildirVoice.PlainsTalkAfter);
                    else _hildir.SetTalk(HildirVoice.Talk, HildirVoice.TalkAfter);
                }
                _hildir.Tick(player, wanted, returned, null, false);

                if (tracks == null || !wanted) return;

                if (_hildir.Near && StepPredicates.HildirFind(tracks))
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.HildirMet);
                    Message("She keeps her camp where it is warm. Something of hers is up in the cold.");
                }

                if (_hildirChestKey == null && _hildir.Attached)
                {
                    var chest = HildirVoice.CavernChest(_hildir.VanillaGives);
                    if (chest != null)
                    {
                        _hildirChestKey = chest.m_setsGlobalKey;
                        Debug.Log($"[ICanShowYouTheWorld] Hildir's Howling Cavern chest: '{chest.m_prefab.name}', key '{_hildirChestKey}'.");
                    }
                    else if (!_hildirChestMissingLogged)
                    {
                        _hildirChestMissingLogged = true;
                        Debug.LogError("[ICanShowYouTheWorld] Hildir's give entries name no Howling Cavern chest - " +
                                       "pk-chest cannot complete. See the 'Hildir accepts' lines.");
                    }
                }

                if (_hildirChestKey != null && StepPredicates.HildirChest(tracks) && TraderVoice.KeySet(_hildirChestKey))
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.HildirChest);
                    Message("Hildir has her chest back. The cold gave it up.");
                }

                // Her last chest, from the Sealed Tower (Act V's STEADING).
                if (_hildirTowerKey == null && _hildir.Attached)
                {
                    var tower = HildirVoice.TowerChest(_hildir.VanillaGives);
                    if (tower != null)
                    {
                        _hildirTowerKey = tower.m_setsGlobalKey;
                        Debug.Log($"[ICanShowYouTheWorld] Hildir's Sealed Tower chest: '{tower.m_prefab.name}', key '{_hildirTowerKey}'.");
                    }
                    else if (!_hildirTowerMissingLogged && StepPredicates.HildirTowerChest(tracks))
                    {
                        _hildirTowerMissingLogged = true;
                        Debug.LogError("[ICanShowYouTheWorld] Hildir's give entries name no Sealed Tower chest - " +
                                       "st-chest cannot complete. See the 'Hildir accepts' lines.");
                    }
                }

                if (_hildirTowerKey != null && StepPredicates.HildirTowerChest(tracks) && TraderVoice.KeySet(_hildirTowerKey))
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.HildirTowerChest);
                    Message("Hildir has the last of her things. The tower gave it up.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("hildir", ex);
            }
        }

        /// <summary>
        /// The harvester: at a plains stone ring from the moment the plains are reached, in every act
        /// after. Wants to see someone eat from the field.
        /// </summary>
        private void PollHarvester(Player player)
        {
            if (_harvester == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;
                bool pastPlains = _actIndex >= 5;
                bool wanted = _actIndex >= 4 &&
                              (pastPlains || StepPredicates.Harvester(tracks) || StepPredicates.StepDone(tracks, "pl-arrive"));

                // After Yagluth: his defeat key, since Yagluth is usually the last god and the act
                // index does not move past the final act.
                bool yagluthDown = false;
                try { yagluthDown = ZoneSystem.instance != null && ZoneSystem.instance.GetGlobalKey("defeated_goblinking"); } catch { }

                var phase = StepPredicates.HarvesterFind(tracks) ? Harvester.Phase.Speak
                          : StepPredicates.HarvesterAsk(tracks) ? Harvester.Phase.Ask
                          : (pastPlains || yagluthDown) ? Harvester.Phase.After
                          : Harvester.Phase.Idle;

                bool fed = PlainsMeal.FullPlainsTable(FoodPrefabs(player));

                bool spoken, fedNow;
                _harvester.Tick(player, phase, fed, wanted, out spoken, out fedNow);
                RefreshNpcPin(PinHarvester, wanted, _harvester.Spot(), Harvester.HarvesterName);

                if (spoken && phase == Harvester.Phase.Speak)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.HarvesterFound);
                    Message("He wants to see someone eat from the field.");
                }
                if (fedNow && phase == Harvester.Phase.Ask)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.HarvesterFed);
                    Debug.Log("[ICanShowYouTheWorld] The harvester saw someone eat from the field; the Stormsworn mantle is taught.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("harvester", ex);
            }
        }

        /// <summary>
        /// The lantern-keeper: at a dvergr site from the moment the Mistlands are reached, in every act
        /// after. His ask - set one light free - can only be paid at night.
        /// </summary>
        private void PollLanternKeeper(Player player)
        {
            if (_lantern == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;
                bool pastMist = _actIndex >= 6;
                bool wanted = _actIndex >= 5 &&
                              (pastMist || StepPredicates.Lantern(tracks) || StepPredicates.StepDone(tracks, "mi-arrive"));

                bool queenDown = false;
                try { queenDown = ZoneSystem.instance != null && ZoneSystem.instance.GetGlobalKey("defeated_queen"); } catch { }

                var phase = StepPredicates.LanternFind(tracks) ? LanternKeeper.Phase.Speak
                          : StepPredicates.LanternFree(tracks) ? LanternKeeper.Phase.Free
                          : (pastMist || queenDown) ? LanternKeeper.Phase.After
                          : LanternKeeper.Phase.Idle;

                bool spoken;
                Vector3? freedAt;
                _lantern.Tick(player, phase, IsNight, wanted, out spoken, out freedAt);
                RefreshNpcPin(PinLantern, wanted, _lantern.Spot(), LanternKeeper.KeeperName);

                if (spoken && phase == LanternKeeper.Phase.Speak)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.LanternFound);
                    Message("He wants one light set free, after dark.");
                }
                if (freedAt != null && StepPredicates.LanternFree(tracks))
                {
                    // A rising light that is never an item: let go, not handed back to be taken again.
                    try { RisingLight.At(freedAt.Value + Vector3.up * 2f); }
                    catch (Exception ex) { LogOnce("lantern-release", ex); }
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.LightFreed);
                    Message("The light rises into the mist and is gone.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("lantern", ex);
            }
        }

        /// <summary>
        /// The charred one: waiting where the player came ashore, from the moment the Ashlands are
        /// reached. His pyre - a fire beside him - takes the bow, flametal and three lights.
        /// </summary>
        private void PollCharredOne(Player player)
        {
            if (_charred == null || _challenges == null) return;

            try
            {
                if (_charred.FlametalToken == null) _charred.FlametalToken = ResolveFlametal();

                var tracks = _challenges.Tracks;
                bool pastAsh = _actIndex >= 7;
                bool wanted = _actIndex >= 6 &&
                              (pastAsh || StepPredicates.CharredFind(tracks) || StepPredicates.StepDone(tracks, "as-arrive"));

                bool faderDown = false;
                try { faderDown = ZoneSystem.instance != null && ZoneSystem.instance.GetGlobalKey("defeated_fader"); } catch { }

                var phase = StepPredicates.CharredFind(tracks) ? CharredOne.Phase.Speak
                          : StepPredicates.StepLive(tracks, "as-lastlight") ? CharredOne.Phase.Pyre
                          : (pastAsh || faderDown) ? CharredOne.Phase.After
                          : CharredOne.Phase.Idle;

                Vector3? at = _charred.Position() ?? _charred.Spot();
                bool fire = phase == CharredOne.Phase.Pyre && at != null &&
                            Vector3.Distance(player.transform.position, at.Value) < 40f && FrozenOne.FireNear(at.Value);

                bool spoken, burned;
                _charred.Tick(player, phase, fire, wanted, out spoken, out burned);
                RefreshNpcPin(PinCharred, wanted, _charred.Spot(), CharredOne.CharredName);

                if (spoken && phase == CharredOne.Phase.Speak)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.CharredFound);
                    Message("A fire beside him: the bow, flametal and three lights. Let it burn.");
                }
                if (burned)
                {
                    GrantItem(SagaItems.LastLightPrefab, 1);
                    Message("Last Light. The light that strung it is in it now, spent.");
                    Debug.Log("[ICanShowYouTheWorld] The charred one's pyre made Last Light.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("charred", ex);
            }
        }

        // --- The charred one's afterword (owner, 2026-10-06: "keep him standing for his last line.
        //     Someone might find him"). See Afterword. ---

        private Afterword _afterword;
        private string _afterwordLoadedFor;
        private bool _afterwordHeard;
        private float _afterwordTimer;

        /// <summary>A won run with Fader down leaves him standing where he waited: saved on the character.</summary>
        private void SaveAfterword()
        {
            try
            {
                var player = Player.m_localPlayer;
                var spot = _charred?.Spot();
                bool faderDown = false;
                try { faderDown = ZoneSystem.instance != null && ZoneSystem.instance.GetGlobalKey("defeated_fader"); } catch { }
                string world = WorldIdentifier();

                if (player == null || world == null || !Afterword.ShouldSave(won: true, faderDown, spot.HasValue)) return;

                PermanentRecord.SetCharredAfter(player,
                    new Afterword { World = world, X = spot.Value.x, Y = spot.Value.y, Z = spot.Value.z }.Encode());
                _afterwordLoadedFor = null;   // re-read on the next idle tick
                Debug.Log($"[ICanShowYouTheWorld] The charred one stays at the landing for his last line: {spot.Value:0.0}.");
            }
            catch (Exception ex) { LogOnce("afterword-save", ex); }
        }

        /// <summary>A new saga starts clean: no old afterword lingers into it.</summary>
        private void ForgetAfterword()
        {
            try { PermanentRecord.SetCharredAfter(Player.m_localPlayer, null); }
            catch (Exception ex) { LogOnce("afterword-forget", ex); }
            _afterword = null;
            _afterwordLoadedFor = null;
            _afterwordHeard = false;
        }

        /// <summary>
        /// While no run is live: he stands at his saved spot in his own world, in his "after" phase, with no map
        /// pin. Once his last line is heard the saved spot is forgotten: he stays for the rest of this visit and
        /// does not come back. His body is never saved into the world (SagaSpeaker makes it non-persistent).
        /// </summary>
        private void TickAfterword(float dt)
        {
            _afterwordTimer += dt;
            if (_afterwordTimer < 1f) return;
            _afterwordTimer = 0f;

            try
            {
                var player = Player.m_localPlayer;
                string world = WorldIdentifier();
                if (player == null || world == null || _charred == null) return;

                string loadedFor = world + "/" + player.GetPlayerName();
                if (_afterwordLoadedFor != loadedFor)
                {
                    _afterwordLoadedFor = loadedFor;
                    _afterwordHeard = false;
                    _afterword = Afterword.Decode(PermanentRecord.GetCharredAfter(player));
                    _charred.Reset();
                    if (_afterword != null) _charred.PlaceAt(new Vector3(_afterword.X, _afterword.Y, _afterword.Z));
                }

                if (!Afterword.Stands(_afterword, world, _active)) return;

                bool spoken, burned;
                _charred.Tick(player, CharredOne.Phase.After, false, true, out spoken, out burned);

                if (_charred.AfterSaid && !_afterwordHeard)
                {
                    _afterwordHeard = true;
                    PermanentRecord.SetCharredAfter(player, null);
                    Debug.Log("[ICanShowYouTheWorld] The charred one has said his last line; he will not wait again.");
                }
            }
            catch (Exception ex) { LogOnce("afterword", ex); }
        }

        /// <summary>
        /// The game's flametal, by shared name: the Ashlands made it 'FlametalNew' and older builds
        /// call it 'Flametal'. Resolved from ObjectDB rather than guessed, and logged once.
        /// </summary>
        private string ResolveFlametal()
        {
            var odb = ObjectDB.instance;
            if (odb == null) return null;
            foreach (var name in new[] { "FlametalNew", "Flametal" })
            {
                var drop = odb.GetItemPrefab(name)?.GetComponent<ItemDrop>();
                var shared = drop?.m_itemData?.m_shared;
                if (shared == null) continue;
                if (!_flametalLogged)
                {
                    _flametalLogged = true;
                    Debug.Log($"[ICanShowYouTheWorld] Flametal for the charred one's pyre: '{name}' ('{shared.m_name}').");
                }
                return shared.m_name;
            }
            if (!_flametalLogged)
            {
                _flametalLogged = true;
                Debug.LogError("[ICanShowYouTheWorld] No flametal item found ('FlametalNew' or 'Flametal') - the pyre cannot be paid.");
            }
            return null;
        }

        /// <summary>While the Borrowed Light is equipped, a warm point light rides on the player.</summary>
        private void PollBorrowedLight(Player player)
        {
            try
            {
                bool equipped = false;
                var items = player?.GetInventory()?.GetEquippedItems();
                if (items != null)
                    foreach (var i in items)
                        if (i?.m_shared != null && i.m_shared.m_name == SagaItems.BorrowedLightName) { equipped = true; break; }

                if (!equipped || player == null) { ClearBorrowedGlow(); return; }
                if (_borrowedGlow != null) return;

                _borrowedGlow = new GameObject("saga_borrowed_light");
                _borrowedGlow.transform.SetParent(player.transform, false);
                _borrowedGlow.transform.localPosition = new Vector3(0f, 2.2f, 0f);
                var light = _borrowedGlow.AddComponent<Light>();
                light.type = LightType.Point;
                light.range = 12f;
                light.intensity = 1.2f;
                light.color = new Color(1.0f, 0.9f, 0.7f);
                light.shadows = LightShadows.None;
            }
            catch (Exception ex) { LogOnce("borrowed-light", ex); }
        }

        private void ClearBorrowedGlow()
        {
            try { if (_borrowedGlow != null) UnityEngine.Object.Destroy(_borrowedGlow); } catch { }
            _borrowedGlow = null;
        }

        /// <summary>The steading's feast: a full table with something from the field, at home.</summary>
        private void PollFeast(Player player)
        {
            try
            {
                if (_challenges == null || !StepPredicates.SteadingFeast(_challenges.Tracks)) return;
                if (!player.IsSafeInHome()) return;

                var foods = FoodPrefabs(player);
                if (!PlainsMeal.FullPlainsTable(foods)) return;

                Debug.Log("[ICanShowYouTheWorld] The feast: " + string.Join(", ", foods) + ", at home.");
                _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.SteadingFeast);
                Message("A full table, in a house you built, with bread from your own field.");
            }
            catch (Exception ex)
            {
                LogOnce("feast", ex);
            }
        }

        /// <summary>What the player has eaten, as prefab names (Player.Food.m_name).</summary>
        private static List<string> FoodPrefabs(Player player)
        {
            var names = new List<string>();
            try
            {
                var foods = player?.GetFoods();
                if (foods != null) foreach (var f in foods) if (f != null) names.Add(f.m_name);
            }
            catch { }
            return names;
        }

        // The saga's people on the map. See SagaPins for why they are never saved.
        private const string PinHarvester = "harvester";
        private const string PinLantern = "lantern";
        private const string PinCharred = "charred";
        private const string PinFrozen = "frozen";
        private const string PinDrowned = "drowned";
        private const string PinKeeper = "keeper";
        private const string PinThane = "thane";
        private const string PinThjalfi = "thjalfi";
        private const string PinShade = "shade";

        /// <summary>
        /// One actor's pin: up while the questline WANTS them and their spot is known, down
        /// otherwise. Driven from each actor's own poll with the same <c>wanted</c> that stands them
        /// up, so the pin and the person cannot disagree about whether there is anybody to find.
        /// The day/rain/night gates are deliberately NOT part of it - those are the strip's to say.
        /// </summary>
        private static void RefreshNpcPin(string id, bool wanted, Vector3? spot, string name)
        {
            if (wanted && spot != null) SagaPins.Show(id, spot.Value, name);
            else SagaPins.Hide(id);
        }

        /// <summary>Puts the Storm-Anvil down at Thjalfi's feet, in the player's name.</summary>
        private void RaiseStormAnvil(Player player)
        {
            var prefab = _items?.StormAnvilPrefab();
            if (prefab == null)
            {
                Message("The sky did not answer. (No altar prefab \u2014 see the log.)");
                Debug.LogError("[ICanShowYouTheWorld] Thjalfi was paid but no Incinerator prefab exists to raise.");
                return;
            }

            // Thjalfi picks the spot: he knows where he is standing and which way the sea is, and
            // both matter. See Thjalfi.AltarSpot for what the old one-liner here got wrong.
            Vector3 at = _thjalfi != null
                ? _thjalfi.AltarSpot()
                : player.transform.position + player.transform.forward * 3f;

            var raised = UnityEngine.Object.Instantiate(prefab, at, Quaternion.identity);
            if (raised == null)
            {
                Debug.LogError("[ICanShowYouTheWorld] The Storm-Anvil would not instantiate.");
                return;
            }

            var piece = raised.GetComponent<Piece>();
            var profile = Game.instance?.GetPlayerProfile();
            if (piece != null && profile != null)
                piece.SetCreator(profile.GetPlayerID(), default(Splatform.PlatformUserID));

            _anvilRaised = true;
            SaveState();

            Message("The sky comes down once, and leaves something standing. The Storm-Anvil is yours.");
            Debug.Log($"[ICanShowYouTheWorld] Thjalfi raised the Storm-Anvil at {at:0.0}.");
        }

        /// <summary>
        /// True once Thjalfi has raised the altar this run. Persisted, and it is what keeps him
        /// standing beside it afterwards.
        /// </summary>
        private bool _anvilRaised;

        /// <summary>
        /// Counts a kill as Thor's bow's, when it provably was.
        /// </summary>
        /// <remarks>
        /// The injected death hook hands over the victim and nothing else, so the evidence comes from
        /// the victim's own last hit - <c>Character.m_lastHit</c>, a HitData the game fills in on the
        /// way down: the attacker is the local player and the skill is Bows. The shield's own
        /// discharge is a Blocking-skill hit, so the two saga items cannot be confused.
        ///
        /// Which bow is the part HitData cannot say. It used to be read from LIGHTNING in the hit,
        /// which no other bow does - and which Thor's bow stops doing the moment a Hunter turns it to
        /// fire or frost, so their kills went uncounted (review, 2026-10-05). Now the bow is known
        /// from its arrows: lightning still counts, and so does any Bows kill within a few seconds of
        /// a storm arrow leaving the string (<see cref="StormBowCredit"/>). Never "was the player
        /// holding the bow when something died", which would credit a wolf's kill to the archer
        /// standing next to it - a counter that lies is worse than one that is missing.
        /// </remarks>
        private void CountThorsBowKill(Character victim)
        {
            var player = Player.m_localPlayer;
            if (player == null || victim == null) return;

            try
            {
                if (_lastHitField == null)
                    _lastHitField = typeof(Character).GetField(
                        "m_lastHit",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                var hit = _lastHitField?.GetValue(victim) as HitData;
                if (hit == null) return;

                float sinceStormArrow = _items != null ? Time.time - _items.LastStormArrowAt : float.PositiveInfinity;
                if (!StormBowCredit.Credits(hit.m_attacker.Equals(player.GetZDOID()),
                                            hit.m_skill == Skills.SkillType.Bows,
                                            hit.m_damage.m_lightning,
                                            sinceStormArrow)) return;

                _thorsBowKills++;
                SaveCountersSoon();
            }
            catch (Exception ex)
            {
                LogOnce("bow-kill", ex);
            }
        }

        private static System.Reflection.FieldInfo _lastHitField;

        /// <summary>
        /// Saves the run, but at most every few seconds.
        /// </summary>
        /// <remarks>
        /// Both saga counters can tick several times a second - an area shot into a pack, a shield
        /// discharging through a raid - and every other SaveState in this file sits behind something
        /// a player does once. Writing the run file ten times in a second to record a number is the
        /// one place that cadence is wrong.
        /// </remarks>
        private void SaveCountersSoon()
        {
            if (Time.time < _counterSaveAt) return;
            _counterSaveAt = Time.time + CounterSaveSeconds;
            SaveState();
        }

        private const float CounterSaveSeconds = 5f;

        /// <summary>
        /// Counts the Stormward's discharges, and notices when the sky is doing what the shield was
        /// built to answer.
        /// </summary>
        /// <remarks>
        /// A discharge is detected from <c>ItemData.m_lastAttackTime</c>, which
        /// <c>Attack.StartWithoutAnimation</c> stamps and which nothing else on a shield ever
        /// touches - so it is an exact signal rather than an inference. Polling
        /// <c>m_blockCharges</c> instead would have been ambiguous: the count also drops to zero when
        /// the charge simply decays, and a step that cannot tell a discharge from a lapse would
        /// credit the player for standing still.
        ///
        /// The first sighting BASELINES rather than counts. m_lastAttackTime is a Time.time stamp, so
        /// an item carried in from a previous session can arrive with a value already on it, and
        /// counting that would hand the player a free discharge for equipping the thing.
        ///
        /// Why a step at all: without one the discharge is undiscoverable. The shield does not say it
        /// stores hits, the item card cannot show a mechanic, and a player who never blocks twice
        /// inside five seconds will finish the act never knowing. A quest is the only place this
        /// saga has to teach a rule, which is the same argument that built the daylight deer kill.
        /// </remarks>
        private void PollStormward(Player player)
        {
            var shield = EquippedStormward(player);

            if (shield != null)
            {
                if (!_stormwardSeen)
                {
                    _stormwardSeen = true;
                    _stormwardLastAttack = shield.m_lastAttackTime;
                }
                else if (shield.m_lastAttackTime > _stormwardLastAttack + 0.05f)
                {
                    _stormwardLastAttack = shield.m_lastAttackTime;
                    _stormwardAnswers++;

                    // The storm eats the shield. Charged here rather than through a field on the
                    // attack, because Attack has no durability cost of its own - it can spend
                    // stamina, eitr and health, but not the weapon. Since this is already the one
                    // place that knows a discharge HAPPENED, it is also the place that can bill it.
                    shield.m_durability = Mathf.Max(0f, shield.m_durability - SagaItems.DischargeWear(shield.m_shared.m_name));

                    SaveCountersSoon();
                }
            }

            _challenges.ReportMeasure(ChallengeKind.PlayerState, SagaNames.StormwardAnswered, _stormwardAnswers);

            // The vigil: his weather, felt rather than described, with the answer to it in your hand.
            // Out in it - InShelter is the game's own test and a roof is the whole opposite of the
            // beat. One sighting latches it forever (measures keep their maximum), so this is a
            // moment to be in, not a duration to endure.
            if (shield == null || player.InShelter()) return;

            var env = EnvMan.instance;
            if (env == null) return;

            var current = env.GetCurrentEnvironment();
            if (current == null || string.IsNullOrEmpty(current.m_name)) return;

            // Matched on "thunder" rather than on an exact name. The environment is asset data and
            // "ThunderStorm" is a guess at its spelling; a substring answers the same question
            // without betting the step on a capital S.
            if (current.m_name.IndexOf("thunder", StringComparison.OrdinalIgnoreCase) < 0) return;

            _challenges.ReportMeasure(ChallengeKind.PlayerState, SagaNames.StormVigil, 1f);
        }

        /// <summary>The Stormward if it is equipped, or null. The same ItemData the game blocks with.</summary>
        private static ItemDrop.ItemData EquippedStormward(Player player)
        {
            var inv = player?.GetInventory();
            var equipped = inv?.GetEquippedItems();
            if (equipped == null) return null;

            foreach (var item in equipped)
                if (item?.m_shared != null && SagaItems.IsStormShield(item.m_shared.m_name)) return item;

            return null;
        }

        /// <summary>
        /// Locations this run has found — the latch behind <see cref="ChallengeKind.DiscoverLocation"/>.
        /// Latched for the same reason the built-piece set is: the poll can only see what is near
        /// the player right now, and a set that could shrink would un-find an altar the moment they
        /// walked away from it.
        /// </summary>
        private readonly HashSet<string> _discovered = new HashSet<string>();

        /// <summary>
        /// Every location name ZoneSystem can actually resolve, as
        /// <see cref="ZoneSystem.FindClosestLocation"/> spells them. Empty when ZoneSystem is not up
        /// yet, which the caller reads as "cannot check" rather than "everything is wrong".
        /// </summary>
        private HashSet<string> KnownLocationNames()
        {
            var names = new HashSet<string>();

            try
            {
                var locations = ZoneSystem.instance?.m_locations;
                if (locations == null) return names;

                foreach (var location in locations)
                {
                    if (location == null) continue;

                    string name = null;
                    try
                    {
                        // SoftReference<GameObject>.Name — the string FindClosestLocation compares.
                        var field = location.GetType().GetField("m_prefab");
                        var soft = field?.GetValue(location);
                        name = soft?.GetType().GetProperty("Name")?.GetValue(soft) as string;
                    }
                    catch { }

                    if (string.IsNullOrEmpty(name)) name = location.m_prefabName;
                    if (!string.IsNullOrEmpty(name)) names.Add(name);
                }
            }
            catch (Exception ex) { LogOnce("known-locations", ex); }

            return names;
        }

        /// <summary>
        /// Player-facing words for a discoverable place that is not a boss altar. Falls back to the
        /// internal name, which is ugly but honest — and only reachable by adding a discovery step
        /// without adding its name here.
        /// </summary>
        private static string PlaceName(string locationName)
        {
            switch (locationName)
            {
                case "Crypt2":             return "the burial chambers";
                case "Vendor_BlackForest": return "Haldor's camp";
                default:                   return locationName;
            }
        }

        /// <summary>
        /// Completes discovery steps when the player reaches the place they name.
        ///
        /// Only looks for locations something is actually ASKING for, because
        /// <see cref="ZoneSystem.FindClosestLocation"/> is a search over generated locations and
        /// there is no reason to run five of them a second for objectives nobody holds.
        ///
        /// Re-reports everything already found, on the same reasoning as the build scanner: a step
        /// dealt AFTER the player walked past the altar must still complete, and the engine starts
        /// each chain step at zero.
        /// </summary>
        private void PollDiscoveries()
        {
            if (_challenges == null) return;

            var player = Player.m_localPlayer;
            var zone = ZoneSystem.instance;
            if (player == null || zone == null) return;

            Vector3 position = player.transform.position;
            float radius = Mathf.Max(1f, _cfg.RunDiscoverRadius);

            foreach (var wanted in WantedLocations())
            {
                if (_discovered.Contains(wanted)) continue;

                try
                {
                    if (!zone.FindClosestLocation(wanted, position, out ZoneSystem.LocationInstance loc)) continue;
                    if (Vector3.Distance(position, loc.m_position) > radius) continue;
                }
                catch { continue; }

                _discovered.Add(wanted);

                // Not every discovery is an altar. The line used to say "'s altar" unconditionally,
                // which for the trader read "Found it — Vendor_BlackForest's altar" — the internal
                // name AND the wrong noun. Boss altars keep the old wording; everything else is
                // named by the table below, which is also the only place a discoverable place gets
                // player-facing words.
                string boss = Bosses.FirstOrDefault(b => b.locName == wanted).display;
                Message(boss != null
                    ? $"Found it — {boss}'s altar."
                    : $"Found it — {PlaceName(wanted)}.");
            }

            foreach (var found in _discovered)
                _challenges.ReportMeasure(ChallengeKind.DiscoverLocation, found, 1f);
        }

        /// <summary>
        /// Every CollectItem clause a definition carries — its own, plus each composite sub's.
        ///
        /// Separate from <see cref="CollectItemParams"/>, which answers "what should the inventory
        /// scanner count" from a LIVE challenge and needs only names. The validator is asking a
        /// different question — "is this amount of this thing carryable" — so it needs the target
        /// and something to call the clause in an error message.
        /// </summary>
        private static IEnumerable<(string param, float target, string label)> CollectClauses(
            ChallengeDefinition def)
        {
            if (def == null) yield break;

            if (def.Subs != null && def.Subs.Count > 0)
            {
                foreach (var sub in def.Subs)
                {
                    if (sub != null && sub.Kind == ChallengeKind.CollectItem && !string.IsNullOrEmpty(sub.Param))
                        yield return (sub.Param, sub.Target, sub.Label ?? def.Display ?? def.Id);
                }
                yield break;
            }

            if (def.Kind == ChallengeKind.CollectItem && !string.IsNullOrEmpty(def.Param))
                yield return (def.Param, def.Target, def.Display ?? def.Id);
        }

        /// <summary>Location names any live questline step is currently asking to be found.</summary>
        private IEnumerable<string> WantedLocations() =>
            _challenges.Tracks
                .Select(t => t.Current)
                .Where(c => c != null && c.Def.Kind == ChallengeKind.DiscoverLocation)
                .Select(c => c.Def.Param)
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct()
                .ToList();

        /// <summary>True while the run is in Act I — the only act the herd applies to.</summary>
        private bool ActIsMeadows => _actIndex == 0;
        private bool ActIsBlackForest => _actIndex == 1;
        private bool ActIsSwamp => _actIndex == 2;

        /// <summary>Slow Burn's discount on heat GAINED. Losses are untouched — it slows the rise, not the fall.</summary>
        private const float SlowBurnGainMultiplier = 0.75f;

        /// <summary>
        /// Stoker's surcharge on heat GAINED — Slow Burn's mirror, and the cost of Stoker's +20%.
        /// Losses untouched for the same reason. Holding both multiplies (x0.9375): each card says
        /// what it does to the rise, and neither says it cancels the other.
        /// </summary>
        private const float StokerGainMultiplier = 1.25f;

        /// <summary>Kindling: every completion lends this many times <see cref="HealthPerCompletion"/>.</summary>
        private const float KindlingHealthMultiplier = 2f;

        /// <summary>
        /// Max health lent for every completion — questline step or random task alike.
        ///
        /// Owner, alpha34 play: "maybe we should reward the player with a tiny bit of armor and
        /// health for every quest/task completed since heat is also increased. The boons are the
        /// real increases, but each completion should grant SOMETHING." Heat is what a completion
        /// costs you, so health is what it should pay: enemies hit harder, you have more to spend.
        ///
        /// Armor is not part of it because armor is not reachable as a small increment — the game
        /// computes it from equipped items and its only damage-modifier steps are far too coarse.
        ///
        /// Act I is 15 questline steps plus whatever tasks get done, so Eikthyr is met around +40:
        /// real, and well short of a second health bar. Like every other power the mode grants, it
        /// is LOANED — see BoonEffects.SetTaskHealthReward and the loan ledger behind it.
        /// </summary>
        private const float HealthPerCompletion = 2f;

        /// <summary>Total health lent by completions so far this run. Persisted; given back at run end.</summary>
        private float _taskHealthReward;

        /// <summary>
        /// Unspent Homeward charges — one per boss felled, each a trip back to your claimed bed.
        ///
        /// Owner, alpha34 play: "when a boss is downed, the player should get 1 Gate to home (since
        /// thats where we built our house and crafting stuff)". Waystone already carries you TO the
        /// next altar on the same charge-per-boss rule; this is the return leg, which was the one
        /// pinch point left after the stash removed the cargo problem.
        ///
        /// Deliberately NOT a boon. A boon competes with 21 others for three offer slots, so most
        /// runs would not have it in the act where they most wanted it — and "the trip home is
        /// solved" has to be true every run or it is not solved at all.
        ///
        /// Charges accumulate, so skipping one boss's gate means two available later.
        /// </summary>
        private int _homewardCharges;

        /// <summary>
        /// The way this run has taken up (a <see cref="ClassLadder"/> id), or null for none.
        /// Per run and persisted in <see cref="RunStorage.RunSaveState.classId"/>. What the way has
        /// TAUGHT is not stored beside it: learned means held, and held boons already save.
        /// </summary>
        private string _classId;

        /// <summary>
        /// True while THE WAY card is up: the thane has been spoken to with no way held. Set by
        /// PollThane, cleared by a pick or by the card timing out (TickClassCard). Never set by a
        /// dev step-skip - skipping mq-thane completes the step and opens nothing.
        /// </summary>
        private bool _classChoicePending;

        /// <summary>How long THE WAY card has been up. It times out like a boon offer.</summary>
        private float _classCardAge;

        /// <summary>
        /// A random task completed while THE WAY card was up, and its boon offer is owed. Deferred
        /// rather than dropped: the card owns Keypad1-7 while it is up, so an offer dealt beneath
        /// it could not be picked and would time out unseen - a reward lost to a dialogue. Session
        /// state; a reload with one owed forfeits it, which is rare enough to accept.
        /// </summary>
        private bool _boonOfferOwed;

        /// <summary>
        /// When the free Homeward comes back. Session state rather than run state on purpose:
        /// being sent home by a reload is harmless, and persisting it would mean a save-scum
        /// check for no gain.
        /// </summary>
        private float _homewardReadyAt;

        /// <summary>True when the free gate is off cooldown.</summary>
        public bool HomewardReady => Time.time >= _homewardReadyAt;

        /// <summary>Seconds until the free gate returns, or zero when it is ready.</summary>
        public float HomewardCooldown => Mathf.Max(0f, _homewardReadyAt - Time.time);

        /// <summary>m:ss, for a countdown the player reads at a glance.</summary>
        private static string FormatCountdown(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int whole = Mathf.CeilToInt(seconds);
            return $"{whole / 60}:{whole % 60:00}";
        }

        /// <summary>
        /// Spends a Homeward charge, if there is one and there is somewhere to go.
        ///
        /// "Home" is the player's claimed bed — <c>PlayerProfile.GetCustomSpawnPoint</c>, which is
        /// exactly the "where we built our house and crafting stuff" the request meant, and is set
        /// by the very bed the Act I questline makes you build.
        ///
        /// With no bed claimed the charge is NOT spent and the player is told why. Dumping them at
        /// the world spawn instead would be a worse outcome than refusing: they would lose the
        /// charge and end up somewhere they never chose.
        /// </summary>
        /// <summary>
        /// Where the player last died, while their things are still out there. Zero when there is
        /// nothing to go back for.
        /// </summary>
        /// <remarks>
        /// Session state, not run state, and the reason is the same as Homeward's cooldown: being
        /// sent back by a reload is harmless, and persisting it would invite a save-scum check for
        /// no gain. PlayerProfile has its own m_deathPoint and no way to clear it, so it would keep
        /// answering "yes, there is a corpse" for the rest of the run - a free teleport to an
        /// arbitrary spot, which is precisely the travel economy Homeward is careful about.
        /// </remarks>
        private Vector3? _corpseAt;

        /// <summary>When the corpse gate is free again.</summary>
        private float _corpseGateReadyAt;

        /// <summary>True while there is a corpse to go back to. The HUD asks.</summary>
        public bool CorpseWaiting => _corpseAt.HasValue;

        /// <summary>Seconds until the corpse gate returns, or zero when it is ready.</summary>
        public float CorpseGateCooldown => Mathf.Max(0f, _corpseGateReadyAt - Time.time);

        /// <summary>
        /// How close counts as having arrived. Reaching the spot is the trip; what the player does
        /// with the tombstone once they are standing on it is their business.
        /// </summary>
        private const float CorpseReachedRange = 12f;

        /// <summary>
        /// Remembers where the player fell, and forgets it once they are standing there.
        /// </summary>
        private void PollCorpse(Player player)
        {
            if (!_corpseAt.HasValue || player == null) return;

            if (Vector3.Distance(player.transform.position, _corpseAt.Value) <= CorpseReachedRange)
                _corpseAt = null;
        }

        /// <summary>
        /// Gates the player back to where they died, on a cooldown.
        /// </summary>
        /// <remarks>
        /// Owner: "Would it be nice with a 'port to corpse' on cooldown like we have with numpad9
        /// gate home?" - and it is the same shape for the same reason. What it removes is not a
        /// decision but a repetition: the walk back to a corpse is the walk you just made, with
        /// nothing left to find out along it, and the death has already been charged for in heat and
        /// lost skill. No charges, unlike Homeward, because there is nothing to earn it with - a
        /// death is not an achievement.
        ///
        /// It refuses rather than wandering when there is nothing out there, and it forgets the
        /// corpse the moment the player is standing on it (see PollCorpse) so it cannot become a
        /// permanent teleport to a place they once died.
        /// </remarks>
        private void TryCorpseGate()
        {
            if (!_active || _frozen) return;

            if (!_corpseAt.HasValue)
            {
                Message("Nothing of yours is lying anywhere.");
                return;
            }

            if (CorpseGateCooldown > 0f)
            {
                Message($"The way back opens again in {FormatCountdown(CorpseGateCooldown)}.");
                return;
            }

            try
            {
                var teleport = ModBootstrap.GetService<ITeleportService>();
                if (teleport == null) return;

                // Lifted clear of the ground, as Homeward and Waystone are, for the reason they are:
                // arriving inside the terrain is how a teleport turns into a death.
                teleport.TeleportTo(_corpseAt.Value + Vector3.up * 2f);

                _corpseGateReadyAt = Time.time + Mathf.Max(0f, _cfg.RunCorpseGateCooldownMinutes) * 60f;
                Message($"Back to where you fell. Again in {FormatCountdown(CorpseGateCooldown)}.");
            }
            catch (Exception ex)
            {
                LogOnce("corpse-gate", ex);
            }
        }

        private void TryHomeward()
        {
            if (!_active || _frozen) return;

            // Charges first, so a boss kill still buys something the cooldown does not.
            if (_homewardCharges <= 0 && !HomewardReady)
            {
                Message($"Homeward returns in {FormatCountdown(_homewardReadyAt - Time.time)}.");
                return;
            }

            try
            {
                var profile = Game.instance?.GetPlayerProfile();
                if (profile == null || !profile.HaveCustomSpawnPoint())
                {
                    Message("Homeward has nowhere to go — claim a bed first.");
                    return;
                }

                var teleport = ModBootstrap.GetService<ITeleportService>();
                if (teleport == null) return;

                // Lifted clear of the ground for the same reason Waystone does it: arriving inside
                // the terrain is how a teleport turns into a death. Distance left to the service:
                // from inside the base a distant teleport spun for 8 s with the player already home.
                teleport.TeleportTo(profile.GetCustomSpawnPoint() + Vector3.up * 2f);

                if (_homewardCharges > 0)
                {
                    _homewardCharges--;
                    Message($"Homeward. {_homewardCharges} charge{(_homewardCharges == 1 ? "" : "s")} left.");
                    SaveState();
                }
                else
                {
                    _homewardReadyAt = Time.time + Mathf.Max(0f, _cfg.RunHomewardCooldownMinutes) * 60f;
                    Message($"Homeward. Free again in {FormatCountdown(_homewardReadyAt - Time.time)}.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("homeward", ex);
            }
        }

        /// <summary>
        /// Pays a completion's health, and re-applies the running total.
        ///
        /// Passes the TOTAL rather than the increment, because the loan ledger replaces a lender's
        /// contribution rather than adding to it — which is exactly what makes a growing loan safe
        /// to re-apply as often as we like without compounding.
        /// </summary>
        /// <summary>
        /// How many things a definition actually asked for: its sub-objectives if it is a combined
        /// list, otherwise one. Never zero, so a malformed composite still pays like a step.
        /// </summary>
        private static int ObjectiveCount(ChallengeDefinition def) =>
            def?.Subs == null || def.Subs.Count == 0 ? 1 : def.Subs.Count;

        private void GrantCompletionHealth()
        {
            _taskHealthReward += CompletionHealthNow;
            ApplyTaskHealthReward();
        }

        /// <summary>
        /// What ONE completion lends right now: Kindling doubles it while held.
        ///
        /// Read at the moment of each completion and added to the running total, so Kindling pays
        /// forward only — nothing retroactive on the pick, and nothing clawed back on losing it to a
        /// death. What was lent stays lent until run end, like every completion's health; the loan it
        /// rides is the task-health reward's own, which the ledger already repays.
        /// </summary>
        private float CompletionHealthNow =>
            Holds("kindling") ? HealthPerCompletion * KindlingHealthMultiplier : HealthPerCompletion;

        private void ApplyTaskHealthReward()
        {
            try { _boonEffects.SetTaskHealthReward(_taskHealthReward); }
            catch (Exception ex) { LogOnce("task-health-reward", ex); }
        }

        /// <summary>
        /// Raises heat, after Slow Burn's discount and Stoker's surcharge, and tells everything that cares.
        ///
        /// Every heat change goes through here or <see cref="RemoveHeat"/> so the world modifiers
        /// and Forge-fed cannot fall out of step with the number — the same "one path, not several
        /// copies" correction that the stat-delta baselines needed in alpha33.
        /// </summary>
        private void AddHeat(float amount)
        {
            if (amount > 0f && HoldsBoon("slowburn")) amount *= SlowBurnGainMultiplier;
            if (amount > 0f && HoldsBoon("stoker")) amount *= StokerGainMultiplier;

            _heat.Add(amount);
            OnHeatChanged();
        }

        private void RemoveHeat(float amount)
        {
            _heat.Remove(amount);
            OnHeatChanged();
        }

        /// <summary>
        /// Pushes the current heat into the world's difficulty keys and re-scales Forge-fed.
        ///
        /// Forge-fed is the only boon whose strength moves during a run, and this is the one place
        /// it can move from: heat changes on discrete events, never per frame, so re-applying here
        /// is both sufficient and cheap.
        /// </summary>
        private void OnHeatChanged()
        {
            _worldModifiers.ApplyHeat(_heat.Heat, _cfg);

            try { _boonEffects.RefreshForgeFed(_heat.Heat); }
            catch (Exception ex) { LogOnce("forgefed-refresh", ex); }
        }

        /// <summary>
        /// The run's living passives, on every poll (once a second): the shepherd's star, which refreshes every 5 s,
        /// Hearthlight, which pulses every second (each gated in BoonEffects), the ways' engines, and the bow's
        /// tempering. The first two rode OnHeatChanged until 2026-10-08, so they ran only when heat moved - on a
        /// completion or a death - and Hearthlight's "slow mending pulse" almost never pulsed.
        /// </summary>
        private void PollCompanionPassives()
        {
            try { _boonEffects.RefreshShepherd(HoldsBoon("shepherd")); }
            catch (Exception ex) { LogOnce("shepherd-refresh", ex); }

            try { _boonEffects.RefreshHearthlight(HoldsBoon("hearthlight")); }
            catch (Exception ex) { LogOnce("hearthlight-refresh", ex); }

            try { _boonEffects.TickWays(); }
            catch (Exception ex) { LogOnce("ways-tick", ex); }

            // The Hunter's Moder tempering: Thor's bow's element x1.5, re-applied when it changes.
            try
            {
                float scale = _classId == "hunter" ? WayRules.BowElementScale(DefeatedBosses) : 1f;
                if (SagaItems.SetElementScale(scale)) _items.SetThorsBowElement(_items.ThorsBowElement);
            }
            catch (Exception ex) { LogOnce("bow-scale", ex); }
        }

        private bool HoldsBoon(string boonId) =>
            _boons != null && _boons.Held.Any(h => h.Def.Id == boonId);

        /// <summary>
        /// Stars nearby deer, and keeps the Herald standing while its step is the one in play.
        ///
        /// Act I only. Eikthyr's deer are his; starring every deer for the rest of the saga would
        /// turn a piece of Act I character into a permanent tax on hunting.
        /// </summary>
        private void PollDeerHerd()
        {
            if (_deer == null || !ActIsMeadows) return;

            var player = Player.m_localPlayer;
            if (player == null) return;

            _deer.UpgradeNearbyDeer(player.transform.position, DeerScanRadius);

            // The Herald exists only while its own step is current, and is re-spawned whenever it is
            // not standing — which is what makes it survive a logout, a zone unload, or a player who
            // wandered off and left it behind. Its ZDO is non-persistent, so "not standing" is the
            // normal state after any reload.
            // Asked of every track rather than just the first: the Herald step lives on HUNT, which
            // is track 0 today, but tying a content check to a track's position would break the
            // moment the tracks were reordered.
            bool heraldWanted = _challenges != null && _challenges.Tracks.Any(t =>
                t.Current != null &&
                t.Current.Def.Kind == ChallengeKind.KillPrefab &&
                t.Current.Def.Param == DeerHerd.HeraldKillName);

            // Only in the dark. The strip says "nothing you seek walks in the light", and until
            // now the Herald did — it spawned the moment its step came up, noon included, flatly
            // contradicting the act's one rule. The kill was already night-implied (the step
            // before it counts night lights); the SPAWN is what was missed.
            if (heraldWanted && IsNight && _deer.TrySpawnHerald(player))
            {
                string bearing = _deer.HeraldBearing(player);
                Message(bearing == null
                    ? $"{DeerHerd.HeraldName} is abroad in the meadows."
                    : $"{DeerHerd.HeraldName} is abroad — {bearing} of here.");
            }
        }

        /// <summary>
        /// How far the herd scan reaches. Wider than the build scan: deer are spread across open
        /// ground and a starred one should be starred before the player is close enough to shoot.
        /// </summary>
        private const float DeerScanRadius = 60f;

        /// <summary>
        /// The shade's first unheard return visit whose beat has happened, or null.
        /// </summary>
        /// <remarks>
        /// Announced once when it becomes owed, and that line is not decoration. The shade stands by
        /// the BED, at night - so a player who has just killed Eikthyr two valleys away has no reason
        /// to go home and no way to know anything is waiting. A beat nobody can find is a beat that
        /// was not built, which this mode has paid for more than once.
        /// </remarks>
        private string OwedShadeRemark(IReadOnlyList<QuestTrack> tracks)
        {
            foreach (var entry in ShadeRemarks)
            {
                if (_shadeRemarksSaid.Contains(entry.id)) continue;
                if (!StepPredicates.StepDone(tracks, entry.stepId)) continue;

                if (_shadeRemarkOwed != entry.id)
                {
                    _shadeRemarkOwed = entry.id;
                    Message("The shade is standing by your bed again. It waits for dark.");
                }

                return entry.id;
            }

            _shadeRemarkOwed = null;
            return null;
        }

        /// <summary>
        /// Keeps the hunter's shade standing while its steps are live and it is night, and turns
        /// what the player did at it into questline events.
        ///
        /// NOT act-limited any more: its quest phases are Act I's because the tracks are, but its
        /// return visits are owed after the Breaker and after Eikthyr, and the second of those lands
        /// once the act has already flipped. The shade is attached to the bed, not the biome.
        /// </summary>
        private void PollShade(Player player)
        {
            if (_shade == null || _challenges == null) return;

            try
            {
                var tracks = _challenges.Tracks;
                bool wanted = StepPredicates.Shade(tracks);
                var phase = StepPredicates.ShadeDelivery(tracks) ? HuntersShade.Phase.Deliver
                          : StepPredicates.ShadeFind(tracks) ? HuntersShade.Phase.Find
                          : HuntersShade.Phase.Done;

                // A return visit outranks "done", and makes the shade wanted again on its own. Never
                // while its quest steps are still live: it has one thing to say at a time.
                string remark = null;
                if (!wanted)
                {
                    remark = OwedShadeRemark(tracks);
                    if (remark != null)
                    {
                        wanted = true;
                        phase = HuntersShade.Phase.Remark;
                    }
                }

                bool spoken, delivered, remarked;
                _shade.Tick(player, phase, wanted, IsNight, out spoken, out delivered, out remarked,
                            HuntersShade.RemarkLine(remark));
                RefreshNpcPin(PinShade, wanted, _shade.Spot(), "A hunter’s shade");

                if (spoken)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.ShadeFound);
                    Message("The shade has a price. Bring it after dark.");
                }
                if (delivered)
                {
                    _challenges.ReportEvent(ChallengeKind.PlayerEvent, SagaNames.ShadeDelivered);
                    Message("The shade is paid. Your bench knows a hunter's bow now.");
                }
                if (remarked && remark != null)
                {
                    _shadeRemarksSaid.Add(remark);
                    _shadeRemarkOwed = null;
                    SaveState();
                }
            }
            catch (Exception ex)
            {
                LogOnce("shade", ex);
            }
        }

        /// <summary>
        /// Reports every biome this run has stood in, so <see cref="ChallengeKind.ReachBiome"/>
        /// steps complete.
        ///
        /// Reads the same <see cref="_visitedBiomes"/> mask the challenge filter uses, which is only
        /// ever OR-ed into — so arrival is permanent by construction, and leaving a biome cannot
        /// un-earn having reached it.
        ///
        /// Reports the whole mask every poll rather than only newly-entered biomes, for the reason
        /// the build scanner does the same: a step dealt AFTER the player was already there must
        /// still complete, and the engine deliberately starts each chain step at zero.
        /// </summary>
        private void PollReachedBiomes()
        {
            if (_challenges == null || _visitedBiomes == 0) return;

            foreach (var biome in ReportableBiomes)
            {
                if ((_visitedBiomes & (int)biome) == 0) continue;
                _challenges.ReportMeasure(ChallengeKind.ReachBiome, biome.ToString(), 1f);
            }
        }

        /// <summary>
        /// The biomes a ReachBiome challenge may name. Enumerated rather than derived from
        /// Enum.GetValues so that None (0) and the composite reads never appear as objectives.
        /// </summary>
        private static readonly Heightmap.Biome[] ReportableBiomes =
        {
            Heightmap.Biome.Meadows, Heightmap.Biome.BlackForest, Heightmap.Biome.Swamp,
            Heightmap.Biome.Mountain, Heightmap.Biome.Plains, Heightmap.Biome.Ocean,
            Heightmap.Biome.Mistlands, Heightmap.Biome.AshLands, Heightmap.Biome.DeepNorth,
        };

        /// <summary>
        /// What each <see cref="ChallengeKind.BuildPiece"/> category means, as a test against a
        /// placed piece.
        ///
        /// Every one of these is a COMPILED Valheim class, checked against the IL — which is the
        /// entire point. A category could just as easily have been a prefab name ("piece_workbench",
        /// "bed"), but prefab names are Unity asset data, invisible to this build, and a wrong one
        /// fails SILENTLY: the quest simply never completes and the questline stalls with no error
        /// anywhere. A wrong type name does not compile.
        ///
        /// GetComponentInChildren rather than GetComponent because a piece's behaviour is not
        /// guaranteed to sit on the same GameObject as its Piece component, and `true` includes
        /// inactive children — an unlit campfire is still a fire you built.
        /// </summary>
        private static readonly Dictionary<string, Func<Piece, bool>> PieceCategories =
            new Dictionary<string, Func<Piece, bool>>
            {
                ["Fire"] = p => p.GetComponentInChildren<Fireplace>(true) != null,
                ["Bed"] = p => p.GetComponentInChildren<Bed>(true) != null,
                ["Chest"] = p => p.GetComponentInChildren<Container>(true) != null,
                ["Door"] = p => p.GetComponentInChildren<Door>(true) != null,
                // The rack you put over a fire to cook on. CookingStation covers the plain one and
                // the iron cooking station both, which is the intent — the quest is "you can cook
                // now", not "you built one specific piece".
                ["Cooking"] = p => p.GetComponentInChildren<CookingStation>(true) != null,
                // Smelter also matches the charcoal kiln and the blast furnace — all three carry a
                // Smelter component and there is no separate class for them. "Build a smelter" is
                // therefore really "build something that smelts", which is close enough to the
                // intent and better than naming a prefab.
                ["Smelter"] = p => p.GetComponentInChildren<Smelter>(true) != null,
                ["Portal"] = p => p.GetComponentInChildren<Teleport>(true) != null,
                ["Fermenter"] = p => p.GetComponentInChildren<Fermenter>(true) != null,
                ["Windmill"] = p => p.GetComponentInChildren<Windmill>(true) != null,
                ["Ship"] = p => p.GetComponentInChildren<Ship>(true) != null,
                // Farming (alpha41). Plant is a compiled class, so a growing crop is detectable
                // exactly as a campfire is — no asset names. This is the category that made
                // BuildPiece learn to count: "plant a seed" is thin, "plant ten" is a crop.
                ["Plant"] = p => p.GetComponentInChildren<Plant>(true) != null,
                ["Beehive"] = p => p.GetComponentInChildren<Beehive>(true) != null,
                // Workbench and forge upgrades both carry StationExtension and no class separates
                // them — but a forge is Act II work, so in the Meadows this can only mean the
                // chopping block and the tanning rack.
                ["StationUpgrade"] = p => p.GetComponentInChildren<StationExtension>(true) != null,
                // Act II. Both are compiled classes, so neither names an asset. A cart needs
                // bronze nails, which is what makes it Act II work rather than Act I.
                ["Cart"] = p => p.GetComponentInChildren<Vagon>(true) != null,
                ["SignPost"] = p => p.GetComponentInChildren<Sign>(true) != null,
                // Act III. The cartography table is the swamp's real tool: it is the act where the
                // map stops being scenery and starts being how you get anywhere.
                ["MapTable"] = p => p.GetComponentInChildren<MapTable>(true) != null,
                // The Storm-Anvil. Incinerator is a compiled class like all the rest, so this names
                // no asset - which matters more here than anywhere else in this table, because the
                // anvil's PREFAB name is the one fact about it nobody in this project knows.
                ["StormAnvil"] = p => p.GetComponentInChildren<Incinerator>(true) != null,
            };

        /// <summary>
        /// Latches which categories of piece the player has built (see <see cref="_builtSeen"/>) and
        /// reports them to the challenge engine.
        ///
        /// Scans for every category the run has not yet seen, not merely the one the current quest
        /// step asks for, so that a player who built a chest an hour before the chest step came up
        /// is credited for the chest they already own rather than being told to build a second one.
        /// The scan stops entirely once all four have been seen, which in a finished house is most
        /// of the run.
        ///
        /// The latched set is re-reported EVERY poll, including when nothing new was found. The
        /// engine starts each chain step at zero on purpose (a report cannot be banked against a
        /// step that does not exist yet), so the re-report is what lets an already-satisfied step
        /// complete on the poll after it is dealt.
        ///
        /// IsCreator() — verified in the IL as m_creator == the local profile's player ID — is what
        /// makes this "you built it" rather than "you are standing near one": it excludes every
        /// world-generated ruin, and in a shared world it excludes other players' houses too.
        /// </summary>
        /// <summary>How many pieces of each category were seen near the player on the last scan.</summary>
        private readonly Dictionary<string, int> _builtCounts = new Dictionary<string, int>();

        private void PollBuiltPieces()
        {
            if (_challenges == null) return;

            // Keep scanning while anything wants a COUNT, not just while categories remain unseen.
            // The old early-out stopped once every category had been seen once, which was right
            // when every objective was "have you built one" and wrong the moment "plant 10 seeds"
            // existed.
            bool wantsCount = MeasuredChallenges().Any(a =>
                a.Def.Kind == ChallengeKind.BuildPiece && a.Def.Target > 1f);

            if (_builtSeen.Count < PieceCategories.Count || wantsCount) ScanForBuiltPieces();

            foreach (var category in PieceCategories.Keys)
            {
                _builtCounts.TryGetValue(category, out int live);

                // The larger of what is standing here NOW and "you have built one at some point".
                // The live count is what makes a crop field measurable; the latch is what stops a
                // finished "build a fire" un-finishing when the player walks away from it. The
                // engine's max-semantics keeps whichever was higher, so a harvested field does not
                // take back the step it completed.
                float value = Math.Max(live, _builtSeen.Contains(category) ? 1 : 0);
                if (value > 0f) _challenges.ReportMeasure(ChallengeKind.BuildPiece, category, value);
            }
        }

        /// <summary>
        /// One radius scan around the player, adding any newly recognised category to
        /// <see cref="_builtSeen"/>. Split out from <see cref="PollBuiltPieces"/> so the set is not
        /// mutated while it is being enumerated for reporting.
        /// </summary>
        private void ScanForBuiltPieces()
        {
            var player = Player.m_localPlayer;
            if (player == null) return;

            _pieceBuffer.Clear();
            try
            {
                Piece.GetAllPiecesInRadius(
                    player.transform.position, _cfg.RunBuildScanRadius, _pieceBuffer);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ICanShowYouTheWorld] Build-piece scan failed: {e.Message}");
                return;
            }

            _builtCounts.Clear();

            foreach (var piece in _pieceBuffer)
            {
                if (piece == null || !piece.IsCreator()) continue;

                // Every category every time, rather than stopping at the first unseen one: the scan
                // now produces COUNTS, and a count is only correct if nothing was skipped.
                foreach (var entry in PieceCategories)
                {
                    if (!entry.Value(piece)) continue;

                    _builtCounts.TryGetValue(entry.Key, out int n);
                    _builtCounts[entry.Key] = n + 1;
                    _builtSeen.Add(entry.Key);
                }
            }

            _pieceBuffer.Clear();
        }

        /// <summary>
        /// Everything whose progress is measured by polling: the three random slots plus the
        /// questline's reserved one. Deliberately NOT used for the no-armor bookkeeping below,
        /// which is keyed by challenge id and belongs to the random slots alone.
        /// </summary>
        private IEnumerable<ActiveChallenge> MeasuredChallenges()
        {
            foreach (var a in _challenges.Active) yield return a;

            foreach (var track in _challenges.Tracks)
                if (track.Current != null) yield return track.Current;
        }

        /// <summary>
        /// Item names an active slot wants counted this poll: its own Param if it's a simple
        /// CollectItem challenge, plus every CollectItem sub's Param if it's a composite. A
        /// composite's top-level Kind/Param are unused filler (see ChallengeDefinition.Subs).
        /// </summary>
        private static IEnumerable<string> CollectItemParams(ActiveChallenge a)
        {
            if (a.Def.Kind == ChallengeKind.CollectItem && !string.IsNullOrEmpty(a.Def.Param))
                yield return a.Def.Param;

            if (a.Def.Subs == null) yield break;
            foreach (var sub in a.Def.Subs)
                if (sub.Kind == ChallengeKind.CollectItem && !string.IsNullOrEmpty(sub.Param))
                    yield return sub.Param;
        }

        /// <summary>True when this slot needs the CollectFood total polled — its own Kind, or (for a composite) any sub's.</summary>
        private static bool HasCollectFood(ActiveChallenge a) =>
            a.Def.Kind == ChallengeKind.CollectFood ||
            (a.Def.Subs != null && a.Def.Subs.Any(sub => sub.Kind == ChallengeKind.CollectFood));

        // --- StatDelta challenges ---

        /// <summary>
        /// Reports each active stat-delta challenge's progress: how far the underlying LIFETIME
        /// stat has moved since the slot was dealt. Slots still waiting on a baseline (the profile
        /// wasn't reachable when they were dealt) are skipped rather than reported as zero —
        /// <see cref="SyncStatDeltaBaselines"/> retries them every frame.
        /// </summary>
        private void PollStatDeltas()
        {
            var active = _challenges.Active;

            for (int i = 0; i < active.Count; i++)
            {
                var a = active[i];
                if (a.Def.Kind != ChallengeKind.StatDelta || float.IsNaN(a.Baseline)) continue;

                float? current = ReadPlayerStat(a.Def.Param);
                if (current == null) continue;

                // Reported to THIS slot, not by param: each stat-delta slot has its own baseline,
                // so the same stat can be worth different progress in different slots (a resumed
                // half-done one beside a freshly dealt one). A param-scoped report would give both
                // whichever delta was computed last.
                //
                // Max-semantics stops a value going backwards; the floor here is for the
                // pathological case of a lifetime stat RESETTING below its own baseline, which
                // would otherwise report a negative and read as "no progress" forever.
                _challenges.ReportSlotMeasure(i, Mathf.Max(0f, current.Value - a.Baseline));
            }

            // Each questline's own reserved slot, on exactly the same terms — a track holds its own
            // Baseline for the same reason a random slot does, and two tracks can be measuring the
            // same stat from different zero points, which is precisely why the report is
            // slot-addressed rather than param-scoped.
            var tracks = _challenges.Tracks;
            for (int i = 0; i < tracks.Count; i++)
            {
                var quest = tracks[i].Current;
                if (quest == null || quest.Def.Kind != ChallengeKind.StatDelta) continue;

                if (float.IsNaN(quest.Baseline))
                {
                    WarnUnbaselined(quest.Def.Id, tracks[i].Label);
                    continue;
                }

                float? questCurrent = ReadPlayerStat(quest.Def.Param);
                if (questCurrent == null) continue;

                _challenges.ReportSlotMeasure(
                    ChallengeEngine.TrackSlot(i), Mathf.Max(0f, questCurrent.Value - quest.Baseline));
            }
        }

        /// <summary>Steps seen un-baselined at a previous poll, and steps already warned about.</summary>
        private readonly HashSet<string> _unbaselinedSeen = new HashSet<string>();
        private readonly HashSet<string> _warnedUnbaselined = new HashSet<string>();

        /// <summary>
        /// Complains, once per step, about a StatDelta questline step that has no baseline.
        ///
        /// Such a step can never register progress: the poll above has nothing to measure from and
        /// skips it, silently, forever. That is exactly how alpha32 shipped with "Craft an axe" —
        /// the first step of the run — quietly doing nothing, because the baseline sync had not been
        /// updated when one questline became two.
        ///
        /// Warns only on the SECOND consecutive poll, a second apart. The baseline sync runs every
        /// playable frame but can legitimately no-op for a frame or two if the player profile is
        /// briefly unreachable, and an error blaming the mod for that would be worse than the
        /// silence it replaces. Two polls later is no longer transient.
        /// </summary>
        private void WarnUnbaselined(string stepId, string trackLabel)
        {
            if (string.IsNullOrEmpty(stepId)) return;
            if (_unbaselinedSeen.Add(stepId)) return;           // first sighting: could be transient
            if (!_warnedUnbaselined.Add(stepId)) return;        // already said so once

            Debug.LogError($"[ICanShowYouTheWorld] Questline step '{stepId}' on the {trackLabel} track has no " +
                           "stat baseline — it can never register progress. This is a bug in the mod, not the save.");
        }

        /// <summary>
        /// Gives every stat-delta slot that lacks one its deal-time zero point. Runs each frame
        /// while playable, so a slot dealt while the player profile was briefly unreachable picks
        /// its baseline up on the next frame that works rather than being stuck at zero progress.
        ///
        /// Only ever fills a NaN: an existing baseline is the run's record of where the player
        /// started, and re-taking it later (on resume, above all) would move the goalposts up to
        /// wherever they've already got to and wipe the progress out. That is exactly why the
        /// baseline is persisted rather than recomputed.
        /// </summary>
        /// <summary>
        /// Snapshots the zero point for every StatDelta challenge that does not have one yet.
        ///
        /// Goes through <see cref="MeasuredChallenges"/> — the SAME enumeration the polls use — and
        /// that sharing is the point. This method used to keep its own copy of "the actives plus the
        /// questline", and when one questline became two in alpha32 the copy was not updated: it
        /// synced only track 0, so every StatDelta step on the CRAFT track never got a baseline, and
        /// PollStatDeltas skips un-baselined slots. "Craft an axe" — the first step of the run —
        /// silently never registered, along with nine other steps across the saga.
        ///
        /// One enumeration means the baseline sync and the polls cannot disagree about what exists.
        /// </summary>
        private void SyncStatDeltaBaselines()
        {
            if (_challenges == null) return;

            foreach (var a in MeasuredChallenges()) SyncStatDeltaBaseline(a);
        }

        private void SyncStatDeltaBaseline(ActiveChallenge a)
        {
            if (a == null || a.Def.Kind != ChallengeKind.StatDelta || !float.IsNaN(a.Baseline)) return;

            float? current = ReadPlayerStat(a.Def.Param);
            if (current == null) return;

            a.Baseline = current.Value;
        }

        /// <summary>
        /// Current value of a lifetime player stat named by its PlayerStatType member, or null when
        /// the name is unknown, the profile isn't reachable, or the stat has no entry yet.
        ///
        /// Reads PlayerProfile.m_playerStats[0].m_stats (a Dictionary&lt;PlayerStatType, float&gt;,
        /// confirmed against the IL) rather than the indexer, which throws on a missing key. In
        /// practice PlayerStats' constructor pre-seeds every member with 0, but a build that adds
        /// an enum member without widening that loop would turn a missing entry into a run-killing
        /// exception every poll.
        ///
        /// Since Valheim 1.0 m_playerStats is an ARRAY, one PlayerStats per achievement difficulty
        /// plus a raw copy at index 0 (PlayerProfile.c_RawStats, which is private). IncrementStat
        /// always writes index 0 and only writes the others when achievements are enabled, so the
        /// raw slot is the one that counts cheated progress too — which is what a run wants.
        /// </summary>
        private float? ReadPlayerStat(string param)
        {
            // The saga's own counters first. They are not PlayerStatType members and never will be,
            // so this is a fall-THROUGH rather than a fallback: an unrecognised name still reaches
            // the real stats below exactly as before.
            switch (param)
            {
                case SagaNames.BowKillsStat:     return _thorsBowKills;
                case SagaNames.StormAnswersStat: return _stormwardAnswers;
            }

            var type = ResolveStatType(param);
            if (type == null) return null;

            try
            {
                var all = Game.instance?.GetPlayerProfile()?.m_playerStats;
                var stats = all != null && all.Length > 0 ? all[0]?.m_stats : null;
                if (stats == null) return null;

                return stats.TryGetValue(type.Value, out float value) ? value : 0f;
            }
            catch (Exception ex)
            {
                LogOnce("read-player-stat", ex);
                return null;
            }
        }

        /// <summary>Parses (once per param string) a PlayerStatType member name; null when this build has no such member.</summary>
        private PlayerStatType? ResolveStatType(string param)
        {
            if (string.IsNullOrEmpty(param)) return null;

            if (_statTypes.TryGetValue(param, out var cached)) return cached;

            PlayerStatType? resolved =
                Enum.TryParse<PlayerStatType>(param, out var parsed) ? parsed : (PlayerStatType?)null;

            if (resolved == null)
            {
                Debug.LogWarning($"[ICanShowYouTheWorld] Unknown PlayerStatType '{param}' — " +
                                 "that stat-delta challenge can never progress.");
            }

            _statTypes[param] = resolved;
            return resolved;
        }

        // --- Boss vigor ---

        /// <summary>
        /// Scales nearby bosses to the power banked so far. The multiplier is read fresh on every
        /// scan but only ever applied to bosses seen for the FIRST time (BossVigor keeps that
        /// bookkeeping), so a boss's health is fixed by the heat and boon count at the moment it
        /// came into view and cannot be moved afterwards.
        /// </summary>
        private void TickBossVigor(float dt)
        {
            var player = Player.m_localPlayer;
            if (player == null) return;

            int boons = _boons?.Held?.Count ?? 0;
            float multiplier = 1f + _cfg.RunBossHpPerBoon * boons + _cfg.RunBossHpPerHeat * _heat.Heat;

            _bossVigor.Tick(dt, player.transform.position, multiplier);
        }

        /// <summary>
        /// Total stack count of every food item carried. "Food" is m_shared.m_food > 0 — the
        /// health an item restores when eaten, which is what separates real food from mead and
        /// other consumables that heal nothing. Counts stacks, not slots, so 2x10 Cooked Meat is
        /// 20 and not 2.
        ///
        /// Only called when a CollectFood challenge is actually active: this walks the whole
        /// inventory, and it runs on the poll timer.
        /// </summary>
        /// <summary>
        /// How many of each named item the player is holding, in ONE pass over the inventory.
        ///
        /// Deliberately not <c>Inventory.CountItems</c>. That method takes a
        /// <c>matchWorldLevel</c> parameter defaulting to TRUE, and silently skips any stack whose
        /// <c>m_worldLevel</c> is below the world's current one — so "Hold 25 Stone" could not be
        /// completed with loose surface stone, which carries the level its zone was generated at
        /// rather than today's, while wood from a freshly felled tree counted normally. A
        /// challenge asking for stone means stone; where it has been lying is not our business.
        ///
        /// Counting here rather than passing the flag also removes the trap instead of stepping
        /// over it, and turns N full scans into one.
        /// </summary>
        private static Dictionary<string, int> CountHeld(Inventory inventory, List<string> names)
        {
            // Same comparison the game makes: the localisation token on shared data. An ask may name
            // either of two items, "A|B" (ItemSources.CountWanted).
            var items = inventory?.GetAllItems();
            var held = items == null
                ? Enumerable.Empty<(string, int)>()
                : items.Where(i => i?.m_shared != null).Select(i => (i.m_shared.m_name, i.m_stack));
            return ItemSources.CountWanted(held, names);
        }

        private static float CountFood(Inventory inventory)
        {
            var items = inventory.GetAllItems();
            if (items == null) return 0f;

            int total = 0;
            foreach (var item in items)
            {
                if (item?.m_shared == null || item.m_shared.m_food <= 0f) continue;
                total += item.m_stack;
            }
            return total;
        }

        // --- Lifecycle helpers ---

        private void FinishRun()
        {
            LastScore = RunScore.Compute(
                _cfg.RunParTimeMinutes * 60f, _elapsed, _heat.Heat, _cfg.RunHeatScoreWeight);

            try { PermanentRecord.RecordScore(Player.m_localPlayer, LastScore); }
            catch (Exception ex) { LogOnce("record-score", ex); }

            // Homestead bests are written whether the run was won or abandoned: the fish was
            // caught either way, and a record you only keep by winning is one most runs never get
            // to set.
            try
            {
                foreach (var record in _records.Achieved)
                    PermanentRecord.RecordHearth(Player.m_localPlayer, record.Id, record.Value, record.Detail);
            }
            catch (Exception ex) { LogOnce("record-hearth", ex); }

            // The reward (2026-10-05): "The Saga of <character>". Composed BEFORE EndRun, which
            // clears the chronicle this page is woven from.
            string sagaPage = WriteSagaPage(_acts.FindIndex(a => a.BossDefeatKey == _finalBossKey), soFar: false);

            _restorePending = !_worldModifiers.RestoreAll();
            _restoreWorldId = _restorePending ? _worldId : null;
            SafeUnapplyAllBoonEffects();
            RestoreLoanedSkills();  // before EndRun: the snapshots are run state EndRun clears
            DeleteState();

            SaveAfterword();

            float finalElapsed = _elapsed;
            EndRun();

            Debug.Log($"[ICanShowYouTheWorld] Run Mode run finished in {FormatTime(finalElapsed)} " +
                      $"— score {LastScore:0.###}.");
            Message($"Run complete! {FormatTime(finalElapsed)} — score {LastScore:0.###}");

            if (sagaPage != null)
            {
                _sagaPageLatest = sagaPage;
                _sagaPageCheckedAt = Time.unscaledTime;
                Announce("The skalds have finished your saga.");
                SagaReward.Open(sagaPage);
            }
        }

        /// <summary>
        /// Writes "The Saga of &lt;character&gt;" for a won run: the myth cut at the act whose god was
        /// the run's FINAL boss (not the act index, which has already moved on by the time the boss
        /// falls), with the chronicle's deeds under each act. Null if anything is missing.
        /// </summary>
        /// <param name="lastActIndex">The last act told; nothing past it is. Negative means the act being played.</param>
        /// <param name="soFar">Read from the BOOK mid-run: no epilogue, no reckoning, one file written over.</param>
        private string WriteSagaPage(int lastActIndex, bool soFar)
        {
            try
            {
                var tale = MythTale();
                if (tale == null)
                {
                    Debug.LogWarning("[ICanShowYouTheWorld] No saga page: the myth is not embedded in this build.");
                    return null;
                }

                var titles = _acts.Select(a => a.Title).ToList();
                var numerals = _acts.Select(a => a.Numeral).ToList();
                int last = lastActIndex < 0 ? _actIndex : lastActIndex;

                var cls = ClassLadder.Find(_classId);
                string character = CharacterName() ?? "the living one";

                var input = new SagaPageInput
                {
                    Character = character,
                    Way = cls != null ? $"{cls.Title}, the {cls.Display}" : null,
                    Tale = tale,
                    ActTitles = titles,
                    ActNumerals = numerals,
                    LastActIndex = last,
                    Deeds = Chronicle.Select(c => new SagaDeed { ActNumeral = c.Act, Step = c.Step, Line = c.Line }).ToList(),
                    Date = DateTime.Now.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture),
                    Gods = _boons != null ? _boons.DefeatedBosses : 0,
                    Time = FormatTime(_elapsed),
                    Heat = _heat.Heat,
                    Score = LastScore,
                    SoFar = soFar,
                };

                return SagaReward.Write(character, SagaPage.Compose(input), soFar);
            }
            catch (Exception ex)
            {
                LogOnce("saga-page", ex);
                return null;
            }
        }

        /// <summary>
        /// The newest saga page for this character, for the lobby's "Read your saga". Cached for a few
        /// seconds: the lobby asks every GUI frame, and the answer is a folder scan.
        /// </summary>
        public string LatestSagaPage
        {
            get
            {
                if (Time.unscaledTime - _sagaPageCheckedAt > 5f)
                {
                    _sagaPageCheckedAt = Time.unscaledTime;
                    _sagaPageLatest = SagaReward.Latest(CharacterName() ?? "the living one");
                }
                return _sagaPageLatest;
            }
        }

        private float _sagaPageCheckedAt = float.NegativeInfinity;
        private string _sagaPageLatest;

        public void OpenSagaPage(string path) => SagaReward.Open(path);

        // --- Ship fittings: gold at the helm, following the captain (owner, 2026-10-05) ---

        /// <summary>Gold, by shared name - what CountItems and RemoveItem compare.</summary>
        private const string CoinsToken = "$item_coins";

        /// <summary>The step that reveals the fittings: Act II's "Raise a raft".</summary>
        private const string RaftStepId = "bf-raft";

        /// <summary>The act whose sea boils. Fire-tar is offered from its start, never before.</summary>
        private const string AshlandsActId = "act7";

        private const float FittingCardSeconds = 30f;


        private const string FittingsLine =
            "A keel is a promise, and gold keeps it. Any helm will take coin now for a stronger sail and a " +
            "harder hull - and what you fit goes with you, to every ship you ever captain.";

        private const string FireTarLine =
            "The sea ahead boils. Tar takes fire the way hide takes rain: any helm will sell you some.";

        private readonly Shipwright _shipwright = new Shipwright();
        private ShipFittingState _fittings = new ShipFittingState();
        private bool _fittingsTold;
        private bool _fireTarTold;
        private bool _fittingCardOpen;
        private float _fittingCardAge;
        private List<ShipFittingOffer> _fittingCard = new List<ShipFittingOffer>();

        /// <summary>The Sæfari at sea (class balance, 2026-10-08): her fittings cost half, her ship sails a tier above them, the sea pays double.</summary>
        private bool IsSaefari => _active && _classId == "saefari" && HoldsBoon("seafarer");

        /// <summary>
        /// What the ships SAIL as. The Sæfari's ship wears a tier above what she bought (Sail, Hull and Ward, to III); every
        /// other captain's wears what was bought. Read only where the numbers are applied (the shipwright, the ward's pulse) -
        /// never where fittings are bought, shown as owned, or saved, so losing the way hands back exactly what she paid for.
        /// </summary>
        private ShipFittingState EffectiveFittings() => IsSaefari ? ShipFittings.TierAbove(_fittings) : _fittings;

        /// <summary>The weapon bonuses held have reached WayRules.WeaponCeiling; the BOONS page says so.</summary>
        public bool WeaponCeilingReached => _active && _boonEffects != null && _boonEffects.WeaponCeilingReached;

        /// <summary>The helm's card is up. The window draws it in the offer's place.</summary>
        public bool FittingCardOpen => _active && _fittingCardOpen;

        /// <summary>What the card offers, fixed between purchases so every GUI pass of a frame agrees.</summary>
        public IReadOnlyList<ShipFittingOffer> FittingCard => _fittingCard;

        /// <summary>"Sail II · Hull I", or empty.</summary>
        public string FittedSummary => ShipFittings.Summary(_fittings);

        /// <summary>
        /// Whether the helm offers fittings yet: the run has built a ship, or the raft step is done
        /// (in this act or an earlier one). The ship is enough on its own because the point is to
        /// reach a god across the water (owner, 2026-10-05: "make it easy for players to travel by
        /// boat if a boss is in a different biome") - and that crossing can come before the step.
        /// </summary>
        public bool FittingsRevealed => _active && (_builtSeen.Contains(ShipCategory) || RecipeStepDone(RaftStepId));

        /// <summary>The build category a ship counts as (PieceCategories).</summary>
        private const string ShipCategory = "Ship";

        /// <summary>Coins in the pack, for the card.</summary>
        public int CoinsCarried
        {
            get
            {
                try { return Player.m_localPlayer?.GetInventory()?.CountItems(CoinsToken) ?? 0; }
                catch { return 0; }
            }
        }

        private bool FireTarTold
        {
            get
            {
                int at = _acts.FindIndex(a => a.Id == AshlandsActId);
                return at >= 0 && _actIndex >= at;
            }
        }

        /// <summary>Once a second: the reveal lines, then the fittings onto every loaded ship.</summary>
        private void PollShipwright()
        {
            try
            {
                bool revealed = FittingsRevealed;

                if (revealed && !_fittingsTold)
                {
                    _fittingsTold = true;
                    if (!TrySpawnRaven("fittings", FittingsLine)) Message(FittingsLine);
                    SaveState();
                }

                if (revealed && FireTarTold && !_fireTarTold)
                {
                    _fireTarTold = true;
                    Announce(FireTarLine);
                    SaveState();
                }

                _shipwright.Tick(_fittings, revealed, EffectiveFittings());
            }
            catch (Exception ex) { LogOnce("shipwright", ex); }
        }

        /// <summary>When the helm was last looked at, by Time.time - see HandleHelmInput.</summary>
        private float _helmHoveredAt = float.NegativeInfinity;

        /// <summary>
        /// Shift+E at the helm opens the fitting card. Read here rather than through a collider on the
        /// ship (see Shipwright's remarks for why that would throw you overboard).
        /// </summary>
        /// <remarks>
        /// The game handles the same press too - ShipControlls.Interact ignores alt, so Shift+E also
        /// takes the helm - and nobody knows whose Update runs first that frame. So the helm counts as
        /// looked at for a moment after the look ends, and being at the helm counts as looking at it.
        /// Both are remembered, not just read: at the helm, the same press LETS GO of it, and when the
        /// game's Update runs first the player is no longer aboard the helm by the time this reads -
        /// which is how Shift+E failed to close the card on the owner's Mac (2026-10-08).
        /// </remarks>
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

                if (Time.time - _helmHoveredAt <= 0.3f || player.IsAttachedToShip()) OpenFittingCard(player);
            }
            catch (Exception ex) { LogOnce("helm-input", ex); }
        }

        /// <summary>
        /// The helm's second key. Never over another card: the keys would mean two things. Pressed while the card is up,
        /// it closes it (owner, 2026-10-08: "Do I close the fittings window with Shift E again?").
        /// </summary>
        private bool OpenFittingCard(Humanoid user)
        {
            if (!_active) return false;
            if (_fittingCardOpen)
            {
                _fittingCardOpen = false;
                return true;
            }
            if (_classChoicePending || (_boons != null && _boons.OfferShown))
            {
                Message("Not now - answer the card that is up first.");
                return true;
            }

            _fittingCard = ShipFittings.Offers(_fittings, FireTarTold, _seaRavenTold, saefari: IsSaefari);
            if (_fittingCard.Count == 0)
            {
                Message("The ship carries everything gold can fit.");
                return true;
            }

            _fittingCardOpen = true;
            _fittingCardAge = 0f;
            return true;
        }

        /// <summary>Times the card out, and closes it the moment another card wants the keys.</summary>
        private void TickFittingCard(float dt)
        {
            if (!_fittingCardOpen) return;
            _fittingCardAge += dt;
            if (_fittingCardAge >= FittingCardSeconds || _classChoicePending ||
                (_boons != null && _boons.OfferShown))
                _fittingCardOpen = false;
        }

        private void BuyFitting(ShipFittingOffer offer)
        {
            var inv = Player.m_localPlayer?.GetInventory();
            if (inv == null || offer == null) return;

            int coins = inv.CountItems(CoinsToken);
            if (coins < offer.Price)
            {
                Message($"{offer.Name} costs {offer.Price} coins. You carry {coins}.");
                return;
            }

            inv.RemoveItem(CoinsToken, offer.Price);
            _fittings = ShipFittings.Bought(_fittings, offer.Kind);
            _shipwright.Tick(_fittings, true, EffectiveFittings());   // on the water now, not next second
            Message($"{offer.Name}: {offer.Effect}.");
            Debug.Log($"[ICanShowYouTheWorld] Ship fitted: {offer.Name} for {offer.Price} coins - now {ShipFittings.Summary(_fittings)}.");
            SaveState();

            // Stay open for the next tier, with a fresh clock; close when there is nothing left.
            _fittingCard = ShipFittings.Offers(_fittings, FireTarTold, _seaRavenTold, saefari: IsSaefari);
            _fittingCardAge = 0f;
            if (_fittingCard.Count == 0) _fittingCardOpen = false;
        }

        // --- Wind for the voyage: the god's wind and the Wind-horn (owner, 2026-10-05) ---

        private const string GodWindLine =
            "The sky wants that god reached. Point your prow at it, and the wind will come round.";

        private readonly SagaWinds _winds = new SagaWinds();

        /// <summary>Where this act's god's altar stands, once the MAP shows it; see ActAltarOnMap.</summary>
        private Vector3? _actAltarAt;
        private int _altarForAct = -1;
        private float _altarLookedAt = float.NegativeInfinity;

        private bool _godWindTold;

        // The sea answers the heat (2026-10-08): see SeaWatch and SeaDanger.
        private const string SeaRavenLine =
            "The sea has found your wake. The hotter you burn, the more of it comes. A ward at the helm keeps the worst of it off.";
        private bool _seaRavenTold;
        private SeaWatch _sea;
        private SeaWatch Sea => _sea ?? (_sea = new SeaWatch(Message, SeaFirstEncounter, () => _rng));

        private SeaSettings SeaSettingsNow() => new SeaSettings
        {
            Enabled = _cfg.RunSeaDanger,
            Heat = _heat.Heat,
            FullHeat = _cfg.RunSeaFullHeat,
            PeakPerMinute = _cfg.RunSeaPeakPerMinute,
            ActIndex = _actIndex,
            WardTier = EffectiveFittings().Ward,
            WardOnFoot = IsSaefari,
            LandWardTier = IsSaefari ? WayRules.LandWardTier(_fittings.Ward, DefeatedBosses) : 0,
            StormUntil = _boonEffects.StormUntil,
        };

        /// <summary>The raven speaks of the sea once a run, at its first encounter; that also unlocks the Ward.</summary>
        private void SeaFirstEncounter()
        {
            if (_seaRavenTold) return;
            _seaRavenTold = true;
            if (!TrySpawnRaven("sea", SeaRavenLine)) Message(SeaRavenLine);
            SaveState();
        }

        private void PollSea()
        {
            try { Sea.Tick(Player.m_localPlayer, SeaSettingsNow()); }
            catch (Exception ex) { LogOnce("sea", ex); }
        }
        private float _hornBlownAt = float.NegativeInfinity;

        /// <summary>
        /// The act's god's altar, if a boss pin on the map marks it - null otherwise.
        /// </summary>
        /// <remarks>
        /// Read off the MAP, not remembered from the moment the saga pinned it: the saga pins once, at
        /// the discovery step, and a run resumed later in the act (or after a restart) never pins
        /// again, so a remembered position would be gone while the pin is plainly still there. Any
        /// boss pin within a few metres of an instance of this act's altar counts - the saga's own, or
        /// the Vegvisir's if the player read one. Either way it is on the map, so the wind can never
        /// point anywhere the player has not already been shown. Looked for every few seconds until
        /// found, then kept for the act.
        /// </remarks>
        private Vector3? ActAltarOnMap()
        {
            if (_altarForAct != _actIndex)
            {
                _altarForAct = _actIndex;
                _actAltarAt = null;
                _altarLookedAt = float.NegativeInfinity;
            }
            if (_actAltarAt.HasValue || Time.time - _altarLookedAt < 5f) return _actAltarAt;
            _altarLookedAt = Time.time;

            try
            {
                if (_actIndex < 0 || _actIndex >= _acts.Count) return null;
                string key = _acts[_actIndex].BossDefeatKey;
                var boss = Bosses.FirstOrDefault(b => b.defeatKey == key);
                var zone = ZoneSystem.instance;
                if (boss.locName == null || zone == null || Minimap.m_pins == null) return null;

                foreach (var pin in Minimap.m_pins)
                {
                    if (pin == null || pin.m_type != Minimap.PinType.Boss) continue;
                    if (!zone.FindClosestLocation(boss.locName, pin.m_pos, out var altar)) continue;
                    var gap = altar.m_position - pin.m_pos;
                    gap.y = 0f;
                    if (gap.magnitude > 60f) continue;
                    _actAltarAt = altar.m_position;
                    Debug.Log($"[ICanShowYouTheWorld] The god's wind knows the way: {boss.locName} at {altar.m_position:0}.");
                    break;
                }
            }
            catch (Exception ex) { LogOnce("altar-on-map", ex); }

            return _actAltarAt;
        }

        /// <summary>The horn is owned. For the HUD's ability bar.</summary>
        public bool WindHornOwned => _active && ShipFittings.HasWindHorn(_fittings);

        /// <summary>Seconds until the horn can be blown again; 0 when ready.</summary>
        public float WindHornCooldown => SagaWind.HornCooldownLeft(Time.time, _hornBlownAt);

        /// <summary>
        /// Once a second: the god's wind on while the ship the player is aboard points at the act's
        /// pinned altar, off otherwise. The raven says so the first time it blows.
        /// </summary>
        private void PollWinds()
        {
            try
            {
                var player = Player.m_localPlayer;
                if (player == null) return;

                var ship = Ship.GetLocalShip();
                bool blows = false;
                Vector3? altar = ship != null ? ActAltarOnMap() : null;
                if (ship != null && altar.HasValue)
                {
                    Vector3 prow = ship.transform.forward;
                    Vector3 toAltar = altar.Value - ship.transform.position;
                    blows = SagaWind.GodWindBlows(true, true,
                        SagaWind.Heading(prow.x, prow.z), SagaWind.Heading(toAltar.x, toAltar.z));
                }

                _winds.SetGodWind(player, blows);

                if (blows && !_godWindTold)
                {
                    _godWindTold = true;
                    if (!TrySpawnRaven("godswind", GodWindLine)) Message(GodWindLine);
                    Debug.Log("[ICanShowYouTheWorld] The god's wind blows for the first time this run.");
                    SaveState();
                }
            }
            catch (Exception ex) { LogOnce("winds", ex); }
        }

        /// <summary>
        /// The up arrow blows the Wind-horn: at sea only, then ten minutes to recover. Not while chat
        /// or any panel has the keyboard - the up arrow is chat's history key.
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
                Message("The horn calls a wind for a sail. Blow it at sea.");
                return;
            }

            float left = WindHornCooldown;
            if (left > 0f)
            {
                Message($"The horn has no breath in it yet. {Mathf.CeilToInt(left / 60f)} more minutes.");
                return;
            }

            _hornBlownAt = Time.time;
            _winds.BlowHorn(player);
            Sea.HornBlown();   // noise: the sea answers
            Message("The horn sounds, and the wind comes round behind you.");
            Debug.Log("[ICanShowYouTheWorld] The Wind-horn blown: two minutes of wind.");
        }

        /// <summary>
        /// The myth cut into its tales, read once from the DLL. Null when it is not embedded.
        /// </summary>
        private SagaTale MythTale()
        {
            if (_mythTale != null || _mythMissing) return _mythTale;
            string myth = SagaReward.LoadMyth();
            if (string.IsNullOrEmpty(myth)) { _mythMissing = true; return null; }
            _mythTale = SagaTale.Split(myth, _acts.Select(a => a.Title).ToList());
            return _mythTale;
        }

        private SagaTale _mythTale;
        private bool _mythMissing;

        /// <summary>
        /// The title of the last act whose god has fallen this run and whose tale the myth tells, or
        /// null - what the BOOK's "read your saga so far" line names.
        /// </summary>
        /// <remarks>
        /// The BOOK and the saga page stay two texts (owner, 2026-10-05: "Keep them separate?"): the
        /// BOOK is the short record read mid-fight, the myth is long prose for a browser. They are
        /// linked instead: each god felled writes a chapter of the myth, readable from the BOOK. The
        /// act being played is never told - its tale names the speakers and how each one ends.
        /// </remarks>
        public string SagaWrittenThrough
        {
            get
            {
                if (!_active || _actIndex <= 0) return null;
                var tale = MythTale();
                if (tale == null) return null;
                for (int i = Math.Min(_actIndex, _acts.Count) - 1; i >= 0; i--)
                    if (i < tale.Tales.Count && !string.IsNullOrEmpty(tale.Tales[i])) return _acts[i].Title;
                return null;
            }
        }

        /// <summary>Writes the saga as far as the last god felled, and opens it.</summary>
        public void ReadSagaSoFar()
        {
            if (!_active || _actIndex <= 0) return;
            string path = WriteSagaPage(_actIndex - 1, soFar: true);
            if (path != null) SagaReward.Open(path);
        }

        /// <summary>Tears down the active-run state, leaving LastScore and the splits for the HUD.</summary>
        private void EndRun()
        {
            _active = false;

            // The saga's recipes, dreams and raids are run-only: outside a run the game is vanilla.
            _recipes.Remove();
            _shipwright.Restore();
            SagaItems.SetElementScale(1f);   // the bow ships unscaled; the SetThorsBowElement below re-applies it
            _fittingCardOpen = false;
            _winds.Clear(Player.m_localPlayer);
            CreatureDressing.Forget();
            _corpseAt = null;

            // Thor's bow ships as lightning. UnapplyAll has normally put it back already; this is the
            // path that holds when an earlier unapply threw, because the bow outlives the run and a
            // fire bow in the lobby is a loan that was never repaid.
            _items.SetThorsBowElement(ICanShowYouTheWorld.RunMode.BowElement.Lightning);

            // The pins are run-only for the same reason: a map with the thane's graves on it after
            // the saga is over points at a man who is no longer there. Never saved, so nothing is
            // left in the character's map data either way; this takes them off the live map.
            SagaPins.HideAll();

            // Act II's voices are run-only too. Haldor gets his own talk back and the world loses
            // the key his answer set - global keys are saved with the world.
            _keeper?.Reset();
            _drowned?.Reset();
            _frozenOne?.Reset();
            _harvester?.Reset();
            _lantern?.Reset();
            _charred?.Reset();
            ClearBorrowedGlow();
            _haldor.Detach();
            _witch.Detach();
            _hildir.Detach();
            TraderVoice.ClearKeys(SagaNames.IsHaldorKey);

            // Not an offer: the world the run ended in has just been asked and answered. Clearing
            // the WORLD would re-offer the saga the moment the abandon finished, which reads as the
            // mode arguing with the player.
            _lobbyOfferPending = false;
            _dreams.Remove();
            _raids.Reset();

            // The dev speed boost is a loan, and the run ending is the last chance to repay it.
            DevRestoreSpeed();

            // So is the music. The race cue latches until something releases it, and a run that
            // ends mid-race would otherwise leave the drums playing into the lobby.
            if (_raceMusicPlayed)
            {
                _raceMusicPlayed = false;
                StopRaceMusic();
            }

            if (_challenges != null)
            {
                _challenges.Completed -= OnChallengeCompleted;
                _challenges.Failed -= OnChallengeFailed;
            }
            if (_boons != null)
            {
                _boons.Gained -= OnBoonGained;
                _boons.Lost -= OnBoonLost;
            }

            _challenges = null;
            _boons = null;
            _pollTimer = 0f;
            _saveTimer = 0f;
            _noArmorSeconds = 0f;
            _noArmorChallengeIds.Clear();
            _accountedBossKeys.Clear();
            _worldId = null;
            _runCharacter = null;
            _frozen = false;
            ResetOutageTracking();
            _trackedPlayer = null;

            // The way goes with the run. Its boons were unapplied with the rest above; a resumed
            // run reads the id back from the save.
            _classId = null;
            SetFavoured();   // the engine is null by now, so this does nothing; it keeps every write of the way followed by it
            _classChoicePending = false;

            // Run state, so it goes with the run. The paths that END a run call RestoreLoanedSkills
            // first; SuspendRun deliberately does not — that run is still live, the character keeps
            // the loaned levels, and the originals ride the save file back in on resume.
            _skillLoans.Clear();

            // Restores, then clears. Boss health is the one Run Mode effect written straight into
            // the world's own data, so it has to be given back the way world modifiers are — a
            // run that ended must leave no permanently tougher boss behind.
            _bossVigor.RestoreAll();

            HudNotice = null;
        }

        /// <summary>Clears the world-outage clocks and the pending outage flush; no run, nothing owed.</summary>
        private void ResetOutageTracking()
        {
            _worldGoneSeconds = 0f;
            _worldPresentSeconds = 0f;
            _outageSaveOwed = false;
        }

        /// <summary>
        /// Unloads the run from memory without ending it: boon effects come off and the engines go,
        /// but the world keeps the run's modifiers and the state file stays on disk, because the run
        /// is not over. It comes back the moment its own character loads its own world again —
        /// RunStorage is per-character and <see cref="TryResumePending"/> matches the world, so
        /// resume is already the exact inverse of this.
        ///
        /// This replaces freezing-forever, which was the root of three separate faults from one
        /// cause — the run outliving its world inside a single game process. A frozen run kept its
        /// HUD strip and boon state alive at the main menu and on the NEXT character's world, its
        /// timer never counted, and it could not be abandoned there either (the abandon guard
        /// correctly refuses to write world A's rates into world B). A suspended run cannot do any
        /// of that: outside its own world it does not exist.
        ///
        /// World modifiers are deliberately NOT restored here. They belong to a run that is still
        /// live, and restoring would need the run's world loaded anyway — which, by definition of
        /// this method, it is not. Any outstanding restore debt (_restorePending/_restoreWorldId)
        /// survives untouched and still flushes if that world comes back.
        /// </summary>
        private void SuspendRun(string reason)
        {
            string worldId = _worldId;
            string character = _runCharacter ?? "its character";

            // The player may already be gone; every boon seam is null-safe about that.
            SafeUnapplyAllBoonEffects();
            EndRun();

            // Back to an ordinary "saved run sitting on disk" situation — the one-shot resume
            // must be allowed to fire again, and any parked state belongs to the run just unloaded.
            _resumeAttempted = false;
            _pendingResume = null;
            _idleWorld = null;
            _idleCharacter = null;

            Debug.Log($"[ICanShowYouTheWorld] Run suspended ({reason}) — resumes when {character} " +
                      $"loads world {worldId ?? "it started in"}.");
        }

        /// <summary>
        /// The challenge tier ceiling for a world with <paramref name="defeated"/> of the five run
        /// bosses already down: one tier of headroom above what's cleared. A fresh world therefore
        /// offers Meadows and Black Forest content, and each boss kill opens the next biome.
        /// </summary>
        private static int MaxTierForDefeatedCount(int defeated) => defeated + 1;

        /// <summary>
        /// Re-reads world progression and re-gates the challenge pool. Counts ALL five defeat keys
        /// that are true, pre-existing kills included: the ladder tracks what the WORLD has opened
        /// up, not what this run has personally killed.
        ///
        /// A missing ZoneSystem leaves the ceiling where it is rather than tightening it — a
        /// transient null must not suddenly make already-dealt challenges above-tier.
        /// </summary>
        private void RefreshMaxTier()
        {
            if (_challenges == null) return;

            var zone = ZoneSystem.instance;
            if (zone == null) return;

            _challenges.MaxTier = MaxTierForDefeatedCount(
                Bosses.Count(b => SafeGetGlobalKey(zone, b.defeatKey)));
        }

        /// <summary>
        /// Prints what the live game knows about boss altars, once per run start: every ZNetScene
        /// prefab carrying an OfferingBowl (with the boss prefab it spawns and the global key it
        /// sets), and every registered location whose name looks like a boss's. Diagnostics only.
        ///
        /// It exists for one reason: a boss's prefab, altar location and defeat key are asset data,
        /// and 1.0 added a boss (the Deep North's) whose three names this build does not know. Act
        /// VIII stays a placeholder until these lines have been read from a 1.0 game — grep the
        /// log for "Boss registry".
        /// </summary>
        private static void LogBossRegistry()
        {
            try
            {
                var scene = ZNetScene.instance;
                if (scene != null && scene.m_prefabs != null)
                {
                    int found = 0;
                    foreach (var prefab in scene.m_prefabs)
                    {
                        if (prefab == null) continue;
                        var bowl = prefab.GetComponent<OfferingBowl>();
                        if (bowl == null) continue;

                        found++;
                        string boss = bowl.m_bossPrefab != null ? bowl.m_bossPrefab.name : "(none)";
                        // The bowl's own key is empty for the Frozen King; the boss sets one itself.
                        string sets = bowl.m_bossPrefab?.GetComponent<Character>()?.m_defeatSetGlobalKey;
                        Debug.Log($"[ICanShowYouTheWorld] Boss registry: altar prefab '{prefab.name}' " +
                                  $"boss='{boss}' key='{bowl.m_setGlobalKey}' boss sets='{sets}' name='{bowl.m_name}'");
                    }

                    if (found == 0)
                        Debug.Log("[ICanShowYouTheWorld] Boss registry: no OfferingBowl prefab in ZNetScene — " +
                                  "the altars may live only inside location prefabs.");
                }

                var zone = ZoneSystem.instance;
                if (zone != null && zone.m_locations != null)
                {
                    string[] marks = { "boss", "king", "altar", "throne", "queen", "fader", "dragon", "eikthyr", "bonemass", "gdking", "north" };
                    var names = zone.m_locations
                        .Where(l => l != null && !string.IsNullOrEmpty(l.m_prefabName))
                        .Select(l => l.m_prefabName)
                        .Where(n => marks.Any(m => n.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0))
                        .Distinct()
                        .OrderBy(n => n)
                        .ToArray();

                    Debug.Log($"[ICanShowYouTheWorld] Boss registry: boss-like locations ({names.Length}): " +
                              string.Join(", ", names));
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ICanShowYouTheWorld] Boss registry could not be read: " + ex.Message);
            }
        }

        /// <summary>
        /// Checks the act table's own invariants at run start.
        ///
        /// ActDefinitionTests covers these rules, but only against a stand-in table — the real one
        /// lives here, in game-coupled code the unit harness deliberately excludes. So the rules are
        /// asserted against the REAL table at runtime, where a content edit that breaks one shows up
        /// on the next launch instead of in a run hours later.
        /// </summary>
        /// <summary>
        /// Every challenge definition this build ships: the random pool and every built act's
        /// tracks. A placeholder act's stand-in names are left out on purpose — they are not the
        /// game's and the validator would cry wolf at every run start. See ActDefinition.Placeholder.
        ///
        /// Validation needs both. A threshold that is impossible is just as broken in a pool
        /// bounty as in a questline step, and the pool is where the fishing bounties live.
        /// </summary>
        private IEnumerable<ChallengeDefinition> AllChallengeDefinitions() =>
            BuildFullPool().Concat(_acts.Where(a => !a.Placeholder).SelectMany(a => a.AllSteps));

        private void ValidateActs()
        {
            // Duplicate step ids are the dangerous one, and with tracks the hazard is now
            // two-dimensional. RestoreTrack resolves a saved position by id against ONE track's
            // chain, so an id appearing twice anywhere lets a resume seat the wrong step — and a
            // step is complete the moment Progress >= Target, so that can fire an unearned
            // completion, rewards and all, on the first tick.
            var ids = _acts.SelectMany(a => a.AllSteps).Select(c => c.Id).ToList();
            var duplicates = ids.GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

            if (duplicates.Count > 0)
                Debug.LogError("[ICanShowYouTheWorld] Duplicate questline step ids across acts/tracks — a " +
                               $"resume can seat the wrong step: {string.Join(", ", duplicates.ToArray())}");

            foreach (var act in _acts)
            {
                if (act.Placeholder)
                {
                    Debug.Log($"[ICanShowYouTheWorld] {act.Label} is a PLACEHOLDER — its names are stand-ins and " +
                              "were not validated. Fill it in from the 'Boss registry' lines, then drop the flag.");
                    continue;
                }

                if (!Bosses.Any(b => b.defeatKey == act.BossDefeatKey))
                    Debug.LogError($"[ICanShowYouTheWorld] {act.Label} names a boss key no boss has: '{act.BossDefeatKey}'.");

                // The BOSS lives on the hunt track, and its last step being the boss is what makes
                // "the act is over" observable. A craft track may legitimately be short or even
                // empty; a hunt track that does not end on a kill cannot end the act.
                var hunt = act.Tracks.FirstOrDefault(t => t.Id == HuntTrackId);
                if (hunt == null || hunt.Chain.Count == 0)
                {
                    Debug.LogError($"[ICanShowYouTheWorld] {act.Label} has no hunt track — its boss is unreachable.");
                    continue;
                }

                var last = hunt.Chain.LastOrDefault();
                if (last == null || last.Kind != ChallengeKind.KillPrefab)
                    Debug.LogError($"[ICanShowYouTheWorld] {act.Label}'s hunt track does not end on its boss " +
                                   $"(last step '{last?.Id ?? "none"}').");

                // The discovery step must sit immediately before the boss, ON THE SAME TRACK.
                //
                // The "ends on a kill" check above passed happily while the discovery step was
                // filed under CRAFT by the Kind-based routing — the hunt track still ended on the
                // boss, it had simply lost the step that was supposed to precede it, and Eikthyr's
                // name turned up at the end of the crafting questline instead. An invariant that
                // only looks at the last element cannot see a missing one.
                // The light race must sit on the HUNT track. It changed Kind in alpha61
                // (KillPrefab -> PlayerEvent) and silently fell to CRAFT, because Kind is only a
                // PROXY for track — the same trap that once filed "Kill Eikthyr" under crafting.
                // The hunt then jumped from the spirit straight to the Herald, and the act's
                // centrepiece was queued behind the bench upgrades.
                foreach (var race in act.AllSteps.Where(c =>
                             c.Kind == ChallengeKind.PlayerEvent && c.Param == StolenLights.TakenEvent))
                {
                    var huntTrack = act.Tracks.FirstOrDefault(t => t.Id == HuntTrackId);
                    if (huntTrack == null || !huntTrack.Chain.Any(c => c.Id == race.Id))
                        Debug.LogError($"[ICanShowYouTheWorld] {act.Label}: the light race '{race.Id}' is not " +
                                       "on the hunt track — the hunt will skip its centrepiece.");
                }

                // A gate naming a track this act does not have is VACUOUS by design, so that a
                // dropped track cannot deadlock a boss — which means a typo in the name disables
                // the gate silently. Since every real gate names a track in its own act, that is
                // checkable.
                foreach (var gated in act.AllSteps.Where(c => !string.IsNullOrEmpty(c.RequiresTrackComplete)))
                {
                    if (!act.Tracks.Any(t => t.Id == gated.RequiresTrackComplete))
                        Debug.LogError($"[ICanShowYouTheWorld] {act.Label} step '{gated.Id}' waits on track " +
                                       $"'{gated.RequiresTrackComplete}', which this act does not have — the gate does nothing.");
                }

                var discovery = act.AllSteps.FirstOrDefault(c => c.Kind == ChallengeKind.DiscoverLocation);
                if (discovery == null)
                {
                    Debug.LogError($"[ICanShowYouTheWorld] {act.Label} has no discovery step — its finale is unearned.");
                }
                else
                {
                    int discoveryIndex = hunt.Chain.IndexOf(discovery);
                    if (discoveryIndex < 0)
                        Debug.LogError($"[ICanShowYouTheWorld] {act.Label}'s discovery step '{discovery.Id}' is not on " +
                                       "the hunt track — check its Track override.");
                    else if (discoveryIndex != hunt.Chain.Count - 2)
                        Debug.LogError($"[ICanShowYouTheWorld] {act.Label}'s discovery step '{discovery.Id}' is not " +
                                       "immediately before the boss.");
                }
            }

            // A build category may appear in ONE act only. _builtSeen latches for the whole run, so
            // a category an earlier act already satisfied is reported as built from the moment a
            // later act's step is dealt — the step completes instantly and hands over its reward for
            // nothing. This is invisible in review and obvious in play, which is the worst
            // combination, so it is checked here.
            // The SIDE POOL is scanned alongside the acts, and it was the hole in this check.
            //
            // The scan walked _acts only, so it could see two acts claiming a category and was
            // blind to a side challenge claiming one an act already had. s-boat sat in that blind
            // spot the whole time: build the raft in Act II and it completes for free the moment
            // it is dealt, paying two heat, with the validator reporting all clear. A check whose
            // coverage is narrower than the bug it describes is the more dangerous half of having
            // a check at all.
            var groups = _acts
                .Select(a => new { Label = a.Label, Steps = (IEnumerable<ChallengeDefinition>)a.AllSteps })
                .Concat(new[] { new { Label = "the side pool", Steps = (IEnumerable<ChallengeDefinition>)BuildFullPool() } });

            var categoryOwners = new Dictionary<string, string>();
            foreach (var group in groups)
            {
                foreach (var category in group.Steps
                             .Where(c => c.Kind == ChallengeKind.BuildPiece && !string.IsNullOrEmpty(c.Param))
                             .Select(c => c.Param)
                             .Distinct())
                {
                    if (categoryOwners.TryGetValue(category, out var owner))
                        Debug.LogError($"[ICanShowYouTheWorld] Build category '{category}' is used by both " +
                                       $"{owner} and {group.Label} — the run-long latch will auto-complete the later one.");
                    else
                        categoryOwners[category] = group.Label;
                }
            }
        }

        /// <summary>
        /// Tells the boon engine how far the world has got, for <see cref="BoonDefinition.MinBosses"/>.
        ///
        /// Derived from the world's own keys rather than stored, exactly as the act index is, so a
        /// resume and a run started on an already-progressed world both gate correctly without any
        /// new save state.
        /// </summary>
        private void TeachClassRung()
        {
            try
            {
                if (_classId == null || _boons == null) return;
                var due = ClassDue().ToList();
                if (due.Count == 0) return;

                // Taught where the god fell, not at the graves (owner, 2026-10-05). Walking back
                // to the thane after every boss was a trip with nothing in it - the boss is usually
                // far from home and he only stands by day - and a rung that waited there was missed
                // once already. The thane chooses and lays down a way; the ladder teaches itself.
                var names = new List<string>();
                foreach (var id in due)
                {
                    if (!_boons.Grant(id)) continue;
                    var def = _boons.Held.FirstOrDefault(h => h.Def.Id == id)?.Def;
                    string key = BoonKeys.Label(id);
                    names.Add((def?.Display ?? id) + (string.IsNullOrEmpty(key) ? "" : " " + key));
                }
                if (names.Count == 0) return;
                SaveState();

                // Hugin AND a centre-screen line. The raven alone was missed: it lands while the
                // boss's drop and the trophy are what the player is looking at (2026-09-27). Keyed by
                // the boss count, so the next run hears it again.
                string cls = ClassLadder.Find(_classId)?.Display ?? _classId;
                string line = $"The way of the {cls} deepens: {string.Join(", ", names)}.";
                TrySpawnRaven($"class-rung-{_boons.DefeatedBosses}", line);
                Message(line, true);
                Debug.Log($"[ICanShowYouTheWorld] The way of the {cls}: taught {names.Count} at {_boons.DefeatedBosses} gods down.");
            }
            catch (Exception ex) { LogOnce("class-rung", ex); }
        }

        private void RefreshBoonGate()
        {
            if (_boons == null) return;

            var zone = ZoneSystem.instance;
            if (zone == null) return;

            _boons.DefeatedBosses = Bosses.Count(b => SafeGetGlobalKey(zone, b.defeatKey));
        }

        /// <summary>
        /// A recipe's step gate: done in the current act's tracks, OR the step belongs to an act
        /// already behind the player.
        /// </summary>
        /// <remarks>
        /// StepDone reads only the current act's chains, so every Stormsworn piece's recipe went
        /// away the moment its act ended - a helm taught in Act II could not be re-made or upgraded
        /// in Act III. Found in review on 2026-10-05; it predates Act II's voices.
        /// </remarks>
        private bool RecipeStepDone(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (_challenges != null && StepPredicates.StepDone(_challenges.Tracks, id)) return true;

            for (int i = 0; i < _actIndex && i < _acts.Count; i++)
                if (_acts[i].AllSteps.Any(d => d != null && d.Id == id)) return true;
            return false;
        }

        /// <summary>
        /// Which act the run is in: the number of bosses the WORLD records as dead, clamped to the
        /// last act.
        ///
        /// Derived rather than stored, deliberately. It cannot drift from the world, a resume
        /// recomputes it instead of trusting a save, and a run started on a world that already
        /// killed Eikthyr correctly begins in Act II rather than replaying the Meadows. It is the
        /// same reading <see cref="RefreshMaxTier"/> already takes, for the same reasons.
        ///
        /// Returns the current index unchanged when the world is not loaded — a momentary null
        /// ZoneSystem must not read as "no bosses dead" and throw the run back to Act I.
        /// </summary>
        private int CurrentActIndex()
        {
            var zone = ZoneSystem.instance;
            if (zone == null) return _actIndex;

            int defeated = Bosses.Count(b => SafeGetGlobalKey(zone, b.defeatKey));
            return Mathf.Clamp(defeated, 0, _acts.Count - 1);
        }

        /// <summary>
        /// Seats the act the world says the run is in, swapping the questline chain if it changed.
        ///
        /// <paramref name="announce"/> distinguishes a TRANSITION from a restore: crossing into an
        /// act mid-run is an event worth a banner, whereas starting or resuming into one is just
        /// where the run already was, and announcing that on every resume would be noise.
        /// </summary>
        private void RefreshAct(bool announce)
        {
            if (_challenges == null) return;

            int next = CurrentActIndex();
            bool changed = next != _actIndex;
            _actIndex = next;

            // Re-seat even when the index is unchanged if nothing is seated yet: this is also the
            // path that installs the act's tracks at run start.
            if (!changed && _challenges.Tracks.Count > 0) return;

            var own = _acts[_actIndex].Tracks;
            var live = _challenges.Tracks.ToList();
            var seated = ActDefinition.SeatingFor(_acts, _actIndex, live);

            // SetTracks seats every chain at its beginning, so a carried track's position has to
            // be put back afterwards or the hearth would restart from step one.
            var carried = seated
                .Where(x => !own.Any(o => o.Id == x.Id))
                .Select(x => live.FirstOrDefault(l => l.Id == x.Id))
                .Where(x => x != null)
                .Select(x => new
                {
                    x.Id,
                    x.Index,
                    Progress = x.Current?.Progress ?? 0f,
                    StepId = x.Current?.Def?.Id,
                    // Carried for the same reason Progress is: a track that crosses an act boundary
                    // holding a half-finished kill list must keep the kills it has.
                    Subs = x.Current?.SubProgress?.ToList(),
                })
                .ToList();

            _challenges.SetTracks(seated);

            foreach (var c in carried)
                _challenges.RestoreTrack(c.Id, c.Index, c.Progress, c.StepId, c.Subs);

            if (!announce || !changed) return;

            var act = _acts[_actIndex];
            Announce(act.Banner);

            // The CARD is the real announcement, and now the ONLY one on screen. The chat line
            // above is a log, not a surface. The centre-screen Message that used to sit here said
            // the same words a second time in smaller type, half a screen away — two banners for
            // one event, which reads as a bug rather than as emphasis (owner: "There are two ACT 2
            // banners, one big and one smaller. Keep the big.").
            ActCardTitle = act.Banner;
            ActCardEpigraph = act.Epigraph;
            ActCardShownAt = Time.time;

            TrySpawnRaven("act" + _actIndex, act.RavenLine);

            // The god's fall writes its chapter of the myth. In the chat log only: the card, the raven
            // and the rungs already fill the screen at this moment.
            var written = MythTale();
            int finished = _actIndex - 1;
            if (written != null && finished >= 0 && finished < written.Tales.Count && !string.IsNullOrEmpty(written.Tales[finished]))
                Announce($"The skalds have written \u201c{_acts[finished].Title}\u201d. It waits in your BOOK.");

            // Act II opens on the saga's premise, said once and plainly. Delayed past the card's
            // ten seconds so the two do not talk over each other — the card names the act, and
            // then the world explains it.
            if (_actIndex == 1) _premiseWhisperAt = Time.time + 12f;

            Debug.Log($"[ICanShowYouTheWorld] Act transition → {act.Label}");
        }

        /// <summary>
        /// Builds the challenge and boon engines for a run.
        ///
        /// <paramref name="freshRun"/> distinguishes StartRun from a resume. Only a fresh run pins
        /// the opening boon offer: on a resume the next offer is not the run's first, and steering
        /// it would hand a mid-run player a designed opener they may well have already had. The
        /// challenge engine needs no such flag — <see cref="ChallengeEngine.RestoreActive"/> retires
        /// the opening chain by itself, and a resume always calls it.
        /// </summary>
        private void BuildEngines(List<ChallengeDefinition> pool, bool freshRun)
        {
            _challenges = new ChallengeEngine(pool, _rng, _cfg.RunChallengeRefillSeconds);
            // Three gates on what may be DEALT, all asking the same kind of question: has the run
            // actually reached the thing this task is about? Biomes covers "have you been there";
            // RequiresBuilt covers "have you built one of these" — a door task dealt to a player
            // with no door is a dead slot they have to pay heat to reroll; RequiresItem covers "are
            // you carrying the tool", which is the fishing rod and, in play, was the one that bit.
            _challenges.ExternalFilter = d =>
                (d.Biomes == 0 || (d.Biomes & _visitedBiomes) != 0) &&
                (string.IsNullOrEmpty(d.RequiresBuilt) || _builtSeen.Contains(d.RequiresBuilt)) &&
                (string.IsNullOrEmpty(d.RequiresItem) || PlayerCarries(d.RequiresItem));
            _challenges.Completed += OnChallengeCompleted;
            _challenges.Failed += OnChallengeFailed;

            // The questline is installed for a fresh run and a resume alike; only its POSITION
            // differs, and a resume sets that with RestoreMainQuest right after this. The chain
            // is never pool-filtered (see SetMainChain), so the kill-hook trimming applied to
            // `pool` doesn't reach it — a run without the death hook would have an unfinishable
            // questline, which BuildChallengePool already warns about for the same reason.
            // Seats whichever act the world says this run is in — Act I on a fresh world, a later
            // one on a world whose bosses are already down. No banner: starting or resuming into an
            // act is not a transition.
            RefreshAct(announce: false);

            _boons = new BoonEngine(DefaultBoons(), _rng, _cfg.RunBoonOfferTimeoutSeconds);
            SetFavoured();   // a new engine starts with none; the way (if any) is read back after, on a resume
            if (freshRun) _boons.FirstOfferPin = FirstBoonPin;
            if (freshRun) ForgetAfterword();
            _boons.Gained += OnBoonGained;
            _boons.Lost += OnBoonLost;
            RefreshBoonGate();

            // Every act's chain, not just the current one: Act V's creature names are worth knowing
            // about during Act I, when there is still time to fix them.
            //
            // And every one of those guesses lands in ONE block as well (see SagaSelfCheck): the
            // validators fill it as they go, and LogSelfCheck writes it out last. The loud lines stay
            // where they were; the block is what the first launch of a build gets read for.
            _selfCheck = new SagaSelfCheck();
            ValidateAssetNames(pool.Concat(AllActChains()));
            ValidateSpawnEvents();
            ValidateQuestPrices();
            LogTrollTrophyChance();
            LogLocationRegistry();
            CheckSagaMyth();
            CheckSpeakersAndTraders();
            CheckSea();
            CheckWayEffects();
            CheckWatchPost();
            CheckGods();
            CheckSagaItems();
            CheckItemsObtainable();
            CheckKeys();
            ValidateClassLadder();
            // Thor's bow's flashes: every element's, so a missing fire or frost burst is in the log
            // before the Hunter can switch to it.
            _items.ValidateBowEffects();
            LogSelfCheck();
        }

        /// <summary>
        /// Checks the ways against the boon pool and the key table, and logs what disagrees.
        ///
        /// Diagnostics only, the same policy as <see cref="ValidateAssetNames"/>: the class table,
        /// the pool and <see cref="BoonKeys"/> are three files, and every way they can drift apart
        /// fails silently in play — a rung that teaches nothing, or two abilities of one way on one
        /// key, where the activation handler would only ever reach the first.
        /// </summary>
        private void ValidateClassLadder()
        {
            try
            {
                var pool = DefaultBoons();
                var problems = ClassLadder.Validate(ClassLadder.Catalog(), pool).ToList();

                // Keys are shared ACROSS ways on purpose (a run holds one); within one way a
                // shared key would hide an ability.
                //
                // Counted in distinct IDS, not rows: one boon may own two keys (Elemental Arrows
                // cycles forward on Right and back on Left), and two rows of the same id on one key
                // would hide nothing. What hides an ability is two different ids sharing a key.
                var classOf = pool.Where(b => b.ClassId != null).ToDictionary(b => b.Id, b => b.ClassId);
                foreach (var clash in BoonKeys.Actives
                    .Where(k => classOf.ContainsKey(k.Id))
                    .GroupBy(k => new { k.Key, Class = classOf[k.Id] })
                    .Where(g => g.Select(k => k.Id).Distinct().Count() > 1))
                {
                    problems.Add($"way '{clash.Key.Class}' binds {string.Join(", ", clash.Select(k => k.Id).Distinct())} all to {clash.Key.Key}");
                }

                // General actives share a key with NOTHING general: every run can hold all of them
                // at once, so a shared key there would hide an ability outright. (Sharing with a way's
                // rung is a different fault and is not checked here — no general active sits on
                // [7], [0] or [Ins].)
                var general = new HashSet<string>(pool.Where(b => b.ClassId == null).Select(b => b.Id));
                foreach (var clash in BoonKeys.Actives.Where(k => general.Contains(k.Id)).GroupBy(k => k.Key)
                             .Where(g => g.Select(k => k.Id).Distinct().Count() > 1))
                    problems.Add($"general actives {string.Join(", ", clash.Select(k => k.Id).Distinct())} all bind {clash.Key}");

                foreach (var p in problems)
                    Debug.LogError($"[ICanShowYouTheWorld] class ladder: {p}");
            }
            catch (Exception ex) { LogOnce("validate-class-ladder", ex); }
        }

        /// <summary>
        /// Checks every asset name the run's definitions depend on against the game's own
        /// registries, and logs the ones that do not resolve.
        ///
        /// This is the answer to the mode's most expensive class of bug. Asset names are Unity data,
        /// invisible to the compiled assembly, and a wrong one does not throw: a bad CREATURE name
        /// means a kill quest whose counter never moves, a bad ITEM name a collect sub that is dead
        /// for the run, and a bad RequiresBuilt category a task that is never dealt at all. Every one
        /// of them looks exactly like ordinary bad luck. Until now the only detector was playing
        /// until something felt stuck, which cost several builds.
        ///
        /// Runs once per run start and reports at most one line per bucket. It is diagnostics only —
        /// nothing is disabled on a miss, because a definition that fails here fails the same way it
        /// always did, and taking the run away from the player over it would be a worse outcome than
        /// one dud task. <see cref="NameManifest"/> does the pure half and is unit-tested; this half
        /// needs the live game.
        /// </summary>
        private void ValidateAssetNames(IEnumerable<ChallengeDefinition> definitions)
        {
            try
            {
                var manifest = NameManifest.Collect(definitions);
                var scene = ZNetScene.instance;
                var odb = ObjectDB.instance;

                // Creatures live in ZNetScene, not ObjectDB. The Character test is what makes this
                // meaningful: ZNetScene holds every networked prefab, so a name that resolves to a
                // rock would otherwise pass a bare existence check and still never register a kill.
                if (scene != null)
                {
                    var missing = manifest.CreaturePrefabs
                        .Where(n => !SyntheticCreatureNames.Contains(n))
                        .Where(n => { var p = scene.GetPrefab(n); return p == null || p.GetComponent<Character>() == null; })
                        .ToList();

                    if (missing.Count > 0)
                        Debug.LogError("[ICanShowYouTheWorld] Unknown CREATURE names — their kill quests can " +
                                       $"never progress: {string.Join(", ", missing.ToArray())}");
                    _selfCheck?.AllOf("Quest creatures", manifest.CreaturePrefabs.Count(n => !SyntheticCreatureNames.Contains(n)),
                                      missing, "their kill quests never progress");
                }

                // CollectItem compares against m_shared.m_name, as the game itself does —
                // the "$item_" token, not the prefab name. Both are accepted here so a definition
                // written either way validates; only a name that is neither is a real typo.
                if (odb != null && odb.m_items != null)
                {
                    var known = new HashSet<string>();
                    foreach (var go in odb.m_items)
                    {
                        if (go == null) continue;
                        known.Add(go.name);

                        var drop = go.GetComponent<ItemDrop>();
                        if (drop != null && drop.m_itemData != null && drop.m_itemData.m_shared != null)
                            known.Add(drop.m_itemData.m_shared.m_name);
                    }

                    var missing = manifest.ItemNames.Where(n => !known.Contains(n)).ToList();
                    if (missing.Count > 0)
                        Debug.LogError("[ICanShowYouTheWorld] Unknown ITEM names — their collect quests can " +
                                       $"never progress: {string.Join(", ", missing.ToArray())}");
                    _selfCheck?.AllOf("Quest items", manifest.ItemNames.Count(), missing, "their collect quests never progress");
                }

                // Not a Valheim name at all — a typo in OUR vocabulary, checked against the same
                // table the scanner uses. Quiet failure otherwise: the task is simply never dealt.
                var badCategories = manifest.PieceCategories
                    .Where(c => !PieceCategories.ContainsKey(c))
                    .ToList();

                if (badCategories.Count > 0)
                    Debug.LogError("[ICanShowYouTheWorld] Unknown BUILD categories — these quests can never " +
                                   $"be dealt or completed: {string.Join(", ", badCategories.ToArray())}");

                // Also our own vocabulary. A ReachBiome step opens an act, so a typo here stalls the
                // act at its very first beat — with the player standing in the biome, demonstrably
                // having arrived, and nothing happening.
                var badBiomes = manifest.Biomes
                    .Where(b => !Enum.TryParse<Heightmap.Biome>(b, out _))
                    .ToList();

                if (badBiomes.Count > 0)
                    Debug.LogError("[ICanShowYouTheWorld] Unknown BIOME names — their arrival steps can never " +
                                   $"complete: {string.Join(", ", badBiomes.ToArray())}");

                // Location names ARE resolvable after all — against ZoneSystem's own table, which is
                // where FindClosestLocation ultimately reads from. The old check compared them to
                // the BOSS table instead, on the reasoning that a lookup returning false cannot
                // tell "no such location" from "you are simply far away". True of the lookup, but
                // the table behind it is right there, and the boss-table version had already
                // started lying: it flagged the trader's own Vendor_BlackForest as unknown on every
                // single run, which is how a validator teaches people to ignore it.
                //
                // Matched on the SoftReference name because that is what FindClosestLocation
                // compares — not m_prefabName, which merely tends to agree. Read reflectively so
                // this does not drag SoftReferenceableAssets into the build for one diagnostic,
                // with m_prefabName as the fallback if that ever stops working.
                var knownLocations = KnownLocationNames();
                if (knownLocations.Count > 0)
                {
                    var badLocations = manifest.Locations.Where(l => !knownLocations.Contains(l)).ToList();
                    _selfCheck?.AllOf("Quest places", manifest.Locations.Count(), badLocations,
                                      "their discovery steps never complete (the Location registry line lists real names)");

                    if (badLocations.Count > 0)
                    {
                        // The valid names go in the SAME message. A discovery step that names a
                        // place the game does not have can never complete, and anything behind it
                        // on its track is unreachable — so the log has to carry the fix, not just
                        // the complaint.
                        var sample = knownLocations.OrderBy(n => n).ToArray();
                        Debug.LogError("[ICanShowYouTheWorld] Unknown LOCATION names — their discovery steps can " +
                                       $"never complete: {string.Join(", ", badLocations.ToArray())}. " +
                                       $"ZoneSystem knows {sample.Length}: {string.Join(", ", sample)}");
                    }
                }

                // Reward prefabs already log at grant time, but that only fires when someone
                // actually reaches the step — which for the later boss spoils is hours in, if ever.
                // Checking them up front turns "find out when you beat Moder" into "find out now".
                if (scene != null || odb != null)
                {
                    // Fishing is the one family of measures keyed to a PREFAB NAME rather than a
                    // compiled type or a stat, and two of its steps carry NUMBERS this assembly
                    // cannot check: how many species exist, and how heavy the heaviest gets.
                    // Weights and species lists are asset data.
                    //
                    // So the world is asked at run start and the answer is LOGGED. A threshold set
                    // from a guess is a step that sits at zero forever with nothing to explain it;
                    // a threshold set from this line is a one-word edit.
                    if (odb != null && odb.m_items != null)
                    {
                        var fishes = odb.m_items
                            .Where(go => go != null &&
                                         go.name.IndexOf("Fish", StringComparison.OrdinalIgnoreCase) >= 0)
                            .Select(go => new { go.name, drop = go.GetComponent<ItemDrop>() })
                            .Where(x => x.drop != null && x.drop.m_itemData?.m_shared != null &&
                                        !IsFishingGear(x.name))
                            .Select(x => new { x.name, weight = x.drop.m_itemData.m_shared.m_weight })
                            .ToList();

                        if (fishes.Count == 0)
                        {
                            Debug.LogError("[ICanShowYouTheWorld] No 'Fish' item prefab found — every " +
                                           "fishing step is impossible.");
                        }
                        else
                        {
                            Debug.Log("[ICanShowYouTheWorld] Fish available: " + string.Join(", ",
                                fishes.Select(f => $"{f.name}({f.weight:0.##})").ToArray()));

                            float heaviest = fishes.Max(f => f.weight);
                            int species = fishes.Select(f => f.name).Distinct().Count();

                            foreach (var step in AllChallengeDefinitions()
                                         .Where(c => c.Kind == ChallengeKind.PlayerState))
                            {
                                if (step.Param == "HeaviestFish" && step.Target > heaviest)
                                    Debug.LogError($"[ICanShowYouTheWorld] '{step.Display}' wants {step.Target}, " +
                                                   $"but the heaviest fish in this world weighs {heaviest:0.##}.");

                                if (step.Param == "FishSpecies" && step.Target > species)
                                    Debug.LogError($"[ICanShowYouTheWorld] '{step.Display}' wants {step.Target} " +
                                                   $"species, but only {species} edible fish prefabs exist.");
                            }
                        }
                    }

                    // Every collect step's item, with WHAT IT WEIGHS and what the target costs.
                    //
                    // A CollectItem target is two facts this assembly cannot see. Whether the token
                    // resolves is already checked above. Whether the amount can be CARRIED is not,
                    // and it is the one with no symptom: CollectItem latches on what is in the
                    // inventory, so the whole amount has to be held at once, and a target heavier
                    // than the player's back is a step that sits at zero forever with nothing on
                    // screen to explain it. Multiple trips do not help — that is the point.
                    //
                    // This exists because a target was set from memory once too often. "Mine silver
                    // (60 hits)" was a proxy precisely because nobody could say what silver ore
                    // weighs; asking the world at run start turns that into a number, and a wrong
                    // one into a red line in the log rather than an hour of play.
                    if (odb != null && odb.m_items != null)
                    {
                        var weights = new Dictionary<string, float>();
                        foreach (var go in odb.m_items)
                        {
                            var shared = go == null ? null : go.GetComponent<ItemDrop>()?.m_itemData?.m_shared;
                            if (shared == null || string.IsNullOrEmpty(shared.m_name)) continue;
                            weights[shared.m_name] = shared.m_weight;
                        }

                        // The live player's own capacity, which boons and the Megingjord raise —
                        // read rather than assumed, for the same reason as everything else here.
                        // Valheim's own default when there is nobody to ask.
                        float carry = 300f;
                        try { if (Player.m_localPlayer != null) carry = Player.m_localPlayer.GetMaxCarryWeight(); }
                        catch { }

                        foreach (var clause in AllChallengeDefinitions().SelectMany(CollectClauses))
                        {
                            if (!weights.TryGetValue(clause.param, out float weight)) continue;

                            float load = weight * clause.target;

                            Debug.Log($"[ICanShowYouTheWorld] Collect '{clause.label}': " +
                                      $"{clause.target:0} x {clause.param} @ {weight:0.##} = {load:0} of {carry:0} carry.");

                            if (load > carry)
                                Debug.LogError($"[ICanShowYouTheWorld] '{clause.label}' wants {load:0} weight of " +
                                               $"{clause.param}, more than the {carry:0} this player can carry — " +
                                               "it can never be held all at once, so the step can never complete.");
                        }
                    }

                    // Which body the pale lights will wear. The chain prefers a Mistlands wisp
                    // ("Wisp"), falls back to Ghost, then a starred deer — and which one THIS
                    // build resolves is asset data, so it is asked and logged rather than assumed.
                    // One line, and the answer decides whether "could it be a wisp model?" is
                    // already true or needs a different prefab name.
                    // The tameable roster, from the world rather than from memory. The game
                    // moves past what anyone remembers ("there are some kind of bear like animal
                    // in black forest in latest release"), and which creatures carry a Tameable
                    // is exactly the class of fact this mode has learned never to assume. One
                    // line, and content plans read it instead of a wiki.
                    if (scene != null && scene.m_prefabs != null)
                    {
                        var tameables = scene.m_prefabs
                            .Where(go => go != null && go.GetComponent<Tameable>() != null)
                            .Select(go => go.name)
                            .OrderBy(n => n)
                            .ToList();

                        Debug.Log("[ICanShowYouTheWorld] Tameable creatures in this build: " +
                                  (tameables.Count > 0 ? string.Join(", ", tameables.ToArray()) : "none found"));
                    }

                    Debug.Log("[ICanShowYouTheWorld] Raven prefab: " +
                              (Tutorial.instance != null && Tutorial.instance.m_ravenPrefab != null
                                  ? "available (Tutorial)" : "NOT available"));

                    foreach (var name in new[] { "Wisp", "Ghost" })
                        Debug.Log($"[ICanShowYouTheWorld] Spirit prefab '{name}': " +
                                  (scene != null && scene.GetPrefab(name) != null ? "available" : "NOT in this build"));

                    // The Smiðr's Field Forge raises two stations by prefab name. The saga recipes
                    // already name both, so a miss would show there too - said here as well, because
                    // "the bench never appeared" is otherwise a play-test away.
                    foreach (var name in new[] { BoonEffects.FieldBenchPrefab, BoonEffects.FieldForgePrefab })
                        Debug.Log($"[ICanShowYouTheWorld] Field Forge prefab '{name}': " +
                                  (scene != null && scene.GetPrefab(name) != null ? "available" : "NOT in this build - Field Forge will raise less"));

                    // The race's music cue, same discipline: the music table is asset data, and
                    // TriggerMusic on a wrong name plays nothing and throws nothing.
                    if (!string.IsNullOrEmpty(_cfg.RunLightMusic))
                    {
                        bool found = false;
                        try
                        {
                            var mm = MusicMan.instance;
                            var find = mm == null ? null : typeof(MusicMan).GetMethod("FindMusic",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            found = find != null && find.Invoke(mm, new object[] { _cfg.RunLightMusic }) != null;
                        }
                        catch { /* reflection is best-effort; the log line below still narrows it */ }

                        Debug.Log($"[ICanShowYouTheWorld] Race music '{_cfg.RunLightMusic}': " +
                                  (found ? "available" : "NOT found (or unprobeable) — the race may be silent"));
                    }

                    // The ways' gifts ride the same check: they are rewards too, handed over once at
                    // the graves, and a wrong name there is a way that silently gives nothing.
                    var rewardNames = QuestRewards.Values
                        .Concat(BossSpoils)
                        .Concat(ClassLadder.Catalog().Select(c => c.GrantItems ?? new (string, int)[0]))
                        .SelectMany(entries => entries)
                        .Select(entry => entry.prefab)
                        .Where(name => !string.IsNullOrEmpty(name))
                        .Distinct()
                        .ToList();
                    var rewards = rewardNames.Where(name => ResolveItemPrefab(name) == null).ToList();
                    _selfCheck?.AllOf("Reward items", rewardNames.Count, rewards, "those rewards are never granted");

                    if (rewards.Count > 0)
                        Debug.LogError("[ICanShowYouTheWorld] Unknown REWARD prefabs — those rewards will not " +
                                       $"be granted: {string.Join(", ", rewards.ToArray())}");
                }

                if (scene == null || odb == null)
                    Debug.LogWarning("[ICanShowYouTheWorld] Asset-name validation ran before the game's " +
                                     "registries were ready; some names were not checked this run.");

                ValidateSagaRecipes();
                ValidateActs();
                LogBossRegistry();
                _raids.LogRegistry();
                ResolveSkillParams();
            }
            catch (Exception e)
            {
                // Diagnostics must never be the thing that breaks a run.
                Debug.LogWarning($"[ICanShowYouTheWorld] Asset-name validation failed: {e.Message}");
            }
        }

        /// <summary>
        /// The full v1 pool, minus kill challenges when the death hook isn't installed. The
        /// probe behind KillHookAvailable reads the game's IL, so the answer is known for certain
        /// here at StartRun/resume — this is the ONE place the player is told, and there is no
        /// mid-run re-check to contradict it.
        /// </summary>
        private List<ChallengeDefinition> BuildChallengePool()
        {
            var pool = DefaultPool();
            if (KillHookAvailable) return pool;

            HudNotice = "Kill hook unavailable — kill challenges disabled this run.";
            Debug.LogWarning("[ICanShowYouTheWorld] " + HudNotice);
            return pool.Where(d => d.Kind != ChallengeKind.KillPrefab).ToList();
        }

        /// <summary>The act whose altar is currently pinned, or -1 for none. Not persisted — a pin lives in the world save.</summary>
        private int _pinnedActIndex = -1;

        /// <summary>
        /// Pins THIS act's boss altar on the map, and only this act's.
        ///
        /// Every altar used to be pinned at StartRun, which handed the player the whole saga in the
        /// first minute — and once the discovery steps arrived that made them travel steps to a
        /// place already known rather than anything found (owner, alpha36: "will the altar be
        /// visible on the map though?"). Now each appears as its act begins: the goal you are
        /// working towards is always legible, the four after it are not.
        ///
        /// Driven from the poll rather than the act transition so that one path covers every way an
        /// act can become current — a fresh run, a resume, a boss falling — and so a player who is
        /// not loaded yet at seating time still gets the pin a second later.
        /// </summary>
        private void RefreshActPin()
        {
            if (_pinnedActIndex == _actIndex) return;
            if (_actIndex < 0 || _actIndex >= _acts.Count) return;

            // The pin arrives when the questline ASKS you to find the altar, not when the act
            // begins (owner, alpha38: "let the marker only appear once you kill the herald").
            // In Act I that is after the Herald falls; in every act it is the moment the discovery
            // step becomes current. The map is therefore never ahead of the questline.
            //
            // The vanilla Vegvisir near spawn still works — reading it is the player choosing to
            // skip the mystery, which is their business. Removing it would be a permanent change to
            // a world this mode otherwise leaves exactly as it found it.
            //
            // The ALTAR's discovery, not any discovery (2026-10-05): burial chambers and the trader
            // are DiscoverLocation steps too, and keying on the kind pinned the Elder while the
            // player was still looking for the crypt. Act II's altar step now waits behind Haldor,
            // and this is what makes his lead the thing that puts it on the map.
            string key = _acts[_actIndex].BossDefeatKey;
            var boss = Bosses.FirstOrDefault(b => b.defeatKey == key);
            if (boss.locName == null) return;
            if (_challenges == null || !StepPredicates.AltarDiscovery(_challenges.Tracks, boss.locName)) return;

            var game = Game.instance;
            var player = Player.m_localPlayer;
            if (game == null || player == null) return;

            try
            {
                // showMap:false — the banner already says the act changed; throwing the map open on
                // top of that is one interruption too many.
                game.DiscoverClosestLocation(
                    boss.locName, player.transform.position, boss.display,
                    (int)Minimap.PinType.Boss, false);

                _pinnedActIndex = _actIndex;
            }
            catch (Exception ex)
            {
                // Left unpinned rather than marked done, so the next poll tries again.
                LogOnce("discover-" + boss.locName, ex);
            }
        }

        /// <summary>
        /// Ends with god mode OFF on both switches. The player's actual god mode is the legacy
        /// static CheatCommands.GodMode (Keypad0 → Player.SetGodMode); ICombatService keeps its
        /// own flag, and nothing keeps the two in sync, so both have to be cleared.
        ///
        /// Uses the side-effect-free setters, never the toggles: ToggleGodMode also resets the
        /// forsaken power cooldown and refills every food timer, which would hand the player a
        /// buff at the exact moment cheats are supposed to stop.
        /// </summary>
        private void ForceGodModeOff()
        {
            try
            {
                CheatCommands.SetGodMode(false);
            }
            catch (Exception ex)
            {
                LogOnce("godmode-off-legacy", ex);
            }

            try
            {
                // Resolved lazily: RunService is constructed alongside the other services,
                // so the container may not have handed out ICombatService yet at ctor time.
                var combat = ModBootstrap.GetService<ICombatService>();
                combat?.SetGodMode(false);
            }
            catch (Exception ex)
            {
                LogOnce("godmode-off-service", ex);
            }
        }

        /// <summary>
        /// Clears any legacy cheat toggles the player left on before the run started —
        /// Renewal, AoE Renewal, Cloak of Flames, Guardian's Gift, Immunity.
        ///
        /// Renewal/AoE Renewal/Cloak are periodic-only (PeriodicManager just checks the flag
        /// each tick) with no persistent state, so the flag-only setters are enough — using the
        /// ToggleX methods would only add an unwanted Show() toast and, for AoE Renewal/Cloak, a
        /// CheatVisualizer ring.
        ///
        /// Immunity and Guardian's Gift are different: they apply real, persistent state to the
        /// player (Immunity overwrites every HitData.DamageModifier to Immune; Gift buffs HP,
        /// stamina/eitr regen, carry weight, and equipped-item durability/armor). A flag-only
        /// clear would leave that state applied for the whole run, so these two are routed
        /// through their real ToggleX methods to run the OFF/revert branch.
        ///
        /// Both toggles gate on CheatCommands.GodMode (RequireGodMode) and silently no-op if
        /// it's off — which it may already be, independent of whether god mode is still on right
        /// now (the player could have toggled Immunity/Gift on, then god mode off, before the
        /// run started). WithLegacyGodModeBracket brackets god mode on just long enough for the
        /// synchronous toggle call. This method runs BEFORE ForceGodModeOff in StartRun, so the
        /// final state is god-mode-off regardless of which branch this bracket takes.
        ///
        /// BoonEffects rides the same statics (notably AOERenewalActive/CloakActive) to drive
        /// wind/ember boons mid-run, so this only runs once at StartRun — never mid-run — and
        /// boons flip their own flags back on afterward as they're granted.
        /// </summary>
        private void ForceLegacyCheatsOff()
        {
            try
            {
                CheatCommands.SetRenewalActive(false);
                CheatCommands.SetAoeRenewalActive(false);
                CheatCommands.SetCloakActive(false);
            }
            catch (Exception ex)
            {
                LogOnce("legacy-cheats-off-flags", ex);
            }

            try
            {
                if (CheatCommands.immunityActive) WithLegacyGodModeBracket(CheatCommands.ToggleImmunity);
            }
            catch (Exception ex)
            {
                LogOnce("legacy-cheats-off-immunity", ex);
            }

            try
            {
                if (CheatCommands.GiftActive) WithLegacyGodModeBracket(CheatCommands.ToggleGuardianGift);
            }
            catch (Exception ex)
            {
                LogOnce("legacy-cheats-off-gift", ex);
            }
        }

        /// <summary>
        /// Brackets a synchronous legacy-toggle call with CheatCommands.GodMode temporarily on,
        /// if it wasn't already — mirrors BoonEffects.WithLegacyGodModeBracket (private to that
        /// class, so mirrored here rather than shared). weTurnedOn is latched before calling
        /// SetGodMode(true) so the finally still restores it even if the bracketed action itself
        /// throws partway through.
        /// </summary>
        private static void WithLegacyGodModeBracket(Action action)
        {
            if (action == null) return;

            bool weTurnedOn = false;
            try
            {
                if (!CheatCommands.GodMode)
                {
                    weTurnedOn = true;
                    CheatCommands.SetGodMode(true);
                }
                action();
            }
            finally
            {
                if (weTurnedOn) CheatCommands.SetGodMode(false);
            }
        }

        // --- Engine event handlers ---

        private void OnChallengeCompleted(ChallengeDefinition def)
        {
            try
            {
                // The questline and the random tasks pay differently, and that separation IS the
                // design: a task hands you a boon offer, a quest step hands you gear. Offering a
                // boon here as well would make the questline strictly better than everything else
                // and drown the player in choices at the same moment they gain four items.
                // Every completion pays health, whichever kind it was. Heat is what finishing
                // something COSTS you — the world gets harder — so something has to come back, and
                // this is the part that does regardless of which track or table you were on.
                //
                // A COMBINED step pays once per objective in it. Merging an act's four kill steps
                // into one list was a presentation change, not a difficulty one: the player still
                // kills the same things in the same numbers, and paying a quarter of the health and
                // heat for it would quietly halve the act's pacing. Objectives, not steps, is what
                // the payout was always measuring.
                int objectives = ObjectiveCount(def);

                for (int i = 0; i < objectives; i++) GrantCompletionHealth();

                if (def.MainQuest)
                {
                    AddHeat(MainQuestHeatReward * objectives);

                    RecordInChronicle(def);
                    GrantQuestReward(def);
                    SaveState();   // the chain has advanced; don't wait for the autosave
                    return;
                }

                AddHeat(def.HeatReward);
                // Not beneath THE WAY card: it owns Keypad1-7 while it is up. Owed instead, and
                // dealt the moment the card closes - see TickClassCard.
                if (_classChoicePending) _boonOfferOwed = true;
                else _boons?.CreateOffer();

                Message($"Challenge complete: {def.Display}  " +
                        $"(+{def.HeatReward:0.#} heat, +{CompletionHealthNow * objectives:0.#} health)");
            }
            catch (Exception ex)
            {
                LogOnce("challenge-complete", ex);
            }
        }

        /// <summary>
        /// A timed step ran out. The whole point is that this pays NOTHING — no health, no heat,
        /// no reward table — so the body is deliberately almost empty, and that emptiness is the
        /// feature. The saga's first step you can lose.
        ///
        /// The track has already moved on by the time this runs (the engine advances before it
        /// fires, exactly as it does for a completion), so the run continues and the act can still
        /// be finished. Losing a step costs its rewards and nothing else.
        /// </summary>
        private void OnChallengeFailed(ChallengeDefinition def)
        {
            try
            {
                Message($"Too late — {def.Display}. The moment has passed, and it pays nothing.");
                Announce($"Step failed on the clock: {def.Id}");

                // A troll is weather, not a garrison. A missed deadline takes it away rather than
                // leaving it standing in a meadow with nothing left to earn.
                if (def.Id == BreakerStepId)
                {
                    _breaker?.Leave();
                    Message("It has moved on. The meadows are quieter, and poorer for it.");
                }

                // Saved immediately for the same reason a completion is: the questline has moved,
                // and a crash before the next autosave would otherwise hand the step back.
                SaveState();
            }
            catch (Exception ex) { LogOnce("challenge-failed", ex); }
        }

        // --- Questline rewards ---

        /// <summary>
        /// Hands over everything <see cref="QuestRewards"/> lists for a finished questline step
        /// and announces it. A step with no entry (or an empty one) simply pays nothing but heat —
        /// the table is the single source of truth for what a step gives.
        /// </summary>
        /// <summary>
        /// Writes a finished step into the run's book.
        /// </summary>
        /// <remarks>
        /// The step's <see cref="ChallengeDefinition.Opening"/> goes in beside its name, because
        /// that line WAS the beat - "The forest sent nothing for this one" is the record of the
        /// night the troll came in a way "Put down the Breaker" is not. Steps without one still get
        /// an entry: the book should not have holes where the plainer work happened.
        /// </remarks>
        private void RecordInChronicle(ChallengeDefinition def)
        {
            if (def == null || string.IsNullOrEmpty(def.Display)) return;

            try
            {
                string numeral = CurrentAct?.Numeral ?? string.Empty;

                // Encoded, not structured. See RunState.chronicle: that DTO goes through Unity's
                // JsonUtility, which cannot serialise a nested list.
                _chronicle.Add(numeral + "|" + def.Display + "|" + (def.Opening ?? string.Empty));
            }
            catch (Exception ex) { LogOnce("chronicle", ex); }
        }

        /// <summary>
        /// The run's book, oldest first: act numeral, what was done, and the line that was said.
        /// </summary>
        /// <summary>Everything said this run, oldest first. See SagaTranscript.</summary>
        public IEnumerable<SagaTranscript.Line> Transcript => SagaTranscript.All;

        public IEnumerable<ChronicleEntry> Chronicle
        {
            get
            {
                foreach (var raw in _chronicle)
                {
                    if (string.IsNullOrEmpty(raw)) continue;

                    var parts = raw.Split(new[] { '|' }, 3);
                    yield return new ChronicleEntry
                    {
                        Act = parts.Length > 0 ? parts[0] : string.Empty,
                        Step = parts.Length > 1 ? parts[1] : string.Empty,
                        Line = parts.Length > 2 ? parts[2] : string.Empty,
                    };
                }
            }
        }

        private void GrantQuestReward(ChallengeDefinition def)
        {
            GrantQuestSkills(def);

            if (def.Id == null) return;

            // A race you lost pays nothing. The step still completed and the track still moved;
            // only the prize is gone.
            if (_forfeited.Contains(def.Id)) return;

            string boonId;
            if (QuestBoons.TryGetValue(def.Id, out boonId) && _boons != null)
            {
                try
                {
                    if (_boons.Grant(boonId))
                    {
                        var granted = _boons.Held.FirstOrDefault(h => h.Def.Id == boonId);
                        if (granted != null) Message($"Well rested. {granted.Def.Display} earned.");
                    }
                }
                catch (Exception ex) { LogOnce("grant-quest-boon", ex); }
            }

            if (!QuestRewards.TryGetValue(def.Id, out var items) || items == null) return;

            foreach (var (prefabName, count) in items) GrantItem(prefabName, count);

            Message(string.IsNullOrEmpty(def.RewardText)
                ? $"Quest complete: {def.Display}"
                : $"Quest reward: {def.RewardText}");
        }

        /// <summary>
        /// Skill a questline step pays out, alongside its items. Handing someone a bow while their
        /// Bows skill sits at 1 hands them a bow that misses — the gear is only a reward if the
        /// character can use it, so the axe step lifts the three skills its own rewards depend on.
        ///
        /// These are LOANS like every other skill this mode grants (see <see cref="LoanSkill"/>):
        /// raised for the run, snapshotted first, given back at the end. WoodCutting is in the list
        /// for completeness even though the run already loans it at the cap — LoanSkill only ever
        /// raises, so the lower grant is a no-op rather than a demotion.
        /// </summary>
        private static readonly Dictionary<string, (Skills.SkillType skill, float level)[]> QuestSkillRewards =
            new Dictionary<string, (Skills.SkillType, float)[]>
            {
                ["mq-axe"] = new[]
                {
                    (Skills.SkillType.WoodCutting, QuestSkillGrantLevel),
                    (Skills.SkillType.Axes, QuestSkillGrantLevel),
                    (Skills.SkillType.Bows, QuestSkillGrantLevel),
                },
            };

        /// <summary>Owner's number: enough that the gear works, far from the 100 the cap allows.</summary>
        private const float QuestSkillGrantLevel = 25f;

        /// <summary>
        /// Food for the tier just cleared, handed over every time a boss falls.
        ///
        /// This began as timber and stone (owner, alpha17: "award the player a house after each
        /// boss kill") and became food in alpha25, once the resource rate actually worked: at a
        /// genuine 3x, wood is no longer the thing a run is short of. Food is — the next biome's
        /// health and stamina pools come out of a cookpot, and stopping to farm and cook them is
        /// the same fetch-quest tax the questline exists to skip.
        ///
        /// Indexed by bosses felled, so the meal matches where the run is going next rather than
        /// where it has been. Names are Unity asset data and cannot be checked against the
        /// assembly; a wrong one logs loudly in GrantItem and grants nothing.
        /// </summary>
        private static readonly (string prefab, int count)[][] BossSpoils =
        {
            // Index 0 is unused — a kill always means at least one boss down.
            new[] { ("CookedMeat", 10) },
            new[] { ("CookedMeat", 10), ("Honey", 10) },              // after Eikthyr -> Black Forest
            new[] { ("Sausages", 10), ("CarrotSoup", 5) },            // after the Elder -> Swamp
            new[] { ("TurnipStew", 5), ("SerpentStew", 3) },          // after Bonemass -> Mountain
            new[] { ("WolfMeatSkewer", 10), ("OnionSoup", 5) },       // after Moder -> Plains
            new[] { ("LoxPie", 5), ("BloodPudding", 10) },        // after Yagluth
        };

        private void GrantBossSpoils()
        {
            int defeated = DefeatedBossCount();
            if (defeated <= 0) return;

            var spoils = BossSpoils[Mathf.Min(defeated, BossSpoils.Length - 1)];
            foreach (var (prefab, count) in spoils) GrantItem(prefab, count);

            Message("Spoils: provisions for the road ahead.");
        }

        /// <summary>
        /// Refills Waystone when a boss falls — its only source of charges now that a held boon is
        /// never offered twice. It is the one active whose use is counted rather than cooled down,
        /// and a boss kill is exactly when its next destination changes, since the stone always
        /// points at the nearest altar still standing.
        /// </summary>
        private void RechargeWaystone()
        {
            var held = _boons?.Held?.FirstOrDefault(h => h.Def.Id == "way");
            if (held == null) return;

            held.Charges++;
            Message("The way opens again.");
        }

        /// <summary>
        /// Puts rescued lights in the pack - one per light actually taken back.
        ///
        /// Granted at the two places a light is CREDITED and nowhere else. Deliberately NOT on the
        /// forfeit path: that advances the step precisely because the race was lost, and "the lights
        /// are gone, and the trophies with them" would be a lie if the pack filled up anyway.
        ///
        /// The scoreboard and the pack answer different questions and are allowed to diverge - Taken
        /// is what the run rescued, which never goes down; the item is the part you still have, and
        /// spending three on a bow is the whole point of it existing.
        /// </summary>
        private void GrantRescuedLight(int count)
        {
            if (count <= 0) return;

            try { GrantItem(SagaItems.RescuedLightPrefab, count); }
            catch (Exception ex) { LogOnce("grant-light", ex); }
        }

        private void GrantQuestSkills(ChallengeDefinition def)
        {
            if (def.Id == null || !QuestSkillRewards.TryGetValue(def.Id, out var skills) || skills == null) return;

            foreach (var (skill, level) in skills) LoanSkill(skill, level);
        }

        /// <summary>
        /// Puts <paramref name="count"/> of an item into the player's inventory, falling back to
        /// dropping it at their feet when that can't be done — a full pack must never silently
        /// eat a questline reward, which is the only copy the run will ever hand out.
        ///
        /// Uses the name-based Inventory.AddItem overload the game's own console "spawn" command
        /// uses (verified against assembly_valheim's IL:
        /// <c>ItemDrop.ItemData AddItem(string name, int stack, int quality, int variant,
        /// long crafterID, string crafterName, bool pickedUp = false)</c>). It returns null both
        /// for an unknown prefab name and for "no room", hence the fallback on null.
        ///
        /// Quality and variant are copied off the prefab's own ItemData rather than hardcoded to
        /// 1/0, exactly as the console path does — an item whose base quality isn't 1 would
        /// otherwise be handed over subtly wrong.
        /// </summary>
        private void GrantItem(string prefabName, int count) => GrantItem(prefabName, count, -1, -1);

        /// <summary>
        /// As <see cref="GrantItem(string,int)"/>, but with an explicit quality and variant.
        ///
        /// Pass -1 for either to take the prefab's own default, which is what a quest reward wants.
        /// The stash passes real values, because quality and variant are part of an item's identity
        /// there: withdrawing a level-3 axe must not hand back a level-1 one.
        /// </summary>
        private void GrantItem(string prefabName, int count, int qualityOverride, int variantOverride)
        {
            if (string.IsNullOrEmpty(prefabName) || count <= 0) return;

            try
            {
                var prefab = ResolveItemPrefab(prefabName);
                if (prefab == null)
                {
                    Debug.LogError($"[ICanShowYouTheWorld] Quest reward prefab '{prefabName}' not found — " +
                                   "that reward was not granted.");
                    return;
                }

                var itemDrop = prefab.GetComponent<ItemDrop>();
                int quality = qualityOverride >= 0
                    ? qualityOverride
                    : itemDrop != null && itemDrop.m_itemData != null ? itemDrop.m_itemData.m_quality : 1;
                int variant = variantOverride >= 0
                    ? variantOverride
                    : itemDrop != null && itemDrop.m_itemData != null ? itemDrop.m_itemData.m_variant : 0;

                var player = Player.m_localPlayer;
                var inventory = player == null ? null : player.GetInventory();

                if (inventory != null &&
                    inventory.AddItem(prefabName, count, quality, variant, 0L, string.Empty, true) != null)
                {
                    Debug.Log($"[ICanShowYouTheWorld] Quest reward: {count}x {prefabName} added to inventory.");
                    return;
                }

                if (DropAtPlayerFeet(prefab, count))
                {
                    Debug.Log($"[ICanShowYouTheWorld] Quest reward: {count}x {prefabName} dropped at the " +
                              "player's feet (inventory full or unavailable).");
                    return;
                }

                Debug.LogError($"[ICanShowYouTheWorld] Quest reward {count}x {prefabName} could not be granted " +
                               "by either route.");
            }
            catch (Exception ex)
            {
                LogOnce("grant-item", ex);
            }
        }

        /// <summary>
        /// The prefab for an item name. ObjectDB is the item registry Inventory.AddItem itself
        /// looks in, so it is asked first; ZNetScene is the fallback the rest of this codebase
        /// already uses for prefab lookups (see SpawnService) and is what the world-drop path
        /// needs anyway. Unity's overloaded == is used deliberately — a destroyed object must read
        /// as missing here, not as a live prefab.
        /// </summary>
        private static GameObject ResolveItemPrefab(string prefabName)
        {
            var odb = ObjectDB.instance;
            if (odb != null)
            {
                var fromOdb = odb.GetItemPrefab(prefabName);
                if (fromOdb != null) return fromOdb;
            }

            var scene = ZNetScene.instance;
            if (scene != null)
            {
                var fromScene = scene.GetPrefab(prefabName);
                if (fromScene != null) return fromScene;
            }

            return null;
        }

        /// <summary>
        /// Drops an item stack on the ground beside the player, mirroring the game's own drop
        /// routine (Instantiate → ItemDrop.SetStack → ItemDrop.OnCreateNew, all confirmed against
        /// the IL). SetStack clamps to the item's max stack size and saves the ZDO itself, and
        /// OnCreateNew stamps the world level — skipping either produces an item that looks right
        /// and desyncs the moment it is picked up.
        /// </summary>
        private static bool DropAtPlayerFeet(GameObject prefab, int count)
        {
            var player = Player.m_localPlayer;
            if (player == null || prefab == null) return false;

            var position = player.transform.position + player.transform.forward * 0.6f + Vector3.up * 0.4f;
            var spawned = UnityEngine.Object.Instantiate(prefab, position, Quaternion.identity);
            if (spawned == null) return false;

            var drop = spawned.GetComponent<ItemDrop>();
            if (drop != null)
            {
                drop.SetStack(count);
                ItemDrop.OnCreateNew(drop);
            }
            return true;
        }

        // --- Loaned skills ---

        /// <summary>A skill this run has raised: what it was worth before, and what it was raised to.</summary>
        private struct SkillLoan
        {
            public float Original;
            public float Level;
        }

        /// <summary>
        /// Every skill this run has loaned the player, by type. Persisted, because a run that
        /// crosses a reload must still be able to give each loan back.
        ///
        /// A table rather than the single WoodCutting field it grew out of: the questline now pays
        /// in skill as well as in gear (the axe step lifts Axes and Bows out of the level-1 range
        /// where a bow is useless), and every one of those grants has to be given back at run end
        /// on the same terms.
        /// </summary>
        private readonly Dictionary<Skills.SkillType, SkillLoan> _skillLoans =
            new Dictionary<Skills.SkillType, SkillLoan>();

        /// <summary>
        /// Raises a skill for the duration of the run and remembers what it was worth first.
        ///
        /// "Max woodcutting from the start" (owner's design) is the original case: chopping is the
        /// one skill an early Valheim run is forced to grind, and grinding is exactly what Run Mode
        /// is not for. The level is LOANED, not given — the pre-run value is snapshotted here and
        /// written back when the run ends, so a run leaves the character's own progression where it
        /// found it.
        ///
        /// The snapshot is taken at most once per skill, and only ever raises: a second call at a
        /// LOWER level (the questline granting 25 in a skill already loaned 100) leaves both the
        /// snapshot and the level alone. Re-reading the level after a boost would capture the
        /// loaned value as the "original" and make the loan permanent, which is why the respawn and
        /// resume paths call <see cref="ReapplyLoanedSkills"/> instead.
        /// </summary>
        private void LoanSkill(Skills.SkillType type, float level)
        {
            try
            {
                var skill = SkillObject(type);
                if (skill == null) return;

                if (!_skillLoans.TryGetValue(type, out var loan))
                {
                    // Nothing to lend someone who is already better than the grant — and recording
                    // a loan here would be actively harmful, since run end writes the snapshot back
                    // and would confiscate whatever they went on to earn.
                    if (skill.m_level >= level) return;

                    loan = new SkillLoan { Original = skill.m_level, Level = 0f };
                }

                if (level <= loan.Level) return;   // already loaned at least this much

                loan.Level = level;
                _skillLoans[type] = loan;
                if (skill.m_level < level) skill.m_level = level;

                Debug.Log($"[ICanShowYouTheWorld] {type} loaned at {level:0} " +
                          $"(original {loan.Original:0.##}).");
            }
            catch (Exception ex)
            {
                LogOnce("skill-loan", ex);
            }
        }

        /// <summary>
        /// Re-applies every loan without touching its snapshot. Needed after a respawn
        /// (Skills.OnDeath multiplies every level down — vanilla behaviour this mode accepts rather
        /// than suppresses) and after a resume, where the originals come from the save file instead.
        /// </summary>
        private void ReapplyLoanedSkills()
        {
            try
            {
                foreach (var entry in _skillLoans)
                {
                    var skill = SkillObject(entry.Key);
                    if (skill != null && skill.m_level < entry.Value.Level)
                        skill.m_level = entry.Value.Level;
                }
            }
            catch (Exception ex)
            {
                LogOnce("skill-reapply", ex);
            }
        }

        /// <summary>
        /// Takes back what the run LENT, and nothing more. Called from the paths that END a run for
        /// good; deliberately NOT from <see cref="SuspendRun"/>, where the run is still live and its
        /// save still carries the originals.
        ///
        /// Subtracting the loan rather than assigning the snapshot back is the whole point. A skill
        /// loaned BELOW the cap can still be trained during the run — Axes and Bows are granted at
        /// 25 and a run gains skill at 3x — and writing the pre-run level back would confiscate
        /// every level the player actually earned, leaving them worse off than if Run Mode had never
        /// touched the skill. (WoodCutting never showed this: it was loaned at the game's cap of
        /// 100, so there was no room above the loan to earn anything.) Taking the loan's own delta
        /// off the CURRENT level gives back exactly the head start, keeps the climb, and can never
        /// drop the player below where they started.
        /// </summary>
        private void RestoreLoanedSkills()
        {
            try
            {
                foreach (var entry in _skillLoans)
                {
                    var skill = SkillObject(entry.Key);
                    if (skill == null) continue;

                    float lent = entry.Value.Level - entry.Value.Original;
                    float restored = Math.Max(entry.Value.Original, skill.m_level - lent);

                    skill.m_level = restored;
                    Debug.Log($"[ICanShowYouTheWorld] {entry.Key} restored to {restored:0.##} " +
                              $"(was {entry.Value.Original:0.##} before the run, lent {lent:0.##}).");
                }
            }
            catch (Exception ex)
            {
                LogOnce("skill-restore", ex);
            }
            finally
            {
                // After the restore has written the mirror back to its 0, so the loan's own
                // arithmetic is what zeroes it; this only takes away the row.
                ForgetWaySkill();

                // Cleared even if the writes threw: a retained loan would be re-applied by the next
                // run's respawn path and hand out a level this run never snapshotted.
                _skillLoans.Clear();
            }
        }

        /// <summary>
        /// Writes a loaned skill to exactly <paramref name="level"/>, up OR down, keeping the loan's
        /// original. <see cref="LoanSkill"/> only ever raises, which is right for a grant and wrong
        /// for a mirror: a laid-down way has to read 0 again, and a death's loss has to come back on
        /// the next poll rather than wait for the respawn path.
        /// </summary>
        /// <remarks>
        /// A first call snapshots the current level as the original, as LoanSkill does. The run-end
        /// arithmetic in <see cref="RestoreLoanedSkills"/> then still lands on the original: lent is
        /// Level - Original, the skill stands at Level, so restored is max(Original, Original).
        /// </remarks>
        private void SetLoanedSkillLevel(Skills.SkillType type, float level)
        {
            try
            {
                var skill = SkillObject(type);
                if (skill == null) return;

                bool had = _skillLoans.TryGetValue(type, out var loan);
                if (!had) loan = new SkillLoan { Original = skill.m_level, Level = skill.m_level };

                if (!had || loan.Level != level)
                    Debug.Log($"[ICanShowYouTheWorld] {type} set to {level:0} (original {loan.Original:0.##}).");

                loan.Level = level;
                _skillLoans[type] = loan;
                skill.m_level = level;
                skill.m_accumulator = 0f;
            }
            catch (Exception ex)
            {
                LogOnce("skill-set", ex);
            }
        }

        // --- The way as a skill: a MIRROR in the game's own Skills window ---
        //
        // Owner, 2026-09-28: "It would be nice to see your progress on a skillbar." The design keeps
        // the ladder on the boss count (see the class spec), so this is a READOUT of it, never a
        // skill that trains: nothing calls RaiseSkill on it, it earns no XP, and its level is
        // written from ClassLadder.MirrorLevel every poll. No Patcher change: the Skills window
        // lists whatever is in Skills.m_skillData, and an enum value the game never defined is still
        // a SkillType to C#.
        //
        // What the IL (1.0.16) says, and each is load-bearing:
        //  - SkillsDialog.Setup walks GetSkillList() and reads skill.m_info.m_icon, m_description,
        //    and the name as Localize("$skill_" + m_info.m_skill.ToString().ToLower()). For 701 that
        //    is "$skill_701", so the name is put into the translation table under "skill_701".
        //  - Skills.GetSkill (private) makes an entry with `new Skill(GetSkillDef(type))`, and
        //    GetSkillDef returns NULL for a type not in m_skills - no throw. But Skills.Save writes
        //    m_info.m_skill for every entry and SkillsDialog reads m_info unguarded, so an entry made
        //    before our SkillDef is in m_skills would break the SAVE. Hence SkillObject ensures the
        //    def before it touches the entry, on every path (poll, respawn, resume, restore).
        //  - Skills.Load DROPS it: IsSkillValid is Enum.IsDefined. The row does ride into the
        //    character file while a run is live, and the next load throws it away - which is fine,
        //    because the level is recomputed each poll and never read back.
        //  - m_skillData is private, but Skills.ResetSkill(type) is public and is exactly a Remove,
        //    so run end takes the row away without reflection.
        //  - Localization.AddWord is PRIVATE, and Localize caches its results (an LRU of 100), so
        //    the word is written into m_translations by reflection and the cache emptied with its own
        //    public EvictAll - only when the name actually changes.

        /// <summary>
        /// The way's skill id. Vanilla runs 0-14, 100-110 and All = 999; 701 is nobody's, and far
        /// enough from both runs that a new vanilla skill will not land on it by accident.
        /// </summary>
        private const Skills.SkillType WaySkill = (Skills.SkillType)701;

        private const string WaySkillDescription =
            "How far you walk the way you took up at the graves. It rises as the gods fall, " +
            "and returns to nothing when the saga ends.";

        /// <summary>The token SkillsDialog asks for, built the way it builds it.</summary>
        private static readonly string WaySkillToken = "skill_" + WaySkill.ToString().ToLower();

        /// <summary>One def for every Player instance: it is data, and only the icon moves.</summary>
        private static Skills.SkillDef _wayDef;

        /// <summary>
        /// The Skills component the def was last added to. A respawn or a resume is a new Player
        /// with the prefab's list, so the def goes in again (ReferenceEquals: a destroyed component
        /// compares equal to null, and that must not read as "the same one").
        /// </summary>
        private static Skills _wayDefOwner;

        private static System.Reflection.FieldInfo _locTranslations;
        private static System.Reflection.FieldInfo _locCache;

        /// <summary>What the HUD's THE WAY block prints beside the way; set by the poll.</summary>
        private int _waySkillLevel;

        public int WaySkillLevel => _active && _classId != null ? _waySkillLevel : 0;

        /// <summary>
        /// Once a second in a live run: the def in place, the icon and the name for the held way, and
        /// the level written to the ladder's mirror.
        /// </summary>
        private void PollWaySkill(Player player)
        {
            try
            {
                var skills = player != null ? player.GetSkills() : null;
                if (skills == null) return;

                var cls = ClassLadder.Find(_classId);
                int level = cls != null && _boons != null
                    ? ClassLadder.MirrorLevel(cls, _boons.Held.Select(h => h.Def.Id))
                    : 0;
                _waySkillLevel = level;

                // No way, no row. A skill called "The way" at zero, sitting in the window before
                // the thane has been met, is a promise the player has not been made yet — and
                // after a way is laid down it would be a ghost of the one just given back.
                if (cls == null)
                {
                    if (_wayDefOwner != null) ForgetWaySkill();
                    return;
                }

                // With the skill cap on, every RaiseSkill rebalances ALL other skills in m_skillData
                // against the total - and a mirror at 100 would count in that total and push the
                // player's real skills down. Vanilla never sets the flag in code, but it is a
                // serialized field on the prefab, so it is asked rather than assumed.
                if (skills.m_useSkillCap) return;

                EnsureWaySkillDef(skills);
                _wayDef.m_icon = WayIcon(skills, cls);
                SetWaySkillName(cls != null ? $"The way of {cls.Title}" : "The way");

                // Every poll, not only on change: a death's LowerAllSkills takes a quarter off like
                // any skill, and this puts it straight back (the respawn path's ReapplyLoanedSkills
                // also would, but only upward, and never after a respec).
                var skill = SkillObject(WaySkill);
                if (skill == null || skill.m_level != level || !_skillLoans.ContainsKey(WaySkill))
                    SetLoanedSkillLevel(WaySkill, level);
            }
            catch (Exception ex)
            {
                LogOnce("way-skill", ex);
            }
        }

        /// <summary>Puts the way's SkillDef into this Skills component's list, once per instance.</summary>
        private static void EnsureWaySkillDef(Skills skills)
        {
            if (skills == null) return;
            if (_wayDef == null)
            {
                _wayDef = new Skills.SkillDef
                {
                    m_skill = WaySkill,
                    m_description = WaySkillDescription,
                    m_increseStep = 1f,   // never used: nothing raises it
                };
            }
            if (ReferenceEquals(_wayDefOwner, skills) && skills.m_skills.Contains(_wayDef)) return;

            skills.m_skills.RemoveAll(d => d != null && d.m_skill == WaySkill);
            skills.m_skills.Add(_wayDef);
            _wayDefOwner = skills;
        }

        /// <summary>
        /// The icon of the vanilla skill the way leans on, so the row looks like the way. Bows when
        /// there is no way held, or the favoured skill's def is somehow missing.
        /// </summary>
        private static Sprite WayIcon(Skills skills, ClassDefinition cls)
        {
            Skills.SkillType favoured;
            switch (cls?.Id)
            {
                case "berserker": favoured = Skills.SkillType.Axes; break;
                case "volva": favoured = Skills.SkillType.BloodMagic; break;
                case "huskarl": favoured = Skills.SkillType.Blocking; break;
                case "skald": favoured = Skills.SkillType.Run; break;
                case "saefari": favoured = Skills.SkillType.Swim; break;
                case "smidr": favoured = Skills.SkillType.WoodCutting; break;
                default: favoured = Skills.SkillType.Bows; break;
            }

            Sprite icon = null, bows = null;
            foreach (var def in skills.m_skills)
            {
                if (def == null) continue;
                if (def.m_skill == favoured) icon = def.m_icon;
                if (def.m_skill == Skills.SkillType.Bows) bows = def.m_icon;
            }
            return icon != null ? icon : bows;
        }

        /// <summary>
        /// The row's name, written into the translation table the Skills window reads. Re-checked
        /// every poll because a language change clears the table; written (and the cache emptied)
        /// only when it differs.
        /// </summary>
        private static void SetWaySkillName(string name)
        {
            var loc = Localization.instance;
            if (loc == null) return;

            const System.Reflection.BindingFlags Flags =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (_locTranslations == null) _locTranslations = typeof(Localization).GetField("m_translations", Flags);
            if (_locCache == null) _locCache = typeof(Localization).GetField("m_cache", Flags);

            if (!(_locTranslations?.GetValue(loc) is Dictionary<string, string> words)) return;
            if (words.TryGetValue(WaySkillToken, out var current) && current == name) return;

            words[WaySkillToken] = name;

            // The cache is keyed by the whole input string, so "$skill_701" would keep answering
            // with the old name (or "[skill_701]") until evicted. Emptying it costs a re-translate
            // of at most a hundred strings, once per change of way.
            var cache = _locCache?.GetValue(loc);
            cache?.GetType().GetMethod("EvictAll")?.Invoke(cache, null);
        }

        /// <summary>
        /// Run end: the row out of the player's skills and the def out of their list, so a finished
        /// saga leaves no ghost skill behind in the window (a reload would drop it anyway - see the
        /// notes above - but a player who ends the run and opens the window should not see it).
        /// </summary>
        private void ForgetWaySkill()
        {
            _waySkillLevel = 0;
            try
            {
                var skills = Player.m_localPlayer != null ? Player.m_localPlayer.GetSkills() : null;
                if (skills != null)
                {
                    skills.ResetSkill(WaySkill);
                    skills.m_skills.RemoveAll(d => d != null && d.m_skill == WaySkill);
                }
            }
            catch (Exception ex)
            {
                LogOnce("way-skill-forget", ex);
            }
            finally
            {
                _wayDefOwner = null;
            }
        }

        /// <summary>
        /// The live <see cref="Skills.Skill"/> object for a skill type, or null if it can't be reached.
        ///
        /// Getting at it is fiddlier than it looks, and every step below is forced by the IL:
        /// Skills.GetSkill(SkillType) is PRIVATE, and GetSkillList() only returns skills the player
        /// already has an entry for — a character that has never swung an axe has none. Calling
        /// the public GetSkillLevel first is what creates that entry (it goes through GetSkill),
        /// so the list lookup afterwards always finds it.
        ///
        /// GetSkillLevel's own return value is deliberately discarded: it applies status-effect
        /// modifiers and floors the result, so it is the EFFECTIVE level, not the stored one —
        /// snapshotting it would give back a wrong number at the end of the run.
        ///
        /// Writing m_level directly is also deliberate, in preference to the public
        /// CheatRaiseSkill: that one re-balances every OTHER skill downward when a world has the
        /// skill cap enabled, which would quietly damage the character's real progression.
        /// </summary>
        private static Skills.Skill SkillObject(Skills.SkillType type)
        {
            var player = Player.m_localPlayer;
            if (player == null) return null;

            var skills = player.GetSkills();
            if (skills == null) return null;

            // The way's mirror has no vanilla def, and an entry created without one has a null
            // m_info that Skills.Save would throw on - so the def goes in before the entry is made,
            // whichever path (poll, respawn, resume, restore) gets here first.
            if (type == WaySkill) EnsureWaySkillDef(skills);

            skills.GetSkillLevel(type);   // forces the entry to exist

            foreach (var skill in skills.GetSkillList())
            {
                if (skill != null && skill.m_info != null && skill.m_info.m_skill == type)
                    return skill;
            }
            return null;
        }

        private void OnBoonGained(BoonDefinition def)
        {
            try { ApplyBoonEffect?.Invoke(def.Id); }
            catch (Exception ex) { LogOnce("boon-apply", ex); }

            if (IsRateBoon(def.Id)) RefreshRateBoons();
        }

        private void OnBoonLost(BoonDefinition def)
        {
            try { UnapplyBoonEffect?.Invoke(def.Id); }
            catch (Exception ex) { LogOnce("boon-unapply", ex); }

            // A death penalty removes the newest boon, so this is a real path, not a tidy one.
            if (IsRateBoon(def.Id)) RefreshRateBoons();
        }

        /// <summary>
        /// The boons whose whole effect is a world RATE, and nothing else.
        ///
        /// They are handled here rather than in BoonEffects because these keys belong to the WORLD,
        /// and the world modifiers are the host's to write — guarded by world identity, with the
        /// pre-run original stored in the run state. A boon reaching around that would be the one
        /// write in the mode that could outlive the run.
        /// </summary>
        private const string SkillGainBoonId = "study";
        private const string ResourceBoonId = "bounty";

        private static bool IsRateBoon(string id) => id == SkillGainBoonId || id == ResourceBoonId;

        /// <summary>
        /// Writes every rate a boon can lift: the configured baseline, multiplied where that boon is
        /// held. Called after every ApplyBaseline, and whenever one of them is gained or lost.
        ///
        /// BOTH are rewritten on every call rather than only the one that changed. It costs two key
        /// writes and buys the invariant that matters: the rates are a pure function of (config, held
        /// boons), so nothing can drift whatever order anything ran in.
        /// </summary>
        private void RefreshRateBoons()
        {
            try
            {
                _worldModifiers.ApplyBoostedRate(GlobalKeys.SkillGainRate, _cfg.RunSkillGainRate,
                    Holds(SkillGainBoonId) ? _cfg.RunSkillBoonMultiplier : 1f);

                _worldModifiers.ApplyBoostedRate(GlobalKeys.ResourceRate, _cfg.RunResourceRate,
                    Holds(ResourceBoonId) ? _cfg.RunResourceBoonMultiplier : 1f);
            }
            catch (Exception ex) { LogOnce("rate-boons", ex); }
        }

        private bool Holds(string boonId) =>
            _boons != null && _boons.Held != null &&
            _boons.Held.Any(h => h.Def != null && h.Def.Id == boonId);

        private void OnCharacterDied(Character c)
        {
            try
            {
                if (!_active || _frozen || c == null) return;

                if (c == Player.m_localPlayer)
                {
                    // Where the pack is now. Taken here rather than from PlayerProfile.m_deathPoint
                    // because that field has no clear and would keep answering "there is a corpse"
                    // for the rest of the run - see _corpseAt.
                    _corpseAt = c.transform.position;
                    _corpseGateReadyAt = 0f;

                    RemoveHeat(_cfg.RunDeathHeatPenalty);

                    // RemoveLatest raises Lost, which unapplies the effect.
                    var lost = _boons?.RemoveLatest();
                    Message(lost != null
                        ? $"Death: -{_cfg.RunDeathHeatPenalty:0.#} heat, lost {lost.Def.Display}."
                        : $"Death: -{_cfg.RunDeathHeatPenalty:0.#} heat.");

                    Message("Your things are where you fell. [PgDn] takes you back once it is ready.");

                    SaveState();
                    return;
                }

                if (c.IsPlayer() || c.IsTamed()) return;

                string prefabName = PrefabNameOf(c);

                // Coins for the fittings (2026-10-08): trolls pay more during a run, and the creatures the sea sent pay.
                try
                {
                    int coins = 0;
                    if (prefabName == "Troll")
                        coins += RunCoins.ExtraTrollCoins(_cfg.RunTrollCoinMultiplier, _rng.Next(RunCoins.TrollRollMin, RunCoins.TrollRollMax + 1));
                    SeaCreature seaCreature;
                    int seaLevel;
                    if (_sea != null && _sea.IsSent(c, out seaCreature, out seaLevel))
                        coins += RunCoins.SeaCoins(seaCreature, seaLevel,
                            _cfg.RunSeaCoinMultiplier * (IsSaefari ? WayRules.SaefariCoinFactor : 1));
                    if (coins > 0) CoinDrops.Drop(c.transform.position, coins);
                }
                catch (Exception ex) { LogOnce("run-coins", ex); }

                _challenges?.ReportKill(prefabName);

                CountThorsBowKill(c);

                // Eikthyr's herd is being farmed, and a deer gives up its light where it falls.
                // Only while the hunt is on, for the same reason the pack is: this is the story of
                // the hunt, not a thing that follows the player around the act.
                if (_lights != null && ActIsMeadows && prefabName == DeerHerd.DeerPrefab && IsNight && DeerHuntWanted)
                {
                    try
                    {
                        _lights.Release(c.transform.position);
                        Message("Its light rises. Take it before they do \u2014 walk into it.");
                    }
                    catch (Exception ex) { LogOnce("release-light", ex); }
                }

                // Act II: a courier cut down at night gives up its cargo. Same light, same race;
                // the pack that converges is its kin come to carry it onward. Chance rather than
                // certainty, or every greyling would be a lantern.
                if (_lights != null && ActIsBlackForest && IsCourier(c))
                {
                    try
                    {
                        _lights.Release(c.transform.position, 0f, "Stolen Light");
                        Message("The courier falls, and its cargo rises. Walk into it.");
                    }
                    catch (Exception ex) { LogOnce("courier-light", ex); }
                }

                // Eikthyr spawns darkness, so his hunt happens in it. Reported IN ADDITION to the
                // plain name, so the random pool's daytime "Hunt 3 Deer" still counts while the
                // questline's asks for the dark.
                if (prefabName == DeerHerd.DeerPrefab && IsNight)
                    _challenges?.ReportKill(DeerHerd.NightDeerKillName);

                // And the daylight twin, which is a whole quest whose content is that nothing
                // happens. The act's rule stops being a whisper the moment the player has stood over
                // a warm carcass in the sun and watched no light leave it.
                if (prefabName == DeerHerd.DeerPrefab && !IsNight && ActIsMeadows)
                {
                    bool wanted = DayDeerKillWanted;
                    _challenges?.ReportKill(DeerHerd.DayDeerKillName);

                    // Only while the step is live. An unprompted "nothing rose" on every deer shot in
                    // daylight for the rest of the act would be nagging rather than teaching.
                    if (wanted)
                        Message("Nothing rose. They bank it while the sun is up \u2014 there is no light in a " +
                                "deer at noon. Come back when it is dark.");
                }

                // The herd answers separately, and may hand back a synthetic name — the Herald's,
                // which is matched by identity rather than by prefab so ordinary deer cannot
                // complete its step. Reported IN ADDITION to the ordinary kill above: killing the
                // Herald is also killing a deer, and should count for both.
                // On-kill boons see every non-player, non-tamed death, in every act.
                try { _boonEffects.OnKill(); }
                catch (Exception ex) { LogOnce("boon-on-kill", ex); }

                // The drowned one, BEFORE FenWatch: he is the one thing the marsh lets go, and a
                // risen skeleton where he fell would undo the whole beat. Matched by ZDO id.
                bool drownedLetGo = false;
                if (_drowned != null && ActIsSwamp && _drowned.IsBody(c))
                {
                    drownedLetGo = true;
                    _challenges?.ReportKill(SagaNames.DrownedKill);
                    // Light rises only in the dark - the bible's first rule, at every layer. By day his
                    // light waits where he fell and rises at nightfall (PollDrownedLight).
                    _drownedLightAt = c.transform.position + Vector3.up * 0.5f;
                    if (IsNight)
                    {
                        Message("He let go. Something he kept rises where he fell.");
                        PollDrownedLight();
                    }
                    else Message("He let go. Something he kept waits in the water where he fell, for the dark.");
                }

                if (_fen != null && ActIsSwamp && !drownedLetGo)
                {
                    try
                    {
                        if (_fen.OnCharacterDied(c)) Message("The swamp does not let go of its dead.");
                    }
                    catch (Exception ex) { LogOnce("fen-watch", ex); }
                }

                if (_breaker != null && ActIsMeadows && _breaker.OnCharacterDied(c))
                {
                    Message("It will break nothing else. The forest drifts away from the body " +
                            "without a look at you.");
                }

                if (_gatherer != null && ActIsMeadows)
                {
                    string felled = _gatherer.OnCharacterDied(c);
                    if (felled != null)
                    {
                        _challenges?.ReportKill(felled);
                        Message($"{TheGatherer.Name} falls, and the lights it held go free.");

                        // And they actually DO. The line used to be the whole event — the hoard
                        // "went free" in a message and nothing appeared in the world (owner: "he
                        // dropped a lot of stuff, but no spirits"). One light per light the
                        // forest took, within reason, and on a two-minute fade rather than the
                        // race's thirty seconds: these are freed, not contested, and the player
                        // just fought for them.
                        if (_lights != null)
                        {
                            int freed = Mathf.Clamp(_lights.Lost, 2, 6);
                            for (int i = 0; i < freed; i++)
                            {
                                float angle = i * Mathf.PI * 2f / freed;
                                _lights.Release(
                                    c.transform.position + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * 2.5f,
                                    120f);
                            }
                        }
                    }
                }

                if (_deer != null && ActIsMeadows)
                {
                    // Only while the hunt is the step in play. A pack every time you touch a deer
                    // is atmosphere during the hunt and a tax on every other minute of the act —
                    // and it is 100% now, so the gate is what keeps it from being punishing
                    // (owner: "we should only spawn grey* IF the deer hunt quest is active").
                    _deer.ContestEnabled = DeerHuntWanted;

                    string synthetic = _deer.OnCharacterDied(c);
                    if (synthetic != null)
                    {
                        _challenges?.ReportKill(synthetic);
                        Message($"{DeerHerd.HeraldName} falls.");

                        // "Its fall will be heard" — the bible's line, now backed by the world.
                        // Eikthyr's own rally, the raid the game keeps until he is dead, forced
                        // at the carcass the moment his Herald drops.
                        if (_raids.Trigger(SagaRaids.EikthyrRally, c.transform.position))
                            Announce("The meadows heard that.");
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce("character-died", ex);
            }
        }

        // --- Stash ---

        public IReadOnlyList<StashEntry> StashEntries => _active ? _stash.Entries : null;

        /// <summary>
        /// Moves every unequipped MATERIAL out of the player's inventory and into the stash, and
        /// returns how many items moved.
        ///
        /// Materials only — ItemType.Material is a compiled enum, so no asset names are involved,
        /// and it is the honest reading of "resources". Food, arrows, tools and gear stay put: a
        /// button that emptied your quiver and your dinner into a box you cannot reach in a fight
        /// would be a trap, however consistent.
        ///
        /// Equipped items are skipped outright. Pulling something out from under the equip state
        /// is a class of bug worth not having, and nobody equips a material anyway.
        ///
        /// The item list is SNAPSHOTTED before anything is removed — mutating the inventory while
        /// walking its own list is the same hazard Windfall's doubling has, in reverse.
        /// </summary>
        public int DepositMaterials()
        {
            // The button takes EVERYTHING, including what a quest is counting. Asking for it is an
            // explicit act, and second-guessing an explicit act is worse than obeying a costly one:
            // a player who empties their pack mid-collect-step can see the tracker fall and pull
            // the items back out. Only the automatic path, which nobody asked for at that moment,
            // has to be careful. See AutoStashMaterials.
            int moved = MoveMaterialsToStash(null, out int candidates);

            if (moved > 0)
            {
                Message($"Stashed {moved} items.");
                SaveState();
            }
            else if (candidates > 0)
            {
                Message("Stash is full.");
            }

            return moved;
        }

        /// <summary>
        /// The automatic half of the stash, behind <see cref="IConfiguration.RunAutoStash"/>:
        /// materials leave the pack as they are gathered, so a run spends its inventory on tools,
        /// food and arrows rather than on ore.
        ///
        /// EXEMPT: anything a live collect step is counting. CollectItem measures what is HELD, so
        /// an unguarded auto-stash would empty the pack faster than the poll could read it and
        /// leave "Take cores from the dead (10)" sitting at zero with the cores visibly in the
        /// stash — a step that cannot be completed by doing exactly what it asks. The exemption
        /// list is built from the same CollectItemParams the measuring uses, so the two can never
        /// disagree about what a step wants.
        ///
        /// Quiet by design. It runs on the poll and says nothing; a message every time a berry
        /// moved would be its own kind of noise, and the stash panel is where the answer lives.
        /// Saving is left to the run's ordinary autosave for the same reason.
        /// </summary>
        /// <summary>
        /// The hover names a light object wears while it drifts: the game's own wisp item, renamed
        /// so the crosshair says what it is. If the player takes it with the wisp's OWN pickup rather
        /// than ours, that renamed wisp lands in the pack as a material — and the light was credited
        /// anyway, because StolenLights counts a light that vanished within reach as taken.
        /// </summary>
        private static readonly string[] StrayLightNames = { "Pale Light", "Deer's Light" };

        /// <summary>
        /// Removes the renamed wisps a light's own pickup leaves behind, from the pack and from the
        /// stash. They are duplicates, never the light itself: the rescued light was granted by
        /// the take, and nothing in the saga asks for a wisp before the Mistlands.
        /// </summary>
        /// <remarks>
        /// Found 2026-09-28 (owner: "I had 1 deer light, 1 other light, 2 rescued light and couldn't
        /// make the bow"). The pack held four things that all looked like lights and the anvil's
        /// bill counted two. Deleting rather than converting, because the take ALREADY paid: a
        /// conversion would hand out two rescued lights for one deer. A stash entry whose prefab is
        /// the vanilla "Wisp" can only be one of these before Act VI, since wisps live in the mist.
        /// </remarks>
        private void SweepStrayLights()
        {
            if (!_active || _frozen) return;

            try
            {
                var player = Player.m_localPlayer;
                var inventory = player == null ? null : player.GetInventory();
                int gone = 0;

                if (inventory != null)
                {
                    foreach (var name in StrayLightNames)
                    {
                        int count = inventory.CountItems(name);
                        if (count <= 0) continue;
                        inventory.RemoveItem(name, count);
                        gone += count;
                    }
                }

                if (_stash != null && DefeatedBossCount() < 5)
                {
                    for (int i = _stash.Entries.Count - 1; i >= 0; i--)
                    {
                        if (_stash.Entries[i].Prefab != "Wisp") continue;
                        gone += _stash.WithdrawAll(i);
                    }
                }

                if (gone > 0)
                {
                    Debug.Log($"[ICanShowYouTheWorld] {gone} stray wisp(s) removed — the light they came from was already counted.");
                    Message("A stray wisp gutters out. The light it came from is already yours.");
                    SaveState();
                }
            }
            catch (Exception ex) { LogOnce("stray-lights", ex); }
        }

        private void AutoStashMaterials()
        {
            if (!_active || _frozen || _cfg == null || !_cfg.RunAutoStash) return;

            try
            {
                var wanted = new HashSet<string>(MeasuredChallenges().SelectMany(CollectItemParams));
                MoveMaterialsToStash(wanted, out _);
            }
            catch (Exception ex) { LogOnce("auto-stash", ex); }
        }

        /// <summary>
        /// Moves unequipped materials into the stash, skipping any whose name is in
        /// <paramref name="exempt"/> (null exempts nothing). Reports how many stacks were eligible
        /// so the caller can tell "nothing to move" from "stash refused it".
        /// </summary>
        private int MoveMaterialsToStash(HashSet<string> exempt, out int candidateCount)
        {
            candidateCount = 0;
            if (!_active) return 0;

            var player = Player.m_localPlayer;
            var inventory = player == null ? null : player.GetInventory();
            if (inventory == null) return 0;

            var candidates = inventory.GetAllItems()
                .Where(i => i != null && i.m_shared != null && !i.m_equipped && i.m_stack > 0)
                .Where(i => i.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Material)
                .Where(i => i.m_dropPrefab != null)
                // Matched on the localisation token, which is what CollectItem counts — see
                // CountHeld. Comparing prefab names here and tokens there is how the two halves
                // would quietly stop agreeing.
                .Where(i => exempt == null || !exempt.Contains(i.m_shared.m_name))
                // A rescued light is a material by type and a KEY by meaning: Thjalfi and the
                // Storm-Anvil both want it in the hand, and "what is in a chest at your house is
                // not in your hands" is his own line. Never stashed, by button or by sweep — the
                // 2026-09-28 Hunter run had lights sitting where no bill could see them.
                .Where(i => i.m_shared.m_name != SagaItems.RescuedLightName)
                .ToList();

            candidateCount = candidates.Count;

            int moved = 0;
            foreach (var item in candidates)
            {
                // Deposit FIRST: if the stash refuses (it is full and this is a new kind), the item
                // must stay in the inventory rather than being removed into nothing.
                int taken = _stash.Deposit(item.m_dropPrefab.name, item.m_stack, item.m_quality, item.m_variant);
                if (taken <= 0) continue;

                inventory.RemoveItem(item);
                moved += taken;
            }

            return moved;
        }

        /// <summary>
        /// Takes everything of one stashed kind back into the player's hands. Overflow drops at
        /// their feet, via the same path a quest reward uses.
        ///
        /// The entry is removed from the stash only after the grant is attempted, so a failure to
        /// resolve the prefab cannot quietly delete the contents.
        /// </summary>
        public void WithdrawStash(int index)
        {
            if (!_active) return;

            var entries = _stash.Entries;
            if (index < 0 || index >= entries.Count) return;

            var entry = entries[index];
            string prefab = entry.Prefab;
            int count = entry.Count;
            int quality = entry.Quality;
            int variant = entry.Variant;

            if (ResolveItemPrefab(prefab) == null)
            {
                Debug.LogError($"[ICanShowYouTheWorld] Stashed prefab '{prefab}' no longer resolves — " +
                               "left in the stash rather than destroyed.");
                Message($"Cannot withdraw {prefab}.");
                return;
            }

            // An armful, not the hoard: a full-stack withdrawal of several hundred stone was
            // instant over-encumbrance, the same trap the dev kit hit. Click again for more.
            int take = _stash.Withdraw(index, 50);
            if (take <= 0) return;

            GrantItem(prefab, take, quality, variant);
            SaveState();
        }

        /// <summary>
        /// Puts every questline back where it was.
        ///
        /// A save written since alpha32 carries a position per track and each is restored by id, as
        /// before. An OLDER save carries one <c>mainQuestId</c> from when there was one questline —
        /// and that id could belong to either track now, since the split cut the old chain in two.
        /// So it is looked up across every track's chain and seats whichever one owns it, leaving
        /// the other at its start.
        ///
        /// Restoring the other track to zero rather than guessing is the conservative direction: a
        /// player repeats a step at worst. Guessing a position would risk seating a step whose
        /// target is already met, which fires an unearned completion — rewards and all — on the
        /// first tick.
        /// </summary>
        private void RestoreQuestTracks(RunSaveState s)
        {
            if (s.trackIds != null && s.trackIds.Count > 0)
            {
                for (int i = 0; i < s.trackIds.Count; i++)
                {
                    _challenges.RestoreTrack(
                        s.trackIds[i],
                        s.trackIndices != null && i < s.trackIndices.Count ? s.trackIndices[i] : 0,
                        s.trackProgress != null && i < s.trackProgress.Count ? s.trackProgress[i] : 0f,
                        s.trackStepIds != null && i < s.trackStepIds.Count ? s.trackStepIds[i] : null,
                        s.trackSubProgress != null && i < s.trackSubProgress.Count
                            ? SplitSubProgress(s.trackSubProgress[i])
                            : null,
                        s.trackElapsed != null && i < s.trackElapsed.Count ? s.trackElapsed[i] : 0f);
                }

                // The failure record is not a position and does not belong to any one track, so it
                // is restored once, outside the loop.
                _challenges.RestoreFailedSteps(s.failedStepIds);
                return;
            }

            if (string.IsNullOrEmpty(s.mainQuestId)) return;

            var owner = _challenges.Tracks.FirstOrDefault(t => t.Chain.Any(d => d.Id == s.mainQuestId));
            if (owner == null)
            {
                Debug.Log($"[ICanShowYouTheWorld] Saved questline step '{s.mainQuestId}' belongs to no current " +
                          "track; both questlines start at the beginning of this act.");
                return;
            }

            _challenges.RestoreTrack(owner.Id, s.mainQuestIndex, s.mainQuestProgress, s.mainQuestId);
            Debug.Log($"[ICanShowYouTheWorld] Migrated a pre-track save: '{s.mainQuestId}' resumed on the " +
                      $"{owner.Label} track.");
        }

        private static string PrefabNameOf(Character c)
        {
            var go = c.gameObject;
            return go == null ? string.Empty : go.name.Replace("(Clone)", string.Empty);
        }

        // --- Persistence ---

        /// <summary>
        /// Re-arms the one-shot resume whenever the loaded world or the active character changes
        /// while no run is in memory. Without this, <see cref="_resumeAttempted"/> latches for the
        /// life of the process: one look at the disk on the first world load, and a later
        /// character switch — or the reload of the run's own world after a suspend — would never
        /// look again. Any parked state is dropped at the same moment, since it was read for the
        /// character/world pair that just went away.
        /// </summary>
        private void RearmResumeOnIdentityChange()
        {
            string world = WorldIdentifier();
            string character = CharacterName();

            if (world == _idleWorld && character == _idleCharacter) return;

            _idleWorld = world;
            _idleCharacter = character;
            _resumeAttempted = false;
            _pendingResume = null;
            _savedRunSummary = null;
        }

        private void TryResume()
        {
            // Loaded but waiting for the right world to come up — recheck without touching disk.
            if (_pendingResume != null)
            {
                TryResumePending();
                return;
            }

            if (_resumeAttempted) return;
            if (Player.m_localPlayer == null || ZoneSystem.instance == null) return;

            string name = CharacterName();
            if (name == null) return;

            // One shot: whatever happens below, don't hit the disk again every frame.
            _resumeAttempted = true;

            bool corrupt;
            var state = RunStorage.TryLoad(name, out corrupt);
            if (state == null)
            {
                // Said out loud, every time. "No saved run" was the one outcome here that logged
                // NOTHING, which made a resume that never happened indistinguishable from a resume
                // that was never owed - and that is exactly the question the owner could not answer
                // about their own session ("I've had some indicators that I couldn\u2019t [continue],
                // and I could only start a new one"). The file is keyed by CHARACTER, so the name is
                // the half of the answer that is easy to get wrong.
                _savedRunSummary = corrupt
                    ? $"The saved run for \u2018{name}\u2019 could not be read."
                    : $"No saved run for \u2018{name}\u2019.";
                Debug.Log($"[ICanShowYouTheWorld] {_savedRunSummary} " +
                          $"(looked in {RunStorage.PathForCharacter(name)})");

                // "No file" is the normal case and says nothing. "File there but unreadable" is
                // a loss the player must hear about: RunStorage has quarantined it as .corrupt
                // rather than deleting it, because it holds the only copy of the world's
                // original modifier values — those rates are now stuck at the run's inflated
                // ones until the file is repaired by hand.
                if (corrupt)
                {
                    HudNotice = CorruptSaveNotice;
                    Announce(CorruptSaveNotice);
                }
                return;
            }

            _savedRunSummary = $"Saved run for \u2018{name}\u2019 on world " +
                               $"\u2018{ReadableWorldName(state.worldId)}\u2019 at {FormatTime(state.elapsedSeconds)}.";
            Debug.Log($"[ICanShowYouTheWorld] {_savedRunSummary}");

            _pendingResume = state;
            TryResumePending();
        }

        private void TryResumePending()
        {
            var state = _pendingResume;
            string world = WorldIdentifier();
            if (world == null) return; // World still coming up; try again next tick.

            // ZoneSystem and the player must be up too, not just ZNet. This method re-runs every
            // tick once _pendingResume is set, so it bypasses the checks in TryResume that only
            // guard FIRST entry — and WorldIdentifier() is ZNet-driven, so it can go non-null a
            // tick or more before either of these exists. Both halves of the wait are load-bearing;
            // resuming early breaks a different thing each way, and neither self-heals:
            //
            //  - No ZoneSystem: RefreshMaxTier has no global keys to read, so it no-ops and MaxTier
            //    stays at int.MaxValue — tier gating silently off for the whole resumed run.
            //    Nothing corrects it later, because _accountedBossKeys is seeded from the save, so
            //    already-dead bosses never make PollBosses report progress.
            //
            //  - No player: RestoreFrom's ReapplyPassiveBoonEffects finds none (the Apply* methods
            //    bail on a null Player.m_localPlayer), so held passives are never applied. The
            //    respawn detector won't rescue them either — _trackedPlayer is set to null here, so
            //    when the real player appears DetectRespawnAndReapplyPassives reads
            //    isRespawn = !ReferenceEquals(null, null) = false and reapplies nothing.
            //
            // Just keep waiting — this is a per-tick retry already, and matches StartRun's guard.
            if (ZoneSystem.instance == null || Player.m_localPlayer == null) return;

            // Same v1 rule as StartRun: a remote client must not drive the host's global keys.
            // The run stays parked (and the file untouched) — the lobby's discard button is the
            // way out if the player never intends to go back to a local copy of that world.
            if (IsRemoteClient())
            {
                if (HudNotice != MultiplayerNotice)
                {
                    HudNotice = MultiplayerNotice;
                    Announce(MultiplayerNotice + " Saved run not resumed on this server.");
                }
                return;
            }

            if (!string.IsNullOrEmpty(state.worldId) && state.worldId != world)
            {
                // Another world's run. Leave the file alone — the player may load that world later.
                if (HudNotice != WrongWorldNotice)
                {
                    HudNotice = WrongWorldNotice;
                    Debug.Log($"[ICanShowYouTheWorld] Saved run belongs to world '{state.worldId}', " +
                              $"current world is '{world}'; not resuming.");
                }
                return;
            }

            _pendingResume = null;

            // A save with no captured originals predates that field. Guessing vanilla 1f would
            // permanently rewrite any world using Valheim's own world-modifier presets, so the
            // only safe answer is to refuse the resume.
            if (state.modifierKeys == null || state.modifierKeys.Count == 0)
            {
                string stale = CharacterName();
                if (stale != null) RunStorage.Delete(stale);
                Announce("Run save from an older version — cannot resume; run discarded.");
                return;
            }

            try
            {
                RestoreFrom(state, world);
                Debug.Log($"[ICanShowYouTheWorld] Run Mode run resumed at {FormatTime(_elapsed)}.");
                Message($"Run resumed — {FormatTime(_elapsed)}.");
            }
            catch (Exception ex)
            {
                string name = CharacterName();
                Debug.LogError($"[ICanShowYouTheWorld] Failed to resume run for '{name}', discarding state: {ex}");
                // A copy first (2026-10-08): this used to delete the only one, silently, and the reason
                // was a bug in this method, not in the save.
                string kept = name != null ? RunStorage.KeepFailed(name) : null;
                if (name != null) RunStorage.Delete(name);
                Announce("The saved run could not be resumed" + (kept != null ? " - a copy is kept beside the config." : "."));

                // RestoreFrom may have partially applied boon effects (BuildEngines/RestoreHeld
                // succeeded before whatever threw) — unwind them rather than leaving a cheat
                // toggle or a snapshot boost stuck on with no active run to own it.
                SafeUnapplyAllBoonEffects();

                // Same reasoning, and more urgent: RestoreFrom re-applies the saved skill loans to
                // the real character before the lines that can throw. The state file — the only
                // other record of what those skills were worth — has just been deleted, and EndRun
                // merely drops the table, so skipping this would make the loan permanent with
                // nothing left to undo it from.
                RestoreLoanedSkills();
                EndRun();
            }
        }

        /// <summary>
        /// Throws away a saved run that cannot be reached from here — the lobby's escape hatch for
        /// a run parked on a world the player no longer has (deleted, left on another machine, or
        /// simply never coming back). Deletes the state file and clears the parked state.
        ///
        /// This is a lossy operation by construction: the state file holds the ONLY copy of that
        /// world's pre-run modifier values, so discarding it leaves the world on Run Mode's inflated
        /// rates forever unless the world is loaded again in this session (where the outstanding
        /// restore debt would still flush). The world is named in the log so the cost is on record.
        /// </summary>
        internal void DiscardPendingRun()
        {
            try
            {
                if (_pendingResume == null) return;

                string worldName = ReadableWorldName(_pendingResume.worldId);
                bool debtSurvives = _restorePending && _restoreWorldId == _pendingResume.worldId;

                string name = CharacterName();
                if (name != null) RunStorage.Delete(name);

                _pendingResume = null;

                // Nothing left on disk for this character/world pair; don't re-read it every tick.
                _resumeAttempted = true;
                if (HudNotice == WrongWorldNotice || HudNotice == MultiplayerNotice) HudNotice = null;

                Debug.LogWarning(
                    $"[ICanShowYouTheWorld] Saved run for '{name ?? "?"}' discarded — world '{worldName}' " +
                    (debtSurvives
                        ? "still has Run Mode's rates applied; they will be restored if that world is loaded again this session."
                        : "keeps Run Mode's modified rates: its original values are gone with the state file."));

                Announce($"Saved run on '{worldName}' discarded.");
                Message($"Saved run on '{worldName}' discarded.");
            }
            catch (Exception ex)
            {
                LogOnce("discard-pending", ex);
            }
        }

        private void RestoreFrom(RunSaveState s, string world)
        {
            _loggedFailures.Clear();
            _consecutiveTickFailures = 0;
            _frozen = false;
            ResetOutageTracking();
            HudNotice = null;
            _classId = null;              // read back from the save below, before the held boons
            SetFavoured();
            _classChoicePending = false;
            _boonOfferOwed = false;

            _worldId = string.IsNullOrEmpty(s.worldId) ? world : s.worldId;
            _runCharacter = CharacterName();
            _finalBossKey = ResolveFinalBossKey();

            _rngSeed = s.rngSeed;
            _visitedBiomes = s.visitedBiomes != 0
                ? s.visitedBiomes
                : (int)Heightmap.Biome.Meadows;   // pre-biome-gating save: seed the floor
            try { if (Player.m_localPlayer != null) _visitedBiomes |= (int)Player.m_localPlayer.GetCurrentBiome(); } catch { }

            // Null on a pre-alpha26 save, which reads as "nothing built yet" and re-latches from
            // the next scan. The ExternalFilter closure reads this set live, so restoring it here —
            // before or after BuildEngines — is equally correct.
            _builtSeen.Clear();
            if (s.builtCategories != null)
                foreach (var category in s.builtCategories)
                    if (!string.IsNullOrEmpty(category)) _builtSeen.Add(category);

            _stash.Restore(s.stashPrefabs, s.stashCounts, s.stashQualities, s.stashVariants);

            _discovered.Clear();
            if (s.discoveredLocations != null)
                foreach (var loc in s.discoveredLocations)
                    if (!string.IsNullOrEmpty(loc)) _discovered.Add(loc);

            // Re-lend what completions had already paid, so a resumed run keeps the health it
            // earned. 0 on a pre-alpha35 save, which simply starts the accumulation from there.
            _taskHealthReward = Math.Max(0f, s.taskHealthReward);
            _homewardCharges = Math.Max(0, s.homewardCharges);

            _rng = new Random(_rngSeed);
            BuildActSystems();

            // Same hunt, same ground. Re-rolling on resume would move the Herald after the player
            // had already walked most of the way to where the bearing had been pointing.
            //
            // AFTER BuildActSystems, which makes the herd (2026-10-08). From 2026-08-23 this sat above
            // it: after a full restart _deer was null, the resume threw, and the save was deleted (the
            // owner's Mac log, ...08e); after a quit to the menu it went to the OLD herd, which was then
            // replaced, so the Herald re-rolled anyway.
            _deer.HeraldTarget = s.heraldTargetSet
                ? new Vector3(s.heraldTargetX, s.heraldTargetY, s.heraldTargetZ)
                : (Vector3?)null;

            BuildEngines(BuildChallengePool(), freshRun: false);

            // Read from the live world, not from s.defeatedBossKeys: that saved set is the
            // run's split bookkeeping (and may hold keys outside the boss table), whereas the
            // ceiling is a property of the world as it stands right now.
            RefreshMaxTier();

            _heat = new HeatModel();
            _heat.Add(s.heat);

            _elapsed = s.elapsedSeconds;
            _pollTimer = 0f;
            _saveTimer = 0f;
            _noArmorSeconds = 0f;
            _noArmorChallengeIds.Clear();

            _chronicle.Clear();
            _shadeRemarksSaid.Clear();
            _shadeRemarkOwed = null;
            _stormwardAnswers = 0;
            _stormwardLastAttack = 0f;
            _stormwardSeen = false;
            _thorsBowKills = 0;
            _anvilRaised = false;
            _fittings = new ShipFittingState();
            _fittingsTold = false;
            _fireTarTold = false;
            _fittingCardOpen = false;
            _godWindTold = false;
            _seaRavenTold = false;
            _sea?.Reset();
            _hornBlownAt = float.NegativeInfinity;
            _actAltarAt = null;
            _altarForAct = -1;
            _splitLabels.Clear();
            _splitTimes.Clear();
            _lights?.Restore(s.lightsTaken, s.lightsLost);
            _records.Restore(s.recordIds, s.recordValues, s.recordDetails);

            if (s.splitLabels != null) _splitLabels.AddRange(s.splitLabels);
            if (s.chronicle != null) _chronicle.AddRange(s.chronicle);
            if (s.shadeRemarksSaid != null) foreach (var id in s.shadeRemarksSaid) _shadeRemarksSaid.Add(id);
            _stormwardAnswers = s.stormwardAnswers;
            _thorsBowKills = s.thorsBowKills;
            _anvilRaised = s.anvilRaised;
            _fittings = new ShipFittingState { Sail = s.shipSail, Hull = s.shipHull, FireTar = s.shipFireTar, WindHorn = s.shipWindHorn, Ward = s.shipWard };
            _godWindTold = s.godWindTold;
            _seaRavenTold = s.seaRavenTold;
            _fittingsTold = s.shipFittingsTold;
            _fireTarTold = s.shipFireTarTold;
            SagaTranscript.Restore(s.transcript);
            if (s.splitTimes != null) _splitTimes.AddRange(s.splitTimes);

            // Everything in the saved list is already accounted for: pre-existing kills and
            // splits already taken alike. Neither should produce a second split.
            _accountedBossKeys.Clear();
            if (s.defeatedBossKeys != null)
            {
                foreach (var key in s.defeatedBossKeys) _accountedBossKeys.Add(key);
            }

            _challenges.RestoreActive(
                Zip(s.activeChallengeIds, s.activeChallengeProgress),
                BuildRestoreBaselines(s),
                BuildRestoreSubProgress(s));

            // The questline picks up where it left off. A save written before the chain existed
            // carries 0/0, which reads as "start of the chain, nothing done" — the right answer:
            // such a run simply gains the questline from here, at step one.
            //
            // No baseline is persisted for a StatDelta step (see SyncStatDeltaBaselines below,
            // which takes a fresh one): re-baselining can only ever cost the player the fraction
            // of a single craft, because the restored PROGRESS is kept and the report path takes
            // the max of the two.
            RestoreQuestTracks(s);

            // Anything the save didn't carry a baseline for (a pre-alpha4 save, or a slot that
            // never managed to take one) gets its zero point NOW rather than staying NaN forever.
            // That does re-baseline against a higher lifetime value, but only where there was
            // nothing better to re-baseline against.
            SyncStatDeltaBaselines();

            // Before the held boons, so anything that looks at the way while they come back sees
            // the run's way rather than none. Null on a pre-class save, which is a run with no way
            // chosen — and a pre-class save still holding brother or shaman is legal: those ids
            // did not change when they moved into the ways, and a held boon is held regardless.
            _classId = ClassLadder.Find(s.classId) != null ? s.classId : null;
            if (s.classId != null && _classId == null)
                Debug.LogWarning($"[ICanShowYouTheWorld] Saved way '{s.classId}' is no longer in the table; resuming with none.");

            // The engine exists by now (BuildEngines ran earlier in this method) and so does the way, so the wheel's
            // tilt is set before anything is dealt: RestoreWaiting below draws an offer.
            SetFavoured();

            _boons.RestoreHeld(Zip(s.heldBoonIds, s.heldBoonCooldowns), BuildRestoreCharges(s));

            // Summoned company is non-persistent and never comes back with a reload, so a call that was cooling when
            // the run was saved must not leave a Hunter or Völva waiting out its cooldown with nobody beside them.
            foreach (var h in _boons.Held)
                if (h.Def.Id == "brother" || h.Def.Id == "bonecaller" || h.Def.Id == "menagerie") h.CooldownRemaining = 0f;

            // After the held boons, because the element is only the run's while the switch is held;
            // a save that names fire for a run no longer holding it (a way changed under it) comes
            // back as lightning. Null on an older save, which is lightning too. SagaItems applies it
            // to the bow now if the bow exists, and when the bow is made if it does not yet.
            _items.SetThorsBowElement(Holds("elemental")
                ? SagaItems.ParseElement(s.bowElement)
                : ICanShowYouTheWorld.RunMode.BowElement.Lightning);

            // RestoreHeld is silent by design, so reapply effects for whatever survived — but
            // only the snapshot/buff-type passives (fleet/sharp/pack/mule/hearty/enduring): their live player/item
            // state doesn't persist across a reload. Actives (wind/ember/way) keep their
            // persisted cooldown/charges as-is; re-running Apply("way") here would hand out a
            // free charge on every resume.
            ReapplyPassiveBoonEffects();

            // What waited, dealt afresh and stowed under the strip's flag (2026-10-08). After the held set, and
            // with the boss count read first, so the deal sees what this run may be offered.
            RefreshBoonGate();
            _boons.RestoreWaiting(s.boonOffersWaiting);

            _trackedPlayer = Player.m_localPlayer;

            // Seed the world's TRUE pre-run values before touching any global key. Without
            // this, ApplyBaseline would capture the run's own inflated rates as "original"
            // and RestoreAll would make them permanent — Valheim saves valued global keys
            // with the world. Saves lacking these are refused before we ever get here.
            _worldModifiers.ImportOriginals(s.modifierKeys, s.modifierValues);

            // A Master's Minute interrupted by a quit or a crash left the world building for free,
            // and its sixty-second timer did not come back with the run. The original says the key
            // was ours; take it off now rather than at run end.
            _worldModifiers.ReleaseFlag(GlobalKeys.NoBuildCost);

            _worldModifiers.ApplyBaseline(_cfg);
            // AFTER the baseline, which writes the plain rates and would otherwise erase a held
            // Quick Study or Bountiful — the boons were restored earlier in this method, so this
            // reads them.
            RefreshRateBoons();
            _boonEffects.ApplyPugilist();   // baseline empowerment, same as StartRun

            // A resume must NOT re-snapshot: the character is already carrying the loans, so
            // reading a level now would record the loaned value as their "original" and make the
            // loan permanent. The saved originals are authoritative. A save from before the loans
            // existed (or one taken before a snapshot could be read) carries none, and only then is
            // a fresh snapshot the right thing.
            _skillLoans.Clear();
            foreach (var loan in RunStorage.ImportSkillLoans(s))
                _skillLoans[loan.Key] = new SkillLoan { Original = loan.Value.original, Level = loan.Value.level };

            // Nothing to re-apply on a save that carries no loans — including a save from
            // before loans existed. A fresh snapshot here would invent a grant the run never made.
            ReapplyLoanedSkills();
            // OnHeatChanged, not ApplyHeat: a resumed run must also re-scale Forge-fed to the heat
            // it is coming back at, or the boon would sit at its floor until the next heat change.
            OnHeatChanged();
            _restorePending = true;
            _restoreWorldId = _worldId;

            _active = true;

            // Mirror StartRun and write immediately. Without this the resume path had NO write at
            // all: _saveTimer starts at zero here, so the first (and, for a short session, only)
            // chance to persist anything was five seconds of in-world ticking away — and the
            // old freeze-on-logout path returned before the autosave block, so nothing was
            // flushed when the world went away either. A resumed session shorter than the
            // autosave cadence therefore left the file byte-for-byte untouched.
            SaveState();
        }

        /// <summary>
        /// Charges to hand BoonEngine.RestoreHeld, aligned by index to heldBoonIds. A save
        /// written before heldBoonCharges existed (null) — or, defensively, one shorter than the
        /// id list — carries no charge data at all; defaulting everything to 0 would silently
        /// zero out an unused Waystone charge and permanently dead-end that boon for the rest of
        /// the run. Only "way" gets the generous default of 1 (its starting grant); every other
        /// boon genuinely does start at 0 charges, saved data or not.
        /// </summary>
        private static List<int> BuildRestoreCharges(RunSaveState s)
        {
            if (s.heldBoonIds == null) return null;

            bool hasFullData = s.heldBoonCharges != null && s.heldBoonCharges.Count >= s.heldBoonIds.Count;
            var result = new List<int>(s.heldBoonIds.Count);

            for (int i = 0; i < s.heldBoonIds.Count; i++)
            {
                result.Add(hasFullData ? s.heldBoonCharges[i] : (s.heldBoonIds[i] == "way" ? 1 : 0));
            }
            return result;
        }

        /// <summary>
        /// Saved stat-delta baselines, aligned index-for-index with activeChallengeIds and with the
        /// <see cref="NoBaselineSentinel"/> mapped back to NaN. Null for a save written before the
        /// list existed, which ChallengeEngine.RestoreActive reads as "no baselines" — the caller
        /// then takes fresh ones. A list SHORTER than the ids (only reachable from a hand-edited
        /// file) is passed through as-is: RestoreActive leaves the uncovered tail NaN.
        /// </summary>
        private static List<float> BuildRestoreBaselines(RunSaveState s)
        {
            if (s.activeChallengeBaselines == null) return null;

            return s.activeChallengeBaselines
                .Select(v => v <= NoBaselineSentinel ? float.NaN : v)
                .ToList();
        }

        /// <summary>
        /// Saved per-sub progress, aligned index-for-index with activeChallengeIds, one semicolon-
        /// joined string per slot parsed back into a float list (see
        /// <see cref="RunSaveState.activeChallengeSubProgress"/>). Null for a save written before
        /// composites existed, which ChallengeEngine.RestoreActive reads as "restart every
        /// composite sub at zero". An empty or unparsable piece never throws — it becomes 0f,
        /// matching every other malformed-save tolerance in this file.
        /// </summary>
        private static List<List<float>> BuildRestoreSubProgress(RunSaveState s)
        {
            if (s.activeChallengeSubProgress == null) return null;

            var result = new List<List<float>>(s.activeChallengeSubProgress.Count);
            foreach (var raw in s.activeChallengeSubProgress) result.Add(SplitSubProgress(raw));
            return result;
        }

        /// <summary>One slot's per-sub progress as a save string, or "" when it is not a composite.</summary>
        private static string JoinSubProgress(List<float> subProgress) =>
            subProgress == null
                ? string.Empty
                : string.Join(";", subProgress.Select(v => v.ToString(CultureInfo.InvariantCulture)));

        /// <summary>
        /// The inverse of <see cref="JoinSubProgress"/>. An empty or unparsable piece never throws —
        /// it becomes 0f, matching every other malformed-save tolerance in this file.
        /// </summary>
        private static List<float> SplitSubProgress(string raw)
        {
            var values = new List<float>();
            if (string.IsNullOrEmpty(raw)) return values;

            foreach (var part in raw.Split(';'))
            {
                values.Add(float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                    ? v
                    : 0f);
            }
            return values;
        }

        private static IEnumerable<KeyValuePair<string, float>> Zip(List<string> ids, List<float> values)
        {
            if (ids == null) yield break;

            for (int i = 0; i < ids.Count; i++)
            {
                yield return new KeyValuePair<string, float>(
                    ids[i], values != null && i < values.Count ? values[i] : 0f);
            }
        }

        /// <summary>
        /// Writes the run to disk. Returns false when there is no player profile to key the file
        /// by this tick — the outage flush retries on that answer rather than losing the write
        /// (RunStorage.Save handles IO failures itself, and they are logged there).
        /// </summary>
        private bool SaveState()
        {
            string name = CharacterName();
            if (name == null) return false; // No profile this tick — skip rather than throw.

            var active = _challenges?.Active ?? (IReadOnlyList<ActiveChallenge>)new List<ActiveChallenge>();
            var held = _boons?.Held ?? (IReadOnlyList<HeldBoon>)new List<HeldBoon>();

            RunStorage.Save(name, new RunSaveState
            {
                elapsedSeconds = _elapsed,
                heat = _heat.Heat,
                defeatedBossKeys = _accountedBossKeys.ToList(),
                lightsTaken = _lights?.Taken ?? 0,
                lightsLost = _lights?.Lost ?? 0,
                recordIds = _records.All.Select(r => r.Id).ToList(),
                recordValues = _records.All.Select(r => r.Value).ToList(),
                recordDetails = _records.All.Select(r => r.Detail).ToList(),
                chronicle = _chronicle.ToList(),
                shadeRemarksSaid = _shadeRemarksSaid.ToList(),
                stormwardAnswers = _stormwardAnswers,
                thorsBowKills = _thorsBowKills,
                anvilRaised = _anvilRaised,
                shipSail = _fittings.Sail,
                shipHull = _fittings.Hull,
                shipFireTar = _fittings.FireTar,
                shipWindHorn = _fittings.WindHorn,
                shipWard = _fittings.Ward,
                godWindTold = _godWindTold,
                seaRavenTold = _seaRavenTold,
                boonOffersWaiting = (_boons?.OffersWaiting ?? 0) + (_boonOfferOwed ? 1 : 0),
                shipFittingsTold = _fittingsTold,
                shipFireTarTold = _fireTarTold,
                transcript = SagaTranscript.Save(),
                splitLabels = _splitLabels.ToList(),
                splitTimes = _splitTimes.ToList(),
                activeChallengeIds = active.Select(a => a.Def.Id).ToList(),
                activeChallengeProgress = active.Select(a => a.Progress).ToList(),
                activeChallengeBaselines = active
                    .Select(a => float.IsNaN(a.Baseline) ? NoBaselineSentinel : a.Baseline)
                    .ToList(),
                activeChallengeSubProgress = active.Select(a => JoinSubProgress(a.SubProgress)).ToList(),
                // Independent of the actives lists above: the questline lives in a reserved slot
                // of its own, so it saves as a position + a progress value, not as a list entry.
                // Kept written for one build's worth of backwards compatibility: a save made here
                // and read by an alpha31 binary still finds its first track where it expects it.
                mainQuestIndex = _challenges?.MainQuestIndex ?? 0,
                mainQuestProgress = _challenges?.CurrentMainQuest?.Progress ?? 0f,
                mainQuestId = _challenges?.CurrentMainQuest?.Def?.Id,

                trackIds = _challenges?.Tracks.Select(t => t.Id).ToList(),
                trackIndices = _challenges?.Tracks.Select(t => t.Index).ToList(),
                trackProgress = _challenges?.Tracks.Select(t => t.Current?.Progress ?? 0f).ToList(),
                trackStepIds = _challenges?.Tracks.Select(t => t.Current?.Def?.Id).ToList(),
                trackSubProgress = _challenges?.Tracks.Select(t => JoinSubProgress(t.Current?.SubProgress)).ToList(),
                trackElapsed = _challenges?.Tracks.Select(t => t.Current?.Elapsed ?? 0f).ToList(),
                failedStepIds = _challenges?.FailedStepIds.ToList(),
                skillLoanTypes = _skillLoans.Keys.Select(k => (int)k).ToList(),
                skillLoanOriginals = _skillLoans.Values.Select(v => v.Original).ToList(),
                skillLoanLevels = _skillLoans.Values.Select(v => v.Level).ToList(),
                heldBoonIds = held.Select(h => h.Def.Id).ToList(),
                heldBoonCooldowns = held.Select(h => h.CooldownRemaining).ToList(),
                heldBoonCharges = held.Select(h => h.Charges).ToList(),
                rngSeed = _rngSeed,
                visitedBiomes = _visitedBiomes,
                builtCategories = _builtSeen.ToList(),
                discoveredLocations = _discovered.ToList(),
                heraldTargetSet = _deer?.HeraldTarget != null,
                heraldTargetX = _deer?.HeraldTarget?.x ?? 0f,
                heraldTargetY = _deer?.HeraldTarget?.y ?? 0f,
                heraldTargetZ = _deer?.HeraldTarget?.z ?? 0f,
                taskHealthReward = _taskHealthReward,
                homewardCharges = _homewardCharges,
                classId = _classId,
                bowElement = SagaItems.ElementName(_items.ThorsBowElement),
                stashPrefabs = _stash.Entries.Select(e => e.Prefab).ToList(),
                stashCounts = _stash.Entries.Select(e => e.Count).ToList(),
                stashQualities = _stash.Entries.Select(e => e.Quality).ToList(),
                stashVariants = _stash.Entries.Select(e => e.Variant).ToList(),
                worldId = _worldId,
                modifierKeys = _worldModifiers.ExportOriginalKeys(),
                modifierValues = _worldModifiers.ExportOriginalValues()
            });

            return true;
        }

        private void DeleteState()
        {
            string name = CharacterName();
            if (name == null) return;
            RunStorage.Delete(name);
        }

        /// <summary>Active character's profile name, or null if it cannot be determined right now.</summary>
        private string CharacterName()
        {
            try
            {
                var game = Game.instance;
                if (game == null) return null;

                var profile = game.GetPlayerProfile();
                if (profile == null) return null;

                string name = profile.GetName();
                return string.IsNullOrEmpty(name) ? null : name;
            }
            catch (Exception ex)
            {
                LogOnce("character-name", ex);
                return null;
            }
        }

        /// <summary>
        /// Stable identity of the loaded world, or null if no world is loaded. GetWorldName()
        /// is null-safe in game code and empty when there is no world, which is what guards
        /// the GetWorldUID() call below (it dereferences m_world unchecked).
        /// </summary>
        private string WorldIdentifier()
        {
            try
            {
                var znet = ZNet.instance;
                if (znet == null) return null;

                string name = znet.GetWorldName();
                if (string.IsNullOrEmpty(name)) return null;

                return znet.GetWorldUID().ToString(CultureInfo.InvariantCulture) + ":" + name;
            }
            catch (Exception ex)
            {
                LogOnce("world-id", ex);
                return null;
            }
        }

        /// <summary>
        /// True when this session is a CLIENT attached to someone else's server. ZNet.IsServer()
        /// returns the static m_isServer flag (checked against assembly_valheim's IL) — true for
        /// singleplayer and for the host of an open world, false only for a remote client, so the
        /// negation is the whole test.
        ///
        /// Fails open (reads as "local") if ZNet can't be asked: refusing to start a run because a
        /// lookup threw would be worse than the thing the check is guarding against.
        /// </summary>
        private bool IsRemoteClient()
        {
            try
            {
                var znet = ZNet.instance;
                return znet != null && !znet.IsServer();
            }
            catch (Exception ex)
            {
                LogOnce("is-remote-client", ex);
                return false;
            }
        }

        // --- Misc helpers ---

        /// <summary>
        /// The configured final-boss key if it names a boss in the table, otherwise Fader.
        /// A typo in the config must not brick the mode: with an unknown key nothing would ever
        /// match in <see cref="PollBosses"/> and the run could never finish, so warn and fall back.
        /// </summary>
        private string ResolveFinalBossKey()
        {
            string key = _cfg.RunFinalBossKey;
            if (Bosses.Any(b => b.defeatKey == key)) return key;

            Announce($"runFinalBossKey '{key}' is not a known boss key — " +
                     $"using {DefaultFinalBossKey} (Fader) for this run.");
            return DefaultFinalBossKey;
        }

        /// <summary>
        /// True when a deferred restore may be flushed: either it belongs to the world that is
        /// loaded right now, or its world was never recorded (legacy state), which is the only
        /// case where restoring anywhere is the lesser evil.
        /// </summary>
        private bool RestoreWorldLoaded()
        {
            if (_restoreWorldId == null) return true;

            string world = WorldIdentifier();
            return world != null && world == _restoreWorldId;
        }

        /// <summary>Human-readable half of a "UID:name" world identifier, for messages.</summary>
        private static string ReadableWorldName(string identifier)
        {
            if (string.IsNullOrEmpty(identifier)) return "unknown";

            int sep = identifier.IndexOf(':');
            return sep >= 0 && sep + 1 < identifier.Length ? identifier.Substring(sep + 1) : identifier;
        }

        private static bool SafeGetGlobalKey(ZoneSystem zone, string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            return zone.GetGlobalKey(key);
        }

        /// <summary>Location prefab names for bosses not yet defeated on the current world — feeds the "way" boon's altar search.</summary>
        /// <summary>
        /// Bosses felled in this WORLD (the global keys), not just during this run — the same
        /// basis as the challenge tier ceiling, so a companion's strength tracks where the player
        /// actually is in the game. A missing ZoneSystem reads as zero, the safe direction.
        /// </summary>
        private int DefeatedBossCount()
        {
            var zone = ZoneSystem.instance;
            if (zone == null) return 0;
            return Bosses.Count(b => SafeGetGlobalKey(zone, b.defeatKey));
        }

        private IEnumerable<string> UndefeatedBossLocations()
        {
            var zone = ZoneSystem.instance;
            if (zone == null) yield break;

            foreach (var boss in Bosses)
            {
                if (!SafeGetGlobalKey(zone, boss.defeatKey)) yield return boss.locName;
            }
        }

        private void SafeUnapplyAllBoonEffects()
        {
            try { UnapplyAllBoonEffects?.Invoke(); }
            catch (Exception ex) { LogOnce("boon-unapply-all", ex); }
        }

        /// <summary>On-screen HUD message. Silently does nothing when there is no local player.</summary>
        private void Message(string text) => Message(text, false);

        /// <summary>
        /// Says something, on the channel the length of it deserves.
        /// </summary>
        /// <remarks>
        /// THE PROBLEM THIS SOLVES, in the owner's words: "There's still a lot of text flying around
        /// on screen thats hard to read in time." Everything the mode said went to MessageHud's
        /// CENTRE channel - one big yellow line that the next message replaces. Step openings were
        /// paced and capped, but roughly sixty other call sites fire straight into it, so a boss
        /// falling, a reward, a light rising and a step opening could land in the same two seconds and
        /// the last one won.
        ///
        /// The game has a second channel and we were not using it. MessageHud.MessageType.TopLeft is
        /// the small, unobtrusive one - what vanilla uses for picking something up - and it is where
        /// "quest log updated" belongs.
        ///
        /// The split is by LENGTH, not by a tag on sixty call sites, and length turns out to be the
        /// honest test:
        ///
        ///   SHORT is feedback. "The courier falls, and its cargo rises." "Stash is full."
        ///   "Homeward. 2 charges left." You act on these, they are readable at a glance, and they
        ///   must not be delayed. They stay on the centre, exactly as before.
        ///
        ///   LONG is a PASSAGE. Prose, several sentences, written to be read rather than reacted to -
        ///   and therefore the worst possible thing to put in a channel that erases itself. These
        ///   become a toast carrying the first sentence, with the whole thing kept on HEARD.
        ///
        /// The first sentence is what the toast carries rather than a bare "BOOK updated", because
        /// the saga's openings put the good line first - "The storm is his." - and a notice that says
        /// only that something happened makes the player open a window to find out whether they care.
        ///
        /// Nothing is lost either way: the full text is recorded BEFORE any of this, which is why
        /// this could be done at all.
        /// </remarks>
        private void Message(string text, bool urgent)
        {
            // Recorded before it is shown, and recorded UNWRAPPED: the transcript page has its own
            // width, and the screen's 44-character breaks would read as ragged nonsense on a page.
            // This is the one place every centre-screen line in the mode passes through, which is the
            // whole reason keeping a transcript costs three lines rather than an audit of the file.
            try
            {
                SagaTranscript.RunSeconds = ElapsedSeconds;
                SagaTranscript.Record(null, text);
            }
            catch { /* A record of a line is worth less than the line. */ }

            int toastOver = _cfg?.RunToastOverChars ?? 0;
            bool passage = !urgent && toastOver > 0 && !string.IsNullOrEmpty(text) && text.Length > toastOver;

            try
            {
                if (passage) _game?.ShowMessage(Toast(text), MessageType.TopLeft);
                else _game?.ShowMessage(Wrapped(text), MessageType.Center);
            }
            catch { /* HUD messages are never worth failing a run over. */ }
        }

        /// <summary>
        /// The one line a passage gets on screen: its opening sentence, and where the rest is.
        /// </summary>
        /// <remarks>
        /// Sentence-first, then a hard character cap, because a "sentence" in this mode's prose can
        /// still be forty words and the toast channel is not wide. Newlines collapse to spaces: an
        /// opening is written with paragraph breaks for the HEARD page, and those would tear a
        /// one-line notice in half.
        /// </remarks>
        private static string Toast(string text)
        {
            string flat = text.Replace("\r", " ").Replace("\n", " ");
            while (flat.Contains("  ")) flat = flat.Replace("  ", " ");
            flat = flat.Trim();

            int end = flat.IndexOfAny(new[] { '.', '!', '?' });
            if (end > 0 && end + 1 < flat.Length) flat = flat.Substring(0, end + 1);

            const int Cap = 58;
            if (flat.Length > Cap)
            {
                int cut = flat.LastIndexOf(' ', Math.Min(Cap, flat.Length - 1));
                flat = (cut > 0 ? flat.Substring(0, cut) : flat.Substring(0, Cap)).TrimEnd() + "\u2026";
            }

            return flat + "   [End] HEARD";
        }

        /// <summary>
        /// Breaks a line so it fits across the screen.
        /// </summary>
        /// <remarks>
        /// Valheim's centre message is one long line at a large size and does not wrap, so a
        /// sentence runs off the side (owner: "Sometimes the Yellow large text is too large and goes
        /// off screen, can we wrap it?"). Done HERE rather than by reaching into MessageHud's text
        /// component: these are our strings, the newline is ours to put in, and nothing about the
        /// game's own UI has to be touched - which matters because that component is shared with
        /// every message the game itself raises.
        ///
        /// Breaks on SPACES only, so a long word is allowed to overhang rather than being cut in
        /// half; and an existing newline resets the count, so a line that was already shaped by hand
        /// stays shaped.
        /// </remarks>
        private string Wrapped(string text)
        {
            int width = _cfg?.RunMessageWrapChars ?? 44;
            if (width <= 0 || string.IsNullOrEmpty(text) || text.Length <= width) return text;

            var sb = new System.Text.StringBuilder(text.Length + 8);
            int since = 0;
            int lastSpace = -1;

            foreach (char c in text)
            {
                if (c == '\n') { sb.Append(c); since = 0; lastSpace = -1; continue; }

                sb.Append(c);
                since++;
                if (c == ' ') lastSpace = sb.Length - 1;

                if (since >= width && lastSpace >= 0)
                {
                    sb[lastSpace] = '\n';
                    since = sb.Length - 1 - lastSpace;
                    lastSpace = -1;
                }
            }

            return sb.ToString();
        }

        /// <summary>Log + console, for things the player must see even with no character in the world.</summary>
        private void Announce(string text)
        {
            Debug.Log("[ICanShowYouTheWorld] " + text);
            try { Console.instance?.Print(text); }
            catch { /* console may not exist yet */ }
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int total = (int)seconds;
            return $"{total / 60:00}:{total % 60:00}";
        }

        /// <summary>Logs a given failure site once per run so a per-frame fault can't flood the log.</summary>
        private void LogOnce(string site, Exception ex)
        {
            if (!_loggedFailures.Add(site)) return;
            Debug.LogError($"[ICanShowYouTheWorld] Run Mode '{site}' failed (further occurrences suppressed): {ex}");
        }

        // --- v1 content pools (config-driven pools are v2) ---

        /// <summary>
        /// The v1 challenge pool. Tier is world-progression gating (0 Meadows, 1 Black Forest,
        /// 2 Swamp, 3 Mountain, 4 Plains) — see <see cref="MaxTierForDefeatedCount"/>. Without it
        /// "Kill 8 Draugr" could be dealt before Eikthyr is down: unreachable for hours, and with
        /// the reroll heat cost a 0-heat player couldn't clear it either, so the slot just died.
        /// </summary>
        // Foundation-first (owner, 2026-08-19): composite multi-objective quests are built and
        // tested but PARKED out of the deal pool until the core loop's pacing is right — they
        // return as the story-quest system. Flip this to re-admit them.
        internal const bool IncludeCompositeQuests = false;

        internal static List<ChallengeDefinition> DefaultPool()
        {
            var pool = BuildFullPool();
            if (!IncludeCompositeQuests)
                pool.RemoveAll(d => d.Subs != null && d.Subs.Count > 0);
            return pool;
        }

        private static List<ChallengeDefinition> BuildFullPool() => new List<ChallengeDefinition>
        {
            // The standing task: seated in a slot on the first tick (Opener) and never vacated
            // (Repeatable), so the run always has one thing on offer no matter how the random
            // deals go. Hugin turns up on his own schedule, which makes this a task that rewards
            // paying attention rather than one more thing to farm — and every fifth talk pays a
            // boon, the same as any other completion. RavenTalk is a real PlayerStatType, checked
            // against the enum in the IL.
            new ChallengeDefinition
            {
                Id = "raven-talk", Tier = 0, Opener = true, Repeatable = true,
                Kind = ChallengeKind.StatDelta, Param = "RavenTalk", Target = 5, HeatReward = 1,
                Display = "Heed Hugin 5 times",
            },
            // The three opener-flagged links that used to live here (o-wood/o-stone/o-craft) are
            // GONE: the MAIN QUEST CHAIN (see MainQuestChain) is the on-ramp now, and a scripted
            // opening that also ate all three random slots left no room for anything else in the
            // first minutes. The engine's Opener mechanism itself is untouched and still tested —
            // this pool simply no longer uses it.
            //
            // c-wood/c-stone below stay exactly as they were: ordinary random tasks.

            new ChallengeDefinition { Id = "k-greydwarf", Tier = 1, Kind = ChallengeKind.KillPrefab, Param = "Greydwarf", Target = 6, Biomes = 8, HeatReward = 2, Display = "Kill 6 Greydwarves" },
            new ChallengeDefinition { Id = "k-skeleton",  Tier = 1, Kind = ChallengeKind.KillPrefab, Param = "Skeleton",  Target = 6, Biomes = 8, HeatReward = 2, Display = "Kill 6 Skeletons" },
            new ChallengeDefinition { Id = "k-troll",     Tier = 1, Kind = ChallengeKind.KillPrefab, Param = "Troll",     Target = 1,  Biomes = 8, HeatReward = 3, Display = "Slay a Troll" },
            new ChallengeDefinition { Id = "k-draugr",    Tier = 2, Kind = ChallengeKind.KillPrefab, Param = "Draugr",    Target = 5,  Biomes = 2, HeatReward = 3, Display = "Kill 5 Draugr" },

            // More biome kill quests (alpha8, owner feedback: the pool needed more low-target
            // kill contracts, not just the handful above). Prefab names checked against what
            // this codebase already uses successfully: "Boar"/"Wolf" are live in SpawnService's
            // and CheatCommands' own prefab lists, "Fenring" is live in CheatCommands'
            // FenringIceNova_aoe lookup, and Greydwarf/Skeleton/Troll/Draugr are the existing
            // entries just above. `strings`/monodis over assembly_valheim.dll cannot confirm the
            // REST directly — mob and item prefab names are Unity asset data, not compiled C#
            // literals, so they never show up in the managed assembly's string heap at all (that
            // was re-confirmed here: even "Greydwarf"/"Draugr"/"Skeleton"/"Troll" above, already
            // known-good, return zero hits). The rest below are the well-established, stable
            // Valheim prefab names — cross-checked against each other rather than guessed.
            new ChallengeDefinition { Id = "k-deer",      Tier = 0, Kind = ChallengeKind.KillPrefab, Param = "Deer",     Target = 3, Biomes = 0, HeatReward = 1, Display = "Hunt 3 Deer" },
            new ChallengeDefinition { Id = "k-greyling",  Tier = 0, Kind = ChallengeKind.KillPrefab, Param = "Greyling", Target = 3, Biomes = 0, HeatReward = 1, Display = "Kill 3 Greylings" },
            new ChallengeDefinition { Id = "k-ghost",     Tier = 2, Kind = ChallengeKind.KillPrefab, Param = "Ghost",    Target = 3, Biomes = 8, HeatReward = 2, Display = "Kill 3 Ghosts" },
            new ChallengeDefinition { Id = "k-surtling",  Tier = 2, Kind = ChallengeKind.KillPrefab, Param = "Surtling", Target = 3, Biomes = 2, HeatReward = 2, Display = "Kill 3 Surtlings" },
            new ChallengeDefinition { Id = "k-wolf",   Tier = 3, Kind = ChallengeKind.KillPrefab, Param = "Wolf",   Target = 3, Biomes = 4,  HeatReward = 3, Display = "Kill 3 Wolves" },
            new ChallengeDefinition { Id = "k-goblin", Tier = 4, Kind = ChallengeKind.KillPrefab, Param = "Goblin", Target = 4, Biomes = 16, HeatReward = 3, Display = "Kill 4 Fulings" },
            new ChallengeDefinition { Id = "k-lox",       Tier = 4, Kind = ChallengeKind.KillPrefab, Param = "Lox",         Target = 2, Biomes = 16, HeatReward = 3, Display = "Kill 2 Lox" },
            new ChallengeDefinition { Id = "k-deathsquito", Tier = 4, Kind = ChallengeKind.KillPrefab, Param = "Deathsquito", Target = 3, Biomes = 16, HeatReward = 3, Display = "Kill 3 Deathsquitoes" },

            new ChallengeDefinition { Id = "alt-150",     Tier = 3, Kind = ChallengeKind.ReachAltitude, Param = "", Target = 150, HeatReward = 2, Display = "Climb to 150m altitude" },
            new ChallengeDefinition { Id = "alt-90",      Tier = 1, Kind = ChallengeKind.ReachAltitude, Param = "", Target = 90,  HeatReward = 1, Display = "Climb to 90m altitude" },
            // These were "Hold 25 Wood" and "Hold 25 Stone", and they paid for nothing.
            //
            // CollectItem measures what is CARRIED, and this saga hands out wood by the armful —
            // 25 from mq-axe, 40 from mq-hammer, 40 from mq-shelter, 30 from mq-bed, 30 from
            // mq-comfort, 40 each from the raft and the cart. Any player an hour in is holding 25
            // wood permanently, so both of these completed on the tick they were dealt and paid
            // heat for a state the player could not avoid being in. A quest that cannot be failed
            // and cannot be worked at is not a quest, it is a tax rebate.
            //
            // As StatDelta they measure the ACTION, from the moment the slot is dealt: swing an
            // axe, swing a pick. Nothing already in the pack counts, which is the whole point.
            //
            // Chopping has no other challenge, so 25 stands alone. Mining already has s-mine (35)
            // and s-mine2 (70), so this is deliberately the bottom rung of that ladder rather than
            // a third copy of it — the same shape as s-pickup/s-pickup2 and s-kills/s-kills2.
            new ChallengeDefinition { Id = "c-wood",      Tier = 0, Kind = ChallengeKind.StatDelta, Param = "TreeChops", Target = 25, HeatReward = 1, Display = "Fell timber (25 chops)" },
            new ChallengeDefinition { Id = "c-stone",     Tier = 0, Kind = ChallengeKind.StatDelta, Param = "MineHits",  Target = 15, HeatReward = 1, Display = "Break stone (15 hits)" },
            // Fishing bounties live in the POOL rather than the questline: they are the kind of
            // thing you take on when you fancy it, and the pool is where optional heat is bought.
            //
            // Both gated on the ROD (owner, in play: "I had a fish task before i got a rod"). A
            // fishing task without one is not difficult, it is unstartable — the same dead slot as
            // a door task with no door, and the rod is not something the run hands you.
            // --- The saga's own gear, and the only tasks in the pool that can ask for a named item.
            //
            // RequiresItem is what makes them fair: a slot is only DEALT when the player carries the
            // thing, so nobody is handed "eight kills with a bow you have not made" and forced to pay
            // heat to reroll it. The same door the fishing tasks use.
            //
            // StatDelta rather than PlayerState, which is the part worth getting right. A PlayerState
            // measure is absolute, so a task dealt after fifty bow kills would complete the instant it
            // appeared. StatDelta snapshots the counter when the slot is dealt and counts up from
            // there - "eight MORE", which is what the task says.
            new ChallengeDefinition { Id = "c-bowkill", Tier = 1, Kind = ChallengeKind.StatDelta, Param = SagaNames.BowKillsStat,
                                      Target = 6, HeatReward = 2, RequiresItem = SagaItems.ThorsBowPrefab + "|" + SagaItems.LastLightPrefab,
                                      Display = "Thunder at range (6 kills)" },
            new ChallengeDefinition { Id = "c-bowkill2", Tier = 2, Kind = ChallengeKind.StatDelta, Param = SagaNames.BowKillsStat,
                                      Target = 15, HeatReward = 3, RequiresItem = SagaItems.ThorsBowPrefab + "|" + SagaItems.LastLightPrefab,
                                      Display = "The storm hunts with you (15 kills)" },
            new ChallengeDefinition { Id = "c-stormward", Tier = 1, Kind = ChallengeKind.StatDelta, Param = SagaNames.StormAnswersStat,
                                      Target = 4, HeatReward = 2, RequiresItem = SagaItems.StormwardPrefab + "|" + SagaItems.IronboundPrefab,
                                      Display = "Give it back (4 discharges)" },
            new ChallengeDefinition { Id = "c-stormward2", Tier = 2, Kind = ChallengeKind.StatDelta, Param = SagaNames.StormAnswersStat,
                                      Target = 10, HeatReward = 3, RequiresItem = SagaItems.StormwardPrefab + "|" + SagaItems.IronboundPrefab,
                                      Display = "Stand in it (10 discharges)" },

            new ChallengeDefinition { Id = "c-fishhaul", Tier = 1, Kind = ChallengeKind.PlayerState, Param = "FishHeld",       Target = 8, HeatReward = 2, RequiresItem = "FishingRod", Display = "A day at the water (8 fish)" },
            new ChallengeDefinition { Id = "c-fishcook", Tier = 1, Kind = ChallengeKind.PlayerState, Param = "CookedFishHeld", Target = 3, HeatReward = 2, RequiresItem = "FishingRod", Display = "Fish supper (3 cooked)",
                Hint = "Craft Raw fish from your catch in the crafting tab first, then cook it on the station." },
            new ChallengeDefinition { Id = "c-food",      Tier = 0, Kind = ChallengeKind.CollectFood, Param = "", Target = 10, HeatReward = 1, Display = "Hold 10 food items" },
            new ChallengeDefinition { Id = "naked-5",     Tier = 0, Kind = ChallengeKind.NoArmorMinutes, Param = "", Target = 3, HeatReward = 3, Display = "Wear no armor for 3 minutes" },

            // Stat-delta quests: small, fast, and measured from the value the stat held when the
            // slot was dealt (see SyncStatDeltaBaselines). Param is a PlayerStatType member NAME —
            // every one below was checked against the enum in assembly_valheim's IL, because a
            // typo here fails silently: Enum.TryParse just declines and the challenge sits at 0.
            //
            // The UNITS matter as much as the names, and three of these were wrong before the IL
            // was read properly. What Player.UpdateStats and the destructibles actually do:
            //
            //  - Tree         one per tree FELLED (incremented beside ZNetView.Destroy).
            //                 TreeChops, which this used to use, is one per axe SWING — "chop 15
            //                 trees" was really "hit something with an axe 15 times", clearable
            //                 on a single trunk.
            //  - MineHits     one per successful mining swing. Deliberately not Mines, which the
            //                 IL shows only fires when a whole MineRock/MineRock5 deposit is
            //                 finished off — 25 finished deposits is an expedition, not a tempo
            //                 quest.
            //  - DistanceRun  actual metres, and only while on the ground. So a metre target is
            //                 honest here.
            //  - DistanceSail a flat +1 per UpdateStats tick while on a ship, regardless of speed
            //                 or distance. The tick is 0.5s, so this counts half-seconds, not
            //                 metres: 360 is three minutes at sea, and the old "Sail 600m" was
            //                 really five minutes mislabelled.
            new ChallengeDefinition { Id = "s-chop",   Tier = 0, Kind = ChallengeKind.StatDelta, Param = "Tree",             Target = 3,   HeatReward = 1, Display = "Fell 3 trees" },
            new ChallengeDefinition { Id = "s-jump",   Tier = 0, Kind = ChallengeKind.StatDelta, Param = "Jumps",            Target = 15,  HeatReward = 1, Display = "Jump 15 times" },
            new ChallengeDefinition { Id = "s-pickup", Tier = 0, Kind = ChallengeKind.StatDelta, Param = "ItemsPickedUp",    Target = 20,  HeatReward = 1, Display = "Pick up 20 items" },
            // More, smaller quests: the pool turning over faster is what makes a run feel
            // like momentum rather than a checklist (owner feedback, alpha7 play-test).
            new ChallengeDefinition { Id = "s-craft2",  Tier = 0, Kind = ChallengeKind.StatDelta, Param = "CraftsOrUpgrades", Target = 3,  HeatReward = 1, Display = "Craft or upgrade 3 things" },
            new ChallengeDefinition { Id = "s-chop2",   Tier = 0, Kind = ChallengeKind.StatDelta, Param = "Tree",             Target = 6,  HeatReward = 1, Display = "Fell 6 trees" },
            new ChallengeDefinition { Id = "s-pickup2", Tier = 0, Kind = ChallengeKind.StatDelta, Param = "ItemsPickedUp",    Target = 40, HeatReward = 1, Display = "Pick up 40 items" },
            new ChallengeDefinition { Id = "s-jump2",   Tier = 0, Kind = ChallengeKind.StatDelta, Param = "Jumps",            Target = 30, HeatReward = 1, Display = "Jump 30 times" },
            new ChallengeDefinition { Id = "s-run2",    Tier = 1, Kind = ChallengeKind.StatDelta, Param = "DistanceRun",      Target = 900, HeatReward = 2, Display = "Run 900m" },
            // Tier 2, not 1: MaxTier is defeatedBosses + 1, so a Tier-1 task is drawable from the
            // first minute of a run. Mining needs a pickaxe and the first pickaxe is Eikthyr's
            // antler, so anything below Tier 2 asks for a tool the player cannot have yet.
            new ChallengeDefinition { Id = "s-mine2",   Tier = 2, Kind = ChallengeKind.StatDelta, Param = "MineHits",         Target = 70, HeatReward = 2, Display = "Land 70 mining hits" },
            new ChallengeDefinition { Id = "s-kills",   Tier = 1, Kind = ChallengeKind.StatDelta, Param = "EnemyKills",       Target = 8,  HeatReward = 2, Display = "Kill 8 creatures — anything" },
            new ChallengeDefinition { Id = "s-kills2",  Tier = 2, Kind = ChallengeKind.StatDelta, Param = "EnemyKills",       Target = 15, HeatReward = 3, Display = "Kill 15 creatures — anything" },
            new ChallengeDefinition { Id = "s-food",    Tier = 1, Kind = ChallengeKind.PlayerEvent, Param = "MealEaten",       Target = 3,  HeatReward = 1, Display = "Eat 3 meals" },
            new ChallengeDefinition { Id = "s-sleep",   Tier = 0, Kind = ChallengeKind.StatDelta, Param = "Sleep",            Target = 1,  HeatReward = 1, Display = "Sleep through a night" },
            new ChallengeDefinition { Id = "s-run",    Tier = 0, Kind = ChallengeKind.StatDelta, Param = "DistanceRun",      Target = 400, HeatReward = 1, Display = "Run 400m" },
            new ChallengeDefinition { Id = "s-mine",   Tier = 2, Kind = ChallengeKind.StatDelta, Param = "MineHits",         Target = 35,  HeatReward = 2, Display = "Land 35 mining hits" },
            new ChallengeDefinition { Id = "s-craft",  Tier = 1, Kind = ChallengeKind.StatDelta, Param = "CraftsOrUpgrades", Target = 5,   HeatReward = 1, Display = "Craft or upgrade 5 times" },
            // Gated on owning a door rather than on tier: DoorsOpened cannot move without one, and
            // before alpha26 this was drawable from the first minute of a run, when the player has
            // no hammer, let alone a door.
            new ChallengeDefinition { Id = "s-doors",  Tier = 1, Kind = ChallengeKind.StatDelta, Param = "DoorsOpened",      Target = 8,  HeatReward = 1, RequiresBuilt = "Door", Display = "Open 8 doors" },
            // --- Boats: pool only, and gated twice. ---
            //
            // A boat quest is only ever sensible on a world where water is in the way, and nothing
            // knows that in advance. So these are never chain steps (the chain is linear and would
            // hard-stall) and they are gated on evidence rather than guesswork: Biomes = Ocean means
            // "this run has been on open water", RequiresBuilt = "Ship" means "this run owns a boat".
            // A landlocked run satisfies neither and is never dealt one.
            //
            // The Ocean gate is conservative on purpose. Valheim assigns Ocean to deep water, so
            // paddling off a beach usually still reads as the shore's own biome — the gate really
            // fires for players genuinely out on open water. Never offering is the right way to be
            // wrong here.
            // There was an "s-boat" (BuildPiece/Ship) here. It is gone for the same reason
            // sw-karve went: Act II's bf-raft claims the Ship category and _builtSeen latches for
            // the whole run, so by the time a run is out on open water enough to be OFFERED an
            // ocean challenge it necessarily owns a boat — and this one completed on the tick it
            // was dealt, for two heat, every time.
            //
            // Nothing is lost. The two sail challenges below already carry the "this run owns a
            // boat" meaning properly, as a RequiresBuilt GATE rather than as an objective, and
            // they ask for something a boat-owner still has to go and do.
            new ChallengeDefinition { Id = "s-sail",   Tier = 2, Kind = ChallengeKind.StatDelta, Param = "DistanceSail",     Target = 180, Biomes = (int)Heightmap.Biome.Ocean, RequiresBuilt = "Ship", HeatReward = 2, Display = "Sail for 90 seconds" },
            new ChallengeDefinition { Id = "s-sail2",  Tier = 2, Kind = ChallengeKind.StatDelta, Param = "DistanceSail",     Target = 420, Biomes = (int)Heightmap.Biome.Ocean, RequiresBuilt = "Ship", HeatReward = 3, Display = "Sail for 3 minutes" },

            // --- Composite (multi-objective) quests — alpha8. ---
            // Each is a small checklist ("kill 1 boar, gather some food, ...") rather than a
            // single target; see ChallengeDefinition.Subs. Every sub below is KillPrefab,
            // CollectItem, or CollectFood — StatDelta subs are off-limits (see the doc comment on
            // Subs: one Baseline per slot, not one per sub).
            //
            // $item_raspberries could not be checked (see the comment on k-neck etc. above — item
            // tokens are asset data, invisible to the compiled assembly) and the existing pool's
            // own $item_ tokens ($item_wood/$item_stone) are likewise unverifiable that way, so
            // rather than gamble on a token that fails SILENTLY (dead sub forever), First Blood
            // uses CollectFood instead, exactly as the brief allows. Grave Robbing's coins sub is
            // dropped for the same reason, leaving it a single-sub composite. The "Brute" variant
            // of Greydwarf is "Greydwarf_Elite", not "GreydwarfBrute" — corrected here against
            // Forest Sweep's brief.
            new ChallengeDefinition
            {
                Id = "cq-first-blood", Tier = 0, Target = 1, HeatReward = 2, Display = "First Blood",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Boar", Target = 1, Label = "Kill 1 Boar" },
                    new SubObjective { Kind = ChallengeKind.CollectFood, Param = "", Target = 5, Label = "Gather 5 food" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-camp-life", Tier = 0, Target = 1, HeatReward = 3, Display = "Camp Life",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.CollectItem, Param = "$item_wood",  Target = 25, Label = "Hold 25 Wood" },
                    new SubObjective { Kind = ChallengeKind.CollectItem, Param = "$item_stone", Target = 10, Label = "Hold 10 Stone" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab,  Param = "Greyling",     Target = 2,  Label = "Kill 2 Greylings" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-forest-sweep", Tier = 1, Target = 1, HeatReward = 3, Display = "Forest Sweep",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greydwarf",       Target = 4, Label = "Kill 4 Greydwarves" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greydwarf_Elite",  Target = 1, Label = "Kill 1 Greydwarf Brute" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-grave-robbing", Tier = 1, Target = 1, HeatReward = 2, Display = "Grave Robbing",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Skeleton", Target = 4, Label = "Kill 4 Skeletons" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-swamp-errand", Tier = 2, Target = 1, HeatReward = 4, Display = "Swamp Errand",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Draugr", Target = 3, Label = "Kill 3 Draugr" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Leech",  Target = 2, Label = "Kill 2 Leeches" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-mountain-patrol", Tier = 3, Target = 1, HeatReward = 4, Display = "Mountain Patrol",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Wolf",    Target = 3, Label = "Kill 3 Wolves" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Fenring", Target = 1, Label = "Kill 1 Fenring" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-plains-contract", Tier = 4, Target = 1, HeatReward = 3, Display = "Plains Contract",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Goblin", Target = 5, Label = "Kill 5 Goblins" },
                }
            },

            // --- alpha27: more simultaneous quests, and cooking. ---
            //
            // Every name below is now checked at run start by ValidateAssetNames, which is what
            // makes the cooked-food tokens usable at all: before it, a wrong $item_ token was a
            // sub that stayed dead all run with nothing to tell you why. If one of these is wrong
            // it says so in the log on the first run, and it is a one-line fix.
            //
            // The build subs are new too — BuildPiece became a legal composite sub in alpha27
            // (absolute quantity, no per-sub baseline, which is the rule composites actually need).
            new ChallengeDefinition
            {
                Id = "cq-hearth", Tier = 0, Target = 1, HeatReward = 3, Display = "Hearth and Home",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.BuildPiece, Param = "Cooking", Target = 1, Label = "Build a cooking station" },
                    new SubObjective { Kind = ChallengeKind.BuildPiece, Param = "Chest",   Target = 1, Label = "Build a chest" },
                    new SubObjective { Kind = ChallengeKind.CollectFood, Param = "",       Target = 8, Label = "Hold 8 food" },
                }
            },
            new ChallengeDefinition
            {
                // The name-free cooking quest: no asset names at all, so it works whatever the
                // tokens turn out to be. Gated on owning a rack, so it is never dealt to someone
                // who cannot start it. Its weakness is honest — CollectFood counts raspberries, so
                // a determined forager can finish it without cooking. That is the price of not
                // naming anything, and cq-larder below is the version that does name things.
                Id = "cq-provisions", Tier = 0, Target = 1, HeatReward = 2, Display = "Provisions",
                RequiresBuilt = "Cooking",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.CollectFood, Param = "", Target = 12, Label = "Hold 12 food" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Boar", Target = 3, Label = "Kill 3 Boar" },
                }
            },
            new ChallengeDefinition
            {
                // The named one: actually requires COOKED meat, which CollectFood cannot express.
                Id = "cq-larder", Tier = 0, Target = 1, HeatReward = 3, Display = "Fill the Larder",
                RequiresBuilt = "Cooking",
                Subs = new List<SubObjective>
                {
                    // Cooked boar or deer, Act I's two meats. It asked for "$item_cookedmeat" until 2026-10-06, which
                    // is no item's name, so the step could never finish; the self-check's "Quest items can be got"
                    // line found it on its second reading.
                    new SubObjective { Kind = ChallengeKind.CollectItem, Param = "$item_boar_meat_cooked|$item_deer_meat_cooked", Target = 5, Label = "Cook 5 meat" },
                    new SubObjective { Kind = ChallengeKind.CollectItem, Param = "$item_wood",       Target = 20, Label = "Hold 20 wood" },
                }
            },
            new ChallengeDefinition
            {
                // Simultaneous kills across two species — the shape cq-forest-sweep already had,
                // which the pool simply did not have enough of.
                Id = "cq-meadow-cull", Tier = 0, Target = 1, HeatReward = 3, Display = "Meadow Cull",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Boar",     Target = 3, Label = "Kill 3 Boar" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Deer",     Target = 2, Label = "Kill 2 Deer" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greyling", Target = 4, Label = "Kill 4 Greylings" },
                }
            },
            new ChallengeDefinition
            {
                Id = "cq-night-watch", Tier = 1, Target = 1, HeatReward = 4, Display = "Night Watch",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greyling",  Target = 5, Label = "Kill 5 Greylings" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greydwarf", Target = 3, Label = "Kill 3 Greydwarves" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Neck",      Target = 3, Label = "Kill 3 Necks" },
                }
            },
        };

        // --- The saga: one act per boss ---

        /// <summary>
        /// The acts, in order, aligned one-to-one with <see cref="Bosses"/>. Which one is
        /// current is derived from the world's defeated-boss count — see
        /// <see cref="CurrentActIndex"/> — so this table is pure content.
        ///
        /// Acts I and II are written out in full. III to V are deliberately SHORT: three or four
        /// steps each, enough that no act is ever the dead end Act I used to be, and no more than
        /// that until someone has played that far and can say what belongs there. Thin is honest;
        /// absent is a bug.
        ///
        /// Every chain ends with its own boss, which is what makes "the chain ran out" and "the act
        /// is over" the same event.
        /// </summary>
        internal static List<ActDefinition> Acts() => new List<ActDefinition>
        {
            new ActDefinition
            {
                // Titles name the STORY, never the biome and never the boss. "The Meadows" told
                // a player where they were, which they could already see, and the act table is the
                // one place the saga gets to say what an act is ABOUT before it happens.
                //
                // They also run as one arc, and the arc is LIGHT: I asks who is taking it, II
                // answers where it goes, and the finale bookends the theft the saga opens with.
                //
                // The saga is SEVEN acts — the five mainland bosses plus the Queen and Fader.
                // Five are built; VI–VIII are thin stand-ins. VIII has the game's real names since
                // 2026-10-06, but its story waits until 1.0's Deep North has been played.
                // V was called "The Last Harvest" while five was the whole
                // story and read as a finale; it is a middle, so it takes the Plains' own image
                // instead. See the act plans spec.
                Id = "act1", Numeral = "I", Title = "The Stolen Light",
                Epigraph = "Something is taking the light from the meadows. Take it back.",
                RavenLine = "He is counting, you know. Every antler that falls, he counts. " +
                            "Start where the herd is thinnest.",
                Chapter =
                    "You came ashore alive, which nothing in this world had managed in an age, and " +
                    "the dark noticed you before anything else did. So you built: an axe, a fire, a " +
                    "bed you called yours. Every night the meadows whispered over it, counting. " +
                    "Then a raven landed and told you why you had been sent, and it was not for the " +
                    "antlered one.",
                ChapterClose =
                    "Eikthyr came down onto stones his own herd had paid for, and went out. You " +
                    "walked away carrying light this world had already lost once - the first of it " +
                    "ever to come back. The forest went on being hungry. Nobody had yet asked where " +
                    "it had been carrying everything it took.",
                BossDefeatKey = "defeated_eikthyr", Tracks = Split(MainQuestChain()),
            },
            new ActDefinition
            {
                Id = "act2", Numeral = "II", Title = "Where the Light Goes",
                Epigraph = "The forest has been fed for years. Meet what did the feeding.",
                RavenLine = "The little ones carry it somewhere. Nobody has ever followed them home. " +
                            "Odin would like that corrected.",
                Chapter =
                    "You went after the little ones instead of waiting for them. They had been " +
                    "carrying the meadows away for years, down under the roots to something that " +
                    "had never once come up to collect in person, and nothing had ever followed " +
                    "them home.",
                ChapterClose =
                    "The Elder burned, and everything it had been fed went out with it. So that was " +
                    "where the light had gone: nowhere. Spent on keeping deadwood standing. The " +
                    "world was darker than the day you landed, and you had helped.",
                BossDefeatKey = "defeated_gdking", Tracks = Split(BlackForestChain()),
            },
            new ActDefinition
            {
                Id = "act3", Numeral = "III", Title = "Nothing Stays Buried",
                Epigraph = "What the marsh takes, it keeps.",
                RavenLine = "Men dug here before you, and iron is all they left. " +
                            "Take the iron. Leave the rest where it lies.",
                Chapter =
                    "The marsh had taken for longer than the forest and had never spent a thing. " +
                    "You waded in after what it was holding and found out what happens to the ones " +
                    "who stay: down there, nothing had rotted, and nothing had let go.",
                ChapterClose =
                    "Bonemass came apart in water it had stood in since before the herd. Nothing in " +
                    "the marsh had been carrying light anywhere. It had simply been kept - and that " +
                    "was the first hoard you had found that nobody was using.",
                BossDefeatKey = "defeated_bonemass", Tracks = Split(SwampChain()),
            },
            new ActDefinition
            {
                Id = "act4", Numeral = "IV", Title = "The White Silence",
                Epigraph = "Above the treeline, even light freezes.",
                RavenLine = "Nothing up here is hungry. That is worse. " +
                            "Hunger at least wants something.",
                Chapter =
                    "Above the treeline nothing moved and nothing rotted and nothing was hungry. " +
                    "The cold had been holding what it took for so long that it had stopped " +
                    "behaving like a thief at all, and you climbed up to see what it had underneath.",
                ChapterClose =
                    "Moder fell out of her own sky and the mountain gave up what it had been " +
                    "keeping. It was still warm. Whatever is up there is not taking light to use " +
                    "it, and that was worse than any answer you had had so far.",
                BossDefeatKey = "defeated_dragon", Tracks = Split(MountainChain()),
            },
            new ActDefinition
            {
                Id = "act5", Numeral = "V", Title = "The Golden Ruin",
                Epigraph = "They harvested a god's herd before you. See how it ended.",
                RavenLine = "Look at the stones before you fight anything. " +
                            "Someone tried exactly what you are trying.",
                Chapter =
                    "Somebody had done all of this before you. The plains were built out of their " +
                    "leavings - their stones, their walls, their harvest - and the fuling had put " +
                    "their huts on top without ever asking what any of it had been for.",
                ChapterClose =
                    "Yagluth's hand closed on nothing and stayed shut. The first harvesters were " +
                    "dust in the fields they had cleared, and you were standing in their answer. It " +
                    "had not worked for them either.",
                BossDefeatKey = "defeated_goblinking", Tracks = Split(PlainsChain()),
            },
            new ActDefinition
            {
                // VI and VII were voiced on 2026-10-05 and are reached by default since Fader became the
                // final boss (2026-10-06). VIII, the Deep North, is the epilogue's stand-in, reached only
                // with runFinalBossKey moved past Fader.
                Id = "act6", Numeral = "VI", Title = "A Light to Carry",
                Epigraph = "The dvergr borrow light and give it back. Learn how.",
                RavenLine = "They keep it in lanterns. Borrowed, they say. " +
                            "Odin would like to know from whom.",
                Chapter =
                    "In the mist there were lamps, and the lamps were not stolen. The dvergr had " +
                    "worked out how to borrow light and hand it back, and had no intention of " +
                    "explaining it to something as new as you.",
                // Written 2026-10-05: the BOOK stopped after the Queen with nothing to close her act.
                ChapterClose =
                    "The Queen came apart in the dark under the mist, and the dvergr took their lanterns " +
                    "back down without a fight. Nobody in the tenth world had ever owned a light. The " +
                    "dvergr had simply been the only ones honest enough to say so - and you had been " +
                    "carrying yours that way since the meadows. But borrowed light still has to go " +
                    "somewhere in the end. Everything in the world had been running south to find out where.",
                BossDefeatKey = "defeated_queen", Tracks = Split(MistlandsChain()),
            },
            new ActDefinition
            {
                Id = "act7", Numeral = "VII", Title = "The Last Light",
                Epigraph = "Where light goes to end. Follow it in.",
                RavenLine = "Everything here has already burned once. " +
                            "Mind what you carry.",
                Chapter =
                    "Every thread you had pulled ran the same direction, and it ran here, where " +
                    "everything has already burned once. You followed it in.",
                // The saga's ending whenever Fader is the final boss (2026-10-05).
                ChapterClose =
                    "Fader went down in his own fire, and everything that had come south went with him. " +
                    "That was where the light had been going all along: here, to the end of it, the way " +
                    "light should. The meadows', the forest's, the marsh's, the mountain's - all of it " +
                    "had been on its way to burn out. Odin had sent you to find out where. You found out, " +
                    "and the last of yours you let go of yourself.",
                BossDefeatKey = "defeated_fader", Tracks = Split(AshlandsChain()),
            },
            new ActDefinition
            {
                // A placeholder from 2026-09-12 until 2026-10-06, when its boss, altar and key were
                // read out of the game's asset bundles (see Bosses). The STORY is still a stand-in:
                // the chapter, the two steps, and whether the Deep North is an eighth act at all or
                // the epilogue the 2026-09-20 decision asked for.
                Id = "act8", Numeral = "VIII", Title = "What the Cold Keeps",
                Epigraph = "Ice does not take light. It keeps it. Find out from whom.",
                RavenLine = "Nothing here has thawed in an age. " +
                            "Odin is curious what it was keeping warm.",
                Chapter =
                    "Nothing in the far north has thawed since before the herd, and the ice is not " +
                    "hungry and never was. It has only been keeping something. You went to find out " +
                    "who it was keeping it for.",
                BossDefeatKey = "defeated_frozenking_p3", Tracks = Split(DeepNorthChain()),
            },
        };

        public const string HuntTrackId = "hunt";
        public const string CraftTrackId = "craft";
        public const string HearthTrackId = "hearth";
        public const string ForgeTrackId = "forge";
        public const string MarshTrackId = "marsh";

        /// <summary>Act IV's third track (2026-10-05): Hildir's errand - optional heat, never a gate on Moder.</summary>
        public const string PeakTrackId = "peak";

        /// <summary>Act V's third track (2026-10-05): the windmill, Hildir's last chest, the feast at home.</summary>
        public const string SteadingTrackId = "steading";

        /// <summary>
        /// Every track a saga can have, in DISPLAY order, with the label each shows.
        ///
        /// A table rather than a hardcoded pair of buckets, because each act after the first is
        /// planned to have a third track of its own — forge, marsh, peak, steading. Adding one is
        /// now a row here plus a Track override on its steps.
        ///
        /// Order matters twice: hunt stays first so track 0 remains MainQuestSlot, and the rest
        /// keep a stable position so a row does not move under the player between acts.
        /// </summary>
        private static readonly (string id, string label)[] TrackTable =
        {
            (HuntTrackId,   "HUNT"),
            (CraftTrackId,  "CRAFT"),
            (HearthTrackId, "HEARTH"),
            (ForgeTrackId,  "FORGE"),
            (MarshTrackId,  "MARSH"),
            (PeakTrackId,   "PEAK"),
            (SteadingTrackId, "STEADING"),
        };

        /// <summary>
        /// Cuts an act's steps into the two tracks, along the seam the content already had: KILLS go
        /// to HUNT, everything else to CRAFT.
        ///
        /// Splitting rather than hand-writing two lists is deliberate. The acts are written as one
        /// ordered narrative and read better that way, the seam is a property of each step's Kind
        /// rather than an editorial decision, and a step added later lands on the right track without
        /// anyone having to remember to put it there.
        ///
        /// Relative order is preserved within each track, so each still reads as a progression.
        ///
        /// Note the consequence, visible rather than hidden: the later acts are kill-heavy, so their
        /// CRAFT tracks are short — Act IV's is two steps. That is what splitting existing content
        /// means, and with heat as a player-steered dial a short track simply offers less optional
        /// heat in that act rather than being a defect.
        /// </summary>
        internal static List<QuestTrack> Split(List<ChallengeDefinition> chain)
        {
            var steps = chain ?? new List<ChallengeDefinition>();

            // An explicit Track wins; otherwise Kind decides. See ChallengeDefinition.Track for why
            // the override exists — Kind is only a PROXY for track, and the discovery steps are the
            // case where the proxy is wrong.
            string TrackOf(ChallengeDefinition d) =>
                !string.IsNullOrEmpty(d.Track)
                    ? d.Track
                    : d.Kind == ChallengeKind.KillPrefab ? HuntTrackId : CraftTrackId;

            var tracks = TrackTable
                .Select(t => new QuestTrack
                {
                    Id = t.id, Label = t.label,
                    Chain = steps.Where(d => TrackOf(d) == t.id).ToList(),
                })
                .ToList();

            // A step naming a track the table does not have would vanish silently, which is the
            // failure mode this mode keeps paying for.
            var orphans = steps.Where(d => !TrackTable.Any(t => t.id == TrackOf(d))).ToList();
            if (orphans.Count > 0)
                Debug.LogError("[ICanShowYouTheWorld] Steps name a track that does not exist: " +
                               string.Join(", ", orphans.Select(d => $"{d.Id}->{TrackOf(d)}").ToArray()));

            return tracks.Where(t => t.Chain.Count > 0).ToList();
        }

        /// <summary>Every act's steps, for the name validator — Act V's names are worth checking in Act I.</summary>
        internal static IEnumerable<ChallengeDefinition> AllActChains() => Acts().SelectMany(a => a.AllSteps);

        /// <summary>
        /// Checks that every price a quest-giver asks for names an item the game actually has.
        /// </summary>
        /// <remarks>
        /// These are SHARED NAMES rather than prefab names, because that is what
        /// <c>Inventory.CountItems</c> compares - a localisation token like <c>$item_stone</c> for a
        /// vanilla item, and plain display text for one of the saga's own clones. Two conventions in
        /// one array, which is exactly how Thjalfi shipped asking for "Stone" and getting nothing: a
        /// pack with fifty stone in it counted as zero, and the only symptom was a quest-giver
        /// refusing payment for no stated reason.
        ///
        /// Impossible to catch by reading, easy to catch by asking. Every item in the ObjectDB knows
        /// its own shared name, so a token that matches none of them is a typo, and saying so at run
        /// start costs one pass over a list the game already holds.
        /// </remarks>
        private void ValidateQuestPrices()
        {
            try
            {
                var odb = ObjectDB.instance;
                if (odb?.m_items == null) return;

                var known = new HashSet<string>(
                    odb.m_items
                        .Where(go => go != null)
                        .Select(go => go.GetComponent<ItemDrop>())
                        .Where(d => d?.m_itemData?.m_shared != null)
                        .Select(d => d.m_itemData.m_shared.m_name));

                var prices = QuestPrices().ToList();
                _selfCheck?.AllOf("Quest prices", prices.Count,
                                  prices.Where(p => !known.Contains(p.token)).Select(p => $"{p.who}: '{p.token}'").ToList(),
                                  "refused however much the player carries");

                foreach (var (who, token, amount) in prices)
                {
                    if (known.Contains(token)) continue;

                    Debug.LogError($"[ICanShowYouTheWorld] {who} asks for {amount} x '{token}', and NO item " +
                                   "in the game has that shared name. They will refuse payment however " +
                                   "much the player is carrying. Shared names are localisation tokens " +
                                   "($item_stone) for vanilla items and plain display text for the saga's.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("validate-prices", ex);
            }
        }

        /// <summary>
        /// Checks every saga recipe's result, ingredients, station and way against the game, up
        /// front.
        /// </summary>
        /// <remarks>
        /// SagaRecipes.Register already refuses a bad name loudly, but only when the recipe
        /// UNLOCKS - an Act IV recipe's typo is found in Act IV, and a way's recipe's typo only by
        /// a run that took that way. This asks the same questions of all of them at run start.
        /// </remarks>
        private void ValidateSagaRecipes()
        {
            try
            {
                var scene = ZNetScene.instance;
                var problems = new List<string>();

                foreach (var def in SagaRecipes.All)
                {
                    if (ResolveItemPrefab(def.ResultPrefab)?.GetComponent<ItemDrop>() == null)
                        problems.Add($"'{def.Id}' makes '{def.ResultPrefab}', which is not an item");

                    foreach (var (prefab, _) in def.Resources ?? new (string, int)[0])
                        if (ResolveItemPrefab(prefab)?.GetComponent<ItemDrop>() == null)
                            problems.Add($"'{def.Id}' asks for '{prefab}', which is not an item");

                    if (scene != null && !string.IsNullOrEmpty(def.StationPrefab) &&
                        scene.GetPrefab(def.StationPrefab)?.GetComponent<CraftingStation>() == null)
                        problems.Add($"'{def.Id}' is made at '{def.StationPrefab}', which is no crafting station");

                    if (!string.IsNullOrEmpty(def.RequiresClass) && ClassLadder.Find(def.RequiresClass) == null)
                        problems.Add($"'{def.Id}' belongs to the way '{def.RequiresClass}', which is no way - it can never be made");
                }

                foreach (var p in problems)
                    Debug.LogError($"[ICanShowYouTheWorld] Saga recipe {p}.");
                _selfCheck?.AllOf("Saga recipes", SagaRecipes.All.Length, problems, "those recipes are never registered");
            }
            catch (Exception ex) { LogOnce("validate-saga-recipes", ex); }
        }

        /// <summary>
        /// Haldor asks for a troll's head, and whether that is a fair ask depends on a number the
        /// assembly cannot see: the trophy's drop chance on the Troll prefab. Logged at run start,
        /// like carry weights and the raid registry. Grep the log for "troll's trophy".
        /// </summary>
        private void LogTrollTrophyChance()
        {
            try
            {
                var troll = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab("Troll") : null;
                var drops = troll != null ? troll.GetComponent<CharacterDrop>() : null;
                var trophy = drops?.m_drops?.FirstOrDefault(d => d.m_prefab != null && d.m_prefab.name == HaldorVoice.TrophyPrefab);
                if (trophy == null)
                {
                    Debug.LogError($"[ICanShowYouTheWorld] The troll's trophy: no '{HaldorVoice.TrophyPrefab}' in Troll's drops - Haldor's ask may be unfinishable.");
                    _selfCheck?.Missing("Haldor's troll head", $"no '{HaldorVoice.TrophyPrefab}' in the Troll's drops - his ask may be unfinishable");
                }
                else
                {
                    Debug.Log($"[ICanShowYouTheWorld] The troll's trophy: chance {trophy.m_chance:0.##}, " +
                              $"{trophy.m_amountMin}-{trophy.m_amountMax} per kill.");
                    _selfCheck?.Ok("Haldor's troll head", $"{HaldorVoice.TrophyPrefab}, chance {trophy.m_chance:0.##} per kill");
                }
            }
            catch (Exception ex) { LogOnce("troll-trophy", ex); }
        }

        /// <summary>
        /// The location names the saga's speakers and steps GUESS - sunken crypts, traders' camps,
        /// caves - listed from the running game at run start, so the first run confirms or corrects
        /// them. Grep the log for "Location registry".
        /// </summary>
        private void LogLocationRegistry()
        {
            try
            {
                var zone = ZoneSystem.instance;
                if (zone?.m_locations == null) return;

                var keys = new[] { "Sunken", "BogWitch", "Vendor", "Hildir", "Cave", "Crypt", "Henge", "Stone", "Dvergr", "Mistlands" };
                var names = zone.m_locations
                    .Where(l => l != null && !string.IsNullOrEmpty(l.m_prefabName) &&
                                keys.Any(k => l.m_prefabName.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
                    .Select(l => l.m_prefabName + (l.m_enable ? "" : " (disabled)"))
                    .Distinct()
                    .OrderBy(n => n)
                    .ToArray();
                Debug.Log("[ICanShowYouTheWorld] Location registry: " + string.Join(", ", names));
            }
            catch (Exception ex) { LogOnce("location-registry", ex); }
        }

        /// <summary>The run-start self-check, filled by the validators and logged by <see cref="LogSelfCheck"/>.</summary>
        private SagaSelfCheck _selfCheck;

        /// <summary>
        /// Writes the self-check out as one block, every line tagged "Saga self-check" so one grep
        /// reads the lot. A warning when anything is MISSING, so it stands out in a scroll too.
        /// </summary>
        private void LogSelfCheck()
        {
            if (_selfCheck == null) return;
            try
            {
                string block = string.Join("\n", _selfCheck.Format(ModVersion.VERSION)
                    .Select(l => "[ICanShowYouTheWorld] " + l).ToArray());
                if (_selfCheck.Count(SelfCheckVerdict.Missing) > 0) Debug.LogWarning(block);
                else Debug.Log(block);
            }
            catch (Exception ex) { LogOnce("self-check", ex); }
        }

        /// <summary>
        /// The speakers' bodies and places, the three traders the saga speaks through, and Hildir's
        /// two chests - every one a name this assembly cannot see, and until now each was found out
        /// only when its act was reached.
        /// </summary>
        private void CheckSpeakersAndTraders()
        {
            if (_selfCheck == null) return;
            try
            {
                var scene = ZNetScene.instance;
                if (scene == null)
                {
                    _selfCheck.Fallback("Speakers and traders", "the scene was not ready - not checked this run");
                    return;
                }

                Func<string, bool> isBody = n => scene.GetPrefab(n)?.GetComponent<Character>() != null;
                const string unmade = "cannot be made, and their steps stall";

                // Act I's three predate SagaSpeaker and always wear the Ghost.
                foreach (var (who, body) in new[] { (HuntersShade.Name, HuntersShade.Prefab), (Thjalfi.Name, Thjalfi.Prefab), (Thane.Name, Thane.Prefab) })
                    _selfCheck.Pick(who + "'s body", new[] { body }, isBody, unmade, stalls: true);

                var speakers = new SagaSpeaker[]
                {
                    _keeper ?? new BarrowKeeper(_rng), _drowned ?? new DrownedOne(_rng), _frozenOne ?? new FrozenOne(_rng),
                    _harvester ?? new Harvester(_rng), _lantern ?? new LanternKeeper(_rng), _charred ?? new CharredOne(_rng),
                };
                foreach (var speaker in speakers)
                    _selfCheck.Pick(speaker.Name + "'s body", speaker.BodyCandidates, isBody, unmade, stalls: true);

                var places = KnownLocationNames();
                if (places.Count == 0)
                {
                    _selfCheck.Fallback("Speakers' places", "the game's location table was empty - not checked this run");
                }
                else
                {
                    Func<string, bool> isPlace = places.Contains;
                    _selfCheck.Pick(BarrowKeeper.KeeperName + "'s chamber", new[] { BarrowKeeper.ChamberLocation }, isPlace,
                                    "he never stands, and Act II's keeper steps stall", stalls: true);
                    _selfCheck.Pick(DrownedOne.DrownedName + "'s crypt", new[] { DrownedOne.CryptLocation }, isPlace,
                                    "he never stands, and Act III's drowned steps stall", stalls: true);
                    _selfCheck.AnyOf(Harvester.HarvesterName + "'s stone ring", Harvester.RingLocations, isPlace,
                                     "he stands on plains ground near the player instead", stalls: false);
                    _selfCheck.AnyOf(LanternKeeper.KeeperName + "'s dvergr site", LanternKeeper.SiteLocations, isPlace,
                                     "he stands in the mist near the player instead", stalls: false);
                }

                var traders = scene.m_prefabs
                    .Where(p => p != null)
                    .Select(p => p.GetComponent<Trader>())
                    .Where(t => t != null)
                    .ToList();
                string known = string.Join(", ", traders.Select(t => $"{t.name} ({t.m_name})").ToArray());
                foreach (var voice in new[] { _haldor, _witch, _hildir })
                {
                    var trader = traders.FirstOrDefault(voice.Fits);
                    if (trader != null)
                        _selfCheck.Ok(voice.Label, $"speaks through '{trader.name}' ({trader.m_name})");
                    else
                        _selfCheck.Missing(voice.Label, $"no trader matches '{voice.MatchText}' (the game has: {known}) - " +
                                                        "their steps cannot be answered");
                }

                // Her chests, from her PREFAB's give list - the same entries PollHildir reads off her in
                // the world, so a wrong guess shows here in Act I rather than at her camp in Act IV.
                var hildir = traders.FirstOrDefault(_hildir.Fits);
                if (hildir != null)
                {
                    var gives = hildir.m_useItems != null ? hildir.m_useItems.ToList() : new List<Trader.TraderUseItem>();
                    string accepts = string.Join(", ", gives
                        .Where(u => u?.m_prefab != null)
                        .Select(u => $"{u.m_prefab.name} -> '{u.m_setsGlobalKey}'")
                        .ToArray());
                    foreach (var (what, chest) in new[]
                    {
                        ("Hildir's cavern chest (Act IV)", HildirVoice.CavernChest(gives)),
                        ("Hildir's tower chest (Act V)", HildirVoice.TowerChest(gives)),
                    })
                    {
                        if (chest != null) _selfCheck.Ok(what, $"'{chest.m_prefab.name}' sets '{chest.m_setsGlobalKey}'");
                        else _selfCheck.Missing(what, $"none of her gives is it (she accepts: {accepts}) - the step cannot complete");
                    }
                }
            }
            catch (Exception ex) { LogOnce("self-check-speakers", ex); }
        }

        /// <summary>
        /// Each act's god: the creature its boss step kills must set the very key the act waits for,
        /// and its altar must be a place the world has. Added when the Frozen King turned out to set
        /// one key in his first form and another in his last.
        /// </summary>
        private void CheckGods()
        {
            if (_selfCheck == null) return;
            try
            {
                var scene = ZNetScene.instance;
                if (scene == null)
                {
                    _selfCheck.Fallback("The gods", "the scene was not ready - not checked this run");
                    return;
                }

                foreach (var act in _acts)
                {
                    var boss = act.Tracks.FirstOrDefault(t => t.Id == HuntTrackId)?.Chain.LastOrDefault();
                    if (boss == null || boss.Kind != ChallengeKind.KillPrefab) continue; // ValidateActs says so
                    string sets = scene.GetPrefab(boss.Param)?.GetComponent<Character>()?.m_defeatSetGlobalKey;
                    _selfCheck.GodsKey(act.Label + "'s god", boss.Param, sets, act.BossDefeatKey);
                }

                var places = KnownLocationNames();
                if (places.Count == 0)
                    _selfCheck.Fallback("The gods' altars", "the game's location table was empty - not checked this run");
                else
                    _selfCheck.AllOf("The gods' altars", Bosses.Length,
                                     Bosses.Where(b => !places.Contains(b.locName)).Select(b => b.locName).ToList(),
                                     "never found or pinned: no Waystone, no god's wind, and an altar step stalls");
            }
            catch (Exception ex) { LogOnce("self-check-gods", ex); }
        }

        /// <summary>
        /// Every item the saga asks for must be something the game, or the saga itself, provides (2026-10-06).
        /// The first self-check ever read found Haldor asking for TrophyForestTroll: an item that exists, so the
        /// name check passed, and that no troll drops. See <see cref="ItemSources"/> for the decision and
        /// <see cref="ItemSourceScan"/> for what counts as a source.
        /// </summary>
        private void CheckItemsObtainable()
        {
            if (_selfCheck == null) return;
            try
            {
                var scene = ZNetScene.instance;
                var odb = ObjectDB.instance;
                if (scene == null || odb == null)
                {
                    _selfCheck.Fallback("Quest items can be got", "the game was not ready - not checked this run");
                    return;
                }

                // What the saga itself hands out counts too: its own items and every quest reward.
                var produced = ItemSourceScan.Produced(scene, odb);
                foreach (var def in SagaItems.All) produced.Add(def.PrefabName);
                foreach (var rewards in QuestRewards.Values)
                    foreach (var (prefab, _) in rewards) produced.Add(prefab);

                var asked = new List<AskedItem>();
                foreach (var def in AllChallengeDefinitions())
                {
                    foreach (var (param, _, label) in CollectClauses(def))
                        asked.Add(new AskedItem { Name = param, Who = $"\"{label}\"" });
                    if (!string.IsNullOrEmpty(def.RequiresItem))
                        asked.Add(new AskedItem { Name = def.RequiresItem, Who = $"\"{def.Display}\"" });
                }
                foreach (var (who, token, _) in QuestPrices()) asked.Add(new AskedItem { Name = token, Who = who });
                asked.Add(new AskedItem { Name = HaldorVoice.TrophyPrefab, Who = "Haldor" });
                asked.Add(new AskedItem { Name = "FlametalNew|Flametal", Who = "the charred one's pyre" });
                foreach (var recipe in SagaRecipes.All)
                    foreach (var (prefab, _) in recipe.Resources ?? new (string, int)[0])
                        asked.Add(new AskedItem { Name = prefab, Who = $"the {recipe.ResultPrefab} recipe" });
                foreach (var (result, bill, _) in SagaItems.AnvilCombines)
                    foreach (var (item, _) in bill)
                        asked.Add(new AskedItem { Name = item, Who = $"the Storm-Anvil's {result}" });

                // An ask names an item by its token ("$item_wood"), by its literal name (the saga's own
                // items carry one: "Thor’s bow"), or by its prefab. The first two are the same table, keyed
                // on m_shared.m_name; reading only "$" names there is how the second reading of this check
                // listed every saga item as lost (the Mac, 2026-10-06).
                var tokens = ItemSourceScan.TokenTable(odb);
                foreach (var def in SagaItems.All)
                    if (!string.IsNullOrEmpty(def.DisplayName) && !tokens.ContainsKey(def.DisplayName))
                        tokens[def.DisplayName] = new List<string> { def.PrefabName };
                IEnumerable<string> Resolve(string name) =>
                    tokens.TryGetValue(name, out var names) ? names
                    : name.StartsWith("$") ? new List<string>()
                    : new List<string> { name };

                var lost = ItemSources.Unobtainable(asked, produced, Resolve);
                int distinct = asked.Select(a => a.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct().Count();
                Debug.Log($"[ICanShowYouTheWorld] Item sources: {produced.Count} items the game or the saga provides; " +
                          $"{distinct} asked for, {lost.Count} that nothing provides.");
                _selfCheck.AllOf("Quest items can be got", distinct,
                                 lost.Select(l => $"{l.Name} (asked by {l.Who})").ToList(),
                                 "nothing in the game drops, crafts, sells or yields them, so those steps can never finish");
            }
            catch (Exception ex) { LogOnce("self-check-sources", ex); }
        }

        /// <summary>The six creatures sea danger can send (2026-10-08): a missing one becomes a Serpent.</summary>
        private void CheckSea()
        {
            if (_selfCheck == null) return;
            try
            {
                var scene = ZNetScene.instance;
                if (scene == null)
                {
                    _selfCheck.Fallback("Sea creatures", "the scene was not ready - not checked this run");
                    return;
                }
                var names = SeaDanger.All.Select(SeaDanger.PrefabOf).ToList();
                var missing = names.Where(n => scene.GetPrefab(n)?.GetComponent<Character>() == null).ToList();
                _selfCheck.AllOf("Sea creatures", names.Count, missing, "a Serpent comes instead; with no Serpent the sea stays calm");
                _selfCheck.Pick("The ward's spark", SeaWatch.SparkPrefabs, n => scene.GetPrefab(n) != null,
                                "the ward strikes unseen", stalls: false);
            }
            catch (Exception ex) { LogOnce("self-check-sea", ex); }
        }

        /// <summary>
        /// The ways' mod-defined status effects (2026-10-08): the Húskarl's Guard is a StatusEffect subclass the game has
        /// never heard of. Whether the engine can make one is proven here, once, instead of by a Húskarl who blocks and
        /// is not healed.
        /// </summary>
        private void CheckWayEffects()
        {
            if (_selfCheck == null) return;
            try
            {
                var probe = ScriptableObject.CreateInstance<GuardEffect>();
                if (probe != null)
                {
                    _selfCheck.Ok("Way effects", "a mod StatusEffect can be made");
                    UnityEngine.Object.Destroy(probe);
                }
                else
                    _selfCheck.Missing("Way effects", "Guard will not work");
            }
            catch (Exception ex)
            {
                _selfCheck.Missing("Way effects", "Guard will not work (" + ex.Message + ")");
                LogOnce("self-check-way-effects", ex);
            }
        }

        /// <summary>
        /// The Smiðr's Watch-post (2026-10-08): the ballista and the three bolts it is loaded with. The bolt names are
        /// guesses from the catalog (the crossbow's "bone, iron, blackmetal" are not ammunition a ballista takes), so a
        /// wrong one is a Smiðr whose watch-post stands down, found here rather than at the keypress.
        /// </summary>
        private void CheckWatchPost()
        {
            if (_selfCheck == null) return;
            try
            {
                var scene = ZNetScene.instance;
                if (scene == null)
                {
                    _selfCheck.Fallback("The Smiðr's watch-post", "the scene was not ready - not checked this run");
                    return;
                }
                var names = new[] { "piece_turret", "TurretBoltWood", "TurretBolt", "TurretBoltFlametal" };
                var missing = names.Where(n => scene.GetPrefab(n) == null).ToList();
                _selfCheck.AllOf("The Smiðr's watch-post", names.Length, missing, "the Watch-post stands down");
            }
            catch (Exception ex)
            {
                _selfCheck.Missing("The Smiðr's watch-post", "the Watch-post may stand down (" + ex.Message + ")");
                LogOnce("self-check-watchpost", ex);
            }
        }

        /// <summary>
        /// The key layout (2026-10-06): a layout name the config does not know falls back to the
        /// numpad, and a key name Unity cannot parse is an action with no key.
        /// </summary>
        private void CheckKeys()
        {
            if (_selfCheck == null) return;
            try
            {
                string asked = _cfg?.RunKeyLayout;
                var unparsed = BoonKeys.UseLayout(asked);
                if (!KeyLayout.IsKnown(asked))
                    _selfCheck.Fallback("Key layout", $"'{asked}' is not numpad or laptop - using the numpad");
                _selfCheck.AllOf($"Keys ({BoonKeys.Layout} layout)", KeyLayout.For(BoonKeys.Layout).Count, unparsed,
                                 "those actions have no key");
            }
            catch (Exception ex) { LogOnce("self-check-keys", ex); }
        }

        /// <summary>
        /// The saga's own items' looks (each cloned from a vanilla item, with a chain of fallbacks),
        /// the pyre's flametal and the harvester's plains foods.
        /// </summary>
        private void CheckSagaItems()
        {
            if (_selfCheck == null) return;
            try
            {
                if (ObjectDB.instance == null)
                {
                    _selfCheck.Fallback("Saga items", "the item database was not ready - not checked this run");
                    return;
                }

                Func<string, bool> isItem = n => ResolveItemPrefab(n)?.GetComponent<ItemDrop>() != null;

                foreach (var def in SagaItems.All)
                    _selfCheck.Pick(def.DisplayName + "'s look", SagaItems.Candidates(def).ToList(), isItem,
                                    "the item is never made", stalls: true);

                _selfCheck.Pick("Flametal for the charred one's pyre", new[] { "FlametalNew", "Flametal" }, isItem,
                                "the pyre cannot be paid, and Last Light is never forged", stalls: true);
                _selfCheck.AnyOf("Plains foods for the harvester", PlainsMeal.PlainsFoods, isItem,
                                 "no table counts as from the field, and his ask stalls", stalls: true);
                _selfCheck.Pick("The winds' icon (Moder's power)", new[] { SagaWinds.ModerPower },
                                n => ObjectDB.instance.GetStatusEffect(n.GetStableHashCode()) != null,
                                "the god's wind and the horn still blow, with no icon on the HUD", stalls: false);
            }
            catch (Exception ex) { LogOnce("self-check-items", ex); }
        }

        /// <summary>
        /// The reward page needs a tale for every act the myth tells. Logged at run start: an act the
        /// myth has not reached (the Deep North) is expected; any other missing title means a heading
        /// in docs/THE-SAGA.md no longer matches its act.
        /// </summary>
        private void CheckSagaMyth()
        {
            try
            {
                string myth = SagaReward.LoadMyth();
                if (string.IsNullOrEmpty(myth))
                {
                    Debug.LogWarning("[ICanShowYouTheWorld] Saga myth: NOT embedded - a won run will get no page.");
                    _selfCheck?.Missing("The saga's myth", "not embedded - a won run gets no page");
                    return;
                }
                var tale = SagaTale.Split(myth, _acts.Select(a => a.Title).ToList());
                Debug.Log("[ICanShowYouTheWorld] Saga myth: " + (tale.Missing.Count == 0
                    ? "a tale for every act."
                    : "no tale yet for " + string.Join(", ", tale.Missing.ToArray()) + "."));
                // An untold act is expected while the Deep North is a stand-in: its run gets the coda.
                if (tale.Missing.Count == 0) _selfCheck?.Ok("The saga's myth", "a tale for every act");
                else _selfCheck?.Fallback("The saga's myth", "no tale yet for " + string.Join(", ", tale.Missing.ToArray()) +
                                                             " - a run ending there gets the coda");
            }
            catch (Exception ex) { LogOnce("saga-myth", ex); }
        }

        /// <summary>Every price every quest-giver asks, flattened for validation.</summary>
        private static IEnumerable<(string who, string token, int amount)> QuestPrices()
        {
            foreach (var p in HuntersShade.Price) yield return (HuntersShade.Name, p.token, p.amount);
            foreach (var p in Thjalfi.Price) yield return (Thjalfi.Name, p.token, p.amount);
            foreach (var p in BarrowKeeper.Price) yield return (BarrowKeeper.KeeperName, p.token, p.amount);
            foreach (var p in BogWitchVoice.ReforgePrice) yield return ("The Bog Witch", p.token, p.amount);
            foreach (var p in FrozenOne.Price) yield return (FrozenOne.FrozenName, p.token, p.amount);
            // Either light pays the lantern-keeper; both must be real items.
            yield return (LanternKeeper.KeeperName, SagaItems.RescuedLightName, 1);
            yield return (LanternKeeper.KeeperName, LanternKeeper.WispToken, 1);
            // The helm sells fittings for gold.
            yield return ("The helm", CoinsToken, 1);
        }

        /// <summary>
        /// Events that keep a quest-giver STANDING, and which therefore must exist as a step.
        /// </summary>
        /// <remarks>
        /// Each of these is reported by the host and tested for by <see cref="StepPredicates"/> to
        /// decide whether somebody is wanted in the world. If no step in any act carries the param,
        /// the predicate can never be true, and the character is dismissed the moment the previous
        /// step completes - with nothing anywhere saying why.
        ///
        /// That is not hypothetical. Thjalfi shipped exactly like that for one build: reported,
        /// predicated, and belonging to no step, because his payment step measured a piece category
        /// instead. It reached the owner as "tjalfi disappeared once i found him and talked to him".
        /// </remarks>
        private static readonly string[] SpawnGatingEvents =
        {
            SagaNames.ShadeFound,
            SagaNames.ShadeDelivered,
            SagaNames.ThjalfiFound,
            SagaNames.ThjalfiPaid,
            SagaNames.ThaneFound,
            SagaNames.KeeperFound,
            SagaNames.KeeperPaid,
            SagaNames.HaldorTold,
            SagaNames.WitchMet,
            SagaNames.DrownedFound,
            SagaNames.FrozenWoken,
            SagaNames.FrozenPaid,
            SagaNames.HildirMet,
            SagaNames.HildirChest,
            SagaNames.HarvesterFound,
            SagaNames.HarvesterFed,
            SagaNames.HildirTowerChest,
            SagaNames.SteadingFeast,
            SagaNames.LanternFound,
            SagaNames.LightFreed,
            SagaNames.CharredFound,
        };

        /// <summary>
        /// Checks that every spawn-gating event is carried by some step. Logged, not thrown: a run
        /// that starts with a broken quest-giver is still worth more than one that will not start.
        /// </summary>
        private void ValidateSpawnEvents()
        {
            try
            {
                var used = new HashSet<string>(
                    AllActChains()
                        .Where(d => d != null && d.Kind == ChallengeKind.PlayerEvent && !string.IsNullOrEmpty(d.Param))
                        .Select(d => d.Param));

                foreach (var name in SpawnGatingEvents)
                {
                    if (used.Contains(name)) continue;

                    Debug.LogError($"[ICanShowYouTheWorld] Event '{name}' gates a quest-giver's presence but " +
                                   "NO step in any act carries it as a Param. Whoever it belongs to will " +
                                   "vanish as soon as the step before them completes.");
                }
            }
            catch (Exception ex)
            {
                LogOnce("validate-spawn-events", ex);
            }
        }

        // --- Act I: the Meadows → Eikthyr arc ---

        /// <summary>
        /// The ordered main quest. Unlike the random tasks it is never drawn, never rerolled and
        /// never tier-gated (see <see cref="ChallengeEngine.SetMainChain"/>), so it is the one
        /// thread a run can always follow — and it pays in ITEMS rather than heat and boons, which
        /// is the whole point of the separation: random tasks make you stronger in the abstract,
        /// the questline hands you the gear that opens the next step.
        ///
        /// Targets are deliberately tiny. The design brief is "no grinding": every step should be
        /// a few minutes of ordinary play, and the reward should skip the tedious part of what
        /// comes next (a bow instead of stalking deer barehanded, armor instead of a mining trip).
        ///
        /// Mechanics chosen for the same silent-failure reasons documented on the pool below:
        /// step 1 counts CRAFTS via a PlayerStatType (checked against the enum in the IL) rather
        /// than looking for an axe by its $item_ token, which is asset data this build cannot
        /// verify and which fails silently when wrong. The kill steps use prefab names, matched by
        /// the same Character death hook every kill task already uses; "Eikthyr" is the boss's
        /// prefab (its LOCATION is "Eikthyrnir", which is what the boss table above holds — the two
        /// are not the same string).
        /// </summary>
        internal static List<ChallengeDefinition> MainQuestChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                Id = "mq-axe", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "CraftsOrUpgrades",
                Target = 1, Display = "Craft an axe", RewardText = "Bow, arrows, wood — and the skill to use them",
            },
            new ChallengeDefinition
            {
                Id = "mq-hammer", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "CraftsOrUpgrades",
                Target = 1, Display = "Craft a hammer", RewardText = "Timber and stone for a roof",
            },
            new ChallengeDefinition
            {
                Id = "mq-bench", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "Builds",
                Target = 1, Display = "Build a workbench", RewardText = "A leather tunic",
                Hint = "Ten wood, and stand close to it while you craft.",
            },
            new ChallengeDefinition
            {
                // ONE list, counted together, rather than boar and then greylings.
                //
                // A track holds a single step at a time, so consecutive kill steps meant the
                // quarry you happened to meet did not count until the step before it was finished
                // — you could clear a camp of greylings while the questline was still asking for
                // boar and be credited with nothing (owner: "Going from one to the other might
                // mean we don't count certain kills. It seems a bit trite to go from one to the
                // other unless there's a clear story."). A composite counts every clause at once,
                // which is what a hunter's list has always been.
                //
                // Only the PLAIN kills merge. The spirit, the light race, the Herald, the Gatherer
                // and the boss stay steps of their own, because each of those is a scene with an
                // order to it — the clear story the merge is otherwise removing.
                Id = "mq-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Feed the camp, and keep it",
                RewardText = "Leather leggings, a helmet and a cape — and arrows",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Boar",     Target = 4, Label = "Hunt 4 Boar" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greyling", Target = 4, Label = "Kill 4 Greylings" },
                },
            },
            new ChallengeDefinition
            {
                // FIRST on the hearth track, ahead of the roof, and that ORDER is the point of
                // where this block sits in the file: within a track, source order is play order.
                // It arrived sixth and by then the foraging was long
                // done — ItemsPickedUp is measured from when the step APPEARS, so a late one
                // asks for fifty more berries at the point berries stopped being interesting
                // (owner: "it arrives a little late, so there's not much incentive").
                //
                // What it gathers is spent four steps later, on the proper meal: three different
                // foods at once is berries, mushrooms and something cooked, and the cooking
                // station arrives in between.
                // Twelve, not thirty, and the word is NEW on purpose (owner: "the forage step
                // doesn't always work, in meadows. Weird.").
                //
                // It always worked; it counts something other than what it said. Player.OnInventory
                // Changed increments ItemsPickedUp behind a per-item m_pickedUp flag that is set
                // once and never cleared, so the stat is "distinct item stacks I have ever held",
                // not "things I picked up". Berries gathered into a raspberry stack you already
                // own create no new ItemData and increment NOTHING. Read from this build's IL, not
                // remembered.
                //
                // That is why it looked intermittent: it ran while every bush was a first, then
                // stalled exactly when the player settled into gathering more of what they had —
                // which in the meadows is most of the foraging. Thirty distinct stacks is also far
                // more than a meadows start yields.
                //
                // Twelve is reachable from variety alone, which is what the step actually wants:
                // it feeds mq-meal, and three different foods is the lesson. Counting every berry
                // would need a pickup hook of our own, and is a bigger thing than this step needs.
                Id = "mq-forage", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.StatDelta,
                Param = "ItemsPickedUp", Target = 12, Display = "Forage the meadows (12 new finds)",
                RewardText = "Seeds and a full larder",
                Hint = "Twelve things you have not held yet — berries, mushrooms, flint, feathers, resin. More of the same does not count.",
            },
            new ChallengeDefinition
            {
                Id = "mq-shelter", MainQuest = true, Track = HearthTrackId,
                Kind = ChallengeKind.StatDelta, Param = "Builds",
                Target = 6, Display = "Raise a roof (6 pieces)", RewardText = "Timber and stone to finish it",
                Hint = "Roof pieces overhead — walls alone are not shelter.",
            },
            // The homestead steps (alpha26), all of them on the HEARTH track. Each one lands
            // immediately before the step that already, silently, required it: TimeInBase only
            // accrues while Player.IsSafeInHome, which needs real comfort — a roof AND a fire —
            // and Sleep needs a bed. Both of those prerequisites used to be invisible, so a player
            // who had not built a fire watched "Settle in" sit at zero with nothing telling them why.
            //
            // The explicit Track is why that ordering still holds. Routing by Kind put the roof,
            // the fire, the cooking station, the bed and the chest on CRAFT while "Settle in" and
            // "Sleep through the night" sat on HEARTH — so the prerequisite and the step needing it
            // were on DIFFERENT tracks, which is the same invisible-prerequisite bug back again by
            // another route, and the homestead work had visibly left the track named after it
            // (owner: "the build roof etc dont seem to be in the hearth track anymore"). A hearth
            // is a roof, a fire, a pot, a bed and a box; CRAFT keeps the tools and the weapons.
            //
            // They measure with ChallengeKind.BuildPiece, which asks the host whether the player
            // has built a piece carrying a given COMPILED component (Fireplace, Bed, Container) —
            // never a prefab name, which is asset data this build cannot verify and which fails
            // silently when wrong. See PieceCategories.
            new ChallengeDefinition
            {
                Id = "mq-fire", MainQuest = true, Track = HearthTrackId,
                Kind = ChallengeKind.BuildPiece, Param = "Fire",
                Target = 1, Display = "Build a fire", RewardText = "Hide for a bed, flint for arrowheads",
                Hint = "A campfire. Not under a wooden floor, or it burns.",
            },
            new ChallengeDefinition
            {
                // Straight after the fire, because that is what it goes on. Nothing in the chain
                // taught cooking before this, which left the single biggest lever on health and
                // stamina as something the player had to know about from outside the run.
                Id = "mq-cook", MainQuest = true, Track = HearthTrackId,
                Kind = ChallengeKind.BuildPiece, Param = "Cooking",
                Target = 1, Display = "Build a cooking station", RewardText = "Meat to cook on it",
                Hint = "A cooking station goes ON a fire, not beside it.",
            },
            new ChallengeDefinition
            {
                // Placed right after the cooking station, because that is the moment the player
                // CAN do it and the moment it is worth learning: three foods at once is roughly
                // triple the health of one, and most people eat a single thing and then wonder
                // why the Black Forest kills them.
                Id = "mq-meal", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState, Param = "FoodSlotsFilled",
                Target = 3, Display = "Sit down to a proper meal", RewardText = "A stocked larder",
                Hint = "Three different foods at once — cooked meat, berries, mushrooms.",
            },
            // Greyling, not Greydwarf: the greydwarf proper lives in the Black Forest, and every
            // step before Eikthyr should be doable without leaving the Meadows. Greylings are the
            // weaker meadows cousin, hence the higher count. It is now a clause of "mq-cull"
            // above rather than a step of its own.
            //
            // Build it, live in it, sleep in it. All three ride stats Valheim keeps itself, so
            // none of them can silently stall the chain the way a check against a named building
            // piece would: Builds counts every piece placed (Player.PlacePiece), TimeInBase
            // accrues half a second at a time and ONLY while Player.IsSafeInHome — which needs
            // real comfort, a roof and a fire, not just walls — and Sleep counts every night
            // slept through (Player.SetSleeping). Sleeping is the honest test of a home: it wants
            // a bed and nothing hostile at the door, and it puts the player at the boss in
            // daylight.
            new ChallengeDefinition
            {
                // Claiming, not just building — that is what makes a bed yours, and what "sleep
                // through the night" and Homeward both actually depend on. The step used to check
                // only that one had been placed (owner: "a quest to claim the bed").
                Id = "mq-bed", MainQuest = true, Track = HearthTrackId,
                Kind = ChallengeKind.PlayerState, Param = "SpawnPointSet",
                Target = 1, Display = "Build a bed and claim it", RewardText = "Timber and resin for the rest of the house",
                Hint = "Place it under a roof, then interact to claim it as your spawn.",
            },
            new ChallengeDefinition
            {
                // The thane (2026-09-27): the classes' door. Directly after the bed because his spot
                // is measured FROM the claimed bed, and because a way is worth most taken early.
                //
                // Completes on SPEAKING, not on choosing. Taking up a way is optional - "or take
                // none, and go" - and a step that waited on the choice would stall the HEARTH chain
                // behind a decision the player is allowed to refuse. The card is the reward; there is
                // no reward table entry and no RewardText on purpose.
                Id = "mq-thane", MainQuest = true, Track = HearthTrackId,
                Kind = ChallengeKind.PlayerEvent, Param = SagaNames.ThaneFound,
                Target = 1, Display = "Speak with the one at the graves",
                Hint = "By day, a walk from your bed. He counts the stones in daylight and is not there in the dark.",
                Opening = "Someone stands among stones a little way from your door. He was not there in the dark.",
            },
            new ChallengeDefinition
            {
                Id = "mq-home", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.StatDelta, Param = "TimeInBase",
                // What counts, read from Player.UpdateEnvStatusEffects in this build's IL: under a
                // roof, within a fire's warmth, AND inside a base (GetBaseValue >= 1 — a workbench
                // or bed nearby marks one). UpdateStats adds the elapsed seconds every 2.5 s while
                // all three hold, so the number climbs in steps and stops the moment one fails —
                // which reads as "ticks up slowly" when the player wanders in and out of the fire's
                // radius (owner, 2026-09-12).
                Target = 120, Display = "Settle in (2 min at home)", RewardText = "A shield by the door, and arrows",
                Hint = "Under a roof, in the fire\u2019s warmth, near your workbench or bed \u2014 all three at once. It only counts while all three hold, in steps of a few seconds.",
            },
            new ChallengeDefinition
            {
                Id = "mq-rest", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.StatDelta, Param = "Sleep",
                Target = 1, Display = "Sleep through the night", RewardText = "A hot meal, a fishing rod \u2014 and Tireless, for sleeping well",
                Hint = "A bed you have claimed, and nothing hostile nearby.",
            },
            new ChallengeDefinition
            {
                // The game's own measure of how much of a HOME a shelter is. Fire and bed are
                // already built by now, so this asks for the furniture: a chair, a table, a
                // banner, each adding one under a roof. Valheim never quests on comfort, so the
                // system usually goes unnoticed until someone reads a wiki.
                Id = "mq-comfort", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState, Param = "Comfort",
                Target = 5, Display = "Make it comfortable (comfort 5)",
                RewardText = "Hide and resin to furnish it",
                Hint = "A chair and a table, under the roof, near the fire. Rested lasts longer for each.",
            },
            new ChallengeDefinition
            {
                // Last of the homestead steps, and the only one nothing downstream depends on —
                // it sits here because somewhere to put the spoils is what you want BEFORE a hunt,
                // and its reward feeds the hunt directly.
                Id = "mq-chest", MainQuest = true, Track = HearthTrackId,
                Kind = ChallengeKind.BuildPiece, Param = "Chest",
                Target = 1, Display = "Build a chest", RewardText = "A full quiver before the hunt",
            },
            new ChallengeDefinition
            {
                // Late on the crafting track (the bow steps follow it), not beside the bench it upgrades. Sitting fourth it
                // arrived before the flint and deer hide it wants, so it read as a wall rather
                // than a step (owner: "it's too early"). The bench upgrades are what you build
                // once the house is finished and you are improving it, which is exactly here.
                //
                // The two the Meadows can actually build: a chopping block and a tanning rack.
                // Wood, flint and hide — no bronze, which is the check the trophy step failed
                // (owner: "we have two upgrades for the workbench, we should have those in HEARTH").
                Id = "mq-upgrade", MainQuest = true, Kind = ChallengeKind.BuildPiece,
                Param = "StationUpgrade", Target = 2, Display = "Upgrade the workbench (2)",
                RewardText = "Flint, hide and resin",
                Hint = "A chopping block and a tanning rack, both inside the bench's circle.",
            },
            // The act's ITEM quest (2026-09-12), the proof for one per act, in the owner's shape:
            // talk to someone, bring them what they ask, get a recipe, craft the thing at the
            // act's top station — the Meadows' is the workbench; the forge is Act II's.
            //
            // The someone is the hunter's shade (HuntersShade): the bible's ravens never help and
            // the Meadows have no living human, so the teacher is one who did not finish. It
            // stands near the bed after dark, and BOTH its steps are events its interact raises.
            new ChallengeDefinition
            {
                Id = "mq-shade-find", MainQuest = true, Kind = ChallengeKind.PlayerEvent, Param = SagaNames.ShadeFound,
                Target = 1, Display = "Find the hunter\u2019s shade",
                Hint = "After dark, near your bed. Nothing you seek walks in the light.",
                Opening = "Something waits near your bed at night. It was a hunter once.",
            },
            new ChallengeDefinition
            {
                // What it asks for is NOT the bow's makings (those are the recipe's cost, below)
                // but the quiver it never filled — flint and leather scraps, both Meadows finds.
                // The saga's bow recipe registers while this step is DONE (SagaRecipes, gated on
                // StepPredicates.StepDone), which is what "get a recipe" means mechanically.
                Id = SagaNames.ShadeBringStepId, MainQuest = true, Kind = ChallengeKind.PlayerEvent, Param = SagaNames.ShadeDelivered,
                Target = 1, Display = "Bring the shade what it lacked",
                RewardText = "The shade\u2019s recipe, and the one light it kept",
                Hint = "Ten flint and five leather scraps in your pack, then speak to it after dark.",
            },
            new ChallengeDefinition
            {
                // The Storm-Anvil, raised in Act I and used for the rest of the saga.
                //
                // Vanilla calls it the Obliterator and gates it behind a Thunder Stone from Haldor,
                // who lives in the Black Forest - unreachable here. The saga re-costs the piece to
                // Meadows materials plus ONE rescued light, which is both the price and the unlock:
                // Valheim shows a piece once all its materials are known, so the anvil appears in the
                // hammer the moment the shade hands over the light it kept.
                //
                // The light is the story. It is a machine that breaks light, and raising it costs one
                // - the act's own question asked with the player's hand on the lever rather than
                // narrated at them. It does not come back if you tear the altar down.
                //
                // BEFORE the shield on purpose: the shield can be combined here instead of tapped
                // together at a bench, and this is where the player meets the thing that will make
                // every lightning item after it.
                Id = "mq-thjalfi", MainQuest = true, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.ThjalfiFound, Target = 1,
                Display = "Find the one who waits",
                Hint = "On the shore, facing the water \u2014 and only while it rains. He does not " +
                       "keep the shade's hours and he will not come out in fair weather. The strip " +
                       "carries a bearing to him once the sky turns.",
                Opening = "When the rain comes there is someone standing at the water's edge. He has " +
                          "been there since before the herd, he is not one of the forest's, and he has " +
                          "a name.",
            },
            new ChallengeDefinition
            {
                // PAYING HIM is the step, not the piece appearing. It was a BuildPiece measure for
                // one build, on the reasoning that "a Storm-Anvil comes to exist" is the truer fact -
                // and that was wrong in a way that broke him: the thing keeping Thjalfi standing is
                // StepPredicates.ThjalfiPayment, which looks for a live step whose Param is
                // ThjalfiPaid. With the step measuring a piece category instead, no step in any chain
                // carried that param, the predicate was never true, and he was dismissed the instant
                // the Find step completed. Reported exactly so: "tjalfi disappeared once i found him
                // and talked to him and went to the next step to pay him."
                //
                // The lesson is worth more than the fix. An event that is REPORTED and PREDICATED but
                // never appears as a step's Param is silently dead wiring, and nothing said so: the
                // build cannot know, and the unit tests compile RunMode/*.cs only - the act chains
                // live in RunMode/Unity and are out of their reach. So the check went where it can
                // run instead; see ValidateSpawnEvents, called at every run start.
                Id = "mq-anvil", MainQuest = true, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.ThjalfiPaid, Target = 1,
                Display = "Pay Thjalfi, and stand back",
                RewardText = "Stone, coal, and a light back",
                Hint = "Twenty stone and ONE rescued light, carried to him in your pack \u2014 a chest at " +
                       "home is not your pack, and he is only there while it rains. The light does not " +
                       "come back. What he leaves takes exact sets of things and gives back what it " +
                       "knows, and burns everything it does not.",
                Opening = "He wants paying, and what he does with it is the only reason he is still here.",
            },
            new ChallengeDefinition
            {
                // Completed by HOLDING the bow, however it was made. The bow is the saga's own item
                // (SagaItems: the Finewood bow cloned, renamed, with lightning), so the match is on
                // its display name — CollectItem compares m_shared.m_name, and a cloned item's is
                // plain text rather than a "$" token. The amounts in the hint are repeated in
                // SagaRecipes and must agree.
                Id = "mq-bow", MainQuest = true, Kind = ChallengeKind.CollectItem, Param = SagaItems.ThorsBowName,
                Target = 1, Display = "Strike Thor\u2019s bow at the Storm-Anvil",
                RewardText = "A quiver of flint arrows",
                Hint = "At the Storm-Anvil, in the rain: 10 wood, 10 resin, 6 deer hide, 10 FLINT and 3 " +
                       "rescued lights, all in the box together, then pull the lever. The flint is the " +
                       "shade\u2019s own asking, and it is what keeps the anvil from mistaking this for the " +
                       "shield. No bench will strike it.",
                Opening = "The herd paid for this in hide, and the sky will pay the rest. Owe them a "
                          + "clean shot."
            },
            new ChallengeDefinition
            {
                // Act I's last craft, and the answer to the god at the end of it (owner: "another
                // craft quest before we take on this boss? A shield maybe. A very powerful shield").
                //
                // Thor's bow turns Eikthyr's storm outward; the Stormward turns it aside. A shield
                // with a NAMED thing to answer is a different object from a shield with a bigger
                // number, and lightning is what the god at the end of this act does.
                //
                // LAST on the craft track on purpose. Its recipe wants the Breaker's hide, and the
                // Breaker is losable - so this is the one step in the act that a missed deadline can
                // leave unfinished. That is allowed here and nowhere else: an unfinished craft track
                // when the boss falls is the cost of rushing, and nothing sits behind this to be
                // blocked by it. The hunt track, which ends at Eikthyr, is untouched either way.
                Id = "mq-shield", MainQuest = true, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.StormwardName, Target = 1,
                Display = "Bind the Stormward",
                RewardText = "Mead, and arrows enough for a god",
                // NO WORKBENCH. The bench recipe was deleted when both storm items moved to the
                // anvil, and this line kept sending the player to a station that would sit there not
                // offering anything - the same defect as the shade's "your bench knows the shape now",
                // found the same way: by the owner asking what the story was.
                Hint = "At the Storm-Anvil, in the rain: 20 wood, 20 resin, 10 troll hide, 10 deer " +
                       "hide and 3 rescued lights, all in the box together, then pull the lever. The " +
                       "hide is the Breaker\u2019s \u2014 if it moved on, so did the shield. No bench will bind " +
                       "it. Be EXACT: it burns whatever it does not recognise.",
                Opening = "The storm is his. Bind something that does not care.",
            },
            new ChallengeDefinition
            {
                // What the shield DOES, made into a step, because otherwise nobody finds out it does
                // anything. The Stormward stores blows and gives them back as lightning - and a
                // mechanic with no animation of its own, no tooltip line and no tutorial is a
                // mechanic a player can carry through a whole act without meeting. A quest is the
                // only place this saga has to teach a rule; the daylight deer kill exists for the
                // same reason.
                //
                // Three, not one: one could happen by accident and be mistaken for something else
                // going off. Three is the player noticing a pattern.
                Id = "mq-shield-answer", MainQuest = true, Kind = ChallengeKind.PlayerState,
                Param = SagaNames.StormwardAnswered, Target = 3,
                Display = "Let the Stormward answer (3)",
                RewardText = "Coal for the anvil, and mead",
                Hint = "Block twice inside five seconds and it gives the storm back \u2014 five metres, " +
                       "everything but you and yours. Stand IN a fight rather than backing out of one. " +
                       "Each storm costs the shield, so watch its wear and keep a bench at home.",
                Opening = "It keeps what it is hit with. Let something hit it twice, and stand still.",
            },
            new ChallengeDefinition
            {
                // LAST on the craft track, and that placement is the whole safety argument. It waits
                // on WEATHER, which no amount of play can hurry - so it must sit where nothing is
                // behind it, exactly as the losable troll does. If the storm never comes the track
                // ends unfinished, which this act already permits and which costs the hunt track
                // nothing.
                //
                // It is also the only step in Act I that asks the player to do nothing at all. The
                // vigil in the meadows asked them to be in the dark; this asks them to be under the
                // sky holding the answer to it. Both are the act saying: the world does this whether
                // you are ready or not.
                Id = "mq-storm-vigil", MainQuest = true, Kind = ChallengeKind.PlayerState,
                Param = SagaNames.StormVigil, Target = 1,
                Display = "Stand out in his weather",
                RewardText = "Amber, coal, and mead",
                Hint = "A thunderstorm, out from under any roof, with the Stormward on your arm. " +
                       "It comes when it comes \u2014 nothing you do brings it sooner.",
                Opening = "The sky does this on its own, and has since before you landed. " +
                          "Go and be under it holding what you made.",
            },
            new ChallengeDefinition
            {
                // The rod comes from the previous step's reward, because Haldor — the only
                // vanilla source — spawns in the Black Forest, and Act I is not supposed to need
                // that trip yet. See the Act I design spec.
                Id = "mq-fish", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState,
                Param = "FishHeld", Target = 1, Display = "Catch your first fish",
                RewardText = "A cauldron's worth of bait",
                Hint = "Equip the rod, hold to cast, hold right-click to reel — then WALK OVER and pick it up.",
            },
            new ChallengeDefinition
            {
                // Spaced away from "Cast a line" on purpose. The hearth is a linear chain, so
                // stacking every fishing step together would turn the homestead act into a
                // fishing act for ten minutes.
                Id = "mq-fish-varied", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState,
                // NOT species. This game ships exactly two catchable fish items — FishRaw and
                // FishAnglerRaw, the latter a Mistlands fish — so "3 species" could never be done
                // in the Meadows. Only the cooking recipes made it look possible. A haul is the
                // honest version of the same idea: keep at it rather than land one and leave.
                Param = "FishHeld", Target = 5, Display = "A good haul (5 fish)",
                RewardText = "Bait, and salt for the catch",
                Hint = "Deeper water bites more often. Keep the bait topped up.",
            },
            new ChallengeDefinition
            {
                // Husbandry belongs to the homestead, not to the forest. It lived in Act II with
                // the planting until the obvious was pointed out: boar are a MEADOWS animal, so
                // asking for one in the Black Forest either sends you back or completes itself on
                // arrival — neither of which is a quest.
                Id = "mq-tame", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.StatDelta, Param = "CreatureTamed",
                Target = 1, Display = "Tame a boar", RewardText = "Food enough to keep it, and a friend for it",
                Hint = "Pen it, drop food, and stay out of sight until it calms.",
            },
            new ChallengeDefinition
            {
                // Skill rather than count: fishing levels quickly at first, so this asks you to
                // actually spend an evening at the water rather than land three and leave. Measured
                // through the generic Skill: reading, so "Woodcutting 20" would work the same way.
                Id = "mq-fish-skill", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState,
                Param = "Skill:Fishing", Target = 10, Display = "Fishing skill 10",
                RewardText = "Bait, and a fisherman's supper",
                Hint = "Every fish landed raises it. Deeper water pays better.",
            },
            new ChallengeDefinition
            {
                // Self-calibrating, so it can never be unreachable: on a first saga any fish
                // completes it, and afterwards it asks for a genuinely better one. The quest and
                // the HOMESTEAD record are the same object — finishing this puts the star on the
                // panel in the same instant.
                Id = "mq-fish-best", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState,
                // Weight was the plan, and every fish in this game weighs 0.5 — so "heavier than
                // your best" would have completed on the first cast, forever. A full larder is a
                // homestead idea anyway, and it needs the cooking station the hearth already built.
                Param = "CookedFishHeld", Target = 5, Display = "A fisherman's larder (5 cooked)",
                RewardText = "A feast from the water",
                // A caught fish is a Perch, not meat, and the station will not take it (owner,
                // 2026-09-12: "Fish cant be cooked on cooking station"). The game turns a fish
                // into Raw fish in the crafting tab, with no station; THAT cooks.
                Hint = "A caught fish will not go on the station. Open the crafting tab and turn it into Raw fish (no station needed), then cook that.",
            },
            new ChallengeDefinition
            {
                // Last on the track by design: boar breed on their own schedule, and this is the
                // one homestead step that can take real time. The hunt track runs in parallel, so
                // a slow pen delays nothing on the way to Eikthyr.
                Id = "mq-pen", MainQuest = true, Track = HearthTrackId, Kind = ChallengeKind.PlayerState, Param = "TamedNearby",
                Target = 3, Display = "A pen of three", RewardText = "Feed enough for a herd",
                Hint = "Two tamed boar in a pen, fed and left alone, will raise a third.",
            },
            // ---- Before the light: the errand, the failed experiment, the vigil (2026-09-19) ----
            //
            // The hunt track used to run "kill 6 greylings" straight into "follow the pale light",
            // which meant everything the act is ABOUT — that nothing here makes its own light, that
            // the herd is the exception, that the forest is starving and counting — arrived as
            // whispers rather than as anything the player did. The bible says the act's one rule is
            // "taught before it is tested". These three beats are where it is taught.
            new ChallengeDefinition
            {
                // Odin's audit, in the chain rather than in the scenery. The ravens are the frame of
                // the whole saga and until now Hugin spoke only at act transitions, which is exactly
                // the moment the player is already being told something.
                Id = "mq-errand", MainQuest = true, Track = HuntTrackId,
                Kind = ChallengeKind.PlayerEvent, Param = SagaNames.RavenHeard, Target = 1,
                Display = "Hear the raven out",
                RewardText = "A raven\u2014s eye for the dark",
                Hint = "Hugin will find you. Stand still long enough to let him.",
                Opening = "A raven has been circling since you landed. It wants to say something.",
            },
            new ChallengeDefinition
            {
                // The quest whose content is that NOTHING HAPPENS. It is deliberately
                // anticlimactic: the player kills a deer expecting the thing the act keeps hinting
                // at, and gets a carcass. The rule is then theirs rather than ours.
                //
                // Measured on the synthetic day-kill name, so a night kill cannot satisfy it — which
                // would be the same lie the chase's daylight guard exists to prevent.
                Id = "mq-daylight", MainQuest = true, Track = HuntTrackId,
                Kind = ChallengeKind.KillPrefab, Param = DeerHerd.DayDeerKillName, Target = 1,
                Display = "Hunt a deer by daylight",
                RewardText = "Venison, and a question",
                Hint = "Any deer, while the sun is up. Watch what rises from it.",
                Opening = "The meadows are full of deer. Take one in the daylight and see what you get.",
            },
            new ChallengeDefinition
            {
                // The vigil. Three whispers, and the whispers only speak after dark — so this is a
                // night spent outside, which is the state the rest of the act lives in. It also gives
                // the whisper system a job: it was atmosphere with nothing depending on it.
                Id = "mq-watch", MainQuest = true, Track = HuntTrackId,
                Kind = ChallengeKind.PlayerEvent, Param = SagaNames.NightWatch, Target = 3,
                Display = "Keep a watch after dark",
                RewardText = "A torch, and eyes that have adjusted",
                Hint = "Stay out past sundown and listen. The meadows will tell you three times.",
                Opening = "Nothing you want walks in the light. Sit in the dark until you believe it.",
            },
            new ChallengeDefinition
            {
                // The act's opening mystery, before any deer. Something pale drifts at the edge of
                // the meadows and it knows where Eikthyr is — reaching it, not killing it, is the
                // point. The strip carries a rumour rather than a bearing: "far to the north-east"
                // and nothing more, because a number turns a chase into a walk.
                Id = "mq-spirit", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.PlayerState,
                Param = SpiritChase.FoundMeasure, Target = 1, Display = "Follow the pale light",
                RewardText = "A torch that will not go out, and arrows",
                Hint = "One light the forest never found. Walk into it.",
            },
            new ChallengeDefinition
            {
                // The act's centre. Killing the deer is the easy half: every one gives up a light
                // where it falls, the forest sends its children for it, and the light burns for
                // half a minute. Take it back or they do.
                //
                // Measured on lights TAKEN rather than deer killed, so the step is the race rather
                // than the kill — and lights only rise after dark, which keeps the whole hunt
                // nocturnal without a second rule to explain.
                Id = "mq-deer", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.PlayerEvent, Param = StolenLights.TakenEvent,
                Target = 5, Display = "Take back their light (5)",
                RewardText = "Deer trophies — Eikthyr's summons",
                Hint = "His trophies are the price of an audience \u2014 hunt after dark, and when a deer falls, RUN TO THE LIGHT before it fades. What you do with their lights is between you and the forest. Let it take eight and the trophies are lost.",
            },
            new ChallengeDefinition
            {
                // Act I's mini-boss, MOVED HERE from Act II on the owner's call: "I definitely think
                // we should move the troll to act 1." It is the right call. The fiction was always
                // Act I's — the one thing in this story that BREAKS light instead of carrying it —
                // and in the Black Forest the player meets it after a whole act of trolls being
                // ordinary. Here it arrives while a troll is still the largest thing they have seen.
                //
                // Placed after the race on purpose: the player has just spent a night watching the
                // forest CARRY lights away, and now something comes through that does not want them
                // at all.
                //
                // It is SPAWNED, because the Meadows have no trolls — see TheBreaker, which also
                // holds the faction trick that puts the greydwarves on your side for one fight.
                //
                // Still the saga's first LOSABLE step, which is why it was worth moving rather than
                // copying. Everything before it is a matter of when, never whether, and a questline
                // in which nothing can be missed has no tension in it, only length. Fifteen
                // run-minutes — frozen runs do not tick, and it survives a resume, so quitting is
                // not a way to buy more of it.
                Id = "mq-troll", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Troll",
                Target = 1, Display = "Put down the Breaker",
                RewardText = "Its hide, and the trophies it was carrying",
                TimeLimitSeconds = 900f,
                Hint = "Fifteen minutes, then it has moved on. It will take your house down with it \u2014 fight it away from anything you built, and let the forest do its share.",
                Opening = "The forest sent nothing for this one. It comes for the light itself, and it does not collect.",
            },
            new ChallengeDefinition
            {
                // Act I's climax before the boss, and the one deer that is an event rather than a
                // counter. Param is SYNTHETIC — the Herald is an ordinary Deer wearing a name, so
                // matching on "Deer" would let any deer finish this. The host reports this name only
                // when that specific creature dies, matched by ZDOID. See DeerHerd.
                Id = "mq-herald", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = DeerHerd.HeraldKillName,
                Target = 1, Display = "Hunt Eikthyr's Herald", RewardText = "A hunter's bow, and the last trophies",
                Hint = "The herd's guardian, and the last trophies you need. Its fall will be heard.",
            },
            new ChallengeDefinition
            {
                // The answer to "why are there always greydwarves". Everything they carried off
                // went somewhere, and when the Herald falls it stops waiting and comes for you.
                //
                // No bearing and no search: it spawns beside the player, which is the opposite of
                // the Herald on purpose — one act, two named creatures, one you must find and one
                // that finds you. It also cannot be placed somewhere unloaded, which is the bug
                // that made the Herald unfindable for two versions.
                Id = "mq-gatherer", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.KillPrefab,
                Param = TheGatherer.KillName, Target = 1, Display = "Kill the Gatherer",
                RewardText = "Every light it was holding, and the way to the altar",
                Hint = "It is fat on what the forest took. Kill it and every light it holds goes free. It will find you.",
            },
            new ChallengeDefinition
            {
                Id = "mq-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation,
                Param = "Eikthyrnir",
                Target = 1, Display = "Find Eikthyr's altar", RewardText = "Eikthyr's summoning stones await",
                Hint = "Two standing stones, ringed with runes. Hang the trophies his own herd paid for, and call him down.",
            },
            new ChallengeDefinition
            {
                Id = "mq-eikthyr", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Eikthyr",
                Target = 1, Display = "Defeat Eikthyr", RewardText = "Antler pickaxe",
            },
        };

        // --- Act II: the Black Forest → The Elder ---

        /// <summary>
        /// Written out in full, on the same terms as Act I: small steps, item rewards, and every
        /// measure something already proven. MineHits and CraftsOrUpgrades are PlayerStatTypes;
        /// Smelter is a compiled class, so the smelter step carries no more asset-name risk than the
        /// cooking station did.
        ///
        /// The boss step kills "gd_king". The boss TABLE holds "GDKing" — that is the LOCATION, and
        /// the two are different strings. Exactly the confusion the alpha27 validator now catches on
        /// first launch rather than after an unwinnable run.
        ///
        /// Ancient Seeds are HANDED OVER rather than farmed, for the same reason deer trophies are
        /// in Act I: the Elder's altar wants three, they drop from greydwarf shamans and brutes, and
        /// gating an act's finale on drop luck is the one thing this questline never does.
        /// </summary>
        internal static List<ChallengeDefinition> BlackForestChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                // Each act opens by collecting on the last one. The trophy sat in the inventory
                // unused for the whole saga because nothing ever asked for it, and a boss power
                // you never turned on is a reward you never received (owner: "there should be a
                // quest to deliver Eikthyr\u2019s trophy and activate its power").
                //
                // Measured on the stat the game keeps for setting that power, so it is the ACT of
                // claiming that counts, not carrying the trophy around.
                Id = "bf-power", MainQuest = true, Track = ForgeTrackId, Kind = ChallengeKind.StatDelta, Param = "SetGuardianPower",
                Target = 1, Display = "Claim Eikthyr\u2019s power",
                RewardText = "Provisions for the road", Hint = "His trophy on the sacrificial stones. Stag-like stride: press the power key and run.",
            },
            new ChallengeDefinition
            {
                // Every act opens on arrival. ReachBiome asks for the DESTINATION and says nothing
                // about how you got there — which is the only safe thing for a linear chain to ask,
                // since a boat step would stall on a world where the biome is walkable.
                Id = "bf-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "BlackForest",
                Target = 1, Display = "Reach the Black Forest", RewardText = "A torch, and arrows for the dark",
                Hint = "The Gatherer was only a hand. Everything it collected went this way, for years. Dark pines and rock \u2014 head away from the meadows.",
            },
            new ChallengeDefinition
            {
                // Eikthyr's antler pickaxe is what opens this act, so the act opens by using it.
                Id = "bf-copper", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "MineHits",
                Target = 40, Display = "Mine the Black Forest (40 hits)", RewardText = "Copper, tin, and coal to smelt it",
                Hint = "Copper needs Eikthyr's antler pickaxe. Look for mottled rock outcrops.",
            },
            new ChallengeDefinition
            {
                // Act II, not Act I: an item stand needs bronze nails, so in the Meadows this step
                // was IMPOSSIBLE — and because a track is a linear chain it stalled every hearth
                // step behind it. Fishing, foraging, taming and the pen were all unreachable for a
                // whole playthrough (owner: "I could not hang anything on my wall because the thing
                // you hang it on cant be crafted yet").
                //
                // On CRAFT rather than a new Act II hearth: an act with its own "hearth" would
                // collide with Act I's carried one and discard it. See ActDefinition.SeatingFor.
                Id = "bf-trophy", MainQuest = true, Track = ForgeTrackId, Kind = ChallengeKind.StatDelta, Param = "ItemStandUses",
                Target = 1, Display = "Hang a trophy", RewardText = "Wood and resin for the hall",
                Hint = "An item stand needs bronze nails. Mount it on a wall, then place a trophy.",
            },
            new ChallengeDefinition
            {
                // FIRST on the forge track, and it has to be something like this.
                //
                // The cart below used to be first, and its own comment said it "sits after the
                // smelter" — which was true of the source order and false of the track. A track is
                // its own linear chain, so bf-cart was the opening step of one of the two things
                // the player sees on arriving in Act II, while needing bronze nails that cannot
                // exist until bf-smelter completes on the OTHER track six steps away. Half the
                // act's visible objectives were a locked door.
                //
                // A raft is wood and resin at any shore, so the track now opens with something the
                // player can do on the day they arrive.
                //
                // The Elder's altar respects no coastline — the owner crossed an ocean to reach
                // his, with no step acknowledging the trip. A raft is cheap, buildable on any
                // shore, and completable even on a world where the altar is walkable, which is
                // the standard a mandatory step must meet (a boat quest on a dry route is dumb,
                // as was said when boats were first considered).
                Id = "bf-raft", MainQuest = true, Track = ForgeTrackId, Kind = ChallengeKind.BuildPiece,
                Param = "Ship", Target = 1, Display = "Raise a raft",
                RewardText = "Provisions for a crossing",
                Hint = "The Elder does not always wait on your shore. Wood and resin, at the water.",
            },
            new ChallengeDefinition
            {
                // A cart needs bronze nails, so it cannot be built before the smelter. It now
                // genuinely sits after it — second on this track rather than first, by which time
                // the other track has had time to deliver bronze. It is the first thing in the
                // saga that makes ORE a solvable problem rather than a series of trips.
                Id = "bf-cart", MainQuest = true, Track = ForgeTrackId, Kind = ChallengeKind.BuildPiece,
                Param = "Cart", Target = 1, Display = "Raise a cart",
                RewardText = "Bronze nails, and iron to come",
                Hint = "Wood and bronze nails, at the workbench. It hates hills.",
                Opening = "Goods have to move. The couriers know it, and so does the trader.",
            },
            new ChallengeDefinition
            {
                // Being TOLD where the cores are was not the same as being taken there (owner:
                // "Build smelter just says it depends on cores, but id like to be guided into the
                // chambers instead"). A hint is text; a discovery step is a bearing on the HUD and
                // a line when you arrive, which is the same treatment the altars and the trader
                // get — and the crypt is no less of a destination than they are.
                //
                // It also puts the act's dungeon in the right order: find the door, then go in,
                // then build the thing it was for. The collect step below used to be all three.
                //
                // "Crypt2" is the burial chambers as ZoneSystem names them. A wrong name here would
                // be an uncompletable step blocking everything behind it on this track, so the
                // run-start validator now checks every discovery name against ZoneSystem's own
                // table and prints the real list when one does not match.
                Id = "bf-tomb", MainQuest = true, Kind = ChallengeKind.DiscoverLocation, Param = "Crypt2",
                Target = 1, Display = "Find the burial chambers",
                RewardText = "Torches for the dark below",
                Hint = "Stone doors set into the forest hills, ringed by standing stones. The dead keep what the smelter needs.",
                Opening = "The forest did not take every light. Some were carried down and buried, and the dead have been keeping them lit ever since.",
            },
            new ChallengeDefinition
            {
                // The smelter needs surtling cores and the cores are in the burial chambers — the
                // saga now SAYS so as a step instead of leaving it to a hint. The crypt dive is
                // Act II's first real dungeon and deserved to be on the questline, not implied.
                //
                // Ten, not two. Two was a formality: the act handed out about forty cores in step
                // rewards against a smelter, kiln and portal costing twelve, so the dungeon the
                // questline had just spent two steps guiding the player into was worth less than
                // the paperwork for arriving. Ten is what the chambers actually hold in their wall
                // fires, weighs 50 of a 300 carry, and covers the smelter and kiln exactly — so
                // the dive is where the act's iron economy genuinely starts.
                Id = "bf-crypt", MainQuest = true, Kind = ChallengeKind.CollectItem, Param = "$item_surtlingcore",
                Target = 10, Display = "Take cores from the dead (10)",
                RewardText = "Flint arrows, and coal for the smelter to come",
                Hint = "Inside the chambers. Green fires in the walls — the cores are what burns in them.",
            },
            new ChallengeDefinition
            {
                // The barrow-keeper (2026-10-05). He stands at the chamber's door once cores have
                // been taken from it, and speaking to him is the step - so declining nothing stalls.
                Id = "bf-keeper", MainQuest = true, Kind = ChallengeKind.PlayerEvent, Param = SagaNames.KeeperFound,
                Target = 1, Display = "Speak with the barrow-keeper",
                Hint = "At the door of a burial chamber \u2014 the nearest one. He is marked on your map.",
            },
            new ChallengeDefinition
            {
                Id = "bf-smelter", MainQuest = true, Kind = ChallengeKind.BuildPiece, Param = "Smelter",
                Target = 1, Display = "Build a smelter",
                // Was "cores enough to never crawl a crypt again", and it paid thirty to prove it.
                // That line was the crypt dive's obituary: it told the player the dungeon was a
                // one-off errand and the real supply arrived by post.
                RewardText = "Ore to feed it, and cores enough for a portal home",
                Hint = "Stone, and surtling cores from the burial chambers.",
                Opening = "The cores burn as well in a smelter as in a wall. Know what you are burning.",
            },
            new ChallengeDefinition
            {
                Id = "bf-bronze", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "CraftsOrUpgrades",
                Target = 3, Display = "Forge three things in bronze", RewardText = "Bronze for armour",
                Hint = "Copper and tin smelted together, then forged at a workbench.",
                Opening = "Copper and tin. The first thing in this forest anyone has made instead of taken.",
            },
            new ChallengeDefinition
            {
                // His price: one rescued light, from the couriers. Lights exist only in Acts I-II,
                // and the couriers run every night of this one, so the step cannot stall.
                Id = "bf-keeper-light", MainQuest = true, Kind = ChallengeKind.PlayerEvent, Param = SagaNames.KeeperPaid,
                Target = 1, Display = "Carry a light down to him",
                Hint = "The couriers carry the lights, at night. Cut one down, take the light that rises from it, and bring it to the barrow-keeper.",
            },
            // The act's saga item, and the second piece of the Stormsworn. One per act from here to
            // the Plains - see SagaItems for why each resists what its own act kills people with.
            new ChallengeDefinition
            {
                Id = "bf-storm", MainQuest = true, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.StormHelmName, Target = 1,
                Display = "Beat out the Stormsworn helm",
                RewardText = "Coal and leather for what comes after",
                Hint = "At the forge: 8 bronze, 6 troll hide, 10 coal. It answers everything here that swings.",
                Opening = "The storm gave you a shield. That was the first piece. There is one waiting in every land left.",
            },
            new ChallengeDefinition
            {
                // The act where the run stops being about one base. A portal is the other half of
                // the answer to "we have to leave our house behind": the stash carries your things,
                // a portal carries you.
                Id = "bf-portal", MainQuest = true, Kind = ChallengeKind.BuildPiece, Param = "Portal",
                Target = 1, Display = "Build a portal", RewardText = "Fine wood and cores for its twin",
                Hint = "Fine wood, greydwarf eyes and surtling cores. Build two.",
                Opening = "The couriers walk every mile of their road. You need not.",
            },
            // --- Farming (alpha41) ---
            //
            // Owner, on reaching the Black Forest: "here you start getting seeds. There should be
            // some FARMING quests. Plant seeds, tame boar." Placed where seeds actually start, and
            // after the portal — infrastructure first, then settling in.
            //
            // All three ride mechanisms that already exist: Plant and Beehive are compiled classes
            // (so a crop is detectable exactly as a campfire is), and CreatureTamed is a real
            // PlayerStatType. Nothing here names an asset.
            new ChallengeDefinition
            {
                Id = "bf-plant", MainQuest = true, Kind = ChallengeKind.BuildPiece, Param = "Plant",
                Target = 10, Display = "Plant a crop (10 seeds)", RewardText = "More seeds",
                Hint = "Seeds from the forest floor, and a cultivator to break the ground. Sow at whichever homestead you keep — the first one, or a new one out here.",
            },
            new ChallengeDefinition
            {
                // The forest's whole household on ONE list — see "mq-cull" for why three
                // consecutive kill steps became one.
                //
                // "Kill some greydwarf nests" was the original ask, and nests are the one thing
                // this mod cannot count: they are Destructibles, not Characters, and the only
                // injected hook is Character.OnDeath. The tenders are countable, and the story is
                // the same — the forest grows its children somewhere, and you are unwelcome
                // near it.
                Id = "bf-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Thin the forest",
                RewardText = "A buckler, arrows, resin and healing mead",
                Hint = "The shamans keep to the nests and heal what you wound. The nests die without them.",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greydwarf",        Target = 10, Label = "Kill 10 Greydwarves" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Greydwarf_Shaman", Target = 2,  Label = "Kill 2 Shamans" },
                },
            },
            new ChallengeDefinition
            {
                // A Brute is NOT a bigger greydwarf. It is a fed one.
                //
                // Pulled back out of the kill list on purpose (owner: "the bigger kills, like
                // Brutes/Trolls — we don't have to include them in the list IF we can find some
                // cool story around them. It would also be a shame if we just scrunged everything
                // into a kill list"). The story bible already had the reason waiting: the Elder's
                // household is fed in order, and the oldest trees feed first. A splinter thick
                // enough to shrug off an arrow is a splinter that has been eating stolen light for
                // a long time — which makes killing one a WITHDRAWAL, not a cull. It is the same
                // creature the Gatherer is, a few meals short.
                Id = "bf-brute", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Greydwarf_Elite",
                Target = 3, Display = "Fell 3 Brutes",
                RewardText = "Root armour — what the forest wears against arrows",
                Hint = "Slow, and they do not flinch. Fight them where there is room to give ground.",
                Opening = "The big ones are not stronger. They are FED. The oldest trees feed first, and so do the oldest splinters.",
            },
            new ChallengeDefinition
            {
                // Act II's answer to Act I's race — "Where the Light Goes" made playable. The
                // forest's children CARRY what they harvest, and at night a courier cut down
                // gives up its cargo where it falls: the same light, the same burn, the same
                // touch, and the same forest converging to take it back. Act I raced the forest
                // for the deer's light; Act II robs the supply line outright.
                Id = "bf-intercept", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = StolenLights.TakenEvent, Target = 4, Display = "Rob the couriers (4 lights)",
                RewardText = "What the Elder was owed",
                Hint = "Starred and named, hurrying through the dark. The brand is the cargo \u2014 cut them down.",
            },
            new ChallengeDefinition
            {
                // Moved to HUNT before the altar on 2026-10-05, and no longer last: his ask and the
                // altar now sit behind it. That is a bet on "Vendor_BlackForest" and on HaldorVoice
                // matching him - both logged in play ("Trader in range"), and a live ask with no
                // match logs an error. Waystone still skips to the altar if this ever stalls.
                Id = "bf-haldor", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation,
                Param = "Vendor_BlackForest", Target = 1, Display = "Find the trader",
                RewardText = "Coin enough to spend",
                Hint = "Haldor keeps a camp in the black forest. He does not move.",
                Opening = "Somebody in this forest has watched the couriers longer than you have. He sells things, at the forest\u2019s edge.",
            },
            new ChallengeDefinition
            {
                // Haldor's ask (2026-10-05). His own give-item mechanism: m_useItems sets the run's
                // global key on acceptance, and the host reports HaldorTold when it sees the key.
                // On HUNT, right before the altar, because his answer is what pins the altar - a
                // hunt-only player must not reach "find the altar" with no pin and no reason.
                Id = "bf-haldor-ask", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.HaldorTold, Target = 1, Display = "Bring Haldor a troll\u2019s trophy",
                Hint = "He fears only trolls, and knows where the couriers go. Kill a troll for its head, put it on your hotbar, and press its key while looking at him.",
            },
            new ChallengeDefinition
            {
                Id = "bf-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation, Param = "GDKing",
                Target = 1, Display = "Find the Elder's altar",
                RewardText = "Bronze arrows and mead",
                Hint = "Follow where the stolen light was carried \u2014 the oldest trees feed first. A ring of stone, guarded.",
            },
            new ChallengeDefinition
            {
                Id = "bf-elder", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "gd_king",
                Target = 1, Display = "Defeat The Elder", RewardText = "The swamp key",
            },
        };

        // --- Acts III-V: short chains, deliberately ---

        /// <summary>
        /// Acts III to V, seven steps each, on the same rhythm as Act II: arrive, fight, build,
        /// gather, fight, boss.
        ///
        /// Their creature names are the standard vanilla prefabs and are checked at run start by
        /// the validator, so a wrong one shows up in the log on the first launch of any run rather
        /// than as an unwinnable act hours in.
        ///
        /// Note what each BUILD step is chosen for: the fermenter is not decoration, it is how you
        /// make poison resistance mead, which is the answer to Bonemass. The building step teaches
        /// the fight.
        /// </summary>
        internal static List<ChallengeDefinition> SwampChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                // Each act opens by collecting on the last one. The trophy sat in the inventory
                // unused for the whole saga because nothing ever asked for it, and a boss power
                // you never turned on is a reward you never received (owner: "there should be a
                // quest to deliver Eikthyr\u2019s trophy and activate its power").
                //
                // Measured on the stat the game keeps for setting that power, so it is the ACT of
                // claiming that counts, not carrying the trophy around.
                Id = "sw-power", MainQuest = true, Track = MarshTrackId, Kind = ChallengeKind.StatDelta, Param = "SetGuardianPower",
                Target = 1, Display = "Claim the Elder\u2019s power",
                RewardText = "Provisions for the road", Hint = "Hang his trophy where you hung Eikthyr\u2019s. Faster felling, for the iron ahead.",
            },
            new ChallengeDefinition
            {
                Id = "sw-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "Swamp",
                Target = 1, Display = "Reach the Swamp", RewardText = "Poison resistance mead to survive it",
                Hint = "Flat, flooded, and grey. Bring the poison mead.",
            },
            new ChallengeDefinition
            {
                // The mire's three tenants on ONE list — see "mq-cull". The Abomination stays a
                // step of its own: it is the act's named horror rather than a population.
                Id = "sw-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Clear the mire",
                RewardText = "Iron arrows, a tower shield, withered bone and an iron mace",
                Hint = "Leeches in the water, blobs on the paths, draugr wherever the dead were left.",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Draugr", Target = 8, Label = "Kill 8 Draugr" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Blob",   Target = 5, Label = "Kill 5 Blobs" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Leech",  Target = 3, Label = "Kill 3 Leeches" },
                },
            },
            new ChallengeDefinition
            {
                // The mead this makes IS the Bonemass fight. Building it here is the hint.
                Id = "sw-fermenter", MainQuest = true, Track = MarshTrackId, Kind = ChallengeKind.BuildPiece, Param = "Fermenter",
                Target = 1, Display = "Build a fermenter", RewardText = "Honey and herbs for the mead",
                Hint = "Fine wood, bronze and resin. Honey and thistle are what it ferments.",
            },
            new ChallengeDefinition
            {
                // The Bog Witch (2026-10-05): found by coming near her - a trader has no speech of
                // her own to hang a step on. Her talk is the act's preparation.
                Id = "sw-witch", MainQuest = true, Track = MarshTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.WitchMet, Target = 1, Display = "Find the Bog Witch",
                Hint = "Someone lives in the marsh on purpose. Her camp is somewhere in the swamp \u2014 walk up to her.",
            },
            new ChallengeDefinition
            {
                // The BASE, not the mead: finished poison mead is already handed out by sw-arrive's and
                // sw-cull's rewards, and a CollectItem latches on what is carried, so asking for the
                // mead would complete on arrival. Stirring the base is the act of preparing.
                Id = "sw-mead", MainQuest = true, Track = MarshTrackId, Kind = ChallengeKind.CollectItem,
                Param = "$item_meadbasepoisonresist", Target = 1, Display = "Stir a poison mead base",
                Hint = "At a cauldron: honey, thistle, neck tails and coal. Then ferment it. Bonemass is decided before the fight.",
                Opening = "She said it plainly: the big one is decided before you ever see him.",
            },
            // There was a "Build a boat" step here (sw-karve). It is gone because Act II's bf-raft
            // already claims the Ship category, and _builtSeen latches for the WHOLE run: the step
            // read as satisfied the moment it was dealt and paid out for nothing. Ship is one
            // compiled component covering raft, karve and longship alike, so no finer category
            // could separate them without naming prefabs, which PieceCategories deliberately avoids.
            //
            // Little is lost by dropping it. sw-sail below cannot be done without a boat, so the
            // "you travel by water now" beat is still here — earned by sailing rather than by
            // owning. Its payout was folded into sw-sail rather than deleted, so the act keeps the
            // iron nails it was counting on.
            new ChallengeDefinition
            {
                Id = "sw-sail", MainQuest = true, Track = MarshTrackId, Kind = ChallengeKind.StatDelta,
                Param = "DistanceSail", Target = 600, Display = "Sail the fens",
                RewardText = "Iron nails, and a full hold of provisions",
                Hint = "Follow the water inland. Most crypts sit on a shore.",
            },
            new ChallengeDefinition
            {
                // The Stormward's reforge at the Bog Witch's hands (alt-use on her). CollectItem on the
                // result, so however it was made counts.
                Id = "sw-reforge", MainQuest = true, Track = MarshTrackId, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.IronboundName, Target = 1, Display = "Reforge the Stormward",
                Hint = "Bring the Bog Witch the Stormward, ten iron and ten ancient bark. Hold Shift and Use on her.",
                Opening = "The storm's first piece, made heavier by the one person in the marsh who lets go of things.",
            },
            // "Kill 5 Blobs" and "Kill 3 Leeches" are clauses of "sw-cull" above now.
            //
            // The craft track is the act's IRON PIPELINE, in the order the swamp actually makes
            // you do it: get here, break the piles, carry it home, smelt it.
            //
            // There used to be a "sw-iron" between these two, measuring 60 MineHits, and it was
            // wrong twice over (owner: "What about the mining of iron?"):
            //
            //   - It is the SAME ACTIVITY as hauling the scrap out. A muddy pile takes a handful
            //     of swings and drops several scrap, so sixty swings leaves you holding far more
            //     than twenty — and since CollectItem latches on what you are CARRYING, the
            //     scrap step would have completed on the first tick after it was dealt, handing
            //     over its reward for nothing. A step that finishes the instant it appears is the
            //     unearned-completion trap this file warns about everywhere else.
            //   - MineHits is incremented by MineRock.RPC_Hit and MineRock5.DamageArea — ANY
            //     rock. Sixty swings at a copper vein in the Black Forest completed "Dig up the
            //     crypts", which is a line the world does not back.
            //
            // Scrap iron cannot be got anywhere but a crypt, so the collect step means what it
            // says and the proxy is not needed. "$item_ironscrap" is verified against the game's
            // own string table rather than remembered: an item token is Unity data, and a wrong
            // one is a step that can never complete and never says so.
            //
            // Twenty is a load, not a number pulled out of the air: scrap is one of the heaviest
            // things in the game, so this is a full trip home rather than a grind.
            new ChallengeDefinition
            {
                Id = "sw-scrap", MainQuest = true, Kind = ChallengeKind.CollectItem, Param = "$item_ironscrap",
                Target = 20, Display = "Haul out 20 Scrap Iron",
                RewardText = "Coal, and nails for the hull",
                Hint = "Muddy scrap piles inside the sunken crypts. The Elder's key opens them.",
                Opening = "Men dug here before you. The iron they left is the only thing down there still worth carrying.",
            },
            new ChallengeDefinition
            {
                // The drowned one (2026-10-05), at the sunken crypt the scrap comes out of. Speaking
                // to him is the step, and it teaches the cuirass.
                Id = "sw-drowned", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.DrownedFound, Target = 1, Display = "Speak with the drowned one",
                Hint = "A draugr who does not attack, at the sunken crypt's door. He is marked on your map.",
            },
            new ChallengeDefinition
            {
                // The smelting, immediately after the hauling rather than at the far end of the
                // marsh track behind a boat, which is where it used to sit.
                Id = "sw-ironbar", MainQuest = true, Kind = ChallengeKind.CollectItem,
                Param = "$item_iron", Target = 10, Display = "Iron enough to stand in (10)",
                RewardText = "Iron and coal — the forge pays for itself",
                Hint = "A smelter and coal, at home. The swamp is paid for in iron.",
            },
            new ChallengeDefinition
            {
                Id = "sw-storm", MainQuest = true, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.StormChestName, Target = 1,
                Display = "Rivet the Stormsworn cuirass",
                RewardText = "Iron enough to finish it, and mead",
                Hint = "An IMPROVED forge: 12 iron, 6 guck, 10 leather scraps. The fen stops getting into you.",
                Opening = "Third piece. The men who left this iron in the water did not have one.",
            },
            new ChallengeDefinition
            {
                // His last ask: to be put down. Matched by HIS id (SagaNames.DrownedKill), never by
                // species. Explicitly CRAFT: a KillPrefab would otherwise land on the hunt track.
                Id = "sw-letgo", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.KillPrefab,
                Param = SagaNames.DrownedKill, Target = 1, Display = "Let him go",
                Hint = "He asked to be put down. He will lift his blade out of habit. Do not let that stop you.",
            },
            new ChallengeDefinition
            {
                // The swamp's named horror, and the fight that proves the iron. Root armour is
                // its drop, which is the swamp's own answer to the swamp.
                //
                // Kept out of the kill list because it is not a population: it is the act's answer
                // to the shortage standing up and walking. The marsh's answer was NEVER LET GO,
                // and an abomination is roots and drowned men holding on to each other.
                Id = "sw-abom", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Abomination",
                Target = 1, Display = "Fell an Abomination",
                RewardText = "Mead against the marsh",
                Hint = "Fire and blunt weapons. It is wood as much as it is meat.",
                Opening = "Roots and drowned men, standing up together. This is what holding on looks like.",
            },
            new ChallengeDefinition
            {
                Id = "sw-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation, Param = "Bonemass",
                Target = 1, Display = "Find Bonemass's altar", RewardText = "Withered bone to wake him, and mead against the poison",
                Hint = "A skull on a mound, deep in the mire. Watch the water — it hides the path.",
            },
            new ChallengeDefinition
            {
                Id = "sw-bonemass", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Bonemass",
                Target = 1, Display = "Defeat Bonemass", RewardText = "Wishbone",
            },
        };

        /// <summary>
        /// The Mountains have NO build step, and that is deliberate rather than an oversight: no
        /// distinctively mountain-built piece has a compiled class of its own, and every category
        /// that does is already claimed by an earlier act. Inventing a filler step would be worse
        /// than an extra fight, so the act gets an extra fight.
        ///
        /// (Reusing an earlier act's category would not work anyway — the built-piece latch runs for
        /// the whole RUN, so "build a fire" in Act IV would complete the instant it was dealt. That
        /// rule is enforced by ValidateActs.)
        /// </summary>
        internal static List<ChallengeDefinition> MountainChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                // Each act opens by collecting on the last one. The trophy sat in the inventory
                // unused for the whole saga because nothing ever asked for it, and a boss power
                // you never turned on is a reward you never received (owner: "there should be a
                // quest to deliver Eikthyr\u2019s trophy and activate its power").
                //
                // Measured on the stat the game keeps for setting that power, so it is the ACT of
                // claiming that counts, not carrying the trophy around.
                Id = "mt-power", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "SetGuardianPower",
                Target = 1, Display = "Claim Bonemass\u2019 power",
                RewardText = "Provisions for the road", Hint = "Same stones. Blunt, slash and pierce resistance \u2014 the mountains will ask for it.",
            },
            new ChallengeDefinition
            {
                Id = "mt-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "Mountain",
                Target = 1, Display = "Reach the Mountains", RewardText = "Frost resistance mead and warm hide",
                Hint = "Above the snowline. Frost will kill you without mead or wolf armour.",
            },
            new ChallengeDefinition
            {
                // The frozen one (2026-10-05), at the treeline nearest home. Ice until a fire burns within
                // five metres of him; speaking to him then is the step.
                Id = "mt-frozen", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.FrozenWoken, Target = 1, Display = "Wake the frozen one",
                Hint = "Someone stands frozen at the treeline nearest your home. Build a fire beside him, then speak to him while it burns.",
            },
            new ChallengeDefinition
            {
                // Everything that lives above the treeline, on ONE list — see "mq-cull". The
                // Mountains have no craft steps to speak of, so their hunt track WAS the act, four
                // kill steps deep; combining them is what makes the peaks a place to range over
                // rather than a queue.
                Id = "mt-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Hunt the white silence",
                RewardText = "Wolf armour, frost arrows and dragon eggs",
                Hint = "Fenrings only come out at night, and they come downhill.",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Wolf",      Target = 6, Label = "Kill 6 Wolves" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Hatchling", Target = 4, Label = "Kill 4 Drakes" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Fenring",   Target = 3, Label = "Kill 3 Fenrings" },
                },
            },
            new ChallengeDefinition
            {
                // Not a population — a POST. The mountains' answer to the shortage was that
                // theirs was already gone, and a golem is what was left standing over the place it
                // used to be. It does not hunt. It does not follow. It waits, at the spot, for
                // something that stopped existing before anything alive was here to see it.
                Id = "mt-golem", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "StoneGolem",
                Target = 2, Display = "Kill 2 Stone Golems",
                RewardText = "Crystal, and a silver blade",
                Hint = "They sleep as boulders. You will be standing beside one before you know it.",
                Opening = "They were set to watch something. It has been gone a very long time. Nobody told them.",
            },
            new ChallengeDefinition
            {
                // Silver ORE, not swings of a pickaxe. MineHits is incremented by
                // MineRock.RPC_Hit and MineRock5.DamageArea — any rock anywhere — so "Mine
                // silver (60 hits)" was completable on a stone outcrop in the meadows, which is
                // the same lie Act III's crypt step was telling. Silver ore exists only under the
                // mountains, so asking for the ore is asking for the mountain.
                //
                // Fifteen deliberately matches the swamp's twenty scrap: one heavy trip, not a
                // grind. The exact load is asset data, so the run-start validator prints it and
                // fails loudly if it ever exceeds what a player can carry — which is the real
                // constraint here, since CollectItem needs the whole amount held at once.
                Id = "mt-silver", MainQuest = true, Kind = ChallengeKind.CollectItem, Param = "$item_silverore",
                Target = 15, Display = "Bring up 15 Silver Ore", RewardText = "Silver, already smelted",
                Hint = "Silver hides underground — the wishbone finds it. Dig where it rattles.",
                Opening = "Nothing up here has moved in an age. Whatever the mountain was keeping, it is under your feet.",
            },
            new ChallengeDefinition
            {
                // His ask: a dragon egg, light that has not woken. Heavy, and it will not go through a
                // portal - carrying one DOWN is the haul, and it is one of the three Moder wants.
                Id = "mt-egg", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.FrozenPaid, Target = 1, Display = "Carry an egg down to him",
                Hint = "Dragon eggs lie on the high peaks. Heavy, and no portal will take one \u2014 carry it down to the treeline yourself.",
            },
            new ChallengeDefinition
            {
                Id = "mt-storm", MainQuest = true, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.StormLegsName, Target = 1,
                Display = "Work the Stormsworn greaves",
                RewardText = "Silver and a warm meal",
                Hint = "A forge at level 4: 14 silver, 6 wolf pelt, 4 wolf fang. The cold stops mattering.",
                Opening = "Fourth piece, and the cold is the easiest thing it will ever have to keep out.",
            },
            new ChallengeDefinition
            {
                // PEAK, Act IV's third track: Hildir and her own chest quest. Optional heat - it never
                // holds up Moder. She is found by coming near her.
                Id = "pk-hildir", MainQuest = true, Track = PeakTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.HildirMet, Target = 1, Display = "Find Hildir",
                Hint = "A trader who keeps her camp where it is warm, far below the snow. Homeward is the quick way back down.",
            },
            new ChallengeDefinition
            {
                // Her own vanilla quest: the chest the cold took, in the Howling Cavern. Completed by the
                // world key her own give entry sets - read off her at runtime, never guessed.
                Id = "pk-chest", MainQuest = true, Track = PeakTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.HildirChest, Target = 1, Display = "Bring back her chest from the Howling Cavern",
                Hint = "A frost cave in the mountains, full of fenrings and worse. Bring her chest out and hand it to her.",
            },
            // The golems and fenrings are clauses of "mt-cull" above now.
            new ChallengeDefinition
            {
                Id = "mt-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation, Param = "Dragonqueen",
                Target = 1, Display = "Find Moder's altar", RewardText = "Frost mead for the summit",
                Hint = "The highest bone-ringed peak. Cold enough to kill without a mead.",
            },
            new ChallengeDefinition
            {
                Id = "mt-moder", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Dragon",
                Target = 1, Display = "Defeat Moder", RewardText = "Dragon tears",
            },
        };

        internal static List<ChallengeDefinition> PlainsChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                // Each act opens by collecting on the last one. The trophy sat in the inventory
                // unused for the whole saga because nothing ever asked for it, and a boss power
                // you never turned on is a reward you never received (owner: "there should be a
                // quest to deliver Eikthyr\u2019s trophy and activate its power").
                //
                // Measured on the stat the game keeps for setting that power, so it is the ACT of
                // claiming that counts, not carrying the trophy around.
                Id = "pl-power", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "SetGuardianPower",
                Target = 1, Display = "Claim Moder\u2019s power",
                RewardText = "Provisions for the road", Hint = "Same stones. A following wind, whichever way you sail.",
            },
            new ChallengeDefinition
            {
                Id = "pl-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "Plains",
                Target = 1, Display = "Reach the Plains", RewardText = "Padded armour — deathsquitos are quick",
                Hint = "Tall golden grass. Deathsquitos hit hard and come fast.",
            },
            new ChallengeDefinition
            {
                // The harvester (2026-10-05), at the plains stone ring nearest the player.
                Id = "pl-harvester", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.HarvesterFound, Target = 1, Display = "Speak with the harvester",
                Hint = "A faded gold ghost by the standing stones on the plains. He is marked on your map.",
            },
            new ChallengeDefinition
            {
                // His ask: eat from the field. A full table with something the plains grew (PlainsMeal),
                // shown to him - his people never once sat down to what they harvested.
                Id = "pl-meal", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.HarvesterFed, Target = 1, Display = "Eat from the field",
                Hint = "Three foods at once, one of them from the plains: barley bread, lox pie or fish wraps. Then let him see.",
            },
            new ChallengeDefinition
            {
                // The plains' four dangers on ONE list — see "mq-cull".
                Id = "pl-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Break the plains",
                RewardText = "Black metal, needle arrows, a blade and a lox cape",
                Hint = "Deathsquitos arrive before you hear them. Lox are slow and hit like a cart.",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Goblin",      Target = 10, Label = "Kill 10 Fulings" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Deathsquito", Target = 5,  Label = "Kill 5 Deathsquitos" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Lox",         Target = 3,  Label = "Kill 3 Lox" },
                },
            },
            new ChallengeDefinition
            {
                // The overseers. Yagluth's answer was to INDUSTRIALISE the harvest, and a berserker
                // is what an industry leaves behind when it runs out of anything to take: someone
                // still enforcing a quota on an empty field, generations after the last delivery.
                // They are the ruin's argument in one creature, which is why they are not a line
                // in a list.
                Id = "pl-berserker", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "GoblinBrute",
                Target = 2, Display = "Kill 2 Fuling Berserkers",
                RewardText = "Yagluth's summons",
                Hint = "Two-handed and unstoppable. Take the totem from what is left.",
                Opening = "They are still keeping a quota. Nothing has been harvested here in an age, and nobody has told them that either.",
            },
            new ChallengeDefinition
            {
                Id = "pl-storm", MainQuest = true, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.StormCapeName, Target = 1,
                Display = "Cure the Stormsworn mantle",
                RewardText = "Provisions, and nothing asked back",
                Hint = "At the artisan table, once the harvester has seen you eat: 4 lox pelt, 10 needles, 6 silver. The last piece of the set.",
                Opening = "The last piece. Wear all of it into what is left — that is what it was for.",
            },
            new ChallengeDefinition
            {
                Id = "pl-windmill", MainQuest = true, Track = SteadingTrackId, Kind = ChallengeKind.BuildPiece, Param = "Windmill",
                Target = 1, Display = "Build a windmill", RewardText = "Barley and flour for the last feast",
                Hint = "Stone and wood, on flat open ground. It grinds barley into flour.",
            },
            new ChallengeDefinition
            {
                // Hildir's last chest, from the Sealed Tower - her own vanilla quest, its key read off her.
                Id = "st-chest", MainQuest = true, Track = SteadingTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.HildirTowerChest, Target = 1, Display = "Bring back Hildir\u2019s chest from the Sealed Tower",
                Hint = "A sealed tower on the plains, fulings all round it. Bring her chest out and hand it to her.",
            },
            new ChallengeDefinition
            {
                // The saga's closing rhyme: Act I's first meal, five biomes later, in a house you built.
                Id = "st-feast", MainQuest = true, Track = SteadingTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.SteadingFeast, Target = 1, Display = "A feast at your own table",
                Hint = "At home \u2014 roof, fire, comfort \u2014 with three foods at once, one of them from your own field.",
                Opening = "You sat down to a meal in the meadows once, under a roof you had just raised. Do it again.",
            },
            // The deathsquitos, lox and berserkers are clauses of "pl-cull" above now.
            new ChallengeDefinition
            {
                Id = "pl-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation, Param = "GoblinKing",
                Target = 1, Display = "Find Yagluth's altar", RewardText = "Fuling totems to call him, and healing mead",
                Hint = "A ruin of stone hands in the tall grass. Fulings camp near it.",
            },
            new ChallengeDefinition
            {
                Id = "pl-yagluth", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "GoblinKing",
                Target = 1, Display = "Defeat Yagluth",
            },
        };

        /// <summary>
        /// What each questline step actually hands over, keyed by step id: (item prefab name,
        /// count). The chain's RewardText is the player-facing spelling of the same thing — they
        /// are written next to each other on purpose, since a mismatch between the promise and the
        /// grant is invisible until someone plays it.
        ///
        /// Item prefab names are Unity asset data and cannot be confirmed against the compiled
        /// assembly (see the note on the kill pool below); these are the well-established vanilla
        /// names, and <see cref="GrantQuestReward"/> logs loudly if one fails to resolve rather
        /// than failing silently.
        /// </summary>
        /// <summary>
        /// Boons a questline step awards outright, by step id.
        ///
        /// Items are the usual currency, but some steps earn something items cannot say. Sleeping
        /// a full night in a bed you built, under a roof you raised, is the run telling you the
        /// homestead is working — so it pays in the thing rest actually gives (owner: "we rested
        /// well and now have a nice place to sleep, so a Well rested boon should be awarded").
        ///
        /// Deliberately rare. A boon is the run's real power currency, normally bought with heat,
        /// and handing them out freely would make the offer wheel meaningless.
        /// </summary>
        // --- Act VI: the Mistlands → the Queen. THIN, like III–V were before they were played. ---

        /// <summary>
        /// Creature and location names here are the game's as commonly documented (Seeker, Tick,
        /// SeekerQueen; the Queen's lair "Mistlands_DvergrBossEntrance1"); the run-start validator
        /// reports any that the live game does not have.
        /// </summary>
        internal static List<ChallengeDefinition> MistlandsChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                Id = "mi-power", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "SetGuardianPower",
                Target = 1, Display = "Claim Yagluth\u2019s power",
                RewardText = "Provisions for the road", Hint = "Same stones. Fire, frost and lightning slide off you for a while.",
            },
            new ChallengeDefinition
            {
                Id = "mi-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "Mistlands",
                Target = 1, Display = "Reach the Mistlands",
                Hint = "Grey mist over black rock. Nothing shows in it until a wisp is at your belt.",
            },
            new ChallengeDefinition
            {
                // The lantern-keeper (2026-10-05), a living dvergr at a dvergr site: the saga's payoff.
                Id = "mi-lantern", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.LanternFound, Target = 1, Display = "Speak with the lantern-keeper",
                Hint = "A dvergr with a lantern, by one of their sites in the mist. He is marked on your map.",
            },
            new ChallengeDefinition
            {
                // His ask: one light set free, at night - a rescued light from the meadows or a wisp from
                // the roots, so it can always be paid.
                Id = "mi-free", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.LightFreed, Target = 1, Display = "Set a light free",
                Hint = "After dark, bring him one light \u2014 a rescued light you kept, or a wisp from the roots \u2014 and let it go.",
                Opening = "Borrowed, and given back. The only answer anyone in this world ever got right.",
            },
            new ChallengeDefinition
            {
                Id = "mi-borrowed", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.BorrowedLightName, Target = 1, Display = "Carry the Borrowed Light",
                Hint = "At a galdr table: five wisps and twelve silver. It pushes the mist back and lights the way.",
            },
            new ChallengeDefinition
            {
                Id = "mi-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Thin the nests",
                Hint = "Seekers hunt in pairs and hear you before you see them. Ticks latch on.",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Seeker", Target = 8, Label = "Kill 8 Seekers" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Tick",   Target = 5, Label = "Kill 5 Ticks" },
                },
            },
            new ChallengeDefinition
            {
                Id = "mi-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation, Param = "Mistlands_DvergrBossEntrance1",
                Target = 1, Display = "Find the Queen\u2019s lair",
                Hint = "A sealed dvergr door in the rock. It opens to a key the dvergr made.",
            },
            new ChallengeDefinition
            {
                Id = "mi-queen", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "SeekerQueen",
                Target = 1, Display = "Defeat the Queen",
            },
        };

        // --- Act VII: the Ashlands → Fader. THIN. ---

        internal static List<ChallengeDefinition> AshlandsChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                Id = "as-power", MainQuest = true, Kind = ChallengeKind.StatDelta, Param = "SetGuardianPower",
                Target = 1, Display = "Claim the Queen\u2019s power",
                RewardText = "Provisions for the road", Hint = "Same stones. Eitr comes back faster for a while.",
            },
            new ChallengeDefinition
            {
                Id = "as-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "AshLands",
                Target = 1, Display = "Reach the Ashlands",
                Hint = "Far south, across a sea that boils. The shore itself burns.",
            },
            new ChallengeDefinition
            {
                // The charred one (2026-10-05), waiting where the player came ashore.
                Id = "as-charred", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.PlayerEvent,
                Param = SagaNames.CharredFound, Target = 1, Display = "Speak with the charred one",
                Hint = "A burned man who does not attack, near where you came ashore. He is marked on your map.",
            },
            new ChallengeDefinition
            {
                // His pyre: a fire beside him, then the bow (Thor's, or any bow), ten flametal and three
                // lights (rescued or wisps). CollectItem on the result, so however it was made counts.
                Id = "as-lastlight", MainQuest = true, Track = CraftTrackId, Kind = ChallengeKind.CollectItem,
                Param = SagaItems.LastLightName, Target = 1, Display = "Carry Last Light",
                Hint = "Build a fire beside the charred one. Bring the bow you were given in the meadows, ten flametal and three lights. Let it burn.",
                Opening = "Where light goes to end. Let it.",
            },
            new ChallengeDefinition
            {
                Id = "as-cull", MainQuest = true, Kind = ChallengeKind.KillPrefab,
                Display = "Cut through the charred",
                Hint = "The charred come in bands. Voltures circle before they dive.",
                Subs = new List<SubObjective>
                {
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Charred_Melee", Target = 8, Label = "Kill 8 Charred" },
                    new SubObjective { Kind = ChallengeKind.KillPrefab, Param = "Volture",       Target = 3, Label = "Kill 3 Voltures" },
                },
            },
            new ChallengeDefinition
            {
                Id = "as-find", MainQuest = true, Track = HuntTrackId, Kind = ChallengeKind.DiscoverLocation, Param = "FaderLocation",
                Target = 1, Display = "Find Fader\u2019s seat",
                Hint = "A fortress of black stone at the heart of the fire.",
            },
            new ChallengeDefinition
            {
                Id = "as-fader", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "Fader",
                Target = 1, Display = "Defeat Fader",
            },
        };

        // --- Act VIII: the Deep North. Real names, stand-in story — see the act table. ---

        internal static List<ChallengeDefinition> DeepNorthChain() => new List<ChallengeDefinition>
        {
            new ChallengeDefinition
            {
                // The hint is backed by 1.0's code: deep snow slows by depth (SnowRoller) and a
                // fireplace melts it (Fireplace.UpdateSnowMelt).
                Id = "dn-arrive", MainQuest = true, Kind = ChallengeKind.ReachBiome, Param = "DeepNorth",
                Target = 1, Display = "Reach the Deep North",
                Hint = "Past the mountains, where the snow is deep enough to slow you. Fire melts a path.",
            },
            new ChallengeDefinition
            {
                // The Frozen King's THIRD form: the altar spawns the first (FrozenKing), whose death
                // is not the end of the fight. See Bosses.
                Id = "dn-boss", MainQuest = true, Kind = ChallengeKind.KillPrefab, Param = "FrozenKing_p3",
                Target = 1, Display = "Defeat what the cold keeps",
            },
        };

        private static readonly Dictionary<string, string> QuestBoons =
            new Dictionary<string, string>
            {
                ["mq-rest"] = "tireless",
            };

        private static readonly Dictionary<string, (string prefab, int count)[]> QuestRewards =
            new Dictionary<string, (string, int)[]>
            {
                // "Lots of wood when he completes the axe, so he can build shelter" — the wood
                // IS the reward here as much as the bow: skip straight from first craft to a roof.
                ["mq-axe"] = new[] { ("Bow", 1), ("ArrowWood", 40), ("Wood", 25), ("Stone", 10) },
                // The hammer step pays for what it unlocks: a workbench costs 10 wood, and a
                // shelter around it a good deal more. Trimmed in alpha25 — these numbers were set
                // while the x3 resource rate was silently inert (see WorldModifiers.SetRate), so
                // they were compensating for a bug rather than balancing a reward.
                ["mq-hammer"] = new[] { ("Wood", 40), ("Stone", 15) },
                // The power-claim step that opens each act pays in food, like the boss kill it
                // follows — see the boss-spoils note. Enough to set out on, not a head start.
                ["bf-power"] = new[] { ("CookedMeat", 5), ("Honey", 5) },
                ["sw-power"] = new[] { ("Sausages", 5), ("CarrotSoup", 3) },
                ["mt-power"] = new[] { ("TurnipStew", 3), ("Sausages", 5) },
                ["pl-power"] = new[] { ("WolfMeatSkewer", 5), ("OnionSoup", 3) },
                // Acts VI and VII, thin like their chains. Names are the game's as commonly
                // documented; a wrong one logs loudly in GrantItem and grants nothing.
                ["mi-power"] = new[] { ("LoxPie", 3), ("Bread", 5) },
                ["as-power"] = new[] { ("MeatPlatter", 3), ("SeekerAspic", 3) },
                // Armor arrives a piece at a time across the Meadows steps rather than as one
                // handout, so each fight in the starter zone pays for itself (owner, alpha18:
                // "a few more steps in the starter zone, like kill boars, with armor and arrow
                // rewards"). Arrows come with every one of them — a bow the player cannot feed
                // is not a reward.
                ["mq-bench"] = new[] { ("ArmorLeatherChest", 1) },
                ["mq-cull"] = new[] { ("ArmorLeatherLegs", 1), ("HelmetLeather", 1), ("CapeDeerHide", 1), ("ArrowWood", 50), ("ArrowFlint", 30) },
                ["mq-home"] = new[] { ("ShieldWood", 1), ("ArrowFlint", 20) },
                ["mq-shelter"] = new[] { ("Wood", 40), ("Stone", 20) },
                // The homestead steps each pay for the next one. The hide matters most: a bed
                // wants deer hide, the bed step lands at #9, and the chain does not otherwise hand
                // over a hide until the deer hunt at #12 — without this the player is sent off to
                // farm deer for a step that is meant to take two minutes.
                ["mq-fire"] = new[] { ("DeerHide", 6), ("Flint", 10) },
                // Raw meat, so the station has something on it the moment it is built rather than
                // sending the player back out to hunt before they can use what they just made.
                ["mq-cook"] = new[] { ("RawMeat", 8) },
                ["mq-bed"] = new[] { ("Wood", 30), ("Resin", 10) },
                ["mq-chest"] = new[] { ("ArrowFlint", 30) },
                // The cozy steps pay in the materials the NEXT cozy step wants, so the
                // homestead funds its own decoration rather than the hunt funding it.
                ["mq-meal"] = new[] { ("CookedMeat", 5), ("Raspberry", 20), ("Mushroom", 10) },
                ["mq-upgrade"] = new[] { ("Flint", 20), ("DeerHide", 10), ("Resin", 20) },
                // The bow step pays in what a bow eats; the gathering step before it pays nothing
                // but heat and health, because its point is the craft that follows.
                // ONE rescued light, and it is not generosity - it is the only thing that makes the
                // recipe VISIBLE.
                //
                // Valheim lists a recipe only when its item name is in Player.m_knownRecipes, and
                // UpdateKnownRecipesList adds it when HaveRequirements passes with discover:true -
                // which tests IsKnownMaterial for every ingredient rather than the amounts. So until
                // the player has held a Rescued light ONCE, Thor's bow is not merely uncraftable: it
                // is absent from the bench entirely, with nothing greyed out to explain itself.
                //
                // Which is exactly how it was reported - "I continued a game and completed the hunter
                // quest for the bow, but my workbench doesnt have the recipe. doing something wrong?"
                // No: the shade said the bench knew the shape, and the bench showed nothing, because
                // the lights come off the HUNT track while the bow sits on CRAFT and the two can be
                // reached in either order.
                //
                // One light turns an invisible requirement into a visible 0/3. The shade keeping one
                // back is also the better story: it is the only thing it had left of its own hunt.
                ["mq-shade-bring"] = new[] { (SagaItems.RescuedLightPrefab, 1) },
                ["mq-bow"] = new[] { ("ArrowFlint", 40) },

                // mq-shield had a RewardText promising "Mead, and arrows enough for a god" and NO
                // ENTRY here, so it paid nothing - a reward line that lied, which is the one class of
                // bug this mode treats as worse than a missing feature. Found while adding the two
                // steps below.
                ["mq-shield"] = new[] { ("MeadHealthMedium", 3), ("ArrowFlint", 60) },

                // Coal, deliberately, and ahead of its use: the Storm-Anvil burns it and the saga is
                // about to make that altar the place every lightning thing is bound. A reward that
                // points at the next act is cheap and reads as foresight.
                // The light back, which is not the light you spent - that one is in the altar. This is
                // the saga paying for the lesson, the same way the shade's kept light paid for the
                // bow's first ingredient.
                ["mq-anvil"] = new[] { ("Stone", 40), ("Coal", 20), (SagaItems.RescuedLightPrefab, 1) },
                ["mq-shield-answer"] = new[] { ("Coal", 20), ("MeadHealthMedium", 3) },
                ["mq-storm-vigil"] = new[] { ("Amber", 5), ("Coal", 20), ("MeadHealthMedium", 2) },
                ["mq-comfort"] = new[] { ("DeerHide", 10), ("Resin", 20), ("Wood", 30) },
                ["bf-trophy"] = new[] { ("Wood", 30), ("Resin", 15) },
                ["mq-fish"] = new[] { ("FishingBait", 100), ("Wood", 20) },
                ["mq-fish-varied"] = new[] { ("FishingBait", 100), ("Honey", 20) },
                ["mq-fish-skill"] = new[] { ("FishingBait", 150), ("CookedMeat", 10) },
                ["mq-fish-best"] = new[] { ("FishingBait", 150), ("Honey", 20) },
                ["mq-forage"] = new[] { ("CarrotSeeds", 10), ("Honey", 10) },
                ["mq-pen"] = new[] { ("Carrot", 20), ("Raspberry", 30) },
                // The rod comes from the HOMESTEAD, not the hunt — waking in your own bed is
                // the moment the house starts giving something back, and it reads better than a
                // dead stag handing you fishing tackle.
                //
                // Safe on this track since alpha47: an unfinished hearth now carries into Act II,
                // so a rod earned here can no longer be cut off by the boss falling early. That
                // was the only reason it ever sat on the hunt track.
                ["mq-rest"] = new[] { ("CookedMeat", 10), ("ArrowFlint", 20), ("FishingRod", 1), ("FishingBait", 50) },
                // Eikthyr's altar wants two deer trophies, and a trophy is a drop the player can
                // hunt for an hour without seeing. Handing them over is the point of this step:
                // the run gates on the FIGHT, never on drop luck.
                ["mq-deer"] = new[] { ("TrophyDeer", 2), ("DeerHide", 5) },
                ["mq-spirit"] = new[] { ("Torch", 2), ("ArrowFlint", 40) },
                ["mq-gatherer"] = new[] { ("TrophyDeer", 2), ("ArrowFlint", 60), ("CookedMeat", 10) },
                ["mq-herald"] = new[] { ("BowFineWood", 1), ("TrophyDeer", 2), ("ArrowFlint", 40) },

                // The discovery steps. Each pays what its boss fight actually WANTS, which is the
                // point of putting a step between finding the altar and fighting what stands on it:
                // arriving is the moment to be handed the thing you would otherwise have gone home
                // for.
                ["mq-find"] = new[] { ("TrophyDeer", 2), ("ArrowFlint", 40) },
                // The ONE act that breaks the rule above, deliberately. Every other discovery step
                // pays its boss's summon item, and this one paid three ancient seeds — which is
                // also exactly what bf-troll pays, two steps earlier. The troll is a missable
                // fifteen-minute event whose whole point is that catching it matters; paying its
                // prize again, unconditionally, to everyone who walks to the altar made it a
                // decoration. Whoever missed the troll lost nothing at all.
                //
                // So the seeds live on the troll alone now, and missing it means gathering them
                // the ordinary way — brutes and shamans carry them. That is the intended shape:
                // kill the troll or do it yourself. It costs this act the "arrive and fight
                // without a trip home" guarantee the other three keep; that is the price of the
                // troll meaning something, and it is paid knowingly.
                ["bf-find"] = new[] { ("ArrowBronze", 40), ("MeadHealthMedium", 3) },
                ["sw-find"] = new[] { ("WitheredBone", 3), ("MeadPoisonResist", 5) },
                ["mt-find"] = new[] { ("DragonEgg", 3), ("MeadFrostResist", 5) },
                ["pl-find"] = new[] { ("GoblinTotem", 5), ("MeadHealthMedium", 5) },
                ["mq-eikthyr"] = new[] { ("PickaxeAntler", 1) },

                // Act II. Ore rather than ingots where the act is about learning to smelt, ingots
                // where it is about getting on with it — bf-copper pays raw so the smelter step has
                // a reason to exist, bf-smelter pays raw again to feed it, and bf-bronze pays
                // finished bronze so the armour is a decision rather than another smelting trip.
                ["bf-arrive"] = new[] { ("Torch", 1), ("ArrowFlint", 40) },
                // NO surtling cores here any more, and this is load-bearing rather than tidying.
                //
                // They used to be paid here on the rule that the run gates on the FIGHT and never
                // on a scavenger hunt: a smelter needs cores, cores are in crypts, so the step
                // paid them rather than quietly sending the player crypt-hunting. That rule was
                // right when the crypt was not on the questline. It now is — bf-tomb finds the
                // chambers and bf-crypt dives them — so the hunt is the content, not a detour
                // around it.
                //
                // Worse than redundant: bf-copper runs BEFORE bf-crypt, and CollectItem latches on
                // what is held. Eight free cores meant the ten-core dive was most of the way done
                // before the player found the door, and a bigger handout would have completed it
                // on sight. That is the Ship-category trap in a different costume — a step that
                // reads as satisfied because an earlier step paid for it.
                ["bf-copper"] = new[] { ("CopperOre", 20), ("TinOre", 10), ("Coal", 20) },
                ["bf-portal"] = new[] { ("FineWood", 20), ("SurtlingCore", 4), ("GreydwarfEye", 10) },
                // The plant step pays the QUEEN BEE the hive step needs, so the beehive is
                // buildable when asked — the same lesson the smelter's surtling cores taught.
                ["bf-plant"] = new[] { ("CarrotSeeds", 20) },
                ["mq-tame"] = new[] { ("Carrot", 20), ("RawMeat", 10) },
                // Thirty cores, which is a smelter, a kiln and eleven portals — a lifetime
                // supply by any honest reckoning (owner: "getting surtling cores is not fun").
                //
                // Deliberately paid AFTER the smelter rather than before: cores are what a smelter
                // COSTS, so the step still makes you crawl one burial chamber. You do the unfun
                // thing once, prove it, and never do it again. Handing them over earlier would
                // skip the part that gives the reward its meaning.
                // The torches are paid on FINDING the chambers, not on leaving them: the step they
                // are for is the one that comes next, and light handed over after the dark is a
                // reward for a fight you have already had.
                ["bf-tomb"] = new[] { ("Torch", 4), ("Resin", 20) },
                ["bf-crypt"] = new[] { ("ArrowFlint", 60), ("Coal", 20) },
                // Five cores, not thirty. Thirty was "never crawl a crypt again" made literal, and
                // it retired the dungeon the act had just introduced. Five covers the portal two
                // steps later with a little spare; anything more comes back out of the ground.
                ["bf-smelter"] = new[] { ("CopperOre", 30), ("TinOre", 15), ("Coal", 30), ("SurtlingCore", 5) },
                ["bf-intercept"] = new[] { ("Bronze", 5), ("MeadHealthMedium", 4) },
                ["bf-raft"] = new[] { ("Sausages", 10), ("Wood", 40) },
                ["bf-cart"] = new[] { ("BronzeNails", 40), ("Wood", 40) },
                ["bf-haldor"] = new[] { ("Coins", 300) },
                ["bf-bronze"] = new[] { ("Bronze", 10), ("ArrowBronze", 40) },
                ["bf-storm"] = new[] { ("Coal", 20), ("LeatherScraps", 20), ("MeadHealthMedium", 3) },
                ["bf-cull"] = new[] { ("ShieldBronzeBuckler", 1), ("ArrowBronze", 40), ("Resin", 30), ("MeadHealthMedium", 4) },
                ["bf-brute"] = new[] { ("ArmorRootChest", 1), ("ArmorRootLegs", 1) },
                // The seeds are the point, and since bf-find stopped paying them too they are now
                // the ONLY ones handed out: the Elder's altar wants three, the troll has three,
                // and anyone who lets the fifteen minutes run out gathers them from shamans and
                // brutes instead. The act finale still does not gate on drop luck — the troll is
                // a guaranteed payout for a fight you chose to take, not a roll.
                //
                // And a hoard, because a missable fight wants a prize worth hurrying for. Hide
                // enough for real armour rather than a sample, plus what the thing had been
                // sitting on. A troll should feel like the richest thing in the Black Forest,
                // which it now is by a distance.
                // Moved from Act II with the step. Re-pointed at what a MEADOWS troll should pay:
                // the hide (the act's only real armour), deer trophies it had already broken and
                // was carrying, and coin. NO AncientSeed — those are the Elder's key and belong an
                // act away; handing them out here would let a player walk into Act II holding its
                // finale.
                ["mq-troll"] = new[] { ("TrollHide", 20), ("TrophyDeer", 3), ("Coins", 150), ("Amber", 5) },
                ["bf-elder"] = new[] { ("CryptKey", 1) },

                // Acts III-V, thin like their chains. Each pays the next step's tedious part and
                // the pre-boss step pays that boss's summoning items, on the Act I pattern.
                ["sw-arrive"] = new[] { ("MeadPoisonResist", 5) },
                ["sw-cull"] = new[] { ("ArrowIron", 40), ("ShieldIronTower", 1), ("WitheredBone", 3), ("MeadPoisonResist", 5), ("MaceIron", 1) },
                ["sw-scrap"] = new[] { ("Coal", 30), ("IronNails", 40) },
                ["sw-fermenter"] = new[] { ("Honey", 20), ("Thistle", 20) },
                ["sw-storm"] = new[] { ("Iron", 10), ("MeadHealthMedium", 4) },
                ["sw-ironbar"] = new[] { ("Iron", 20), ("Coal", 30) },
                ["sw-abom"] = new[] { ("MeadHealthMedium", 4), ("Sausages", 10) },
                // Carries sw-karve's old payout as well — see the note beside sw-sail's definition.
                ["sw-sail"] = new[] { ("IronNails", 40), ("Wood", 40), ("Sausages", 10), ("MeadHealthMedium", 3) },
                ["sw-bonemass"] = new[] { ("Wishbone", 1) },

                ["mt-arrive"] = new[] { ("MeadFrostResist", 5), ("WolfPelt", 10) },
                ["mt-cull"] = new[] { ("ArmorWolfChest", 1), ("ArmorWolfLegs", 1), ("ArrowFrost", 40), ("DragonTear", 2), ("DragonEgg", 3) },
                ["mt-golem"] = new[] { ("Crystal", 10), ("SwordSilver", 1) },
                ["mt-silver"] = new[] { ("Silver", 30), ("Coal", 30) },
                ["mt-storm"] = new[] { ("Silver", 10), ("WolfMeatSkewer", 5) },
                ["mt-moder"] = new[] { ("DragonTear", 5) },

                ["pl-arrive"] = new[] { ("ArmorPaddedCuirass", 1), ("ArmorPaddedGreaves", 1) },
                ["pl-storm"] = new[] { ("LoxPie", 5), ("MeadHealthMedium", 5) },
                ["pl-cull"] = new[] { ("BlackMetal", 20), ("ArrowNeedle", 40), ("SwordBlackmetal", 1), ("LoxMeat", 10), ("CapeLox", 1) },
                ["pl-berserker"] = new[] { ("GoblinTotem", 5) },
                ["pl-windmill"] = new[] { ("Barley", 30), ("BarleyFlour", 20) },
            };

        /// <summary>
        /// Heat granted by a questline step. Flat and hardcoded rather than config-driven: the
        /// questline's real payment is the items, and the heat is only there so finishing a step
        /// still nudges the world's difficulty the way finishing a task does.
        /// </summary>
        private const float MainQuestHeatReward = 1f;

        /// <summary>
        /// The boon pool.
        ///
        /// Rebalanced in alpha34 (owner, on playing alpha33: "we need more boon types. There are
        /// like three sta ones, and they seem a bit lack luster since we already regen quite fast").
        /// It was five: Enduring, Vigorous, Cat's Breath, Marathoner and Acrobat — five of seventeen
        /// slots spent on a problem the run's BASELINE already solves, since every run starts with
        /// move stamina x0.5, regen x2.5 and all costs x0.75. They are now one boon, Tireless, worth
        /// picking on its own, and the four freed slots went on categories the pool had none of.
        ///
        /// Since the classes (2026-09-27) the pool holds two kinds of boon. Rows with no ClassId are
        /// GENERAL: Odin's loans, offered three at a time by the wheel and the newest taken back on
        /// death. Rows with a ClassId belong to a way (ClassLadder) and are its kit: never offered,
        /// never taken on death, granted only by the ladder through BoonEngine.Grant. The nine that
        /// moved kept their ids, so a run saved before the move still restores what it held. The
        /// class table and this pool must agree; ValidateClassLadder logs where they do not.
        /// </summary>
        internal static List<BoonDefinition> DefaultBoons() => new List<BoonDefinition>
        {
            new BoonDefinition { Id = "fleet", Display = "Fleet-footed", IsPassive = true,  Description = "Move and run faster." },
            new BoonDefinition { Id = "sharp", Display = "Sharpened",    IsPassive = true,  Description = "Your weapons deal 20% more damage." },
            new BoonDefinition { Id = "brother", ClassId = "hunter", Display = "Packbrother", IsPassive = false, CooldownSeconds = 240f, Description = "Call your pack: two wolves fight for you, and the next call brings back any that fell." },
            // Testable from Act I: you tame a boar on the hearth track, so this has something to
            // work on long before a boss falls.
            new BoonDefinition { Id = "menagerie", ClassId = "hunter", Display = "Menagerie", IsPassive = false, CooldownSeconds = 90f, Description = "Odin lends a beast \u2014 of the lands you have opened. Cast again to trade it back." },
            // Beside Menagerie on the Hunter's second rung (owner, 2026-09-28). A switch rather than
            // a spell - no cooldown, no charges - because it changes the KIND of Thor's bow's
            // elemental damage and never the amount; see BoonEffects.ActivateElemental.
            new BoonDefinition { Id = "elemental", ClassId = "hunter", Display = "Elemental Arrows", IsPassive = false, CooldownSeconds = 0f, Description = "Thor\u2019s bow loosens lightning, fire or frost. Frost slows what it strikes." },
            new BoonDefinition { Id = "hearthlight", ClassId = "volva", Display = "Hearthlight", IsPassive = true, Description = "A mending warmth: you and every ally within 15 m heal 3 a second, more with every god felled." },
            new BoonDefinition { Id = "shepherd", ClassId = "hunter", Display = "Shepherd", IsPassive = true, Weight = 3, Description = "Every animal on your side gains a star: twice the health, half again the bite. They keep up with you." },
            // Skeletons used to wait for Act II: a Black Forest answer to a Meadows problem, with the
            // flavour of the burial chambers. That was MinBosses = 1, then the Völva's rung 2. Since
            // 2026-10-08 (class balance) they are her rung 1, from the choice itself: Hearthlight mends
            // whoever is at her side, so she needs allies from the start. MinBosses only gates the
            // wheel, which never deals a way's boons.
            new BoonDefinition { Id = "bonecaller", ClassId = "volva", Display = "Bonecaller", IsPassive = false, CooldownSeconds = 120f, Description = "Raise two skeletons to fight for you; the next call raises any that fell." },
            new BoonDefinition { Id = "mule",  Display = "Packmule",     IsPassive = true,  Description = "Carry 100 more weight." },
            new BoonDefinition { Id = "hearty", Display = "Hearty",      IsPassive = true,  Description = "+15 max health." },
            // Owner, 2026-09-28: "We need another boon. 'stuffed' - food lasts for hours." Meals burn
            // at a quarter speed while it is held; the minutes already banked stay when it goes.
            new BoonDefinition { Id = "stuffed", Display = "Stuffed", IsPassive = true, Description = "Every meal lasts four times as long." },
            new BoonDefinition { Id = "tireless", Display = "Tireless",  IsPassive = true,  Description = "+25 max stamina, faster recovery, cheaper dodges." },
            new BoonDefinition { Id = "woodsman", Display = "Woodsman", IsPassive = true, Description = "Woodcutting skill to 60. Trees fall fast." },
            // --- Skills, refilled (2026-09-27) ---
            //
            // Hunter and Warrior went to the ways and took two of the pool's three skill boons with
            // them. These three are skills every run leans on and none teaches: Miner gated to the
            // Black Forest, where the first ore is, since in the Meadows there is nothing to swing
            // a pickaxe at.
            new BoonDefinition { Id = "miner",    Display = "Miner",        IsPassive = true, MinBosses = 1, CoveredBy = new[] { "craftsman" }, Description = "Pickaxe skill to 50. Rock and ore give way faster." },
            new BoonDefinition { Id = "wayfarer", Display = "Wayfarer",     IsPassive = true, CoveredBy = new[] { "poet" }, Description = "Run, jump and swim skill to 50." },
            new BoonDefinition { Id = "steady",   Display = "Steady Hands", IsPassive = true, CoveredBy = new[] { "hirdman" }, Description = "Blocking skill to 50. Parries come easier." },
            new BoonDefinition { Id = "hunter", ClassId = "hunter", Display = "Hunter",   IsPassive = true, Description = "Bow and sneak skill to 50, and you make less noise. Straighter shots, quieter feet." },
            new BoonDefinition { Id = "warrior", ClassId = "berserker", Display = "Warrior",  IsPassive = true, Description = "Axe, sword and club skill to 50. Fury: every hit that lands +5% damage, to +50% at ten; from five, each hit heals a tenth of its damage." },
            // The first skill boon that is not a one-off grant (owner: "a boon that gives
            // accelerated skills"). The other three hand you a level in one skill and are done;
            // this pays out in whatever you actually spend the run doing, which makes it a pick for
            // a long saga rather than for the next fight. It rides the world's own SkillGainRate on
            // top of the baseline — see RefreshRateBoons.
            new BoonDefinition { Id = "study", Display = "Quick Study", IsPassive = true, Description = "Every skill rises far faster, in whatever you do." },
            // The other half of the same idea, on the other baseline rate. Windfall doubles what is
            // ALREADY in the pack, once; this multiplies what the land gives up for the rest of the
            // run — a burst against a rate, which is why both are worth holding.
            new BoonDefinition { Id = "bounty", Display = "Bountiful", IsPassive = true, Description = "Everything the land yields comes in far greater measure." },

            // --- Resistances (alpha34) ---
            //
            // Gated, because they are BIOME-SHAPED: frost resistance in the Meadows is a wasted
            // pick, and an offer only holds three options. The gates are one biome early on
            // purpose — being handed the swamp's answer while finishing the Black Forest is
            // preparation, whereas being handed it in the swamp is a rescue.
            new BoonDefinition { Id = "irongut",   Display = "Irongut",      IsPassive = true, MinBosses = 1, Description = "Resistant to poison." },
            new BoonDefinition { Id = "coldblood", Display = "Coldblooded",  IsPassive = true, MinBosses = 2, Description = "Resistant to frost." },
            new BoonDefinition { Id = "fireblood", Display = "Fire-blooded", IsPassive = true, MinBosses = 2, Description = "Resistant to fire." },
            // The physical two (2026-09-27), on the same rule. Blunt is ungated because the
            // Meadows already has it — Greydwarf brutes, and trolls wander in from the forest.
            // Pierce waits for two gods: its enemies are Mountain drakes, deathsquitos and Fuling
            // archers, Acts IV and V, and this is the one-biome-early handing of the answer.
            new BoonDefinition { Id = "thickskin", Display = "Thick-skinned", IsPassive = true, MinBosses = 0, Description = "Resistant to blunt. Clubs, brutes and trolls hit softer." },
            new BoonDefinition { Id = "hardshell", Display = "Hardshell",     IsPassive = true, MinBosses = 2, Description = "Resistant to pierce. Arrows, stingers and spears bite less." },

            // --- On-kill (alpha34) ---
            //
            // The first boons that reward AGGRESSION rather than raising a stat. They ride the
            // Character death hook the questline already uses, so they cost nothing structurally.
            new BoonDefinition { Id = "bloodthirst", Display = "Bloodthirst", IsPassive = true, Description = "Every kill heals you." },
            new BoonDefinition { Id = "relentless",  Display = "Relentless",  IsPassive = true, Description = "Every kill restores stamina." },

            // --- Risk (alpha34) ---
            //
            // The first boons that COST something. Every other boon in the pool is pure gain, which
            // makes an offer a question of which number goes up; these make it a decision. Both
            // spell the cost out in the description — a downside the player did not see coming
            // would be a different thing entirely.
            new BoonDefinition { Id = "glasscannon", Display = "Glass Cannon", IsPassive = true, Description = "+40% weapon damage. -30% max health." },
            new BoonDefinition { Id = "reckless",    Display = "Reckless",     IsPassive = true, Description = "+50% weapon damage. You take 25% more." },
            // The third (2026-09-27), and the first whose cost is the mode's own dial: Sharpened's
            // +20%, paid for in heat — Slow Burn run backwards. The heat half is the host's
            // (AddHeat); the damage half rides BoonEffects' weapon product like the other two.
            new BoonDefinition { Id = "stoker",      Display = "Stoker",       IsPassive = true, Description = "+20% weapon damage. Heat rises 25% faster." },

            // --- Heat (alpha34) ---
            //
            // Boons that engage the mode's own difficulty dial. Slow Burn buys slack; Forge-fed
            // rewards running hot, which turns "work both quest tracks" from merely harder into a
            // build.
            new BoonDefinition { Id = "slowburn", Display = "Slow Burn", IsPassive = true, Description = "Heat rises 25% slower." },
            new BoonDefinition { Id = "forgefed", Display = "Forge-fed", IsPassive = true, Description = "Your weapons hit harder the hotter the run." },
            // One more on the dial (2026-09-27). Every completion raises heat and lends health; Kindling
            // makes the completion pay more for what it costs — the same trade, struck harder, which
            // rewards working both quest tracks the way Forge-fed does. Read by the host
            // (GrantCompletionHealth), so BoonEffects has nothing to apply for it.
            new BoonDefinition { Id = "kindling", Display = "Kindling", IsPassive = true, Description = "Every completion pays twice the health." },

            new BoonDefinition { Id = "wind",  Display = "Second Wind",  IsPassive = false, CooldownSeconds = 120f, Description = "Heals you and nearby allies for 10s." },
            new BoonDefinition { Id = "ember", Display = "Emberskin",    IsPassive = false, CooldownSeconds = 180f, Description = "Cloak of flames burns nearby foes for 30s." },
            new BoonDefinition { Id = "way",   Display = "Waystone",     IsPassive = false, Description = "Teleport to the next boss altar. One charge." },
            new BoonDefinition { Id = "windfall", Display = "Windfall",  IsPassive = false, Description = $"Double every stack you carry. {BoonEffects.WindfallCharges} charges, never refills." },
            // The two keys Mending and Unseen gave up when they went to the ways (2026-09-27), taken
            // by actives that answer the saga's chores rather than its fights: a raid on the base,
            // and a map that is all fog. Both are GM commands with a cooldown and a reason — the
            // repair AoE, and the reveal the game does itself as you walk, made wider.
            new BoonDefinition { Id = "mend",     Display = "Mending Hands", IsPassive = false, CooldownSeconds = 180f, Description = "Every wall, roof and post within 20 m is made whole." },
            new BoonDefinition { Id = "farsight", Display = "Farsight",      IsPassive = false, CooldownSeconds = 300f, Description = "The map within four hundred metres is known to you." },
            // Both ride commands the GM mod has had for years (CastHealAOE, ToggleGhostMode), which
            // is the whole point of BoonEffects: a boon is a legacy cheat with a cooldown and a
            // reason. A burst heal where Second Wind is a window, and an escape where the mode had
            // none at all.
            new BoonDefinition { Id = "shaman", ClassId = "volva", Display = "Mending", IsPassive = false, CooldownSeconds = 90f, Description = "Cast a healing burst where you stand. Heals you and your own." },
            new BoonDefinition { Id = "unseen", ClassId = "hunter", Display = "Unseen", IsPassive = false, CooldownSeconds = 150f, Description = "Nothing can see you for 20s. Walk away from anything." },
            // --- The ways' new abilities (classes, 2026-09-27) ---
            //
            // Held, keyed and labelled before they did anything (they said "not ready" when pressed);
            // every one has its effect in BoonEffects now.
            new BoonDefinition { Id = "wrath",  ClassId = "volva",     Display = "Thor\u2019s Wrath", IsPassive = false, CooldownSeconds = 60f,  Description = "Call lightning down where you aim. Everything within six metres takes it." },
            new BoonDefinition { Id = "rend",   ClassId = "berserker", Display = "Rend",       IsPassive = false, CooldownSeconds = 20f,  Description = "A sweep of the blade around you: every foe within reach bleeds." },
            new BoonDefinition { Id = "rage",   ClassId = "berserker", Display = "Blood Rage", IsPassive = false, CooldownSeconds = 120f, Description = "Fills your Fury and holds it full for 15 s. You take 25% more while it lasts." },
            new BoonDefinition { Id = "warcry", ClassId = "berserker", Display = "Warcry",     IsPassive = false, CooldownSeconds = 90f,  Description = "Stagger every foe within eight metres, not the gods, and fill half your Fury." },

            // --- The four ways of 2026-09-28 ---
            //
            // Each a passive and three rungs, like the first three. The numbers in these lines are
            // BoonEffects' constants (the block under "The four ways"), so a change there is a change
            // here.

            // Húskarl - Halvard, who stood where he was put.
            new BoonDefinition { Id = "hirdman",   ClassId = "huskarl", Display = "Hirdman",      IsPassive = true,  Description = "Blocking and spear skill to 50, +20 max health. Guard: a block costs half the stamina and heals 4, a parry heals 10." },
            new BoonDefinition { Id = "bash",      ClassId = "huskarl", Display = "Shield Bash",  IsPassive = false, CooldownSeconds = 25f,  Description = "Stagger what stands in front of you." },
            new BoonDefinition { Id = "bulwark",   ClassId = "huskarl", Display = "Shield Wall",  IsPassive = false, CooldownSeconds = 120f, Description = "Twenty seconds of a wall: blows of every kind land softer, and Guard heals double." },
            new BoonDefinition { Id = "laststand", ClassId = "huskarl", Display = "Last Stand",   IsPassive = false, CooldownSeconds = 240f, Description = "Six seconds nothing can end, then half your health back." },

            // Skald - Ormr, who sang the rest of them onward.
            new BoonDefinition { Id = "poet",      ClassId = "skald",   Display = "Poet",           IsPassive = true,  Description = "Run, jump and swim skill to 50. The road is shorter for a singer." },
            // The three songs are standing: the Marching Song starts by itself and a key switches the song (no cooldown); the allies' half is a per-creature
            // SE_Stats, not the legacy pet blessing (see BoonEffects.Ways.cs, SwitchSong and LayWarSong).
            new BoonDefinition { Id = "march",     ClassId = "skald",   Display = "Marching Song",  IsPassive = false, CooldownSeconds = 0f, Description = "The song you start on, and it stays: +20% speed, and breath that comes back half again as fast. Switching songs: a crescendo, every 20 s." },
            new BoonDefinition { Id = "warsong",   ClassId = "skald",   Display = "War Song",       IsPassive = false, CooldownSeconds = 0f, Description = "Sing it and it stays: +25% damage for you and every ally within 15 m." },
            new BoonDefinition { Id = "bragi",     ClassId = "skald",   Display = "Saga of Bragi",  IsPassive = false, CooldownSeconds = 0f, Description = "Sing it and it stays: you and every ally within 15 m mend 3 a second, more with every god felled." },

            // Sæfari - Ragna, who was never once afraid of water.
            new BoonDefinition { Id = "seafarer",  ClassId = "saefari", Display = "Seafarer",   IsPassive = true,  Description = "Swim skill to 60, spear skill to 50. The water never tires you; your Ward walks with you on land, a tier weaker but never below I; fittings cost you half, your ship sails a tier above them, and the sea pays you double." },
            new BoonDefinition { Id = "undertow",    ClassId = "saefari", Display = "Undertow",    IsPassive = false, CooldownSeconds = 20f, Description = "A wave bursts from you - around your ship, at sea: everything within six metres but the gods is staggered, thrown back and soaked." },
            new BoonDefinition { Id = "stormcaller", ClassId = "saefari", Display = "Stormcaller", IsPassive = false, CooldownSeconds = 120f, Description = "Twenty seconds in which your Ward strikes every second, twice as far." },
            new BoonDefinition { Id = "sealegs",   ClassId = "saefari", Display = "Sea Legs",   IsPassive = false, CooldownSeconds = 300f, Description = "Five minutes in which neither cold nor wet can reach you." },

            // Smiðr - Dvalinn, who built the hall they all died in.
            new BoonDefinition { Id = "craftsman",     ClassId = "smidr", Display = "Craftsman",          IsPassive = true,  Description = "Woodcutting and pickaxe skill to 50, +100 carry. Forge-skin: armour half again; your gear never wears; your walls within 20 m take no wear, and what you build past their limits stands only while you are near." },
            new BoonDefinition { Id = "watchpost",     ClassId = "smidr", Display = "Watch-post",         IsPassive = false, CooldownSeconds = 60f,  Description = "A ballista rises where you stand and shoots what comes, until it falls, you leave it behind, or you raise another." },
            new BoonDefinition { Id = "fieldforge",    ClassId = "smidr", Display = "Field Forge",        IsPassive = false, CooldownSeconds = 300f, Description = "A bench and a forge rise at your feet for ninety seconds." },
            new BoonDefinition { Id = "mastersminute", ClassId = "smidr", Display = "Master’s Minute", IsPassive = false, CooldownSeconds = 600f, Description = "One minute in which building costs nothing." },
        };
    }
}
