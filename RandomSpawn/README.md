# RandomSpawn

A small BepInEx plugin for Valheim. The first time a character enters a world, it starts somewhere
random on the map instead of at the Sacrificial Stones. A group that all have it installed starts
scattered and has to find each other.

It is standalone: it has nothing to do with the saga mod elsewhere in this repository, and needs
neither its patched game assembly nor anything else from it.

## What it does

The game picks a spawn point in this order: where you logged out, then your bed, then the
Sacrificial Stones. RandomSpawn replaces the Stones step and nothing else.

- **First visit to a world:** it picks a random spot, by default in the Meadows between 500 and
  4000 m from the centre. The spot is dry land, not a cliff, and clear of trees and rocks. In
  Personal mode it also skips spots within 40 m of anyone's buildings. A brand-new character still
  arrives by Valkyrie; she just drops it there.
- **Dying without a bed:** the character goes back to its own spot, not the Stones.
- **Logging back in, or a bed:** unchanged.
- **Worlds a character already knew before the plugin was installed:** unchanged. Those keep the
  Stones, so installing it never moves an existing game.

Each player's own game picks the spot, so **only the players need the plugin.** A vanilla
dedicated server is fine. A player without the plugin starts at the Stones as usual.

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
| `General.Mode` | Personal | `Personal`: everyone gets their own spot. `Shared`: everyone on a world gets the same random spot, so the group starts together somewhere unexpected. In Shared mode every player must use the same Mode, distances and biomes. |
| `General.RespawnAtSpot` | true | Dying without a bed returns you to your spot instead of the Stones. |
| `Area.MinDistance` / `MaxDistance` | 500 / 4000 | Ring around the world centre, in metres. Bigger means farther apart. The edge of the world is at 10000. |
| `Area.Biomes` | Meadows | Comma separated. Anything harsher than Meadows makes a naked start hard. |
| `Area.AvoidBuildingsRadius` | 40 | Personal mode: skip spots within this many metres of anyone's buildings. 0 turns this off. |

Where each character was placed is recorded in
`BepInEx\config\valheimgate.randomspawn.spots.txt`, one line per character and world.

## Testing it

No server is needed: a new local world is a first visit just like joining a server for the first time.

1. Install it (above) and start Valheim. A BepInEx console window opens beside the game. Its log,
   `Valheim\BepInEx\LogOutput.log`, should have a line like
   `[Info   :RandomSpawn] RandomSpawn 1.0.0 loaded: on, Personal, 500 to 4000 m, Meadows, ...`.
2. **First visit.** Make a NEW world and enter it with any character. Open the map: you should be
   away from the centre, with the Stones' icon somewhere else. The log says where and how far:
   `First visit to '<world>': looking for ...` then `Spawning at (x, z), N m from the centre, ...`.
3. **New character.** Make a new character and enter a new world: the Valkyrie should fly you to the
   random spot, not to the Stones.
4. **Different spots.** Enter the same new world with a second character. It should land somewhere
   else (in `Shared` mode, in the same place).
5. **Death without a bed.** Without placing a bed, die (drowning, a fall, or the console's `die`,
   after `devcommands`). You should wake at your spot, and the log says `back to this character's
   spot`. Using `devcommands` marks a character as having used cheats, so use a test character for this.
6. **Nothing else changed.** Log out and back in: you are where you left. Sleep in a bed, die: you
   wake at the bed. Enter an old world with an old character: you are where you logged out, and
   the log says it played there before RandomSpawn.
7. **With friends.** Host from the game (*Start server*) or use a dedicated server. Everyone with the
   plugin joins a world they have never played on, and each lands somewhere different.

A spot that cannot be found or used falls back to the Stones, with a warning in the log saying why.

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
alone in Shared mode, so every player's game computes the same Shared spot.

A character counts as new to a world when it has no logout point, no bed and no home point there.
The game sets a home point on every spawn and saves it per world.
