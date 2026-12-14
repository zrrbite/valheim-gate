using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace RandomSpawn.Kin
{
    /// <summary>
    /// Kin: the players scattered on a world, who they are, where they were last seen, and the
    /// raven's hints toward them. Plugin.Awake calls Init once; the feature lives under src/Kin/.
    /// </summary>
    internal static class KinModule
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<int> GroupSize;
        internal static ConfigEntry<bool> Hints;
        internal static ConfigEntry<float> FirstHintMinutes;
        internal static ConfigEntry<float> HintMinutes;

        public static void Init(ConfigFile config, ManualLogSource log, GameObject host)
        {
            Enabled = config.Bind("Kin", "Enabled", true,
                "Kin are the characters RandomSpawn placed on a world. They share their positions with each other " +
                "(hidden from you, used for the raven's hints).");
            GroupSize = config.Bind("Kin", "GroupSize", 4, new ConfigDescription(
                "How many players the group is. Scatter mode cuts the ring into this many slots. Every player needs the same value.",
                new AcceptableValueRange<int>(2, 12)));
            Hints = config.Bind("Kin", "Hints", true,
                "Hugin brings a hint now and then: the direction of the nearest kinsman, sharper the longer you search.");
            FirstHintMinutes = config.Bind("Kin", "FirstHintMinutes", 3f, new ConfigDescription(
                "Minutes of searching before the first hint.", new AcceptableValueRange<float>(0f, 120f)));
            HintMinutes = config.Bind("Kin", "HintMinutes", 8f, new ConfigDescription(
                "Minutes between hints.", new AcceptableValueRange<float>(1f, 120f)));

            KinNet.Init();
            host.AddComponent<KinBehaviour>();
        }
    }
}
