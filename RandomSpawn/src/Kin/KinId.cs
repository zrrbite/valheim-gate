using System.Globalization;
using System.Text;

namespace RandomSpawn.Kin
{
    /// <summary>
    /// Who a kinsman is, across machines: the character's NAME, lower-cased, letters and digits only.
    /// A far-away player's character id cannot be read on another machine (their object is not
    /// loaded there), but every game hears their name in the player list and in kin messages.
    /// </summary>
    internal static class KinId
    {
        /// <summary>Global key prefix of a kinsman's line, "rs_kin_&lt;id&gt; &lt;slot&gt;".</summary>
        public const string KinKeyPrefix = "rs_kin_";

        public static string Of(string characterName)
        {
            var sb = new StringBuilder();
            foreach (char c in (characterName ?? "").ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                    sb.Append(c);
            }
            if (sb.Length > 0)
                return sb.ToString();

            // A name with nothing usable in it (all accents or symbols): a stable stand-in.
            uint h = 2166136261;
            foreach (char c in characterName ?? "")
                h = (h ^ c) * 16777619;
            return "p" + h.ToString("x8", CultureInfo.InvariantCulture);
        }

        /// <summary>"kjeld" -> "Kjeld", for a kinsman known only by their key.</summary>
        public static string Display(string id)
        {
            if (string.IsNullOrEmpty(id))
                return "?";
            return char.ToUpperInvariant(id[0]) + id.Substring(1);
        }

        public static string KinKey(string id, int slot)
        {
            return KinKeyPrefix + id + " " + slot.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Reads "rs_kin_&lt;id&gt; &lt;slot&gt;" as the game stores it (lower case, one space).</summary>
        public static bool TryParseKinKey(string line, out string id, out int slot)
        {
            id = null;
            slot = -1;
            if (line == null || !line.StartsWith(KinKeyPrefix))
                return false;

            string rest = line.Substring(KinKeyPrefix.Length);
            int space = rest.IndexOf(' ');
            id = space < 0 ? rest : rest.Substring(0, space);
            if (id.Length == 0)
                return false;
            if (space >= 0)
                int.TryParse(rest.Substring(space + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
            return true;
        }
    }
}
