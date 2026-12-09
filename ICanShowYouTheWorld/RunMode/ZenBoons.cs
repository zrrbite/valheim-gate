using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>One skill Zen has lent: the level it had before, and the level it was raised to. Keyed by NAME.</summary>
    public sealed class ZenSkillLoan
    {
        public string Skill;
        public float Original;
        public float Level;
    }

    /// <summary>One held boon as the character's record carries it: its id and its charges (Waystone's).</summary>
    public struct ZenHeldEntry
    {
        public string Id;
        public int Charges;

        public ZenHeldEntry(string id, int charges)
        {
            Id = id;
            Charges = charges;
        }
    }

    /// <summary>
    /// Zen's powers as data (docs/superpowers/specs/2026-12-09-zen-mode-design.md, "Phase 2b" and "2b in detail"):
    /// which of the saga's boons Zen deals, and the character's record of what it holds, in plain strings.
    /// </summary>
    /// <remarks>
    /// The record lives in <c>Player.m_customData</c> under <c>ICSYTW_zen_*</c>, beside the journal's keys, and the
    /// game saves it with the character. Every reader here is tolerant: a value from a later build, or one edited by
    /// hand, is read as far as it makes sense and the rest is dropped, never thrown on. Skills are stored by NAME:
    /// Valheim inserted values into the middle of an enum once (GlobalKeys, 1.0.32), and a number written under one
    /// game version would name a different skill under the next.
    /// </remarks>
    public static class ZenBoons
    {
        /// <summary>The starting summon (Packbrother): granted once, never dealt (it is a way's boon in the saga).</summary>
        public const string Packbrother = "brother";

        /// <summary>
        /// The boons a Zen quest may deal, the spec's list. Each grants a stat, a skill or an ability: the owner's
        /// rule is that materials are farmed by hand in Zen.
        /// </summary>
        public static readonly IReadOnlyList<string> Dealt = new[]
        {
            "fleet", "sharp", "mule", "hearty", "tireless",
            "woodsman", "miner", "wayfarer", "steady",
            "irongut", "coldblood", "fireblood", "thickskin", "hardshell",
            "bloodthirst", "relentless", "glasscannon", "reckless",
            "wind", "ember", "way", "mend", "farsight",
        };

        /// <summary>
        /// General boons deliberately left out. Windfall hands out items; Stoker, Slow Burn, Forge-fed and Kindling
        /// only mean something with heat or a run's completions; Quick Study and Bountiful ride world rates, which Zen's
        /// toggles restore and rewrite from the pristine world on every change, so they would need re-applying after
        /// each (deferred). Stuffed is out because Zen's Long meals already slows food: Stuffed hands back 0.75 s of food
        /// time per second, food burns at 0.5 per second under Long meals, so together a meal would never end. Every way
        /// boon is out too: their keys collide on the rungs.
        /// </summary>
        public static readonly IReadOnlyList<string> Excluded = new[]
        {
            "windfall", "stoker", "slowburn", "forgefed", "kindling", "study", "bounty", "stuffed",
        };

        // --- The character's record ---

        public const string HeldKey = "ICSYTW_zen_held";
        public const string OffersKey = "ICSYTW_zen_offers";
        public const string LoansKey = "ICSYTW_zen_loans";
        public const string KitKey = "ICSYTW_zen_kit";
        public const string ShipKey = "ICSYTW_zen_ship";

        /// <summary>No record keeps more offers waiting than this; a larger number is junk.</summary>
        public const int MaxOffersWaiting = 99;

        /// <summary>
        /// Zen's pool, in the source pool's order: the dealt boons and Packbrother. Packbrother keeps its way (its
        /// ClassId), so <see cref="BoonEngine.CreateOffer"/> never deals it and only Grant reaches it.
        /// </summary>
        public static List<BoonDefinition> Pool(IEnumerable<BoonDefinition> all)
        {
            var wanted = new HashSet<string>(Dealt) { Packbrother };
            var seen = new HashSet<string>();
            var pool = new List<BoonDefinition>();
            foreach (var d in all ?? Enumerable.Empty<BoonDefinition>())
            {
                if (d == null || d.Id == null || !wanted.Contains(d.Id) || !seen.Add(d.Id)) continue;
                pool.Add(d);
            }
            return pool;
        }

        /// <summary>The dealt ids the source pool has no definition for: a rename in the saga's pool, for the self-check.</summary>
        public static List<string> MissingFrom(IEnumerable<BoonDefinition> all)
        {
            var have = new HashSet<string>((all ?? Enumerable.Empty<BoonDefinition>()).Where(d => d?.Id != null).Select(d => d.Id));
            return Dealt.Concat(new[] { Packbrother }).Where(id => !have.Contains(id)).ToList();
        }

        // --- Held: "fleet,way:2,brother" ---

        /// <summary>The held list: ids, comma-separated, with ":n" for charges above zero. Junk ids are left out.</summary>
        public static string FormatHeld(IEnumerable<ZenHeldEntry> held)
        {
            var parts = new List<string>();
            var seen = new HashSet<string>();
            foreach (var h in held ?? Enumerable.Empty<ZenHeldEntry>())
            {
                if (!IsCleanId(h.Id) || !seen.Add(h.Id)) continue;
                parts.Add(h.Charges > 0 ? h.Id + ":" + h.Charges.ToString(CultureInfo.InvariantCulture) : h.Id);
            }
            return string.Join(",", parts.ToArray());
        }

        /// <summary>
        /// The held list back. Blanks and malformed entries are dropped, a duplicate keeps its first, and charges that
        /// do not read as a non-negative whole number are 0. Ids this build does not know are KEPT: the caller decides,
        /// and a record from a later build should survive a session in this one.
        /// </summary>
        public static List<ZenHeldEntry> ParseHeld(string raw)
        {
            var held = new List<ZenHeldEntry>();
            if (string.IsNullOrEmpty(raw)) return held;

            var seen = new HashSet<string>();
            foreach (var part in raw.Split(','))
            {
                string entry = part.Trim();
                if (entry.Length == 0) continue;

                string id = entry;
                int charges = 0;
                int colon = entry.IndexOf(':');
                if (colon >= 0)
                {
                    id = entry.Substring(0, colon).Trim();
                    if (!int.TryParse(entry.Substring(colon + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out charges) ||
                        charges < 0)
                        charges = 0;
                }

                if (!IsCleanId(id) || !seen.Add(id)) continue;
                held.Add(new ZenHeldEntry(id, charges));
            }
            return held;
        }

        // --- Offers waiting: a count ---

        public static string FormatCount(int count) =>
            count <= 0 ? string.Empty : Math.Min(count, MaxOffersWaiting).ToString(CultureInfo.InvariantCulture);

        /// <summary>A stored count, or 0 when it is missing, junk or negative; capped at <see cref="MaxOffersWaiting"/>.</summary>
        public static int ParseCount(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 0;
            if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < 0) return 0;
            return Math.Min(n, MaxOffersWaiting);
        }

        // --- The starting kit: a flag ---

        public const string FlagSet = "1";

        public static bool ParseFlag(string raw) =>
            raw != null && (raw.Trim() == FlagSet || string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase));

        // --- Skill loans: "WoodCutting:10:60,Pickaxes:3.5:50" ---

        /// <summary>The loans, skill NAME first, then the original and the level lent to. Junk is left out.</summary>
        public static string FormatLoans(IEnumerable<ZenSkillLoan> loans)
        {
            var parts = new List<string>();
            var seen = new HashSet<string>();
            foreach (var l in loans ?? Enumerable.Empty<ZenSkillLoan>())
            {
                if (l == null || !IsCleanId(l.Skill) || !ValidLoan(l.Original, l.Level) || !seen.Add(l.Skill)) continue;
                parts.Add(l.Skill + ":" + Number(l.Original) + ":" + Number(l.Level));
            }
            return string.Join(",", parts.ToArray());
        }

        /// <summary>
        /// The loans back. An entry needs a name and two finite, non-negative numbers with the level above the original
        /// (anything else lent nothing); a duplicate keeps its first. Names are not checked against the game here.
        /// </summary>
        public static List<ZenSkillLoan> ParseLoans(string raw)
        {
            var loans = new List<ZenSkillLoan>();
            if (string.IsNullOrEmpty(raw)) return loans;

            var seen = new HashSet<string>();
            foreach (var part in raw.Split(','))
            {
                var bits = part.Split(':');
                if (bits.Length != 3) continue;

                string name = bits[0].Trim();
                if (!IsCleanId(name)) continue;
                if (!TryNumber(bits[1], out float original) || !TryNumber(bits[2], out float level)) continue;
                if (!ValidLoan(original, level) || !seen.Add(name)) continue;

                loans.Add(new ZenSkillLoan { Skill = name, Original = original, Level = level });
            }
            return loans;
        }

        // --- Ship fittings: "Sail:1,Hull:2,WindHorn:1" (part B) ---

        /// <summary>What the character has fitted, by fitting NAME and tier; tiers of 0 are left out.</summary>
        public static string FormatFittings(ShipFittingState state)
        {
            if (state == null) return string.Empty;
            var parts = new List<string>();
            foreach (FittingKind kind in Enum.GetValues(typeof(FittingKind)))
            {
                int tier = ShipFittings.Tier(state, kind);
                if (tier > 0) parts.Add(kind + ":" + tier.ToString(CultureInfo.InvariantCulture));
            }
            return string.Join(",", parts.ToArray());
        }

        /// <summary>
        /// The fittings back: names read without regard to case, tiers clamped to each fitting's top, and anything
        /// unreadable or unknown left out (a bare fitting, never a throw). A missing record is a bare ship.
        /// </summary>
        public static ShipFittingState ParseFittings(string raw)
        {
            var state = new ShipFittingState();
            if (string.IsNullOrEmpty(raw)) return state;

            var seen = new HashSet<FittingKind>();
            foreach (var part in raw.Split(','))
            {
                var bits = part.Split(':');
                if (bits.Length != 2) continue;

                string name = bits[0].Trim();
                if (name.Length == 0 || char.IsDigit(name[0])) continue;   // a bare number is not a name
                if (!Enum.TryParse(name, true, out FittingKind kind) || !Enum.IsDefined(typeof(FittingKind), kind)) continue;
                if (!int.TryParse(bits[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tier) || tier <= 0) continue;
                if (!seen.Add(kind)) continue;

                tier = Math.Min(tier, ShipFittings.MaxTier(kind));
                switch (kind)
                {
                    case FittingKind.Sail: state.Sail = tier; break;
                    case FittingKind.Hull: state.Hull = tier; break;
                    case FittingKind.WindHorn: state.WindHorn = tier; break;
                    case FittingKind.Ward: state.Ward = tier; break;
                    case FittingKind.FireTar: state.FireTar = tier; break;
                }
            }
            return state;
        }

        // --- Helpers ---

        /// <summary>An id or a name the record can carry: non-empty, no separators, no spaces.</summary>
        private static bool IsCleanId(string id) =>
            !string.IsNullOrEmpty(id) && id.IndexOf(',') < 0 && id.IndexOf(':') < 0 && id.Trim().Length == id.Length &&
            id.IndexOf(' ') < 0;

        private static bool ValidLoan(float original, float level) =>
            IsFinite(original) && IsFinite(level) && original >= 0f && level > original;

        private static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static string Number(float f) => f.ToString("R", CultureInfo.InvariantCulture);

        private static bool TryNumber(string raw, out float value)
        {
            value = 0f;
            return raw != null &&
                   float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                   IsFinite(value);
        }
    }

    /// <summary>
    /// Zen's skill loans: the saga's rule (RunService.LoanSkill, ReapplyLoanedSkills, RestoreLoanedSkills), by skill
    /// NAME and without the game, so the arithmetic is tested.
    /// </summary>
    /// <remarks>
    /// A loan is taken at most once per skill and only ever raises: a skill already at or above the grant is not lent
    /// (giving it back would confiscate what the player earned). Giving back takes off the loan's own delta from the
    /// CURRENT level, never below the original, so levels earned on top of a loan are kept. Zen keeps a ledger of its
    /// own, separate from the run's: two writers on one value corrupt each other.
    /// </remarks>
    public sealed class ZenSkillLedger
    {
        private readonly Dictionary<string, ZenSkillLoan> _loans = new Dictionary<string, ZenSkillLoan>(StringComparer.Ordinal);

        public int Count => _loans.Count;

        /// <summary>The loans, in no particular order.</summary>
        public IEnumerable<ZenSkillLoan> Entries => _loans.Values;

        public bool Has(string skill) => skill != null && _loans.ContainsKey(skill);

        public void Clear() => _loans.Clear();

        /// <summary>Replaces the ledger with a record's loans (copies, so the caller's list is not shared).</summary>
        public void Load(IEnumerable<ZenSkillLoan> loans)
        {
            _loans.Clear();
            foreach (var l in loans ?? Enumerable.Empty<ZenSkillLoan>())
            {
                if (l?.Skill == null || _loans.ContainsKey(l.Skill)) continue;
                _loans[l.Skill] = new ZenSkillLoan { Skill = l.Skill, Original = l.Original, Level = l.Level };
            }
        }

        /// <summary>
        /// Lends <paramref name="level"/> in a skill now at <paramref name="current"/>. True when the ledger changed;
        /// <paramref name="write"/> is the level to give the skill, or null to leave it.
        /// </summary>
        public bool Lend(string skill, float current, float level, out float? write)
        {
            write = null;
            if (string.IsNullOrEmpty(skill)) return false;

            if (!_loans.TryGetValue(skill, out var loan))
            {
                if (current >= level) return false;
                loan = new ZenSkillLoan { Skill = skill, Original = current, Level = 0f };
            }

            if (level <= loan.Level) return false;

            loan.Level = level;
            _loans[skill] = loan;
            if (current < level) write = level;
            return true;
        }

        /// <summary>After a death took levels: the level to raise the skill back to, or null when it stands at or above the loan.</summary>
        public float? Reapply(string skill, float current) =>
            skill != null && _loans.TryGetValue(skill, out var loan) && current < loan.Level ? loan.Level : (float?)null;

        /// <summary>What a skill is worth once a loan is given back: its delta taken off, never below the original.</summary>
        public static float GiveBack(ZenSkillLoan loan, float current)
        {
            if (loan == null) return current;
            float lent = loan.Level - loan.Original;
            return Math.Max(loan.Original, current - lent);
        }
    }
}
