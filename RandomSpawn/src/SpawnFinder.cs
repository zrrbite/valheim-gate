using System.Collections.Generic;
using UnityEngine;

namespace RandomSpawn
{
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

            ulong seed = SpotMath.Seed(worldUid, Plugin.Mode.Value == SpawnMode.Shared ? 0L : playerId);
            _rng = new SplitMix64(seed);
            _fromBook = false;
            _phase = Phase.Searching;
            Plugin.Log.LogInfo($"First visit to '{world}': looking for a {Plugin.Mode.Value.ToString().ToLowerInvariant()} spot " +
                               $"{Plugin.MinDistance} to {Plugin.MaxDistance} m from the centre, in {Plugin.Biomes}.");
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

            for (int i = 0; i < SamplesPerFrame; i++)
            {
                if (_samples >= MaxSamples)
                {
                    Plugin.Log.LogWarning($"No suitable spot in {MaxSamples} tries ({biomes}, {min} to {max} m): the Sacrificial Stones.");
                    _phase = Phase.Vanilla;
                    return;
                }

                _samples++;
                SpotMath.SampleRing(ref _rng, min, max, out float x, out float z);
                if (TerrainLooksGood(generator, x, z, water, biomes))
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
                if (Plugin.Mode.Value == SpawnMode.Personal && avoid > 0f && HasPlayerBuildings(_candidate, avoid))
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
                Plugin.Log.LogInfo($"Spawning at {Describe(standing)}, {WorldGenerator.instance.GetBiome(standing)}, " +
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
