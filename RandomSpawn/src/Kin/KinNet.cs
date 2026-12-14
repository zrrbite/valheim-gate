using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace RandomSpawn.Kin
{
    /// <summary>
    /// Where the kin are. Every game sends its own position to all the others as a routed message
    /// (a vanilla server relays one it has no handler for), and keeps the last place it heard of
    /// each kinsman in a file. Its own place goes in the same file, so a second character on the
    /// same PC finds the first as an offline kinsman: that is how the hints can be tried alone.
    /// </summary>
    internal static class KinNet
    {
        public const string Rpc = "RandomSpawn_KinPos";
        private const int MessageVersion = 1;
        private const float OnlineSeconds = 45f;

        internal sealed class Sighting
        {
            public long WorldUid;
            public string Id;
            public string Name;
            public float X;
            public float Z;
            public float SearchSeconds;
            public long UnixSeconds;

            /// <summary>Time.realtimeSinceStartup when last heard this session; -1 when only from the file.</summary>
            public float HeardAt = -1f;
        }

        private static readonly Dictionary<string, Sighting> s_sightings = new Dictionary<string, Sighting>();
        private static string s_path;
        private static bool s_dirty;

        private static string Key(long worldUid, string id)
        {
            return worldUid.ToString(CultureInfo.InvariantCulture) + ":" + id;
        }

        public static void Init()
        {
            s_path = Path.Combine(Paths.ConfigPath, Plugin.Guid + ".kin.txt");
            try
            {
                Load();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Could not read the kin file, starting with none: {e.Message}");
            }
        }

        public static bool IsOnline(Sighting s)
        {
            return s.HeardAt >= 0f && Time.realtimeSinceStartup - s.HeardAt < OnlineSeconds;
        }

        public static IEnumerable<Sighting> ForWorld(long worldUid)
        {
            foreach (Sighting s in s_sightings.Values)
            {
                if (s.WorldUid == worldUid)
                    yield return s;
            }
        }

        /// <summary>Leaving a world: nobody there is heard from any more.</summary>
        public static void MarkAllOffline()
        {
            foreach (Sighting s in s_sightings.Values)
                s.HeardAt = -1f;
        }

        /// <summary>Called on every world load: a new world session has a new routed-RPC table.</summary>
        public static void RegisterRpc()
        {
            if (ZRoutedRpc.instance == null)
                return;
            try
            {
                ZRoutedRpc.instance.Register<ZPackage>(Rpc, OnKinPos);
            }
            catch (ArgumentException)
            {
                // Already registered for this session.
            }
        }

        /// <summary>Tells every other game where this character is, and remembers it here too.</summary>
        public static void Broadcast(long worldUid, string id, string name, Vector3 position, float searchSeconds)
        {
            Record(worldUid, id, name, position.x, position.z, searchSeconds, heard: false);

            if (ZRoutedRpc.instance == null)
                return;
            var pkg = new ZPackage();
            pkg.Write(MessageVersion);
            pkg.Write(worldUid);
            pkg.Write(id);
            pkg.Write(name ?? "");
            pkg.Write(position.x);
            pkg.Write(position.z);
            pkg.Write(searchSeconds);
            ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.Everybody, Rpc, pkg);
        }

        private static void OnKinPos(long sender, ZPackage pkg)
        {
            try
            {
                if (pkg.ReadInt() != MessageVersion)
                    return;
                long worldUid = pkg.ReadLong();
                string id = pkg.ReadString();
                string name = pkg.ReadString();
                float x = pkg.ReadSingle();
                float z = pkg.ReadSingle();
                float search = pkg.ReadSingle();

                if (ZNet.instance == null || worldUid != ZNet.instance.GetWorldUID())
                    return;
                if (sender == ZNet.GetUID())
                    return; // our own message, delivered back to us

                Record(worldUid, id, name, x, z, search, heard: true);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Unreadable kin message: {e.Message}");
            }
        }

        private static void Record(long worldUid, string id, string name, float x, float z, float search, bool heard)
        {
            string key = Key(worldUid, id);
            if (!s_sightings.TryGetValue(key, out Sighting s))
            {
                s = new Sighting { WorldUid = worldUid, Id = id };
                s_sightings[key] = s;
                if (heard)
                    Plugin.Log.LogInfo($"Heard from kinsman {name} ({id}).");
            }
            s.Name = string.IsNullOrEmpty(name) ? KinId.Display(id) : name;
            s.X = x;
            s.Z = z;
            s.SearchSeconds = search;
            s.UnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (heard)
                s.HeardAt = Time.realtimeSinceStartup;
            s_dirty = true;
        }

        private static void Load()
        {
            s_sightings.Clear();
            if (s_path == null || !File.Exists(s_path))
                return;

            foreach (string raw in File.ReadAllLines(s_path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                string[] p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 7)
                    continue;
                if (!long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long world) ||
                    !float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                    !float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                    !float.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float search) ||
                    !long.TryParse(p[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix))
                    continue;

                s_sightings[Key(world, p[1])] = new Sighting
                {
                    WorldUid = world,
                    Id = p[1],
                    X = x,
                    Z = z,
                    SearchSeconds = search,
                    UnixSeconds = unix,
                    Name = string.Join(" ", p, 6, p.Length - 6),
                };
            }
        }

        public static void SaveIfDirty()
        {
            if (!s_dirty || s_path == null)
                return;
            s_dirty = false;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# RandomSpawn: the last place each kinsman was heard of, per world.");
                sb.AppendLine("# worldUid id x z searchSeconds unixTime name");
                foreach (Sighting s in s_sightings.Values)
                {
                    sb.Append(s.WorldUid.ToString(CultureInfo.InvariantCulture)).Append(' ')
                      .Append(s.Id).Append(' ')
                      .Append(s.X.ToString("0.0", CultureInfo.InvariantCulture)).Append(' ')
                      .Append(s.Z.ToString("0.0", CultureInfo.InvariantCulture)).Append(' ')
                      .Append(s.SearchSeconds.ToString("0", CultureInfo.InvariantCulture)).Append(' ')
                      .Append(s.UnixSeconds.ToString(CultureInfo.InvariantCulture)).Append(' ')
                      .Append(string.IsNullOrEmpty(s.Name) ? KinId.Display(s.Id) : s.Name.Replace('\n', ' '))
                      .AppendLine();
                }
                string tmp = s_path + ".tmp";
                File.WriteAllText(tmp, sb.ToString());
                if (File.Exists(s_path))
                    File.Delete(s_path);
                File.Move(tmp, s_path);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Could not write the kin file: {e.Message}");
            }
        }
    }

    /// <summary>Each world load brings a new routed-RPC table: register the kin message on it.</summary>
    [HarmonyPatch(typeof(Game), "Start")]
    internal static class GameStartKinPatch
    {
        private static void Postfix()
        {
            KinNet.RegisterRpc();
        }
    }
}
