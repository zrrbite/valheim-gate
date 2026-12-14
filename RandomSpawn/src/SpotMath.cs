using System;

namespace RandomSpawn
{
    /// <summary>
    /// A tiny deterministic generator. System.Random would do on one machine, but Shared mode needs
    /// every player's game to walk the SAME candidate list, so the algorithm is spelled out here.
    /// </summary>
    internal struct SplitMix64
    {
        private ulong _state;

        public SplitMix64(ulong seed)
        {
            _state = seed;
        }

        public ulong Next()
        {
            ulong z = (_state += 0x9E3779B97F4A7C15UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        /// <summary>Uniform in [0, 1).</summary>
        public double NextDouble()
        {
            return (Next() >> 11) * (1.0 / (1UL << 53));
        }
    }

    internal static class SpotMath
    {
        /// <summary>
        /// The seed for one character on one world. Personal mode passes the character's id, Shared
        /// mode passes 0, so every character on a world gets the same sequence.
        /// </summary>
        public static ulong Seed(long worldUid, long playerId)
        {
            var mix = new SplitMix64(unchecked((ulong)worldUid) ^ 0x52616E646F6D5370UL); // "RandomSp"
            ulong a = mix.Next();
            var mix2 = new SplitMix64(a ^ unchecked((ulong)playerId));
            return mix2.Next();
        }

        /// <summary>Salt for the scatter centre and ring angle, which every player's game derives alike.</summary>
        public const long ScatterSalt = 0x7363617474657221; // "scatter!"

        /// <summary>An offset uniformly distributed over a disc of the given radius.</summary>
        public static void SampleDisc(ref SplitMix64 rng, float radius, out float dx, out float dz)
        {
            double r = radius * Math.Sqrt(rng.NextDouble());
            double angle = rng.NextDouble() * 2.0 * Math.PI;
            dx = (float)(Math.Sin(angle) * r);
            dz = (float)(Math.Cos(angle) * r);
        }

        /// <summary>
        /// A point uniformly distributed over the ring between min and max distance from the
        /// world centre (uniform by AREA, so the outer part of the ring is not under-sampled).
        /// </summary>
        public static void SampleRing(ref SplitMix64 rng, float minDistance, float maxDistance, out float x, out float z)
        {
            double min2 = (double)minDistance * minDistance;
            double max2 = (double)maxDistance * maxDistance;
            double r = Math.Sqrt(min2 + rng.NextDouble() * (max2 - min2));
            double angle = rng.NextDouble() * 2.0 * Math.PI;
            x = (float)(Math.Sin(angle) * r);
            z = (float)(Math.Cos(angle) * r);
        }
    }
}
