// File: StickAntiSlingshot.cs
// Anti-slingshot: a stick that was held by another player's stick or body comes back
// to its target at a bounded speed instead of snapping back and smacking the puck.
//
// Why it snaps. Every tick the game pulls the stick's two handles (shaft and blade)
// towards their targets with  force = gain x distance  (gain 500, with weak and heavily
// smoothed damping) and applies it as a direct velocity change:
//
//     Stick.Server_UpdatePidControllers   shaftHandleForce / bladeHandleForce = PID(handle, target)
//     Stick.Server_ApplyForces            AddForceAtPosition(force * dt, handle, VelocityChange)
//
// Nothing bounds that pull. A stick held a metre and a half from its target is a loaded
// spring, and the moment it slips free it leaves at tens of metres per second.
//
// A quick deliberate aim flick is the very same physics, so this is NOT a stick speed
// cap: that would weaken real shots. It only acts on a stick that has actually been
// held, and only on the pull along the line from each handle to its target:
//
//   1. Arm.    The stick touched another player's stick or body for
//              StickAntiSlingshotContactTime seconds. A passing clip does not arm it.
//              Nor does a stick contact in which Slash makes this stick immovable:
//              the other stick cannot hold it.
//   2. Limit.  While armed, each handle may close on its target at no more than a
//              return speed that depends on how far the stick still is from its target:
//              StickAntiSlingshotMaxSpeed at StickAntiSlingshotSlowdownDistance or more,
//              easing linearly down to StickAntiSlingshotMinSpeed at the target. So the
//              stick covers most of the way back quickly and arrives gently where the
//              player is aiming, which is where the puck usually is. The speed is
//              measured in the player's own frame so it works the same at a standstill
//              and at full skating speed. A target that is moving away (the player is
//              swinging) raises the allowance by that speed, so a deliberate swing still
//              tracks. Everything across that line is vanilla.
//   3. Disarm. The stick is free and either has arrived back at its target, or the
//              limiter has had nothing to do for a moment, or it has simply been free
//              for long enough to have come back. The last two matter because the
//              limiter also trims the player's own fast aiming: without them a player
//              who keeps moving the stick keeps the limiter busy, never disarms, and is
//              left with a slow stick long after the contact.
//
// Side effect: while still caught, the stick also pushes on whatever holds it with a
// bounded force, because the same pull is what presses it against the obstacle.
//
// The limiter hooks in between the two game methods above: it edits the two forces after
// the PID computed them and before they are applied.
//
// Server only: stick physics is simulated on the server and replicated, so there is
// nothing for a client to do and nothing to sync.

using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickAntiSlingshot
    {
        // The layers the stick layer is opened against for stick-body collision (see
        // PluginCore): the body capsule, and the mesh colliders used with ThinSkaterBodies.
        private const int BODY_LAYER = 8;
        private const int BODY_MESH_LAYER = 9;

        // A contact counts as current for this many ticks, so a stick chattering against
        // what holds it is still "touching".
        private const int CONTACT_GRACE_TICKS = 3;

        // Free, and nothing to limit, for this long: stand down.
        private const float DISARM_AFTER_IDLE_SECONDS = 0.2f;

        // Free and this close to the target: the spring is spent, stand down at once.
        private const float ARRIVED_DISTANCE = 0.1f;

        // Free for this long: stand down whatever the limiter is doing. Long enough for
        // a stick held at full reach to come back at the default speeds.
        private const float DISARM_AFTER_FREE_SECONDS = 0.5f;

        // Share of the speed error corrected per tick by each handle. Two handles act on
        // one stick, so a half each closes the gap in about a tick without overshooting.
        private const float CORRECTION_PER_TICK = 0.5f;

        private const float MIN_RETURN_SPEED = 0.5f;
        private const float MIN_SLOWDOWN_DISTANCE = 0.05f;
        private const float MIN_DISTANCE = 0.01f;

        private sealed class State
        {
            public int Tick;
            public int ContactTick = -1000;
            public float ContactTime;
            public bool Armed;
            public float IdleTime;
            public float FreeTime;

            // Where the targets were last tick, in the player's own frame.
            public bool HasTargets;
            public Vector3 BladeTargetLocal;
            public Vector3 ShaftTargetLocal;
        }

        private static readonly Dictionary<EntityId, State> _states = new Dictionary<EntityId, State>();

        private static bool _loggedError;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        private static bool Enabled
        {
            get
            {
                var cfg = PluginCore.config;
                return cfg != null && cfg.EnableStickAntiSlingshot;
            }
        }

        // ── contact ─────────────────────────────────────────────────────────

        /// <summary>
        /// Called for every collider pair the stick is resting on this tick. Notes the
        /// tick when the other side is another player's stick or body.
        /// </summary>
        internal static void OnContact(Stick stick, Collision collision)
        {
            if (collision == null || !Enabled || !IsServer) return;

            // No state yet means the limiter has not run for this stick, so there is no
            // tick to stamp. It will exist by the next contact.
            if (!_states.TryGetValue(stick.GetEntityId(), out State state)) return;

            if (!IsOtherPlayerContact(stick, collision.collider)) return;

            state.ContactTick = state.Tick;
        }

        /// <summary>
        /// Whether <paramref name="other"/>, a collider the stick is touching, is another
        /// player's stick or body: the things that can hold a stick back. Also read by
        /// StickMomentumFlex.
        /// </summary>
        internal static bool IsOtherPlayerContact(Stick stick, Collider other)
        {
            if (other == null) return false;

            int layer = other.gameObject.layer;
            if (layer == BODY_LAYER || layer == BODY_MESH_LAYER)
            {
                // The mod tells a stick to ignore its own player's body, but those pairs
                // are only re-applied twice a second, and Unity drops one whenever a
                // collider is disabled and enabled again. A dropped pair must not count.
                return !IsOwnBody(stick, other);
            }

            // Anything else that is not a stick (ice, boards, goal frame, puck) is not
            // what this is about.
            if (layer != StickOnBodyCollisions.STICK_LAYER) return false;

            // Slash (SlashDisabled) makes this stick immovable to every stick on it,
            // so nothing is holding it back and there is no spring to bound. Arming
            // here capped the stick's own speed for as long as it leaned on the other
            // stick: it could no longer push its knob through, and the two stayed
            // locked together. The stick on the other side of the contact is touched
            // where it can be moved, so it still arms. For the same reason such a
            // contact does not empty this stick's swing in StickMomentumFlex.
            return !Slash.ImmovableToEveryStickTouchingIt(stick);
        }

        internal static bool IsOwnBody(Stick stick, Collider other)
        {
            PlayerBody body = stick.PlayerBody;
            if (body == null) return false;

            Rigidbody otherRigidbody = other.attachedRigidbody;
            if (otherRigidbody != null && otherRigidbody == body.Rigidbody) return true;

            // The mesh colliders do not necessarily sit under the PlayerBody.
            Transform t = other.transform;
            if (t.IsChildOf(body.transform)) return true;

            PlayerMesh mesh = body.PlayerMesh;
            return mesh != null && t.IsChildOf(mesh.transform);
        }

        // ── per tick ────────────────────────────────────────────────────────

        /// <summary>
        /// Runs after the game computed this tick's two handle forces and before it applies
        /// them. May reduce either force along its handle-to-target line; never adds pull.
        /// </summary>
        internal static void Limit(Stick stick, float dt, ref Vector3 shaftHandleForce, ref Vector3 bladeHandleForce)
        {
            // Read the config here, once per stick per tick, so a live edit in the admin
            // editor or a /reload applies on the next tick.
            var cfg = PluginCore.config;
            if (cfg == null || !cfg.EnableStickAntiSlingshot)
            {
                if (_states.Count > 0) _states.Clear();
                return;
            }

            if (!IsServer || !(dt > 0f)) return;

            Rigidbody stickRigidbody = stick.Rigidbody;
            PlayerBody body = stick.PlayerBody;
            StickPositioner positioner = stick.StickPositioner;
            if (stickRigidbody == null || body == null || positioner == null) return;

            Rigidbody bodyRigidbody = body.Rigidbody;
            if (bodyRigidbody == null) return;

            EntityId id = stick.GetEntityId();
            if (!_states.TryGetValue(id, out State state))
            {
                state = new State();
                _states[id] = state;
            }
            state.Tick++;

            // Written this way round so a NaN in the config falls back too.
            float maxSpeed = cfg.StickAntiSlingshotMaxSpeed;
            if (!(maxSpeed >= MIN_RETURN_SPEED)) maxSpeed = MIN_RETURN_SPEED;
            float minSpeed = cfg.StickAntiSlingshotMinSpeed;
            if (!(minSpeed >= MIN_RETURN_SPEED)) minSpeed = MIN_RETURN_SPEED;
            if (minSpeed > maxSpeed) minSpeed = maxSpeed;
            float slowdownDistance = cfg.StickAntiSlingshotSlowdownDistance;
            if (!(slowdownDistance >= MIN_SLOWDOWN_DISTANCE)) slowdownDistance = MIN_SLOWDOWN_DISTANCE;
            float armAfter = cfg.StickAntiSlingshotContactTime;
            if (!(armAfter >= 0f)) armAfter = 0f;

            Vector3 bladeTarget = positioner.BladeTargetPosition;
            Vector3 shaftTarget = positioner.ShaftTargetPosition;

            // How fast each target is moving in the player's own frame, i.e. because the
            // player is aiming, not because they are skating or turning.
            Transform bodyTransform = bodyRigidbody.transform;
            Vector3 bladeTargetLocal = bodyTransform.InverseTransformPoint(bladeTarget);
            Vector3 shaftTargetLocal = bodyTransform.InverseTransformPoint(shaftTarget);
            Vector3 bladeTargetVelocity = Vector3.zero;
            Vector3 shaftTargetVelocity = Vector3.zero;
            if (state.HasTargets)
            {
                bladeTargetVelocity = bodyTransform.TransformVector(bladeTargetLocal - state.BladeTargetLocal) / dt;
                shaftTargetVelocity = bodyTransform.TransformVector(shaftTargetLocal - state.ShaftTargetLocal) / dt;
            }
            state.BladeTargetLocal = bladeTargetLocal;
            state.ShaftTargetLocal = shaftTargetLocal;
            state.HasTargets = true;

            bool touching = state.Tick - state.ContactTick <= CONTACT_GRACE_TICKS;
            state.ContactTime = touching ? state.ContactTime + dt : 0f;

            if (!state.Armed)
            {
                if (!touching || state.ContactTime < armAfter) return;
                state.Armed = true;
                state.IdleTime = 0f;
                state.FreeTime = 0f;
            }

            Vector3 shaftHandle = stick.ShaftHandlePosition;
            Vector3 bladeHandle = stick.BladeHandlePosition;

            // One return speed for the whole stick, from whichever handle has further to
            // go: fast while far out, easing to minSpeed as the stick arrives. Using each
            // handle's own distance would brake the near end and swing the far one round.
            float remaining = Mathf.Max((shaftTarget - shaftHandle).magnitude,
                                        (bladeTarget - bladeHandle).magnitude);
            float returnSpeed = Mathf.Lerp(minSpeed, maxSpeed, remaining / slowdownDistance);

            bool limited = LimitHandle(stickRigidbody, bodyRigidbody, shaftHandle,
                                       shaftTarget, shaftTargetVelocity, returnSpeed, dt, ref shaftHandleForce);
            limited |= LimitHandle(stickRigidbody, bodyRigidbody, bladeHandle,
                                   bladeTarget, bladeTargetVelocity, returnSpeed, dt, ref bladeHandleForce);

            if (touching)
            {
                state.IdleTime = 0f;
                state.FreeTime = 0f;
                return;
            }

            state.FreeTime += dt;
            state.IdleTime = limited ? 0f : state.IdleTime + dt;
            if (remaining <= ARRIVED_DISTANCE
                || state.IdleTime >= DISARM_AFTER_IDLE_SECONDS
                || state.FreeTime >= DISARM_AFTER_FREE_SECONDS)
            {
                state.Armed = false;
                state.ContactTime = 0f;
            }
        }

        /// <summary>
        /// Holds one handle's speed towards its target to <paramref name="maxSpeed"/> by
        /// trimming the pull along that line (braking if it is already faster). Returns
        /// whether it had to.
        /// </summary>
        private static bool LimitHandle(Rigidbody stickRigidbody, Rigidbody bodyRigidbody, Vector3 handle,
                                        Vector3 target, Vector3 targetVelocity, float maxSpeed, float dt,
                                        ref Vector3 force)
        {
            Vector3 toTarget = target - handle;
            float distance = toTarget.magnitude;
            if (!(distance >= MIN_DISTANCE)) return false;
            Vector3 direction = toTarget / distance;

            // The stick's speed towards the target as its own player sees it.
            float approachSpeed = Vector3.Dot(
                stickRigidbody.GetPointVelocity(handle) - bodyRigidbody.GetPointVelocity(handle), direction);

            // A target running away is a swing: let the stick keep pace with it. A target
            // coming closer earns nothing, or the stick would be pushed off to dodge it.
            float targetFleeingSpeed = Mathf.Max(0f, Vector3.Dot(targetVelocity, direction));

            // The game applies force * dt as a velocity change at the handle, which also
            // adds (arm x force * dt) straight to the angular velocity. So one unit of
            // pull moves the handle itself by more than one unit: 1 + |arm x direction|^2.
            Vector3 arm = handle - stickRigidbody.worldCenterOfMass;
            float handleResponse = 1f + Vector3.Cross(arm, direction).sqrMagnitude;

            float maxPull = (maxSpeed + targetFleeingSpeed - approachSpeed) * CORRECTION_PER_TICK / (dt * handleResponse);
            float pull = Vector3.Dot(force, direction);
            if (!(pull > maxPull)) return false;

            force += direction * (maxPull - pull);
            return true;
        }

        internal static void Forget(Stick stick)
        {
            if (stick != null) _states.Remove(stick.GetEntityId());
        }

        // These run every tick for every stick, so a fault is reported once, not per tick.
        internal static void ReportOnce(string where, Exception e)
        {
            if (_loggedError) return;
            _loggedError = true;
            PluginCore.LogError($"StickAntiSlingshot {where} failed (further errors suppressed): {e}");
        }
    }

    // Unity calls Stick.OnCollisionStay once per tick for each collider pair in contact.
    [HarmonyPatch(typeof(Stick), "OnCollisionStay")]
    public static class StickAntiSlingshotContactPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance, Collision collision)
        {
            try
            {
                if (__instance != null) StickAntiSlingshot.OnContact(__instance, collision);
            }
            catch (Exception e) { StickAntiSlingshot.ReportOnce("contact", e); }
        }
    }

    // Server_FixedUpdate calls Server_UpdatePidControllers and then Server_ApplyForces,
    // so a postfix here sees this tick's forces before they reach the rigidbody.
    [HarmonyPatch(typeof(Stick), "Server_UpdatePidControllers")]
    public static class StickAntiSlingshotLimiterPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance, float deltaTime,
                                   ref Vector3 ___shaftHandleForce, ref Vector3 ___bladeHandleForce)
        {
            try
            {
                if (__instance != null)
                    StickAntiSlingshot.Limit(__instance, deltaTime, ref ___shaftHandleForce, ref ___bladeHandleForce);
            }
            catch (Exception e) { StickAntiSlingshot.ReportOnce("limiter", e); }
        }
    }

    [HarmonyPatch(typeof(Stick), nameof(Stick.OnNetworkDespawn))]
    public static class StickAntiSlingshotDespawnPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance) => StickAntiSlingshot.Forget(__instance);
    }
}
