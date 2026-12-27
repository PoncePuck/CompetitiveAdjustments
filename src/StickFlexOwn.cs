// File: StickFlexOwn.cs
// Each player's own stick flex: a rating like the number printed on a real stick, picked on
// the FLEX tab of the F4 panel, kept in that player's client config and told to the server.
//
// What a rating does. 85 is the standard stick and is exactly what the server's StickFlex
// numbers describe. A softer stick (a lower number) loads sooner and tops out lower; a
// stiffer one asks for more swing, slam or press and gives more for it. Both come from one
// factor, the stiffness:
//
//     stiffness = 1 + StickFlexPersonalRange x (rating - 85) / 30
//
// so with the default range of 0.25 the softest stick (55) is 0.75 and the stiffest (115)
// is 1.25. Every measurement is divided by it before it is read against the server's Min
// and Full values, and what the load is worth is multiplied by it:
//
//     extra = swing speed x stiffness x (bonuses x Curve(measurement / stiffness))
//
// Neither end is simply better. On the default scales a 1.5 m swing reads 0.51 on the
// softest stick, 0.44 on the standard one and 0.26 on the stiffest; an ordinary 2.2 m one
// 0.67, 0.75 and 0.73; a 3 m one 0.73, 0.90 and 1.00. A range of 0 leaves shots alone.
//
// What it looks like. A softer shaft bows further for the same load, by LOOK_RANGE either
// way at the ends of the scale, whatever the server's range is: with a range of 0 the
// rating is looks only.
//
// The wire. A client tells the server its rating (one byte) on joining and on SAVE & APPLY,
// and the server answers with what it holds for that player and what it does with it, which
// is what the tab's status line shows. A host has no wire to itself and sets its own rating
// directly. A client without this build never sends one and plays the standard stick; a
// server without it never answers, and the tab says so.

using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickFlexOwn
    {
        public const int MinFlex = 55;
        public const int MaxFlex = 115;
        public const int StandardFlex = 85;

        // How much further the softest shaft is seen to bow, and how much less the stiffest.
        private const float LOOK_RANGE = 0.3f;

        // The most StickFlexPersonalRange is read as: past this the softest stick's
        // stiffness nears zero, and measurements are divided by it.
        private const float MAX_RANGE = 0.6f;

        private const string RatingMessageName = "CPT_stick_flex_own";
        private const string AnswerMessageName = "CPT_stick_flex_own_ack";
        private const byte WireVersion = 1;
        private const byte AnswerInUse = 1;

        public static int ClampFlex(int flex) => Mathf.Clamp(flex, MinFlex, MaxFlex);

        /// <summary>-1 for the softest stick, 0 for the standard one, 1 for the stiffest.</summary>
        public static float Offset(int flex) => (ClampFlex(flex) - StandardFlex) / (float)(MaxFlex - StandardFlex);

        public static float SanitizeRange(float range)
        {
            if (float.IsNaN(range) || !(range > 0f)) return 0f;
            return Mathf.Min(range, MAX_RANGE);
        }

        /// <summary>The stiffness of a rating on a server with this range. 1 is the standard stick.</summary>
        public static float StiffnessFor(int flex, float range) => 1f + SanitizeRange(range) * Offset(flex);

        /// <summary>How much further (over 1) or less (under 1) a rating's shaft bows for the same load.</summary>
        public static float LookFor(int flex) => 1f / (1f + LOOK_RANGE * Offset(flex));

        // ── server ──────────────────────────────────────────────────────────

        private static readonly Dictionary<ulong, byte> _ratings = new Dictionary<ulong, byte>();
        private static CustomMessagingManager _serverCmm;
        private static bool _warnedReceive;

        private static int RatingOf(Stick stick)
        {
            Player player = stick != null ? stick.Player : null;
            if (player == null) return StandardFlex;
            return _ratings.TryGetValue(player.OwnerClientId, out byte flex) ? flex : StandardFlex;
        }

        /// <summary>The rating the server holds for a stick's player, for the debug line.</summary>
        internal static int ServerRating(Stick stick, CompetitiveAdjustments.CompTweaksConfig cfg)
        {
            return cfg != null && cfg.StickFlexPersonal ? RatingOf(stick) : StandardFlex;
        }

        /// <summary>The stiffness a stick is played with. 1 when players' own flex is off.</summary>
        internal static float Stiffness(Stick stick, CompetitiveAdjustments.CompTweaksConfig cfg)
        {
            if (cfg == null || !cfg.StickFlexPersonal) return 1f;
            return StiffnessFor(RatingOf(stick), cfg.StickFlexPersonalRange);
        }

        /// <summary>How much the bow a stick shows is scaled by its player's rating.</summary>
        internal static float Look(Stick stick, CompetitiveAdjustments.CompTweaksConfig cfg)
        {
            if (cfg == null || !cfg.StickFlexPersonal) return 1f;
            return LookFor(RatingOf(stick));
        }

        /// <summary>
        /// Listens for players' ratings. Called wherever the server makes sure of its other
        /// handlers, whether or not stick flex is on: a rating sent while it is off is
        /// still there when it is turned on.
        /// </summary>
        public static void ServerEnsureRegistered(CustomMessagingManager cmm)
        {
            if (cmm == null || cmm == _serverCmm) return;
            try
            {
                cmm.RegisterNamedMessageHandler(RatingMessageName, OnRating);
                _serverCmm = cmm;
                // A new messaging manager is a new session: nobody in it has spoken yet.
                _ratings.Clear();
            }
            catch (Exception e)
            {
                PluginCore.LogError("StickFlex: could not listen for players' own flex: " + e.Message);
            }
        }

        private static void OnRating(ulong senderId, FastBufferReader reader)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            try
            {
                if (reader.Length - reader.Position < 2) return;
                reader.ReadValueSafe(out byte version);
                reader.ReadValueSafe(out byte flex);
                if (version != WireVersion) return;

                SetRating(senderId, flex);
                Answer(senderId);
            }
            catch (Exception e)
            {
                if (_warnedReceive) return;
                _warnedReceive = true;
                PluginCore.LogError("StickFlex: reading a player's own flex failed (reported once): " + e.Message);
            }
        }

        private static void SetRating(ulong clientId, int flex)
        {
            // A few hundred entries is every player a long session could see; past that
            // something is sending under ever new ids, and the table starts over.
            if (_ratings.Count > 512 && !_ratings.ContainsKey(clientId)) _ratings.Clear();
            _ratings[clientId] = (byte)ClampFlex(flex);
        }

        private static void Answer(ulong clientId)
        {
            var cfg = PluginCore.config;
            bool inUse = cfg != null && cfg.EnableStickFlex && cfg.StickFlexPersonal;
            float range = cfg != null ? SanitizeRange(cfg.StickFlexPersonalRange) : 0f;
            _ratings.TryGetValue(clientId, out byte flex);

            var cmm = _serverCmm;
            if (cmm == null) return;

            using (var writer = new FastBufferWriter(3 + sizeof(float), Unity.Collections.Allocator.Temp))
            {
                writer.WriteValueSafe(WireVersion);
                writer.WriteValueSafe(flex);
                writer.WriteValueSafe(inUse ? AnswerInUse : (byte)0);
                writer.WriteValueSafe(range);
                cmm.SendNamedMessage(AnswerMessageName, clientId, writer, NetworkDelivery.Reliable);
            }
        }

        // ── client ──────────────────────────────────────────────────────────

        /// <summary>What the server said it does with this player's rating.</summary>
        public struct ServerAnswer
        {
            public bool Known;
            public bool InUse;
            public float Range;
            public int Flex;
        }

        private const int MAX_TRIES = 5;
        private const float RETRY_SECONDS = 2f;

        private static ServerAnswer _answer;
        private static bool _wasConnected;
        private static int _sentFlex = -1;
        private static int _tries;
        private static float _nextTry;
        private static bool _hostWarned;
        private static bool _askAgain;
        private static bool _serverSaid;
        private static bool _serverUses;

        public static ServerAnswer Answered => _answer;

        /// <summary>
        /// Whether the server this client is on has said that players' own flex is in use
        /// there (EnableStickFlex and StickFlexPersonal). Unlike <see cref="Answered"/>
        /// this is not emptied while a new rating is on its way, only on leaving the
        /// server, so the FLEX tab can be shown by it without blinking. False until the
        /// server has said so, and so on a server without this mod.
        /// </summary>
        public static bool ServerUsesOwnFlex => _serverSaid && _serverUses;

        /// <summary>True once the server has said either way.</summary>
        public static bool ServerSaid => _serverSaid;

        /// <summary>
        /// Asks a server that has answered before once more, keeping what it said until
        /// the new answer is in: its settings can be changed while a player is on it.
        /// </summary>
        public static void ClientAskAgain()
        {
            if (!_answer.Known) return;
            _askAgain = true;
            _tries = 0;
            _nextTry = 0f;
        }

        /// <summary>True once the server has been asked as often as it will be without answering.</summary>
        public static bool ServerSilent => !_answer.Known && _tries >= MAX_TRIES;

        public static void ClientRegister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            cmm.RegisterNamedMessageHandler(AnswerMessageName, OnAnswer);
        }

        public static void ClientUnregister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            try { cmm.UnregisterNamedMessageHandler(AnswerMessageName); } catch { }
        }

        private static void OnAnswer(ulong senderId, FastBufferReader reader)
        {
            if (senderId != NetworkManager.ServerClientId) return;
            try
            {
                if (reader.Length - reader.Position < 3 + sizeof(float)) return;
                reader.ReadValueSafe(out byte version);
                reader.ReadValueSafe(out byte flex);
                reader.ReadValueSafe(out byte flags);
                reader.ReadValueSafe(out float range);
                if (version != WireVersion) return;

                _answer = new ServerAnswer
                {
                    Known = true,
                    InUse = (flags & AnswerInUse) != 0,
                    Range = SanitizeRange(range),
                    Flex = ClampFlex(flex),
                };
                _serverSaid = true;
                _serverUses = _answer.InUse;
            }
            catch { }
        }

        /// <summary>Has the rating sent again, and the server's answer with it: after SAVE &amp; APPLY, and when the tab is opened.</summary>
        public static void ClientResend()
        {
            _sentFlex = -1;
            _tries = 0;
            _nextTry = 0f;
        }

        /// <summary>
        /// Once a frame on a client, with the rating from its config: tells the server on
        /// joining and whenever the rating has changed, a few times over until answered.
        /// </summary>
        public static void ClientTick(int flex)
        {
            var nm = NetworkManager.Singleton;
            bool connected = nm != null && (nm.IsServer || nm.IsConnectedClient);
            if (!connected)
            {
                if (_wasConnected)
                {
                    _wasConnected = false;
                    _answer = default;
                    _serverSaid = false;
                    _serverUses = false;
                    _askAgain = false;
                    ClientResend();
                }
                return;
            }
            _wasConnected = true;

            flex = ClampFlex(flex);

            // A host is the server: its own rating goes straight into the table.
            if (nm.IsServer)
            {
                if (!nm.IsClient) return;
                try
                {
                    // Looked at every frame, not only when the rating changes: the table
                    // is emptied when a new session's handler is registered, which can
                    // come after this has already run for that session.
                    if (!_ratings.TryGetValue(nm.LocalClientId, out byte held) || held != flex)
                        SetRating(nm.LocalClientId, flex);
                    _sentFlex = flex;
                    var cfg = PluginCore.config;
                    _answer = new ServerAnswer
                    {
                        Known = true,
                        InUse = cfg != null && cfg.EnableStickFlex && cfg.StickFlexPersonal,
                        Range = cfg != null ? SanitizeRange(cfg.StickFlexPersonalRange) : 0f,
                        Flex = flex,
                    };
                    _serverSaid = true;
                    _serverUses = _answer.InUse;
                }
                catch (Exception e)
                {
                    if (_hostWarned) return;
                    _hostWarned = true;
                    PluginCore.LogError("StickFlex: setting the host's own flex failed (reported once): " + e.Message);
                }
                return;
            }

            bool answeredThis = _answer.Known && _sentFlex == flex && _answer.Flex == flex;
            if (answeredThis && !_askAgain) return;
            if (_sentFlex != flex) { _tries = 0; _nextTry = 0f; }
            if (_tries >= MAX_TRIES || Time.unscaledTime < _nextTry) return;

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                using (var writer = new FastBufferWriter(2, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe(WireVersion);
                    writer.WriteValueSafe((byte)flex);
                    cmm.SendNamedMessage(RatingMessageName, NetworkManager.ServerClientId, writer, NetworkDelivery.Reliable);
                }
                if (_sentFlex != flex) _answer = default;
                _sentFlex = flex;
                _askAgain = false;
            }
            catch (Exception) { }

            _tries++;
            _nextTry = Time.unscaledTime + RETRY_SECONDS;
        }
    }
}
