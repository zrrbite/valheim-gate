using System;
using System.IO;
using UnityEngine;

namespace ICanShowYouTheWorld.Core
{
    /// <summary>
    /// Interface for mod configuration. Allows for testing and future extensibility.
    /// </summary>
    public interface IConfiguration
    {
        // === Pet System ===
        float PetBuffRadius { get; set; }
        float PetBuffMultiplier { get; set; }
        float PetHealthMultiplier { get; set; }

        // === Combat System ===
        int DefaultDamageCounter { get; set; }
        int DamageCounterIncrement { get; set; }
        float SpeedIncrement { get; set; }
        float DefaultRunSpeed { get; set; }

        // === AoE & Buff System ===
        float DefaultAoePower { get; set; }
        float AoePowerIncrement { get; set; }
        float RenewalTickInterval { get; set; }
        float GuardianGiftRadius { get; set; }
        float CloakOfFlamesRadius { get; set; }
        float CloakOfFlamesDamage { get; set; }
        float AoeRenewalRadius { get; set; }

        // === Teleport System ===
        float TeleportSafeFallDistance { get; set; }
        bool TeleportRequireGodMode { get; set; }

        // === Cleanup System ===
        float TrashCleanupRadius { get; set; }

        // === UI Settings ===
        float TrackingWindowWidth { get; set; }
        float TrackingWindowHeight { get; set; }
        float ModesWindowWidth { get; set; }
        float ModesWindowHeight { get; set; }
        float PetsWindowWidth { get; set; }
        float PetsWindowHeight { get; set; }
        float UiScale { get; set; }
        float TrackingRange { get; set; }
        float PetDisplayRange { get; set; }

        // === Run Mode ===
        float RunResourceRate { get; set; }
        float RunSkillGainRate { get; set; }
        float RunSkillBoonMultiplier { get; set; }
        float RunResourceBoonMultiplier { get; set; }
        float RunMoveStaminaRate { get; set; }
        float RunStaminaRegenRate { get; set; }
        float RunStaminaRate { get; set; }
        float RunHudMenuOffset { get; set; }
        float RunBuildScanRadius { get; set; }
        float RunDiscoverRadius { get; set; }
        float RunSidePanelX { get; set; }
        float RunDeerStarChance { get; set; }
        int RunDeerStarLevel { get; set; }
        float RunDeerGreylingChance { get; set; }
        float RunHomewardCooldownMinutes { get; set; }
        float RunCorpseGateCooldownMinutes { get; set; }
        int RunMessageWrapChars { get; set; }

        /// <summary>
        /// Centre-screen lines longer than this become a small top-left toast instead, with the full
        /// text kept on the HEARD page. 0 disables it and puts everything back on the centre.
        /// </summary>
        int RunToastOverChars { get; set; }
        bool RunSortCraftingByName { get; set; }
        bool RunShowHomestead { get; set; }
        float RunForestNoticeChance { get; set; }
        int RunForestNoticeChops { get; set; }
        int RunForestNoticeCount { get; set; }
        int RunForestNoticeLevel { get; set; }
        float RunFenRisenChance { get; set; }
        int RunFenRisenLevel { get; set; }
        int RunDeerGreylingMin { get; set; }
        int RunDeerGreylingMax { get; set; }
        int RunDeerGreylingLevel { get; set; }
        float RunDeerGreydwarfChance { get; set; }
        float RunWhisperSeconds { get; set; }
        float RunLightFadeSeconds { get; set; }
        float RunLightReachRadius { get; set; }
        int RunGathererLevel { get; set; }
        float RunGathererGrowthPerLight { get; set; }
        int RunLightForfeitLost { get; set; }
        bool RunDevMode { get; set; }
        bool RunAutoStash { get; set; }
        string RunLightMusic { get; set; }
        float RunStrayLightMinutes { get; set; }
        float RunLightConvergeSeconds { get; set; }
        int RunLightConvergeMax { get; set; }
        bool RunDeerLightning { get; set; }
        float RunHeatEnemyDamageWeight { get; set; }
        float RunHeatEnemyLevelUpWeight { get; set; }
        float RunHeatScoreWeight { get; set; }
        float RunParTimeMinutes { get; set; }
        float RunDeathHeatPenalty { get; set; }
        float RunRerollHeatCost { get; set; }
        float RunChallengeRefillSeconds { get; set; }
        float RunBoonOfferTimeoutSeconds { get; set; }
        float RunBossHpPerBoon { get; set; }
        float RunBossHpPerHeat { get; set; }
        string RunFinalBossKey { get; set; }
        string RunKeyLayout { get; set; }
        bool RunSeaDanger { get; set; }
        float RunSeaFullHeat { get; set; }
        float RunSeaPeakPerMinute { get; set; }
        float RunTrollCoinMultiplier { get; set; }
        float RunSeaCoinMultiplier { get; set; }

        // === Zen Mode ===
        float ZenCarryWeightRate { get; set; }
        float ZenFoodRate { get; set; }
        float ZenStaminaRate { get; set; }
        float ZenMoveStaminaRate { get; set; }
        float ZenStaminaRegenRate { get; set; }
        float ZenMomentMinutes { get; set; }
        float ZenHomewardCooldownMinutes { get; set; }
        float ZenResourceRate { get; set; }
        float ZenToolDamage { get; set; }
        float ZenHearthDamagePerRank { get; set; }
        float ZenHearthArmorPerRank { get; set; }
        float ZenHearthHealthPerRank { get; set; }

        // === Debug & System ===
        bool EnableDebugMode { get; set; }
        bool EnableDebugLogs { get; set; }
        string ConfigVersion { get; set; }

        // === Methods ===
        void Load();
        void Save();
        void ResetToDefaults();
    }

    /// <summary>
    /// Configuration implementation with JSON persistence.
    /// Settings are saved to Application.persistentDataPath/ICanShowYouTheWorld.json
    /// </summary>
    [Serializable]
    public class Configuration : IConfiguration
    {
        // === Pet System ===
        [SerializeField] private float petBuffRadius = 10f;
        [SerializeField] private float petBuffMultiplier = 1.2f;
        [SerializeField] private float petHealthMultiplier = 1.5f;

        // === Combat System ===
        [SerializeField] private int defaultDamageCounter = 1;
        [SerializeField] private int damageCounterIncrement = 1;
        [SerializeField] private float speedIncrement = 0.5f;
        [SerializeField] private float defaultRunSpeed = 7f;

        // === AoE & Buff System ===
        [SerializeField] private float defaultAoePower = 50f;
        [SerializeField] private float aoePowerIncrement = 10f;
        [SerializeField] private float renewalTickInterval = 1f;
        [SerializeField] private float guardianGiftRadius = 20f;
        [SerializeField] private float cloakOfFlamesRadius = 8f;
        [SerializeField] private float cloakOfFlamesDamage = 20f;
        [SerializeField] private float aoeRenewalRadius = 20f;

        // === Teleport System ===
        [SerializeField] private float teleportSafeFallDistance = 5f;
        [SerializeField] private bool teleportRequireGodMode = false;

        // === Cleanup System ===
        [SerializeField] private float trashCleanupRadius = 1f;

        // === UI Settings ===
        [SerializeField] private float trackingWindowWidth = 300f;
        [SerializeField] private float trackingWindowHeight = 250f;
        [SerializeField] private float modesWindowWidth = 325f;
        [SerializeField] private float modesWindowHeight = 550f;
        [SerializeField] private float petsWindowWidth = 200f;
        [SerializeField] private float petsWindowHeight = 250f;
        // 0 = auto: scale the UI so it keeps the same relative size it has on
        // a 800px-tall screen (the Steam Deck). Set explicitly to override.
        [SerializeField] private float uiScale = 0f;
        [SerializeField] private float trackingRange = 100f;
        [SerializeField] private float petDisplayRange = 50f;

        // === Run Mode ===
        [SerializeField] private float runResourceRate = 3f;
        [SerializeField] private float runSkillGainRate = 3f;

        // What Quick Study multiplies the baseline skill rate BY, so the two numbers stay
        // independent: raise the baseline and the boon is still worth the same relative jump.
        [SerializeField] private float runSkillBoonMultiplier = 3f;

        // What the Bountiful boon multiplies the baseline RESOURCE rate by. Lower than the skill
        // boon on purpose: skills are a curve the run cannot finish anyway, while drops are the
        // economy the whole act is paced against.
        [SerializeField] private float runResourceBoonMultiplier = 2f;
        [SerializeField] private float runMoveStaminaRate = 0.5f;
        [SerializeField] private float runStaminaRegenRate = 2.5f;

        // Multiplies EVERY stamina cost the player pays (Player.UseStamina scales its argument by
        // this before spending), so it reaches the drains the other two don't: blocking, dodging,
        // jumping, bows. Movement is scaled by this AND runMoveStaminaRate, which is intended —
        // exploring on foot is where a run spends most of its stamina.
        [SerializeField] private float runStaminaRate = 0.75f;

        // How far LEFT the run HUD slides while the crafting window or map is open, so both stay
        // readable and the HUD's buttons stay clickable. The right value depends on resolution and
        // UI scale, which is why it is a config knob rather than a constant.
        [SerializeField] private float runHudMenuOffset = 470f;

        // Radius, in metres, of the once-a-second scan that decides whether the player has built a
        // fire / bed / chest / door (the questline's build steps and the door task's gate). Wide
        // enough to take in a starter house from anywhere inside it, small enough that the scan
        // stays cheap; the scan stops altogether once all four have been found.
        [SerializeField] private float runBuildScanRadius = 20f;

        // How close counts as having FOUND a boss altar, for the questline's discovery steps.
        // Generous enough that arriving at the location registers without hunting for its exact
        // centre, tight enough that passing a mile away does not.
        [SerializeField] private float runDiscoverRadius = 30f;

        // How far from the left edge the bottom-left panels (tracker, stash) sit. They were flush
        // at 10px, which overlapped Valheim's own health/food readout (owner, alpha40: "they block
        // health and food") — and then 320 overshot ("TOO far right, they should only be moved just
        // past the health bar"). 190 clears the bar without stranding the panels mid-screen.
        //
        // Config rather than a constant because the right number depends on resolution and UI
        // scale, the same call as runHudMenuOffset. Both panels are draggable too, and keep where
        // they are put until the game window resizes.
        // 105 since 2026-09-28: the owner asked for "the same y as before, but 30px to the right"
        // after two attempts to anchor the panels to the game's health panel both missed.
        [SerializeField] private float runSidePanelX = 105f;

        // --- Eikthyr's Herd: the deer of Act I ---
        //
        // Eikthyr is the stag god, so his act's deer are his. None of this makes deer AGGRESSIVE —
        // they run AnimalAI, which has no attack at all — it makes them harder to catch and makes
        // killing one mean something.
        [SerializeField] private float runDeerStarChance = 0.5f;    // of unstarred deer met in Act I
        [SerializeField] private int runDeerStarLevel = 2;          // 2 = one star, 3 = two stars
        // ALWAYS, not sometimes: Eikthyr's deer are his, and killing one is noticed every
        // time. It was a 35% chance until the hunt became the act's centrepiece.
        [SerializeField] private float runDeerGreylingChance = 1.0f;
        // A pack, not a straggler: one greyling wandering up to the carcass reads as an
        // accident rather than the forest noticing. Starred to match — same convention as
        // runDeerStarLevel, where 2 is one star.
        // Long enough to plan around, short enough never to strand anyone. Boss charges are
        // spent first, so a boss kill still buys something this does not.
        [SerializeField] private float runHomewardCooldownMinutes = 10f;

        // Shorter than Homeward's ten. The walk back to a corpse is not a decision the way the trip
        // home is - it is the same walk you already made, with none of it left to find out - and the
        // death itself has already been paid for in heat and lost skill.
        [SerializeField] private float runCorpseGateCooldownMinutes = 4f;

        // Where the saga's centre-screen lines break.
        //
        // Valheim's own MessageHud centre text is one long line at a large size and does not wrap,
        // so a sentence runs off the side of the screen (owner: "Sometimes the Yellow large text is
        // too large and goes off screen, can we wrap it?"). Wrapping it OURSELVES rather than
        // reaching into the game's text component: these are our strings, the newline is ours to
        // insert, and nothing about the game's UI has to be touched to do it.
        //
        // Config rather than a constant for the same reason RunHudMenuOffset and RunSidePanelX are:
        // the right number depends on the screen and the UI scale, so it cannot be one value that
        // is right for everyone. Zero or less turns wrapping off.
        [SerializeField] private int runMessageWrapChars = 44;

        /// <summary>
        /// Ninety is a shade over two wrapped lines at the default width of 44.
        /// </summary>
        /// <remarks>
        /// Chosen as the point where a message stops being FEEDBACK and starts being a PASSAGE. One
        /// or two lines is something you take in without stopping - "The courier falls, and its cargo
        /// rises" - and anything longer is prose, which cannot be read before the next line replaces
        /// it and is the whole of the complaint this exists for.
        /// </remarks>
        [SerializeField] private int runToastOverChars = 90;

        // Asks VALHEIM to sort the crafting list alphabetically - see CraftingSort, which found the
        // game's own 'sortcraft' setting rather than building a search box over its panel. On by
        // default because the unsorted order is nobody's preference, and respectful of a deliberate
        // choice: CraftingSort only writes the key when it is unset or 'Original'.
        [SerializeField] private bool runSortCraftingByName = true;
        // The HOMESTEAD records panel. Off by default: it competed for room with the three
        // quest tracks. The records are still kept either way, so switching this on shows the
        // full history rather than starting from nothing.
        [SerializeField] private bool runShowHomestead = false;

        // Act II: the forest notices the axe. Every N chops, a chance that the Elder's children
        // come to look. Tuned to be occasional rather than constant — an ambush every time is a
        // tax on chopping, which is the lesson the contested deer kills already paid for.
        [SerializeField] private float runForestNoticeChance = 0.35f;
        [SerializeField] private int runForestNoticeChops = 25;
        [SerializeField] private int runForestNoticeCount = 3;
        [SerializeField] private int runForestNoticeLevel = 1;   // 2 = one star

        // Act III: the swamp does not let go of its dead. Chance that something you kill rises
        // as bone where it fell.
        [SerializeField] private float runFenRisenChance = 0.25f;
        [SerializeField] private int runFenRisenLevel = 1;
        [SerializeField] private int runDeerGreylingMin = 3;
        [SerializeField] private int runDeerGreylingMax = 5;
        [SerializeField] private int runDeerGreylingLevel = 2;
        // How often the pack is led by a greydwarf rather than being all greylings.
        [SerializeField] private float runDeerGreydwarfChance = 0.35f;
        // How often the act whispers while a dark step is in play. Rare on purpose: a line
        // every few seconds stops being unsettling and becomes chatter.
        [SerializeField] private float runWhisperSeconds = 90f;
        // How long a deer's light burns before the forest takes it, and how close you must
        // get. Short enough that the greydwarves genuinely matter, long enough that a fight
        // at the carcass is winnable first.
        [SerializeField] private float runLightFadeSeconds = 30f;
        [SerializeField] private float runLightReachRadius = 4f;
        // The Gatherer: 3 is two stars, which is the heaviest thing Act I ever puts in front
        // of a player. It arrives after the Herald, by which point they are armoured.
        [SerializeField] private int runGathererLevel = 3;
        // Extra health per light the forest got away with. The fight IS the scoreboard.
        [SerializeField] private float runGathererGrowthPerLight = 0.15f;
        // How many lights the forest may take before the hunt is forfeit. Set above the
        // step's own target, so losing takes real carelessness rather than bad luck.
        [SerializeField] private int runLightForfeitLost = 8;

        // Testing shortcuts. SHIPS FALSE and must be turned on by hand in the JSON — the
        // HUD says DEV whenever it is on, because a testing aid nobody can see is a testing
        // aid somebody will forget is running.
        [SerializeField] private bool runDevMode = false;

        // Materials go to the stash the moment they are picked up, minus anything a live
        // collect step is asking for (see RunService.AutoStashMaterials). OFF by default: it
        // removes the carry decision the stash's own design says to preserve for carried goods,
        // which is a taste, not an improvement, and an existing run should not change under
        // its player because a new version shipped.
        [SerializeField] private bool runAutoStash = false;

        // Music cue for the light race. A NAME from the game's music table, which is asset
        // data — run start logs whether it resolves. Empty disables the cue.
        [SerializeField] private string runLightMusic = "boss_eikthyr";
        // How often a stray light kindles during the race step, at night. Rare on purpose:
        // the strays are the lights the forest has not caught YET, and scarcity is the point.
        [SerializeField] private float runStrayLightMinutes = 4f;
        // The forest converging on a burning light: one greyling walks in every N seconds,
        // up to Max per light. Zero seconds disables. The visual clock of the race.
        [SerializeField] private float runLightConvergeSeconds = 8f;
        [SerializeField] private int runLightConvergeMax = 3;
        [SerializeField] private bool runDeerLightning = true;
        [SerializeField] private float runHeatEnemyDamageWeight = 0.05f;
        [SerializeField] private float runHeatEnemyLevelUpWeight = 0.05f;
        [SerializeField] private float runHeatScoreWeight = 0.1f;
        [SerializeField] private float runParTimeMinutes = 240f;
        [SerializeField] private float runDeathHeatPenalty = 3f;
        [SerializeField] private float runRerollHeatCost = 1f;
        [SerializeField] private float runChallengeRefillSeconds = 45f;
        [SerializeField] private float runBoonOfferTimeoutSeconds = 45f;
        [SerializeField] private float runBossHpPerBoon = 0.12f;
        [SerializeField] private float runBossHpPerHeat = 0.03f;
        // The run ends when this boss falls. Fader since 2026-10-06: Act VII is the saga's written ending.
        [SerializeField] private string runFinalBossKey = "defeated_fader";
        // "numpad" (the default) or "laptop": the saga's keys for a keyboard with no numpad. See RunMode/KeyLayout.cs.
        [SerializeField] private string runKeyLayout = "numpad";
        // Sea danger (docs/superpowers/specs/2026-10-08-sea-danger-design.md): the sea sends creatures as heat rises.
        // Full danger at this heat; the average minutes between encounters is 1 / (peak x heat/full), cooldown included.
        [SerializeField] private bool runSeaDanger = true;
        [SerializeField] private float runSeaFullHeat = 40f;
        [SerializeField] private float runSeaPeakPerMinute = 0.5f;
        // Coins for the fittings: trolls drop this many times their coins during a run; the sea's creatures pay x this.
        [SerializeField] private float runTrollCoinMultiplier = 3f;
        [SerializeField] private float runSeaCoinMultiplier = 1f;

        // === Zen Mode === (docs/superpowers/specs/2026-12-09-zen-mode-design.md)
        // Multipliers the comfort toggles write as world keys, 1 being the game's own. Read when Zen
        // switches on or a toggle changes; a world already in Zen keeps what it was given until then.
        [SerializeField] private float zenCarryWeightRate = 2f;
        // Below 1 is slower: food lasts 1 / this as long.
        [SerializeField] private float zenFoodRate = 0.5f;
        [SerializeField] private float zenStaminaRate = 0.5f;
        [SerializeField] private float zenMoveStaminaRate = 0.5f;
        [SerializeField] private float zenStaminaRegenRate = 1.5f;
        // Zen moments (the short lines that come unasked) come at most once in this many minutes.
        // 0 is no gap; a negative number switches them off.
        [SerializeField] private float zenMomentMinutes = 10f;
        // Zen's powers (phase 2b). Homeward to the claimed bed, free, at most once in this many minutes.
        [SerializeField] private float zenHomewardCooldownMinutes = 5f;
        // Plenty: every drop multiplied by this (the world's ResourceRate key, given back when Zen goes off). Below 1 is
        // read as 1: at 0 the world would drop nothing.
        [SerializeField] private float zenResourceRate = 2f;
        // Keen tools: axes and pickaxes hit trees and rock this many times as hard. With the weapon boons the product
        // stops at x2.5; below 1 is read as 1.
        [SerializeField] private float zenToolDamage = 2f;
        // Hearth-strong (RunMode/ZenHearth.cs), while Zen is on: rank = homestead quests done. Damage dealt
        // x(1 + rank * DamagePerRank), body armour x(1 + rank * ArmorPerRank), max health + rank * HealthPerRank.
        // The rank's effect stops at 80; a non-finite or negative rate is read as 0.
        [SerializeField] private float zenHearthDamagePerRank = 0.02f;
        [SerializeField] private float zenHearthArmorPerRank = 0.015f;
        [SerializeField] private float zenHearthHealthPerRank = 1f;

        // === Debug & System ===
        [SerializeField] private bool enableDebugMode = false;
        [SerializeField] private bool enableDebugLogs = false;
        [SerializeField] private string configVersion = "1.0";

        // === Properties ===
        public float PetBuffRadius { get => petBuffRadius; set => petBuffRadius = value; }
        public float PetBuffMultiplier { get => petBuffMultiplier; set => petBuffMultiplier = value; }
        public float PetHealthMultiplier { get => petHealthMultiplier; set => petHealthMultiplier = value; }

        public int DefaultDamageCounter { get => defaultDamageCounter; set => defaultDamageCounter = value; }
        public int DamageCounterIncrement { get => damageCounterIncrement; set => damageCounterIncrement = value; }
        public float SpeedIncrement { get => speedIncrement; set => speedIncrement = value; }
        public float DefaultRunSpeed { get => defaultRunSpeed; set => defaultRunSpeed = value; }

        public float DefaultAoePower { get => defaultAoePower; set => defaultAoePower = value; }
        public float AoePowerIncrement { get => aoePowerIncrement; set => aoePowerIncrement = value; }
        public float RenewalTickInterval { get => renewalTickInterval; set => renewalTickInterval = value; }
        public float GuardianGiftRadius { get => guardianGiftRadius; set => guardianGiftRadius = value; }
        public float CloakOfFlamesRadius { get => cloakOfFlamesRadius; set => cloakOfFlamesRadius = value; }
        public float CloakOfFlamesDamage { get => cloakOfFlamesDamage; set => cloakOfFlamesDamage = value; }
        public float AoeRenewalRadius { get => aoeRenewalRadius; set => aoeRenewalRadius = value; }

        public float TeleportSafeFallDistance { get => teleportSafeFallDistance; set => teleportSafeFallDistance = value; }
        public bool TeleportRequireGodMode { get => teleportRequireGodMode; set => teleportRequireGodMode = value; }

        public float TrashCleanupRadius { get => trashCleanupRadius; set => trashCleanupRadius = value; }

        public float TrackingWindowWidth { get => trackingWindowWidth; set => trackingWindowWidth = value; }
        public float TrackingWindowHeight { get => trackingWindowHeight; set => trackingWindowHeight = value; }
        public float ModesWindowWidth { get => modesWindowWidth; set => modesWindowWidth = value; }
        public float ModesWindowHeight { get => modesWindowHeight; set => modesWindowHeight = value; }
        public float PetsWindowWidth { get => petsWindowWidth; set => petsWindowWidth = value; }
        public float PetsWindowHeight { get => petsWindowHeight; set => petsWindowHeight = value; }
        public float UiScale { get => uiScale; set => uiScale = value; }
        public float TrackingRange { get => trackingRange; set => trackingRange = value; }
        public float PetDisplayRange { get => petDisplayRange; set => petDisplayRange = value; }

        public float RunResourceRate { get => runResourceRate; set => runResourceRate = value; }
        public float RunSkillGainRate { get => runSkillGainRate; set => runSkillGainRate = value; }
        public float RunSkillBoonMultiplier { get => runSkillBoonMultiplier; set => runSkillBoonMultiplier = value; }
        public float RunResourceBoonMultiplier { get => runResourceBoonMultiplier; set => runResourceBoonMultiplier = value; }
        public float RunMoveStaminaRate { get => runMoveStaminaRate; set => runMoveStaminaRate = value; }
        public float RunStaminaRegenRate { get => runStaminaRegenRate; set => runStaminaRegenRate = value; }
        public float RunStaminaRate { get => runStaminaRate; set => runStaminaRate = value; }
        public float RunHudMenuOffset { get => runHudMenuOffset; set => runHudMenuOffset = value; }
        public float RunBuildScanRadius { get => runBuildScanRadius; set => runBuildScanRadius = value; }
        public float RunDiscoverRadius { get => runDiscoverRadius; set => runDiscoverRadius = value; }
        public float RunSidePanelX { get => runSidePanelX; set => runSidePanelX = value; }
        public float RunDeerStarChance { get => runDeerStarChance; set => runDeerStarChance = value; }
        public int RunDeerStarLevel { get => runDeerStarLevel; set => runDeerStarLevel = value; }
        public float RunDeerGreylingChance { get => runDeerGreylingChance; set => runDeerGreylingChance = value; }
        public float RunHomewardCooldownMinutes { get => runHomewardCooldownMinutes; set => runHomewardCooldownMinutes = value; }
        public float RunCorpseGateCooldownMinutes { get => runCorpseGateCooldownMinutes; set => runCorpseGateCooldownMinutes = value; }
        public int RunMessageWrapChars { get => runMessageWrapChars; set => runMessageWrapChars = value; }
        public int RunToastOverChars { get => runToastOverChars; set => runToastOverChars = value; }
        public bool RunSortCraftingByName { get => runSortCraftingByName; set => runSortCraftingByName = value; }
        public bool RunShowHomestead { get => runShowHomestead; set => runShowHomestead = value; }
        public float RunForestNoticeChance { get => runForestNoticeChance; set => runForestNoticeChance = value; }
        public int RunForestNoticeChops { get => runForestNoticeChops; set => runForestNoticeChops = value; }
        public int RunForestNoticeCount { get => runForestNoticeCount; set => runForestNoticeCount = value; }
        public int RunForestNoticeLevel { get => runForestNoticeLevel; set => runForestNoticeLevel = value; }
        public float RunFenRisenChance { get => runFenRisenChance; set => runFenRisenChance = value; }
        public int RunFenRisenLevel { get => runFenRisenLevel; set => runFenRisenLevel = value; }
        public int RunDeerGreylingMin { get => runDeerGreylingMin; set => runDeerGreylingMin = value; }
        public int RunDeerGreylingMax { get => runDeerGreylingMax; set => runDeerGreylingMax = value; }
        public int RunDeerGreylingLevel { get => runDeerGreylingLevel; set => runDeerGreylingLevel = value; }
        public float RunDeerGreydwarfChance { get => runDeerGreydwarfChance; set => runDeerGreydwarfChance = value; }
        public float RunWhisperSeconds { get => runWhisperSeconds; set => runWhisperSeconds = value; }
        public float RunLightFadeSeconds { get => runLightFadeSeconds; set => runLightFadeSeconds = value; }
        public float RunLightReachRadius { get => runLightReachRadius; set => runLightReachRadius = value; }
        public int RunGathererLevel { get => runGathererLevel; set => runGathererLevel = value; }
        public float RunGathererGrowthPerLight { get => runGathererGrowthPerLight; set => runGathererGrowthPerLight = value; }
        public int RunLightForfeitLost { get => runLightForfeitLost; set => runLightForfeitLost = value; }
        public bool RunDevMode { get => runDevMode; set => runDevMode = value; }
        public bool RunAutoStash { get => runAutoStash; set => runAutoStash = value; }
        public string RunLightMusic { get => runLightMusic; set => runLightMusic = value; }
        public float RunStrayLightMinutes { get => runStrayLightMinutes; set => runStrayLightMinutes = value; }
        public float RunLightConvergeSeconds { get => runLightConvergeSeconds; set => runLightConvergeSeconds = value; }
        public int RunLightConvergeMax { get => runLightConvergeMax; set => runLightConvergeMax = value; }
        public bool RunDeerLightning { get => runDeerLightning; set => runDeerLightning = value; }
        public float RunHeatEnemyDamageWeight { get => runHeatEnemyDamageWeight; set => runHeatEnemyDamageWeight = value; }
        public float RunHeatEnemyLevelUpWeight { get => runHeatEnemyLevelUpWeight; set => runHeatEnemyLevelUpWeight = value; }
        public float RunHeatScoreWeight { get => runHeatScoreWeight; set => runHeatScoreWeight = value; }
        public float RunParTimeMinutes { get => runParTimeMinutes; set => runParTimeMinutes = value; }
        public float RunDeathHeatPenalty { get => runDeathHeatPenalty; set => runDeathHeatPenalty = value; }
        public float RunRerollHeatCost { get => runRerollHeatCost; set => runRerollHeatCost = value; }
        public float RunChallengeRefillSeconds { get => runChallengeRefillSeconds; set => runChallengeRefillSeconds = value; }
        public float RunBoonOfferTimeoutSeconds { get => runBoonOfferTimeoutSeconds; set => runBoonOfferTimeoutSeconds = value; }
        public float RunBossHpPerBoon { get => runBossHpPerBoon; set => runBossHpPerBoon = value; }
        public float RunBossHpPerHeat { get => runBossHpPerHeat; set => runBossHpPerHeat = value; }
        public string RunFinalBossKey { get => runFinalBossKey; set => runFinalBossKey = value; }
        public string RunKeyLayout { get => runKeyLayout; set => runKeyLayout = value; }
        public bool RunSeaDanger { get => runSeaDanger; set => runSeaDanger = value; }
        public float RunSeaFullHeat { get => runSeaFullHeat; set => runSeaFullHeat = value; }
        public float RunSeaPeakPerMinute { get => runSeaPeakPerMinute; set => runSeaPeakPerMinute = value; }
        public float RunTrollCoinMultiplier { get => runTrollCoinMultiplier; set => runTrollCoinMultiplier = value; }
        public float RunSeaCoinMultiplier { get => runSeaCoinMultiplier; set => runSeaCoinMultiplier = value; }

        public float ZenCarryWeightRate { get => zenCarryWeightRate; set => zenCarryWeightRate = value; }
        public float ZenFoodRate { get => zenFoodRate; set => zenFoodRate = value; }
        public float ZenStaminaRate { get => zenStaminaRate; set => zenStaminaRate = value; }
        public float ZenMoveStaminaRate { get => zenMoveStaminaRate; set => zenMoveStaminaRate = value; }
        public float ZenStaminaRegenRate { get => zenStaminaRegenRate; set => zenStaminaRegenRate = value; }
        public float ZenMomentMinutes { get => zenMomentMinutes; set => zenMomentMinutes = value; }
        public float ZenHomewardCooldownMinutes { get => zenHomewardCooldownMinutes; set => zenHomewardCooldownMinutes = value; }
        public float ZenResourceRate { get => zenResourceRate; set => zenResourceRate = value; }
        public float ZenToolDamage { get => zenToolDamage; set => zenToolDamage = value; }
        public float ZenHearthDamagePerRank { get => zenHearthDamagePerRank; set => zenHearthDamagePerRank = value; }
        public float ZenHearthArmorPerRank { get => zenHearthArmorPerRank; set => zenHearthArmorPerRank = value; }
        public float ZenHearthHealthPerRank { get => zenHearthHealthPerRank; set => zenHearthHealthPerRank = value; }

        public bool EnableDebugMode { get => enableDebugMode; set => enableDebugMode = value; }
        public bool EnableDebugLogs { get => enableDebugLogs; set => enableDebugLogs = value; }
        public string ConfigVersion { get => configVersion; set => configVersion = value; }

        /// <summary>
        /// Load configuration from JSON file. Creates default config if file doesn't exist.
        /// </summary>
        public void Load()
        {
            try
            {
                string path = GetConfigPath();

                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    JsonUtility.FromJsonOverwrite(json, this);

                    if (enableDebugLogs)
                    {
                        Debug.Log($"[ICanShowYouTheWorld] Configuration loaded from: {path}");
                    }
                }
                else
                {
                    // First time - save defaults
                    if (enableDebugLogs)
                    {
                        Debug.Log($"[ICanShowYouTheWorld] No config found, creating default at: {path}");
                    }
                    Save();
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ICanShowYouTheWorld] Failed to load configuration: {ex.Message}");
                Debug.LogError($"[ICanShowYouTheWorld] Using default configuration values");
            }
        }

        /// <summary>
        /// Save current configuration to JSON file.
        /// </summary>
        public void Save()
        {
            try
            {
                string path = GetConfigPath();
                string json = JsonUtility.ToJson(this, prettyPrint: true);

                // Ensure directory exists
                string directory = Path.GetDirectoryName(path);
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(path, json);

                if (enableDebugLogs)
                {
                    Debug.Log($"[ICanShowYouTheWorld] Configuration saved to: {path}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ICanShowYouTheWorld] Failed to save configuration: {ex.Message}");
            }
        }

        /// <summary>
        /// Reset all settings to default values.
        /// </summary>
        public void ResetToDefaults()
        {
            // Create a new instance and copy its values
            var defaults = new Configuration();
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(defaults), this);

            if (enableDebugLogs)
            {
                Debug.Log("[ICanShowYouTheWorld] Configuration reset to defaults");
            }
        }

        /// <summary>
        /// Get the full path to the configuration file.
        /// </summary>
        private string GetConfigPath()
        {
            return Path.Combine(Application.persistentDataPath, "ICanShowYouTheWorld.json");
        }

        /// <summary>
        /// Get configuration file path (for external access/debugging).
        /// </summary>
        public static string GetConfigFilePath()
        {
            return Path.Combine(Application.persistentDataPath, "ICanShowYouTheWorld.json");
        }
    }
}
