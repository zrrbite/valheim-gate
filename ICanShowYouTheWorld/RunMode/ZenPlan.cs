using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>Whether a Zen write is a flag (present or absent) or a rate (a multiplier the game reads as a percentage).</summary>
    public enum ZenKeyKind { Flag, Rate }

    /// <summary>
    /// One world-key write a Zen toggle asks for. The key is a NAME, not a game enum: this file is
    /// compiled into the tests, which have no game assemblies, and the Unity side parses the name
    /// (and its self-check says so out loud when a game version no longer has one).
    /// </summary>
    public sealed class ZenWrite
    {
        public string Toggle;
        public string Key;
        public ZenKeyKind Kind;

        /// <summary>The multiplier for a rate (1 = the game's default). Unused for a flag.</summary>
        public float Multiplier;

        public override string ToString() =>
            Kind == ZenKeyKind.Flag ? $"{Key} (flag)" : $"{Key} x{Multiplier.ToString("0.##", CultureInfo.InvariantCulture)}";
    }

    /// <summary>One of Zen's switches, as the ZEN page lists it.</summary>
    public sealed class ZenToggle
    {
        public string Id;
        public string Label;
        public bool DefaultOn;
    }

    /// <summary>
    /// The numbers Zen's comfort toggles use, from the config. Plain values so the plan can be
    /// tested without one.
    /// </summary>
    public sealed class ZenNumbers
    {
        public float CarryWeight = 2f;
        public float Food = 0.5f;
        public float Stamina = 0.5f;
        public float MoveStamina = 0.5f;
        public float StaminaRegen = 1.5f;

        /// <summary>Plenty's ResourceRate: every drop multiplied (phase 2b).</summary>
        public float Resource = 2f;

        /// <summary>Keen tools' factor on the chop and pickaxe channels of what is held (phase 2b).</summary>
        public float ToolDamage = 2f;
    }

    /// <summary>
    /// What Zen does, as data (docs/superpowers/specs/2026-12-09-zen-mode-design.md, phase 1).
    /// </summary>
    /// <remarks>
    /// Everything here is decided without touching the game: which keys each toggle writes, the
    /// words the page shows, and whether Zen may switch on at all. The Unity side (Zen.cs) only
    /// carries these decisions out, which keeps the part that can be wrong in the part that is
    /// tested.
    /// </remarks>
    public static class ZenPlan
    {
        public const string Peace = "peace";
        public const string SoftDeath = "softdeath";
        public const string OpenPortals = "openportals";
        public const string LightPack = "lightpack";
        public const string UnwornTools = "unworntools";
        public const string LongMeals = "longmeals";
        public const string EasyBreath = "easybreath";
        public const string KindWeather = "kindweather";

        // Phase 2b (the owner: "When we harvest stuff, wood etc, lets get 2 for every drop. More dmg on tools.").
        public const string Plenty = "plenty";
        public const string KeenTools = "keentools";

        /// <summary>The ten toggles, in the order the page lists them. All on by default.</summary>
        public static readonly IReadOnlyList<ZenToggle> Toggles = new List<ZenToggle>
        {
            new ZenToggle { Id = Peace,       Label = "Peace",        DefaultOn = true },
            new ZenToggle { Id = SoftDeath,   Label = "Soft death",   DefaultOn = true },
            new ZenToggle { Id = OpenPortals, Label = "Open portals", DefaultOn = true },
            new ZenToggle { Id = LightPack,   Label = "Light pack",   DefaultOn = true },
            new ZenToggle { Id = UnwornTools, Label = "Unworn tools", DefaultOn = true },
            new ZenToggle { Id = LongMeals,   Label = "Long meals",   DefaultOn = true },
            new ZenToggle { Id = EasyBreath,  Label = "Easy breath",  DefaultOn = true },
            new ZenToggle { Id = KindWeather, Label = "Kind weather", DefaultOn = true },
            new ZenToggle { Id = Plenty,      Label = "Plenty",       DefaultOn = true },
            new ZenToggle { Id = KeenTools,   Label = "Keen tools",   DefaultOn = true },
        };

        /// <summary>
        /// Peace's EventRate: raids so far apart they never come, rather than 0. EventRate is an
        /// interval multiplier, not a frequency (RandEventSystem.UpdateRandomEvent, read in 1.0.32):
        /// a raid is rolled every <c>interval x rate</c> with chance <c>chance / rate</c>, so a high
        /// rate is FEWER raids. 0 stops the raid roll (it is guarded by <c>rate &gt; 0</c>) but not the
        /// "standalone" event loop beside it, which is unguarded: at 0 its interval is 0 and its
        /// chance divides by zero, so any standalone event would fire the moment its keys allowed.
        /// At 1000 a raid is rolled about once in 750 hours of play, at a thousandth of the chance.
        /// </summary>
        public const float PeaceEventRate = 1000f;

        /// <summary>True for an id this version knows.</summary>
        public static bool IsToggle(string id) => id != null && Toggles.Any(t => t.Id == id);

        /// <summary>
        /// The one line the page shows under a toggle. Built from the numbers rather than written
        /// out, because they come from the config: "carry twice as much" beside a config that says
        /// three would be a help line gone stale, which this codebase has shipped before.
        /// </summary>
        public static string Describe(string id, ZenNumbers n)
        {
            n = n ?? new ZenNumbers();
            switch (id)
            {
                case Peace:
                    return "Creatures don't start fights (they still answer one), and no raids come.";
                case SoftDeath:
                    return "Keep your whole inventory and every skill when you die.";
                case OpenPortals:
                    return "Ore and metal go through portals.";
                case LightPack:
                    return $"Carry {Times(n.CarryWeight)} as much.";
                case UnwornTools:
                    return "Tools, weapons and armour never wear.";
                case LongMeals:
                    return n.Food > 0f
                        ? $"Food lasts {Times(1f / n.Food)} as long."
                        : "Food never runs out.";
                case EasyBreath:
                    return n.StaminaRegen > 1f
                        ? $"Stamina costs {Fraction(n.Stamina)}, and comes back faster."
                        : $"Stamina costs {Fraction(n.Stamina)}.";
                case KindWeather:
                    return "No cold or freezing, dry off under a roof, no deep snow.";
                case Plenty:
                    return AtLeastOne(n.Resource) > 1f
                        ? $"Trees, stone, ore and creatures give {Times(AtLeastOne(n.Resource))} as much."
                        : "Trees, stone, ore and creatures give what they always have.";
                case KeenTools:
                    return ToolFactor(true, n) > 1f
                        ? $"Axes and pickaxes hit trees and rock {Times(ToolFactor(true, n))} as hard."
                        : "Axes and pickaxes hit as they always have.";
                default:
                    return "";
            }
        }

        /// <summary>
        /// The key writes for a set of enabled toggles, in the toggles' own order. Ids this version
        /// does not know are ignored, so a state file from a later build cannot ask for a key nobody
        /// planned.
        /// </summary>
        public static List<ZenWrite> Writes(IEnumerable<string> enabled, ZenNumbers numbers)
        {
            var on = new HashSet<string>(enabled ?? Enumerable.Empty<string>());
            var writes = new List<ZenWrite>();
            foreach (var t in Toggles)
            {
                if (on.Contains(t.Id)) writes.AddRange(WritesFor(t.Id, numbers));
            }
            return writes;
        }

        /// <summary>
        /// One toggle's writes. Kind weather's frost and Wet are player-side and not here, and Keen tools
        /// writes no world key at all: its factor is the player's weapons' (<see cref="ToolFactor"/>).
        /// </summary>
        public static List<ZenWrite> WritesFor(string id, ZenNumbers numbers)
        {
            var n = numbers ?? new ZenNumbers();
            var w = new List<ZenWrite>();
            switch (id)
            {
                case Peace:
                    w.Add(Flag(id, "PassiveMobs"));
                    w.Add(Rate(id, "EventRate", PeaceEventRate));
                    break;
                case SoftDeath:
                    w.Add(Flag(id, "DeathKeepInventory"));
                    w.Add(Rate(id, "SkillReductionRate", 0f));
                    break;
                case OpenPortals:
                    w.Add(Flag(id, "TeleportAll"));
                    break;
                case LightPack:
                    w.Add(Rate(id, "CarryWeightRate", n.CarryWeight));
                    break;
                case UnwornTools:
                    w.Add(Rate(id, "DurabilityRate", 0f));
                    break;
                case LongMeals:
                    w.Add(Rate(id, "FoodRate", n.Food));
                    break;
                case EasyBreath:
                    w.Add(Rate(id, "StaminaRate", n.Stamina));
                    w.Add(Rate(id, "MoveStaminaRate", n.MoveStamina));
                    w.Add(Rate(id, "StaminaRegenRate", n.StaminaRegen));
                    break;
                case KindWeather:
                    w.Add(Flag(id, "NoHeavySnow"));
                    break;
                case Plenty:
                    // Never below 1: at 0 the game's drop tables roll nothing at all (DropTable.GetDropList).
                    w.Add(Rate(id, "ResourceRate", AtLeastOne(n.Resource)));
                    break;
            }
            return w;
        }

        /// <summary>
        /// Keen tools' factor on the chop and pickaxe channels: the configured number while the toggle is
        /// on, 1 while it is off. Never below 1, because the toggle promises MORE damage, and NaN reads as
        /// 1. The x2.5 ceiling on the product with the weapon boons is WayRules.ToolProduct's.
        /// </summary>
        public static float ToolFactor(bool on, ZenNumbers numbers)
        {
            if (!on) return 1f;
            return AtLeastOne((numbers ?? new ZenNumbers()).ToolDamage);
        }

        /// <summary>A factor that promises MORE: below 1, or NaN, it is 1.</summary>
        private static float AtLeastOne(float f) => f >= 1f ? f : 1f;

        /// <summary>Every key name any toggle can write, once each: what the self-check resolves.</summary>
        public static List<string> AllKeyNames()
        {
            var names = new List<string>();
            foreach (var t in Toggles)
            {
                foreach (var w in WritesFor(t.Id, null))
                {
                    if (!names.Contains(w.Key)) names.Add(w.Key);
                }
            }
            return names;
        }

        /// <summary>
        /// The toggles as a state file left them: every known toggle, at its saved value when the
        /// file has one and at its default when it does not (a file from before the toggle existed).
        /// Short or mismatched lists are read as far as they agree.
        /// </summary>
        public static Dictionary<string, bool> ReadToggles(IList<string> ids, IList<bool> states)
        {
            var result = Toggles.ToDictionary(t => t.Id, t => t.DefaultOn);
            if (ids == null || states == null) return result;

            int n = Math.Min(ids.Count, states.Count);
            for (int i = 0; i < n; i++)
            {
                if (ids[i] != null && result.ContainsKey(ids[i])) result[ids[i]] = states[i];
            }
            return result;
        }

        /// <summary>
        /// Whether Zen may switch on here: null when it may, otherwise the reason, in words for the
        /// ZEN page.
        /// </summary>
        /// <remarks>
        /// Zen and the saga write the same world keys, and two holders of one value corrupt each
        /// other: whichever restores second puts back a number the other wrote. So they never share
        /// a world. A saved run whose world is unknown (a save from before runs recorded one) counts
        /// as this world's, because the run resumes such a save on any world.
        /// </remarks>
        /// <param name="worldId">This world's identity; null when no world is loaded.</param>
        /// <param name="runLive">True while a run is live (or still owes this world its restore).</param>
        /// <param name="savedRuns">(character, worldId) for every saved run on disk.</param>
        public static string Blocker(string worldId, bool runLive, IEnumerable<KeyValuePair<string, string>> savedRuns)
        {
            if (string.IsNullOrEmpty(worldId)) return "Zen needs a world. Load one first.";

            if (runLive) return "A saga is running on this world. Zen and the saga never share a world.";

            var whose = new List<string>();
            foreach (var run in savedRuns ?? Enumerable.Empty<KeyValuePair<string, string>>())
            {
                if (!string.IsNullOrEmpty(run.Value) && run.Value != worldId) continue;
                string name = string.IsNullOrEmpty(run.Key) ? "A character" : run.Key;
                if (!whose.Contains(name)) whose.Add(name);
            }

            if (whose.Count == 0) return null;

            string names = JoinNames(whose);
            string verb = whose.Count == 1 ? "has" : "have";
            return $"{names} {verb} a saga on this world. Zen and the saga never share a world: " +
                   "finish or discard it first.";
        }

        /// <summary>
        /// The character a run save file belongs to, from its file name, or null when the file is
        /// not a live run save: a failed-resume copy (<c>.failed-&lt;time&gt;.json</c>) or a quarantined
        /// <c>.corrupt</c> one. The name is RunStorage's sanitised one, which is what is on disk.
        /// </summary>
        public static string RunSaveCharacter(string fileName)
        {
            const string prefix = "ICSYTW_run_";
            const string suffix = ".json";

            if (string.IsNullOrEmpty(fileName)) return null;
            if (!fileName.StartsWith(prefix, StringComparison.Ordinal)) return null;
            if (!fileName.EndsWith(suffix, StringComparison.Ordinal)) return null;
            if (fileName.IndexOf(".failed-", StringComparison.Ordinal) >= 0) return null;

            string name = fileName.Substring(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
            return name.Length == 0 ? null : name;
        }

        /// <summary>The world id as a safe file name part: letters and digits kept, everything else '_'.</summary>
        public static string FileStem(string worldId)
        {
            if (string.IsNullOrEmpty(worldId)) return "_";

            var sb = new StringBuilder(worldId.Length);
            foreach (char c in worldId)
            {
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                sb.Append(ok ? c : '_');
            }
            return sb.ToString();
        }

        /// <summary>The Zen state file's name for a world.</summary>
        public static string FileName(string worldId) => "ICSYTW_zen_" + FileStem(worldId) + ".json";

        // --- Helpers ---

        private static ZenWrite Flag(string toggle, string key) =>
            new ZenWrite { Toggle = toggle, Key = key, Kind = ZenKeyKind.Flag, Multiplier = 1f };

        private static ZenWrite Rate(string toggle, string key, float multiplier) =>
            new ZenWrite { Toggle = toggle, Key = key, Kind = ZenKeyKind.Rate, Multiplier = Math.Max(0f, multiplier) };

        /// <summary>"twice", "three times", "1.5 times".</summary>
        internal static string Times(float factor)
        {
            if (Math.Abs(factor - 2f) < 0.001f) return "twice";
            if (Math.Abs(factor - 3f) < 0.001f) return "three times";
            return factor.ToString("0.##", CultureInfo.InvariantCulture) + " times";
        }

        /// <summary>"half", "a quarter", "75%".</summary>
        internal static string Fraction(float factor)
        {
            if (Math.Abs(factor - 0.5f) < 0.001f) return "half";
            if (Math.Abs(factor - 0.25f) < 0.001f) return "a quarter";
            if (factor <= 0f) return "nothing";
            return (factor * 100f).ToString("0", CultureInfo.InvariantCulture) + "%";
        }

        private static string JoinNames(List<string> names)
        {
            if (names.Count == 1) return names[0];
            return string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];
        }
    }
}
