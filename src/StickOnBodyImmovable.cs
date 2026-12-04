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
// it (skating, checks, the puck) is untouched.
//
// A stick reaches a body a second way, with no contact between the two at all. The game
// turns a player's body against the spin of their own stick (Stick.
// Server_ApplyFeedbackForces), which is how swinging your stick turns you. It does not
// ask why the stick is spinning, so anything another player does to someone's stick
// turns their body too, and it is a pure turn with no push in it:
//   - knocking it with a stick. A goalie holds the stick right in front of the pads, so
//     a swing at the pads usually lands on it.
//   - skating into it. At the range where one player's stick reaches another's body,
//     the other player's stick is usually jammed against the first one's body, and
//     with that body now a wall the stick is bent all the way round.
// That feedback is therefore dropped for a moment after a stick has touched another
// player's stick or body.
//
// Three switches, one per thing a stick can land on, all off by default:
//   StickImmovableSkaters     a skater's body
//   StickImmovableGoalies     a goalie's body, leg pads excluded
//   StickImmovableGoaliePads  a goalie's leg pads
// They do not overlap, so any mix works: pads alone stops a pad hit turning the goalie
// while a stick in the chest still moves them. A contact whose switch is off is left
// alone, which is vanilla: the stick moves the body by their mass ratio. The stick
// feedback rule follows the role of the stick's owner: the skater switch for a skater,
// either goalie switch for a goalie.
//
// Server only, like Slash: body and stick physics are simulated on the server.

using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickOnBodyImmovable
    {
        // How long a stick's feedback to its owner stays off after it touched another
        // player's stick or body. It has to outlast the knock AND the stick swinging
        // back to where its owner holds it: feedback follows the stick's spin, so
        // cutting only the knock would leave the return swing turning the body the
        // other way.
        private const float ClashFeedbackPause = 0.25f;

        private sealed class StickInfo
        {
            public int RigidbodyId;

            // Rigidbody of the body this stick belongs to, refreshed every tick. A
            // stick against its owner's own body is not another player's doing.
            public volatile int OwnerBodyId;

            public volatile float LastClashTime = -10f;

            // Debug counters, see LogCounters.
            public int DbgOnStick, DbgOnBody, DbgFeedbackDropped;
            public float DbgNextLog;
        }

        /// <summary>One body, reduced to what the contact callback needs.</summary>
        private sealed class BodyInfo
        {
            public int RigidbodyId;
            public int[] PadColliderIds;

            // Refreshed every physics tick: a body can be registered before its player
            // (and so its role) is known.
            public volatile bool IsGoalie;

            // Debug counters, see LogCounters.
            public int DbgImmovable, DbgVanilla;
        }

        // The contact callback may not run on the main thread, so it never touches a
        // Unity object. It only reads these maps, which are written from spawn hooks
        // and FixedUpdate, never during a simulation step.
        //
        // Sticks and bodies are told apart by RIGIDBODY, not by collider, so a collider
        // that was added late or sits somewhere unexpected in the prefab cannot slip
        // through. Only the pads need collider IDs, to tell them from the rest of the
        // goalie they are part of.
        private static readonly Dictionary<int, StickInfo> _stickBodies = new Dictionary<int, StickInfo>();
        private static readonly Dictionary<int, BodyInfo> _playerBodies = new Dictionary<int, BodyInfo>();
        private static readonly HashSet<int> _padColliders = new HashSet<int>();

        // Keyed by the Stick / PlayerBody component, for the hooks.
        private static readonly Dictionary<int, StickInfo> _bySticks = new Dictionary<int, StickInfo>();
        private static readonly Dictionary<int, BodyInfo> _byBodies = new Dictionary<int, BodyInfo>();

        // Copied out of the config each tick, for the callback.
        private static volatile bool _skaters;
        private static volatile bool _goalies;
        private static volatile bool _pads;
        private static volatile float _now;

        private static bool _subscribed;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        // ── registration ────────────────────────────────────────────────────

        internal static void RegisterStick(Stick stick)
        {
            if (stick == null || stick.Rigidbody == null || !IsServer) return;
            UnregisterStick(stick);

            foreach (Collider c in stick.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger) continue;
                // Without this flag PhysX never offers the pair for modification. It is
                // set on the stick side only: flagging the body colliders would route
                // every body contact (ice, boards, puck) through the callback as well.
                c.hasModifiableContacts = true;
            }

            var info = new StickInfo { RigidbodyId = stick.Rigidbody.GetInstanceID() };
            _bySticks[stick.GetInstanceID()] = info;
            _stickBodies[info.RigidbodyId] = info;

            Subscribe();
        }

        internal static void UnregisterStick(Stick stick)
        {
            if (stick == null) return;
            if (!_bySticks.TryGetValue(stick.GetInstanceID(), out StickInfo info)) return;
            _bySticks.Remove(stick.GetInstanceID());
            if (_stickBodies.TryGetValue(info.RigidbodyId, out StickInfo owner) && owner == info)
                _stickBodies.Remove(info.RigidbodyId);
        }

        private static bool IsGoalie(Player player) =>
            player != null && player.Role == PlayerRole.Goalie;

        internal static void RegisterBody(PlayerBody body)
        {
            if (body == null || body.Rigidbody == null || !IsServer) return;
            UnregisterBody(body);

            // A pad collider is one that sits under a PlayerLegPad. Skaters carry the
            // same two pad objects switched off, which never touch anything.
            var padIds = new List<int>();
            if (body.PlayerMesh != null)
            {
                foreach (PlayerLegPad pad in body.PlayerMesh.GetComponentsInChildren<PlayerLegPad>(true))
                {
                    if (pad == null) continue;
                    foreach (Collider c in pad.GetComponentsInChildren<Collider>(true))
                    {
                        if (c == null || c.isTrigger) continue;
                        padIds.Add(c.GetInstanceID());
                    }
                }
            }

            var info = new BodyInfo
            {
                RigidbodyId = body.Rigidbody.GetInstanceID(),
                PadColliderIds = padIds.ToArray(),
                IsGoalie = IsGoalie(body.Player),
            };
            foreach (int id in info.PadColliderIds) _padColliders.Add(id);
            _byBodies[body.GetInstanceID()] = info;
            _playerBodies[info.RigidbodyId] = info;
        }

        internal static void UnregisterBody(PlayerBody body)
        {
            if (body == null) return;
            if (!_byBodies.TryGetValue(body.GetInstanceID(), out BodyInfo info)) return;
            _byBodies.Remove(body.GetInstanceID());
            foreach (int id in info.PadColliderIds) _padColliders.Remove(id);
            if (_playerBodies.TryGetValue(info.RigidbodyId, out BodyInfo owner) && owner == info)
                _playerBodies.Remove(info.RigidbodyId);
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

            _now = Time.fixedTime;

            // Safety net for anything that spawned before the server role was known or
            // before the plugin was enabled. Two dictionary lookups once registered.
            if (!_bySticks.ContainsKey(stick.GetInstanceID())) RegisterStick(stick);

            if (!_bySticks.TryGetValue(stick.GetInstanceID(), out StickInfo stickInfo)) return;

            PlayerBody body = stick.PlayerBody;
            if (body == null)
            {
                stickInfo.OwnerBodyId = 0;
                return;
            }
            if (!_byBodies.TryGetValue(body.GetInstanceID(), out BodyInfo info))
            {
                RegisterBody(body);
                if (!_byBodies.TryGetValue(body.GetInstanceID(), out info)) return;
            }
            info.IsGoalie = IsGoalie(body.Player);
            stickInfo.OwnerBodyId = info.RigidbodyId;

            LogCounters(stick, stickInfo, body, info);
        }

        /// <summary>
        /// Debug only (EnableDebugLogs). One line a second per player who was involved
        /// in anything, so a body that still moves can be traced: whether the hits it
        /// took were made immovable, and whether its own stick was the route.
        /// </summary>
        private static void LogCounters(Stick stick, StickInfo stickInfo, PlayerBody body, BodyInfo bodyInfo)
        {
            if (_now < stickInfo.DbgNextLog) return;
            stickInfo.DbgNextLog = _now + 1f;

            int immovable = Interlocked.Exchange(ref bodyInfo.DbgImmovable, 0);
            int vanilla = Interlocked.Exchange(ref bodyInfo.DbgVanilla, 0);
            int onStick = Interlocked.Exchange(ref stickInfo.DbgOnStick, 0);
            int onBody = Interlocked.Exchange(ref stickInfo.DbgOnBody, 0);
            int dropped = Interlocked.Exchange(ref stickInfo.DbgFeedbackDropped, 0);
            if (immovable + vanilla + onStick + onBody + dropped == 0) return;
            if (!CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs) return;

            string name = stick.Player != null ? stick.Player.Username.Value.ToString() : "?";
            Vector3 spin = body.Rigidbody.angularVelocity * Mathf.Rad2Deg;
            PluginCore.Log($"[StickImmovable] {name} ({(bodyInfo.IsGoalie ? "goalie" : "skater")}), last 1s. " +
                           $"Stick contacts on their body: made immovable={immovable}, left vanilla={vanilla}. " +
                           $"Their own stick: on another stick={onStick}, on another player's body={onBody}, feedback ticks dropped={dropped}. " +
                           $"Body spin now (deg/s) x={spin.x:F0} y={spin.y:F0} z={spin.z:F0}.");
        }

        /// <summary>
        /// True while this stick's feedback to its owner's body should be dropped: it
        /// touched another player's stick or body a moment ago, and the owner's role is
        /// one a stick is not allowed to move.
        /// </summary>
        internal static bool DropFeedback(Stick stick)
        {
            bool skaters = _skaters, goalies = _goalies, pads = _pads;
            if (!skaters && !goalies && !pads) return false;
            if (!_bySticks.TryGetValue(stick.GetInstanceID(), out StickInfo info)) return false;
            if (Time.fixedTime - info.LastClashTime > ClashFeedbackPause) return false;

            bool drop = IsGoalie(stick.Player) ? (goalies || pads) : skaters;
            if (drop) Interlocked.Increment(ref info.DbgFeedbackDropped);
            return drop;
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
            _stickBodies.Clear();
            _playerBodies.Clear();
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
                float now = _now;

                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    if (pair.contactCount == 0) continue;

                    int first = pair.bodyInstanceID, second = pair.otherBodyInstanceID;
                    bool firstIsStick = _stickBodies.TryGetValue(first, out StickInfo firstStick);
                    bool secondIsStick = _stickBodies.TryGetValue(second, out StickInfo secondStick);

                    if (firstIsStick && secondIsStick)
                    {
                        // Stick on stick. The contact itself is left alone (that is
                        // Slash's business); it is only noted, for DropFeedback.
                        if (firstStick != secondStick)
                        {
                            firstStick.LastClashTime = now;
                            secondStick.LastClashTime = now;
                            Interlocked.Increment(ref firstStick.DbgOnStick);
                            Interlocked.Increment(ref secondStick.DbgOnStick);
                        }
                        continue;
                    }
                    if (firstIsStick == secondIsStick) continue;   // no stick involved

                    bool firstIsBody = secondIsStick;
                    if (!_playerBodies.TryGetValue(firstIsBody ? first : second, out BodyInfo body)) continue;
                    int bodyCollider = firstIsBody ? pair.colliderInstanceID : pair.otherColliderInstanceID;

                    // The stick is against somebody else's body: whatever that does to
                    // the stick must not turn the stick's owner. Noted whichever way the
                    // touched body's own switch is set; DropFeedback checks the owner's.
                    StickInfo stick = firstIsBody ? secondStick : firstStick;
                    if (stick.OwnerBodyId != body.RigidbodyId)
                    {
                        stick.LastClashTime = now;
                        Interlocked.Increment(ref stick.DbgOnBody);
                    }

                    // Which switch this contact answers to: the pad one for a pad, else
                    // the one for the role of the body that was touched.
                    bool immovable = _padColliders.Contains(bodyCollider) ? pads
                                   : body.IsGoalie ? goalies
                                   : skaters;
                    if (!immovable)
                    {
                        Interlocked.Increment(ref body.DbgVanilla);
                        continue;
                    }
                    Interlocked.Increment(ref body.DbgImmovable);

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

    // The game's "your stick's spin turns your body" feedback. Skipped while the spin is
    // somebody else's doing; see DropFeedback.
    [HarmonyPatch(typeof(Stick), "Server_ApplyFeedbackForces")]
    public static class StickOnBodyImmovableFeedbackPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Stick __instance)
        {
            try { return __instance == null || !StickOnBodyImmovable.DropFeedback(__instance); }
            catch { return true; }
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
