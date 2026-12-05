// File: CompetitiveSkating.BodyContacts.cs
// Server half of CompetitiveSkating: how skaters collide with each other.
//
// The skating model lets skaters carry more speed than vanilla, and a vanilla body
// collision at that speed stops both players dead. Two adjustments, both through
// PhysX contact modification so the solver does the work:
//   - Softened hits: in a real ram, the skater being hit is made lighter for that
//     contact, so they are moved rather than acting as a wall.
//   - Rear bumps: catching an opponent from behind is not a ram. Speed is passed on
//     to them instead (BodyContactRecorder.RearBump).
// A fallen skater is made heavy and frictionless, so skating into one does not launch
// them, except for a fast dive, which is left alone so it can still trip.
//
// Ported from the standalone CompetitiveSkating plugin (v1041), unchanged in behaviour.

using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace CompetitiveSkatingMod
{
    /// <summary>Sits on each tracked skater body and notes who it last touched.</summary>
    public class BodyContactRecorder : MonoBehaviour
    {
        public PlayerBodyV2 Body;
        public float LastContactTime = -10f;
        public PlayerBodyV2 LastOther;

        private float _lastRearBump = -10f;
        public float LastRearBumpTime => _lastRearBump;

        private static PlayerBodyV2 OtherBody(Collision c)
        {
            if (c == null) return null;
            if (c.rigidbody != null && c.rigidbody.TryGetComponent<PlayerBodyV2>(out var body)) return body;
            return c.gameObject != null ? c.gameObject.GetComponentInParent<PlayerBodyV2>() : null;
        }

        private void OnCollisionStay(Collision c) => Touch(c);

        private void OnCollisionEnter(Collision c)
        {
            Touch(c);
            RearBump(c);
        }

        private void Touch(Collision c)
        {
            var other = OtherBody(c);
            if (other == null || other == Body) return;
            LastContactTime = Time.fixedTime;
            LastOther = other;
        }

        // Body is the skater in front; the other skater caught them from behind.
        private void RearBump(Collision c)
        {
            if (!Skating.ServerActive) return;
            var cfg = Skating.Cfg;
            if (!cfg.RearBumpTransfer || Body == null || Body.Rigidbody == null || c == null) return;
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
            if (Time.fixedTime - _lastRearBump < 0.25f) return;

            var other = OtherBody(c);
            if (other == null || other == Body || other.Rigidbody == null) return;
            if (Body.Player == null || other.Player == null) return;
            if (Body.Player.Role == PlayerRole.Goalie || other.Player.Role == PlayerRole.Goalie) return;
            if (Body.Player.Team == other.Player.Team) return;
            if (Body.HasSlipped || Body.HasFallen || other.HasSlipped || other.HasFallen) return;
            if (!Body.IsGrounded || !other.IsGrounded) return;
            if (!BodyContacts.TryGetSnapshot(Body, out var myVelocity)) return;
            if (!BodyContacts.TryGetSnapshot(other, out var theirVelocity)) return;

            Vector3 toMe = Body.Rigidbody.position - other.Rigidbody.position;
            toMe.y = 0f;
            if (toMe.sqrMagnitude < 0.0001f) return;
            toMe.Normalize();

            if (!BodyContacts.IsRearBump(myVelocity, toMe)) return;

            float closing = Vector3.Dot(theirVelocity - myVelocity, toMe);
            if (closing <= 0.3f) return;

            float gain = Mathf.Min(Mathf.Clamp01(cfg.RearBumpElasticity) * closing * 0.5f,
                                   Mathf.Max(0f, cfg.RearBumpMaxGain));
            _lastRearBump = Time.fixedTime;
            Body.Rigidbody.AddForce(toMe * gain, ForceMode.VelocityChange);
            if (!other.Rigidbody.isKinematic)
                other.Rigidbody.AddForce(-toMe * gain, ForceMode.VelocityChange);
        }
    }

    public static class BodyContacts
    {
        // All keyed by instance ID. The contact callback is handed collider IDs and has
        // no business calling into Unity objects, so everything it needs is snapshotted
        // here once per tick by Track().
        private static readonly Dictionary<EntityId, EntityId> ColliderOwner = new Dictionary<EntityId, EntityId>();
        private static readonly Dictionary<EntityId, Vector3> Vel = new Dictionary<EntityId, Vector3>();
        private static readonly Dictionary<EntityId, Vector3> Pos = new Dictionary<EntityId, Vector3>();
        private static readonly Dictionary<EntityId, bool> Down = new Dictionary<EntityId, bool>();
        private static readonly Dictionary<EntityId, BodyContactRecorder> Recorders = new Dictionary<EntityId, BodyContactRecorder>();

        private static bool _enabled;

        public static void Enable()
        {
            if (_enabled) return;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModify;
            _enabled = true;
        }

        public static void Disable()
        {
            if (!_enabled) return;
            Physics.ContactModifyEvent -= OnContactModify;
            Physics.ContactModifyEventCCD -= OnContactModify;
            _enabled = false;
            ColliderOwner.Clear();
            Vel.Clear();
            Pos.Clear();
            Down.Clear();
            Recorders.Clear();
        }

        /// <summary>Called once per physics tick for every live skater body (server).</summary>
        public static void Track(PlayerBodyV2 b)
        {
            if (b == null || b.Rigidbody == null) return;

            EntityId id = b.GetEntityId();
            if (!Vel.ContainsKey(id))
            {
                foreach (var collider in b.GetComponentsInChildren<Collider>(includeInactive: true))
                {
                    if (collider == null || collider.isTrigger || collider.attachedRigidbody != b.Rigidbody) continue;
                    collider.hasModifiableContacts = true;
                    ColliderOwner[collider.GetEntityId()] = id;
                }

                var recorder = b.GetComponent<BodyContactRecorder>();
                if (recorder == null) recorder = b.gameObject.AddComponent<BodyContactRecorder>();
                recorder.Body = b;
                Recorders[id] = recorder;
            }

            Vel[id] = b.Rigidbody.linearVelocity;
            Pos[id] = b.Rigidbody.position;
            Down[id] = b.HasFallen;
        }

        public static void Forget(PlayerBodyV2 b)
        {
            if (b == null) return;

            EntityId id = b.GetEntityId();
            Vel.Remove(id);
            Pos.Remove(id);
            Down.Remove(id);
            Recorders.Remove(id);
            foreach (var collider in b.GetComponentsInChildren<Collider>(includeInactive: true))
            {
                if (collider != null) ColliderOwner.Remove(collider.GetEntityId());
            }
        }

        public static bool TryGetSnapshot(PlayerBodyV2 b, out Vector3 vel)
        {
            vel = Vector3.zero;
            return b != null && Vel.TryGetValue(b.GetEntityId(), out vel);
        }

        internal static bool TryGetRecorder(PlayerBodyV2 b, out BodyContactRecorder recorder)
        {
            recorder = null;
            return b != null && Recorders.TryGetValue(b.GetEntityId(), out recorder) && recorder != null;
        }

        /// <summary>True when the victim was already moving away from the rammer.</summary>
        public static bool IsRearBump(Vector3 victimVelocity, Vector3 dirRammerToVictim)
        {
            var cfg = Skating.Cfg;
            if (!cfg.RearBumpTransfer) return false;

            victimVelocity.y = 0f;
            float speed = victimVelocity.magnitude;
            if (speed < cfg.RearBumpMinSpeed) return false;
            return Vector3.Dot(victimVelocity / speed, dirRammerToVictim) >= cfg.RearBumpDot;
        }

        public static bool InContact(PlayerBodyV2 b) =>
            TryGetRecorder(b, out var recorder)
            && Time.fixedTime - recorder.LastContactTime <= Time.fixedDeltaTime * 2f;

        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs)
        {
            // ColliderOwner is only ever filled on a server running the section, so on a
            // client, or with the section off from the start, every pair falls through
            // at the first lookup. The explicit check covers a section turned off live.
            if (ColliderOwner.Count == 0 || !CompetitiveAdjustments.ConfigManager.CompetitiveSkatingEnabled) return;
            var cfg = Skating.Cfg;
            if (!cfg.SoftenBodyHits) return;

            try
            {
                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    if (!ColliderOwner.TryGetValue(pair.colliderEntityId, out EntityId a)
                        || !ColliderOwner.TryGetValue(pair.otherColliderEntityId, out EntityId b)
                        || a == b || pair.contactCount == 0
                        || !Vel.TryGetValue(a, out var velA) || !Vel.TryGetValue(b, out var velB)
                        || !Pos.TryGetValue(a, out var posA) || !Pos.TryGetValue(b, out var posB))
                    {
                        continue;
                    }

                    Vector3 aToB = posB - posA;
                    aToB.y = 0f;
                    if (aToB.sqrMagnitude < 1E-06f) continue;
                    aToB.Normalize();

                    velA.y = 0f;
                    velB.y = 0f;
                    float aApproach = Vector3.Dot(velA, aToB);    // A's speed toward B
                    float bApproach = Vector3.Dot(velB, -aToB);   // B's speed toward A
                    float imbalance = aApproach - bApproach;      // > 0: A is the rammer
                    float closing = aApproach + bApproach;
                    float ramSpeed = Mathf.Min(Mathf.Abs(imbalance), closing);
                    float ram = Mathf.Clamp01((ramSpeed - cfg.RamSpeedMargin)
                                              / Mathf.Max(0.01f, cfg.RamSpeedFull - cfg.RamSpeedMargin));

                    Down.TryGetValue(a, out bool aDown);
                    Down.TryGetValue(b, out bool bDown);

                    if (aDown != bDown)
                    {
                        // One is on the ice. A fast dive into a standing skater is left
                        // to vanilla so it can trip them.
                        if ((aDown ? aApproach : bApproach) >= cfg.DiveTripSpeed) continue;

                        // Otherwise the standing skater barely budges the fallen one, and
                        // nothing grips or bounces.
                        float standingScale = Mathf.Clamp(cfg.FallenHitInverseMass, 0.02f, 1f);
                        ModifiableMassProperties mass = pair.massProperties;
                        if (aDown)
                        {
                            mass.inverseMassScale = 1f;
                            mass.otherInverseMassScale = standingScale;
                            mass.otherInverseInertiaScale = 0f;
                        }
                        else
                        {
                            mass.inverseMassScale = standingScale;
                            mass.inverseInertiaScale = 0f;
                            mass.otherInverseMassScale = 1f;
                        }
                        pair.massProperties = mass;
                        for (int j = 0; j < pair.contactCount; j++)
                        {
                            pair.SetBounciness(j, 0f);
                            pair.SetStaticFriction(j, 0f);
                            pair.SetDynamicFriction(j, 0f);
                        }
                        continue;
                    }

                    // A rear bump is handled by BodyContactRecorder, not softened here.
                    if (ram > 0f && (imbalance > 0f ? IsRearBump(velB, aToB) : IsRearBump(velA, -aToB)))
                        ram = 0f;

                    if (ram > 0f)
                    {
                        float victimScale = Mathf.Lerp(1f, Mathf.Clamp(cfg.RammedInverseMass, 0.05f, 1f), ram);
                        ModifiableMassProperties mass = pair.massProperties;
                        if (imbalance > 0f)
                        {
                            mass.inverseMassScale = 1f;
                            mass.otherInverseMassScale = victimScale;
                        }
                        else
                        {
                            mass.inverseMassScale = victimScale;
                            mass.otherInverseMassScale = 1f;
                        }
                        pair.massProperties = mass;
                    }
                }
            }
            catch
            {
                // A physics callback must never throw into the solver.
            }
        }
    }

    /// <summary>Stamps the time of a body-on-body hit for the skating model.</summary>
    [HarmonyPatch(typeof(PlayerBodyV2), "OnCollisionEnter")]
    public static class BodyHit_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerBodyV2 __instance, Collision collision)
        {
            if (!Skating.ServerActive) return;
            if (__instance == null || collision == null || collision.gameObject == null) return;
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
            if (!collision.gameObject.TryGetComponent<PlayerBodyV2>(out var other) || other == __instance) return;

            Mark(__instance);
            Mark(other);
        }

        private static void Mark(PlayerBodyV2 b)
        {
            if (SkatingMovement.TryGetState(b, out var state))
                state.LastBodyHitTime = Time.fixedTime;
        }
    }
}
