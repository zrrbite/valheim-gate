using System.Collections.Generic;
using UnityEngine;

namespace RandomSpawn
{
    using Kin; // inside the namespace: the game has a class named RandomSpawn too

    /// <summary>
    /// Finds where a character should appear when the game would otherwise send it to the
    /// Sacrificial Stones, one respawn request at a time, a little each frame.
    ///
    /// The game asks <c>Game.FindSpawnPoint</c> every frame until it answers yes, so this is a small
    /// state machine: SEARCH the world generator's terrain (cheap, no zones needed, the client has
    /// the seed), then LOAD the chosen area and look at what is really there (trees, rocks,
    /// buildings), and either answer or go back to searching.
    /// </summary>
    internal sealed class SpawnFinder
    {
        private enum Phase { Idle, Searching, Loading, Done, Vanilla }

        private const int SamplesPerFrame = 300;
        private const int MaxSamples = 30000;
        private const int MaxAreaLoads = 10;
        private const float SettleSeconds = 0.5f;
        private const float MinHeightAboveWater = 2f;
        private const float SlopeProbe = 4f;
        private const float MaxSlopeStep = 2f;
        private const float ClearStep = 2f;
        private const int ClearRings = 6;
        private const float DryLineStep = 40f;
        private const int MaxWaterRun = 3;          // 3 steps of 40 m: a river, not a sea
        private const float ScatterWindowStart = 100f;
        private const float ScatterWindowMax = 1000f;
        private const int CentreTries = 5000;
        private const int LandChecksPerFrame = 4;   // a walk check reads up to ~100 heights

        private static readonly List<Piece> s_pieces = new List<Piece>();

        private Phase _phase = Phase.Idle;
        private long _worldUid;
        private long _playerId;
        private bool _afterDeath;
        private bool _fromBook;
        private SplitMix64 _rng;
        private int _samples;
        private int _loads;
        private Vector3 _candidate;
        private float _readyFor;

        // This search's mode (Scatter falls back to Personal when every slot is taken), the kin id
        // of the character, and where the search aims.
        private SpawnMode _mode;
        private string _kinId;
        private int _slot = -1;
        private bool _aimReady;
        private Vector2 _aim;          // Scatter: the slot's point on the ring
        private Vector2 _walkTo;       // a spot must reach this over land: the hidden centre, or the Stones

        /// <summary>A new respawn request: start over next time the game asks.</summary>
        public void Reset()
        {
            _phase = Phase.Idle;
        }

        /// <summary>Stop trying for this request and let the game send the character to the Stones.</summary>
        public void GiveUp()
        {
            _phase = Phase.Vanilla;
        }

        /// <summary>
        /// Called only where vanilla would pick the Sacrificial Stones (no usable logout point, no bed).
        /// Returns false to let the game do exactly that; true when this answered, with
        /// <paramref name="found"/> saying whether <paramref name="point"/> is ready yet.
        /// </summary>
        public bool TryHandle(PlayerProfile profile, bool afterDeath, float dt, ref Vector3 point, ref bool found)
        {
            long worldUid = ZNet.instance.GetWorldUID();
            long playerId = profile.GetPlayerID();

            if (_phase == Phase.Idle || _phase == Phase.Done ||
                worldUid != _worldUid || playerId != _playerId || afterDeath != _afterDeath)
            {
                Begin(profile, worldUid, playerId, afterDeath);
            }

            if (_phase == Phase.Searching)
                Search();

            if (_phase == Phase.Loading && TryLoad(dt, out Vector3 spot))
            {
                point = spot;
                found = true;
                return true;
            }

            if (_phase == Phase.Vanilla)
                return false;

            point = Vector3.zero;
            found = false;
            return true;
        }

        private void Begin(PlayerProfile profile, long worldUid, long playerId, bool afterDeath)
        {
            _worldUid = worldUid;
            _playerId = playerId;
            _afterDeath = afterDeath;
            _samples = 0;
            _loads = 0;
            _readyFor = 0f;

            string world = ZNet.instance.GetWorldName();

            if (Plugin.Book.TryGet(playerId, worldUid, out SpotBook.Spot spot))
            {
                if (afterDeath && !Plugin.RespawnAtSpot.Value)
                {
                    Plugin.Log.LogInfo($"Died without a bed on '{world}', and RespawnAtSpot is off: the Sacrificial Stones.");
                    _phase = Phase.Vanilla;
                    return;
                }

                _candidate = new Vector3(spot.X, 0f, spot.Z);
                _fromBook = true;
                _phase = Phase.Loading;
                Plugin.Log.LogInfo($"No logout point or bed on '{world}': back to this character's spot at {Describe(_candidate)}.");
                return;
            }

            // The game sets a home point on every spawn that is not a logout point, and keeps it per
            // world. None means this character has never appeared here: a first visit.
            if (profile.GetHomePoint() != Vector3.zero)
            {
                Plugin.Log.LogInfo($"This character played on '{world}' before RandomSpawn was installed: the game's own spawn.");
                _phase = Phase.Vanilla;
                return;
            }

            _kinId = KinId.Of(profile.GetName());
            _mode = Plugin.Mode.Value;
            _slot = -1;
            _aimReady = false;

            if (_mode == SpawnMode.Scatter)
            {
                int groupSize = KinModule.GroupSize.Value;
                _slot = KinLedger.ClaimSlot(_kinId, groupSize);
                if (_slot < 0)
                {
                    Plugin.Log.LogInfo($"All {groupSize} scatter slots on '{world}' are taken: a personal spot instead.");
                    _mode = SpawnMode.Personal;
                }
            }

            long salt = _mode == SpawnMode.Shared ? 0L
                      : _mode == SpawnMode.Scatter ? SpotMath.ScatterSalt + 1 + _slot
                      : playerId;
            _rng = new SplitMix64(SpotMath.Seed(worldUid, salt));
            _fromBook = false;
            _phase = Phase.Searching;

            if (_mode == SpawnMode.Scatter)
                Plugin.Log.LogInfo($"First visit to '{world}': scatter slot {_slot + 1} of {KinModule.GroupSize.Value}, " +
                                   $"{Plugin.ScatterRadius.Value} m from a hidden centre, in {Plugin.Biomes}.");
            else
                Plugin.Log.LogInfo($"First visit to '{world}': looking for a {_mode.ToString().ToLowerInvariant()} spot " +
                                   $"{Plugin.MinDistance} to {Plugin.MaxDistance} m from the centre, in {Plugin.Biomes}.");
        }

        /// <summary>
        /// Where the search aims, once the world generator is up. Scatter: a hidden Meadows centre and
        /// a starting angle, derived from the world alone so every player's game agrees on them, then
        /// this slot's point on the ring. Otherwise: spots must reach the Sacrificial Stones by land.
        /// </summary>
        private void PrepareAim(WorldGenerator generator, float water)
        {
            _aimReady = true;

            if (_mode != SpawnMode.Scatter)
            {
                _walkTo = ZoneSystem.instance.GetLocationIcon("StartTemple", out Vector3 stones)
                    ? new Vector2(stones.x, stones.z)
                    : Vector2.zero;
                return;
            }

            var rng = new SplitMix64(SpotMath.Seed(_worldUid, SpotMath.ScatterSalt));
            Vector2 centre = Vector2.zero;
            for (int i = 0; i < CentreTries; i++)
            {
                SpotMath.SampleRing(ref rng, 0f, Plugin.ScatterCentreMaxDistance.Value, out float cx, out float cz);
                if (generator.GetBiome(cx, cz) == Heightmap.Biome.Meadows && generator.GetHeight(cx, cz) >= water + MinHeightAboveWater)
                {
                    centre = new Vector2(cx, cz);
                    break;
                }
            }

            double angle = rng.NextDouble() * 2.0 * System.Math.PI + _slot * 2.0 * System.Math.PI / KinModule.GroupSize.Value;
            float radius = Plugin.ScatterRadius.Value;
            _aim = centre + new Vector2((float)System.Math.Sin(angle), (float)System.Math.Cos(angle)) * radius;
            _walkTo = centre;
            Plugin.Log.LogDebug($"Scatter centre ({centre.x:0}, {centre.y:0}), slot {_slot + 1} aims at ({_aim.x:0}, {_aim.y:0}).");
        }

        private void Search()
        {
            WorldGenerator generator = WorldGenerator.instance;
            if (generator == null)
                return; // not ready yet; ask again next frame

            float water = ZoneSystem.instance.m_waterLevel;
            Heightmap.Biome biomes = Plugin.Biomes;
            float min = Plugin.MinDistance;
            float max = Plugin.MaxDistance;
            if (!_aimReady)
                PrepareAim(generator, water);

            int landChecks = 0;
            for (int i = 0; i < SamplesPerFrame && landChecks < LandChecksPerFrame; i++)
            {
                if (_samples >= MaxSamples)
                {
                    Plugin.Log.LogWarning($"No suitable spot in {MaxSamples} tries ({_mode}, {biomes}): the Sacrificial Stones.");
                    _phase = Phase.Vanilla;
                    return;
                }

                _samples++;
                float x, z;
                if (_mode == SpawnMode.Scatter)
                {
                    // Close to the slot's point first, then wider the longer nothing fits.
                    float window = Mathf.Min(ScatterWindowMax, ScatterWindowStart + _samples * 0.05f);
                    SpotMath.SampleDisc(ref _rng, window, out float dx, out float dz);
                    x = _aim.x + dx;
                    z = _aim.y + dz;
                }
                else
                {
                    SpotMath.SampleRing(ref _rng, min, max, out x, out z);
                }

                // Half the search insists on a walk over land to the centre; past that, any good spot will do.
                if (!TerrainLooksGood(generator, x, z, water, biomes))
                    continue;
                bool overLand = true;
                if (_samples <= MaxSamples / 2)
                {
                    landChecks++;
                    overLand = ReachesOverLand(generator, x, z, _walkTo, water);
                }
                if (overLand)
                {
                    _candidate = new Vector3(x, 0f, z);
                    _readyFor = 0f;
                    _loads++;
                    _phase = Phase.Loading;
                    return;
                }
            }
        }

        /// <summary>
        /// The terrain the world generator promises, before anything is loaded: the right biome,
        /// dry land well above the sea, and not a cliff.
        /// </summary>
        private static bool TerrainLooksGood(WorldGenerator generator, float x, float z, float water, Heightmap.Biome biomes)
        {
            if ((generator.GetBiome(x, z) & biomes) == 0)
                return false;

            float h = generator.GetHeight(x, z);
            if (h < water + MinHeightAboveWater)
                return false;

            return Mathf.Abs(generator.GetHeight(x + SlopeProbe, z) - h) <= MaxSlopeStep &&
                   Mathf.Abs(generator.GetHeight(x - SlopeProbe, z) - h) <= MaxSlopeStep &&
                   Mathf.Abs(generator.GetHeight(x, z + SlopeProbe) - h) <= MaxSlopeStep &&
                   Mathf.Abs(generator.GetHeight(x, z - SlopeProbe) - h) <= MaxSlopeStep;
        }

        /// <summary>
        /// True when the straight line to the target crosses no more than a river's width of water,
        /// so the spot is not on an island cut off from the others.
        /// </summary>
        private static bool ReachesOverLand(WorldGenerator generator, float x, float z, Vector2 target, float water)
        {
            float dx = target.x - x;
            float dz = target.y - z;
            int steps = Mathf.Max(1, (int)(Mathf.Sqrt(dx * dx + dz * dz) / DryLineStep));
            int run = 0;
            for (int i = 1; i < steps; i++)
            {
                float t = (float)i / steps;
                if (generator.GetHeight(x + dx * t, z + dz * t) < water - 0.5f)
                {
                    if (++run > MaxWaterRun)
                        return false;
                }
                else
                {
                    run = 0;
                }
            }
            return true;
        }

        private bool TryLoad(float dt, out Vector3 spawn)
        {
            spawn = Vector3.zero;

            // As the game does for its own spawn points: keep the area around the candidate loading,
            // and answer only once every object in it exists.
            ZNet.instance.SetReferencePosition(_candidate);
            if (!ZNetScene.instance.IsAreaReady(_candidate))
            {
                _readyFor = 0f;
                return false;
            }

            _readyFor += dt;
            if (_readyFor < SettleSeconds)
                return false;

            if (!ZoneSystem.instance.GetGroundHeight(_candidate, out float ground))
            {
                Reject("no ground under it");
                return false;
            }

            float water = ZoneSystem.instance.m_waterLevel;
            if (!_fromBook)
            {
                if (ground < water + 0.5f)
                {
                    Reject("under water once loaded");
                    return false;
                }

                float avoid = Plugin.AvoidBuildingsRadius.Value;
                if (_mode != SpawnMode.Shared && avoid > 0f && HasPlayerBuildings(_candidate, avoid))
                {
                    Reject($"someone has built within {avoid:0} m");
                    return false;
                }
            }

            Vector3 standing = FindClearGround(_candidate, ground, water);
            spawn = standing + Vector3.up * 0.5f;

            if (_fromBook)
            {
                Plugin.Log.LogInfo($"Spawning at this character's spot, {Describe(standing)}.");
            }
            else
            {
                try
                {
                    Plugin.Book.Set(_playerId, _worldUid, standing.x, standing.z);
                }
                catch (System.Exception e)
                {
                    // Still spawn here; only a later death without a bed will not find its way back.
                    Plugin.Log.LogWarning($"Could not record the spot: {e.Message}");
                }

                // Kin from now on: shares its position and gets the raven's hints. Scatter claimed its
                // slot already, and registering here could race that claim's echo from the server.
                if (_mode != SpawnMode.Scatter)
                    KinLedger.Register(_kinId);

                string scatter = _mode == SpawnMode.Scatter
                    ? $", scatter slot {_slot + 1}, {Vector2.Distance(new Vector2(standing.x, standing.z), _walkTo):0} m from the hidden centre"
                    : "";
                Plugin.Log.LogInfo($"Spawning at {Describe(standing)}, {WorldGenerator.instance.GetBiome(standing)}{scatter}, " +
                                   $"after {_samples} terrain samples and {_loads} area load(s). Recorded for this character and world.");
            }

            _phase = Phase.Done;
            return true;
        }

        private void Reject(string reason)
        {
            Plugin.Log.LogInfo($"Passing over {Describe(_candidate)}: {reason}.");

            if (_fromBook)
            {
                Plugin.Log.LogWarning("This character's recorded spot cannot be used: the Sacrificial Stones this time.");
                _phase = Phase.Vanilla;
                return;
            }

            if (_loads >= MaxAreaLoads)
            {
                Plugin.Log.LogWarning($"No usable spot after loading {MaxAreaLoads} areas: the Sacrificial Stones.");
                _phase = Phase.Vanilla;
                return;
            }

            _phase = Phase.Searching;
        }

        private static bool HasPlayerBuildings(Vector3 center, float radius)
        {
            s_pieces.Clear();
            Piece.GetAllPiecesInRadius(center, radius, s_pieces);
            foreach (Piece piece in s_pieces)
            {
                if (piece != null && piece.IsPlacedByPlayer())
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The world generator knows the ground, not what grows or stands on it. Walk outwards in
        /// rings for a spot where nothing solid (tree, rock, wall) is above the ground; failing that,
        /// stand on top of whatever is at the centre.
        /// </summary>
        private static Vector3 FindClearGround(Vector3 center, float centerGround, float water)
        {
            for (int ring = 0; ring <= ClearRings; ring++)
            {
                int steps = ring == 0 ? 1 : ring * 6;
                for (int k = 0; k < steps; k++)
                {
                    float angle = k * 2f * Mathf.PI / steps;
                    Vector3 p = center + new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * (ring * ClearStep);
                    if (!ZoneSystem.instance.GetGroundHeight(p, out float g) || g < water + 0.3f)
                        continue;

                    p.y = g;
                    if (ZoneSystem.instance.GetSolidHeight(p) - g < 0.3f)
                        return p;
                }
            }

            Vector3 top = center;
            top.y = centerGround;
            top.y = Mathf.Max(centerGround, ZoneSystem.instance.GetSolidHeight(top));
            return top;
        }

        private static string Describe(Vector3 p)
        {
            string where = $"({p.x:0}, {p.z:0}), {new Vector2(p.x, p.z).magnitude:0} m from the centre";
            if (ZoneSystem.instance != null && ZoneSystem.instance.GetLocationIcon("StartTemple", out Vector3 stones))
                where += $", {Vector2.Distance(new Vector2(p.x, p.z), new Vector2(stones.x, stones.z)):0} m from the Sacrificial Stones";
            return where;
        }
    }
}
