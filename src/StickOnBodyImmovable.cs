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

        private sealed class StickInfo
        {
            public int RigidbodyId;

            // Debug, see LogCounters.
            public float DbgNextLog;
        }

        /// <summary>One body, reduced to what the contact callback needs.</summary>
        private sealed class BodyInfo
        {
            public int RigidbodyId;
            public int[] PadColliderIds;
            public PlayerBody Body;
            public float NextFlagTime;

            // Refreshed every physics tick: a body can be registered before its player
            // (and so its role) is known.
            public volatile bool IsGoalie;

            // What touched the body during the current physics step, counted by the
            // contact callback and read once the step is over.
            public int StepImmovable, StepVanilla, StepOther;
            public volatile int LastOtherCollider;

            // Where the body ends the current step if nothing touches it.
            public bool Predicted;
            public Vector3 StartAngular;
            public Vector3 PredLinear, PredAngular, PredPosition;
            public Quaternion PredRotation;
            public int MatchingSteps;

            // Debug, see LogCounters.
            public int DbgImmovable, DbgCcd, DbgVanilla;
            public int DbgStickSteps, DbgMixedSteps, DbgUndone, DbgMisses, DbgOtherCollider;
            public Vector3 DbgContactSpin, DbgForceSpin;
            public float DbgContactPush;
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
                Body = body,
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

            // Safety net for anything that spawned before the server role was known or
            // before the plugin was enabled. Two dictionary lookups once registered.
            if (!_bySticks.ContainsKey(stick.GetInstanceID())) RegisterStick(stick);

            if (!_bySticks.TryGetValue(stick.GetInstanceID(), out StickInfo stickInfo)) return;

            PlayerBody body = stick.PlayerBody;
            if (body == null) return;
            if (!_byBodies.TryGetValue(body.GetInstanceID(), out BodyInfo info))
            {
                RegisterBody(body);
                if (!_byBodies.TryGetValue(body.GetInstanceID(), out info)) return;
            }
            info.IsGoalie = IsGoalie(body.Player);
            if (Time.fixedTime >= info.NextFlagTime) FlagBodyColliders(body, info);

            LogCounters(stick, stickInfo, body, info);
        }

        /// <summary>
        /// Routes every contact of this body through the contact callback, so the
        /// after-step check knows about anything else that touched it. The check relies
        /// on seeing ALL of them (a board it did not see would be undone along with the
        /// stick), so this is repeated once a second to catch a collider added later.
        /// Only done while a switch is on; with all three off a body is never flagged.
        /// </summary>
        private static void FlagBodyColliders(PlayerBody body, BodyInfo info)
        {
            info.NextFlagTime = Time.fixedTime + 1f;
            foreach (Collider c in StickPatch.CollectBodyColliders(body))
            {
                if (c == null || c.isTrigger || c.hasModifiableContacts) continue;
                c.hasModifiableContacts = true;
            }
        }

        /// <summary>
        /// Debug only (EnableDebugLogs). One line a second per player whose body a stick
        /// touched, saying what the stick contacts did to the body and what was done
        /// about it, so a body that still moves can be traced.
        /// </summary>
        private static void LogCounters(Stick stick, StickInfo stickInfo, PlayerBody body, BodyInfo b)
        {
            float now = Time.fixedTime;
            if (now < stickInfo.DbgNextLog) return;
            stickInfo.DbgNextLog = now + 1f;

            int immovable = Interlocked.Exchange(ref b.DbgImmovable, 0);
            int ccd = Interlocked.Exchange(ref b.DbgCcd, 0);
            int vanilla = Interlocked.Exchange(ref b.DbgVanilla, 0);
            int stickSteps = b.DbgStickSteps, mixedSteps = b.DbgMixedSteps, undone = b.DbgUndone, misses = b.DbgMisses;
            Vector3 contactSpin = b.DbgContactSpin * Mathf.Rad2Deg, forceSpin = b.DbgForceSpin * Mathf.Rad2Deg;
            float contactPush = b.DbgContactPush;
            b.DbgStickSteps = b.DbgMixedSteps = b.DbgUndone = b.DbgMisses = 0;
            b.DbgContactSpin = b.DbgForceSpin = Vector3.zero;
            b.DbgContactPush = 0f;

            if (immovable + vanilla + stickSteps == 0) return;
            if (!CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs) return;

            string name = stick.Player != null ? stick.Player.Username.Value.ToString() : "?";
            string other = mixedSteps > 0 ? ColliderName(b.DbgOtherCollider) : "nothing";
            Vector3 spin = body.Rigidbody.angularVelocity * Mathf.Rad2Deg;
            PluginCore.Log($"[StickImmovable] {name} ({(b.IsGoalie ? "goalie" : "skater")}), last 1s. " +
                           $"Stick contacts on their body: made immovable={immovable} (of which CCD pass={ccd}), left vanilla={vanilla}. " +
                           $"Physics steps with a stick on them={stickSteps}, of which something else touched them too={mixedSteps} ({other}). " +
                           $"In those steps the contacts changed their spin by x={contactSpin.x:F0} y={contactSpin.y:F0} z={contactSpin.z:F0} deg/s " +
                           $"and their speed by {contactPush:F2} m/s; their own forces changed their spin by y={forceSpin.y:F0} deg/s. " +
                           $"Put back in {undone} steps. Prediction {(b.MatchingSteps >= TrustAfterSteps ? "trusted" : "NOT trusted")}, misses={misses}. " +
                           $"Collision modes: body={body.Rigidbody.collisionDetectionMode}, stick={stick.Rigidbody.collisionDetectionMode}. " +
                           $"Body spin now (deg/s) x={spin.x:F0} y={spin.y:F0} z={spin.z:F0}.");
        }

        private static string ColliderName(int colliderId)
        {
            try
            {
                // Debug only; the replacement takes an EntityId the contact pair does not give.
#pragma warning disable CS0618
                var c = Resources.InstanceIDToObject(colliderId) as Collider;
#pragma warning restore CS0618
                if (c == null) return "?";
                return $"{c.name} of {c.transform.root.name}, layer {LayerMask.LayerToName(c.gameObject.layer)}";
            }
            catch { return "?"; }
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

                    Vector3 startAngular = rb.angularVelocity;
                    Vector3 linear = (rb.linearVelocity + linearGain * dt) * Mathf.Max(0f, 1f - rb.linearDamping * dt);
                    Vector3 angular = (startAngular + angularGain * dt) * Mathf.Max(0f, 1f - rb.angularDamping * dt);
                    linear = Vector3.ClampMagnitude(linear, rb.maxLinearVelocity);
                    angular = Vector3.ClampMagnitude(angular, rb.maxAngularVelocity);

                    // The engine moves the centre of mass and turns the body about it.
                    Vector3 centre = rb.worldCenterOfMass;
                    Quaternion startRotation = rb.rotation;
                    float turned = angular.magnitude * dt * Mathf.Rad2Deg;
                    Quaternion turn = turned > 0f ? Quaternion.AngleAxis(turned, angular.normalized) : Quaternion.identity;

                    info.StartAngular = startAngular;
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
                        if (velocityOff || poseOff)
                        {
                            info.MatchingSteps = 0;
                            info.DbgMisses++;
                        }
                        else if (info.MatchingSteps < TrustAfterSteps) info.MatchingSteps++;
                        continue;
                    }

                    info.DbgStickSteps++;
                    info.DbgContactSpin += angularOff;
                    info.DbgContactPush += linearOff.magnitude;
                    info.DbgForceSpin += info.PredAngular - info.StartAngular;
                    if (other > 0)
                    {
                        info.DbgMixedSteps++;
                        info.DbgOtherCollider = info.LastOtherCollider;
                    }

                    if (vanilla > 0 || other > 0 || !velocityOff) continue;
                    if (info.MatchingSteps < TrustAfterSteps) continue;

                    rb.linearVelocity = info.PredLinear;
                    rb.angularVelocity = info.PredAngular;
                    rb.position = info.PredPosition;
                    rb.rotation = info.PredRotation;
                    info.DbgUndone++;
                }
            }
            catch { }
        }

        // ── contact modification ────────────────────────────────────────────

        private static void Subscribe()
        {
            if (_subscribed) return;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModifyCcd;
            _subscribed = true;
            HookLoop();
        }

        internal static void Unsubscribe()
        {
            if (_subscribed)
            {
                Physics.ContactModifyEvent -= OnContactModify;
                Physics.ContactModifyEventCCD -= OnContactModifyCcd;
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

        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs) =>
            ModifyContacts(pairs, false);

        private static void OnContactModifyCcd(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs) =>
            ModifyContacts(pairs, true);

        private static void ModifyContacts(NativeArray<ModifiableContactPair> pairs, bool ccdPass)
        {
            bool skaters = _skaters, goalies = _goalies, pads = _pads;
            if (!skaters && !goalies && !pads) return;

            try
            {
                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    if (pair.contactCount == 0) continue;

                    int first = pair.bodyInstanceID, second = pair.otherBodyInstanceID;
                    bool firstIsStick = _stickBodies.ContainsKey(first);
                    bool secondIsStick = _stickBodies.ContainsKey(second);

                    // Stick on stick is left alone (that is Slash's business).
                    if (firstIsStick && secondIsStick) continue;

                    if (!firstIsStick && !secondIsStick)
                    {
                        // No stick in it. Only noted on any body involved: this step,
                        // something that IS allowed to move the body touched it.
                        if (_playerBodies.TryGetValue(first, out BodyInfo a))
                        {
                            Interlocked.Increment(ref a.StepOther);
                            a.LastOtherCollider = pair.otherColliderInstanceID;
                        }
                        if (_playerBodies.TryGetValue(second, out BodyInfo b))
                        {
                            Interlocked.Increment(ref b.StepOther);
                            b.LastOtherCollider = pair.colliderInstanceID;
                        }
                        continue;
                    }

                    bool firstIsBody = secondIsStick;
                    if (!_playerBodies.TryGetValue(firstIsBody ? first : second, out BodyInfo body)) continue;
                    int bodyCollider = firstIsBody ? pair.colliderInstanceID : pair.otherColliderInstanceID;

                    // Which switch this contact answers to: the pad one for a pad, else
                    // the one for the role of the body that was touched.
                    bool immovable = _padColliders.Contains(bodyCollider) ? pads
                                   : body.IsGoalie ? goalies
                                   : skaters;
                    if (!immovable)
                    {
                        Interlocked.Increment(ref body.StepVanilla);
                        Interlocked.Increment(ref body.DbgVanilla);
                        continue;
                    }
                    Interlocked.Increment(ref body.StepImmovable);
                    Interlocked.Increment(ref body.DbgImmovable);
                    if (ccdPass) Interlocked.Increment(ref body.DbgCcd);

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
