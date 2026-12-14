using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace RandomSpawn.Kin
{
    /// <summary>
    /// The per-frame side of kin: while this character is kin on the world it is in, count its
    /// search time, send its position every 15 s, and let the raven give a hint now and then.
    /// The state (search time, hints given) is kept per world in Player.m_customData.
    /// </summary>
    internal sealed class KinBehaviour : MonoBehaviour
    {
        private const string StatePrefix = "RandomSpawn_kin_";
        private const string HintKeyPrefix = "randomspawn_hint_";
        private const float BroadcastSeconds = 15f;
        private const float SaveSeconds = 30f;

        private static readonly FieldInfo s_shownTutorials =
            typeof(Player).GetField("m_shownTutorials", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo s_ravenTempTexts =
            typeof(Raven).GetField("m_tempTexts", BindingFlags.Static | BindingFlags.NonPublic);

        private bool _active;
        private bool _kin;
        private long _worldUid;
        private long _playerId;
        private string _id;
        private float _search;
        private float _nextHint;
        private int _hints;
        private float _broadcastTimer;
        private float _tickTimer;
        private float _saveTimer;
        private float _kinCheckTimer;
        private bool _errorLogged;

        private void Update()
        {
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    Plugin.Log.LogError($"Kin update failed (logged once): {e}");
                }
            }
        }

        private void Tick()
        {
            if (ZNet.instance == null || Game.instance == null || ZoneSystem.instance == null || !KinModule.Enabled.Value)
            {
                if (_active)
                    Leave();
                return;
            }

            Player player = Player.m_localPlayer;
            if (player == null)
                return; // dead and waiting to respawn, or still loading: pause, do not leave

            long worldUid = ZNet.instance.GetWorldUID();
            long playerId = Game.instance.GetPlayerProfile().GetPlayerID();
            if (!_active || worldUid != _worldUid || playerId != _playerId)
            {
                if (_active)
                    Leave();
                Enter(player, worldUid, playerId);
            }

            float dt = Time.deltaTime;

            if (!_kin)
            {
                _kinCheckTimer -= dt;
                if (_kinCheckTimer > 0f)
                    return;
                _kinCheckTimer = 5f;
                if (KinLedger.IsKin(_id))
                {
                    _kin = true;
                    Plugin.Log.LogInfo($"{player.GetPlayerName()} is kin on '{ZNet.instance.GetWorldName()}': sharing position, raven hints on.");
                }
                else if (Plugin.Book.TryGet(playerId, worldUid, out _))
                {
                    // Placed here by RandomSpawn before kin existed (1.0.0): count it in.
                    KinLedger.Register(_id);
                }
                return;
            }

            _search += dt;

            _broadcastTimer -= dt;
            if (_broadcastTimer <= 0f)
            {
                _broadcastTimer = BroadcastSeconds;
                KinNet.Broadcast(_worldUid, _id, player.GetPlayerName(), player.transform.position, _search);
            }

            _tickTimer -= dt;
            if (_tickTimer <= 0f)
            {
                _tickTimer = 1f;
                MaybeHint(player);
            }

            _saveTimer -= dt;
            if (_saveTimer <= 0f)
            {
                _saveTimer = SaveSeconds;
                SaveState(player);
                KinNet.SaveIfDirty();
            }
        }

        private void Enter(Player player, long worldUid, long playerId)
        {
            _active = true;
            _worldUid = worldUid;
            _playerId = playerId;
            _id = KinId.Of(player.GetPlayerName());
            _kin = false;
            _kinCheckTimer = 0f;
            _broadcastTimer = 2f;
            _tickTimer = 1f;
            _saveTimer = SaveSeconds;

            _search = 0f;
            _hints = 0;
            _nextHint = KinModule.FirstHintMinutes.Value * 60f;
            if (player.m_customData.TryGetValue(StatePrefix + worldUid.ToString(CultureInfo.InvariantCulture), out string state))
                ParseState(state);
        }

        private void Leave()
        {
            _active = false;
            KinNet.MarkAllOffline();
            KinNet.SaveIfDirty();
        }

        private void ParseState(string state)
        {
            foreach (string part in state.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = part.Substring(0, eq);
                string value = part.Substring(eq + 1);
                if (key == "search" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float s))
                    _search = s;
                else if (key == "hints" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
                    _hints = h;
                else if (key == "next" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float n))
                    _nextHint = n;
            }
        }

        private void SaveState(Player player)
        {
            if (!_kin)
                return;
            player.m_customData[StatePrefix + _worldUid.ToString(CultureInfo.InvariantCulture)] =
                "search=" + _search.ToString("0", CultureInfo.InvariantCulture) +
                ";hints=" + _hints.ToString(CultureInfo.InvariantCulture) +
                ";next=" + _nextHint.ToString("0", CultureInfo.InvariantCulture);
        }

        private void MaybeHint(Player player)
        {
            if (!KinModule.Hints.Value || _search < _nextHint)
                return;

            KinNet.Sighting target = NearestKin(player.transform.position);
            if (target == null)
            {
                _nextHint = _search + 60f; // nobody heard of yet: look again in a minute
                return;
            }

            Vector3 me = player.transform.position;
            string text = Compass.Hint(target.Name, KinNet.IsOnline(target), target.X - me.x, target.Z - me.z, _search / 60f);
            Deliver(player, text);

            _hints++;
            _nextHint = _search + KinModule.HintMinutes.Value * 60f;
            SaveState(player);
        }

        /// <summary>The nearest kinsman this game has heard of, online or last seen.</summary>
        private KinNet.Sighting NearestKin(Vector3 me)
        {
            Dictionary<string, int> kin = KinLedger.All();
            KinNet.Sighting best = null;
            float bestDistance = float.MaxValue;
            foreach (KinNet.Sighting s in KinNet.ForWorld(_worldUid))
            {
                if (s.Id == _id || !kin.ContainsKey(s.Id))
                    continue;
                float d = new Vector2(s.X - me.x, s.Z - me.z).sqrMagnitude;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = s;
                }
            }
            return best;
        }

        private void Deliver(Player player, string text)
        {
            ForgetOldHints(player);
            Raven.AddTempText(HintKeyPrefix + _hints.ToString(CultureInfo.InvariantCulture), "Your kin", text, "", false);
            if (MessageHud.instance != null)
                MessageHud.instance.ShowMessage(MessageHud.MessageType.TopLeft, "Hugin: " + text);
            Plugin.Log.LogInfo($"Raven hint {_hints + 1} after {_search / 60f:0} min of searching: {text}");
        }

        /// <summary>
        /// The raven marks every text it speaks as seen, in the character's save, for good. A hint is
        /// news only once, so forget the old ones, and drop an unread hint the new one replaces.
        /// </summary>
        private static void ForgetOldHints(Player player)
        {
            if (s_shownTutorials?.GetValue(player) is HashSet<string> shown)
                shown.RemoveWhere(k => k.StartsWith(HintKeyPrefix, StringComparison.Ordinal));

            if (s_ravenTempTexts?.GetValue(null) is List<Raven.RavenText> pending)
                pending.RemoveAll(t => t.m_key != null && t.m_key.StartsWith(HintKeyPrefix, StringComparison.Ordinal));
        }
    }
}
