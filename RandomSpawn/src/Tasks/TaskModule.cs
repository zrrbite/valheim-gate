using System;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace RandomSpawn.Tasks
{
    /// <summary>
    /// Starter tasks: small rewards for simple beginner-area tasks. Plugin.Awake calls Init once;
    /// everything else of this feature lives under src/Tasks/.
    /// </summary>
    /// <remarks>
    /// The tasks run for a character on a world RandomSpawn placed it on (its spot is in the spot book), or on every
    /// world with Tasks.AllWorlds. The table is TaskTable, the game side TaskTracker, the boons TaskBoons.
    /// </remarks>
    internal static class TaskModule
    {
        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> AllWorlds;
        internal static ConfigEntry<KeyboardShortcut> WindowKey;

        /// <summary>True once the postfix on Raven.Talk is in; the raven task cannot move without it.</summary>
        internal static bool RavenHooked;

        public static void Init(ConfigFile config, ManualLogSource log, GameObject host)
        {
            Log = log;

            Enabled = config.Bind("Tasks", "Enabled", true,
                "Starter tasks: small rewards for simple Meadows tasks (gather, hunt, craft, build), and a boon from the raven. " +
                "Only on worlds where RandomSpawn placed the character, unless AllWorlds is on.");
            AllWorlds = config.Bind("Tasks", "AllWorlds", false,
                "Run the starter tasks on every world, not only on worlds where RandomSpawn placed the character.");
            // J: Valheim 1.0.32's default bindings leave it free (ZInput.ResetKBMButtons), and the saga mod on the same
            // PC keeps to F1, End, Insert, Home, Delete, PageUp/PageDown, the arrows and the numpad by default.
            WindowKey = config.Bind("Tasks", "WindowKey", new KeyboardShortcut(KeyCode.J),
                "Opens and closes the starter tasks window. Ignored while typing in chat, in menus, the map or the inventory.");

            try
            {
                var tracker = host.GetComponent<TaskTracker>();
                if (tracker == null) tracker = host.AddComponent<TaskTracker>();
                TaskTracker.Instance = tracker;
            }
            catch (Exception e)
            {
                log.LogError($"Starter tasks could not start: {e}");
                return;
            }

            HookRaven(log);
        }

        /// <summary>
        /// A postfix on Raven.Talk, the private method where the raven speaks a text to the local player (1.0.32). Patched
        /// by hand rather than by attribute, so a game update that renames it costs only the raven task, not the plugin's
        /// PatchAll.
        /// </summary>
        private static void HookRaven(ManualLogSource log)
        {
            try
            {
                var talk = AccessTools.Method(typeof(Raven), "Talk");
                if (talk == null)
                {
                    log.LogWarning("Starter tasks: Raven.Talk not found; the raven task cannot move.");
                    return;
                }
                new Harmony(Plugin.Guid + ".tasks").Patch(talk, postfix: new HarmonyMethod(typeof(RavenTalkHook), nameof(RavenTalkHook.Postfix)));
                RavenHooked = true;
            }
            catch (Exception e)
            {
                log.LogWarning($"Starter tasks: could not hook Raven.Talk ({e.Message}); the raven task cannot move.");
            }
        }
    }

    /// <summary>Counts what the raven says. Talk speaks only when it has a text (m_currentText not null).</summary>
    internal static class RavenTalkHook
    {
        internal static void Postfix(Raven.RavenText ___m_currentText)
        {
            try
            {
                var tracker = TaskTracker.Instance;
                if (___m_currentText != null && Player.m_localPlayer != null && tracker != null) tracker.OnRavenSpoke(___m_currentText);
            }
            catch
            {
                // never the game's problem
            }
        }
    }
}
