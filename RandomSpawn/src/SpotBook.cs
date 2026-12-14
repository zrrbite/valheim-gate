using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace RandomSpawn
{
    /// <summary>
    /// Where each character was first placed on each world, kept in a small text file beside the
    /// plugin's config: one line per character and world, "playerId worldUid x z".
    ///
    /// Two jobs. It is how a death without a bed finds the character's spot again, and it is how
    /// the plugin tells "a world this character met through the mod" from "a world it knew before
    /// the mod was installed", which keeps vanilla behaviour on the latter.
    /// </summary>
    internal sealed class SpotBook
    {
        private readonly string _path;
        private readonly Dictionary<string, Spot> _spots = new Dictionary<string, Spot>();

        public struct Spot
        {
            public float X;
            public float Z;
        }

        public SpotBook(string path)
        {
            _path = path;
        }

        public int Count => _spots.Count;

        private static string Key(long playerId, long worldUid)
        {
            return playerId.ToString(CultureInfo.InvariantCulture) + ":" + worldUid.ToString(CultureInfo.InvariantCulture);
        }

        public bool TryGet(long playerId, long worldUid, out Spot spot)
        {
            return _spots.TryGetValue(Key(playerId, worldUid), out spot);
        }

        public void Set(long playerId, long worldUid, float x, float z)
        {
            _spots[Key(playerId, worldUid)] = new Spot { X = x, Z = z };
            Save();
        }

        /// <summary>Reads the file. A missing file is an empty book; a bad line is skipped.</summary>
        public void Load()
        {
            _spots.Clear();
            if (!File.Exists(_path))
                return;

            foreach (string raw in File.ReadAllLines(_path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 4)
                    continue;

                if (long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long playerId) &&
                    long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long worldUid) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    _spots[Key(playerId, worldUid)] = new Spot { X = x, Z = z };
                }
            }
        }

        private void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# RandomSpawn: where each character was first placed on each world.");
            sb.AppendLine("# playerId worldUid x z  (delete a line to let that character be placed afresh on a NEW visit;");
            sb.AppendLine("# a world the character has already played on keeps vanilla behaviour without a line)");
            foreach (KeyValuePair<string, Spot> entry in _spots)
            {
                string[] ids = entry.Key.Split(':');
                sb.Append(ids[0]).Append(' ').Append(ids[1]).Append(' ')
                  .Append(entry.Value.X.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(entry.Value.Z.ToString("R", CultureInfo.InvariantCulture)).AppendLine();
            }

            string dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // Write beside, then swap, so a crash mid-write cannot leave a half file.
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            if (File.Exists(_path))
                File.Delete(_path);
            File.Move(tmp, _path);
        }
    }
}
