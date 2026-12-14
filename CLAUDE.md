# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

This is a Valheim game modification project that uses IL patching to inject custom cheat/enhancement features into the game. The project consists of two main components:

1. **ICanShowYouTheWorld** - The main mod DLL (C# .NET Framework 4.7.2) that provides teleportation, god mode, buffs, and other gameplay enhancements
2. **Patcher** - IL patching tool using Mono.Cecil to inject the mod into Valheim's assembly_valheim.dll

Development is done on macOS, with deployment to Steam Deck (Linux/Proton). Assemblies are cross-platform due to .NET IL.

## Build and Development Commands

### Build the solution
```bash
msbuild Valheim.sln -p:Configuration=Debug -v:minimal
```
(vstool from the discontinued Visual Studio for Mac crashes; use Mono's msbuild.)

### Standard update workflow (after Valheim patch)
```bash
# 1. Download assemblies from Steam Deck
Scripts/download.sh

# 2. Patch assembly_valheim.dll (from Patcher/bin/Debug/)
mono Patcher.exe

# 3. Copy patched assembly to libraries
# (Use Patcher/Scripts/copy_valheim_assembly_to_plugin.sh or manual copy)

# 4. Rebuild ICanShowYouTheWorld against new assembly
# (Use vstool build command above)

# 5. Upload to Steam Deck
Scripts/upload_hax.sh      # Uploads ICanShowYouTheWorld.dll
Scripts/upload_valheim.sh  # Uploads patched assembly_valheim.dll
```

### Version management
```bash
Scripts/nextversion.sh                 # prints the next version, e.g. 0.221.12-run.2026-08-31c
git tag "$(Scripts/nextversion.sh)"    # tag it
Scripts/setversion.sh                  # writes the latest tag into Assets/Version.cs
```

Builds are **date-based**: `<game version>-run.<YYYY-MM-DD>[letter]`. The letter is
added from the second build of a day onward (`b`, `c`, …), and after `z` it runs
`aa`, `ab`, … the way spreadsheet columns do — a single day has needed more than
twenty-six builds. **`aa` sorts before `z` as a string**, so never add a lexical
version comparison; nothing in the repo has one, and the date in front is what
orders builds. This replaced an
`alphaNN` counter that reached 95 and by then said nothing a date does not say
better. The `<game version>` prefix is load-bearing — the deploy scripts guard on
it and it records which Valheim API the DLL was compiled against.

Three things parse the version out of the built DLL and all three still read the
old `alphaNN` tags: `Scripts/stage_windows.sh`, `Scripts/make_release.sh`, and
`dist/windows/Install-Mod.ps1`. Change the shape and you must change all three.

**Order matters**: tag *before* `setversion.sh`, and stage *after* building, or
`stage_windows.sh` refuses — it compares the built DLL's version against the tag
precisely to stop a stale build shipping while reporting the right number.

### Unity version detection
```bash
Scripts/get_unity_version.sh  # Detects Unity version from game files
```

## Architecture

### IL Patching Entry Point
The Patcher tool modifies `assembly_valheim.dll` to inject a call to
`ICanShowYouTheWorld.NotACheater.Run()` at the start of **`FejdStartup.Start()`** — the mod
loads itself when the game starts, with no player action. The call into
`FejdStartup.OnCredits()` is still injected as well; the second call is a no-op.

**Why it moved (2026-09-19):** a saga item is only known to the game while the mod is
loaded. Load a character without visiting Credits and Thor's bow is an unresolved prefab
name — `Inventory.AddItem` logs `Failed to find item prefab`, drops it, and the next save
writes the pack without it. Gone, silently. `Start` rather than `Awake` because every
`Awake` in the menu scene has run by then, including `UnifiedPopup`'s, which owns the
failure popup. `Run()` catches everything for the same reason: an exception escaping it
would now take the main menu with it.

Two consequences worth knowing. `Start` runs again every time the player returns to the
main menu from a world, so `Run()`'s re-entry path logs and returns rather than popping a
dialog. There is **no popup on success** (removed 2026-09-19): the build is read off the gold
`SAGA v<build>` line under the main menu's version (`MenuBadge`). A popup appears only when
initialisation FAILS, and it is queued rather than pushed when the popup system is not live
yet: `UnifiedPopup.instance` is assigned in its `OnEnable`, so `CheatController.Update` shows
it on the first frame `UnifiedPopup.IsAvailable()` says yes.

The Patcher also stamps an empty marker type, `ICSYTW_EntryPoint_FejdStartup_Start`, into
the patched assembly. A byte scan for `NotACheater` only answers "patched at some point",
which is how an assembly patched before the entry point moved would pass verification and
still load the mod only from Credits. **Three things share that marker name and all three
must agree**: `Patcher/Program.cs`, `dist/windows/Install-Mod.ps1`, and
`Scripts/config.sh`. `Install-Mod.ps1 -ModOnly` now refuses an assembly that lacks it.

The patcher also modifies `Minimap.m_pins` from private to public static to allow mod access.

### Service-Based Architecture (New)

The mod now uses a modern service-based architecture with dependency injection:

**Initialization Flow:**
```
FejdStartup.Start()          [and OnCredits(), which is then a no-op]
  → NotACheater.Run()
    → ModBootstrap.Initialize()
      → Creates ServiceContainer singleton
      → Loads Configuration from JSON
      → Creates ValheimGameAPI
      → Instantiates and registers all services:
        - CombatService
        - TeleportService
        - PetService
        - SpawnService
      → Attaches CheatController and UIManager components
```

**Core Components:**

**Foundation Layer:**
- **ModBootstrap** (`Core/ModBootstrap.cs`) - Entry point that initializes the dependency injection container and all services
- **ServiceContainer** (`Core/ServiceContainer.cs`) - Thread-safe DI container supporting singleton/factory/instance registration
- **Configuration** (`Core/Configuration.cs`) - JSON-based configuration system with auto-save/load
- **IGameAPI** (`GameAPI/IGameAPI.cs`) - Abstraction layer over Valheim's game API for testability

**Service Layer:**
- **ITeleportService** (`Services/ITeleportService.cs`) - Teleportation to map cursor, spawn, safe pins
- **ICombatService** (`Services/ICombatService.cs`) - God mode, AoE damage/healing, defensive abilities, weapon scaling
- **IPetService** (`Services/IPetService.cs`) - Tamed creature buffing and damage management
- **ISpawnService** (`Services/ISpawnService.cs`) - Prefab spawning at cursor/player, structure repair, AoE effects

**Legacy Components (to be refactored):**
- **NotACheater.Run()** - Entry point that calls ModBootstrap and creates persistent GameObject
- **CheatController** (Cheat.cs) - Main MonoBehaviour managing lifecycle and command registration
- **CheatCommands.cs** - Legacy static command implementations (being gradually replaced by services)
- **UIManager.cs** - On-screen UI overlay using Unity's IMGUI system
- **InputManager.cs** - Keyboard input polling and command dispatch
- **CommandRegistry** - Global list of keyboard bindings using CommandBinding pattern

### Build flavours: dev or saga-only

The DLL is built one of two ways, and **which one is baked into it**, not configured:

```bash
Scripts/build_windows.sh --release               # "dev"  — the saga with dev mode, plus the old GM cheat mod
Scripts/build_windows.sh --release --saga-only   # "saga" — the saga alone: the release
```

`Scripts/setversion.sh` fills `__FLAVOUR__` in `VersionTemplate.cs` alongside `__VERSION__`, so
`ModVersion.FLAVOUR` and `ModVersion.IsDevBuild` are compile-time facts. (The dev flavour was
called "gm" until 2026-10-05; `make_release.sh` still reads an old "gm" DLL as dev.) **Deliberately not a
config setting**: the requirement was that nobody but the owner can reach GM, and the config
file belongs to whoever has it.

`ModVersion.FlavourMarker` exists so the flavour can be read back OUT of the built DLL, the same
decode-and-grep that reads the version. A bare `"dev"` cannot be: .NET user strings are UTF-16 in
the #US heap while field NAMES are UTF-8 in #Strings, so there is nothing to anchor a search to —
which is how the first attempt at this silently found nothing.

What a saga-only build changes, and what it must not:

- `Cheat.cs` does not **register** the GM bindings (only `F1` and `End` survive, and neither is a
  cheat), so `CommandRegistry.All` is empty and there is nothing to press or to list.
- `UIManager.OnGUI` does not draw the GM windows.
- **Dev mode is off whatever the config says** (`RunService.DevMode` reads `ModVersion.IsDevBuild`
  first): no step-skips, slay, kit or teleport, and no red dev line in the Run window. A recipient
  owns their config file, so `runDevMode` alone could not be the lock (owner, 2026-10-05).
- **`CheatCommands` itself stays alive in both flavours.** Run Mode's boons ride that pipeline
  through `WithLegacyGodModeBracket`. This removes GM's doors, never its floor.

Guards, because the remaining accident is shipping the wrong DLL: the main menu badge reads
`SAGA v<build> · DEV` in a dev build, and `Scripts/make_release.sh` reads the flavour out of the
DLL and **refuses to package a dev build** unless passed `--dev`. The zip is named for the flavour.

And the honest limit: Valheim ships its own cheats one launch option away (`-console`, then F5,
then `devcommands`). This protects the saga's score from somebody who never asked for GM. It is
not a lock.

### Configuration System

Configuration is stored in JSON at:
- **Linux/Steam Deck**: `~/.config/unity3d/IronGate/Valheim/ICanShowYouTheWorld.json`
- **Windows**: `%USERPROFILE%\AppData\LocalLow\IronGate\Valheim\ICanShowYouTheWorld.json`

**Features:**
- Auto-created with defaults on first run
- Hot-editable (restart game to apply changes)
- No DLL redeployment needed for config changes
- 28+ configurable settings (pet buffs, AoE power, combat tunables, etc.)

### Service Access Pattern

Services can be accessed via the ServiceContainer:
```csharp
// From anywhere after ModBootstrap.Initialize()
var teleport = ModBootstrap.GetService<ITeleportService>();
teleport.TeleportToMapCursor();

var combat = ModBootstrap.GetService<ICombatService>();
combat.ToggleGodMode();
```

### Command Pattern
Commands are registered using the `CommandBinding` class which encapsulates:
- Key binding (KeyCode)
- Description
- Action (callback)
- State (enabled/disabled)

InputManager polls keyboard in Update() and dispatches to appropriate commands.

**Keys are scoped per MODE, and reuse is deliberate.** The same physical key means
different things in the cheat mod and in the saga, and that is safe because the two
listeners are never both live:

1. **GM bindings** go through `InputManager` and `InputManager.Gate`, which makes every
   GM command dead while a run is live. So a GM key is free for the saga to reuse. In a
   **saga-only build they are never registered at all** — see Build flavours above.
2. **Saga bindings** are read straight from `RunService.Tick`: `Keypad1-3` pick from an
   offer — a boon offer or the thane's class card (and the activation handler returns early
   while either is up), `Keypad4-6` and `8` activate the general actives, **`Keypad7`, `0`
   and `Insert` are the three RUNGS of whichever class (way) the run took up** — several boon
   ids share each of those keys and the handler fires the HELD one — `Keypad9` is Homeward,
   and `PageDown` gates back to where you died. Since 2026-09-27 `Keypad +` and `-` carry
   two GENERAL actives (Mending Hands, Farsight): Shaman's Mercy became the Völva's Mending (on
   `Keypad0` since 2026-10-08, when Bonecaller took `Keypad7`), Unseen the Hunter's third rung on
   `Insert`. Since 2026-09-28 the **arrow keys**
   `←`/`→` cycle Thor's bow's element for a Hunter holding Elemental Arrows — unused by vanilla
   play, and the GM mod's arrow bindings are dead during a run. Since 2026-10-05 **`↑` blows the
   Wind-horn** (a ship fitting bought at the helm), and **Shift+E at a ship's helm** opens the
   fitting card (and, since 2026-10-08, closes it), whose Keypad 1-4 buy (activation stands down while it is up, because its fourth
   line shares `Keypad4` with Second Wind). `↓` is the dev "go to" key since 2026-10-06, in both
   layouts, but only **temporarily** (tagged `MACBOOK-TEMP`, for testing on a MacBook with no mouse);
   it is free again once that comes out. So is the dev ship on `mod` + `Keypad .` (`mod` + `B` on the
   laptop), whose bare key stays the deer's light.
3. **Dev bindings** are read from that same handler, so the two layers ARE in one mode and
   a modifier is the only thing that can separate them — but only where there is a second
   layer to separate. Dev owns `Keypad . Enter`, `Delete`, `Home` and `PageUp` BARE, and
   `Keypad *` and `/` bare too; with `Shift`/`Ctrl`/`Alt` held, `*` cycles the class and `/`
   learns every rung, `+` completes the step, `-` advances the clock, `Backspace` plants the
   test kit. The modifier on `+` and `-` outlived its reason (they were the player's) and is
   kept because the help text says so. See `dist/windows/DEV-MODE.md`.

The rule, sayable in one line: a saga key is the player's, a key the saga does not use is the
tester's, a key they share goes to the tester only with a modifier, and what the cheat mod
does with any of them is its own business.

**Two layouts since 2026-10-06** (`runKeyLayout` in the config: `numpad`, the default, or `laptop`).
Everything above is the numpad. A laptop has no numpad and a Mac has no `Insert`, so the laptop layout
moves the saga onto letters Valheim 1.0.17 leaves free (read from `ZInput`'s defaults; `ZInput` is unchanged in 1.0.20; 1.0.21 moved SecondaryAttack and Remove from Key 57 to the middle mouse button, which takes no key away): card choices
`J K L H U I O`, the way's rungs `U I O`, actives `J K L Y P N`, Homeward `9`, dev `Z 0 B Backspace`.
One table decides it (`RunMode/KeyLayout.cs`, pure and tested against the vanilla bindings), and every
label reads it. Player keys stand down whenever `Player.TakeInput` says the keyboard is not the
player's (chat, text fields, menus, the map), because a letter typed into chat must not fire an
ability. Every card can also be answered with TAB and a click.

A blanket "Shift plus everything" was tried first and reverted: it put a modifier on seven
keys that had nothing to collide with, and the first tester to reach for `Keypad *` found
the whole layer missing. Dev keys now also log their line (`DEV:` in `Player.log`), because
the report arrived with no way to tell a dead binding from an unheld modifier.

**Controller setups**: every command is keyboard-only and numpad-heavy, so on
a machine played with a gamepad (Steam Deck, or a couch Windows setup) the
commands need **Steam Input** remaps — bind controller inputs to the keyboard
keys, e.g. R3 → `F1` for the cheat window. The Deck's on-screen keyboard is no
help: it has no F-keys and its digits send the main row, not `Keypad 0-9`.
Note the trade-off if a controller shows double inputs (a known 8BitDo/Steam
quirk): the usual fix of disabling Steam Input for Valheim also removes the
keyboard-remap ability the mod relies on.

### MonoBehaviour Lifecycle
- `Awake()` - Component initialization
- `Update()` - Per-frame input handling
- `OnGUI()` - Immediate-mode UI rendering (IMGUI)

### Run Mode ("Saga")

A roguelite challenge mode layered on the mod (branch `feature/run-mode`).
**Resuming work on it? Read `docs/superpowers/RESUME.md` first** — current
state, the build/tag/deploy loop, what is waiting on a play-test, and the
landmines. Design lives in `docs/superpowers/specs/`, the reasoning behind the
landmines in `docs/superpowers/2026-08-16-run-mode-build-notes.md`.
**The first launch of any build is read with `grep "Saga self-check" Player.log`**: one block at run
start, a line per asset name the saga guesses, OK / FALLBACK / MISSING (`RunService.LogSelfCheck`).
`End` opens the Run window: lobby outside a run, Heat HUD during one; in dev mode, `Shift+End` opens the
dev keys window (`RunService.DevKeyTable`, since 2026-10-07). Since 2026-10-08 a boon offer left 45 s steps
aside instead of being thrown away (`BoonEngine.Stow`), flagged beside the strip; End brings it back. While a
run is live, GM-mode commands are gated off (`InputManager.Gate`) and F1 shows
the Heat HUD instead of the cheat windows.

Key pieces: pure engines in `RunMode/` (`HeatModel`, `ChallengeEngine`,
`BoonEngine` — unit-tested via `Tests/run_tests.sh`), game-coupled code in
`RunMode/Unity/` (`RunService` orchestrator, `WorldModifiers` global-key
control, `RunStorage` persistence, `BoonEffects`, `RunWindow` UI,
`GameEvents`). The Patcher injects a second call — `Character.OnDeath` →
`GameEvents.CharacterDied` — used for kill challenges and death penalties.
Empowerment and heat ride Valheim's world-modifier global keys
(`ResourceRate`, `SkillGainRate`, `EnemyDamage`, …), which PERSIST with the
world save — all writes are guarded by world-identity checks and pre-run
originals stored in the run state. Live run state: per-character JSON next to
the config. Permanent record: `Player.m_customData` (`ICSYTW_saga_*` keys).

Three codebase facts that bite here: the legacy `CheatCommands` statics (ticked
by `CheatCommands.HandlePeriodic`) and the DI services are parallel,
UNSYNCED worlds — effects must ride the legacy pipeline, which is the one
actually ticked; cached Unity objects need `ReferenceEquals`, not
`== null`, across destruction (destroyed objects compare equal to null); and a
GameObject that carries a `ZNetView` is destroyed through `ZNetScene.instance.Destroy`
(`NetObjects.Destroy`), never `UnityEngine.Object.Destroy` — the game never unregisters a
view destroyed the plain way, and the dangling entry makes `ZNetScene.Update` throw every
frame once its ZDO leaves the active area, until the world is reloaded (found 2026-11-01;
the build notes have the anatomy).

### Zen mode (since 2026-12-09)

The saga's opposite: a per-WORLD switch, on the lobby's ZEN tab (End outside a run, both flavours), that sets
Valheim's own world-modifier keys to a calm preset (passive creatures, no raids, keep everything on death, ore
through portals, double carry weight, no wear, slower food, cheaper stamina) plus one player-side comfort (frost
resistance, drying under a roof), and gives the world back exactly what it had when switched off. Spec
`docs/superpowers/specs/2026-12-09-zen-mode-design.md`, progress `docs/superpowers/2026-12-09-zen-mode-progress.md`.
Pure plan in `RunMode/ZenPlan.cs` (tested), the game side in `RunMode/Unity/Zen.cs`, owned and ticked by
`RunService`. Its own `WorldModifiers` instance, which does not sanitise originals. State per world in
`ICSYTW_zen_<world>.json` beside the config, keys stored by NAME. **Zen and a saga run never share a world**:
switching Zen on is refused while any character has a run there, and `StartRun` switches Zen off before the run
captures an original. Peace's `EventRate` is x1000, never 0 (`ZenPlan.PeaceEventRate` says why). First read of a
build: `grep "Zen self-check" Player.log`.

Phase 2 adds a per-CHARACTER journal (`RunMode/ZenJournal.cs`, `RunMode/Unity/ZenJournalService.cs`): stages that
open with the world's boss keys, a road line per stage, about 60 quests (gathering, and the saga's HEARTH line
borrowed), and moments that come once each with a gap. Phase 2b adds Zen's powers (`RunMode/ZenBoons.cs`,
`RunMode/Unity/ZenPowers.cs`): **its own `BoonEngine` and `BoonEffects`, because every boon of the saga's runs only
below `RunService.TickInner`'s no-run early return**. A quest done deals one offer from 23 general boons (never
items); Homeward and Packbrother from the start; Plenty and Keen tools toggles; ship fittings with sail and hull
priced in materials. All of it lives in `Player.m_customData` (`ICSYTW_zen_*`). **Every Zen exit unwinds the powers
first** (effects, skill loans, ships), then the world keys; a world entered without Zen gives back any skill loans
the character carries, before a saga can resume. While Zen is on, the GM keys are gated as during a run
(`RunService.GmKeysGated`).

Phase 2c (2026-12-09): homestead quests in every stage (`ZenQuest.Home`; the page shows "At home" first), and
**Hearth-strong**, the owner's power curve ("doing hearth quests makes you powerful enough that it's kind of zen to
kill bosses"): the rank is `ZenJournal.HomeQuestsDone` of the character's done list, DERIVED and never stored, and
gives damage, armour and health per rank while Zen is on (`RunMode/ZenHearth.cs`, `RunMode/Unity/ZenHearthEffect.cs`,
rates `zenHearth*PerRank`). Damage and armour ride one `SE_Stats` ("ICSYTW_ZenHearth"), so no item is touched and
the weapon ceiling does not apply to it; health is Zen's own `BaseHp` loan beside Hearty's.

## Unity Version Management

**Critical**: Unity version must match between development and deployed game. Valheim updates may change Unity versions.

### Check Unity version on Steam Deck
```bash
ssh deck@192.168.86.42
cd /home/deck/.local/share/Steam/steamapps/common/Valheim/valheim_Data
strings globalgamemanagers | head -n1
```

### Download unstripped Unity assemblies
When Unity version changes, download from https://unity.bepinex.dev/:
- `https://unity.bepinex.dev/corlibs/[VERSION].zip`
- `https://unity.bepinex.dev/libraries/[VERSION].zip`

Extract both to the same folder and copy to:
1. `libraries/` folder (for development/linking)
2. Steam Deck `/home/deck/.local/share/Steam/steamapps/common/Valheim/valheim_Data/Managed/` (for runtime)

Current Unity version: 6000.0.85 (Unity 6; 6000.0.58 from Valheim 0.221.6, 6000.0.61 since 0.221.12, 6000.0.75 since 1.0.12 — unchanged by 1.0.15, 1.0.16, 1.0.17, 1.0.20 and 1.0.21 — and 6000.0.85 since 1.0.32, whose bepinex zips are named `6000.0.85.zip`, without the `f2` the game reports)

## Deployment

The same `ICanShowYouTheWorld.dll` works on every platform (pure IL). Only the
patched `assembly_valheim.dll` is per-platform: each install's *own* original
must be patched, since the binaries differ between platforms even at the same
game version. All installs must be on the same game version — the deploy
scripts enforce this with a version guard (`Scripts/game_version.sh`, which
reads the version out of the assembly's IL).

**Activation** (all platforms): start Valheim. The mod loads itself at startup and says so on
the main menu's own version line. Visiting Credits is no longer required (and does nothing but
log a line). There is **no popup on success** — only if initialisation failed.

**Is it loaded?** The main menu's own version line carries a gold `SAGA <build>` line under it
(`MenuBadge.cs`, appended to `FejdStartup.m_versionLabel` by reflection — the mod does not
reference TextMeshPro). Since the success popup was removed this is the ONLY answer, which is
why the line is kept SHORTER than the game's own: a longer one wraps, and a wrapped one
overflows the label's rect and draws on top of itself.

### Steam Deck (Linux)

**Target**: 192.168.86.42, `/home/deck/.local/share/Steam/steamapps/common/Valheim/valheim_Data/Managed/`

```bash
Scripts/download.sh        # pull assembly, patch to patched/
Scripts/upload_hax.sh      # ICanShowYouTheWorld.dll
Scripts/upload_valheim.sh  # patched assembly_valheim.dll
```

### macOS (native build, Apple Silicon)

**Target**: `~/Library/Application Support/Steam/steamapps/common/Valheim/valheim.app/Contents/Resources/Data/Managed/`

```bash
Scripts/download_macos.sh      # patch from the local install -> patched/macos/
Scripts/deploy_local.sh        # deploy + re-sign + verify
Scripts/deploy_local.sh --restore   # back to vanilla
```

**Critical — code signing**: every file inside a `.app` is covered by the
bundle's signature seal. Changing *or adding* one invalidates it, and Apple
Silicon then refuses to launch with *"valheim.app is damaged and can't be
opened"* — which prompts macOS to suggest trashing the app. `deploy_local.sh`
handles this: it re-signs ad-hoc after deploying (preserving entitlements and
the hardened-runtime flag, regenerating the designated requirement, which the
original Developer ID one would fail), verifies the result, and keeps backups
*outside* the bundle. Never hand-copy DLLs into `valheim.app`.

### Windows

Push from the Mac over SSH, mirroring the Deck flow. No signing constraints.

```bash
Scripts/download_windows.sh   # pull that machine's assembly, patch -> patched/windows/
Scripts/upload_windows.sh     # deploy both DLLs
```

Setup: see **[SSH_SETUP.md](SSH_SETUP.md)** for enabling SSH on every push
target (SteamOS and Windows 11). Short version: enable the optional **OpenSSH
Server** feature on Windows and set `WIN_HOST` in `Scripts/config.sh`. Two
gotchas, both handled/explained by `Scripts/win_common.sh`:

- For an **administrator** account, Windows OpenSSH ignores
  `~/.ssh/authorized_keys`; the key belongs in
  `C:\ProgramData\ssh\administrators_authorized_keys` with ACLs restricted to
  Administrators and SYSTEM.
- The default Steam path contains spaces, and `scp` passes remote paths
  through `cmd.exe`. Pointing `WIN_VALHEIM_MANAGED` at a space-free Steam
  library sidesteps the quoting entirely.

## Update Scenarios

### Simple scenario: Valheim patch only
Valheim updates via Steam, overwriting patched assembly_valheim.dll
→ Re-download assembly, re-patch with Patcher.exe, **rebuild the mod against
the new assembly**, re-upload both DLLs. Re-patching alone is never enough:
the mod DLL is compiled against one exact game assembly, and every update so
far has changed something it calls (1.0.12: five signatures gained a trailing
parameter, `PlayerProfile.m_playerStats` became an array, `Hoverable` gained
`GetHoverOffset()`). The deploy scripts and the Windows installer refuse a mod
whose version prefix does not match the game's version for this reason.

**1.0.15 (2026-09-19) was the first exception**: all 316 member references from the built
mod DLL into the game's assemblies still resolved, and the rebuild needed no source change.
Checking that first is cheap and worth doing — read every `MemberReference` out of the built
mod DLL with Cecil and look each one up in the new assemblies. It turns "what did they
break this time" into a list before a single compile. (The one rename spotted in 1.0.15,
`FejdStartup.PlayIntroCinematic` → `TryPlayIntroCinematic`, is not something the mod calls.)

**1.0.16 (2026-09-27) and 1.0.17 (2026-10-06) needed no source change either.** The check is now a script:
`bash Scripts/check_refs.sh` (default: this Mac's install; or pass any Managed folder) lists every type and
member the built mod uses that the new assemblies no longer have. For 1.0.17 that was 0 of 843 members, and for
1.0.20 (2026-10-15, straight from 1.0.17) 0 of 900, and for 1.0.21 (2026-11-01, done on the Windows box) 0 of 900 again,
and for 1.0.32 (2026-12-09, Windows box, Unity included) 0 of 900. **A clean check_refs does not cover enum values**,
which C# copies into the mod as numbers: see 1.0.32 below.
The update itself is commit `65c2159`'s recipe: copy the four game assemblies (`assembly_valheim`,
`assembly_utils`, `assembly_guiutils`, `Splatform`) into `libraries/`, re-patch the reference assembly, move
the version prefix in `Version.cs`, then tag, build, stage, and deploy everywhere. Windows needs a FULL
install, since its game assembly was replaced. Then decompile the new version and read its diff against the
last (below): check_refs says whether every name still exists, the diff says what the game now DOES.

### Reading the game's code

`bash Scripts/decompile_game.sh` turns the four game assemblies in `libraries/` into readable C# with ILSpy's
`ilspycmd` (about 10 s; install once with `dotnet tool install -g ilspycmd`), one folder per game version at
`~/Development/valheim-decompiled/<version>/`. Read `Turret.cs` there rather than an IL dump. Since 2026-10-15.

- `decompile_game.sh <rev>` does a past version from git (`libraries/` at that commit; `c4f6756` holds 1.0.17).
- `decompile_game.sh --diff 1.0.17 1.0.20` lists the files that changed and writes the whole diff beside them.
- **It is Iron Gate's code: it lives outside every repo and is never committed.** The script refuses a target
  inside a git work tree. It reads `libraries/`, which holds the VANILLA assemblies, so it reads as the game ships.
- **On the Windows box** neither this script nor `check_refs.sh` runs as written: their helpers compile with
  `mcs`/`csc` and run under `mono`, which Windows lacks. What worked for 1.0.21: compile `Scripts/CheckRefs.cs`
  with Visual Studio's Roslyn `csc.exe` (`MSBuild\Current\Bin\Roslyn\`, `-r:` the bundled `Mono.Cecil.dll`,
  `System.dll`, `System.Core.dll`) and run the exe directly; and run `ilspycmd` by hand into
  `<out>\<version>\<assembly>\` (this script's layout, with its `SOURCE.txt`), after which `--diff` works.
  Run ilspycmd on the new game DLLs COPIED BESIDE `libraries/`, not in the game folder, or the diff is mostly
  resolution noise. `Scripts/GetGameVersion.cs` compiles the same way (Roslyn csc plus Cecil) to read an
  assembly's game version.

1.0.20's diff (33 files, most of it one generated file) touched nothing the saga calls: drop and upgrade luck are
saved per player, the cheated-item flag was reworked (an item still counts as cheated above 10,000 total damage,
far past the saga's x2.5 ceiling), and the save and network formats moved on, so a world or character saved in
1.0.20 no longer opens in 1.0.17.

1.0.21's diff (41 source files, 2026-11-01, read on the Windows box) touched nothing the saga calls either. What
moved: `PlayerProfile.GetStat` takes a `DifficultyRequirement` (the mod does not call it); `StatusEffect` gained
`SetDuration`, which the soft-death effect now uses to keep its timer honest; `WearNTear` caches the pieces that
support it and accepts equal support (`>=`, was `>`); `CookingStation` records who put the food on; `Minimap`
lost its hard-coded `P` ping; `ZInput` moved SecondaryAttack and Remove to the middle mouse button; the Steam
world list refreshes its cache. The save-format constants did not move.

1.0.32 (Steam, 2026-11-30; rebuilt on the Windows box 2026-12-09, straight from 1.0.21) also moved Unity to
6000.0.85. Its diff is 61 files once both versions are decompiled against the same `libraries/` (decompiling one
from the game folder, which has `SoftReferenceableAssets.dll`, and the other from `libraries/`, which does not,
makes 136 files of noise). What matters:

- **`GlobalKeys` gained `defeated_queen`, `defeated_fader`, `defeated_frozenking` IN THE MIDDLE**, after
  `defeated_bonemass`, so `activeBosses` through `AshlandsOcean` and `Count` all moved up by 3. An enum value is
  compiled into the mod as a number, so check_refs cannot see this and an old build would silently ask for the
  wrong key. The mod names none of the moved keys, and the run save stores only world-modifier keys as ints, all
  before the insertion; Zen stores key NAMES for this reason. **Never persist a game enum as an int.**
- `ZoneSystem.m_globalKeysValues` is case-insensitive now. Network version 41 to 42; save formats unchanged.
- `ZInput` changed only gamepad deadzones: the default bindings, and so both key layouts, are as before.
- The Ashlands sea's heat now cools off properly when out of the water; summons have name blockers
  (`Character.m_summonNameBlockers`); the cooking station credits the cook over RPC; `help` in the console pages.
- World-modifier keys the mod writes reach the world's `.fwl` (`World.m_startingGlobalKeys`, through
  `ZoneSystem.GlobalKeyAdd`), and `ZoneSystem.SetStartingGlobalKeys` clears and re-reads them from there at load.

### Complex scenario: Unity version change
Check https://valheim.fandom.com/wiki/Version_History for Unity version updates
→ Download new Unity binaries from bepinex, update libraries/, rebuild, re-patch, re-upload

### Feature addition to mod
Changes only to ICanShowYouTheWorld code
→ Rebuild, upload ICanShowYouTheWorld.dll only (no need to re-patch or upload assembly_valheim.dll)

## Directory Structure

- **ICanShowYouTheWorld/** - Main mod C# project (.csproj)
- **Patcher/** - IL patching tool using Mono.Cecil
- **Scripts/** - Build automation and deployment scripts
- **libraries/** - Unity and Valheim assemblies for linking
- **binaries/** - Unity version-specific binaries organized by version
- **Release/** - Release builds
- **RandomSpawn/** - A STANDALONE BepInEx plugin, unrelated to the saga (since 2026-12-14): a character's first
  visit to a world starts somewhere random instead of at the Sacrificial Stones, for friends who want to start
  scattered. SDK-style project (`dotnet build`), Harmony patches by name on `Game.FindSpawnPoint`, compiled against
  the vanilla `libraries/`. Its README covers install, settings and what to test. **The Windows box now has
  BepInExPack_Valheim in the game folder** (`winhttp.dll`, `BepInEx/`): it loads before the game and leaves
  `assembly_valheim.dll` alone, so the saga's install is unaffected; `RandomSpawn/Install-RandomSpawn.ps1
  -Uninstall -RemoveBepInEx` takes it out.

## Important Notes

- **Security**: This is game modification software for personal use. The code patches game binaries and provides cheat functionality.
- **Cross-platform**: Development on macOS, deployment to Steam Deck (Linux). .NET IL is platform-agnostic.
- **Unity IMGUI**: UI is built using Unity's immediate-mode GUI (OnGUI pattern), not the newer UI Toolkit.
- **Keyboard shortcuts**: Primarily numpad-focused (Keypad 0-9, arrows, Home, Insert, NumLock, F1).
