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

- [ ] Pure journal: stages from world keys, quest progress from baselines, moments once each with a gap,
      the per-character state's text format; unit-tested
- [ ] The road lines checked against the catalogue and the saga's act table
- [ ] Quest kinds against the game: Stat, Have (`A|B`), Tame, moment-like conditions
- [ ] Moments: triggers, the once-per-character record, the gap, the raven or a quiet line
- [ ] Per-character state in `Player.m_customData`
- [ ] The ZEN page: the journal first, the toggles behind Settings
- [ ] Self-check line for every name the journal uses
- [ ] Build clean, tests ALL PASS; built, but **not installed while milestone 1 is being played**

### What to play (milestone 2)

Written when the phase is built.

## Phase 2b - Zen's powers

Asked by the owner 2026-12-09 while milestone 1 was being played; designed the same day (spec, "2b in
detail"). Starts when phase 2's journal is in, since both edit `Zen.cs` and the ZEN page.

- [ ] Part A: `ZenPowers` host (Zen's own engine, effects, skill ledger, per-character state, respawn), the
      Zen pool, an offer per quest done, Homeward and Packbrother from the start, the ability bar and the
      offer card outside a run, Plenty and Keen tools, Kind weather's frost as a claim, GM toggles off and GM
      keys gated while Zen is on, every exit unwinding in order
- [ ] Part B: ship fittings outside a run, per character, sail and hull priced in materials
- [ ] Build clean, tests ALL PASS
