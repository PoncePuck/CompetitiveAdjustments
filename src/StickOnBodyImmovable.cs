// File: StickOnBodyImmovable.cs
// A stick cannot move another player's body, leg pads included.
//
// With StickBodyCollision on, sticks collide with bodies, and a body must not be moved
// by one. Raising the body's mass does not do it: that was tried (float.MaxValue), and
// it stops a stick PUSHING a body but not TURNING one. Rotation is resisted by the
// inertia tensor, not by the mass, and the automatic tensor Unity derives from a mass
// that large overflows. A hit close to the body's spin axis has almost no lever arm, so
// skaters looked fixed, but a goalie's leg pads are colliders on the goalie's own
// rigidbody that sit far out to the side, and a hit there turned the goalie. A huge
// mass also changes every other collision the body is in.
//
// So it is done at the contact instead: for every stick-on-body contact the body's
// inverse mass and inverse inertia are scaled to zero, for that contact only. To the
// stick the body is a wall. It cannot be pushed or turned, wherever on it (torso, head,
// pad) the stick lands. The body keeps its vanilla mass, so everything else that moves
// it (skating, checks, the puck, the player's own stick feedback) is untouched.
//
// Three switches, one per thing a stick can land on, all off by default:
//   StickImmovableSkaters     a skater's body
//   StickImmovableGoalies     a goalie's body, leg pads excluded
//   StickImmovableGoaliePads  a goalie's leg pads
// They do not overlap, so any mix works: pads alone stops a pad hit turning the goalie
// while a stick in the chest still moves them. A contact whose switch is off is left
// alone, which is vanilla: the stick moves the body by their mass ratio.
//
// Server only, like Slash: body and stick physics are simulated on the server.

using System.Collections.Generic;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickOnBodyImmovable
    {
        /// <summary>One body, reduced to what the contact callback needs.</summary>
        private sealed class BodyInfo
        {
            public int[] ColliderIds;

            // Refreshed every physics tick: a body can be registered before its player
            // (and so its role) is known.
            public volatile bool IsGoalie;
        }

        // The contact callback is handed collider IDs and may not run on the main
        // thread, so it never touches a Unity object. It only reads these maps, which
        // are written from spawn hooks and FixedUpdate, never during a simulation step.
        private static readonly HashSet<int> _stickColliders = new HashSet<int>();
        private static readonly Dictionary<int, BodyInfo> _bodyColliders = new Dictionary<int, BodyInfo>();
        private static readonly HashSet<int> _padColliders = new HashSet<int>();

        // What each stick / body registered, so it can be removed again without asking
        // a possibly destroyed object for its colliders.
        private static readonly Dictionary<int, int[]> _bySticks = new Dictionary<int, int[]>();
        private static readonly Dictionary<int, BodyInfo> _byBodies = new Dictionary<int, BodyInfo>();

        // Copied out of the config each tick, for the callback.
        private static volatile bool _skaters;
        private static volatile bool _goalies;
        private static volatile bool _pads;

        private static bool _subscribed;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        // ── registration ────────────────────────────────────────────────────

        internal static void RegisterStick(Stick stick)
        {
            if (stick == null || !IsServer) return;
            UnregisterStick(stick);

            var ids = new List<int>();
            foreach (Collider c in stick.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger) continue;
                // Without this flag PhysX never offers the pair for modification. It is
                // set on the stick side only: flagging the body colliders would route
                // every body contact (ice, boards, puck) through the callback as well.
                c.hasModifiableContacts = true;
                ids.Add(c.GetInstanceID());
            }

            _bySticks[stick.GetInstanceID()] = ids.ToArray();
            foreach (int id in ids) _stickColliders.Add(id);

            Subscribe();
        }

        internal static void UnregisterStick(Stick stick)
        {
            if (stick == null) return;
            if (!_bySticks.TryGetValue(stick.GetInstanceID(), out int[] ids)) return;
            _bySticks.Remove(stick.GetInstanceID());
            foreach (int id in ids) _stickColliders.Remove(id);
        }

        private static bool IsGoalie(PlayerBody body) =>
            body.Player != null && body.Player.Role == PlayerRole.Goalie;

        internal static void RegisterBody(PlayerBody body)
        {
            if (body == null || !IsServer) return;
            UnregisterBody(body);

            // A pad collider is one that sits under a PlayerLegPad. Skaters carry the
            // same two pad objects switched off, which never touch anything.
            PlayerLegPad[] pads = body.PlayerMesh != null
                ? body.PlayerMesh.GetComponentsInChildren<PlayerLegPad>(true)
                : new PlayerLegPad[0];

            // Everything under the body and its mesh, of any collider type and active or
            // not: torso, groin, head and both leg pads.
            var info = new BodyInfo { IsGoalie = IsGoalie(body) };
            var ids = new List<int>();
            foreach (Collider c in StickPatch.CollectBodyColliders(body))
            {
                if (c == null || c.isTrigger) continue;
                int id = c.GetInstanceID();
                ids.Add(id);
                _bodyColliders[id] = info;

                foreach (PlayerLegPad pad in pads)
                {
                    if (pad == null || !c.transform.IsChildOf(pad.transform)) continue;
                    _padColliders.Add(id);
                    break;
                }
            }

            info.ColliderIds = ids.ToArray();
            _byBodies[body.GetInstanceID()] = info;
        }

        internal static void UnregisterBody(PlayerBody body)
        {
            if (body == null) return;
            if (!_byBodies.TryGetValue(body.GetInstanceID(), out BodyInfo info)) return;
            _byBodies.Remove(body.GetInstanceID());
            foreach (int id in info.ColliderIds)
            {
                _bodyColliders.Remove(id);
                _padColliders.Remove(id);
            }
        }

        // ── per tick ────────────────────────────────────────────────────────

        internal static void Tick(Stick stick)
        {
            // Read on the main thread, so a live config edit applies on the next tick.
            var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;
            bool server = cfg != null && IsServer;
            _skaters = server && cfg.StickImmovableSkaters;
            _goalies = server && cfg.StickImmovableGoalies;
            _pads = server && cfg.StickImmovableGoaliePads;
            if (!_skaters && !_goalies && !_pads) return;

            // Safety net for anything that spawned before the server role was known or
            // before the plugin was enabled. Two dictionary lookups once registered.
            if (!_bySticks.ContainsKey(stick.GetInstanceID())) RegisterStick(stick);

            PlayerBody body = stick.PlayerBody;
            if (body == null) return;
            if (!_byBodies.TryGetValue(body.GetInstanceID(), out BodyInfo info))
            {
                RegisterBody(body);
                if (!_byBodies.TryGetValue(body.GetInstanceID(), out info)) return;
            }
            info.IsGoalie = IsGoalie(body);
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
            _skaters = _goalies = _pads = false;
            _stickColliders.Clear();
            _bodyColliders.Clear();
            _padColliders.Clear();
            _bySticks.Clear();
            _byBodies.Clear();
        }

        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs)
        {
            bool skaters = _skaters, goalies = _goalies, pads = _pads;
            if (!skaters && !goalies && !pads) return;

            try
            {
                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    if (pair.contactCount == 0) continue;

                    bool firstIsBody;
                    int bodyCollider;
                    BodyInfo body;
                    if (_bodyColliders.TryGetValue(pair.colliderInstanceID, out body) && _stickColliders.Contains(pair.otherColliderInstanceID))
                    {
                        firstIsBody = true;
                        bodyCollider = pair.colliderInstanceID;
                    }
                    else if (_bodyColliders.TryGetValue(pair.otherColliderInstanceID, out body) && _stickColliders.Contains(pair.colliderInstanceID))
                    {
                        firstIsBody = false;
                        bodyCollider = pair.otherColliderInstanceID;
                    }
                    else
                        continue;

                    // Which switch this contact answers to: the pad one for a pad, else
                    // the one for the role of the body that was touched.
                    bool immovable = _padColliders.Contains(bodyCollider) ? pads
                                   : body.IsGoalie ? goalies
                                   : skaters;
                    if (!immovable) continue;

                    // Zero on the body's side only. The stick keeps its own mass, so it
                    // is still stopped and deflected by the body exactly as before.
                    ModifiableMassProperties mass = pair.massProperties;
                    if (firstIsBody)
                    {
                        mass.inverseMassScale = 0f;
                        mass.inverseInertiaScale = 0f;
                    }
                    else
                    {
                        mass.otherInverseMassScale = 0f;
                        mass.otherInverseInertiaScale = 0f;
                    }
                    pair.massProperties = mass;
                }
            }
            catch
            {
                // A physics callback must never throw into the solver.
            }
        }
    }

    // Low priority so this runs after StickPatch's postfix, which may add the mid-stick
    // BoxCollider that also has to be registered.
    [HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
    [HarmonyPriority(Priority.Low)]
    public static class StickOnBodyImmovableStickSpawnPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance)
        {
            try { StickOnBodyImmovable.RegisterStick(__instance); }
            catch (System.Exception e) { PluginCore.LogError("StickOnBodyImmovable: stick register failed: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(Stick), nameof(Stick.OnNetworkDespawn))]
    public static class StickOnBodyImmovableStickDespawnPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance) => StickOnBodyImmovable.UnregisterStick(__instance);
    }

    [HarmonyPatch(typeof(Stick), "FixedUpdate")]
    public static class StickOnBodyImmovableStickFixedUpdatePatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance)
        {
            if (__instance == null) return;
            try { StickOnBodyImmovable.Tick(__instance); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(PlayerBody), "OnNetworkPostSpawn")]
    public static class StickOnBodyImmovableBodySpawnPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerBody __instance)
        {
            try { StickOnBodyImmovable.RegisterBody(__instance); }
            catch (System.Exception e) { PluginCore.LogError("StickOnBodyImmovable: body register failed: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(PlayerBody), nameof(PlayerBody.OnNetworkDespawn))]
    public static class StickOnBodyImmovableBodyDespawnPatch
    {
        [HarmonyPrefix]
        public static void Prefix(PlayerBody __instance) => StickOnBodyImmovable.UnregisterBody(__instance);
    }
}
