using System;

namespace RandomSpawn.Kin
{
    /// <summary>
    /// The words of a raven hint. On Valheim's map north is +z and east is +x.
    /// </summary>
    internal static class Compass
    {
        private static readonly string[] Ways16 =
        {
            "north", "north-north-east", "north-east", "east-north-east",
            "east", "east-south-east", "south-east", "south-south-east",
            "south", "south-south-west", "south-west", "west-south-west",
            "west", "west-north-west", "north-west", "north-north-west",
        };

        /// <summary>The direction of (dx, dz) as one of 4, 8 or 16 compass names.</summary>
        public static string Direction(double dx, double dz, int ways)
        {
            double degrees = Math.Atan2(dx, dz) * 180.0 / Math.PI; // 0 = north, 90 = east
            if (degrees < 0)
                degrees += 360.0;

            int step = 16 / ways;                 // 4 -> 4, 8 -> 2, 16 -> 1
            double sector = 360.0 / ways;
            int index = (int)Math.Floor((degrees + sector / 2.0) / sector) % ways;
            return Ways16[index * step];
        }

        public static string DistanceBand(double metres)
        {
            if (metres < 250) return "close by";
            if (metres < 600) return "not far";
            if (metres < 1200) return "a fair walk";
            if (metres < 2500) return "far away";
            return "very far away";
        }

        /// <summary>
        /// The hint, sharper the longer you have searched: four directions at first, eight from 15
        /// minutes, a rough distance from 30, sixteen directions and the distance from 60.
        /// </summary>
        public static string Hint(string name, bool online, double dx, double dz, double searchMinutes)
        {
            double distance = Math.Sqrt(dx * dx + dz * dz);
            string where;
            if (searchMinutes < 15)
                where = $"somewhere to the {Direction(dx, dz, 4)}";
            else if (searchMinutes < 30)
                where = $"somewhere to the {Direction(dx, dz, 8)}";
            else if (searchMinutes < 60)
                where = $"{DistanceBand(distance)}, to the {Direction(dx, dz, 8)}";
            else
                where = $"about {Math.Max(100, Math.Round(distance / 100.0) * 100):0} m to the {Direction(dx, dz, 16)}";

            return online
                ? $"{name} is {where}."
                : $"{name} is not in this world now. They were last seen {where}.";
        }
    }
}
