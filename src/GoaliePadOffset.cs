// GoaliePadOffset.cs - Server driven position offset of the goalie leg pads.
//
// GoaliePadOffsetX, GoaliePadOffsetY and GoaliePadOffsetZ move both pads, in every
// pose, by a fixed distance in metres. They are the position half of GoaliePadScale:
// the scale says how big a pad is, this says where it sits.
//
//   X  outward from the goalie's centre line, mirrored per pad, so a positive value
//      spreads the two pads apart and a negative one brings them together.
//   Y  up from the ice. Negative sinks the pad into it.
//   Z  forward, the way the goalie faces.
//
// The axes are the ones the game places the pad on (the pad's parent), not the pad
// model's own, so they do not turn with the pad as it drops into the butterfly.
//
// This is not ButterflyPadOffset. That one moves the two dropped pose markers
// sideways, so it only widens the butterfly and leaves a standing goalie alone. This
// one is added on top of whatever pose the pad ends the frame in, standing included,
// and the two add up when both are set.
//
// How it is applied: PlayerLegPad.Update rewrites the pad's transform.localPosition
// from its own fields on every frame, so a postfix that adds the offset after it
// never compounds, and never has to know about the tweens, the dash extend or the
// stances that decided the pose. GoaliePadScale's ice correction is another postfix
// on the same method; both only add to the position, so their order does not matter.
//
// Agreement: same reasoning as GoaliePadScale. The pad transform is not networked and
// the server's copy is the one the puck hits, so the number travels in its own named
// message. It is not appended to CPT_sync_padscale because that payload is size
// checked, and a build that only knows the scale would then refuse the scale too.
//
// Lives in DashFallMod, which is patched on every role, for the reason spelled out on
// PlayerLegPadPatch.

using System;
using System.Collections.Generic;
using AYellowpaper.SerializedCollections;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace DashFallMod
{
    [HarmonyPatch]
    public static class GoaliePadOffset
    {
        public const string MessageName = "CPT_sync_padoffset";

        // Three floats, positional and size-checked like CPT_sync_padscale.
        public const int WireSizeBytes = 3 * 4;

        /// <summary>
        /// Bound on each axis, in metres. Only there so a typo (15 for 0.15) cannot throw
        /// the pads out of the rink. The same range the blocker and glove offsets use.
        /// </summary>
        public const float MaxAxis = 1.5f;

        // Which way is outward for each live pad: +1 or -1 on the parent's X axis.
        private static readonly Dictionary<EntityId, float> _sides = new Dictionary<EntityId, float>();

        // What the server last told this client. Session scoped, see ResetSynced.
        private static Vector3 _synced = Vector3.zero;

        private static Vector3 _current = Vector3.zero;
        private static bool _active;        // _current != zero: the Update postfix has work to do
        private static bool _warnedSize;

        // ------------------------------------------------------------------ value

        private static float ClampAxis(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
            return Mathf.Clamp(v, -MaxAxis, MaxAxis);
        }

        private static Vector3 ClampVector(Vector3 v) =>
            new Vector3(ClampAxis(v.x), ClampAxis(v.y), ClampAxis(v.z));

        /// <summary>The clamped offset a config asks for.</summary>
        public static Vector3 Compose(CompetitiveAdjustments.CompTweaksConfig c)
        {
            if (c == null) return Vector3.zero;
            return ClampVector(new Vector3(c.GoaliePadOffsetX, c.GoaliePadOffsetY, c.GoaliePadOffsetZ));
        }

        /// <summary>
        /// True when this server's config moves the pads at all. Read from the config
        /// rather than from _current, which is only refreshed when a pad spawns or the
        /// config is applied. See SharedConstants.GOALIE_PAD_OFFSET_BUILD.
        /// </summary>
        public static bool ServerActive =>
            Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective) != Vector3.zero;

        /// <summary>
        /// A server (dedicated or host) reads its own config. Everything else uses what
        /// the server sent, and vanilla until it has: a client must never place its pads
        /// from its own local config file.
        /// </summary>
        private static Vector3 Resolve()
        {
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsServer)
                return Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective);
            return _synced;
        }

        /// <summary>
        /// Re-reads the offset. Called when a server applies its config (/reload, the
        /// admin editor) and when a client's sync lands. There is nothing to push onto
        /// the pads: the next Update of each one picks the new value up.
        /// </summary>
        public static void ReapplyAll()
        {
            _current = Resolve();
            _active = _current != Vector3.zero;
        }

        // ------------------------------------------------------------------ pads

        [HarmonyPatch(typeof(PlayerLegPad), "Awake")]
        [HarmonyPostfix]
        public static void Awake_Postfix(PlayerLegPad __instance, SerializedDictionary<PlayerLegPadState, Transform> ___positions)
        {
            try
            {
                if (__instance == null) return;

                // Taken from the pose markers rather than from wherever the pad happens
                // to be, so it cannot flip if a pad is ever carried across the centre
                // line. The butterfly marker is the one ButterflyPadOffset reads its
                // side from, so the two offsets always agree on which way is out.
                float x = 0f;
                if (___positions != null)
                {
                    if (___positions.TryGetValue(PlayerLegPadState.Butterfly, out Transform m) && m != null)
                        x = m.localPosition.x;
                    if (x == 0f && ___positions.TryGetValue(PlayerLegPadState.Idle, out m) && m != null)
                        x = m.localPosition.x;
                }
                if (x == 0f) x = __instance.transform.localPosition.x;

                // 0 means not known yet: Update settles it from the first frame the pad
                // is off the centre line.
                _sides[__instance.GetEntityId()] = x > 0f ? 1f : (x < 0f ? -1f : 0f);

                ReapplyAll();
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad offset: could not set up a pad: " + ex.Message);
            }
        }

        [HarmonyPatch(typeof(PlayerLegPad), "OnDestroy")]
        [HarmonyPostfix]
        public static void OnDestroy_Postfix(PlayerLegPad __instance)
        {
            if (__instance != null) _sides.Remove(__instance.GetEntityId());
        }

        /// <summary>
        /// Runs after vanilla has written this frame's localPosition from its own fields,
        /// so the offset is added to a fresh position every frame and never compounds.
        /// </summary>
        [HarmonyPatch(typeof(PlayerLegPad), "Update")]
        [HarmonyPostfix]
        public static void Update_Postfix(PlayerLegPad __instance)
        {
            if (!_active) return;

            Transform pad = __instance.transform;
            Vector3 p = pad.localPosition;

            EntityId id = __instance.GetEntityId();
            if (!_sides.TryGetValue(id, out float side) || side == 0f)
            {
                side = p.x > 0f ? 1f : (p.x < 0f ? -1f : 0f);
                _sides[id] = side;
            }

            p.x += _current.x * side;
            p.y += _current.y;
            p.z += _current.z;
            pad.localPosition = p;
        }

        // ------------------------------------------------------------------ sync

        /// <summary>Server to one client. Sent beside every CPT_sync_config.</summary>
        public static void ServerSend(CustomMessagingManager cmm, ulong targetId)
        {
            var nm = NetworkManager.Singleton;
            if (cmm == null || nm == null || !nm.IsServer) return;

            try
            {
                Vector3 o = Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective);
                using (var writer = new FastBufferWriter(WireSizeBytes, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe(o.x);
                    writer.WriteValueSafe(o.y);
                    writer.WriteValueSafe(o.z);
                    cmm.SendNamedMessage(MessageName, targetId, writer);
                }
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad offset sync send failed: " + ex.Message);
            }
        }

        public static void ClientRegister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            cmm.RegisterNamedMessageHandler(MessageName, OnMessage);
        }

        public static void ClientUnregister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            try { cmm.UnregisterNamedMessageHandler(MessageName); } catch { }
        }

        private static void OnMessage(ulong senderId, FastBufferReader reader)
        {
            // Server to client only. Without this any client could move everyone's pads
            // on a host, whose own client handler is registered too.
            if (senderId != NetworkManager.ServerClientId) return;

            int available = reader.Length - reader.Position;
            if (available != WireSizeBytes)
            {
                if (!_warnedSize)
                {
                    _warnedSize = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        $"Ignoring goalie pad offset sync: payload is {available} bytes, expected {WireSizeBytes}. " +
                        "The server is running a different CompetitiveAdjustments build; pads stay where vanilla puts them here.");
                }
                return;
            }

            try
            {
                reader.ReadValueSafe(out float x);
                reader.ReadValueSafe(out float y);
                reader.ReadValueSafe(out float z);
                _synced = ClampVector(new Vector3(x, y, z));
                ReapplyAll();
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad offset sync receive failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Forget the last server's offset. The next server may be vanilla, or a build
        /// that never sends this message, and must not inherit it.
        /// </summary>
        public static void ResetSynced()
        {
            _synced = Vector3.zero;
            ReapplyAll();
        }
    }
}
