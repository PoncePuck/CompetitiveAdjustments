// File: StickUnstuckRange.cs
// Stick unstuck: how far from its player's body a stick is in normal play.
//
// WHY THIS EXISTS. The whole-stick stuck rule (StickOnBodyCollisions) compares the
// stick's distance to its player's body with a number from the config, and the shaft
// rule (StickShaftUnstuck) falls back on such a distance. The right number depends
// on where the game holds a stick, and that is made of values kept in the prefabs and
// not in the code: where the aim pivot sits on the body, where the stick's handles
// and its origin are, where the point the stick is aimed from rests. So it is worked
// out here, on the server, from the real objects, once for each kind of stick, and
// written to the log. StickStuckDistance or StickUnstuckDistance left at 0 in the
// config uses the result directly.
//
// THE PART THAT IS EXACT. The game holds a stick by two points: the blade handle is
// pulled to the blade target and the shaft handle to the shaft target. The blade
// target is the point at full reach along the aim, dropped straight onto the ice when
// that point is under it. The stick is laid on the line from the focus point to the
// blade target. Every aim the player can ask for is tried (and a little past the
// limits, since the aim pivot is driven and overshoots), the pose the game would hold
// the stick in is built the way StickPositioner.GetStickPose builds it, and the
// furthest the stick's origin and its shaft handle come from the body's origin is
// kept. The stick's origin is what the whole-stick rule measures; going by the
// distances that rule has been run with, it is near the blade end. No raycast is used: the ice is taken as open and level
// under the player, which is where a stick reaches furthest. Boards and nets only
// ever pull the targets in.
//
// The targets the game really sets are watched as well. One that is further out than
// anything the sampling found (another feature moved it, or the sampling missed)
// raises the range, by a quarter of a metre at most.
//
// THE PART THAT IS AN ALLOWANCE. A stick does not sit on its targets while things
// move. Each handle is driven by gain x error minus damping x its own speed over
// the ice (Vector3PIDController with its default, DerivativeMeasurement.Velocity),
// so a stick carried along at a steady speed trails its targets by
// damping / gain seconds of travel: 20 / 500 = 0.04 s, 0.35 m at a sprint of
// 8.75 m/s and 0.6 m at 15 m/s. That is in the direction opposite to the travel, so
// it adds to the distance in full only when the stick reaches backwards along it
// (skating backwards with the stick out in front, or being knocked away from it).
// The gains are read from the stick, so a changed ShaftHandleProportionalGain is
// followed.
//
// On top of that a stick swung at the full aim speed runs on past where its target
// stops. A model of the two controllers (the damping is smoothed over about a tenth
// of a second, which leaves the stick springy) put one full-speed swing 0.3 to 0.4 m
// outside the range. Wiggled back and forth in time with its own spring, about four
// times a second, the model stick went more than a metre outside; no margin worth
// having covers that, and it is left to register.
//
// So distance cannot be both tight and safe on its own, and the stuck rules also ask
// whether something is holding the stick (StickUnstuckContact). From the range R:
//   held by something:  stuck = R + 0.05 m, unstuck = R - 0.20 m
//       A swing or a trailing stick touches nothing and never gets here. The
//       unstuck distance is under R so a stick that was let go comes well clear of
//       what held it; a stick held at full reach comes back on by being back at its
//       target instead (StickOnBodyCollisions).
//   whatever touches it, and with the contact condition off:
//                       stuck = R + lag at 15 m/s + 0.40 m  (R + 1.00)
//                       unstuck = R + lag at a sprint (9 m/s) + 0.10 m  (R + 0.46)
//       Past the lag of anything short of a dash on top of a sprint, plus one swing.
//
// The shaft rule measures against the shaft's target and not the body (see
// StickShaftUnstuck), and uses the range only for the second line.
//
// Server only, as the sticks are simulated there. Nothing here is checked in game:
// the model's geometry was guessed, which is why the range itself is measured here
// and only the allowances come from the model. Measured in game on a skater's stick:
// 2.64 m for the stick's origin, 2.79 m for the shaft handle.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    internal static class StickUnstuckRange
    {
        // Travel speeds the allowances are for, m/s. A sprint is 8.75; a dash adds 6.
        private const float SprintSpeed = 9f;
        private const float TopSpeed = 15f;

        // Past the lag: room to settle for the unstuck distance, one full-speed swing
        // for the stuck one.
        private const float UnstuckSlack = 0.10f;
        private const float SwingOvershoot = 0.40f;

        // For a stick that something is holding. The stuck distance is just past the
        // range: it was 0.15 past it, which in game was still called too far, and with
        // a contact asked for there is nothing the room was needed for. It cannot go
        // under the range: a stick at full reach that brushes something would count.
        //
        // The unstuck distance is under the range on purpose. Just above it (it was
        // 0.02 past) a stick let go at 2.70 m was back on a tick later at 2.58 and
        // caught again; 2.70 and 2.45 were tried in game and called way better. Under
        // the range used to mean a stick held at full reach never came back on; the
        // whole-stick rule now also brings back a stick that is at its target and no
        // further out than it is held, so that no longer follows.
        private const float HeldStuckMargin = 0.05f;
        private const float HeldUnstuckMargin = -0.2f;

        // damping / gain when the stick's own values cannot be read or make no sense.
        private const float DefaultLagPerSpeed = 0.04f;
        private const float MinLagPerSpeed = 0f;
        private const float MaxLagPerSpeed = 0.2f;

        // How far past the aim limits the aim is tried, degrees, and the steps.
        private const float AimOvershoot = 8f;
        private const float PitchStep = 5f;
        private const float YawStep = 7.5f;

        // The most the watched targets may add to what the sampling found.
        private const float MaxCorrection = 0.25f;

        // A body leaning further than this (the cosine of about 25 degrees) is not
        // measured from: the ice would cut the reach somewhere else than it does for a
        // player on their skates.
        private const float MinUpright = 0.9f;

        private const float RetryInterval = 1f;

        // How far above the aim pivot the ice probe starts, and how far down it looks.
        private const float IceProbeUp = 0.5f;
        private const float IceProbeLength = 5f;

        // A new furthest distance is logged (debug logs only) once it beats the last
        // one logged by this much.
        private const float PeakStep = 0.1f;

        internal sealed class Range
        {
            public string Kind;

            // The furthest the game holds each point from the body's origin, m: the
            // stick's origin and the shaft handle. Sampled, then raised by the targets
            // seen since.
            public float Blade, Shaft;
            public float SampledBlade, SampledShaft;

            // Seconds of travel a moving stick trails its targets by.
            public float LagPerSpeed;

            // The reach it was sampled at. A longer one later means it has to be done
            // again (a goalie's reach is cut while they are down).
            public float Reach;

            // Furthest seen in play while not counted as stuck. Debug logs only.
            public float PeakBlade, PeakShaft;

            public float UnstuckMargin => LagPerSpeed * SprintSpeed + UnstuckSlack;
            public float StuckMargin => LagPerSpeed * TopSpeed + SwingOvershoot;

            // With nothing known about what touches the stick: the wide margins.
            public float BladeStuck => Blade + StuckMargin;
            public float BladeUnstuck => Blade + UnstuckMargin;
            public float ShaftStuck => Shaft + StuckMargin;

            // For a stick that is being held by something (StickUnstuckContact): just
            // outside the range. A swing needs no room here, it touches nothing.
            public float BladeStuckHeld => Blade + HeldStuckMargin;
            public float BladeUnstuckHeld => Blade + HeldUnstuckMargin;
        }

        private static readonly Dictionary<long, Range> _ranges = new Dictionary<long, Range>();
        private static float _nextTryAt;
        private static bool _loggedError;
        private static int _iceMask = -1;

        private static bool _refsResolved;
        private static AccessTools.FieldRef<StickPositioner, GameObject> _raycastOriginRef;
        private static AccessTools.FieldRef<StickPositioner, GameObject> _bladeTargetRef;
        private static MethodInfo _focusMethod;
        private static readonly object[] _focusArgs = new object[2];

        private static bool DebugLogs =>
            CompetitiveAdjustments.ConfigManager.Config?.Dashfall?.EnableDebugLogs == true;

        private static void ResolveRefs()
        {
            if (_refsResolved) return;
            _refsResolved = true;

            try { _raycastOriginRef = AccessTools.FieldRefAccess<StickPositioner, GameObject>("raycastOrigin"); }
            catch { _raycastOriginRef = null; }
            try { _bladeTargetRef = AccessTools.FieldRefAccess<StickPositioner, GameObject>("bladeTarget"); }
            catch { _bladeTargetRef = null; }
            try { _focusMethod = AccessTools.Method(typeof(StickPositioner), "GetBladeTargetFocusPointLocalPosition", new[] { typeof(Vector3), typeof(Vector2) }); }
            catch { _focusMethod = null; }

            if (_raycastOriginRef == null || _focusMethod == null)
            {
                PluginCore.Log("[StickUnstuck] StickPositioner no longer has raycastOrigin or GetBladeTargetFocusPointLocalPosition: " +
                               "the normal range of a stick cannot be worked out. Stuck distances left at 0 fall back to the built-in " +
                               "ones for the whole stick, and the shaft is not checked.");
            }
        }

        /// <summary>For the plugin being disabled, and for a config that changed what is measured.</summary>
        internal static void Reset()
        {
            _ranges.Clear();
            _nextTryAt = 0f;
        }

        /// <summary>
        /// The range for this stick's kind, worked out the first time one is asked for
        /// and null until that has been possible. Called once per stick per tick on the
        /// server: it also holds the targets the game set this tick against the range.
        /// </summary>
        internal static Range For(Stick stick, PlayerBody body)
        {
            try
            {
                Player player = stick.Player;
                StickPositioner positioner = player != null ? player.StickPositioner : null;
                if (positioner == null) return null;

                // Role and stick length: a goalie's stick and body are other prefabs.
                long key = ((long)(int)player.Role << 32) | (uint)Mathf.RoundToInt(stick.Length * 1000f);

                if (!_ranges.TryGetValue(key, out Range range))
                {
                    float now = Time.unscaledTime;
                    if (now < _nextTryAt) return null;

                    range = Measure(stick, positioner, body, player);
                    if (range == null)
                    {
                        _nextTryAt = now + RetryInterval;
                        return null;
                    }
                    _ranges[key] = range;
                    Report(range);
                    return range;
                }

                float reach = positioner.Reach - 0.5f;
                if (reach > range.Reach + 0.01f)
                {
                    // Sampled while the reach was cut. Again, at the next tick.
                    _ranges.Remove(key);
                    return null;
                }

                // Only at the reach it was sampled at: a cut reach holds the stick
                // closer, and says nothing about how far it goes.
                if (reach > range.Reach - 0.01f)
                    Watch(range, stick, positioner, body.Rigidbody.transform.position);
                return range;
            }
            catch (Exception ex)
            {
                if (!_loggedError)
                {
                    _loggedError = true;
                    PluginCore.LogError($"[StickUnstuck] Working out a stick's normal range failed (reported once).\n{ex}");
                }
                _nextTryAt = Time.unscaledTime + RetryInterval;
                return null;
            }
        }

        /// <summary>
        /// Holds the targets the game set against the range, and raises it when one is
        /// further out. NaN compares false and changes nothing.
        /// </summary>
        private static void Watch(Range range, Stick stick, StickPositioner positioner, Vector3 bodyPosition)
        {
            float shaft = (positioner.ShaftTargetPosition - bodyPosition).magnitude;
            if (shaft > range.Shaft)
                range.Shaft = Mathf.Min(shaft, range.SampledShaft + MaxCorrection);

            if (_bladeTargetRef == null) return;
            GameObject bladeTarget = _bladeTargetRef(positioner);
            if (bladeTarget == null) return;

            // Where the stick's origin is held: GetStickPose, from the placed target.
            Transform target = bladeTarget.transform;
            float blade = (target.position - target.rotation * stick.BladeHandleLocalPosition - bodyPosition).magnitude;
            if (blade > range.Blade)
                range.Blade = Mathf.Min(blade, range.SampledBlade + MaxCorrection);
        }

        private static Range Measure(Stick stick, StickPositioner positioner, PlayerBody body, Player player)
        {
            ResolveRefs();
            if (_raycastOriginRef == null || _focusMethod == null) return null;

            PlayerInput input = player.PlayerInput;
            GameObject pivotObject = _raycastOriginRef(positioner);
            if (input == null || pivotObject == null) return null;

            // On their skates, over the ice. Anything else waits for a later tick.
            // The body's origin is read where the stuck rules read it.
            Transform bodyTransform = body.Rigidbody.transform;
            if (bodyTransform.up.y < MinUpright) return null;

            Transform pivot = pivotObject.transform;
            Vector3 origin = pivot.position;
            if (!TryGetIceHeight(origin, out float iceY) || origin.y <= iceY) return null;

            float reach = positioner.Reach - 0.5f;
            if (!(reach > 0.1f)) return null;

            Quaternion aimFrame = pivot.parent != null ? pivot.parent.rotation : Quaternion.identity;
            Transform frame = positioner.transform;
            Vector3 bodyPosition = bodyTransform.position;
            Vector3 bladeHandle = stick.BladeHandleLocalPosition;
            Vector3 shaftHandle = stick.ShaftHandleLocalPosition;

            // The widest limits: HighSticking narrows the lower one while the stick is
            // down, and that is not the range of the stick.
            Vector2 min = input.MinimumStickRaycastOriginAngle, max = input.MaximumStickRaycastOriginAngle;
            min.x = Mathf.Min(min.x, StickAngleRefs.VanillaMinStickAngleX);
            if (!(max.x > min.x) || !(max.y > min.y)) return null;

            float furthestBlade = 0f, furthestShaft = 0f;
            int poses = 0;

            int pitchSteps = Mathf.CeilToInt((max.x - min.x + 2f * AimOvershoot) / PitchStep);
            int yawSteps = Mathf.CeilToInt((max.y - min.y + 2f * AimOvershoot) / YawStep);
            for (int i = 0; i <= pitchSteps; i++)
            {
                float pitch = Mathf.Lerp(min.x - AimOvershoot, max.x + AimOvershoot, i / (float)pitchSteps);
                for (int j = 0; j <= yawSteps; j++)
                {
                    float yaw = Mathf.Lerp(min.y - AimOvershoot, max.y + AimOvershoot, j / (float)yawSteps);
                    Vector2 aim = new Vector2(pitch, yaw);

                    // StickPositioner.TrySolveBladePosition over open ice: the point at
                    // full reach, straight up onto the ice when it is under it.
                    Vector3 hit = origin + aimFrame * Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward * reach;
                    if (hit.y < iceY) hit.y = iceY;

                    // What the flip fix does to it before the game places the target.
                    StickFlipFix.Hold(positioner, pivotObject, aim, ref hit, false);

                    _focusArgs[0] = hit;
                    _focusArgs[1] = aim;
                    Vector3 focus = frame.TransformPoint((Vector3)_focusMethod.Invoke(positioner, _focusArgs));

                    Vector3 along = hit - focus;
                    if (!(along.sqrMagnitude > 1e-6f)) continue;

                    // StickPositioner.GetStickPose.
                    Quaternion rotation = Quaternion.LookRotation(along);
                    Vector3 stickOrigin = hit - rotation * bladeHandle;
                    Vector3 shaftTarget = stickOrigin + rotation * shaftHandle;

                    float blade = (stickOrigin - bodyPosition).magnitude;
                    float shaft = (shaftTarget - bodyPosition).magnitude;
                    if (blade > furthestBlade) furthestBlade = blade;
                    if (shaft > furthestShaft) furthestShaft = shaft;
                    poses++;
                }
            }

            if (poses == 0 || !(furthestBlade > 0f) || !(furthestShaft > 0f)
                || float.IsInfinity(furthestBlade) || float.IsInfinity(furthestShaft))
                return null;

            return new Range
            {
                Kind = player.Role == PlayerRole.Goalie ? "Goalie stick" : "Skater stick",
                Blade = furthestBlade,
                Shaft = furthestShaft,
                SampledBlade = furthestBlade,
                SampledShaft = furthestShaft,
                LagPerSpeed = ReadLagPerSpeed(stick),
                Reach = reach,
            };
        }

        /// <summary>
        /// damping / gain over the stick's two handles: the seconds of travel a stick
        /// carried at a steady speed trails its targets by. Damping only counts where
        /// the controller measures the handle's own speed, which is its default.
        /// </summary>
        private static float ReadLagPerSpeed(Stick stick)
        {
            try
            {
                float gain = 0f, damping = 0f;
                foreach (string handle in new[] { "shaftHandle", "bladeHandle" })
                {
                    FieldInfo gainField = AccessTools.Field(typeof(Stick), handle + "ProportionalGain");
                    FieldInfo dampingField = AccessTools.Field(typeof(Stick), handle + "DerivativeGain");
                    FieldInfo controllerField = AccessTools.Field(typeof(Stick), handle + "PIDController");
                    if (gainField == null || dampingField == null) return DefaultLagPerSpeed;

                    gain += (float)gainField.GetValue(stick);

                    var controller = controllerField != null ? controllerField.GetValue(stick) as Vector3PIDController : null;
                    if (controller == null || controller.derivativeMeasurement == DerivativeMeasurement.Velocity)
                        damping += (float)dampingField.GetValue(stick);
                }

                float lag = damping / gain;
                if (!(lag >= MinLagPerSpeed) || float.IsInfinity(lag)) return DefaultLagPerSpeed;
                return Mathf.Min(lag, MaxLagPerSpeed);
            }
            catch
            {
                return DefaultLagPerSpeed;
            }
        }

        private static bool TryGetIceHeight(Vector3 position, out float iceY)
        {
            iceY = 0f;
            if (_iceMask == -1)
            {
                int layer = LayerMask.NameToLayer("Ice");
                _iceMask = layer >= 0 ? 1 << layer : 0;
            }
            if (_iceMask == 0) return false;

            if (!Physics.Raycast(position + Vector3.up * IceProbeUp, Vector3.down, out RaycastHit hit,
                                 IceProbeLength, _iceMask, QueryTriggerInteraction.Ignore))
                return false;

            iceY = hit.point.y;
            return true;
        }

        /// <summary>Once for each kind of stick in a run, whatever the log settings.</summary>
        private static void Report(Range range)
        {
            var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;
            string inUse = cfg == null ? "" :
                $" The config has StickStuckDistance {Show(cfg.StickStuckDistance)}, StickUnstuckDistance {Show(cfg.StickUnstuckDistance)}, " +
                $"StickUnstuckNeedsContact {(cfg.StickUnstuckNeedsContact ? "on" : "off")}.";

            PluginCore.Log(
                $"[StickUnstuck] {range.Kind}: with nothing holding it and its player standing still, the stick's origin is held at most " +
                $"{range.Blade:F2} m from the body and the shaft handle at most {range.Shaft:F2} m (every aim, reach {range.Reach:F2} m). " +
                $"A moving stick trails by {range.LagPerSpeed:F3} m for each m/s. " +
                $"Worked out from that for a stick something is holding: StickStuckDistance {range.BladeStuckHeld:F2}, StickUnstuckDistance {range.BladeUnstuckHeld:F2}. " +
                $"Without the contact condition: {range.BladeStuck:F2} and {range.BladeUnstuck:F2}. " +
                $"A shaft is let go past {range.ShaftStuck:F2} m from the body whatever touches it. " +
                "A distance set to 0 uses these." + inUse);
        }

        private static string Show(float configured) =>
            configured > 0f ? configured.ToString("F2") : "0 (worked out)";

        /// <summary>
        /// The furthest a stick has been from its body in play while not counted as
        /// stuck, for holding the numbers above against what happens on the ice. Debug
        /// logs only, and then only when the last one logged is beaten by 10 cm.
        /// </summary>
        internal static void NotePeak(Range range, bool shaft, float distance, Stick stick)
        {
            if (range == null || !DebugLogs) return;

            float peak = shaft ? range.PeakShaft : range.PeakBlade;
            if (!(distance > peak + PeakStep)) return;

            if (shaft) range.PeakShaft = distance;
            else range.PeakBlade = distance;

            // Inside the range says nothing new.
            float held = shaft ? range.Shaft : range.Blade;
            if (distance <= held) return;

            Player player = stick.Player;
            PluginCore.Log(
                $"[StickUnstuck] {range.Kind} ({(player != null ? player.Username.ToString() : "?")}): {(shaft ? "shaft handle" : "stick origin")} " +
                $"{distance:F2} m from the body without counting as stuck, the furthest so far. Held at most {held:F2} m when standing still.");
        }
    }
}
