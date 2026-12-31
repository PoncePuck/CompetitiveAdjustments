// File: StickTeleportFollow.cs
// A stick stays with a body that was teleported.
//
// B1231 had PlayerBody.Server_Teleport, and it did three things: moved the body, zeroed
// its velocity, and called Stick.Server_Teleport, which moved the stick to the same
// place, zeroed the stick's velocity and reset both of its PID controllers. The beta
// has no teleport on either type. Whoever still needs one (another mod putting players
// on a faceoff dot after the game respawned them, for instance) has to write the body's
// position directly, and that leaves the stick where it was.
//
// A stick is not attached to its body. It is a free rigidbody pulled toward two targets
// under the body by a PD controller (gain 500 on the error, 20 on the speed), so a stick
// left 20 m behind is pulled at 10000 m/s^2 and crosses the rink in a few ticks at
// hundreds of metres per second, through everything in between. That is the "sticks go
// ultra fast at a faceoff" report on the beta.
//
// So this puts the stick part of the old teleport back, on the server, for any body
// that moves discontinuously, whoever moved it:
//
//   body jumped   Between two physics ticks the body moved further (or turned more)
//                 than physics can do. The stick is moved by the same rigid motion, so
//                 it ends up exactly where it was relative to the body. A stick that
//                 jumped in the same tick was already moved by the same hand and is
//                 left alone, so a teleport that takes the stick along is not doubled.
//   stick lost    The stick is further from its body than play can put it, for a move
//                 the first rule had no "before" for. It is put where the game spawns
//                 a stick.
//
// Either way the stick's velocity is zeroed and its PID controllers are reset, as
// Stick.Server_Teleport did. The body pose is recorded when the stick spawns, so a body
// moved right after Player.Server_SpawnCharacter, before any physics tick, is caught too.
//
// Server only: sticks are simulated on the server. CompTweaks.StickFollowsBodyTeleport,
// on by default.

using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickTeleportFollow
    {
        // Further than this in one physics tick is a teleport: at the slowest step the
        // config allows (0.02 s) it is 75 m/s, several times anything skating, a dash or
        // a check produces.
        private const float BodyJumpDistance = 1.5f;

        // Degrees in one physics tick. 60 at the slowest step is 3000 degrees a second.
        private const float BodyJumpAngle = 60f;

        // Stick to body, origin to origin. In play this stays under about 2.7 (the
        // "stick is stuck" rule in StickOnBodyCollisions fires at 2.675).
        private const float LostDistance = 5f;

        // A stick that is itself this far from where it was a tick ago was moved by
        // whoever moved the body (a teleport that takes the stick along, as B1231's did),
        // and is left where they put it. One tick of real stick movement is far less.
        private const float StickJumpDistance = 1f;

        private sealed class State
        {
            public PlayerBody Body;
            public Vector3 BodyPosition;
            public Quaternion BodyRotation;
            public Vector3 StickPosition;
        }

        private static readonly ConditionalWeakTable<Stick, State> _states = new ConditionalWeakTable<Stick, State>();

        private static bool _pidRefsResolved;
        private static AccessTools.FieldRef<Stick, Vector3PIDController> _shaftPid;
        private static AccessTools.FieldRef<Stick, Vector3PIDController> _bladePid;

        private static bool Enabled
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config == null || config.CompTweaks == null || config.CompTweaks.StickFollowsBodyTeleport;
            }
        }

        private static bool IsServer =>
            NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        /// <summary>
        /// Records where the stick's body is as the stick spawns. The game spawns the
        /// stick last, beside the body, so this is the pose the stick was placed for.
        /// </summary>
        public static void Seed(Stick stick)
        {
            if (stick == null || !IsServer) return;

            PlayerBody body = stick.PlayerBody;
            if (body == null) return;

            State state = _states.GetOrCreateValue(stick);
            state.Body = body;
            state.BodyPosition = body.transform.position;
            state.BodyRotation = body.transform.rotation;
            if (stick.Rigidbody != null) state.StickPosition = stick.Rigidbody.position;
        }

        /// <summary>Once per physics tick per stick, before the stick's own FixedUpdate.</summary>
        public static void Tick(Stick stick)
        {
            if (stick == null || !IsServer) return;

            if (!Enabled)
            {
                // Nothing may be compared against a pose from before the switch went off.
                if (_states.TryGetValue(stick, out State stale)) stale.Body = null;
                return;
            }

            // A kinematic stick is driven from outside (a replay) and is not ours to move.
            Rigidbody stickRb = stick.Rigidbody;
            if (stickRb == null || stickRb.isKinematic) return;

            PlayerBody body = stick.PlayerBody;
            State state = _states.GetOrCreateValue(stick);
            if (body == null)
            {
                state.Body = null;
                return;
            }

            // The body's TRANSFORM, not its rigidbody. The two only differ between a write
            // to one of them and the next physics step, and the transform is the one the
            // stick's targets hang off: a body moved through its transform alone (this
            // mod's own spawn placement on a resized rink does that, before the stick
            // exists) has already taken the targets with it, and a body moved through its
            // rigidbody alone takes them along on the next step, which is when this sees it.
            Vector3 bodyPosition = body.transform.position;
            Quaternion bodyRotation = body.transform.rotation;

            if (ReferenceEquals(state.Body, body))
            {
                float moved = (bodyPosition - state.BodyPosition).magnitude;
                float turned = Quaternion.Angle(state.BodyRotation, bodyRotation);
                bool stickMovedToo = (stickRb.position - state.StickPosition).magnitude > StickJumpDistance;
                if ((moved > BodyJumpDistance || turned > BodyJumpAngle) && !stickMovedToo)
                {
                    // The body's own rigid motion, applied to the stick.
                    Quaternion delta = bodyRotation * Quaternion.Inverse(state.BodyRotation);
                    Vector3 position = bodyPosition + delta * (stickRb.position - state.BodyPosition);
                    Quaternion rotation = delta * stickRb.rotation;
                    Place(stick, stickRb, position, rotation);
                    PluginCore.Dbg($"[StickTeleportFollow] {Name(stick)}: body moved {moved:F2} m and turned {turned:F0} deg in one tick, stick moved with it.");
                }
            }

            float apart = (stickRb.position - bodyPosition).magnitude;
            if (apart > LostDistance)
            {
                // Player.Server_SpawnCharacter's own placement for a stick.
                StickPositioner positioner = stick.StickPositioner;
                Vector3 position = positioner != null ? positioner.RaycastOriginPosition : bodyPosition;
                Quaternion rotation = Quaternion.LookRotation(bodyRotation * Vector3.right, Vector3.up);
                Place(stick, stickRb, position, rotation);
                PluginCore.Dbg($"[StickTeleportFollow] {Name(stick)}: stick was {apart:F2} m from its body, put back beside it.");
            }

            state.Body = body;
            state.BodyPosition = bodyPosition;
            state.BodyRotation = bodyRotation;
            state.StickPosition = stickRb.position;
        }

        // What B1231's Stick.Server_Teleport did, plus the transform so nothing reads the
        // old pose before the next physics step.
        private static void Place(Stick stick, Rigidbody stickRb, Vector3 position, Quaternion rotation)
        {
            stickRb.position = position;
            stickRb.rotation = rotation;
            stick.transform.SetPositionAndRotation(position, rotation);
            stickRb.linearVelocity = Vector3.zero;
            stickRb.angularVelocity = Vector3.zero;
            ResetPids(stick);
        }

        private static void ResetPids(Stick stick)
        {
            if (!_pidRefsResolved)
            {
                _pidRefsResolved = true;
                try
                {
                    _shaftPid = AccessTools.FieldRefAccess<Stick, Vector3PIDController>("shaftHandlePIDController");
                    _bladePid = AccessTools.FieldRefAccess<Stick, Vector3PIDController>("bladeHandlePIDController");
                }
                catch (Exception e)
                {
                    PluginCore.LogError("StickTeleportFollow: could not reach the stick's PID controllers, "
                                        + "a moved stick keeps their state: " + e.Message);
                }
            }

            try
            {
                if (_shaftPid != null) _shaftPid(stick)?.Reset();
                if (_bladePid != null) _bladePid(stick)?.Reset();
            }
            catch { /* a stick that cannot be reset is still in the right place */ }
        }

        private static string Name(Stick stick)
        {
            try { return stick.Player != null ? stick.Player.Username.ToString() : "?"; }
            catch { return "?"; }
        }
    }

    // After every other spawn postfix: nothing here depends on them, and the body pose
    // wanted is the one the stick was actually spawned beside.
    [HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
    [HarmonyPriority(Priority.Last)]
    public static class StickTeleportFollowSpawnPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance)
        {
            try { StickTeleportFollow.Seed(__instance); }
            catch (Exception e) { PluginCore.LogError("StickTeleportFollow: seed failed: " + e.Message); }
        }
    }

    // First, so the other FixedUpdate prefixes (Slash, StickOnBodyImmovable, the stuck
    // rule) and the stick's own PID step all see the corrected pose.
    [HarmonyPatch(typeof(Stick), "FixedUpdate")]
    [HarmonyPriority(Priority.First)]
    public static class StickTeleportFollowFixedUpdatePatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance)
        {
            try { StickTeleportFollow.Tick(__instance); }
            catch { /* never throw into the physics tick */ }
        }
    }
}
