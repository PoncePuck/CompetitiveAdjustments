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
// Off by default (StickBodyImmovable). Off is vanilla: the contact is left alone and a
// stick moves the body it touches by their mass ratio.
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
        // The contact callback is handed collider IDs and may not run on the main
        // thread, so it never touches a Unity object. It only reads these sets, which
        // are written from spawn hooks and FixedUpdate, never during a simulation step.
        private static readonly HashSet<int> _stickColliders = new HashSet<int>();
        private static readonly HashSet<int> _bodyColliders = new HashSet<int>();

        // What each stick / body registered, so it can be removed again without asking
        // a possibly destroyed object for its colliders.
        private static readonly Dictionary<int, int[]> _bySticks = new Dictionary<int, int[]>();
        private static readonly Dictionary<int, int[]> _byBodies = new Dictionary<int, int[]>();

        private static volatile bool _active;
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
            Remove(_bySticks, _stickColliders, stick.GetInstanceID());
        }

        internal static void RegisterBody(PlayerBody body)
        {
            if (body == null || !IsServer) return;
            UnregisterBody(body);

            // Everything under the body and its mesh, of any collider type and active or
            // not: torso, groin, head and both leg pads.
            var ids = new List<int>();
            foreach (Collider c in StickPatch.CollectBodyColliders(body))
            {
                if (c == null || c.isTrigger) continue;
                ids.Add(c.GetInstanceID());
            }

            _byBodies[body.GetInstanceID()] = ids.ToArray();
            foreach (int id in ids) _bodyColliders.Add(id);
        }

        internal static void UnregisterBody(PlayerBody body)
        {
            if (body == null) return;
            Remove(_byBodies, _bodyColliders, body.GetInstanceID());
        }

        private static void Remove(Dictionary<int, int[]> owners, HashSet<int> colliders, int ownerId)
        {
            if (!owners.TryGetValue(ownerId, out int[] ids)) return;
            owners.Remove(ownerId);
            foreach (int id in ids) colliders.Remove(id);
        }

        // ── per tick ────────────────────────────────────────────────────────

        internal static void Tick(Stick stick)
        {
            // Read on the main thread, so a live StickBodyImmovable edit applies on the
            // next tick.
            bool active = IsServer && CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyImmovable == true;
            _active = active;
            if (!active) return;

            // Safety net for anything that spawned before the server role was known or
            // before the plugin was enabled. Two dictionary lookups once registered.
            if (!_bySticks.ContainsKey(stick.GetInstanceID())) RegisterStick(stick);

            PlayerBody body = stick.PlayerBody;
            if (body != null && !_byBodies.ContainsKey(body.GetInstanceID())) RegisterBody(body);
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
            _stickColliders.Clear();
            _bodyColliders.Clear();
            _bySticks.Clear();
            _byBodies.Clear();
        }

        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs)
        {
            if (!_active) return;

            try
            {
                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    if (pair.contactCount == 0) continue;

                    bool firstIsBody;
                    if (_bodyColliders.Contains(pair.colliderInstanceID) && _stickColliders.Contains(pair.otherColliderInstanceID))
                        firstIsBody = true;
                    else if (_stickColliders.Contains(pair.colliderInstanceID) && _bodyColliders.Contains(pair.otherColliderInstanceID))
                        firstIsBody = false;
                    else
                        continue;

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
