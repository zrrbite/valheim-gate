using System;
using System.Linq;
using ICanShowYouTheWorld.RunMode;

static class ZenHearthTests
{
    const float D = ZenHearth.DefaultDamagePerRank, A = ZenHearth.DefaultArmorPerRank, H = ZenHearth.DefaultHealthPerRank;

    public static void Run()
    {
        IdentityTests();
        ValueTests();
        CapTests();
        BadRateTests();
        TextTests();
    }

    static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f;

    static void IdentityTests()
    {
        var zero = ZenHearth.Compute(0, D, A, H);
        Check.That(zero.Rank == 0 && zero.DamageMultiplier == 1f && zero.ArmorMultiplier == 0f && zero.HealthBonus == 0f,
            "hearth: rank 0 is the identity (x1 damage, +0 armour fraction, +0 health)");
        Check.That(zero.IsIdentity, "hearth: and says so");

        var negative = ZenHearth.Compute(-5, D, A, H);
        Check.That(negative.Rank == 0 && negative.IsIdentity, "hearth: a negative rank reads as 0");

        var noRates = ZenHearth.Compute(24, 0f, 0f, 0f);
        Check.That(noRates.Rank == 24 && noRates.IsIdentity, "hearth: every rate 0 is the identity at any rank");
        Check.That(!ZenHearth.Compute(1, D, A, H).IsIdentity, "hearth: rank 1 is not");
    }

    static void ValueTests()
    {
        var v = ZenHearth.Compute(24, D, A, H);
        Check.That(v.Rank == 24 && Near(v.DamageMultiplier, 1.48f) && Near(v.ArmorMultiplier, 0.36f) && Near(v.HealthBonus, 24f),
            "hearth: rank 24 at the defaults is x1.48 damage, +0.36 armour (the added fraction), +24 health");

        var one = ZenHearth.Compute(1, 0.1f, 0.2f, 3f);
        Check.That(Near(one.DamageMultiplier, 1.1f) && Near(one.ArmorMultiplier, 0.2f) && Near(one.HealthBonus, 3f),
            "hearth: each rate is per rank, read from the config");
    }

    static void CapTests()
    {
        var max = ZenHearth.Compute(ZenHearth.MaxRank, D, A, H);
        var past = ZenHearth.Compute(ZenHearth.MaxRank + 40, D, A, H);
        Check.That(ZenHearth.MaxRank == 80, "hearth: the cap is 80 ranks");
        Check.That(past.Rank == ZenHearth.MaxRank && past.DamageMultiplier == max.DamageMultiplier &&
                   past.ArmorMultiplier == max.ArmorMultiplier && past.HealthBonus == max.HealthBonus,
            "hearth: past the cap, nothing more is given");
        Check.That(Near(max.DamageMultiplier, 2.6f) && Near(max.ArmorMultiplier, 1.2f) && Near(max.HealthBonus, 80f),
            "hearth: at the cap, the defaults give x2.6 damage, +120% armour, +80 health");
        Check.That(ZenHearth.Compute(int.MaxValue, D, A, H).Rank == ZenHearth.MaxRank, "hearth: even at int.MaxValue");
        Check.That(ZenHearth.Name(ZenHearth.MaxRank + 3) == "Hearth-strong 80", "hearth: the name says the rank given, not the count");

        int homes = ZenJournal.Quests.Count(q => q.Home);
        Check.That(homes > 0 && homes <= ZenHearth.MaxRank,
            $"hearth: this build's {homes} homestead quests all count before the cap");
    }

    static void BadRateTests()
    {
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.02f })
        {
            var v = ZenHearth.Compute(24, bad, bad, bad);
            Check.That(v.IsIdentity, "hearth: a rate of " + bad.ToString(System.Globalization.CultureInfo.InvariantCulture) + " counts as 0");
        }

        var mixed = ZenHearth.Compute(10, float.NaN, A, -1f);
        Check.That(mixed.DamageMultiplier == 1f && Near(mixed.ArmorMultiplier, 0.15f) && mixed.HealthBonus == 0f,
            "hearth: each rate is sanitised on its own");

        var huge = ZenHearth.Compute(80, float.MaxValue, float.MaxValue, float.MaxValue);
        Check.That(!float.IsInfinity(huge.DamageMultiplier) && !float.IsNaN(huge.DamageMultiplier) &&
                   !float.IsInfinity(huge.ArmorMultiplier) && !float.IsInfinity(huge.HealthBonus),
            "hearth: a rate that overflows never hands the game an infinity");
    }

    static void TextTests()
    {
        Check.That(ZenHearth.Describe(24, D, A, H) == "Hearth-strong 24: +48% damage, +36% armour, +24 health",
            "hearth: the description at rank 24");
        Check.That(ZenHearth.Describe(0, D, A, H) == "Hearth-strong 0: +0% damage, +0% armour, +0 health",
            "hearth: rank 0 still says what grows");
        Check.That(ZenHearth.RankLine(25) == "Hearth-strong 25.", "hearth: the rank line");

        // 3 x 0.015f x 100 is 4.4999999 in floating point; it must read as 4.5 rounded away from zero.
        Check.That(ZenHearth.Effects(3, D, A, H) == "+6% damage, +5% armour, +3 health",
            "hearth: a half percent rounds up, and the float's hair under it does not round it down");
        Check.That(ZenHearth.Effects(25, D, A, H) == "+50% damage, +38% armour, +25 health",
            "hearth: 37.5% reads 38%");
        Check.That(ZenHearth.Effects(1, 0.025f, 0.005f, 0.25f) == "+3% damage, +1% armour, +0.3 health",
            "hearth: 2.5 reads 3 and 0.5 reads 1 (half away from zero, not to even); health to one place");
        Check.That(ZenHearth.Effects(3, 0.02f, 0f, 0.5f) == "+6% damage, +1.5 health",
            "hearth: a part whose rate is 0 is left out");
        Check.That(ZenHearth.Describe(7, 0f, 0f, 0f) == "Hearth-strong 7", "hearth: with every rate 0, the name alone");
        Check.That(ZenHearth.Describe(7, float.NaN, -1f, float.PositiveInfinity) == "Hearth-strong 7",
            "hearth: bad rates are left out of the text as they are out of the effect");
        Check.That(ZenHearth.Describe(200, D, A, H) == "Hearth-strong 80: +160% damage, +120% armour, +80 health",
            "hearth: the text is capped with the effect");

        string tip = ZenHearth.Tooltip(24, D, A, H);
        Check.That(tip.EndsWith("\n+48% damage, +24 health") && !tip.Contains("armour"),
            "hearth: the tooltip leaves armour to the game's own line");
    }
}
