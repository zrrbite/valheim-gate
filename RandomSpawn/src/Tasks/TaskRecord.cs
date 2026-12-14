using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RandomSpawn.Tasks
{
    /// <summary>
    /// One character's starter tasks on one world, kept in <c>Player.m_customData</c> (the game saves it with the
    /// character) under keys "RandomSpawn_tasks_&lt;worldUid&gt;_*":
    /// <list type="bullet">
    /// <item><c>_done</c>: task ids done, comma separated.</item>
    /// <item><c>_prog</c>: "id=12;id2=3", progress counted on this world so far, invariant culture.</item>
    /// <item><c>_hint</c>: "1" once the "press J" line was shown.</item>
    /// <item><c>_raven</c>: stable hashes of the raven texts already counted, until the raven task is done.</item>
    /// <item><c>_offer</c>: the boon ids offered and not yet chosen.</item>
    /// <item><c>_boon</c>: the boon chosen.</item>
    /// </list>
    /// Everything is ids and names, never a game enum's number. Readers are tolerant: junk is dropped, never thrown on.
    /// </summary>
    internal sealed class TaskRecord
    {
        public const string KeyPrefix = "RandomSpawn_tasks_";

        public readonly List<string> Done = new List<string>();
        public readonly Dictionary<string, float> Progress = new Dictionary<string, float>(StringComparer.Ordinal);
        public readonly HashSet<int> RavenHeard = new HashSet<int>();
        public readonly List<string> Offer = new List<string>();
        public bool HintShown;
        public string Boon;

        private readonly HashSet<string> _doneSet = new HashSet<string>(StringComparer.Ordinal);

        public bool IsDone(string id) => id != null && _doneSet.Contains(id);

        public void MarkDone(string id)
        {
            if (string.IsNullOrEmpty(id) || !_doneSet.Add(id)) return;
            Done.Add(id);
            Progress.Remove(id);
        }

        public float ProgressOf(string id) => id != null && Progress.TryGetValue(id, out float v) ? v : 0f;

        private static string Prefix(long worldUid) => KeyPrefix + worldUid.ToString(CultureInfo.InvariantCulture);

        public static TaskRecord Read(Dictionary<string, string> data, long worldUid)
        {
            var r = new TaskRecord();
            if (data == null) return r;
            string p = Prefix(worldUid);

            foreach (string id in Ids(Get(data, p + "_done"))) r.MarkDone(id);

            foreach (string part in (Get(data, p + "_prog") ?? "").Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string id = part.Substring(0, eq).Trim();
                if (!Clean(id) || r.IsDone(id)) continue;
                if (float.TryParse(part.Substring(eq + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) &&
                    !float.IsNaN(v) && !float.IsInfinity(v) && v > 0f)
                    r.Progress[id] = v;
            }

            r.HintShown = Get(data, p + "_hint") == "1";

            foreach (string h in Ids(Get(data, p + "_raven")))
                if (int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hash)) r.RavenHeard.Add(hash);

            r.Offer.AddRange(Ids(Get(data, p + "_offer")).Distinct());
            string boon = Get(data, p + "_boon");
            r.Boon = Clean(boon) ? boon : null;
            return r;
        }

        public void Write(Dictionary<string, string> data, long worldUid)
        {
            if (data == null) return;
            string p = Prefix(worldUid);

            Set(data, p + "_done", string.Join(",", Done.ToArray()));
            Set(data, p + "_prog", string.Join(";", Progress.Where(kv => Clean(kv.Key) && kv.Value > 0f)
                .Select(kv => kv.Key + "=" + kv.Value.ToString("R", CultureInfo.InvariantCulture)).ToArray()));
            Set(data, p + "_hint", HintShown ? "1" : null);
            Set(data, p + "_raven", string.Join(",", RavenHeard.Select(h => h.ToString(CultureInfo.InvariantCulture)).ToArray()));
            Set(data, p + "_offer", string.Join(",", Offer.Where(Clean).ToArray()));
            Set(data, p + "_boon", Clean(Boon) ? Boon : null);
        }

        private static string Get(Dictionary<string, string> data, string key) => data.TryGetValue(key, out string v) ? v : null;

        /// <summary>Writes a value, or removes the key for an empty one so the save stays small.</summary>
        private static void Set(Dictionary<string, string> data, string key, string value)
        {
            if (string.IsNullOrEmpty(value)) data.Remove(key);
            else data[key] = value;
        }

        private static IEnumerable<string> Ids(string raw) =>
            string.IsNullOrEmpty(raw) ? Enumerable.Empty<string>() : raw.Split(',').Select(s => s.Trim()).Where(Clean);

        private static bool Clean(string id) =>
            !string.IsNullOrEmpty(id) && id.IndexOfAny(new[] { ',', ';', '=', ' ' }) < 0;
    }
}
