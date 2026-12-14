# RandomSpawn: plan and progress

Started 2026-12-14. RandomSpawn is standalone (a BepInEx plugin, nothing from the saga ships in it), but the
saga's code may be **borrowed** (copied and adapted, never referenced). It runs beside the saga on the owner's
Windows box (owner, 2026-12-14: "its fine if they coexist").

## The game it is becoming

Four friends join a world and start scattered. They have to find each other. Meanwhile, each one
gets small rewards for simple beginner tasks.

Owner's picks (2026-12-14), from the list of ideas: **1** hidden until found, **3** raven hints,
**4** fair scatter, **6** reunion reward and a race. **2** (signals: bonfire, horn) is deferred, and
**5** (split knowledge) was dropped as likely too hard. Added the same day: **starter tasks**:
"small rewards for simple tasks to start with. Gather quests, kill quests, build a house... Borrow a
bit from the saga", and "small rewards for these beginner area quests".

## Phases

Each phase stops for a play-test.

### Phase 0: random first spawn (done, 1.0.0, commit 59d765d)

- [x] A first visit to a world puts the character at a random spot. A death without a bed returns
      it there. Played 2026-12-14 on "Vigmoor": the character spawned 2.5 km from the Stones and
      came back to its spot after a death.

### Phase 1: scatter, raven hints, starter tasks (can be tested alone)

**Built and installed on the Windows box 2026-12-15 (1.1.0). Not yet played.** The starter tasks were
built by a helper agent and reviewed. They got 23 tasks, J for the window, and the raven task ("hear 5
different things") with a choice of 3 of 11 SE_Stats boons. Owner asked mid-build: "I would like the
'talk to raven x times' quest, and a boon reward when completed."
What to play: README.md, "Testing it" steps 1-5 and "Testing the starter tasks".

**Played 2026-12-15** (owner: "Looks good for now, we'll pick this up later"). From the log, world
"Niflgard", character Baldlaug:

- Seen working:
  - scatter slot 1, 1202 m from the hidden centre;
  - kin registered;
  - the self-check: 38 names OK, 0 missing, raven hook on;
  - the raven task: 5 texts, an offer of three, Mending chosen;
  - the boon put back after two deaths;
  - the respawn at the character's spot;
  - the Greylings task reward.
- Not tried yet:
  - the hints (they need a second character on the world);
  - most tasks.

**Open, look at first next time:** the slot took **15070 terrain samples**, just past `MaxSamples / 2`,
where the search stops insisting on a walk over land to the centre. So `ReachesOverLand` never passed
near that slot, and the spot may not reach the centre over land. Either the check is too strict (a 120 m
water run; GetHeight under water level along a meandering river or a lake) or it has a bug. Log why
candidates fail before changing it.

- [ ] **Fair scatter** (`Mode = Scatter`, the new default). Each world gets a hidden centre,
      derived from the world's id so every player's game agrees on it. The first four characters
      take evenly spaced slots on a ring around it, 1500 m out, each in arrival order. A slot is
      claimed in a global key (`rs_kin_<name> <slot>`). Any later character gets a Personal random
      spot.
- [ ] **Kin and their positions.** A character placed by RandomSpawn is "kin" on that world (the
      same global key). Each game sends its own position to the others every 15 s, as a mod
      message the server relays (a vanilla server does). Each game also remembers last-known
      positions in a file, its own included, so a second character on the same PC counts as an
      offline kinsman. That makes the hints testable alone.
- [ ] **Raven hints.** Every 8 minutes until reunited, Hugin points toward the nearest kinsman not
      yet found, online or last seen. The hints get sharper over time:
      - first, four directions;
      - from 15 minutes, eight directions;
      - from 30 minutes, eight directions and a rough distance;
      - from 60 minutes, sixteen directions and the distance to the nearest 100 m.

      Each hint also shows as a message top left, in case the raven cannot come.
- [ ] **Starter tasks** (the Zen journal's design, borrowed). Beginner-area tasks (gather, kill,
      craft, build, a house) with small item rewards, per character per world, on worlds where
      RandomSpawn placed the character. They have their own small window.

What to play: see the "Testing" sections of README.md once phase 1 lands.

### Phase 2: hidden until found, meetings, reunion (needs 2+ players)

- [ ] **Hidden until found:** kin you have not met are hidden from your map, and so are their
      pings and shouts.
- [ ] **Meetings:** you have met someone once you come within 20 m. It is recorded in a global key
      `rs_met_<a>_<b>` and announced on every player's screen with each player's search time. Both
      get a "Kinship" buff.
- [ ] **Reunion:** every online kinsman, at least GroupSize (4) of them, within 40 m of each other.
      It is announced with everyone's search time, and gives a "Reunited" buff.
- [ ] **Search time:** each character's own time online on that world until the reunion. World
      time is not used, because a dedicated server can run with nobody on it.

## Decisions taken on the owner's behalf (overrule freely)

- Global keys carry only values that rarely change. The game copies every distinct key text into
  each character's save statistics (`ZoneSystem.GlobalKeyAdd`), so positions travel as mod messages.
- A kinsman's identity is their character name, lower-cased with only letters and digits kept. A
  far-away player's character id cannot be read from another machine.
- The hidden scatter centre is deliberately not the Sacrificial Stones. The Stones are on the map,
  and everyone would simply walk there.
