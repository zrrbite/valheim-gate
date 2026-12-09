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

## Phase 2: the road, Zen quests and Zen moments

Designed 2026-12-09, built while the owner tests phase 1 (owner: "while i test, work on the next phase"),
so phase 1's verdict may still reshape it. Everything below runs **only while Zen is on** for the loaded
world, and never touches run state.

### Stages follow the vanilla story

The world's own boss keys decide how far along the story is. Each stage opens with its key and stays open:

| Stage | Opens with | The road (one line: the next god, and what calls them) |
|---|---|---|
| Meadows | always | A great stag waits at a stone altar in the Meadows. Two deer trophies call him. |
| Black Forest | `defeated_eikthyr` | The Elder sleeps in the Black Forest. Three ancient seeds, from greydwarf nests, call him. |
| Swamp | `defeated_gdking` | Bonemass lies in the swamp. Ten withered bones, from the sunken crypts, call him. |
| Mountains | `defeated_bonemass` | Moder nests on the peaks. Three of her dragon eggs, laid on her altar, call her. |
| Plains | `defeated_dragon` | Yagluth burns in the Plains. Five torn spirits, from the fuling totems, call him. |
| Mistlands | `defeated_goblinking` | The Queen waits under the mist, behind a sealed door. Its key is forged from fragments the Dvergr's mines keep. |
| Ashlands | `defeated_queen` | Fader sleeps beyond the boiling sea. The Ashlands' fortresses keep what wakes him. |
| After | `defeated_fader` | The gods are answered. The world is yours to wander. |

The road is a hint, not a quest: one line at the top of the journal, never ticked. **Every fact in it must
be checked against the game catalogue (`docs/catalog/game-catalog.md`) and the saga's own act table before
it ships**; the lines above are a first draft and the later ones are deliberately vague where unsure.

### Zen quests

A handful per stage: unhurried things that are good to do there. No order, no timer, no failure, no score.
**Rewards: reversed by the owner the same day** (see "Phase 2b" below). A quest grants a reward from the
saga's boon pool, and a reward is always a stat, a skill or an ability, never materials. Each stage also gets
a few **gathering** quests, and the Meadows and Black Forest stages **borrow the saga's HEARTH line** (the
homestead: fire, cooking station, a proper meal, a claimed bed, comfort, a chest, the first fish, fishing
skill, a pen of three). Each quest is one of a few kinds, all measured without new assets:

- **Stat**: a vanilla `PlayerStatType` rises by N from a baseline taken when the quest first opens.
- **Have**: an item (or one of two, the saga's `A|B`) in the inventory, N of them.
- **Tame**: a tamed creature of a prefab within 30 m of the player.
- **Moment-like**: a condition that holds for a few seconds (a biome, outdoors, a time of day, sitting).

| Stage | Quest | Kind |
|---|---|---|
| Meadows | **A bed of your own**: sleep in a bed | Stat `Sleep` +1 |
| | **Raspberry season**: pick 20 berries | Stat `HarvestBerry` +20 |
| | **A friend in the meadows**: tame a boar | Tame `Boar` |
| | **Supper**: have 5 cooked meat | Have `CookedMeat\|CookedDeerMeat` x5 |
| | **Something on the wall**: put a trophy on an item stand | Stat `ItemStandUses` +1 |
| Black Forest | **Blueberries in the dark wood**: carry 20 | Have `Blueberries` x20 |
| | **Mushrooms**: pick 10 | Stat `HarvestMushroom` +10 |
| | **A hive of your own**: take honey once | Stat `BeesHarvested` +1 |
| | **The first catch**: catch a fish | Stat `FishCaught` +1 |
| | **A garden**: harvest 10 crops | Stat `HarvestCrop` +10 |
| Swamp | **Turnips**: carry 10 | Have `Turnip` x10 |
| | **A mead of your own**: carry one | Have `MeadHealthMinor\|MeadStaminaMinor` x1 |
| | **Fish in murky water**: catch 3 | Stat `FishCaught` +3 |
| | **Turnip stew**: carry a bowl | Have `TurnipStew` x1 |
| Mountains | **A wolf at your side**: tame a wolf | Tame `Wolf` |
| | **First light on the peaks**: be outdoors in the Mountains at sunrise | Moment-like |
| | **Onion soup**: carry a bowl | Have `OnionSoup` x1 |
| | **Wolf skewers**: carry 3 | Have `WolfMeatSkewer` x3 |
| Plains | **A lox to ride**: tame a lox | Tame `Lox` |
| | **Bread**: carry 3 loaves | Have `Bread` x3 |
| | **Cloudberries**: carry 20 | Have `Cloudberry` x20 |
| | **A long voyage**: sail 3 km at the helm | Stat `DistanceSailHelm` +3000 |
| Mistlands | **A hen of your own**: have a tame hen near you | Tame `Hen` |
| | **Honey-glazed chicken**: carry one | Have `HoneyGlazedChicken` x1 |
| | **Salad**: carry one | Have `Salad` x1 |
| Ashlands | **An asksvin of your own**: tame one | Tame `Asksvin` |
| | (one or two Ashlands dishes, chosen from the catalogue's verified names) | Have |
| After | **The quiet after**: sit by a fire at night | Moment-like |
| | **Ten nights' sleep** | Stat `Sleep` +10 |

A quest done says so in one quiet line ("Journal: Supper."). A stage whose quests are all done says one more.

### Zen moments

Short lines that come unasked, each **once per character**, never more than one per `zenMomentMinutes`
(config, default 10) and never while another message is on screen. Spoken by the raven when the game's own
raven can be borrowed cheaply, otherwise shown as a quiet top-left line. A first set:

| Moment | When | Line |
|---|---|---|
| First light | first sunrise seen outdoors | The sun comes up over the trees. Nothing is asked of you today. |
| By the fire | first time sitting by a fire at night | Sit a while. The fire does not mind the quiet. |
| Rain on the roof | first rain heard from under a roof | Rain on the roof. A good sound. |
| A high place | outdoors, still for 5 s, 120 m above the sea | From up here the world looks finished. It isn't. That's the good part. |
| A gentle hand | first time petting a tame | It leans into your hand. |
| The line goes tight | first fish caught | The line goes tight, and for a moment there is only you and the water. |
| Golden water | aboard a moving ship at sunset | The sea turns gold. Let the wind do the work. |
| Rested | first wake in your own bed | You wake rested. The day can wait a little. |
| A new land | first time in each biome (one line each) | Black Forest: "Old trees, and older paths under them." Swamp: "Mist, and the smell of deep water. Watch your step, then enjoy the frogs." Mountains: "Cold air, clear air. You can see your breath, and a long way." Plains: "Gold grass to the horizon. The wind has nowhere to be." Ocean: "Open water. The land can wait." Mistlands: "Even the light walks slowly here." Ashlands: "Even here, something grows." |
| A god answered | each `defeated_*` key appearing | Eikthyr: "The stag is quiet now. The meadows breathe easier." and one per god after, in the same voice |
| A stage done | the last of a stage's quests | "That's the {stage} well lived in." |

### State

Per character, in `Player.m_customData` (the saga's permanent record already lives there as
`ICSYTW_saga_*`): the quests done, each open quest's baseline, the moments heard. A character's journal is
theirs across worlds; the stages it shows are the loaded world's. Progress counts only from the moment a
quest first opens in Zen.

### The page

When Zen is on, the ZEN tab opens on the **journal**: the road line, the current stage's quests, then the
earlier stages' (done ones ticked). The eight toggles move behind a **Settings** button on the same page.

### Self-check

A third line on entering a Zen world: every item, creature and stat the journal names, resolved against the
running game, with any that fail named, so a renamed prefab is loud on first launch.

## Phase 2b: Zen's powers (the owner, 2026-12-09, while phase 1 was being played)

The owner's words: "Rewards should be from the same pool as saga mode. We're just borrowing the HEARTH line
of quests maybe, and augmenting our stats and abilities that way. When we harvest stuff, wood etc, lets get
2 for every drop. More dmg on tools. We should spawn with a default summon ability (two wolves?) and free
'home' teleport." Then: "Rewards should always be a stat or skill or ability. Because i think mats should be
farmed manually for max zen mode." And: "We will adjust as we go."

- **Quest rewards come from the saga's boon pool**, filtered to boons that grant a stat, a skill or an
  ability. Boons that hand out materials, items or coins, or duplicate stacks (Windfall), are excluded, as
  are boons that only make sense with heat, acts or a saga item.
- **Two powers from the start:** Homeward (the saga's free home teleport) and a wolf-caller (two tame wolves,
  modelled on the Völva's Bonecaller).
- **Plenty:** two of everything per drop (`ResourceRate` x2), a new toggle.
- **Keen tools:** more damage on axes and pickaxes, a new toggle.
- **The saga's ship fittings** (the helm's card, Shift+E: the Ward, sturdiness, whatever exists): borrowed.
  Owner: "using coins to raise skill in whatever, defense, sturdyness... since coins are scarse, we should let
  some upgrades take x amount of mats." So some fittings are priced in materials instead of coins. That is
  still farming by hand, so it keeps to the rewards rule above.
- What a boon changes on the character is lent and given back, exactly as the saga's are: Zen's boons work
  only while Zen is on, and nothing they grant may stick to a character that leaves Zen or begins a saga.

### 2b in detail (designed 2026-12-09 from a read of the boon system)

**Why it needs a host.** Every boon runs only during a run, not because `BoonEngine` or `BoonEffects` need
one (both are plain instance classes) but because `RunService.TickInner` returns early without a run, and
the ticks, keys, poll, respawn handling and save all sit below that return. Zen gets its own host,
`ZenPowers`, owned by `Zen`: a second `BoonEngine` and `BoonEffects`, its own skill-loan ledger, its own
persistence, input, cards and ability bar. Safe because Zen and a run never share a world, **provided each
side fully unwinds before the other starts**.

**The pool Zen deals from** (`RunService.DefaultBoons()` filtered; general boons only, dealt one offer per
quest done, pick one of three, the saga's 45 s stow and End recall):

- In: fleet, sharp, mule, hearty, stuffed, tireless, woodsman, miner, wayfarer, steady, irongut, coldblood,
  fireblood, thickskin, hardshell, bloodthirst, relentless (on kills, through Zen's own subscription to
  `GameEvents.OnCharacterDied`), glasscannon, reckless, wind, ember, way (Waystone: recharged by one when a
  god falls, which fits the road), mend, farsight. Gates (`MinBosses`) work from the world's boss keys.
- Out: windfall (gives items); stoker, slowburn, forgefed, kindling (heat or run rewards); study and bounty
  (world rates; would need Zen to re-apply boon rates after every toggle change, deferred); every way boon
  as a deal (their keys collide on the rungs).
- When the pool runs dry, a quest gives its journal line and nothing more, for now ("we will adjust as we
  go").
- Boons are **not** taken on death in Zen.

**From the start** (granted on the first Zen world, kept with the character):

- **Homeward**: a copy of the saga's `TryHomeward` without the run guard and without charges: to the claimed
  bed, free, on `zenHomewardCooldownMinutes` (default 5). Keypad 9 / `9`.
- **Packbrother** (`brother`, granted): two named tame wolves, three after Bonemass, Keypad 7 / `U`. Not
  saved; they stay behind on a teleport and come again at the next call.

**Two new toggles** (on by default): **Plenty** (`ResourceRate` x2, through Zen's world keys) and **Keen
tools** (chop and pickaxe damage x`zenToolDamage`, default 2, through Zen's `BoonEffects` as a tools-only
factor inside the one weapon-originals owner, never a second one; the x2.5 ceiling holds on the product;
refreshed on the poll so a tool equipped later is boosted).

**State, per character** (`m_customData`): held boons and charges, offers waiting, the skill loans'
originals, the fittings. Skill levels are written into the character file at logout, before Zen notices the
world has gone, so the loans' originals are saved beside them in the same profile save, and **every world
entry where Zen is not on gives the loans back** (Zen ticks before a run resumes). Passives are re-applied on
entering a Zen world and on respawn (the run's `DetectRespawnAndReapplyPassives`); summon cooldowns start at
zero.

**Order on every exit** (switched off, `SwitchOffForSaga`, leaving the world): `UnapplyAll`, then the skill
loans given back, then the fittings restored, then the world keys. All before `SwitchOffForSaga` returns
true, or the run would capture boosted weapons and skills as its originals.

**Also:** Kind weather's frost becomes a claim inside Zen's `BoonEffects` (two writers on
`m_damageModifiers` corrupt each other); the legacy GM toggles are forced off when Zen comes on, as
`StartRun` does; and in a dev build the GM keys are gated while Zen is on, as they are during a run, because
Keypad 7, 9, 0, Insert, PageDown and Up are GM keys outside a run.

**Ship fittings** (the saga's `ShipFittings` and `Shipwright`, per character): Sail I-III, Hull I-III,
Wind-horn, Ward I-III, Fire-tar, bought at the helm with Shift+E outside a run. Prices: **sail and hull in
materials, the rest in coins**, because coins are scarce outside the saga. First guesses, to be checked
against the catalogue: Sail I 10 deer hide, II 10 troll hide, III 20 linen thread; Hull I 20 core wood + 20
resin, II 40 bronze nails, III 40 iron nails; Wind-horn 200 coins; Ward 100 / 250 / 450 coins; Fire-tar
30 tar, from the Ashlands stage. The Ward is offered once Bonemass has fallen (the saga ties it to the sea
raven, which Zen does not have). `ShipFittingOffer` gains a materials cost (the shape `HaldorVoice` already
uses), and paying goes through the `SagaSpeaker.TryPay` pattern.

**As built (2026-12-09), where it differs:** 23 boons, not 24: Stuffed is out, because it hands back 0.75 s of
food time per second while Long meals burns 0.5, so a meal would never end. Cooldowns are not saved (all start at
zero after a reload). Opening the lobby stows a shown offer; with the lobby shut, End recalls it. Plenty and Keen
tools never go below x1. The Waystone recharges only for gods felled while Zen is on. Zen's unwind leaves alone the
way effects that live in static slots, so a defensive switch-off cannot strip a live run's. The record keeps
unknown ids rather than dropping them. No material tier moved: Sail III (linen thread) is reachable only after
Moder, later than Hull III, which suits a top tier.

## Phase 2c: homestead quests and Hearth-strong (the owner, 2026-12-09)

Asked while 2b was being played: "more hearth style quests, to really emphasize the zen", then: "the hope is
that doing hearth quests makes you powerful enough so that it's kind of zen to kill bosses." The saga's HEARTH
line covers only the Meadows and the Black Forest, and the 23 boons are flat and run dry in the early Black
Forest, so neither carried a player to the later gods.

- **Homestead quests:** 28 new, in every stage (rugs, banners, a named sign, cauldron cooking, a fermenter, a
  windmill, a feast, comfort 7/8/10/12, petting and sitting with your animals, a henhouse, rain on the roof,
  quiet days in a row, fishing 50, a gardener's year). 24 existing quests are marked Home too; 63 in all. The
  page groups each stage "At home" then "Out and about". New measures: Built `Fermenter`, `Windmill`, `Sign`
  (with words), `Comfort:<Group>` (by `Piece.ComfortGroup` NAME); State `DaysInARow`; Condition `SitWithTame`.
- **Hearth-strong:** each homestead quest done is a rank. Per rank, while Zen is on: +2% damage (every attack,
  and trees and rock too, since `SE_Stats.ModifyAttack` scales the whole hit), +1.5% armour (a multiplier on worn
  armour: nothing worn, nothing gained), +1 max health. Capped at 80 ranks. With every homestead quest done before
  each god, roughly: Elder ~24 ranks (+48% damage), Bonemass ~32, Moder ~39, Yagluth ~47, Queen ~53, Fader ~57
  (+114%). Boons still come, one offer per quest, while the pool lasts.
- **Guesses to check in play:** the comfort thresholds (which pieces carry which comfort group is prefab data; the
  self-check's "journal builds" line names them), the `hearth` icon's prefab name, and the rates themselves.

## Later candidates

- Longer days. `EnvMan.m_dayLengthSec` cannot simply be changed: the time of day is a fraction of it,
  so changing it jumps the clock. Would need the clock re-anchored.
- Fair weather, calm seas, a fair wind on every voyage (`SagaWind`).
- A companion from the start (a tame wolf, the Shepherd boon's star).
- Rewards for Zen quests, if the owner wants them after playing (a comfort, a recipe, a cosmetic).
