using System.Collections.Generic;
using ICanShowYouTheWorld.RunMode;

namespace ICanShowYouTheWorld.Services
{
    /// <summary>One line of the run's book: which act, what was done, and what was said.</summary>
    public struct ChronicleEntry
    {
        public string Act;
        public string Step;
        public string Line;
    }

    /// <summary>
    /// Orchestrates Run Mode: lifecycle (start/abandon/finish), per-frame polling,
    /// resume-after-reload, and scoring. The engines it owns (challenges, boons, heat)
    /// are pure logic; this service is the only piece that touches the live game.
    /// </summary>
    public interface IRunService
    {
        /// <summary>True while a run is in progress.</summary>
        bool IsRunActive { get; }

        /// <summary>True while the GM mod's keys must be dead: a run is live, or the world is in Zen.</summary>
        bool GmKeysGated { get; }

        /// <summary>Wall-clock seconds elapsed in the current run (0 when inactive).</summary>
        float ElapsedSeconds { get; }

        /// <summary>Current heat (0 when inactive).</summary>
        float Heat { get; }

        /// <summary>
        /// Live score while a run is active; the score of the last finished run otherwise.
        /// </summary>
        float CurrentScore { get; }

        /// <summary>Boss splits recorded this run, formatted as "Eikthyr  12:34".</summary>
        IReadOnlyList<string> Splits { get; }
        float SpiritCloseness { get; }
        float LightUrgency { get; }
        int LightsBurning { get; }
        int LightsTaken { get; }
        int LightsLost { get; }
        string ActCardTitle { get; }
        string ActCardEpigraph { get; }
        float ActCardShownAt { get; }
        bool DevMode { get; }
        HearthRecords Records { get; }

        /// <summary>Challenge engine for the current run; null when inactive.</summary>
        ICanShowYouTheWorld.RunMode.ChallengeEngine Challenges { get; }

        /// <summary>
        /// The act the run is currently in; null when inactive. Derived from the world's defeated
        /// bosses rather than stored, so it cannot disagree with the world.
        /// </summary>
        ICanShowYouTheWorld.RunMode.ActDefinition CurrentAct { get; }

        /// <summary>
        /// The act with this numeral ("I", "IV"), or null. How the BOOK turns a chronicle entry -
        /// which stores only the numeral - back into a chapter with a title and a passage.
        /// </summary>
        ICanShowYouTheWorld.RunMode.ActDefinition ActByNumeral(string numeral);

        /// <summary>
        /// The run's stash — things set aside that follow the player between bases and acts; null
        /// when inactive. See <see cref="ICanShowYouTheWorld.RunMode.RunStash"/>.
        /// </summary>
        IReadOnlyList<ICanShowYouTheWorld.RunMode.StashEntry> StashEntries { get; }

        /// <summary>Unspent Homeward charges — one per boss felled, spent with Keypad 9.</summary>
        int HomewardCharges { get; }
        bool HomewardReady { get; }
        float HomewardCooldown { get; }

        /// <summary>The way this run has taken up (a ClassLadder id), or null for none or no run.</summary>
        string ClassId { get; }

        /// <summary>
        /// What Thor's bow looses now - "lightning", "fire" or "frost" - for the HUD's Elemental
        /// Arrows row. Lightning outside a run and for any run not holding the switch.
        /// </summary>
        string BowElement { get; }

        /// <summary>
        /// True while the Skald's song (march, warsong or bragi) is being sung: the chosen one, and after the
        /// Queen the one before it. False for any other id, and with no run. The ability bar marks it.
        /// </summary>
        bool IsSung(string boonId);

        /// <summary>
        /// The way's mirror in the Skills window - 0, 33, 66 or 100 by rungs learned - for the HUD's
        /// THE WAY block. 0 with no way held or no run.
        /// </summary>
        int WaySkillLevel { get; }

        /// <summary>True while a way is on offer and not yet chosen.</summary>
        bool ClassChoicePending { get; }

        /// <summary>The ways a run may take up — the static v1 table.</summary>
        IReadOnlyList<ICanShowYouTheWorld.RunMode.ClassDefinition> Classes { get; }

        /// <summary>
        /// Gods down in this world, as the boon gate reads it (derived from the world's keys, not
        /// stored); 0 with no run. The way's ladder is paced by it, so the HUD needs it to say
        /// which rungs are due.
        /// </summary>
        int DefeatedBosses { get; }

        /// <summary>Null, or a line saying the way has something due to be learned at the graves.</summary>
        string ClassNotice { get; }

        /// <summary>
        /// Takes up a way and learns whatever of it is due now. Refused (with a message) if a way
        /// is already held or the id is unknown — a run holds one.
        /// </summary>
        void ChooseClass(string classId);

        /// <summary>True while the player has things lying where they died. Gated back with PageDown.</summary>
        bool CorpseWaiting { get; }
        float CorpseGateCooldown { get; }

        /// <summary>The run's book: what it has been through, in order. See RunService.Chronicle.</summary>
        System.Collections.Generic.IEnumerable<ChronicleEntry> Chronicle { get; }

        /// <summary>
        /// Everything the saga has said this run, oldest first - the record behind the BOOK's HEARD
        /// page. Exists because centre-screen text erases itself and this mode says a great deal.
        /// </summary>
        System.Collections.Generic.IEnumerable<ICanShowYouTheWorld.RunMode.SagaTranscript.Line> Transcript { get; }

        /// <summary>True when the saga menu should open itself on entering a world. See RunService.</summary>
        bool WantsLobbyShown { get; }

        /// <summary>Told to the service once the window has acted on that offer.</summary>
        void LobbyOfferTaken();

        /// <summary>
        /// Where Eikthyr's Herald is ("north-east, 180m") while its questline step is in play;
        /// null otherwise.
        /// </summary>
        string QuestBearing { get; }

        /// <summary>
        /// A standing WARNING rather than a direction - currently only "a step in play needs
        /// the dark, and it is day". Drawn under the bearing, not instead of it: see
        /// RunService.QuestNotice for why the two must not compete for one line.
        /// </summary>
        string QuestNotice { get; }

        /// <summary>
        /// Every saga recipe with live have/need counts, for the FORGE page. Empty outside a run.
        /// </summary>
        /// <remarks>
        /// Read from the anvil’s own conversions and the registered bench recipes rather than
        /// from a table written for the UI - see SagaItems.DescribeRecipes.
        /// </remarks>
        System.Collections.Generic.IReadOnlyList<RunMode.SagaRecipeCard> Recipes { get; }

        /// <summary>Max health lent by completions so far this run.</summary>
        float EarnedHealth { get; }

        /// <summary>Moves every unequipped material into the stash; returns how many items moved.</summary>
        int DepositMaterials();

        /// <summary>Takes everything of one stashed kind back, by index into <see cref="StashEntries"/>.</summary>
        void WithdrawStash(int index);

        /// <summary>Boon engine for the current run; null when inactive.</summary>
        ICanShowYouTheWorld.RunMode.BoonEngine Boons { get; }

        /// <summary>
        /// Whether the injected Character.OnDeath hook can be relied upon. True once the hook
        /// has actually fired, and optimistically true for a 60s grace window from the start
        /// of a run — the hook can only prove itself once something dies.
        ///
        /// The challenge pool is built optimistically, so kill challenges are dealt regardless.
        /// If the window closes with the hook still silent, the run raises a HUD notice; the
        /// active set is not re-drawn mid-run.
        /// </summary>
        bool KillHookAvailable { get; }

        /// <summary>Begin a new run. No-op (with a HUD message) if a run cannot be started.</summary>
        void StartRun();

        /// <summary>Give up the current run: restore world modifiers, drop boons, delete saved state.</summary>
        void AbandonRun();

        /// <summary>Reroll the challenge in the given slot, charging the configured heat cost.</summary>
        void RerollChallenge(int slot);

        /// <summary>Per-frame update, driven by CheatController.Update.</summary>
        void Tick(float dt);

        /// <summary>Permanent-record one-liner for the lobby UI.</summary>
        string LobbySummary();
    }
}
