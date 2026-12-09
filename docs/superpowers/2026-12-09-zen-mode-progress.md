# Zen mode - progress

Design: [`specs/2026-12-09-zen-mode-design.md`](specs/2026-12-09-zen-mode-design.md). Taken in phases, with a
play-test between each; the next phase does not start until the owner has played the last.

## Phase 1 - the switch, the calm and the comfort

- [x] Pure plan and rule (`RunMode/ZenPlan.cs`), unit-tested (`Tests/ZenPlanTests.cs`)
- [x] `WorldModifiers`: a Zen instance that applies rates, does not sanitise, and logs as Zen
- [x] `RunMode/Unity/Zen.cs`: per-world state file, apply / restore / re-apply on entry, crash-safe order
- [x] Kind weather on the player: frost resistance, dry under a roof
- [x] Never with a saga run on the same world; "Begin the saga" switches Zen off first
- [x] Lobby: SAGA · ZEN (· GM) tabs in both flavours; the ZEN page; no self-opening lobby on a Zen world
- [x] Config: `zenCarryWeightRate`, `zenFoodRate`, `zenStaminaRate`, `zenMoveStaminaRate`, `zenStaminaRegenRate`
- [x] Build clean, tests ALL PASS
- [x] Valheim 1.0.32 / Unity 6000.0.85 update done; built as `1.0.32-run.2026-12-09` and installed on Windows
      (2026-12-09). **Untested in play.**

Built 2026-12-09 by an implementing agent, reviewed by the orchestrator. Changes from the spec, all recorded in
the spec or the code:

- Peace writes `EventRate` x1000, not 0: 0 would have let the game's standalone events fire at once
  (build notes, "Peace and EventRate 0").
- An "off" Zen file is deleted once a world save that BEGAN after the restore has finished (or on leaving after one
  began), not on the next load; until then each load re-asserts the originals.
- On a remote server Zen refuses, as the run does: the world's keys are the host's.
- Wet comes off when the game's own `m_underRoof` is true (by reflection), `InShelter()` as the fallback.
- Known edges: frost resistance also halves frost damage from attacks; editing a Zen world's modifiers from the
  start menu between sessions is overwritten by Zen on entry.

### What to play (milestone 1)

Use a **throwaway world**, or one you are happy to have calm for a while.

1. `grep "Zen self-check" Player.log`: `12 of 12 keys resolve`, and the second line names the roof field and any
   standalone events (if it names some, watch whether they turn up under Peace).
2. End, then the **ZEN** tab. Calm the world. Then check each toggle:
   - **Peace:** walk past greylings and boars; nothing starts a fight. Hit one; it fights back. Raids: none
     (hard to prove in one session; check that nothing comes).
   - **Soft death:** die on purpose. No tombstone, everything still on you, skills unchanged.
   - **Open portals:** copper or tin through a portal.
   - **Light pack:** the weight limit reads double.
   - **Unworn tools:** swing an axe at a tree for a while; durability stays full.
   - **Long meals:** the food timers run at half speed.
   - **Easy breath:** sprinting and swinging cost about half.
   - **Kind weather:** no Cold at night, no Freezing in the mountains, no deep snow, and Wet clears the
     moment you step under a roof.
3. Untick a toggle while calm: only its effect goes. Tick it again: it comes back.
4. Switch Zen off: every effect goes, and the world's own settings return. A world created with a vanilla
   preset (say Passive combat) keeps that preset.
5. Leave and re-enter the world with Zen on: still calm, and the Run window did not open itself.
6. "Begin the saga" on a Zen world: Zen switches off first and says so. And on a world where a saga run is
   saved, the ZEN page refuses and says whose run it is.
7. **The vanilla story:** summon and fight a boss on a Zen world. It must fight back and set its key as usual.

Bring back: the self-check line, anything that did not match, and how it FELT. Too generous, too empty,
anything missing for a relaxed evening. That shapes phase 2.

## Phase 2 - the road, Zen quests and Zen moments

Designed 2026-12-09 (spec, "Phase 2") and started the same day at the owner's word, while milestone 1 is
being played. Its verdict may still reshape this phase.

- [x] Pure journal (`RunMode/ZenJournal.cs`), unit-tested (`Tests/ZenJournalTests.cs`, 97 checks)
- [x] The road lines checked against the catalogue (the Plains line was wrong; the later ones reworded)
- [x] Quest kinds against the game: Stat, Picked, Have (`A|B`), Tame, Built, State, Condition
- [x] Moments: triggers, the once-per-character record, the gap, the raven or a centre line
- [x] Per-character state in `Player.m_customData` (`ICSYTW_zen_*`)
- [x] The ZEN page: Journal and Settings sub-tabs, opening on the journal
- [x] Self-check line for every name the journal uses
- [x] Build clean, tests ALL PASS (commit `4bf3a89`); **not installed while milestone 1 is being played**

Built 2026-12-09 by an implementing agent, reviewed by the orchestrator. Where it differs from the spec's first
draft (the code, `ZenJournal.cs`, holds the list as built):

- **About 60 quests**, with the owner's mid-build additions: gathering quests in every stage, and the saga's
  HEARTH line borrowed into the Meadows and Black Forest (forage, raise a roof, a fire, something to cook on, a
  proper meal, somewhere to wake, settle in, comfort, a chest, a pen of three, fishing skill 10).
- **Picked** replaces `HarvestBerry`, `HarvestMushroom` and `HarvestCrop`: those stats come only from prefab
  data (`Pickable.m_harvestStat`) the decompile cannot confirm, so the journal reads the game's per-item pick
  count instead. `TamedPetting` rises only for animals that take no commands, so the gentle-hand moment also
  watches `TamedCommand`.
- **Road lines:** Plains corrected (fuling totems call Yagluth); Mistlands and Ashlands reworded to what the
  catalogue confirms; "After" allows for the Frozen King.
- **A stage opens with its own key or any later one**, so a skipped boss hides nothing.
- **Moments:** nothing in a session's first minute; the raven only with tutorials on, never over the ocean,
  and a centre line if he has not come in 20 s; god moments only for keys that appear during the session.
- **Sunrise and sunset windows** are a tenth of the day each (day fraction 0.25-0.32 and 0.68-0.75).
- Known limit: stat progress is per character, so stats earned on a non-Zen world after a quest opened count.

### What to play (milestone 2)

Installed together with phase 2b once milestone 1 has been played.

1. `grep "Zen self-check" Player.log`: three lines; the third names every item, creature and stat, none failing.
2. ZEN tab with Zen on: the journal first, with the road line and the open stages; the toggles under Settings.
3. Do a few Meadows quests (50 wood, a fire, a bed): each says "Journal: ..." top-left and ticks on the page.
4. Leave and come back, or relog: done quests stay done; half-done Stat quests keep their progress.
5. Moments: the first sunrise outdoors, a fire at night sitting down, rain under a roof. Each once, never two
   within ten minutes. A new biome: the raven, if tutorials are on.
6. Fell Eikthyr: the Black Forest stage opens, the road line moves on, and a god moment comes.
7. Bring back: which moments came and whether they felt kind or chatty; quests that would not tick.

## Phase 2b - Zen's powers

Asked by the owner 2026-12-09 while milestone 1 was being played; designed the same day (spec, "2b in
detail"). Starts when phase 2's journal is in, since both edit `Zen.cs` and the ZEN page.

- [x] Part A: `ZenPowers` host (Zen's own engine, effects, skill ledger, per-character state, respawn), the
      Zen pool, an offer per quest done, Homeward and Packbrother from the start, the ability bar and the
      offer card outside a run, Plenty and Keen tools, Kind weather's frost as a claim, GM toggles off and GM
      keys gated while Zen is on, every exit unwinding in order
- [x] Part B: ship fittings outside a run, per character, sail and hull priced in materials
- [x] Build clean, tests ALL PASS (commit `0ffbd1d`); built and installed as `1.0.32-run.2026-12-09c`

### What to play (milestone 2b)

Keys: numpad, then laptop. Cards also answer to TAB and a click.

1. On a Zen world: two top-left lines announce Packbrother and Homeward, and an ability bar appears.
2. **Packbrother** (Keypad 7 / U): two named wolves come and follow. **Homeward** (Keypad 9 / 9): to your claimed
   bed, then a 5-minute cooldown on the bar. With no bed it refuses and costs nothing.
3. Finish a quest: an offer card of three boons. Pick with Keypad 1-3 / J K L. Left alone 45 s, it steps aside;
   End brings it back. Held boons go on the bar (actives) or just work (passives).
4. **Plenty:** a tree or rock gives twice as much. **Keen tools:** chopping and mining go about twice as fast.
5. **Ship fittings:** at a ship's helm, Shift+E opens the card. Sail and hull cost materials, the horn and Ward
   coins. Bought tiers show on the ship. The Wind-horn blows with the Up arrow.
6. **Nothing sticks:** switch Zen off, or go to a non-Zen world: the boons stop, skills drop back, the bar goes.
   Come back: they return. Begin a saga on another character or world: it starts clean.
7. In a dev build, the GM keys do nothing while Zen is on (F1's windows still open).
8. Bring back: which boons felt good or pointless, whether offers come too often, the material prices.

## Phase 2c - homestead quests and Hearth-strong

Asked by the owner 2026-12-09 while 2b was being played (spec, "Phase 2c").

- [x] 28 homestead quests across every stage, the Home flag, the page grouped At home / Out and about, two
      moments (commit `4c204e0`)
- [x] Hearth-strong: rank = homestead quests done; damage, armour, health per rank while Zen is on (commit `eeca1b1`)
- [x] Build clean, tests ALL PASS; built and installed as `1.0.32-run.2026-12-09d`

### What to play (milestone 2c)

1. First read: `grep "Zen self-check" Player.log`. Two new lines: `journal builds` (each Built category and the
   prefabs it matches: are rugs Carpet, do banners give comfort?) and `hearth-strong` (your rank, the three
   values, the icon).
2. An existing character starts with the ranks its done homestead quests already earn: the status bar shows
   "Hearth-strong N", and the journal page shows the same line under the road.
3. Each stage's page: "At home" first, then "Out and about".
4. Finish a homestead quest: its line, then "Hearth-strong N." The boon offer still comes while boons remain.
5. Try a few new ones: a rug (Meadows), a sign with a name on it (Black Forest), sit with an animal beside you,
   wait out a rain under your roof (Swamp), a fermenter, a windmill.
6. Switch Zen off or go to a non-Zen world: the effect goes and the health drops back. Come back: it returns.
7. Bring back: whether bosses feel calm at the rank you reach them with (the rates are `zenHearthDamagePerRank`,
   `zenHearthArmorPerRank`, `zenHearthHealthPerRank` in the config), and any comfort quest that seems out of reach.
