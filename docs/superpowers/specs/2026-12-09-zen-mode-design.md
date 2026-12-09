# Zen mode - design

Written 2026-12-09. Owner's brief: "when doing saga is too much and you just want to have some fun and
relax." Progress: [`../2026-12-09-zen-mode-progress.md`](../2026-12-09-zen-mode-progress.md).

## What it is

The same world with the pressure off and the pleasures left alone. **Nothing is scored, nothing fails,
nothing is timed.** It is the saga's opposite: the saga adds heat, quests, timers and a score; Zen takes
threat and chores away and asks nothing back.

Valheim's own world-creation screen already offers much of this (passive enemies, no raids, a casual
death penalty, portals for everything). Zen earns its place by doing what that screen cannot:

- **Switch on and off on any world, mid-game, and undo exactly.** The world goes back to the settings it
  had, including settings the player chose at creation.
- **One switch, a few toggles,** instead of knowing which of a dozen modifiers to set.
- **Reach what no preset reaches** (cold, freezing, getting soaked).

## Layers

1. **The calm** (threat off) - phase 1.
2. **The comfort** (chores off) - phase 1.
3. **Zen quests and Zen moments** - phase 2, after phase 1 is played. The owner (2026-12-09): "we
   should be able to progress the vanilla story this way, in zen mode. Sprinkled with zen quests and
   zen moments." See "Phase 2" below.

**The vanilla story is the spine.** Zen never blocks it: bosses are summoned and fought as in vanilla
(Peace makes creatures passive until provoked, and a boss is provoked by being fought), every biome,
recipe and station works, and the `defeated_*` keys are set by the game as usual. Zen only softens the
road between them.

## Phase 1: the toggles

Every toggle is on by default. Each is a set of Valheim world keys, written through `WorldModifiers`
(percentages; originals saved first; restored exactly), except where noted.

| Toggle | What the player gets | How |
|---|---|---|
| **Peace** | Creatures don't start fights (they still answer one); no raids | `PassiveMobs` flag; `EventRate` x1000 (`ZenPlan.PeaceEventRate`): the key is an interval multiplier, so high is rare. **Not 0**: 0 stops raids but leaves the "standalone" event loop with a zero interval and a divide-by-zero chance (`RandEventSystem.UpdateRandomEvent`, 1.0.32) |
| **Soft death** | Keep the whole inventory and every skill on death | `DeathKeepInventory` flag; `SkillReductionRate` 0 |
| **Open portals** | Ore and metal go through portals | `TeleportAll` flag |
| **Light pack** | Carry twice as much | `CarryWeightRate` x`zenCarryWeightRate` (2) |
| **Unworn tools** | Tools, weapons and armour never wear | `DurabilityRate` 0 |
| **Long meals** | Food lasts twice as long | `FoodRate` x`zenFoodRate` (0.5) |
| **Easy breath** | Half the stamina cost, faster recovery | `StaminaRate`, `MoveStaminaRate` x0.5; `StaminaRegenRate` x1.5 (config) |
| **Kind weather** | No cold or freezing, dry off the moment you are under a roof, no deep snow | `NoHeavySnow` flag; **player-side:** frost resistance (the game skips Cold and Freezing for a frost-resistant player, `Player.UpdateEnvStatusEffects`); `Wet` removed only when sheltered, so it never fights the game frame by frame |

Every key above was read in the 1.0.21 decompile (`Game.UpdateWorldRates`, `RandEventSystem`,
`Player.CreateTombStone`, `Skills.OnDeath`, `BaseAI`/`MonsterAI`, `Inventory`). 1.0.32 must be re-read
before play.

## Rules

- **Zen belongs to a WORLD, not a character.** World keys are the world's; any character there gets
  Zen. State lives in `ICSYTW_zen_<world>.json` beside the config: the toggles and the originals.
- **Zen and the saga never overlap on one world.** Both write the same keys, and two holders of one
  value corrupt each other (the `LoanLedger` lesson).
  - Zen cannot be switched on while any character has a run on this world, live or saved. The ZEN page
    says whose.
  - "Begin the saga" on a Zen world switches Zen off first (restoring the world), and says so.
- **Crash safety.** The originals are written to the Zen file BEFORE the first key changes. Switching
  off restores the world and marks the file off rather than deleting it; the next world load re-asserts
  the originals and only then deletes it, because the world save that would carry the restore may not
  have happened before a crash.
- **Zen does not sanitise originals.** `WorldModifiers.Sanitize` treats a stored rate under 5% as damage
  from pre-alpha17 builds. For Zen's keys 0 is a legitimate player choice (`EventRate` 0 is "no raids"),
  so Zen's instance must restore exactly what it found.
- **A flag the world already has is the world's.** `SetFlag` already refuses to claim it, so switching
  Zen off never removes the player's own `PassiveMobs`.
- **Both flavours.** Zen scores nothing and is off during a run, so the saga-only lock has nothing to
  protect from it. It writes no permanent record.
- **Quiet.** On a Zen world the Run window does not open itself on entry; one line says the world is
  calm. End opens the lobby, which gains a ZEN tab beside SAGA (and GM in a dev build).
- **What it does not do.** A world left in Zen stays calm without the mod, since the keys are saved with
  the world: that is Valheim's own setting, not something the mod holds up.

## Decided on the owner's behalf (2026-12-09), open to overrule

The owner said "go for it" without answering the four design questions, so these were taken:

1. **Purpose or nothing:** answered by the owner the same day: purpose, gently. The vanilla story, plus
   Zen quests and Zen moments (phase 2). Phase 1 is the switch, the calm and the comfort.
2. **Same world as a saga run:** no. Zen and a run never share a world. Relaxing mid-saga means another
   world (or ending the run). Can be revisited if the owner wants a pause-the-saga break.
3. **Combat:** passive, not removed. Creatures answer when hit.
4. **Who gets it:** everyone, both flavours.

## Phase 2: Zen quests and Zen moments (sketch; designed in detail after phase 1 is played)

- **Zen quests** follow the vanilla progression: each felled boss (`defeated_*`) opens the next biome's
  handful. Unhurried things that are pleasant to do there: catch a fish in the Black Forest's rivers,
  plant a garden, sit by a fire at dusk, cook a new dish, tame a boar, watch the sun rise from a
  mountain. No order, no timer, no failure, no heat, no score. A page in the Run window fills as they
  are done. The saga's `ChallengeEngine` and BOOK page are the likely engine, without the pressure.
- **Zen moments** are unasked-for and short: a quiet line from the raven (or a speaker the saga already
  has) at a view worth stopping for, the first sunset in a new biome, a deer that does not run. Never
  more than one in a while. They reuse what ships (decision #2: no AssetBundles).
- Open for that design: whether a quest gives anything at all (a small comfort, a recipe, nothing), and
  how many moments make a session feel kind rather than chatty.

## Later candidates

- Longer days. `EnvMan.m_dayLengthSec` cannot simply be changed: the time of day is a fraction of it,
  so changing it jumps the clock. Would need the clock re-anchored.
- Fair weather, calm seas, a fair wind on every voyage (`SagaWind`).
- A companion from the start (a tame wolf, the Shepherd boon's star).
- Layer 3, the journal.
