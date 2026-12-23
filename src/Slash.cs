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
// With SlashVanillaFromBlade on (the default) the vanilla part is the blade and nothing
// else: the place where each stick's own blade starts, measured from its blade
// colliders when the stick is registered, takes the place of SlashVanillaFrom for that
// stick. A fraction cannot say "the blade": it sits at a different place on a goalie
// stick, and on a stick whose blade another mod has made longer. A stick whose blade
// cannot be found keeps SlashVanillaFrom.
//
// PASSING THROUGH (SlashPassThrough). The rule above only shifts weight between the
// two sticks: the heavier side wins, and two sticks that meet at the same height weigh
// the same and lock however hard they are pushed, as in vanilla. So above the vanilla
// part there is a second rule: two sticks pushed into each other hard enough go
// through each other. "Hard enough" is measured in metres. Every stick is pulled toward
// where its player aims it, and how far it is from there is what it pushes with. At
// the point where the two sticks touch, the gap between where the two players want
// that point of their stick to be, taken along the line the sticks press on, is how
// far the two aims would drive the sticks through each other. Once that reaches
// SlashPassThroughPush the contact is dropped, and it stays dropped until the sticks
// no longer overlap, so a stick is never caught halfway through. Only where neither
// stick is touched on its vanilla part: a blade always blocks.
//
// It is done with PhysX contact modification: for each stick-on-stick contact, the
// struck stick's inverse mass and inverse inertia are scaled by that 0..1 factor for
// that contact only. Zero makes it infinitely heavy as far as the other stick is
// concerned, so the hit cannot translate or rotate it, while its owner still moves it
// freely. Each stick in a contact gets its own factor from where IT was touched.
//
// That rule is not enough on its own. StickOnBodyImmovable found it for bodies on
// B1231 (a body whose every stick contact was zeroed was still turned), and on the beta
// a stick struck on its immovable part is still moved. So there is the same second line
// of defence here, which does not care how the hit got through (SlashPutBack, on by
// default). Right before each physics step every stick's motion is predicted from its
// own forces alone, as if nothing touched it. After the step, if the only thing that
// touched a stick was another stick on its immovable part and the stick is not where
// the prediction put it, it is put back. The prediction is checked on every step in
// which nothing touched the stick at all and is only acted on while it keeps matching,
// so a wrong prediction never moves a stick. A step in which the stick also touched
// something that is allowed to move it (the ice, the boards, the puck, a body, another
// stick on its movable part) is left alone.
//
// Sticks are recognised by rigidbody, not by collider, so a collider added to a stick
// after it was registered is covered as well, and the contact flag on a stick's
// colliders is checked again once a second.
//
// DebugSlashTrace (CompTweaks) logs what is found, see Describe and LogSummary.
//
// Server only: stick physics is simulated on the server and replicated, so there is
// nothing for a client to do and nothing to sync.
//
// Not to be confused with HighSticking (src/StickAnglePatch.cs), which lets a player
// raise their own stick further and has nothing to do with collisions.

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class Slash
    {
        /// <summary>One stick: where it is this tick, what touched it this step, where it should end the step.</summary>
        private sealed class StickInfo
        {
            public Stick Stick;
            public Rigidbody Body;
            public EntityId BodyId;

            // The stick's solid colliders as of the last hierarchy read.
            public Collider[] Colliders;
            public float NextFlagTime;
            public float NextRescanTime;

            // Fixed at registration, in the stick's own space.
            public Vector3 KnobLocal;
            public Vector3 TipLocal;

            // Where the blade starts, as a fraction of the way from the knob to the
            // blade tip. NaN when the stick's blade could not be found.
            public float BladeStart = float.NaN;

            // Tells this stick apart in the table of sticks passing through each other.
            public int Serial;

            // How far the stick is from where its player aims it, refreshed every
            // physics tick, in world space: the shaft handle, the way from it to the
            // blade handle, how far the shaft handle is from its target, and how that
            // changes on the way to the blade handle.
            public bool HasPull;
            public Vector3 ShaftHandle, HandleSpan, ShaftPull, PullSpan;
            public float HandleSpanSqr;

            // Refreshed every physics tick, in world space.
            public Vector3 Knob;
            public Vector3 Axis;          // knob -> blade tip
            public float AxisSqrLength;
            public bool HasPose;

            // What touched the stick during the current physics step, counted by the
            // contact callback and read once the step is over.
            public int StepImmovable;   // another stick, on this stick's immovable part
            public int StepCcd;         // ... of which reported by the engine's sweep (CCD) pass
            public int StepSoft;        // another stick, where this stick may be moved
            public int StepWorld;       // ice, boards, glass, a goal frame
            public int StepPuck;
            public int StepMoving;      // a body, or anything else with a rigidbody

            // Every stick pair the engine offered this step, touching or only within
            // its contact margin, by which part of THIS stick it was on. Kept until
            // the next step starts, for ImmovableToEveryStickTouchingIt.
            public int StepPairsImmovable;
            public int StepPairsMovable;

            // Where the stick ends the current step if nothing touches it.
            public bool Predicted;
            public Vector3 PredLinear, PredAngular, PredPosition;
            public Quaternion PredRotation;
            public int MatchingSteps;

            // DebugSlashTrace only.
            public bool Described;
            public float TraceNextLog;
            public int TrHitSteps, TrCcdSteps, TrHeld, TrMoved, TrPutBack, TrUntrusted, TrSwitchedOff;
            public int TrMixed, TrMixedSoft, TrMixedWorld, TrMixedPuck, TrMixedMoving;
            public float TrWorstLinear, TrWorstAngular;
            public int TrPassed;
            public int TrFree, TrFreeMatched;
            public float TrFreeWorstLinear, TrFreeWorstAngular, TrFreeWorstPosition, TrFreeWorstRotation;
        }

        // How far a stick may end a step from its prediction and still count as
        // matching. A hit that gets through is far outside these.
        private const float LinearTolerance = 0.02f;    // m/s
        private const float AngularTolerance = 0.05f;   // rad/s
        private const float PositionTolerance = 0.002f; // m
        private const float RotationTolerance = 0.3f;   // degrees

        // Untouched steps in a row the prediction has to match before it is acted on.
        private const int TrustAfterSteps = 10;

        // The engine offers a pair as soon as the two shapes are within its contact
        // margin, before they touch. Only a contact this close counts as "touched it
        // this step". Contacts further apart still get their mass scales.
        private const float TouchingSeparation = 0.005f; // m

        // How often a stick's known colliders are checked for the contact flag, and how
        // often its hierarchy is read again for colliders that were not there before.
        private const float FlagInterval = 1f;
        private const float RescanInterval = 10f;

        // How often the trace may write its summary for one stick.
        private const float TraceInterval = 5f;

        // The contact callback is handed entity IDs and may not run on the main thread,
        // so it never touches a Unity object: everything it reads is in these maps,
        // written from spawn hooks and FixedUpdate, never during a simulation step.
        // _byBody is keyed by the stick's RIGIDBODY, _byStick by the Stick component.
        private static readonly Dictionary<EntityId, StickInfo> _byBody = new Dictionary<EntityId, StickInfo>();
        private static readonly Dictionary<EntityId, StickInfo> _byStick = new Dictionary<EntityId, StickInfo>();

        // Copied out of the config each tick for the same reason.
        private static volatile bool _active;
        private static volatile bool _putBack;
        private static volatile bool _trace;
        private static volatile bool _vanillaFromBlade;
        private static volatile bool _passThrough;
        private static float _passThroughPush;
        private static float _immovableUntil;
        private static float _vanillaFrom;

        private static bool _subscribed;
        private static bool _anyPredicted;

        // Sticks going through each other (SlashPassThrough): for each pair of sticks,
        // the physics step in which the pass was last kept alive. Read and written from
        // the contact callback, which may not be on the main thread, so under a lock.
        private static readonly Dictionary<long, int> _passing = new Dictionary<long, int>();
        private static readonly List<long> _passingScratch = new List<long>();
        private static volatile int _step;
        private static int _nextSerial;

        // A pass is kept alive by a push that is still hard enough, or by the two
        // sticks still overlapping by more than this. Once neither holds it lapses.
        private const float PassKeepDepth = 0.005f; // m

        // Physics steps a pass outlives the last time it was kept alive. More than one,
        // because a pair of colliders is not offered on every step while it chatters.
        private const int PassGraceSteps = 2;

        // The lowest push the config may ask for. Below this two sticks resting on
        // each other would already count as pushed hard.
        private const float MinPassThroughPush = 0.05f; // m
        private const float DefaultPassThroughPush = 0.5f;

        // How far past either handle the pull is still read off the line through the two.
        private const float PullOvershoot = 0.5f;

        // A stick Register could not take: when Snapshot may try it again, and whether
        // the reason has been logged. Without these a stick that cannot be measured was
        // re-registered (a GetComponentsInChildren and an error line) on every physics
        // tick for as long as it lived.
        private static readonly Dictionary<EntityId, float> _retryRegisterAt = new Dictionary<EntityId, float>();
        private static readonly HashSet<EntityId> _loggedUnmeasurable = new HashSet<EntityId>();
        private const float RegisterRetrySeconds = 1f;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        private static bool TraceEnabled
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config != null && config.CompTweaks != null && config.CompTweaks.DebugSlashTrace;
            }
        }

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

        private static List<Collider> Collect(Stick stick)
        {
            var colliders = new List<Collider>();
            foreach (var c in stick.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger || c.attachedRigidbody != stick.Rigidbody) continue;
                colliders.Add(c);
            }
            return colliders;
        }

        internal static void Register(Stick stick)
        {
            if (stick == null || stick.Rigidbody == null || !IsServer) return;
            Unregister(stick);

            List<Collider> colliders = Collect(stick);
            if (colliders.Count == 0) return;

            if (!TryMeasure(stick, colliders, out Vector3 knobLocal, out Vector3 tipLocal, out float bladeStart))
            {
                if (_loggedUnmeasurable.Add(stick.GetEntityId()))
                    PluginCore.LogError("Slash: could not measure a stick, so slash does not apply to it.");
                return;
            }

            var info = new StickInfo
            {
                Stick = stick,
                Body = stick.Rigidbody,
                BodyId = stick.Rigidbody.GetEntityId(),
                Colliders = colliders.ToArray(),
                NextFlagTime = Time.fixedTime + FlagInterval,
                NextRescanTime = Time.fixedTime + RescanInterval,
                KnobLocal = knobLocal,
                TipLocal = tipLocal,
                BladeStart = bladeStart,
                Serial = ++_nextSerial,
            };
            // Without this flag PhysX never offers the pair for modification.
            foreach (Collider c in colliders) c.hasModifiableContacts = true;

            _byBody[info.BodyId] = info;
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
            if (_byBody.TryGetValue(info.BodyId, out var owner) && owner == info) _byBody.Remove(info.BodyId);
        }

        /// <summary>
        /// Keeps every solid collider of the stick routed through the contact callback.
        /// The after-step check relies on seeing ALL of a stick's contacts (a board it did
        /// not see would be undone along with the slash), so the flag is checked once a
        /// second on the colliders already known, and the hierarchy is read again every
        /// ten seconds for any that were added since. A changed set is measured again.
        /// Returns the stick's current record, or null if it could not be registered again.
        /// </summary>
        private static StickInfo CheckColliders(Stick stick, StickInfo info)
        {
            float now = Time.fixedTime;
            info.NextFlagTime = now + FlagInterval;

            if (now >= info.NextRescanTime)
            {
                info.NextRescanTime = now + RescanInterval;
                List<Collider> current = Collect(stick);
                bool same = current.Count == info.Colliders.Length;
                for (int i = 0; same && i < current.Count; i++)
                    same = Array.IndexOf(info.Colliders, current[i]) >= 0;
                if (!same)
                {
                    if (_trace)
                        Debug.Log($"[COMPADJUST][SlashTrace] t={Time.time:F2} {Who(stick)}: the stick's colliders changed " +
                                  $"({info.Colliders.Length} before, {current.Count} now), measuring it again.");
                    Register(stick);
                    return _byStick.TryGetValue(stick.GetEntityId(), out var again) ? again : null;
                }
            }

            Collider[] known = info.Colliders;
            for (int i = 0; i < known.Length; i++)
            {
                Collider c = known[i];
                if (c == null || c.isTrigger || c.hasModifiableContacts) continue;
                c.hasModifiableContacts = true;
                if (_trace)
                    Debug.Log($"[COMPADJUST][SlashTrace] t={Time.time:F2} {Who(stick)}: collider '{c.name}' had lost its " +
                              "contact flag (its hits were not going through slash), set again.");
            }
            return info;
        }

        /// <summary>
        /// Finds the two ends of the stick: the knob and the tip of the blade, on the
        /// line that runs from the shaft handle to the blade handle. The handles are
        /// where the game holds the stick, not where it ends, so the ends are taken from
        /// how far the colliders actually reach along that line.
        /// </summary>
        private static bool TryMeasure(Stick stick, List<Collider> colliders, out Vector3 knobLocal, out Vector3 tipLocal,
                                       out float bladeStart)
        {
            knobLocal = tipLocal = Vector3.zero;
            bladeStart = float.NaN;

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
            bladeStart = MeasureBladeStart(stick, colliders, origin, dir, min, max);
            return true;
        }

        // A blade that would start before this fraction of the stick, or after that
        // one, was misread, and SlashVanillaFrom is used for the stick instead.
        private const float BladeStartMin = 0.4f;
        private const float BladeStartMax = 0.99f;

        /// <summary>
        /// Where the blade starts along the knob to tip line, as a fraction of it: the
        /// end nearest the knob of everything that makes up the blade. The blade is the
        /// game's blade collider and whatever shares its object (CurvedStick puts the
        /// slices of its curved blade there), plus anything tagged as a blade. Rolling
        /// the blade turns it about this same line, so the answer holds at any roll.
        /// NaN when there is no such collider or the answer makes no sense.
        /// </summary>
        private static float MeasureBladeStart(Stick stick, List<Collider> colliders, Vector3 origin, Vector3 dir,
                                               float min, float max)
        {
            try
            {
                StickMesh stickMesh = stick.StickMesh;
                Collider gameBlade = stickMesh != null ? stickMesh.BladeCollider : null;
                GameObject bladeObject = gameBlade != null ? gameBlade.gameObject : null;

                float start = float.PositiveInfinity;
                foreach (Collider c in colliders)
                {
                    if (c == null) continue;
                    if (c.gameObject != bladeObject && !c.CompareTag("Stick Blade")) continue;

                    // The mesh itself where it can be read: a blade stands at an angle
                    // to the shaft, and the corners of its box reach back further up the
                    // stick than the blade does.
                    Transform t = c.transform;
                    Mesh mesh = c is MeshCollider meshCollider ? meshCollider.sharedMesh : null;
                    Vector3[] points = mesh != null && mesh.isReadable ? mesh.vertices : null;
                    if (points == null || points.Length == 0)
                    {
                        if (!TryLocalBounds(c, out Bounds b)) continue;
                        points = new Vector3[8];
                        for (int i = 0; i < 8; i++)
                            points[i] = b.center + Vector3.Scale(b.extents,
                                new Vector3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f));
                    }

                    for (int i = 0; i < points.Length; i++)
                    {
                        Vector3 inStick = stick.transform.InverseTransformPoint(t.TransformPoint(points[i]));
                        float along = Vector3.Dot(inStick - origin, dir);
                        if (along < start) start = along;
                    }
                }
                if (float.IsInfinity(start)) return float.NaN;

                float fraction = (start - min) / (max - min);
                return fraction >= BladeStartMin && fraction <= BladeStartMax ? fraction : float.NaN;
            }
            catch
            {
                return float.NaN;
            }
        }

        /// <summary>
        /// Where the vanilla part of <paramref name="stick"/> starts: at its blade when
        /// that is asked for and known, at SlashVanillaFrom otherwise. Never before the
        /// end of the immovable part, which wins where the two overlap.
        /// </summary>
        private static float VanillaFrom(StickInfo stick, bool fromBlade, float immovableUntil, float vanillaFrom)
        {
            if (!fromBlade) return vanillaFrom;
            float blade = stick.BladeStart;
            if (!(blade > 0f)) return vanillaFrom;
            return blade > immovableUntil ? blade : immovableUntil;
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
                _putBack = cfg.SlashPutBack;
                _vanillaFromBlade = cfg.SlashVanillaFromBlade;
                // Written this way round so a NaN in the config falls back too.
                float push = cfg.SlashPassThroughPush;
                if (!(push >= MinPassThroughPush)) push = float.IsNaN(push) ? DefaultPassThroughPush : MinPassThroughPush;
                _passThroughPush = push;
                _passThrough = cfg.SlashPassThrough;
                _trace = TraceEnabled;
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

            if (Time.fixedTime >= info.NextFlagTime)
            {
                info = CheckColliders(stick, info);
                if (info == null) return;
            }

            Transform t = stick.transform;
            info.Knob = t.TransformPoint(info.KnobLocal);
            info.Axis = t.TransformPoint(info.TipLocal) - info.Knob;
            info.AxisSqrLength = info.Axis.sqrMagnitude;
            info.HasPose = info.AxisSqrLength > 1e-6f;

            // Where the stick is against where it is aimed, for the pass-through rule.
            // The targets are placed by the positioner's own tick, which may come after
            // this one: a tick old at worst.
            info.HasPull = false;
            if (_passThrough)
            {
                StickPositioner positioner = stick.StickPositioner;
                if (positioner != null)
                {
                    Vector3 shaftHandle = stick.ShaftHandlePosition;
                    Vector3 bladeHandle = stick.BladeHandlePosition;
                    Vector3 shaftPull = positioner.ShaftTargetPosition - shaftHandle;
                    info.ShaftHandle = shaftHandle;
                    info.HandleSpan = bladeHandle - shaftHandle;
                    info.HandleSpanSqr = info.HandleSpan.sqrMagnitude;
                    info.ShaftPull = shaftPull;
                    info.PullSpan = positioner.BladeTargetPosition - bladeHandle - shaftPull;
                    info.HasPull = info.HandleSpanSqr > 1e-6f;
                }
            }

            if (_trace)
            {
                if (!info.Described) Describe(stick, info);
                LogSummary(stick, info);
            }
        }

        // ── contact modification ────────────────────────────────────────────

        private static void Subscribe()
        {
            if (_subscribed) return;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModifyCcd;
            PhysicsStepHook.Add(BeforeStep, AfterStep);
            _subscribed = true;
        }

        internal static void Unsubscribe()
        {
            if (_subscribed)
            {
                Physics.ContactModifyEvent -= OnContactModify;
                Physics.ContactModifyEventCCD -= OnContactModifyCcd;
                PhysicsStepHook.Remove(BeforeStep, AfterStep);
                _subscribed = false;
            }
            _active = false;
            _anyPredicted = false;
            lock (_passing) _passing.Clear();
            _byBody.Clear();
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
            Physics.ContactModifyEventCCD -= OnContactModifyCcd;
            Physics.ContactModifyEvent += OnContactModify;
            Physics.ContactModifyEventCCD += OnContactModifyCcd;
        }

        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs) => Modify(pairs, false);

        // The engine's sweep pass for fast bodies (continuous collision detection). It
        // resolves the hit itself, and is told apart so the trace can say which pass a
        // hit that got through came from.
        private static void OnContactModifyCcd(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs) => Modify(pairs, true);

        private static void Modify(NativeArray<ModifiableContactPair> pairs, bool ccd)
        {
            if (!_active) return;

            try
            {
                float immovableUntil = _immovableUntil;
                float vanillaFrom = _vanillaFrom;
                bool fromBlade = _vanillaFromBlade;
                bool passThrough = _passThrough;
                float passThroughPush = _passThroughPush;

                for (int i = 0; i < pairs.Length; i++)
                {
                    ModifiableContactPair pair = pairs[i];
                    int count = pair.contactCount;
                    if (count == 0) continue;

                    EntityId first = pair.bodyEntityId, second = pair.otherBodyEntityId;
                    _byBody.TryGetValue(first, out StickInfo a);
                    _byBody.TryGetValue(second, out StickInfo b);
                    if (a == null && b == null) continue;
                    if (a == b) continue;

                    // One mass scale per pair, so a contact patch counts as its centre.
                    Vector3 point = Vector3.zero;
                    float nearest = float.PositiveInfinity;
                    for (int j = 0; j < count; j++)
                    {
                        point += pair.GetPoint(j);
                        float separation = pair.GetSeparation(j);
                        if (separation < nearest) nearest = separation;
                    }
                    point /= count;
                    bool touching = ccd || nearest <= TouchingSeparation;

                    if (a == null || b == null)
                    {
                        // A stick and something that is not a stick. Nothing to scale,
                        // only noted: this step something allowed to move the stick
                        // touched it.
                        if (!touching) continue;
                        StickInfo stick = a ?? b;
                        EntityId otherBody = a == null ? first : second;
                        EntityId otherCollider = a == null ? pair.colliderEntityId : pair.otherColliderEntityId;
                        if (!otherBody.IsValid()) Interlocked.Increment(ref stick.StepWorld);
                        else if (PluginCore.PuckIDs.Contains(otherCollider)) Interlocked.Increment(ref stick.StepPuck);
                        else Interlocked.Increment(ref stick.StepMoving);
                        continue;
                    }

                    if (!a.HasPose || !b.HasPose)
                    {
                        Interlocked.Increment(ref a.StepPairsMovable);
                        Interlocked.Increment(ref b.StepPairsMovable);
                        // Where it was touched is not known, so it is left vanilla, and
                        // counted as a hit that may move both.
                        if (touching)
                        {
                            Interlocked.Increment(ref a.StepSoft);
                            Interlocked.Increment(ref b.StepSoft);
                        }
                        continue;
                    }

                    float alongA = Along(a, point), alongB = Along(b, point);
                    float vanillaFromA = VanillaFrom(a, fromBlade, immovableUntil, vanillaFrom);
                    float vanillaFromB = VanillaFrom(b, fromBlade, immovableUntil, vanillaFrom);

                    // Neither stick touched on its vanilla part, and pushed into each
                    // other hard enough (or already on their way through): no contact.
                    if (passThrough && alongA < vanillaFromA && alongB < vanillaFromB
                        && Passes(a, b, point, pair.GetNormal(0), nearest, passThroughPush))
                    {
                        for (int j = 0; j < count; j++) pair.IgnoreContact(j);
                        if (_trace)
                        {
                            Interlocked.Increment(ref a.TrPassed);
                            Interlocked.Increment(ref b.TrPassed);
                        }
                        continue;
                    }

                    float scaleA = Movability(alongA, immovableUntil, vanillaFromA);
                    float scaleB = Movability(alongB, immovableUntil, vanillaFromB);
                    if (scaleA > 0f) Interlocked.Increment(ref a.StepPairsMovable);
                    else Interlocked.Increment(ref a.StepPairsImmovable);
                    if (scaleB > 0f) Interlocked.Increment(ref b.StepPairsMovable);
                    else Interlocked.Increment(ref b.StepPairsImmovable);
                    if (touching)
                    {
                        Note(a, scaleA, ccd);
                        Note(b, scaleB, ccd);
                    }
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

        private static void Note(StickInfo stick, float scale, bool ccd)
        {
            if (scale > 0f)
            {
                Interlocked.Increment(ref stick.StepSoft);
                return;
            }
            Interlocked.Increment(ref stick.StepImmovable);
            if (ccd) Interlocked.Increment(ref stick.StepCcd);
        }

        /// <summary>
        /// Whether two sticks touching at <paramref name="point"/> go through each other
        /// this step: they are pushed into each other by <paramref name="limit"/> metres
        /// or more, or they were a moment ago and have not come apart yet.
        /// </summary>
        private static bool Passes(StickInfo a, StickInfo b, Vector3 point, Vector3 normal, float nearest, float limit)
        {
            // How far apart the two players want this point of their sticks, along the
            // line the sticks press on. Either sign: two sticks pulled apart that hard
            // are leaving each other anyway, and dropping their contact changes nothing.
            bool hard = false;
            if (a.HasPull && b.HasPull)
            {
                float push = Mathf.Abs(Vector3.Dot(PullAt(a, point) - PullAt(b, point), normal));
                hard = push >= limit;
            }

            long key = a.Serial < b.Serial ? ((long)a.Serial << 32) | (uint)b.Serial : ((long)b.Serial << 32) | (uint)a.Serial;
            int step = _step;
            lock (_passing)
            {
                bool alive = _passing.TryGetValue(key, out int last) && step - last <= PassGraceSteps;
                if (hard || (alive && nearest < -PassKeepDepth))
                {
                    _passing[key] = step;
                    return true;
                }
                // Still alive, but nothing keeps it so: the sticks are almost clear of
                // each other. Dropped for the rest of its grace, so that every pair of
                // colliders of the two sticks comes back in the same step.
                return alive;
            }
        }

        // How far a point of the stick is from where its player aims it: read off the
        // line between the two handles, each of which the game pulls to its own target.
        private static Vector3 PullAt(StickInfo s, Vector3 worldPoint)
        {
            float u = Vector3.Dot(worldPoint - s.ShaftHandle, s.HandleSpan) / s.HandleSpanSqr;
            u = Mathf.Clamp(u, -PullOvershoot, 1f + PullOvershoot);
            return s.ShaftPull + s.PullSpan * u;
        }

        // Position of a world point along a stick: 0 at the knob, 1 at the blade tip.
        private static float Along(StickInfo s, Vector3 worldPoint) =>
            Mathf.Clamp01(Vector3.Dot(worldPoint - s.Knob, s.Axis) / s.AxisSqrLength);

        /// <summary>
        /// Whether, in the physics step that just ran, every other stick that met this
        /// one met it on its immovable part. Such a stick is not held by those sticks:
        /// they cannot move it, so it is not a loaded spring. Anti-slingshot asks this
        /// before it counts a stick contact (see StickAntiSlingshot.OnContact). False
        /// while SlashDisabled is off, for a stick slash does not know, and when no
        /// stick pair was seen.
        /// </summary>
        internal static bool ImmovableToEveryStickTouchingIt(Stick stick)
        {
            if (!_active || stick == null) return false;
            if (!_byStick.TryGetValue(stick.GetEntityId(), out StickInfo info)) return false;
            return Volatile.Read(ref info.StepPairsImmovable) > 0 && Volatile.Read(ref info.StepPairsMovable) == 0;
        }

        // ── after-step check ────────────────────────────────────────────────

        /// <summary>
        /// Works out where each stick ends the coming step if nothing touches it: its
        /// velocity plus everything scripts asked for this tick, damped and capped the
        /// way the engine does it, and the pose that velocity carries it to.
        /// </summary>
        private static void BeforeStep(float dt)
        {
            _anyPredicted = false;
            if (!_active || dt <= 0f) return;

            // Counted here, on the main thread, between two steps: the contact callback
            // only reads it. Passes nothing has kept alive are dropped now and then.
            int step = _step + 1;
            _step = step;
            if (step % 512 == 0) ForgetOldPasses(step);

            try
            {
                // The engine does this itself right after; done here so a stick a script
                // moved this tick is already where the step will have it. Not a second
                // cost: once done here the engine's own pass finds nothing left to move.
                Physics.SyncTransforms();

                foreach (StickInfo info in _byStick.Values)
                {
                    info.Predicted = false;
                    Interlocked.Exchange(ref info.StepImmovable, 0);
                    Interlocked.Exchange(ref info.StepCcd, 0);
                    Interlocked.Exchange(ref info.StepSoft, 0);
                    Interlocked.Exchange(ref info.StepWorld, 0);
                    Interlocked.Exchange(ref info.StepPuck, 0);
                    Interlocked.Exchange(ref info.StepMoving, 0);
                    Interlocked.Exchange(ref info.StepPairsImmovable, 0);
                    Interlocked.Exchange(ref info.StepPairsMovable, 0);

                    Rigidbody rb = info.Body;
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

                    // The engine moves the centre of mass and turns the stick about it.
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

        private static void ForgetOldPasses(int step)
        {
            lock (_passing)
            {
                if (_passing.Count == 0) return;
                _passingScratch.Clear();
                foreach (KeyValuePair<long, int> entry in _passing)
                    if (step - entry.Value > PassGraceSteps) _passingScratch.Add(entry.Key);
                for (int i = 0; i < _passingScratch.Count; i++) _passing.Remove(_passingScratch[i]);
                _passingScratch.Clear();
            }
        }

        /// <summary>
        /// Compares each stick with its prediction. Nothing touched it: this is the test
        /// of the prediction itself. Only another stick on its immovable part touched it:
        /// whatever the difference is, that hit did it, and the stick is put back.
        /// </summary>
        private static void AfterStep(float dt)
        {
            if (!_anyPredicted) return;
            _anyPredicted = false;

            try
            {
                bool trace = _trace;
                foreach (StickInfo info in _byStick.Values)
                {
                    int immovable = Interlocked.Exchange(ref info.StepImmovable, 0);
                    int ccd = Interlocked.Exchange(ref info.StepCcd, 0);
                    int soft = Interlocked.Exchange(ref info.StepSoft, 0);
                    int world = Interlocked.Exchange(ref info.StepWorld, 0);
                    int puck = Interlocked.Exchange(ref info.StepPuck, 0);
                    int moving = Interlocked.Exchange(ref info.StepMoving, 0);
                    if (!info.Predicted) continue;
                    info.Predicted = false;

                    Rigidbody rb = info.Body;
                    if (rb == null || rb.isKinematic || rb.IsSleeping()) continue;

                    float linearOff = (rb.linearVelocity - info.PredLinear).magnitude;
                    float angularOff = (rb.angularVelocity - info.PredAngular).magnitude;
                    bool velocityOff = linearOff > LinearTolerance || angularOff > AngularTolerance;

                    int allowed = soft + world + puck + moving;
                    if (immovable == 0)
                    {
                        if (allowed != 0) continue;

                        // Nothing touched it: the test of the prediction.
                        float positionOff = (rb.position - info.PredPosition).magnitude;
                        float rotationOff = Quaternion.Angle(rb.rotation, info.PredRotation);
                        bool matches = !velocityOff && positionOff <= PositionTolerance && rotationOff <= RotationTolerance;
                        if (!matches) info.MatchingSteps = 0;
                        else if (info.MatchingSteps < TrustAfterSteps) info.MatchingSteps++;

                        if (trace)
                        {
                            info.TrFree++;
                            if (matches) info.TrFreeMatched++;
                            if (linearOff > info.TrFreeWorstLinear) info.TrFreeWorstLinear = linearOff;
                            if (angularOff > info.TrFreeWorstAngular) info.TrFreeWorstAngular = angularOff;
                            if (positionOff > info.TrFreeWorstPosition) info.TrFreeWorstPosition = positionOff;
                            if (rotationOff > info.TrFreeWorstRotation) info.TrFreeWorstRotation = rotationOff;
                        }
                        continue;
                    }

                    // Struck on its immovable part this step.
                    if (trace)
                    {
                        info.TrHitSteps++;
                        if (ccd > 0) info.TrCcdSteps++;
                    }

                    if (allowed > 0)
                    {
                        // Something that may move it touched it too. The two cannot be
                        // told apart afterwards, so the step is left as it is.
                        if (trace)
                        {
                            info.TrMixed++;
                            if (soft > 0) info.TrMixedSoft++;
                            if (world > 0) info.TrMixedWorld++;
                            if (puck > 0) info.TrMixedPuck++;
                            if (moving > 0) info.TrMixedMoving++;
                        }
                        continue;
                    }

                    if (!velocityOff)
                    {
                        if (trace) info.TrHeld++;
                        continue;
                    }

                    if (trace)
                    {
                        info.TrMoved++;
                        if (linearOff > info.TrWorstLinear) info.TrWorstLinear = linearOff;
                        if (angularOff > info.TrWorstAngular) info.TrWorstAngular = angularOff;
                    }

                    if (!_putBack)
                    {
                        if (trace) info.TrSwitchedOff++;
                        continue;
                    }
                    if (info.MatchingSteps < TrustAfterSteps)
                    {
                        if (trace) info.TrUntrusted++;
                        continue;
                    }

                    rb.linearVelocity = info.PredLinear;
                    rb.angularVelocity = info.PredAngular;
                    rb.position = info.PredPosition;
                    rb.rotation = info.PredRotation;
                    // The transform too, so the stick's own controllers do not read the
                    // struck pose on the next tick and push against a hit that is gone.
                    rb.transform.SetPositionAndRotation(info.PredPosition, info.PredRotation);
                    if (trace) info.TrPutBack++;
                }
            }
            catch { }
        }

        // ── trace (DebugSlashTrace) ─────────────────────────────────────────

        private static string Who(Stick stick)
        {
            Player player = stick != null ? stick.Player : null;
            return player != null ? $"{player.Username}'s stick" : "a stick";
        }

        /// <summary>
        /// Once per stick: how it was measured and what it is made of. A wrong length or
        /// a collider that should not be there shows up here.
        /// </summary>
        private static void Describe(Stick stick, StickInfo info)
        {
            info.Described = true;
            info.TraceNextLog = Time.fixedTime + TraceInterval;
            try
            {
                var parts = new StringBuilder();
                foreach (Collider c in info.Colliders)
                {
                    if (c == null) continue;
                    if (parts.Length > 0) parts.Append(", ");
                    parts.Append($"'{c.name}' ({c.GetType().Name}, tag {c.tag}, layer {LayerMask.LayerToName(c.gameObject.layer)}" +
                                 $"{(c.enabled && c.gameObject.activeInHierarchy ? "" : ", off")})");
                }

                float length = (info.TipLocal - info.KnobLocal).magnitude;
                float handles = (stick.BladeHandleLocalPosition - stick.ShaftHandleLocalPosition).magnitude;
                Rigidbody rb = info.Body;
                bool fromBlade = _vanillaFromBlade;
                float vanillaFrom = VanillaFrom(info, fromBlade, _immovableUntil, _vanillaFrom);
                string blade = float.IsNaN(info.BladeStart)
                    ? "its blade could not be found"
                    : $"its blade starts {length * info.BladeStart:F2} m from the knob ({info.BladeStart:F2} of the way)";
                Debug.Log($"[COMPADJUST][SlashTrace] t={Time.time:F2} {Who(stick)} measured: {length:F2} m from knob to blade tip " +
                          $"(the game's two handles are {handles:F2} m apart), {blade}, so it cannot be moved over its first " +
                          $"{length * _immovableUntil:F2} m from the knob and is vanilla from {length * vanillaFrom:F2} m on " +
                          $"(SlashImmovableUntil {_immovableUntil:F2}, SlashVanillaFrom {_vanillaFrom:F2}, " +
                          $"SlashVanillaFromBlade {(fromBlade ? "on" : "off")}, SlashPassThrough " +
                          $"{(_passThrough ? $"on at {_passThroughPush:F2} m" : "off")}). " +
                          $"Colliders: {parts}. Rigidbody: mass {rb.mass:F2}, collision detection {rb.collisionDetectionMode}, " +
                          $"max angular velocity {rb.maxAngularVelocity:F1} rad/s, physics stepped by {Physics.simulationMode}, " +
                          $"step {Time.fixedDeltaTime * 1000f:F1} ms. SlashPutBack {(_putBack ? "on" : "OFF")}.");
            }
            catch { }
        }

        /// <summary>
        /// At most every few seconds per stick, and only when the stick was struck on its
        /// immovable part in that time: what the contact rule held, what got through, and
        /// what the after-step check did about it.
        /// </summary>
        private static void LogSummary(Stick stick, StickInfo info)
        {
            float now = Time.fixedTime;
            if (now < info.TraceNextLog) return;
            info.TraceNextLog = now + TraceInterval;

            int hits = info.TrHitSteps;
            int passed = Interlocked.Exchange(ref info.TrPassed, 0);
            try
            {
                if (passed > 0)
                    Debug.Log($"[COMPADJUST][SlashTrace] t={Time.time:F2} {Who(stick)}, last {TraceInterval:F0} s: went through " +
                              $"another stick, or let one through, on {passed} contacts (SlashPassThrough, pushed " +
                              $"{_passThroughPush:F2} m or more into each other).");

                if (hits > 0)
                {
                    bool trusted = info.MatchingSteps >= TrustAfterSteps;
                    var line = new StringBuilder();
                    line.Append($"[COMPADJUST][SlashTrace] t={Time.time:F2} {Who(stick)}, last {TraceInterval:F0} s: struck on its " +
                                $"immovable part in {hits} physics steps ({info.TrCcdSteps} of them reported by the engine's sweep pass for fast hits). ");
                    line.Append($"Not moved in {info.TrHeld}. Moved anyway in {info.TrMoved}");
                    if (info.TrMoved > 0)
                        line.Append($" (by up to {info.TrWorstLinear:F2} m/s and {info.TrWorstAngular * Mathf.Rad2Deg:F0} deg/s): " +
                                    $"put back in {info.TrPutBack}, left because the prediction is not trusted in {info.TrUntrusted}, " +
                                    $"left because SlashPutBack is off in {info.TrSwitchedOff}");
                    line.Append($". Left alone in {info.TrMixed} because something that may move it touched it in the same step");
                    if (info.TrMixed > 0)
                        line.Append($" (ice, boards or other fixed things {info.TrMixedWorld}, puck {info.TrMixedPuck}, " +
                                    $"a body or other moving thing {info.TrMixedMoving}, the movable part of a stick {info.TrMixedSoft})");
                    line.Append($". Prediction {(trusted ? "trusted" : "NOT trusted")}: it matched {info.TrFreeMatched} of {info.TrFree} " +
                                $"steps in which nothing touched the stick");
                    if (info.TrFree > info.TrFreeMatched)
                        line.Append($" (worst miss {info.TrFreeWorstLinear:F3} m/s, {info.TrFreeWorstAngular:F3} rad/s, " +
                                    $"{info.TrFreeWorstPosition * 1000f:F1} mm, {info.TrFreeWorstRotation:F2} deg)");
                    line.Append('.');
                    Debug.Log(line.ToString());
                }
            }
            catch { }

            info.TrHitSteps = info.TrCcdSteps = info.TrHeld = info.TrMoved = info.TrPutBack = info.TrUntrusted = info.TrSwitchedOff = 0;
            info.TrMixed = info.TrMixedSoft = info.TrMixedWorld = info.TrMixedPuck = info.TrMixedMoving = 0;
            info.TrWorstLinear = info.TrWorstAngular = 0f;
            info.TrFree = info.TrFreeMatched = 0;
            info.TrFreeWorstLinear = info.TrFreeWorstAngular = info.TrFreeWorstPosition = info.TrFreeWorstRotation = 0f;
        }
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
