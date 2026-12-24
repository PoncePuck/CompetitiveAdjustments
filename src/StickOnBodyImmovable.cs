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
// That rule is not enough on its own: in play, a body whose every stick contact had been
// zeroed this way was still turned by the stick. So there is a second line of defence
// that does not care how the stick got through. Right before each physics step the
// body's motion is predicted from its own forces alone, as if nothing touched it. After
// the step, if a stick was the only thing touching the body and the body is not where
// the prediction put it, it is put back. The prediction is checked against every step
// in which nothing touched the body at all, and is only acted on while it keeps
// matching, so a wrong prediction can never move anybody. A step in which the body
// also touched something else (boards, another player, the puck) is left alone, since
// that contact is supposed to move it.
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
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.LowLevel;

namespace CompetitivePuckTweaks.src
{
    public static class StickOnBodyImmovable
    {
        // How far a body may end a step from its prediction and still count as matching.
        private const float LinearTolerance = 0.01f;    // m/s
        private const float AngularTolerance = 0.01f;   // rad/s
        private const float PositionTolerance = 0.001f; // m
        private const float RotationTolerance = 0.2f;   // degrees; Quaternion.Angle reads 0 below about 0.16

        // Untouched steps in a row the prediction has to match before it is acted on.
        private const int TrustAfterSteps = 10;

        // How often the debug line may be written for one player.
        private const float DebugLogInterval = 10f;

        // How often a body's known colliders are checked for the contact flag, and how
        // often its hierarchy is read again for colliders that were not there before.
        private const float FlagInterval = 1f;
        private const float RescanInterval = 10f;

        /// <summary>One body, reduced to what the contact callback needs.</summary>
        private sealed class BodyInfo
        {
            public EntityId RigidbodyId;
            public EntityId[] PadColliderIds;
            public PlayerBody Body;

            // Every collider of the body as of the last hierarchy read, see
            // FlagBodyColliders. Null until the first one.
            public Collider[] Colliders;
            public float NextFlagTime;
            public float NextRescanTime;

            // Refreshed every physics tick: a body can be registered before its player
            // (and so its role) is known.
            public volatile bool IsGoalie;

            // What touched the body during the current physics step, counted by the
            // contact callback and read once the step is over.
            public int StepImmovable, StepVanilla, StepOther;

            // Where the body ends the current step if nothing touches it.
            public bool Predicted;
            public Vector3 PredLinear, PredAngular, PredPosition;
            public Quaternion PredRotation;
            public int MatchingSteps;

            // Debug, see LogSummary.
            public int DbgStickSteps, DbgMixedSteps, DbgPutBack;
            public float DbgNextLog;
        }

        // The contact callback may not run on the main thread, so it never touches a
        // Unity object. It only reads these maps, which are written from spawn hooks
        // and FixedUpdate, never during a simulation step.
        //
        // Sticks and bodies are told apart by RIGIDBODY, not by collider, so a collider
        // that was added late or sits somewhere unexpected in the prefab cannot slip
        // through. Only the pads need collider IDs, to tell them from the rest of the
        // goalie they are part of.
        private static readonly HashSet<EntityId> _stickBodies = new HashSet<EntityId>();
        private static readonly Dictionary<EntityId, BodyInfo> _playerBodies = new Dictionary<EntityId, BodyInfo>();
        private static readonly HashSet<EntityId> _padColliders = new HashSet<EntityId>();

        // Keyed by the Stick / PlayerBody component, for the hooks. A stick maps to
        // its rigidbody.
        private static readonly Dictionary<EntityId, EntityId> _bySticks = new Dictionary<EntityId, EntityId>();
        private static readonly Dictionary<EntityId, BodyInfo> _byBodies = new Dictionary<EntityId, BodyInfo>();

        // Copied out of the config each tick, for the callback.
        private static volatile bool _skaters;
        private static volatile bool _goalies;
        private static volatile bool _pads;

        private static bool _subscribed;
        private static bool _loopHooked;
        private static bool _anyPredicted;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        // ── registration ────────────────────────────────────────────────────

        internal static void RegisterStick(Stick stick)
        {
            if (stick == null || stick.Rigidbody == null || !IsServer) return;
            UnregisterStick(stick);

            foreach (Collider c in stick.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger) continue;
                // Without this flag PhysX never offers the pair for modification.
                c.hasModifiableContacts = true;
            }

            EntityId rigidbodyId = stick.Rigidbody.GetEntityId();
            _bySticks[stick.GetEntityId()] = rigidbodyId;
            _stickBodies.Add(rigidbodyId);

            Subscribe();
        }

        internal static void UnregisterStick(Stick stick)
        {
            if (stick == null) return;
            if (!_bySticks.TryGetValue(stick.GetEntityId(), out EntityId rigidbodyId)) return;
            _bySticks.Remove(stick.GetEntityId());
            _stickBodies.Remove(rigidbodyId);
        }

        private static bool IsGoalie(Player player) =>
            player != null && player.Role == PlayerRole.Goalie;

        internal static void RegisterBody(PlayerBody body)
        {
            if (body == null || body.Rigidbody == null || !IsServer) return;
            UnregisterBody(body);

            // A pad collider is one that sits under a PlayerLegPad. Skaters carry the
            // same two pad objects switched off, which never touch anything.
            var padIds = new List<EntityId>();
            if (body.PlayerMesh != null)
            {
                foreach (PlayerLegPad pad in body.PlayerMesh.GetComponentsInChildren<PlayerLegPad>(true))
                {
                    if (pad == null) continue;
                    foreach (Collider c in pad.GetComponentsInChildren<Collider>(true))
                    {
                        if (c == null || c.isTrigger) continue;
                        padIds.Add(c.GetEntityId());
                    }
                }
            }
            // The goalie glove and blocker hang on the stick positioner, not under a
            // PlayerLegPad, so the scan above cannot find them. They are pads all the
            // same: a stick on the glove is a stick on a pad, not on the goalie's body.
            DashFallMod.GoalieGloveBlocker.AppendColliderIds(body, padIds);

            var info = new BodyInfo
            {
                RigidbodyId = body.Rigidbody.GetEntityId(),
                PadColliderIds = padIds.ToArray(),
                Body = body,
                IsGoalie = IsGoalie(body.Player),
            };
            foreach (EntityId id in info.PadColliderIds) _padColliders.Add(id);
            _byBodies[body.GetEntityId()] = info;
            _playerBodies[info.RigidbodyId] = info;
        }

        internal static void UnregisterBody(PlayerBody body)
        {
            if (body == null) return;
            if (!_byBodies.TryGetValue(body.GetEntityId(), out BodyInfo info)) return;
            _byBodies.Remove(body.GetEntityId());
            foreach (EntityId id in info.PadColliderIds) _padColliders.Remove(id);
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

            // Safety net for anything that spawned before the server role was known or
            // before the plugin was enabled. Two dictionary lookups once registered.
            if (!_bySticks.ContainsKey(stick.GetEntityId())) RegisterStick(stick);

            PlayerBody body = stick.PlayerBody;
            if (body == null) return;
            if (!_byBodies.TryGetValue(body.GetEntityId(), out BodyInfo info))
            {
                RegisterBody(body);
                if (!_byBodies.TryGetValue(body.GetEntityId(), out info)) return;
            }
            info.IsGoalie = IsGoalie(body.Player);
            if (info.Colliders == null || Time.fixedTime >= info.NextFlagTime) FlagBodyColliders(body, info);

            LogSummary(body, info);
        }

        /// <summary>
        /// Routes every contact of this body through the contact callback, so the
        /// after-step check knows about anything else that touched it. The check relies
        /// on seeing ALL of them (a board it did not see would be undone along with the
        /// stick), so the flag is checked again once a second.
        ///
        /// That check runs over colliders that were found once and kept: a few property
        /// reads per collider and nothing allocated. It used to read the body's whole
        /// hierarchy again every second, for every body. The hierarchy is now read on
        /// the first pass and then every ten seconds, as a safety net only: nothing in
        /// the game adds a collider to a body after it has spawned, and the kept list
        /// already holds the switched-off ones (a skater's pads). The one thing in this
        /// mod that does add colliders later, GoalieGloveBlocker, unregisters the body
        /// when it does, so the list is read again on the next tick rather than in ten
        /// seconds.
        ///
        /// Only done while a switch is on; with all three off a body is never flagged.
        /// </summary>
        private static void FlagBodyColliders(PlayerBody body, BodyInfo info)
        {
            float now = Time.fixedTime;
            info.NextFlagTime = now + FlagInterval;

            if (info.Colliders == null || now >= info.NextRescanTime)
            {
                info.NextRescanTime = now + RescanInterval;
                HashSet<Collider> found = StickPatch.CollectBodyColliders(body);
                var colliders = new Collider[found.Count];
                found.CopyTo(colliders);
                info.Colliders = colliders;
            }

            Collider[] known = info.Colliders;
            for (int i = 0; i < known.Length; i++)
            {
                Collider c = known[i];
                if (c == null || c.isTrigger || c.hasModifiableContacts) continue;
                c.hasModifiableContacts = true;
            }
        }

        /// <summary>
        /// Debug only (EnableDebugLogs). Says, at most every few seconds per player, when
        /// a stick got past the contact rule and what the after-step check did about it.
        /// Silent while sticks leave the body alone.
        /// </summary>
        private static void LogSummary(PlayerBody body, BodyInfo b)
        {
            float now = Time.fixedTime;
            if (now < b.DbgNextLog) return;
            b.DbgNextLog = now + DebugLogInterval;

            int stickSteps = b.DbgStickSteps, mixedSteps = b.DbgMixedSteps, putBack = b.DbgPutBack;
            b.DbgStickSteps = b.DbgMixedSteps = b.DbgPutBack = 0;

            bool trusted = b.MatchingSteps >= TrustAfterSteps;
            if (stickSteps == 0 || (putBack == 0 && trusted)) return;
            if (!CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs) return;

            string name = body.Player != null ? body.Player.Username.ToString() : "?";
            PluginCore.Log($"[StickImmovable] {name} ({(b.IsGoalie ? "goalie" : "skater")}), last {DebugLogInterval:F0}s: " +
                           $"a stick was on them in {stickSteps} physics steps. Put back in {putBack}, " +
                           $"left alone in {mixedSteps} because something else touched them too. " +
                           $"Prediction {(trusted ? "trusted" : "NOT trusted, so nothing is put back")}.");
        }

        // ── after-step check ────────────────────────────────────────────────

        private struct BeforePhysicsStep { }
        private struct AfterPhysicsStep { }

        /// <summary>
        /// Adds a call right before and right after the engine's physics step. Right
        /// before is the only moment every script has added its forces for the step.
        /// </summary>
        private static void HookLoop()
        {
            if (_loopHooked) return;
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoopSystem[] phases = root.subSystemList;
                if (phases == null) return;

                for (int i = 0; i < phases.Length; i++)
                {
                    if (phases[i].type != typeof(UnityEngine.PlayerLoop.FixedUpdate) || phases[i].subSystemList == null) continue;

                    var steps = new List<PlayerLoopSystem>(phases[i].subSystemList);
                    int physics = steps.FindIndex(x => x.type == typeof(UnityEngine.PlayerLoop.FixedUpdate.PhysicsFixedUpdate));
                    if (physics < 0) return;

                    steps.Insert(physics + 1, new PlayerLoopSystem { type = typeof(AfterPhysicsStep), updateDelegate = AfterPhysics });
                    steps.Insert(physics, new PlayerLoopSystem { type = typeof(BeforePhysicsStep), updateDelegate = BeforePhysics });
                    phases[i].subSystemList = steps.ToArray();
                    root.subSystemList = phases;
                    PlayerLoop.SetPlayerLoop(root);
                    _loopHooked = true;
                    return;
                }
            }
            catch (System.Exception e) { PluginCore.LogError("StickOnBodyImmovable: loop hook failed: " + e.Message); }
        }

        private static void UnhookLoop()
        {
            if (!_loopHooked) return;
            _loopHooked = false;
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoopSystem[] phases = root.subSystemList;
                if (phases == null) return;

                for (int i = 0; i < phases.Length; i++)
                {
                    if (phases[i].type != typeof(UnityEngine.PlayerLoop.FixedUpdate) || phases[i].subSystemList == null) continue;

                    var steps = new List<PlayerLoopSystem>(phases[i].subSystemList);
                    steps.RemoveAll(x => x.type == typeof(BeforePhysicsStep) || x.type == typeof(AfterPhysicsStep));
                    phases[i].subSystemList = steps.ToArray();
                }
                root.subSystemList = phases;
                PlayerLoop.SetPlayerLoop(root);
            }
            catch (System.Exception e) { PluginCore.LogError("StickOnBodyImmovable: loop unhook failed: " + e.Message); }
        }

        /// <summary>
        /// Works out where each body ends the coming step if nothing touches it: its
        /// velocity plus everything scripts asked for this tick, damped and capped the
        /// way the engine does it, and the pose that velocity carries it to.
        /// </summary>
        private static void BeforePhysics()
        {
            _anyPredicted = false;
            if (!_skaters && !_goalies && !_pads) return;

            try
            {
                // The engine does this itself right after; done here so a pad or body a
                // script moved this tick is already where the step will have it.
                // Not a second cost: once done here the engine's own pass finds nothing
                // left to move. Taking it out would have the prediction below read last
                // tick's centre of mass whenever a goalie's pads moved, an error close
                // to the position tolerance, and trust would be lost for that goalie.
                Physics.SyncTransforms();

                float dt = Time.fixedDeltaTime;
                foreach (BodyInfo info in _byBodies.Values)
                {
                    info.Predicted = false;
                    Interlocked.Exchange(ref info.StepImmovable, 0);
                    Interlocked.Exchange(ref info.StepVanilla, 0);
                    Interlocked.Exchange(ref info.StepOther, 0);

                    PlayerBody body = info.Body;
                    if (body == null) continue;
                    Rigidbody rb = body.Rigidbody;
                    if (rb == null || rb.isKinematic || rb.IsSleeping()) continue;
                    if (rb.constraints != RigidbodyConstraints.None) continue;

                    Vector3 inertia = rb.inertiaTensor;
                    if (rb.mass <= 0f || inertia.x <= 0f || inertia.y <= 0f || inertia.z <= 0f) continue;

                    Vector3 linearGain = rb.GetAccumulatedForce(dt) / rb.mass;
                    if (rb.useGravity) linearGain += Physics.gravity;

                    Quaternion inertiaFrame = rb.rotation * rb.inertiaTensorRotation;
                    Vector3 torque = Quaternion.Inverse(inertiaFrame) * rb.GetAccumulatedTorque(dt);
                    Vector3 angularGain = inertiaFrame * new Vector3(torque.x / inertia.x, torque.y / inertia.y, torque.z / inertia.z);

                    Vector3 linear = (rb.linearVelocity + linearGain * dt) * Mathf.Max(0f, 1f - rb.linearDamping * dt);
                    Vector3 angular = (rb.angularVelocity + angularGain * dt) * Mathf.Max(0f, 1f - rb.angularDamping * dt);
                    linear = Vector3.ClampMagnitude(linear, rb.maxLinearVelocity);
                    angular = Vector3.ClampMagnitude(angular, rb.maxAngularVelocity);

                    // The engine moves the centre of mass and turns the body about it.
                    Vector3 centre = rb.worldCenterOfMass;
                    Quaternion startRotation = rb.rotation;
                    float turned = angular.magnitude * dt * Mathf.Rad2Deg;
                    Quaternion turn = turned > 0f ? Quaternion.AngleAxis(turned, angular.normalized) : Quaternion.identity;

                    info.PredLinear = linear;
                    info.PredAngular = angular;
                    info.PredRotation = turn * startRotation;
                    info.PredPosition = centre + linear * dt + turn * (rb.position - centre);
                    info.Predicted = true;
                    _anyPredicted = true;
                }
            }
            catch { }
        }

        /// <summary>
        /// Compares each body with its prediction. Nothing touched it: this is the test
        /// of the prediction itself. Only sticks it is immovable to touched it: whatever
        /// the difference is, the stick did it, and the body is put back.
        /// </summary>
        private static void AfterPhysics()
        {
            if (!_anyPredicted) return;
            _anyPredicted = false;

            try
            {
                foreach (BodyInfo info in _byBodies.Values)
                {
                    int immovable = Interlocked.Exchange(ref info.StepImmovable, 0);
                    int vanilla = Interlocked.Exchange(ref info.StepVanilla, 0);
                    int other = Interlocked.Exchange(ref info.StepOther, 0);
                    if (!info.Predicted) continue;
                    info.Predicted = false;

                    PlayerBody body = info.Body;
                    if (body == null) continue;
                    Rigidbody rb = body.Rigidbody;
                    if (rb == null || rb.isKinematic || rb.IsSleeping()) continue;

                    Vector3 linearOff = rb.linearVelocity - info.PredLinear;
                    Vector3 angularOff = rb.angularVelocity - info.PredAngular;
                    bool velocityOff = linearOff.sqrMagnitude > LinearTolerance * LinearTolerance
                                    || angularOff.sqrMagnitude > AngularTolerance * AngularTolerance;

                    if (immovable + vanilla == 0)
                    {
                        if (other != 0) continue;

                        bool poseOff = (rb.position - info.PredPosition).sqrMagnitude > PositionTolerance * PositionTolerance
                                    || Quaternion.Angle(rb.rotation, info.PredRotation) > RotationTolerance;
                        if (velocityOff || poseOff) info.MatchingSteps = 0;
                        else if (info.MatchingSteps < TrustAfterSteps) info.MatchingSteps++;
                        continue;
                    }

                    info.DbgStickSteps++;
                    if (other > 0) info.DbgMixedSteps++;

                    if (vanilla > 0 || other > 0 || !velocityOff) continue;
                    if (info.MatchingSteps < TrustAfterSteps) continue;

                    rb.linearVelocity = info.PredLinear;
                    rb.angularVelocity = info.PredAngular;
                    rb.position = info.PredPosition;
                    rb.rotation = info.PredRotation;
                    // The transform too, as Slash does for a stick. Set on the rigidbody
                    // alone, the pose only reaches the transform with the next physics
                    // step, and until then the transform still says where the stick
                    // pushed the body to. The body's own controllers read the transform
                    // on the next tick (KeepUpright its up axis, Hover its position,
                    // Movement its turn axis), so they would answer a hit that is gone.
                    rb.transform.SetPositionAndRotation(info.PredPosition, info.PredRotation);
                    info.DbgPutBack++;
                }
            }
            catch { }
        }

        // ── contact modification ────────────────────────────────────────────

        private static void Subscribe()
        {
            if (_subscribed) return;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModify;
            _subscribed = true;
            HookLoop();
        }

        internal static void Unsubscribe()
        {
            if (_subscribed)
            {
                Physics.ContactModifyEvent -= OnContactModify;
                Physics.ContactModifyEventCCD -= OnContactModify;
                _subscribed = false;
            }
            UnhookLoop();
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
                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    if (pair.contactCount == 0) continue;

                    EntityId first = pair.bodyEntityId, second = pair.otherBodyEntityId;
                    bool firstIsStick = _stickBodies.Contains(first);
                    bool secondIsStick = _stickBodies.Contains(second);

                    // Stick on stick is left alone (that is Slash's business).
                    if (firstIsStick && secondIsStick) continue;

                    if (!firstIsStick && !secondIsStick)
                    {
                        // No stick in it. Only noted on any body involved: this step,
                        // something that IS allowed to move the body touched it.
                        if (_playerBodies.TryGetValue(first, out BodyInfo a)) Interlocked.Increment(ref a.StepOther);
                        if (_playerBodies.TryGetValue(second, out BodyInfo b)) Interlocked.Increment(ref b.StepOther);
                        continue;
                    }

                    bool firstIsBody = secondIsStick;
                    if (!_playerBodies.TryGetValue(firstIsBody ? first : second, out BodyInfo body)) continue;
                    EntityId bodyCollider = firstIsBody ? pair.colliderEntityId : pair.otherColliderEntityId;

                    // Which switch this contact answers to: the pad one for a pad, else
                    // the one for the role of the body that was touched.
                    bool immovable = _padColliders.Contains(bodyCollider) ? pads
                                   : body.IsGoalie ? goalies
                                   : skaters;
                    if (!immovable)
                    {
                        Interlocked.Increment(ref body.StepVanilla);
                        continue;
                    }
                    Interlocked.Increment(ref body.StepImmovable);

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
