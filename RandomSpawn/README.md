# RandomSpawn

A small BepInEx plugin for Valheim. The first time a character enters a world, it starts somewhere
random on the map instead of at the Sacrificial Stones. A group that all have it installed starts
scattered and has to find each other. The raven brings hints about where the others are, and a list of
starter tasks pays small rewards along the way.

It is standalone: it has nothing to do with the saga mod elsewhere in this repository, and needs
neither its patched game assembly nor anything else from it.

## What it does

The game picks a spawn point in this order: where you logged out, then your bed, then the
Sacrificial Stones. RandomSpawn replaces the Stones step and nothing else.

- **First visit to a world:** it picks a spot in the Meadows. The spot is dry land, not a cliff,
  clear of trees and rocks and of anyone's buildings. It must also be reachable over land, crossing
  nothing wider than a river, so nobody starts on an island cut off from the rest. A brand-new
  character still arrives by Valkyrie; she just drops it there. Where the spot is depends on the mode:
  - **Scatter (the default):** the group is spread evenly around a ring, 1200 m from a hidden centre,
    in the order they arrive. With four players, neighbours start about 1.7 km apart, and opposite
    players 2.4 km apart. The centre is a Meadows spot chosen from the world's id, so every player's
    game agrees on it. It is deliberately not the Sacrificial Stones, or everyone would simply walk
    there. A fifth player gets a Personal spot.
  - **Personal:** a random spot for each character, 500 to 4000 m from the middle of the world.
  - **Shared:** one random spot for everybody on the world.
- **Dying without a bed:** the character goes back to its own spot, not the Stones.
- **Logging back in, or a bed:** unchanged.
- **Worlds a character already knew before the plugin was installed:** unchanged. Those keep the
  Stones, so installing it never moves an existing game.

Each player's own game picks the spot, so **only the players need the plugin.** A vanilla
dedicated server is fine. A player without the plugin starts at the Stones as usual.

### Kin and the raven's hints

A character RandomSpawn placed on a world is **kin** there. The world remembers it, and its scatter
slot, in a global key `rs_kin_<name> <slot>` that the server keeps with the world. While playing, each
kinsman's game tells the others where it is every 15 seconds, as a mod message that a vanilla server
passes on. It never puts anyone on the map. Each game also remembers where every kinsman was last seen,
in `BepInEx\config\valheimgate.randomspawn.kin.txt`, its own characters included.

**Hugin brings hints** about the nearest kinsman: the first after 3 minutes of searching, then one every
8 minutes. They get sharper the longer you search:

- at first, one of four directions ("Brynja is somewhere to the north.");
- from 15 minutes, one of eight;
- from 30 minutes, also roughly how far ("far away, to the north-east");
- from an hour, one of sixteen directions and the distance to the nearest 100 m.

A kinsman who is not in the game is "last seen" somewhere. Each hint also shows top left, in case the
raven cannot come.

## Installing (players)

Everyone needs **BepInExPack_Valheim** (on Thunderstore) and this plugin.

- **With r2modman or the Thunderstore Mod Manager:** Settings → *Import local mod* → choose
  `RandomSpawn-<version>.zip`. It lists BepInExPack_Valheim as a dependency. Start the game from the
  mod manager.
- **By hand:** install BepInExPack_Valheim into the Valheim folder, as its own page describes. Then
  copy `plugins\RandomSpawn.dll` from the zip into `Valheim\BepInEx\plugins\`.
- **On a Windows machine with this repository:** `RandomSpawn\Install-RandomSpawn.ps1` does both
  steps, and `-Uninstall -RemoveBepInEx` undoes them.

Players on Xbox or Game Pass cannot install mods.

## Settings

The first launch writes `BepInEx\config\valheimgate.randomspawn.cfg`. Edit it with the game closed,
or with a config manager mod.

| Setting | Default | |
|---|---|---|
| `General.Enabled` | true | Off switch. |
| `General.Mode` | Scatter | `Scatter`: the group spread evenly around a hidden centre. `Personal`: everyone gets their own random spot. `Shared`: everyone on a world gets the same random spot, so the group starts together somewhere unexpected. In Scatter and Shared mode every player must use the same mode and area settings. |
| `General.RespawnAtSpot` | true | Dying without a bed returns you to your spot instead of the Stones. |
| `Area.MinDistance` / `MaxDistance` | 500 / 4000 | Ring around the world centre, in metres. Bigger means farther apart. The edge of the world is at 10000. |
| `Area.Biomes` | Meadows | Comma separated. Anything harsher than Meadows makes a naked start hard. |
| `Area.AvoidBuildingsRadius` | 40 | Personal and Scatter: skip spots within this many metres of anyone's buildings. 0 turns this off. |
| `Scatter.Radius` | 1200 | Scatter: how far each player starts from the hidden centre. |
| `Scatter.CentreMaxDistance` | 1500 | Scatter: the hidden centre is at most this far from the middle of the world. |
| `Kin.Enabled` | true | Position sharing and hints. |
| `Kin.GroupSize` | 4 | How many slots Scatter cuts the ring into. Every player needs the same value. |
| `Kin.Hints` | true | The raven's hints. |
| `Kin.FirstHintMinutes` / `HintMinutes` | 3 / 8 | When the first hint comes, and how often after that. |

Where each character was placed is recorded in
`BepInEx\config\valheimgate.randomspawn.spots.txt`, one line per character and world.

## Testing it

No server is needed: a new local world is a first visit just like joining a server for the first time.

1. Install it (above) and start Valheim. A BepInEx console window opens beside the game. Its log,
   `Valheim\BepInEx\LogOutput.log`, should have a line like
   `[Info   :RandomSpawn] RandomSpawn 1.1.0 loaded: on, Scatter, ring of 1200 m for 4, Meadows, ...`.
2. **First visit.** Make a NEW world and enter it with any character. Open the map: you should be
   away from the centre, with the Stones' icon somewhere else. The log says where and how far:
   `First visit to '<world>': scatter slot 1 of 4, ...` then `Spawning at (x, z), N m from the centre,
   ..., scatter slot 1, about 1200 m from the hidden centre`.
3. **New character.** Make a new character and enter a new world: the Valkyrie should fly you to the
   random spot, not to the Stones.
4. **Different spots.** Enter the same new world with a second character. It should take slot 2,
   about 1.7 km from the first, also about 1200 m from the hidden centre (in `Shared` mode, in the same
   place). In the log: `scatter slot 2 of 4`.
5. **Hints, alone.** Stay as the second character. The log says it `is kin on '<world>'`. After 3
   minutes, Hugin comes with `<first character> is not in this world now. They were last seen somewhere
   to the <direction>.`, and the same line shows top left. Open the map: the first character's spot
   should lie that way. Log in the first character again: its hints point at the second.
6. **Death without a bed.** Without placing a bed, die (drowning, a fall, or the console's `die`,
   after `devcommands`). You should wake at your spot, and the log says `back to this character's
   spot`. Using `devcommands` marks a character as having used cheats, so use a test character for this.
7. **Nothing else changed.** Log out and back in: you are where you left. Sleep in a bed, die: you
   wake at the bed. Enter an old world with an old character: you are where you logged out, and
   the log says it played there before RandomSpawn.
8. **With friends.** Host from the game (*Start server*) or use a dedicated server. Everyone with the
   plugin joins a world they have never played on, and each lands in a slot of their own. The log says
   `Heard from kinsman <name>` once their messages arrive, and the hints point at the nearest of them.

A spot that cannot be found or used falls back to the Stones, with a warning in the log saying why.

## Starter tasks

On a world where RandomSpawn placed the character, it also gets a short list of Meadows tasks, each
with a small reward. Press **J** to open and close the list. The first time on such a world, a line
top left says so. The key does nothing while you type in chat, or with a menu, the map or the
inventory open.

- **Only on that world.** Progress counts what the character does on that world from the moment the
  tasks first see it there. Wood picked up earlier, or on another world, does not count.
- **Done:** a line in the middle of the screen. The reward goes into your pack, or lands at your feet
  if the pack is full, and shows top left with its icon. Each task pays once per character per world.
  Rewards never count toward a gather task.
- **Saved with the character**, in its custom data under `RandomSpawn_tasks_<world id>_*`.
- **To click in the window** (the boon), open your inventory with Tab first, so the mouse is free. The
  window can be dragged by its title.

| Group | Task | How | Reward |
|---|---|---|---|
| Gather | A woodpile | Pick up 30 wood | 5 resin |
| Gather | Stones for the hearth | Pick up 20 stone | 2 cooked boar meat |
| Gather | Flint from the shore | Pick up 5 flint | 5 feathers |
| Gather | Raspberry season | Pick up 15 raspberries | 3 honey |
| Gather | Mushrooms | Pick up 8 mushrooms | 10 coins |
| Gather | Sticky stuff | Pick up 5 resin | 15 coins |
| Gather | Hides and scraps | Pick up 5 deer hides or leather scraps | 2 cooked deer meat |
| Gather | A proper meal | Have three different foods in you at once | 20 coins |
| Hunt | Deer hunt | Kill 3 deer | 10 flinthead arrows |
| Hunt | Boar | Kill 3 boar | 5 leather scraps |
| Hunt | Necks by the water | Kill 2 necks | 3 grilled neck tails |
| Hunt | Greylings | Kill 3 greylings | 10 resin |
| Hunt | The stag at the altar | Defeat Eikthyr (you must have hit him) | 50 coins, 5 cooked deer meat |
| Craft | A flint axe | Craft a flint axe | 10 coins |
| Craft | A crude bow | Craft a crude bow | 20 wood arrows |
| Craft | A wooden shield | Craft a wood shield | 5 resin |
| Craft | Dressed in leather | Craft 2 of: leather tunic, trousers, helmet | 2 honey |
| Build | A workbench | Build a workbench | 10 wood |
| Build | A campfire | Build a campfire | 2 cooked boar meat |
| Build | A chest | Build a chest | 10 coins |
| Build | Somewhere to wake | Build a bed under a roof and claim it | 10 coins |
| Build | A roof over your head | Rest by a fire under a roof, your bed within 20 m, for 20 s | 5 cooked deer meat |
| Raven | Hear the raven out | Hear 5 different things from the raven (Hugin or Munin) | a boon |

Kills count when the game credits you with one, as it does for its own statistics: you must have
hit the creature. "A roof over your head" uses the game's own idea of being safe at home (the Resting
icon, under a roof, near a fire, in a base) plus a bed you built or claimed within 20 m.

**The raven's boon.** Each different thing the raven tells you counts once: pressing E again on the same
words does not. Tutorials, lore and the kin hints all count. When the fifth is heard, three boons are
offered. Open the list (J), then your inventory (Tab), and click one. The boon is for good, for that
character on that world. It shows among your status effects with its name and icon, and comes back after
a death or a reload. An offer you have not answered waits, even across a logout.

| Boon | Effect |
|---|---|
| Fleet-footed | Move 10% faster |
| Packmule | Carry 50 more |
| Tireless | Stamina comes back 25% faster |
| Mending | Health comes back 25% faster |
| Wayfarer | Running and jumping cost 15% less stamina |
| Sure-footed | Falls hurt half as much |
| Steady Hands | Blocking costs 20% less stamina |
| Thick-skinned | Blunt damage slightly resisted |
| Irongut | Poison damage slightly resisted |
| Quick Study | Every skill rises 20% faster |
| Sharpened | 10% more damage with everything |

### Settings

| Setting | Default | |
|---|---|---|
| `Tasks.Enabled` | true | Off switch for the tasks (and the boon). |
| `Tasks.AllWorlds` | false | Run the tasks on every world, not only on worlds RandomSpawn placed you on. |
| `Tasks.WindowKey` | J | Opens and closes the list. Valheim does not use J. |

### Testing the starter tasks

Alone, on a new local world, with a NEW character (a new one still gets the raven's tutorials).

1. Start the game and enter the world. In `Valheim\BepInEx\LogOutput.log`, find
   `RandomSpawn tasks self-check`. Every line under it should say `OK`, and the last line
   `.. names OK, 0 MISSING`, with `raven hook on`. A `MISSING` line names a prefab the game does not have.
2. When the Valkyrie has set you down, top left: `Press J for your starter tasks`. The log says
   `Starter tasks on '<world>': 0 of 23 done.`
3. Press J: the list opens, five groups, every task `[ ]` and `0 / n`. J again closes it. Open chat
   (Enter) and type a j: the list does not open.
4. **Gather.** Fell a tree and pick up the wood. Within a second the list counts it. At 30: in the middle
   `Starter task done: A woodpile`, top left `Resin x5` with its icon, and 5 resin in your pack. The log
   says `Starter task done: 'A woodpile' (g-wood); reward: 5 Resin (inventory).`
5. **Full pack.** Fill the pack, then finish another task: the reward lands at your feet, and the log
   says `dropped at your feet`. Picking it up does not move a gather task.
6. **Build.** Build a workbench, a campfire and a chest: three tasks. Build a bed under a roof and claim
   it (E): `Somewhere to wake`. Light the fire under the roof, stand or sit by it with the bed near and
   no enemy about, until the Resting icon shows; 20 seconds later, `A roof over your head`.
7. **Craft and hunt.** A flint axe at the workbench, a crude bow, a wood shield, two leather pieces. Kill
   3 deer, 3 boar, 2 necks, 3 greylings. Each task completes on its count.
8. **Eat** three different foods (raspberries, mushrooms, cooked meat): `A proper meal`.
9. **The raven.** Each time Hugin comes, talk to him (E). The log says `The raven spoke (...): n of 5`.
   Pressing E twice on the same words counts once. At 5: `Starter task done: Hear the raven out`, then
   top left `The raven offers a boon: press J to choose`. Press J, then Tab, and click a boon. In the
   middle: `Boon: <name>`, and its icon joins your status effects.
10. **It sticks.** Log out and back in: the same progress, the same boon, its icon back. Die: within a
    second of waking, the boon is back. Leave an offer unanswered and log out: it is still there.
11. **Only that world.** Enter a world this character knew before RandomSpawn: J does nothing and there
    is no line top left. With `Tasks.AllWorlds = true` there is a fresh list there too, and progress on
    one world never moves the other's.

## Building

```powershell
.\RandomSpawn\Build-RandomSpawn.ps1     # dotnet build + RandomSpawn\dist\RandomSpawn-<version>.zip
```

It needs the .NET SDK. It compiles against the vanilla game assemblies in `libraries\`, and gets
BepInEx and HarmonyX from NuGet (`nuget.bepinex.dev`). The version is in two places,
`RandomSpawn.csproj` and `Plugin.PluginVersion`, and the build script refuses to package if they
disagree. It patches by method name (`Game.FindSpawnPoint`, `Game.RequestRespawn`), so a Valheim
update needs no rebuild unless those change.

## How it works

`src/Plugin.cs` has the config and two Harmony patches. A prefix on `Game.FindSpawnPoint` lets the
game handle a logout point or a bed, and steps in only where the game would choose the Stones.

`src/SpawnFinder.cs` then runs over a few frames. It samples the world generator's terrain, which
every client can compute from the seed without loading anything, for the right biome, height and
slope. Then it loads the chosen area the way the game loads any spawn point, checks for water,
buildings and obstacles, and returns the spot, or tries the next one.

`src/SpotMath.cs` derives the random sequence from the world and the character, or from the world
alone in Shared mode, so every player's game computes the same Shared spot. In Scatter mode it derives
the hidden centre and the ring's starting angle from the world alone. The slot comes from the order of
arrival, claimed in a global key (`src/Kin/KinLedger.cs`).

`src/Kin/` is kin. `KinNet` sends and hears the position messages (a routed RPC to everybody) and keeps
the last-seen file. `KinBehaviour` counts each character's search time and gives the hints. `Compass`
writes them. Global keys carry only things that rarely change: the game copies every distinct key text
into each character's save statistics.

`src/Tasks/` is the starter tasks, borrowed from the saga's Zen journal.

A character counts as new to a world when it has no logout point, no bed and no home point there.
The game sets a home point on every spawn and saves it per world.
