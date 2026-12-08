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

        private sealed class TrimState { public float Trim; public float At = float.NegativeInfinity; }

        // Per stick, and gone with it.
        private static readonly ConditionalWeakTable<Stick, TrimState> _trims =
            new ConditionalWeakTable<Stick, TrimState>();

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
                if (!cfg.FreeBladeEnabled || !cfg.FreeBladeKeepAboveIce) return;
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
                if (_rotationContainerRef == null || _shaftTargetRef == null || ___bladeTarget == null) return;

                Player player = __instance.Player;
                if (player == null || player.PlayerInput == null) return;
                Stick stick = player.Stick;
                if (stick == null) return;

                float step = CompetitiveAdjustments.StickSpinFatigue.BladeStepDegrees(stick);
                if (step <= 0f) step = FallbackStepDegrees;

                // Everything below is skipped for a blade inside the range the game itself
                // allows, which is every blade on a server where nobody free spins. The
                // angle is folded first: uncapped spin rolls the value over whole turns, so
                // a large value can be a pose well inside the vanilla range.
                StickAngleRefs.GetVanillaBladeRange(player, out int vanillaMin, out int vanillaMax);
                float lo = vanillaMin * step;
                float hi = vanillaMax * step;
                float angle = Mathf.DeltaAngle(0f, player.PlayerInput.BladeAngleInput.ServerValue * step);
                if (angle >= lo && angle <= hi) return;

                float clearance = cfg.FreeBladeIceClearance;
                if (float.IsNaN(clearance)) clearance = 0f;
                clearance = Mathf.Clamp(clearance, -MaxClearance, MaxClearance);

                float lift = SolveLift(__instance, stick, ___bladeTarget.transform, angle, lo, hi, clearance);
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

        /// <summary>
        /// How far the blade target has to rise for the blade, rolled by
        /// <paramref name="angle"/> degrees (outside the vanilla range
        /// <paramref name="lo"/>..<paramref name="hi"/>), to rest
        /// <paramref name="clearance"/> above the ice. 0 when it already does, or when
        /// anything needed to tell is missing.
        /// </summary>
        private static float SolveLift(StickPositioner positioner, Stick stick, Transform bladeTarget,
                                       float angle, float lo, float hi, float clearance)
        {
            // The lift is applied to the blade target and relies on the shaft target
            // coming with it. The game parents one to the other; if a build ever stops
            // doing that, lifting one end alone would tilt the stick instead.
            GameObject shaftTarget = _shaftTargetRef(positioner);
            if (shaftTarget == null || !shaftTarget.transform.IsChildOf(bladeTarget)) return 0f;

            GameObject containerObject = _rotationContainerRef(stick);
            StickMesh stickMesh = stick.StickMesh;
            Collider blade = stickMesh != null ? stickMesh.BladeCollider : null;
            if (containerObject == null || blade == null) return 0f;

            Transform root = stick.transform;
            Transform container = containerObject.transform;
            Transform containerParent = container.parent;

            // The roll is applied to rotationContainer. A blade collider that is not under
            // it does not turn with the blade, so there is nothing here to correct.
            if (containerParent == null || container == root || !blade.transform.IsChildOf(container)) return 0f;

            Vector3[] hull = GetHull(blade);
            if (hull.Length == 0) return 0f;

            Vector3 targetPosition = bladeTarget.position;
            if (!TryGetIceHeight(targetPosition, out float iceY)) return 0f;

            // Where the stick sits once its blade handle is on the target: the pose the
            // game's own GetStickPose describes, and the one the PID controllers pull to.
            // Server_ResetRoll keeps the rigidbody's own roll at zero, as LookRotation does.
            Quaternion targetRotation = bladeTarget.rotation;
            Vector3 rootScale = root.lossyScale;
            Vector3 handleInRoot = root.InverseTransformPoint(stick.BladeHandlePosition);
            Vector3 rootPosition = targetPosition - targetRotation * Vector3.Scale(rootScale, handleInRoot);

            // world = [stick root at its target] * [container's parent in the root]
            //         * [container position] * ROLL * [container scale] * [collider in the container]
            // Only ROLL changes between the poses compared below, so the two sides of it
            // are built once. Both are read off the live hierarchy rather than cached: none
            // of it depends on where the stick is or how far it is rolled right now.
            Matrix4x4 beforeRoll = Matrix4x4.TRS(rootPosition, targetRotation, rootScale)
                                 * (root.worldToLocalMatrix * containerParent.localToWorldMatrix)
                                 * Matrix4x4.Translate(container.localPosition);
            Matrix4x4 afterRoll = Matrix4x4.Scale(container.localScale)
                                * (container.worldToLocalMatrix * blade.transform.localToWorldMatrix);

            // The surface the blade is to rest on.
            float floorY = iceY + clearance;

            // 1. By geometry: how far under that surface the blade would be with the stick
            //    sitting exactly on its target.
            float depth = floorY - LowestPoint(hull, beforeRoll, afterRoll, angle);

            // What is tolerated of it: the deepest the vanilla range gets in this same
            // pose, fading to nothing over the first AllowanceFadeDegrees past the range.
            // Never negative: a range that keeps the blade clear of the ice is no reason
            // to demand the same clearance.
            float allowed = 0f;
            float beyond = angle > hi ? angle - hi : lo - angle;
            float fade = 1f - Mathf.Clamp01(beyond / AllowanceFadeDegrees);
            if (fade > 0f && depth > 0f)
            {
                int samples = Mathf.Clamp(Mathf.CeilToInt((hi - lo) / ReferenceSpacingDegrees) + 1, 2, MaxReferenceSamples);
                for (int i = 0; i < samples; i++)
                {
                    float reference = Mathf.Lerp(lo, hi, i / (float)(samples - 1));
                    float referenceDepth = iceY - LowestPoint(hull, beforeRoll, afterRoll, reference);
                    if (referenceDepth > allowed) allowed = referenceDepth;
                }
                allowed *= fade;
            }

            float lift = Mathf.Max(0f, depth - allowed);

            // 2. By measurement: how deep the hull really is, at the pose the stick has
            //    right now. The stick hangs a little under its target and trails it when
            //    it moves, so the geometric lift alone leaves the blade low; this
            //    integrates what is left over into a bounded extra lift. A blade that is
            //    clear of the ice integrates the other way, so the trim drains again as
            //    soon as it is not needed.
            float actualDepth = floorY - LowestPoint(hull, blade.transform.localToWorldMatrix);

            TrimState state = _trims.GetOrCreateValue(stick);
            float now = Time.fixedTime;
            // Not run last tick: the blade has been back inside the vanilla range (or the
            // feature off) since, and whatever the trim held belongs to an older pose.
            if (now - state.At > Time.fixedDeltaTime * 1.5f || now < state.At) state.Trim = 0f;
            state.At = now;
            state.Trim = Mathf.Clamp(state.Trim + (actualDepth - allowed) * TrimGain * Time.fixedDeltaTime, 0f, MaxTrim);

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
                               $"depth on target {depth:F3}, actual depth {actualDepth:F3}, allowed {allowed:F3}, " +
                               $"hull points {hull.Length}, ice y {iceY:F3}, clearance {clearance:F3}");
            }

            return Mathf.Min(lift, MaxLift);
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

        // ── The blade's shape ───────────────────────────────────────────────────

        /// <summary>
        /// The blade collider's hull as points in the collider's own space. Empty when it
        /// cannot be worked out, which switches the lift off for that shape.
        /// </summary>
        private static Vector3[] GetHull(Collider blade)
        {
            MeshCollider meshCollider = blade as MeshCollider;
            Mesh mesh = meshCollider != null ? meshCollider.sharedMesh : null;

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
