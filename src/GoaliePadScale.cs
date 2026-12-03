// GoaliePadScale.cs - Server driven size of the goalie leg pads.
//
// Final pad scale = GoaliePadScale * (GoaliePadScaleX, GoaliePadScaleY, GoaliePadScaleZ),
// the same shape as the puck scale. It multiplies the pad's own prefab localScale, so
// the axes are the pad model's local axes and 1 on every field is exactly vanilla.
//
// Two things make this more than a localScale write.
//
// 1. Ice. PlayerLegPad.Update places the pad every frame at
//        (localPosition.x, <ice height under the pad> + localPosition.y, localPosition.z)
//    in its parent's space, so the pad PIVOT rides at a fixed height above the ice.
//    Scaling about that pivot pushes a bigger pad's underside down through the ice and
//    leaves a smaller pad hovering. The Update postfix below shifts the pad along the
//    same axis the game measures the ice on, by exactly as much as the scale moved its
//    lowest point, so the underside stays at its vanilla height in every pose (standing,
//    butterfly, extended, and every frame of the tweens between them). The pad therefore
//    grows up and out from the ice rather than into it. Vanilla rewrites the position
//    from its own fields on every Update, so the shift never compounds.
//
// 2. Agreement. The pad transform is not networked: every peer poses its own copy, and
//    the server's copy is the one the puck actually hits. The scale has to be the same
//    number on both sides or shots that visibly hit the pad go in. It travels in its
//    own named message rather than as new fields in ConfigSyncPackage, because that
//    payload is positional and size-checked: growing it would make every older client
//    refuse the whole package (puck scale, FreeBlade, wrap status) over a pad setting.
//    A client that predates this message has no handler for it and keeps vanilla pads.
//
// Lives in DashFallMod, which is patched on every role, for the reason spelled out on
// PlayerLegPadPatch: a patch that only exists on clients leaves the server on vanilla
// colliders.

using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace DashFallMod
{
    [HarmonyPatch]
    public static class GoaliePadScale
    {
        public const string MessageName = "CPT_sync_padscale";

        // Three floats. Positional like ConfigSyncPackage, so size-checked the same way.
        public const int WireSizeBytes = 3 * 4;

        /// <summary>
        /// Bounds on the FINAL per-axis factor (uniform times per-axis).
        ///
        /// Zero or negative collapses or mirrors the collider, which PhysX either rejects
        /// or turns inside out, and a pad a few centimetres thick lets a fast puck pass
        /// through between two physics steps. The ceiling is only there so a typo (40
        /// for 4.0) cannot fill the crease with one collider.
        /// </summary>
        public const float MinAxis = 0.1f;
        public const float MaxAxis = 4f;

        private sealed class Entry
        {
            public PlayerLegPad LegPad;
            public Transform Pad;
            public string BoxSource;
            public Vector3 BaseScale;     // prefab localScale, captured before we touch it
            public bool HasBox;
            public Vector3 BoxCenter;     // pad-local bounds of everything solid under the pad
            public Vector3 BoxExtents;
        }

        private static readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();

        // What the server last told this client. Session scoped, see ResetSynced.
        private static Vector3 _synced = Vector3.one;

        private static Vector3 _current = Vector3.one;
        private static bool _scaled;        // _current != (1,1,1): the Update postfix has work to do
        private static bool _loggedDiag;
        private static bool _warnedSize;

        // ------------------------------------------------------------------ scale

        private static float ClampAxis(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 1f;
            return Mathf.Clamp(v, MinAxis, MaxAxis);
        }

        private static Vector3 ClampVector(Vector3 v) =>
            new Vector3(ClampAxis(v.x), ClampAxis(v.y), ClampAxis(v.z));

        /// <summary>The final, clamped scale a config asks for.</summary>
        public static Vector3 Compose(CompetitiveAdjustments.CompTweaksConfig c)
        {
            if (c == null) return Vector3.one;
            return ClampVector(new Vector3(
                c.GoaliePadScale * c.GoaliePadScaleX,
                c.GoaliePadScale * c.GoaliePadScaleY,
                c.GoaliePadScale * c.GoaliePadScaleZ));
        }

        /// <summary>
        /// True when this server's config asks for pads that are not vanilla sized. Read
        /// from the config rather than from _current, which is only refreshed when a pad
        /// spawns or the config is applied. See SharedConstants.GOALIE_PAD_SCALE_BUILD.
        /// </summary>
        public static bool ServerActive =>
            Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective) != Vector3.one;

        /// <summary>
        /// A server (dedicated or host) reads its own config. Everything else uses what
        /// the server sent, and vanilla until it has: a client must never size its pads
        /// from its own local config file.
        /// </summary>
        private static Vector3 Resolve()
        {
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsServer)
                return Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective);
            return _synced;
        }

        private static void RefreshCurrent()
        {
            _current = Resolve();
            _scaled = _current != Vector3.one;
        }

        // ------------------------------------------------------------------ pads

        [HarmonyPatch(typeof(PlayerLegPad), "Awake")]
        [HarmonyPostfix]
        public static void Awake_Postfix(PlayerLegPad __instance)
        {
            try
            {
                if (__instance == null) return;
                Transform pad = __instance.transform;

                var e = new Entry { LegPad = __instance, Pad = pad, BaseScale = pad.localScale };
                e.HasBox = TryComputeLocalBox(pad, out e.BoxCenter, out e.BoxExtents, out e.BoxSource);
                _entries[__instance.GetInstanceID()] = e;

                RefreshCurrent();
                Apply(e);
                if (_scaled) LogDiagnosticsOnce(e);
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad scale: could not set up a pad: " + ex.Message);
            }
        }

        [HarmonyPatch(typeof(PlayerLegPad), "OnDestroy")]
        [HarmonyPostfix]
        public static void OnDestroy_Postfix(PlayerLegPad __instance)
        {
            if (__instance != null) _entries.Remove(__instance.GetInstanceID());
        }

        /// <summary>
        /// Runs after vanilla has written this frame's localPosition and localRotation,
        /// and after the dash extend and stance prefixes have had their say, so the
        /// shift is computed from the pose the pad actually ends the frame in.
        /// </summary>
        [HarmonyPatch(typeof(PlayerLegPad), "Update")]
        [HarmonyPostfix]
        public static void Update_Postfix(PlayerLegPad __instance)
        {
            if (!_scaled) return;
            if (!_entries.TryGetValue(__instance.GetInstanceID(), out Entry e)) return;

            Transform pad = e.Pad;
            if (pad == null) return;

            // Hold the scale, not just set it once. Nothing in the game or this mod is
            // known to write a pad's scale, but a pad that silently went back to prefab
            // size on one peer is a collider that no longer matches what the other draws,
            // and that costs one comparison a frame to rule out.
            Vector3 target = Vector3.Scale(e.BaseScale, _current);
            if (pad.localScale != target) pad.localScale = target;

            if (!e.HasBox) return;

            // The parent's up axis, seen from inside the pad. The game measures the ice
            // along the parent's up, so that is the axis "lowest point" is taken on.
            Vector3 up = Quaternion.Inverse(pad.localRotation) * Vector3.up;

            float lift = LowestPoint(up, e.BaseScale, e) - LowestPoint(up, pad.localScale, e);
            if (lift == 0f || float.IsNaN(lift)) return;

            Vector3 p = pad.localPosition;
            p.y += lift;
            pad.localPosition = p;
        }

        /// <summary>
        /// Height of the lowest corner of the pad's solid bounds above its pivot, in
        /// parent units, for a given localScale. <paramref name="up"/> is the parent's
        /// up axis expressed in pad space.
        /// </summary>
        private static float LowestPoint(Vector3 up, Vector3 scale, Entry e)
        {
            float ax = up.x * scale.x, ay = up.y * scale.y, az = up.z * scale.z;
            return ax * e.BoxCenter.x + ay * e.BoxCenter.y + az * e.BoxCenter.z
                 - (Mathf.Abs(ax) * e.BoxExtents.x + Mathf.Abs(ay) * e.BoxExtents.y + Mathf.Abs(az) * e.BoxExtents.z);
        }

        private static void Apply(Entry e)
        {
            if (e.Pad == null) return;
            Vector3 target = Vector3.Scale(e.BaseScale, _current);
            if (e.Pad.localScale != target) e.Pad.localScale = target;
        }

        /// <summary>
        /// Re-reads the scale and pushes it onto every live pad. Called when a server
        /// applies its config (/reload, the admin editor) and when a client's sync lands,
        /// which is normally after the pads have already run Awake.
        /// </summary>
        public static void ReapplyAll()
        {
            RefreshCurrent();

            List<int> dead = null;
            foreach (var kv in _entries)
            {
                if (kv.Value.Pad == null)   // Unity null: destroyed without OnDestroy reaching us
                {
                    (dead ?? (dead = new List<int>())).Add(kv.Key);
                    continue;
                }
                Apply(kv.Value);
                // A client normally gets here, not through Awake: its pads exist before
                // the sync that sizes them arrives.
                if (_scaled) LogDiagnosticsOnce(kv.Value);
            }
            if (dead != null)
                foreach (int id in dead) _entries.Remove(id);
        }

        // ------------------------------------------------------------------ bounds

        /// <summary>
        /// Bounds of everything solid under the pad, in the pad's own local space.
        ///
        /// Pad-local coordinates of a child do not change when the pad's own scale does,
        /// so this is measured once and stays valid for every scale applied afterwards.
        /// Colliders are used ahead of render meshes on purpose: they are what must not
        /// sink into the ice, and they are the one thing a headless server and a client
        /// are guaranteed to share, so both sides derive the same shift.
        /// </summary>
        private static bool TryComputeLocalBox(Transform pad, out Vector3 center, out Vector3 extents, out string source)
        {
            center = Vector3.zero;
            extents = Vector3.zero;
            source = "none";

            Matrix4x4 toPad = pad.worldToLocalMatrix;
            bool any = false;
            Vector3 min = Vector3.zero, max = Vector3.zero;

            foreach (Collider col in pad.GetComponentsInChildren<Collider>(true))
            {
                if (col == null || col.isTrigger) continue;
                if (!TryGetShapeBounds(col, out Bounds b)) continue;
                Encapsulate(toPad * col.transform.localToWorldMatrix, b, ref any, ref min, ref max);
            }
            if (any) source = "colliders";

            if (!any)
            {
                foreach (MeshFilter mf in pad.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf == null || mf.sharedMesh == null) continue;
                    Encapsulate(toPad * mf.transform.localToWorldMatrix, mf.sharedMesh.bounds, ref any, ref min, ref max);
                }
                if (any) source = "render meshes";
            }

            if (!any) return false;

            center = (min + max) * 0.5f;
            extents = (max - min) * 0.5f;
            return true;
        }

        private static bool TryGetShapeBounds(Collider col, out Bounds b)
        {
            b = default;
            switch (col)
            {
                case BoxCollider box:
                    b = new Bounds(box.center, box.size);
                    return true;
                case SphereCollider sphere:
                    b = new Bounds(sphere.center, Vector3.one * (sphere.radius * 2f));
                    return true;
                case CapsuleCollider capsule:
                {
                    float d = capsule.radius * 2f;
                    Vector3 size = new Vector3(d, d, d);
                    size[Mathf.Clamp(capsule.direction, 0, 2)] = Mathf.Max(capsule.height, d);
                    b = new Bounds(capsule.center, size);
                    return true;
                }
                case MeshCollider mesh:
                    if (mesh.sharedMesh == null) return false;
                    b = mesh.sharedMesh.bounds;
                    return true;
                default:
                    return false;
            }
        }

        private static void Encapsulate(Matrix4x4 m, Bounds b, ref bool any, ref Vector3 min, ref Vector3 max)
        {
            Vector3 c = b.center, x = b.extents;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = m.MultiplyPoint3x4(new Vector3(
                    c.x + ((i & 1) == 0 ? -x.x : x.x),
                    c.y + ((i & 2) == 0 ? -x.y : x.y),
                    c.z + ((i & 4) == 0 ? -x.z : x.z)));
                if (!any) { min = max = corner; any = true; }
                else { min = Vector3.Min(min, corner); max = Vector3.Max(max, corner); }
            }
        }

        /// <summary>
        /// One line, the first time a pad is actually scaled. The pad prefab lives in an
        /// asset bundle, so which local axis is its height and where its colliders sit
        /// cannot be read from code; this is where an operator finds out.
        /// </summary>
        private static void LogDiagnosticsOnce(Entry e)
        {
            if (_loggedDiag) return;
            _loggedDiag = true;

            try
            {
                Transform pad = e.Pad;
                int solid = 0, layers = 0;
                foreach (Collider col in pad.GetComponentsInChildren<Collider>(true))
                {
                    if (col == null || col.isTrigger) continue;
                    solid++;
                    layers |= 1 << col.gameObject.layer;
                }

                CompetitiveAdjustments.ConfigManager.Log(
                    $"Goalie pad scale {_current} applied. Pad '{pad.name}': prefab scale {e.BaseScale}, " +
                    $"{solid} solid collider(s), local size {e.BoxExtents * 2f} measured from {e.BoxSource}. " +
                    "The largest of the three size numbers is the pad's long axis.");

                if (solid == 0)
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "Goalie pad scale: no collider found under the leg pad object, so only the visible pad is " +
                        "resized and the puck still meets a vanilla sized pad.");
                if (!e.HasBox)
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "Goalie pad scale: the pad's bounds could not be measured, so it is scaled about its pivot " +
                        "with no ice correction and a larger pad can sink into the ice.");

                // The game finds the ice with a ray cast down from above the pad. If that
                // ray can see the pad's own layer, a grown pad can be mistaken for ice.
                var maskField = AccessTools.Field(typeof(PlayerLegPad), "raycastLayerMask");
                if (maskField != null && maskField.GetValue(e.LegPad) is LayerMask mask && (mask.value & layers) != 0)
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "Goalie pad scale: the pad's ice ray cast includes the layer its own colliders are on. " +
                        "Enlarged pads may read each other as ice and ride up; report this if pads float.");
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad scale: diagnostics failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ sync

        /// <summary>Server to one client. Sent beside every CPT_sync_config.</summary>
        public static void ServerSend(CustomMessagingManager cmm, ulong targetId)
        {
            var nm = NetworkManager.Singleton;
            if (cmm == null || nm == null || !nm.IsServer) return;

            try
            {
                Vector3 s = Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective);
                using (var writer = new FastBufferWriter(WireSizeBytes, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe(s.x);
                    writer.WriteValueSafe(s.y);
                    writer.WriteValueSafe(s.z);
                    cmm.SendNamedMessage(MessageName, targetId, writer);
                }
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad scale sync send failed: " + ex.Message);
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
            // Server to client only. Without this any client could resize everyone's pads
            // on a host, whose own client handler is registered too.
            if (senderId != NetworkManager.ServerClientId) return;

            int available = reader.Length - reader.Position;
            if (available != WireSizeBytes)
            {
                if (!_warnedSize)
                {
                    _warnedSize = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        $"Ignoring goalie pad scale sync: payload is {available} bytes, expected {WireSizeBytes}. " +
                        "The server is running a different CompetitiveAdjustments build; pads stay vanilla sized here.");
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
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie pad scale sync receive failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Forget the last server's pads. The next server may be vanilla, or a build that
        /// never sends this message, and must not inherit them.
        /// </summary>
        public static void ResetSynced()
        {
            _synced = Vector3.one;
            ReapplyAll();
        }
    }
}
