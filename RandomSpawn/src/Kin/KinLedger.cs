using System.Collections.Generic;

namespace RandomSpawn.Kin
{
    /// <summary>
    /// The world's record of its kin, in global keys: any game may set one, the server keeps them
    /// in the world save, and every game receives them on joining and whenever one changes. Only
    /// values that rarely change belong here: the game copies every distinct key text into each
    /// character's save statistics (ZoneSystem.GlobalKeyAdd).
    /// </summary>
    internal static class KinLedger
    {
        /// <summary>Every kinsman of this world: id to scatter slot (-1 for none).</summary>
        public static Dictionary<string, int> All()
        {
            var kin = new Dictionary<string, int>();
            if (ZoneSystem.instance == null)
                return kin;

            foreach (string line in ZoneSystem.instance.GetGlobalKeys())
            {
                if (KinId.TryParseKinKey(line, out string id, out int slot))
                    kin[id] = slot;
            }
            return kin;
        }

        public static bool IsKin(string id)
        {
            return All().ContainsKey(id);
        }

        /// <summary>Records a kinsman with no scatter slot, unless already recorded.</summary>
        public static void Register(string id)
        {
            if (ZoneSystem.instance == null || IsKin(id))
                return;
            ZoneSystem.instance.SetGlobalKey(KinId.KinKey(id, -1));
        }

        /// <summary>
        /// The character's scatter slot: the one it already holds, else the lowest free one below
        /// groupSize, claimed at once. -1 when all are taken.
        /// </summary>
        public static int ClaimSlot(string id, int groupSize)
        {
            Dictionary<string, int> kin = All();
            if (kin.TryGetValue(id, out int held) && held >= 0)
                return held;

            var taken = new HashSet<int>(kin.Values);
            for (int slot = 0; slot < groupSize; slot++)
            {
                if (!taken.Contains(slot))
                {
                    ZoneSystem.instance.SetGlobalKey(KinId.KinKey(id, slot));
                    return slot;
                }
            }
            return -1;
        }
    }
}
