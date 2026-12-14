using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace RandomSpawn
{
    public enum SpawnMode
    {
        /// <summary>Every character gets its own spot on each world.</summary>
        Personal,

        /// <summary>Every character on a world gets the same spot (all players need this setting).</summary>
        Shared,

        /// <summary>
        /// The group is spread evenly around a ring with a hidden centre: equally far from the centre
        /// and from each other. Arrival order decides the slot. All players need the same ring settings.
        /// </summary>
        Scatter,
    }

    /// <summary>
    /// RandomSpawn: a character's first visit to a world puts it somewhere random instead of at the
    /// Sacrificial Stones, and a death with no bed brings it back there. Client-side only: a vanilla
    /// dedicated server is fine, and a player without the plugin simply starts at the Stones.
    /// </summary>
    [BepInPlugin(Guid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "valheimgate.randomspawn";
        public const string PluginName = "RandomSpawn";
        public const string PluginVersion = "1.1.0"; // keep in step with <Version> in RandomSpawn.csproj

        internal static ManualLogSource Log;
        internal static SpotBook Book;
        internal static readonly SpawnFinder Finder = new SpawnFinder();

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<SpawnMode> Mode;
        internal static ConfigEntry<bool> RespawnAtSpot;
        internal static ConfigEntry<float> MinDistanceEntry;
        internal static ConfigEntry<float> MaxDistanceEntry;
        internal static ConfigEntry<Heightmap.Biome> BiomesEntry;
        internal static ConfigEntry<float> AvoidBuildingsRadius;
        internal static ConfigEntry<float> ScatterRadius;
        internal static ConfigEntry<float> ScatterCentreMaxDistance;

        internal static float MinDistance => Mathf.Min(MinDistanceEntry.Value, MaxDistanceEntry.Value - 100f);
        internal static float MaxDistance => Mathf.Max(MaxDistanceEntry.Value, MinDistanceEntry.Value + 100f);
        internal static Heightmap.Biome Biomes => BiomesEntry.Value == Heightmap.Biome.None ? Heightmap.Biome.Meadows : BiomesEntry.Value;

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "Turn the whole plugin off without uninstalling it.");
            Mode = Config.Bind("General", "Mode", SpawnMode.Scatter,
                "Scatter: the group is spread evenly around a ring with a hidden centre, in order of arrival " +
                "(every player needs the same Scatter settings and Kin.GroupSize). " +
                "Personal: every character gets its own random spot on each world. " +
                "Shared: everyone on a world gets the SAME random spot (every player needs Shared and the same distances and biomes).");
            RespawnAtSpot = Config.Bind("General", "RespawnAtSpot", true,
                "Dying without a bed sends a character back to its random spot instead of the Sacrificial Stones. " +
                "Only on worlds the character first entered with this plugin.");
            MinDistanceEntry = Config.Bind("Area", "MinDistance", 500f, new ConfigDescription(
                "Closest a spot may be to the centre of the world, in metres. The Sacrificial Stones are near the centre.",
                new AcceptableValueRange<float>(0f, 9900f)));
            MaxDistanceEntry = Config.Bind("Area", "MaxDistance", 4000f, new ConfigDescription(
                "Farthest a spot may be from the centre of the world, in metres. The world's edge is at 10000.",
                new AcceptableValueRange<float>(100f, 10000f)));
            BiomesEntry = Config.Bind("Area", "Biomes", Heightmap.Biome.Meadows,
                "Biomes a spot may be in, comma separated (Meadows, BlackForest, Swamp, Mountain, Plains, Mistlands, AshLands, DeepNorth). " +
                "Anything but Meadows makes a fresh character's start much harder.");
            AvoidBuildingsRadius = Config.Bind("Area", "AvoidBuildingsRadius", 40f, new ConfigDescription(
                "Personal and Scatter modes: pass over a spot when someone has built within this many metres of it. 0 turns this off.",
                new AcceptableValueRange<float>(0f, 500f)));
            ScatterRadius = Config.Bind("Scatter", "Radius", 1200f, new ConfigDescription(
                "Scatter mode: how far each player starts from the hidden centre, in metres. With 4 players, " +
                "neighbours start about 1.4 times this apart, and opposite players twice this.",
                new AcceptableValueRange<float>(200f, 4000f)));
            ScatterCentreMaxDistance = Config.Bind("Scatter", "CentreMaxDistance", 1500f, new ConfigDescription(
                "Scatter mode: the hidden centre is a Meadows spot at most this far from the middle of the world.",
                new AcceptableValueRange<float>(0f, 5000f)));

            Book = new SpotBook(Path.Combine(Paths.ConfigPath, Guid + ".spots.txt"));
            try
            {
                Book.Load();
            }
            catch (Exception e)
            {
                Log.LogWarning($"Could not read the spots file, starting with none: {e.Message}");
            }

            new Harmony(Guid).PatchAll(typeof(Plugin).Assembly);

            // The two features beside the spawn own their files under src/Kin and src/Tasks.
            Kin.KinModule.Init(Config, Logger, gameObject);
            Tasks.TaskModule.Init(Config, Logger, gameObject);

            string area = Mode.Value == SpawnMode.Scatter
                ? $"ring of {ScatterRadius.Value} m for {Kin.KinModule.GroupSize.Value}"
                : $"{MinDistance} to {MaxDistance} m";
            Log.LogInfo($"{PluginName} {PluginVersion} loaded: {(Enabled.Value ? "on" : "OFF")}, {Mode.Value}, " +
                        $"{area}, {Biomes}, respawn at spot {(RespawnAtSpot.Value ? "on" : "off")}, " +
                        $"{Book.Count} spot(s) on record.");
        }
    }

    /// <summary>
    /// The game picks a spawn point in <c>Game.FindSpawnPoint</c>: the logout point, else the bed,
    /// else the Sacrificial Stones. This steps in only at the third, and otherwise lets the original run.
    /// </summary>
    [HarmonyPatch(typeof(Game), "FindSpawnPoint")]
    internal static class FindSpawnPointPatch
    {
        private static bool Prefix(ref bool __result, ref Vector3 point, ref bool usedLogoutPoint, float dt,
                                   PlayerProfile ___m_playerProfile, bool ___m_respawnAfterDeath)
        {
            try
            {
                if (!Plugin.Enabled.Value || s_failed)
                    return true;

                PlayerProfile profile = ___m_playerProfile;
                if (profile == null || ZNet.instance == null || ZoneSystem.instance == null || ZNetScene.instance == null)
                    return true;

                // The game's own order, untouched: a logout point (unless respawning after death), then a bed.
                // A bed that has gone missing is cleared by the original, which comes back here next frame.
                if (!___m_respawnAfterDeath && profile.HaveLogoutPoint())
                    return true;
                if (profile.HaveCustomSpawnPoint())
                    return true;

                bool found = false;
                Vector3 spot = Vector3.zero;
                if (!Plugin.Finder.TryHandle(profile, ___m_respawnAfterDeath, dt, ref spot, ref found))
                    return true;

                point = spot;
                usedLogoutPoint = false;
                __result = found;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Spawn search failed, leaving it to the game: {e}");
                Plugin.Finder.GiveUp();
                s_failed = true;
                return true;
            }
        }

        // Set when the search threw: stay out of the way until the next respawn request.
        internal static bool s_failed;
    }

    /// <summary>Every respawn request (world load, death) starts a fresh search.</summary>
    [HarmonyPatch(typeof(Game), nameof(Game.RequestRespawn))]
    internal static class RequestRespawnPatch
    {
        private static void Postfix()
        {
            Plugin.Finder.Reset();
            FindSpawnPointPatch.s_failed = false;
        }
    }
}
