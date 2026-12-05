// File: Slash.cs
// Slash: how much one stick can move another, by where along the shaft it hits it.
//
//   knob (butt end)                middle                         blade
//   |===== cannot be moved =====|///// ramps up /////|===== vanilla =====|
//   0            SlashImmovableUntil        SlashVanillaFrom              1
//
// A stick struck near its knob does not move at all. From SlashImmovableUntil the
// effect of the hit grows in a straight line, and from SlashVanillaFrom (the middle of
// the stick by default) down to the blade the collision is untouched.
//
// It is done with PhysX contact modification: for each stick-on-stick contact, the
// struck stick's inverse mass and inverse inertia are scaled by that 0..1 factor for
// that contact only. Zero makes it infinitely heavy as far as the other stick is
// concerned, so the hit cannot translate or rotate it, while its owner still moves it
// freely. Each stick in a contact gets its own factor from where IT was touched.
//
// Server only: stick physics is simulated on the server and replicated, so there is
// nothing for a client to do and nothing to sync.
//
// Not to be confused with HighSticking (src/StickAnglePatch.cs), which lets a player
// raise their own stick further and has nothing to do with collisions.

using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class Slash
    {
        /// <summary>Where one stick is this tick, reduced to what the contact callback needs.</summary>
        private sealed class StickInfo
        {
            public Stick Stick;
            public EntityId[] ColliderIds;

            // Fixed at registration, in the stick's own space.
            public Vector3 KnobLocal;
            public Vector3 TipLocal;

            // Refreshed every physics tick, in world space.
            public Vector3 Knob;
            public Vector3 Axis;          // knob -> blade tip
            public float AxisSqrLength;
            public bool HasPose;
        }

        // The contact callback is handed collider IDs and may not run on the main thread,
        // so it never touches a Unity object: everything it reads is in these two maps,
        // written from FixedUpdate before the simulation step that raises the callback.
        private static readonly Dictionary<EntityId, StickInfo> _byCollider = new Dictionary<EntityId, StickInfo>();
        private static readonly Dictionary<EntityId, StickInfo> _byStick = new Dictionary<EntityId, StickInfo>();

        // Copied out of the config each tick for the same reason.
        private static volatile bool _active;
        private static float _immovableUntil;
        private static float _vanillaFrom;

        private static bool _subscribed;

        // A stick Register could not take: when Snapshot may try it again, and whether
        // the reason has been logged. Without these a stick that cannot be measured was
        // re-registered (a GetComponentsInChildren and an error line) on every physics
        // tick for as long as it lived.
        private static readonly Dictionary<EntityId, float> _retryRegisterAt = new Dictionary<EntityId, float>();
        private static readonly HashSet<EntityId> _loggedUnmeasurable = new HashSet<EntityId>();
        private const float RegisterRetrySeconds = 1f;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        /// <summary>
        /// How much of a hit gets through at a point along the stick: 0 at the knob end,
        /// 1 from <paramref name="vanillaFrom"/> onwards. <paramref name="t"/> runs from
        /// 0 (knob) to 1 (blade tip).
        /// </summary>
        public static float Movability(float t, float immovableUntil, float vanillaFrom)
        {
            // Immovable is checked first so it wins where the two zones meet: with
            // immovableUntil at 1 the whole stick, blade tip included, cannot be moved.
            if (t <= immovableUntil) return 0f;
            if (t >= vanillaFrom) return 1f;
            return (t - immovableUntil) / (vanillaFrom - immovableUntil);
        }

        // ── registration ────────────────────────────────────────────────────

        internal static void Register(Stick stick)
        {
            if (stick == null || stick.Rigidbody == null || !IsServer) return;
            Unregister(stick);

            var colliders = new List<Collider>();
            foreach (var c in stick.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger || c.attachedRigidbody != stick.Rigidbody) continue;
                colliders.Add(c);
            }
            if (colliders.Count == 0) return;

            if (!TryMeasure(stick, colliders, out Vector3 knobLocal, out Vector3 tipLocal))
            {
                if (_loggedUnmeasurable.Add(stick.GetEntityId()))
                    PluginCore.LogError("Slash: could not measure a stick, so slash does not apply to it.");
                return;
            }

            var info = new StickInfo
            {
                Stick = stick,
                KnobLocal = knobLocal,
                TipLocal = tipLocal,
                ColliderIds = new EntityId[colliders.Count],
            };
            for (int i = 0; i < colliders.Count; i++)
            {
                // Without this flag PhysX never offers the pair for modification.
                colliders[i].hasModifiableContacts = true;
                info.ColliderIds[i] = colliders[i].GetEntityId();
                _byCollider[info.ColliderIds[i]] = info;
            }
            _byStick[stick.GetEntityId()] = info;

            Subscribe();
        }

        /// <summary>Unregister, and drop the retry bookkeeping too. For a stick that is going away.</summary>
        internal static void Forget(Stick stick)
        {
            if (stick == null) return;
            Unregister(stick);
            _retryRegisterAt.Remove(stick.GetEntityId());
            _loggedUnmeasurable.Remove(stick.GetEntityId());
        }

        internal static void Unregister(Stick stick)
        {
            if (stick == null) return;
            if (!_byStick.TryGetValue(stick.GetEntityId(), out var info)) return;

            _byStick.Remove(stick.GetEntityId());
            foreach (EntityId id in info.ColliderIds)
            {
                if (_byCollider.TryGetValue(id, out var owner) && owner == info) _byCollider.Remove(id);
            }
        }

        /// <summary>
        /// Finds the two ends of the stick: the knob and the tip of the blade, on the
        /// line that runs from the shaft handle to the blade handle. The handles are
        /// where the game holds the stick, not where it ends, so the ends are taken from
        /// how far the colliders actually reach along that line.
        /// </summary>
        private static bool TryMeasure(Stick stick, List<Collider> colliders, out Vector3 knobLocal, out Vector3 tipLocal)
        {
            knobLocal = tipLocal = Vector3.zero;

            Vector3 origin = stick.ShaftHandleLocalPosition;
            Vector3 toBlade = stick.BladeHandleLocalPosition - origin;
            if (toBlade.sqrMagnitude < 1e-6f) return false;
            Vector3 dir = toBlade.normalized;

            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (var c in colliders)
            {
                if (!TryLocalBounds(c, out Bounds b)) continue;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = b.center + Vector3.Scale(b.extents,
                        new Vector3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f));
                    Vector3 inStick = stick.transform.InverseTransformPoint(c.transform.TransformPoint(corner));
                    float along = Vector3.Dot(inStick - origin, dir);
                    if (along < min) min = along;
                    if (along > max) max = along;
                }
            }
            if (float.IsInfinity(min) || max - min < 0.05f) return false;

            knobLocal = origin + dir * min;
            tipLocal = origin + dir * max;
            return true;
        }

        // A collider's bounds in its own space. Collider.bounds is world-space and
        // axis-aligned, which would smear the length of a stick held at an angle.
        private static bool TryLocalBounds(Collider c, out Bounds bounds)
        {
            switch (c)
            {
                case MeshCollider mesh when mesh.sharedMesh != null:
                    bounds = mesh.sharedMesh.bounds;
                    return true;
                case BoxCollider box:
                    bounds = new Bounds(box.center, box.size);
                    return true;
                case SphereCollider sphere:
                    bounds = new Bounds(sphere.center, Vector3.one * (sphere.radius * 2f));
                    return true;
                case CapsuleCollider capsule:
                    Vector3 size = Vector3.one * (capsule.radius * 2f);
                    size[capsule.direction] = Mathf.Max(capsule.height, capsule.radius * 2f);
                    bounds = new Bounds(capsule.center, size);
                    return true;
                default:
                    bounds = default;
                    return false;
            }
        }

        // ── per tick ────────────────────────────────────────────────────────

        internal static void Snapshot(Stick stick)
        {
            // Read the config here, on the main thread, once per stick per tick. Cheap,
            // and it means a live edit in the admin editor applies on the next tick.
            var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;
            bool active = cfg != null && cfg.SlashDisabled && IsServer;
            if (active)
            {
                // SlashImmovableUntil is taken as written, and SlashVanillaFrom gives way
                // to it. It used to be the other way round: the immovable zone was clamped
                // to stop just short of SlashVanillaFrom, so setting it to 1.0 with the
                // default 0.5 still left the lower half of the stick vanilla.
                float immovableUntil = Mathf.Clamp01(cfg.SlashImmovableUntil);
                _immovableUntil = immovableUntil;
                _vanillaFrom = Mathf.Max(Mathf.Clamp01(cfg.SlashVanillaFrom), immovableUntil);
            }
            _active = active;
            if (!active) return;

            EntityId stickId = stick.GetEntityId();
            if (!_byStick.TryGetValue(stickId, out var info))
            {
                // A stick that spawned before the server role was known, or before the
                // feature was switched on. Tried again at intervals rather than every
                // tick, in case whatever stopped it (no colliders yet) has changed.
                if (_retryRegisterAt.TryGetValue(stickId, out float retryAt) && Time.fixedTime < retryAt) return;

                Register(stick);
                if (!_byStick.TryGetValue(stickId, out info))
                {
                    _retryRegisterAt[stickId] = Time.fixedTime + RegisterRetrySeconds;
                    return;
                }
                _retryRegisterAt.Remove(stickId);
            }

            Transform t = stick.transform;
            info.Knob = t.TransformPoint(info.KnobLocal);
            info.Axis = t.TransformPoint(info.TipLocal) - info.Knob;
            info.AxisSqrLength = info.Axis.sqrMagnitude;
            info.HasPose = info.AxisSqrLength > 1e-6f;
        }

        // ── contact modification ────────────────────────────────────────────

        private static void Subscribe()
        {
            if (_subscribed) return;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModify;
            _subscribed = true;
        }

        internal static void Unsubscribe()
        {
            if (_subscribed)
            {
                Physics.ContactModifyEvent -= OnContactModify;
                Physics.ContactModifyEventCCD -= OnContactModify;
                _subscribed = false;
            }
            _active = false;
            _byCollider.Clear();
            _byStick.Clear();
            _retryRegisterAt.Clear();
            _loggedUnmeasurable.Clear();
        }

        /// <summary>
        /// Puts this handler back at the end of the contact-modify chain.
        ///
        /// UtilObj.ModificationEvent (UsePhysicsModificationEvents) ASSIGNS mass scales
        /// to stick-on-stick pairs, where this one MULTIPLIES them. Handlers run in the
        /// order they subscribed, so the multiply only survives if it comes last.
        /// Called whenever the other handler (re)subscribes.
        /// </summary>
        internal static void MoveToEndOfContactChain()
        {
            if (!_subscribed) return;
            Physics.ContactModifyEvent -= OnContactModify;
            Physics.ContactModifyEventCCD -= OnContactModify;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModify;
        }

        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs)
        {
            if (!_active) return;

            try
            {
                float immovableUntil = _immovableUntil;
                float vanillaFrom = _vanillaFrom;

                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    int count = pair.contactCount;
                    if (count == 0) continue;

                    if (!_byCollider.TryGetValue(pair.colliderEntityId, out var a)) continue;
                    if (!_byCollider.TryGetValue(pair.otherColliderEntityId, out var b)) continue;
                    if (a == b || !a.HasPose || !b.HasPose) continue;

                    // One mass scale per pair, so a contact patch counts as its centre.
                    Vector3 point = Vector3.zero;
                    for (int j = 0; j < count; j++) point += pair.GetPoint(j);
                    point /= count;

                    float scaleA = Movability(Along(a, point), immovableUntil, vanillaFrom);
                    float scaleB = Movability(Along(b, point), immovableUntil, vanillaFrom);
                    if (scaleA >= 1f && scaleB >= 1f) continue;

                    ModifiableMassProperties mass = pair.massProperties;
                    mass.inverseMassScale *= scaleA;
                    mass.inverseInertiaScale *= scaleA;
                    mass.otherInverseMassScale *= scaleB;
                    mass.otherInverseInertiaScale *= scaleB;
                    pair.massProperties = mass;
                }
            }
            catch
            {
                // A physics callback must never throw into the solver.
            }
        }

        // Position of a world point along a stick: 0 at the knob, 1 at the blade tip.
        private static float Along(StickInfo s, Vector3 worldPoint) =>
            Mathf.Clamp01(Vector3.Dot(worldPoint - s.Knob, s.Axis) / s.AxisSqrLength);
    }

    // Low priority so this runs after StickPatch's postfix, which may add the mid-stick
    // BoxCollider that also has to be registered.
    [HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
    [HarmonyPriority(Priority.Low)]
    public static class SlashStickSpawnPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance)
        {
            try { Slash.Register(__instance); }
            catch (Exception e) { PluginCore.LogError("Slash register failed: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(Stick), nameof(Stick.OnNetworkDespawn))]
    public static class SlashStickDespawnPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance) => Slash.Forget(__instance);
    }

    [HarmonyPatch(typeof(Stick), "FixedUpdate")]
    public static class SlashStickFixedUpdatePatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance)
        {
            if (__instance != null) Slash.Snapshot(__instance);
        }
    }
}
