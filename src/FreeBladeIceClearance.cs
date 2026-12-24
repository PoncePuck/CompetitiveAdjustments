using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

// ═══════════════════════════════════════════════════════════════════════════
// Server-side patch, applied via HarmonyPatchHelper for "CompetitivePuckTweaks"
// ═══════════════════════════════════════════════════════════════════════════
namespace CompetitivePuckTweaks.src
{
    /// <summary>
    /// Keeps a blade that FreeBlade has rolled past the vanilla range from sinking into
    /// the ice.
    /// </summary>
    /// <remarks>
    /// WHY IT SINKS. The game never tests the blade against the ice. StickPositioner puts
    /// the stick's blade handle on the point its ray lands on, and Stick.FixedUpdate then
    /// rolls everything under rotationContainer about the shaft by BladeAngleInput times
    /// bladeAngleStep. The shaft comes down to the ice at a slant, so a roll about it
    /// swings the blade out of the plane of the ice: at a half turn the toe points
    /// straight down. Vanilla hides this by stopping at +/-4 steps (50 degrees), where the
    /// dip is small. FreeBlade removes that stop, and nothing else was holding the blade up.
    ///
    /// WHAT THIS DOES. After the positioner has placed its blade target, work out where the
    /// lowest point of the blade collider would be with the stick sitting on that target at
    /// the current roll. If that is under the ice, raise the target by the difference. The
    /// shaft target is a child of the blade target, so the whole stick goes up in parallel
    /// and the lowest point of the blade ends up resting on the ice: toe down, heel in the
    /// air, the way a real stick stands when it is turned over.
    ///
    /// VANILLA IS LEFT ALONE. A blade whose roll is inside the game's own range is never
    /// touched, so a server with this on plays exactly as before for anyone who stays
    /// within +/-4. The stock stick already dips a little at the ends of that range and at
    /// some reaches, and correcting THAT would be a change to vanilla stick handling that
    /// nobody asked for.
    ///
    /// Past the range the blade is held out of the ice altogether. The first version held
    /// it only to "no deeper than the vanilla range could have put it in this same pose",
    /// everywhere, and that allowance was plainly visible as a blade still standing in the
    /// ice at a quarter turn. The allowance now exists only to join the two rules up: it
    /// is whole at the edge of the vanilla range, so the lift starts from zero there
    /// instead of jumping, and is gone AllowanceFadeDegrees further round.
    ///
    /// It is the TARGET that moves, not the stick. The stick is a rigidbody pulled to its
    /// targets by two PID controllers with no integral term, so it follows the lift with
    /// the same lag it follows everything else with, and it does not sit exactly on its
    /// target even at rest. Placing the target by geometry alone therefore leaves the
    /// blade a little low. The second half of the lift closes that gap: a slow trim,
    /// integrated from how deep the blade's hull ACTUALLY is at the stick's current pose,
    /// added on top of the geometric lift and bounded by MaxTrim. It is slow enough to
    /// stay out of the controllers' way, so a fast spin through the bottom of the turn
    /// can still clip the ice for a few frames.
    ///
    /// CUSTOM BLADES (CustomBladeKeepAboveIce). Another mod can give the stick a blade
    /// that is not the game's: CurvedStick replaces the blade collider with a row of
    /// convex slices of a curved blade that is also longer than the stock one. A longer
    /// blade reaches further from the shaft, so the same roll swings its toe further down,
    /// and it stands in the ice inside the vanilla range, FreeBlade or not. For such a
    /// blade a second rule applies at every roll: it is never deeper in the ice than the
    /// STOCK blade of the same stick would be in the same pose at the same roll. The
    /// stock blade is read from the stick prefab the player's stick was spawned from. A
    /// stick that still has the game's own blade is never touched by this rule, and the
    /// rule is worth nothing more than the difference between the two blades, so a custom
    /// blade handles like the stock one rather than like a blade held off the ice. The
    /// two rules are independent and the larger lift wins.
    ///
    /// EQUAL REACH (CustomBladeEqualReach). The game puts one fixed point of the stick, the
    /// blade handle, on the end of its reach ray and never looks at the blade, so a blade
    /// that another mod has made longer reaches further by exactly what was added past
    /// that point. With this on, the blade target of such a stick is moved back along the
    /// length of the blade by how far its toe stands out past the stock blade's toe. The
    /// toe then lands where the stock toe would, at any aim and any roll, and what the
    /// blade has gained in length lies toward the player instead. Both blades are
    /// measured from their colliders, so no length is configured. This runs before the
    /// rules above, which then see the stick where it is going to be.
    ///
    /// Server only. The stick's forces are applied on the server and its pose is
    /// replicated; on a client the blade target only places three audio sources.
    /// </remarks>
    [HarmonyPatch(typeof(StickPositioner), "ShootRaycast")]
    public static class FreeBladeIceClearancePatch
    {
        // Used only when Stick.bladeAngleStep cannot be read.
        private const float FallbackStepDegrees = 12.5f;

        // The vanilla range is sampled this finely when working out how deep it can put
        // the blade. The depth is a maximum of sinusoids in the roll, so between two
        // samples it can exceed both by r(1 - cos(spacing / 2)): under half a millimetre
        // for a 30 cm blade at this spacing.
        private const float ReferenceSpacingDegrees = 6.25f;
        private const int MaxReferenceSamples = 64;

        // No stick needs lifting further than its own blade is long. A larger answer means
        // the geometry was misread, and a target thrown metres into the air is a far worse
        // failure than a blade in the ice.
        private const float MaxLift = 0.6f;

        // Past the vanilla range, the depth that range could reach is tolerated less and
        // less, and not at all from this many degrees beyond it. Two stock steps.
        private const float AllowanceFadeDegrees = 25f;

        // The trim: metres of lift gained per second for each metre the blade is actually
        // under the ice. The stick's own controllers settle in well under a tenth of a
        // second, so this is several times slower than they are and cannot ring with them.
        private const float TrimGain = 6f;

        // The most the trim may add. It is there for the last centimetre or two; anything
        // more means the stick is being held down by something, and that is not the
        // positioner's to fight.
        private const float MaxTrim = 0.03f;

        // The widest clearance the config may ask for.
        private const float MaxClearance = 0.1f;

        // How far above the blade target the ice probe starts, and how far down it looks.
        // A target higher above the ice than the difference cannot have a blade in it.
        private const float IceProbeUp = 0.5f;
        private const float IceProbeLength = 3f;

        // Equal reach: a toe that stands out by less than this fraction of the stock
        // blade's length is left alone (a curve alone moves the toe by about this much),
        // and one that stands out by more than the second fraction was misread.
        private const float MinOverhangFraction = 0.01f;
        private const float MaxOverhangFraction = 0.6f;

        // Directions the hull is probed along when its vertices cannot be read, and the
        // most vertices kept when they can.
        private const int HullDirections = 256;

        private static readonly AccessTools.FieldRef<Stick, GameObject> _rotationContainerRef =
            TryFieldRef<Stick, GameObject>("rotationContainer");

        private static readonly AccessTools.FieldRef<StickPositioner, GameObject> _shaftTargetRef =
            TryFieldRef<StickPositioner, GameObject>("shaftTarget");

        // The blade's hull as points in its collider's own space, per mesh (or per collider
        // when it is not a mesh). An empty array means "could not be read, do not retry".
        private static readonly ConditionalWeakTable<UnityEngine.Object, Vector3[]> _hulls =
            new ConditionalWeakTable<UnityEngine.Object, Vector3[]>();

        private static readonly AccessTools.FieldRef<Player, Stick> _stickAttackerPrefabRef =
            TryFieldRef<Player, Stick>("stickAttackerPrefab");

        private static readonly AccessTools.FieldRef<Player, Stick> _stickGoaliePrefabRef =
            TryFieldRef<Player, Stick>("stickGoaliePrefab");

        // How often a stick's blade colliders are looked at again for a change that did
        // not replace the main collider's mesh. Seconds.
        private const float ShapeRecheckSeconds = 0.5f;

        private sealed class StickState
        {
            public float Trim;
            public float At = float.NegativeInfinity;

            // The blade as it was last read: what it was read from, and what was read.
            public Collider Blade;
            public Mesh MainMesh;
            public int Signature;
            public float RecheckAt = float.NegativeInfinity;
            public Vector3[] Hull = Array.Empty<Vector3>();
            // The game's own blade for this stick, in the same space as Hull. Null when
            // the stick still has that blade, or when it could not be read.
            public Vector3[] StockHull;
            // From the stock blade's toe to this blade's toe, along the length of the
            // blade, in the same space as Hull. Zero when this blade reaches no further.
            public Vector3 ToeOverhang;
        }

        // Per stick, and gone with it.
        private static readonly ConditionalWeakTable<Stick, StickState> _trims =
            new ConditionalWeakTable<Stick, StickState>();

        private static readonly List<MeshCollider> _colliderScratch = new List<MeshCollider>(8);

        private static int _iceMask = -1;
        private static float _nextDebugAt;

        private static AccessTools.FieldRef<T, F> TryFieldRef<T, F>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, F>(name); }
            catch (Exception ex)
            {
                Debug.LogWarning($"[COMPADJUST] FreeBladeKeepAboveIce: {typeof(T).Name}.{name} not found " +
                                 $"({ex.Message}); the blade will not be kept above the ice.");
                return null;
            }
        }

        [HarmonyPostfix]
        public static void Postfix(StickPositioner __instance, GameObject ___bladeTarget)
        {
            try
            {
                var cfg = StickAngleRefs.Cfg;
                bool freeOn = cfg.FreeBladeEnabled && cfg.FreeBladeKeepAboveIce;
                bool customOn = cfg.CustomBladeKeepAboveIce;
                bool reachOn = cfg.CustomBladeEqualReach;
                if (!freeOn && !customOn && !reachOn) return;
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
                if (_rotationContainerRef == null || _shaftTargetRef == null || ___bladeTarget == null) return;

                Player player = __instance.Player;
                if (player == null || player.PlayerInput == null) return;
                Stick stick = player.Stick;
                if (stick == null) return;
                StickMesh stickMesh = stick.StickMesh;
                Collider blade = stickMesh != null ? stickMesh.BladeCollider : null;
                if (blade == null) return;

                float step = CompetitiveAdjustments.StickSpinFatigue.BladeStepDegrees(stick);
                if (step <= 0f) step = FallbackStepDegrees;

                // The angle is folded first: uncapped spin rolls the value over whole
                // turns, so a large value can be a pose well inside the vanilla range.
                StickAngleRefs.GetVanillaBladeRange(player, out int vanillaMin, out int vanillaMax);
                float lo = vanillaMin * step;
                float hi = vanillaMax * step;
                float angle = Mathf.DeltaAngle(0f, player.PlayerInput.BladeAngleInput.ServerValue * step);

                // The free blade rule is skipped for a blade inside the range the game
                // itself allows, which is every blade on a server where nobody free spins.
                bool free = freeOn && (angle < lo || angle > hi);

                // The custom blade rule is skipped for a stick that still has the game's
                // own blade, which is every stick on a server without such a mod.
                StickState state = _trims.GetOrCreateValue(stick);
                if (free || customOn || reachOn) RefreshShape(state, player, stick, blade);

                // Equal reach first: it moves the target sideways, and the lift below is
                // worked out for the place the stick ends up in.
                if (reachOn && state.StockHull != null && state.ToeOverhang != Vector3.zero)
                    PullBackToStockReach(__instance, stick, blade, state, ___bladeTarget.transform, angle);

                bool custom = customOn && state.StockHull != null;
                if (!free && !custom) return;

                float lift = SolveLift(__instance, stick, blade, state, ___bladeTarget.transform, angle, lo, hi,
                                       free, ClampClearance(cfg.FreeBladeIceClearance),
                                       custom, ClampClearance(cfg.CustomBladeIceClearance));
                if (lift > 0f)
                    ___bladeTarget.transform.position += Vector3.up * lift;
            }
            catch (Exception ex)
            {
                // Runs every physics tick for every stick: never let it take the positioner
                // down, and never let it fill the log either.
                if (!_loggedFailure)
                {
                    _loggedFailure = true;
                    Debug.LogWarning($"[COMPADJUST] FreeBladeKeepAboveIce failed and is skipped for this tick: {ex}");
                }
            }
        }

        private static bool _loggedFailure;

        private static float ClampClearance(float clearance)
            => float.IsNaN(clearance) ? 0f : Mathf.Clamp(clearance, -MaxClearance, MaxClearance);

        /// <summary>
        /// How far the blade target has to rise for the blade, rolled by
        /// <paramref name="angle"/> degrees, to satisfy the rules that apply:
        /// <paramref name="free"/> (the roll is outside the vanilla range
        /// <paramref name="lo"/>..<paramref name="hi"/> and the blade is to rest
        /// <paramref name="freeClearance"/> above the ice) and <paramref name="custom"/>
        /// (the blade is not the game's own, and is to be no deeper than that one would
        /// be, <paramref name="customClearance"/> higher). 0 when it already does, or when
        /// anything needed to tell is missing.
        /// </summary>
        private static float SolveLift(StickPositioner positioner, Stick stick, Collider blade, StickState state,
                                       Transform bladeTarget, float angle, float lo, float hi,
                                       bool free, float freeClearance, bool custom, float customClearance)
        {
            Vector3[] hull = state.Hull;
            if (hull.Length == 0) return 0f;

            if (!TryGetIceHeight(bladeTarget.position, out float iceY)) return 0f;

            if (!TryGetTargetPose(positioner, stick, blade, bladeTarget, out Matrix4x4 beforeRoll, out Matrix4x4 afterRoll))
                return 0f;

            // The lowest point of the blade: where it would be with the stick sitting
            // exactly on its target, and where it really is at the pose the stick has
            // right now. The stick hangs a little under its target and trails it when it
            // moves, so the first alone leaves the blade low.
            float lowestOnTarget = LowestPoint(hull, beforeRoll, afterRoll, angle);
            float lowestActual = LowestPoint(hull, blade.transform.localToWorldMatrix);

            // Each rule gives a surface the blade is to rest on and how far under it the
            // blade is tolerated. "need" is what is left of the first after the second,
            // by geometry and by measurement; the larger of the rules wins.
            float need = float.NegativeInfinity, actualNeed = float.NegativeInfinity;
            float freeAllowed = 0f, customAllowed = 0f;

            if (free)
            {
                // Tolerated: the deepest the vanilla range gets in this same pose, fading
                // to nothing over the first AllowanceFadeDegrees past the range. Never
                // negative: a range that keeps the blade clear of the ice is no reason
                // to demand the same clearance.
                float depth = iceY + freeClearance - lowestOnTarget;
                float beyond = angle > hi ? angle - hi : lo - angle;
                float fade = 1f - Mathf.Clamp01(beyond / AllowanceFadeDegrees);
                if (fade > 0f && depth > 0f)
                {
                    int samples = Mathf.Clamp(Mathf.CeilToInt((hi - lo) / ReferenceSpacingDegrees) + 1, 2, MaxReferenceSamples);
                    for (int i = 0; i < samples; i++)
                    {
                        float reference = Mathf.Lerp(lo, hi, i / (float)(samples - 1));
                        float referenceDepth = iceY - LowestPoint(hull, beforeRoll, afterRoll, reference);
                        if (referenceDepth > freeAllowed) freeAllowed = referenceDepth;
                    }
                    freeAllowed *= fade;
                }
                need = depth - freeAllowed;
                actualNeed = iceY + freeClearance - lowestActual - freeAllowed;
            }

            if (custom)
            {
                // Tolerated: as deep as the game's own blade would be on this stick, in
                // this pose, at this roll. Never negative, for the same reason.
                customAllowed = Mathf.Max(0f, iceY - LowestPoint(state.StockHull, beforeRoll, afterRoll, angle));
                need = Mathf.Max(need, iceY + customClearance - lowestOnTarget - customAllowed);
                actualNeed = Mathf.Max(actualNeed, iceY + customClearance - lowestActual - customAllowed);
            }

            // 1. By geometry.
            float lift = Mathf.Max(0f, need);

            // 2. By measurement: what is left over at the stick's real pose is integrated
            //    into a bounded extra lift. A blade that is clear of the ice integrates
            //    the other way, so the trim drains again as soon as it is not needed.
            float now = Time.fixedTime;
            // Not run last tick: no rule has applied since (the blade has been back inside
            // the vanilla range, or the feature off), and whatever the trim held belongs
            // to an older pose.
            if (now - state.At > Time.fixedDeltaTime * 1.5f || now < state.At) state.Trim = 0f;
            state.At = now;
            state.Trim = Mathf.Clamp(state.Trim + actualNeed * TrimGain * Time.fixedDeltaTime, 0f, MaxTrim);

            lift += state.Trim;
            if (float.IsNaN(lift) || float.IsInfinity(lift))
            {
                state.Trim = 0f;
                return 0f;
            }

            // At most twice a second, and only with debug logs on: enough to read the
            // numbers off a stick held still, which is what a "still sinks" report needs.
            if (lift > 0f && Time.unscaledTime >= _nextDebugAt
                && CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs)
            {
                _nextDebugAt = Time.unscaledTime + 0.5f;
                PluginCore.Log($"[FreeBladeIce] roll {angle:F1} deg: lift {lift:F3} m (trim {state.Trim:F3}), " +
                               $"depth on target {iceY - lowestOnTarget:F3}, actual depth {iceY - lowestActual:F3}, " +
                               (free ? $"free blade allows {freeAllowed:F3} (clearance {freeClearance:F3}), " : "") +
                               (custom ? $"stock blade allows {customAllowed:F3} (clearance {customClearance:F3}), " : "") +
                               $"hull points {hull.Length}, ice y {iceY:F3}");
            }

            return Mathf.Min(lift, MaxLift);
        }

        /// <summary>
        /// The blade collider's place in the world with the stick sitting on its targets,
        /// split around the roll: world = beforeRoll * ROLL * afterRoll. False when the
        /// stick is not put together the way this relies on.
        /// </summary>
        private static bool TryGetTargetPose(StickPositioner positioner, Stick stick, Collider blade, Transform bladeTarget,
                                             out Matrix4x4 beforeRoll, out Matrix4x4 afterRoll)
        {
            beforeRoll = afterRoll = Matrix4x4.identity;

            // The target is moved and the shaft target is relied on to come with it. The
            // game parents one to the other; if a build ever stops doing that, moving one
            // end alone would tilt the stick instead.
            GameObject shaftTarget = _shaftTargetRef(positioner);
            if (shaftTarget == null || !shaftTarget.transform.IsChildOf(bladeTarget)) return false;

            GameObject containerObject = _rotationContainerRef(stick);
            if (containerObject == null) return false;

            Transform root = stick.transform;
            Transform container = containerObject.transform;
            Transform containerParent = container.parent;

            // The roll is applied to rotationContainer. A blade collider that is not under
            // it does not turn with the blade, so there is nothing here to correct.
            if (containerParent == null || container == root || !blade.transform.IsChildOf(container)) return false;

            // Where the stick sits once its blade handle is on the target: the pose the
            // game's own GetStickPose describes, and the one the PID controllers pull to.
            // Server_ResetRoll keeps the rigidbody's own roll at zero, as LookRotation does.
            Vector3 targetPosition = bladeTarget.position;
            Quaternion targetRotation = bladeTarget.rotation;
            Vector3 rootScale = root.lossyScale;
            Vector3 handleInRoot = root.InverseTransformPoint(stick.BladeHandlePosition);
            Vector3 rootPosition = targetPosition - targetRotation * Vector3.Scale(rootScale, handleInRoot);

            // world = [stick root at its target] * [container's parent in the root]
            //         * [container position] * ROLL * [container scale] * [collider in the container]
            // Only ROLL changes between the poses compared, so the two sides of it are
            // built once. Both are read off the live hierarchy rather than cached: none
            // of it depends on where the stick is or how far it is rolled right now.
            beforeRoll = Matrix4x4.TRS(rootPosition, targetRotation, rootScale)
                       * (root.worldToLocalMatrix * containerParent.localToWorldMatrix)
                       * Matrix4x4.Translate(container.localPosition);
            afterRoll = Matrix4x4.Scale(container.localScale)
                      * (container.worldToLocalMatrix * blade.transform.localToWorldMatrix);
            return true;
        }

        /// <summary>
        /// Equal reach: moves the blade target back by the toe overhang of this blade, as
        /// that overhang lies in the world with the stick on its target and the blade
        /// rolled by <paramref name="angle"/> degrees.
        /// </summary>
        private static void PullBackToStockReach(StickPositioner positioner, Stick stick, Collider blade, StickState state,
                                                 Transform bladeTarget, float angle)
        {
            if (!TryGetTargetPose(positioner, stick, blade, bladeTarget, out Matrix4x4 beforeRoll, out Matrix4x4 afterRoll))
                return;

            // A direction, so the stick's position drops out and only its turn, the roll
            // and the scales on the way down to the collider are left.
            Matrix4x4 toWorld = beforeRoll * Matrix4x4.Rotate(Quaternion.AngleAxis(angle, Vector3.forward)) * afterRoll;
            Vector3 overhang = toWorld.MultiplyVector(state.ToeOverhang);

            float length = overhang.magnitude;
            if (float.IsNaN(length) || float.IsInfinity(length) || length <= 0f || length > MaxLift) return;

            bladeTarget.position -= overhang;

            if (Time.unscaledTime >= _nextReachDebugAt
                && CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs)
            {
                _nextReachDebugAt = Time.unscaledTime + 2f;
                PluginCore.Log($"[FreeBladeIce] equal reach on '{stick.name}': target moved back {length:F3} m " +
                               $"({overhang.x:F3}, {overhang.y:F3}, {overhang.z:F3}) at roll {angle:F1} deg");
            }
        }

        private static float _nextReachDebugAt;

        /// <summary>
        /// How far the toe of <paramref name="hull"/> stands out past the toe of
        /// <paramref name="stock"/>, as a vector along the length of the stock blade.
        /// Zero when it does not, or when the length of the blade cannot be told.
        /// </summary>
        private static Vector3 MeasureToeOverhang(Vector3[] hull, Vector3[] stock, out string report)
        {
            report = "not measured";
            if (hull == null || stock == null || hull.Length < 2 || stock.Length < 4) return Vector3.zero;

            // The length of the blade is the direction the stock blade is longest in: the
            // main axis of its points. A blade is several times longer than it is high.
            Vector3 mean = Vector3.zero;
            for (int i = 0; i < stock.Length; i++) mean += stock[i];
            mean /= stock.Length;

            float xx = 0f, xy = 0f, xz = 0f, yy = 0f, yz = 0f, zz = 0f;
            for (int i = 0; i < stock.Length; i++)
            {
                Vector3 d = stock[i] - mean;
                xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z;
                yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z;
            }

            // Power iteration, started from the largest of the three axes so it cannot
            // start at right angles to the answer.
            Vector3 axis = xx >= yy && xx >= zz ? Vector3.right : (yy >= zz ? Vector3.up : Vector3.forward);
            for (int i = 0; i < 32; i++)
            {
                Vector3 next = new Vector3(xx * axis.x + xy * axis.y + xz * axis.z,
                                           xy * axis.x + yy * axis.y + yz * axis.z,
                                           xz * axis.x + yz * axis.y + zz * axis.z);
                float magnitude = next.magnitude;
                if (magnitude < 1e-12f || float.IsNaN(magnitude)) { report = "stock blade has no length"; return Vector3.zero; }
                axis = next / magnitude;
            }

            Extent(stock, axis, out float stockMin, out float stockMax);
            Extent(hull, axis, out float min, out float max);
            float stockLength = stockMax - stockMin;
            if (stockLength <= 1e-5f) { report = "stock blade has no length"; return Vector3.zero; }

            // The heel end is where the blade joins the shaft and stays put when a blade
            // is made longer, so the end that moved out further is the toe.
            float over = max - stockMax, under = stockMin - min;
            float amount = Mathf.Max(over, under);
            report = $"stock blade {stockLength:F3} long, this one {max - min:F3}, toe out by {amount:F3}";
            if (amount < stockLength * MinOverhangFraction) { report += " (reaches no further)"; return Vector3.zero; }
            if (amount > stockLength * MaxOverhangFraction) { report += " (too much to be a longer blade, ignored)"; return Vector3.zero; }
            return over >= under ? axis * amount : -axis * amount;
        }

        private static void Extent(Vector3[] points, Vector3 axis, out float min, out float max)
        {
            min = float.PositiveInfinity;
            max = float.NegativeInfinity;
            for (int i = 0; i < points.Length; i++)
            {
                float d = Vector3.Dot(points[i], axis);
                if (d < min) min = d;
                if (d > max) max = d;
            }
        }

        /// <summary>World height of the lowest hull point under <paramref name="colliderToWorld"/>.</summary>
        private static float LowestPoint(Vector3[] hull, Matrix4x4 colliderToWorld)
        {
            // Only the height is wanted, which is the second row of the matrix.
            float lowest = float.PositiveInfinity;
            for (int i = 0; i < hull.Length; i++)
            {
                Vector3 p = hull[i];
                float y = colliderToWorld.m10 * p.x + colliderToWorld.m11 * p.y + colliderToWorld.m12 * p.z;
                if (y < lowest) lowest = y;
            }
            return lowest + colliderToWorld.m13;
        }

        /// <summary>World height of the lowest hull point with the blade rolled by <paramref name="angle"/>.</summary>
        private static float LowestPoint(Vector3[] hull, Matrix4x4 beforeRoll, Matrix4x4 afterRoll, float angle)
            => LowestPoint(hull, beforeRoll * Matrix4x4.Rotate(Quaternion.AngleAxis(angle, Vector3.forward)) * afterRoll);

        /// <summary>
        /// Height of the ice under <paramref name="position"/>. Probed rather than assumed
        /// to be 0, since the arena can be moved, and looked up on the Ice layer alone so
        /// a puck, a goal or the boards under the blade are not mistaken for it.
        /// </summary>
        internal static bool TryGetIceHeight(Vector3 position, out float iceY)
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

        // ── The blade's shape ───────────────────────────────────────────────────

        /// <summary>
        /// Brings <paramref name="state"/> up to date with the blade the stick has now:
        /// its hull, and the game's own blade when the stick no longer has that one.
        /// Costs two property reads on a tick where nothing changed.
        /// </summary>
        private static void RefreshShape(StickState state, Player player, Stick stick, Collider blade)
        {
            MeshCollider main = blade as MeshCollider;
            Mesh mainMesh = main != null ? main.sharedMesh : null;
            float now = Time.unscaledTime;

            // A mod that reshapes the blade replaces the mesh of the game's collider, so
            // that is watched every tick. Colliders added beside it without touching it
            // are caught by the slower look.
            bool changed = !ReferenceEquals(blade, state.Blade) || !ReferenceEquals(mainMesh, state.MainMesh);
            if (!changed && now < state.RecheckAt && now >= state.RecheckAt - ShapeRecheckSeconds) return;
            state.RecheckAt = now + ShapeRecheckSeconds;

            // Every mesh collider on the blade's object is part of the blade: CurvedStick
            // puts one convex slice of its curved blade in each, the game's own first.
            _colliderScratch.Clear();
            if (main != null) blade.GetComponents(_colliderScratch);
            int signature = _colliderScratch.Count;
            for (int i = 0; i < _colliderScratch.Count; i++)
            {
                MeshCollider c = _colliderScratch[i];
                Mesh m = c != null && c.enabled ? c.sharedMesh : null;
                signature = unchecked(signature * 31 + (m != null ? m.GetHashCode() : 0));
            }

            if (!changed && signature == state.Signature) { _colliderScratch.Clear(); return; }
            state.Blade = blade;
            state.MainMesh = mainMesh;
            state.Signature = signature;
            state.StockHull = null;
            state.ToeOverhang = Vector3.zero;

            try
            {
                Mesh stockMesh = GetStockBladeMesh(player, stick, out MeshCollider stockCollider);
                bool stockShape = main == null
                               || (_colliderScratch.Count <= 1 && (stockMesh == null || ReferenceEquals(mainMesh, stockMesh)));

                if (stockShape)
                {
                    state.Hull = GetHull(blade, main, mainMesh);
                }
                else
                {
                    state.Hull = BuildCombinedHull(_colliderScratch, out string source);
                    if (stockMesh != null)
                    {
                        Vector3[] stock = GetStockHull(stockMesh, stockCollider);
                        if (stock.Length > 0 && state.Hull.Length > 0) state.StockHull = stock;
                    }
                    string reach = "not measured";
                    if (state.StockHull != null) state.ToeOverhang = MeasureToeOverhang(state.Hull, state.StockHull, out reach);
                    PluginCore.Dbg($"[FreeBladeIce] custom blade on '{stick.name}': {state.Hull.Length} hull points from {source}, " +
                                   (state.StockHull != null ? $"stock blade {state.StockHull.Length} points"
                                                            : "stock blade not readable, custom blade rules off for this stick") +
                                   $"; reach: {reach}");
                }
            }
            catch (Exception ex)
            {
                state.Hull = Array.Empty<Vector3>();
                state.StockHull = null;
                state.ToeOverhang = Vector3.zero;
                if (!_loggedShapeFailure)
                {
                    _loggedShapeFailure = true;
                    Debug.LogWarning($"[COMPADJUST] FreeBladeKeepAboveIce: could not read the blade of '{stick.name}': {ex}");
                }
            }
            finally
            {
                _colliderScratch.Clear();
            }
        }

        private static bool _loggedShapeFailure;

        /// <summary>
        /// The mesh of the blade collider on the prefab <paramref name="stick"/> was spawned
        /// from: the blade the game gave it. Null when it cannot be told.
        /// </summary>
        private static Mesh GetStockBladeMesh(Player player, Stick stick, out MeshCollider stockCollider)
        {
            stockCollider = null;
            Stick attacker = _stickAttackerPrefabRef != null ? _stickAttackerPrefabRef(player) : null;
            Stick goalie = _stickGoaliePrefabRef != null ? _stickGoaliePrefabRef(player) : null;

            // By name first: an instance is named after its prefab, and the role can
            // change before the stick does.
            Stick prefab = null;
            string name = stick.gameObject.name;
            if (goalie != null && name.StartsWith(goalie.gameObject.name, StringComparison.Ordinal)) prefab = goalie;
            if (attacker != null && name.StartsWith(attacker.gameObject.name, StringComparison.Ordinal)
                && (prefab == null || attacker.gameObject.name.Length > goalie.gameObject.name.Length)) prefab = attacker;
            if (prefab == null) prefab = player.Role == PlayerRole.Goalie ? goalie : attacker;
            if (prefab == null || prefab.StickMesh == null) return null;

            stockCollider = prefab.StickMesh.BladeCollider as MeshCollider;
            return stockCollider != null ? stockCollider.sharedMesh : null;
        }

        /// <summary>
        /// The blade collider's hull as points in the collider's own space. Empty when it
        /// cannot be worked out, which switches the lift off for that shape.
        /// </summary>
        private static Vector3[] GetHull(Collider blade, MeshCollider meshCollider, Mesh mesh)
        {
            // Sticks of one kind share a mesh, so key on that where there is one and the
            // work is done once per kind of stick rather than once per spawn.
            UnityEngine.Object key = mesh != null ? (UnityEngine.Object)mesh : blade;
            if (_hulls.TryGetValue(key, out Vector3[] cached)) return cached;

            Vector3[] hull;
            string source;
            try
            {
                hull = BuildHull(blade, meshCollider, mesh, out source);
            }
            catch (Exception ex)
            {
                hull = Array.Empty<Vector3>();
                source = "failed: " + ex.Message;
            }

            if (hull.Length == 0)
                Debug.LogWarning($"[COMPADJUST] FreeBladeKeepAboveIce: could not read the shape of blade collider " +
                                 $"'{blade.name}' ({source}); that stick is not kept above the ice.");
            else
                PluginCore.Dbg($"[FreeBladeIce] blade collider '{blade.name}': {hull.Length} hull points from {source}");

            _hulls.Add(key, hull);
            return hull;
        }

        /// <summary>
        /// The hull of the game's own blade mesh, which no collider in the scene may hold
        /// any more. Shares the cache of <see cref="GetHull"/>: a stick that still has
        /// this mesh has already answered.
        /// </summary>
        private static Vector3[] GetStockHull(Mesh stockMesh, MeshCollider prefabCollider)
        {
            if (_hulls.TryGetValue(stockMesh, out Vector3[] cached)) return cached;

            Vector3[] hull = Array.Empty<Vector3>();
            string source = "nothing";
            try
            {
                if (stockMesh.isReadable)
                {
                    Vector3[] vertices = stockMesh.vertices;
                    if (vertices != null && vertices.Length > 0)
                    {
                        hull = vertices.Length <= HullDirections ? vertices : ExtremePoints(vertices);
                        source = $"mesh vertices ({vertices.Length})";
                    }
                }

                // Not readable: the prefab is not in the physics scene and cannot be
                // asked, so a collider is put in it with the same mesh for the length of
                // the question. Out of the way, and switched off again before anything
                // can touch it.
                if (hull.Length == 0)
                {
                    var probe = new GameObject("CompAdjust stock blade probe");
                    try
                    {
                        probe.layer = 2; // Ignore Raycast
                        probe.transform.position = new Vector3(0f, -5000f, 0f);
                        MeshCollider collider = probe.AddComponent<MeshCollider>();
                        if (prefabCollider != null) collider.cookingOptions = prefabCollider.cookingOptions;
                        collider.convex = true;
                        collider.isTrigger = true;
                        collider.sharedMesh = stockMesh;
                        Vector3[] probed = ProbeHull(collider);
                        if (probed.Length >= 4)
                        {
                            hull = probed;
                            source = "physics hull probe";
                        }
                    }
                    finally
                    {
                        probe.SetActive(false);
                        UnityEngine.Object.Destroy(probe);
                    }
                }

                if (hull.Length == 0)
                {
                    hull = Corners(stockMesh.bounds);
                    source = "mesh bounds";
                }
            }
            catch (Exception ex)
            {
                hull = Array.Empty<Vector3>();
                source = "failed: " + ex.Message;
            }

            PluginCore.Dbg($"[FreeBladeIce] stock blade mesh '{stockMesh.name}': {hull.Length} hull points from {source}");
            _hulls.Add(stockMesh, hull);
            return hull;
        }

        /// <summary>
        /// One hull for a blade made of several mesh colliders on the same object, as
        /// points in that object's space. Not cached by mesh: such meshes are baked per
        /// stick, and the caller keeps the answer with the stick.
        /// </summary>
        private static Vector3[] BuildCombinedHull(List<MeshCollider> colliders, out string source)
        {
            var points = new List<Vector3>(512);
            int read = 0, probed = 0, boxed = 0;
            for (int i = 0; i < colliders.Count; i++)
            {
                MeshCollider c = colliders[i];
                Mesh m = c != null && c.enabled ? c.sharedMesh : null;
                if (m == null) continue;

                if (m.isReadable)
                {
                    Vector3[] vertices = m.vertices;
                    if (vertices != null && vertices.Length > 0) { points.AddRange(vertices); read++; continue; }
                }
                if (c.convex && c.gameObject.activeInHierarchy)
                {
                    Vector3[] hull = ProbeHull(c);
                    if (hull.Length >= 4) { points.AddRange(hull); probed++; continue; }
                }
                points.AddRange(Corners(m.bounds));
                boxed++;
            }

            source = $"{read + probed + boxed} colliders ({read} by vertices, {probed} probed, {boxed} by bounds)";
            if (points.Count == 0) return Array.Empty<Vector3>();
            Vector3[] all = points.ToArray();
            return all.Length <= HullDirections ? all : ExtremePoints(all);
        }

        private static Vector3[] BuildHull(Collider blade, MeshCollider meshCollider, Mesh mesh, out string source)
        {
            // 1. The mesh's own vertices, when the build kept them readable. Exact.
            if (mesh != null && mesh.isReadable)
            {
                Vector3[] vertices = mesh.vertices;
                if (vertices != null && vertices.Length > 0)
                {
                    source = $"mesh vertices ({vertices.Length})";
                    return vertices.Length <= HullDirections ? vertices : ExtremePoints(vertices);
                }
            }

            // 2. Ask the physics engine. Meshes are imported non-readable by default, and
            //    the collider works regardless because its hull was cooked at build time;
            //    that cooked hull can still be queried. The closest point on a convex shape
            //    to a point far away along a direction is the shape's furthest point along
            //    that direction, to within size^2 / distance, so a sweep of directions
            //    recovers the hull's corners to a fraction of a millimetre.
            bool convex = meshCollider == null || meshCollider.convex;
            if (convex && blade.enabled && blade.gameObject.activeInHierarchy)
            {
                Vector3[] probed = ProbeHull(blade);
                if (probed.Length >= 4)
                {
                    source = "physics hull probe";
                    return probed;
                }
            }

            // 3. The mesh's bounding box, which is available whatever the import settings.
            //    Looser than the blade, so the lift is on the generous side.
            if (mesh != null)
            {
                source = "mesh bounds";
                return Corners(mesh.bounds);
            }

            source = "no readable mesh, and the collider cannot be probed";
            return Array.Empty<Vector3>();
        }

        private static Vector3[] ProbeHull(Collider blade)
        {
            // The stick's roll is written to a transform by script each tick; make sure the
            // physics scene has the pose the transforms below describe before comparing
            // the two. Once per kind of stick.
            Physics.SyncTransforms();

            Transform t = blade.transform;
            Bounds bounds = blade.bounds;
            float size = bounds.size.magnitude;
            if (size < 1e-4f) return Array.Empty<Vector3>();

            float far = size * 200f;
            float merge = size * 0.005f;
            var points = new List<Vector3>(HullDirections);

            for (int i = 0; i < HullDirections; i++)
            {
                Vector3 query = bounds.center + FibonacciDirection(i, HullDirections) * far;
                Vector3 closest = blade.ClosestPoint(query);

                // A collider that cannot answer hands the query point straight back.
                if ((closest - bounds.center).sqrMagnitude > size * size) continue;

                Vector3 local = t.InverseTransformPoint(closest);
                AddUnique(points, local, merge / Mathf.Max(MaxAbsComponent(t.lossyScale), 1e-4f));
            }
            return points.ToArray();
        }

        /// <summary>The vertices that are furthest out along some direction, which is all the lowest point can ever be.</summary>
        private static Vector3[] ExtremePoints(Vector3[] vertices)
        {
            var picked = new HashSet<int>();
            for (int d = 0; d < HullDirections; d++)
            {
                Vector3 direction = FibonacciDirection(d, HullDirections);
                int best = 0;
                float bestDot = float.NegativeInfinity;
                for (int i = 0; i < vertices.Length; i++)
                {
                    float dot = Vector3.Dot(vertices[i], direction);
                    if (dot > bestDot) { bestDot = dot; best = i; }
                }
                picked.Add(best);
            }

            var result = new Vector3[picked.Count];
            int n = 0;
            foreach (int index in picked) result[n++] = vertices[index];
            return result;
        }

        private static Vector3[] Corners(Bounds b)
        {
            Vector3 c = b.center, e = b.extents;
            return new[]
            {
                c + new Vector3(-e.x, -e.y, -e.z), c + new Vector3(e.x, -e.y, -e.z),
                c + new Vector3(-e.x,  e.y, -e.z), c + new Vector3(e.x,  e.y, -e.z),
                c + new Vector3(-e.x, -e.y,  e.z), c + new Vector3(e.x, -e.y,  e.z),
                c + new Vector3(-e.x,  e.y,  e.z), c + new Vector3(e.x,  e.y,  e.z),
            };
        }

        /// <summary>Evenly spread unit vectors over the sphere.</summary>
        private static Vector3 FibonacciDirection(int index, int count)
        {
            const float GoldenAngle = 2.39996323f;
            float y = 1f - 2f * (index + 0.5f) / count;
            float r = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
            float phi = index * GoldenAngle;
            return new Vector3(r * Mathf.Cos(phi), y, r * Mathf.Sin(phi));
        }

        private static void AddUnique(List<Vector3> points, Vector3 point, float tolerance)
        {
            float sqr = tolerance * tolerance;
            for (int i = 0; i < points.Count; i++)
                if ((points[i] - point).sqrMagnitude <= sqr) return;
            points.Add(point);
        }

        private static float MaxAbsComponent(Vector3 v)
            => Mathf.Max(Mathf.Abs(v.x), Mathf.Max(Mathf.Abs(v.y), Mathf.Abs(v.z)));
    }
}
