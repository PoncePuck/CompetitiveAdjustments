// ArenaEndGlass.cs - taller glass in the end zones, ramping up to the end boards.

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace DashFallMod
{
    /// <summary>
    /// Raises the glass, and only the glass, in both end zones. The rise is zero at the
    /// end-zone faceoff dots, grows linearly with distance along the rink, and reaches
    /// EndGlassExtraHeight at the end boards, which is the NHL arrangement of taller
    /// glass behind the nets. The boards underneath do not move.
    ///
    /// ArenaScaleY cannot do this. It scales the level root, so it is one number for the
    /// whole rink and it takes the boards, the goals and the ceiling with it. A rise that
    /// depends on BOTH where a point is along the rink and how high up the glass it sits
    /// is not an affine transform at all, so no matrix expresses it: the vertices
    /// themselves have to move. That is the whole reason this file exists.
    ///
    /// Two halves, driven by the same <see cref="Ramp"/> so they cannot drift apart:
    ///
    /// <b>Visual</b> (clients). Glass renderers get a deformed COPY of their mesh. For
    /// statically batched glass the copy replaces the slice the arena proxy draws; for
    /// glass that is an ordinary renderer it is swapped onto the MeshFilter. Either way
    /// the source mesh is usually non readable, so the vertices are read back from the
    /// GPU buffers rather than through Mesh.vertices, which returns nothing for those.
    ///
    /// <b>Collision</b> (everywhere, the server above all). A wedge collider is parented
    /// on top of the game's 'Barrier Collider', following its outline. It is parented
    /// rather than placed because the Ruleset mod moves that object down to open the rink
    /// for delay of game, and the wedge has to ride along: the top of the barrier IS the
    /// top of the glass once it has been lowered. Until then the wedge sits up at the
    /// ceiling with the rest of the barrier, where it does nothing.
    /// </summary>
    internal static class ArenaEndGlass
    {
        /// <summary>
        /// The rise, expressed in VANILLA rink space: the coordinates the rink has before
        /// the arena scale and offset are applied. Batched vertices are baked in exactly
        /// that space, so they can be deformed as they are and then drawn under the usual
        /// arena matrix. Extra is divided by the height scale for the same reason, so that
        /// it comes out as EndGlassExtraHeight in world units after the matrix.
        /// </summary>
        internal sealed class Ramp
        {
            public bool Valid;
            public float CentreZ;   // centre ice
            public float StartZ;    // distance from centre ice where the rise begins
            public float EndZ;      // distance from centre ice where it is complete
            public float Extra;     // rise at EndZ
            public float BaseY;     // bottom of the glass: stays put
            public float TopY;      // top of the glass: takes the full rise

            public float RiseAt(float z)
            {
                return Extra * Mathf.Clamp01((Mathf.Abs(z - CentreZ) - StartZ) / (EndZ - StartZ));
            }

            /// <summary>
            /// Stretches the glass rather than lifting it: a point's share of the rise is
            /// its height up the pane. Anything below the pane is left alone (the boards,
            /// when they share a mesh with the glass) and anything above it moves by the
            /// full amount (a cap rail), so neither tears away from the pane.
            /// </summary>
            public bool Apply(ref Vector3 p)
            {
                float rise = RiseAt(p.z);
                if (rise <= 0f) return false;

                float share = Mathf.Clamp01((p.y - BaseY) / (TopY - BaseY));
                if (share <= 0f) return false;

                p.y += rise * share;
                return true;
            }

            // Quantised to a millimetre so float noise in a bounds read cannot make two
            // passes over an unchanged scene look like a config change.
            public int Hash()
            {
                unchecked
                {
                    int h = Valid ? 1 : 0;
                    h = h * 397 ^ Quantise(CentreZ);
                    h = h * 397 ^ Quantise(StartZ);
                    h = h * 397 ^ Quantise(EndZ);
                    h = h * 397 ^ Quantise(Extra);
                    h = h * 397 ^ Quantise(BaseY);
                    h = h * 397 ^ Quantise(TopY);
                    return h;
                }
            }
        }

        // End-zone faceoff dots sit 69 ft from centre ice on a 200 ft NHL sheet. Used as
        // a proportion of this rink's own half length when EndGlassRampStartZ is left 0.
        private const float AutoRampStartFraction = 0.69f;

        private const string BarrierName = "Barrier Collider";
        private const string ColliderObjectName = "CompAdjust End Glass Collider";

        // ── config ───────────────────────────────────────────────────────────────
        private static float _extraHeight;
        private static float _rampStartZ;
        private static float _rampEndZ;

        /// <summary>
        /// THE switch. EndGlassExtraHeight at 0 is the feature being off, and off means
        /// nothing here runs: no glass is looked for, no mesh is read or swapped, no
        /// collider is built, and the proxy does exactly what it did before this file
        /// existed. The two ramp positions never enable anything by themselves, which
        /// matters because they ship with non-zero defaults.
        ///
        /// Written as "greater than" so that NaN, which compares false to everything,
        /// lands on off.
        /// </summary>
        internal static bool IsOn(float extraHeight) => extraHeight > 0.0005f;

        internal static bool Enabled => IsOn(_extraHeight);

        internal static void Configure(float extraHeight, float rampStartZ, float rampEndZ)
        {
            _extraHeight = extraHeight;
            _rampStartZ = rampStartZ;
            _rampEndZ = rampEndZ;
        }

        private static int Quantise(float v) => Mathf.RoundToInt(v * 1000f);

        private static Matrix4x4 WorldToVanilla(Vector3 scale, Vector3 offset)
        {
            return Matrix4x4.TRS(offset, Quaternion.identity, scale).inverse;
        }

        private static void FillRamp(Ramp ramp, float centreZ, float halfLength, float heightScale)
        {
            float end = _rampEndZ > 0f ? _rampEndZ : halfLength;
            float start = _rampStartZ > 0f ? _rampStartZ : end * AutoRampStartFraction;

            ramp.CentreZ = centreZ;
            ramp.StartZ = start;
            ramp.EndZ = end;
            ramp.Extra = _extraHeight / Mathf.Max(0.01f, heightScale);
        }

        // ── the game's barrier ───────────────────────────────────────────────────
        // The rink outline, taken from the one object that is certain to follow it. Both
        // halves read centre ice and the end boards from here, so a client drawing the
        // glass and a server colliding with it agree without exchanging anything.
        private static GameObject _barrierObject;
        private static Collider[] _barrierColliders = Array.Empty<Collider>();
        private static float _nextBarrierSearch;

        private static bool ResolveBarrier(Transform levelRoot)
        {
            if (_barrierObject != null && levelRoot != null && _barrierObject.transform.IsChildOf(levelRoot))
                return true;

            _barrierObject = null;
            _barrierColliders = Array.Empty<Collider>();
            if (levelRoot == null) return false;

            // A whole-subtree scan with a name read per collider, so not every tick.
            if (Time.unscaledTime < _nextBarrierSearch) return false;
            _nextBarrierSearch = Time.unscaledTime + 2f;

            GameObject chosen = null;
            foreach (var col in levelRoot.GetComponentsInChildren<Collider>(true))
            {
                if (col == null || col.name != BarrierName) continue;
                if (chosen == null || (col.gameObject.activeInHierarchy && !chosen.activeInHierarchy))
                    chosen = col.gameObject;
            }
            if (chosen == null) return false;

            // Every solid collider on it. The barrier is one mesh today, but nothing here
            // should quietly cover half the rink if it is ever split into several.
            var found = new List<Collider>();
            foreach (var col in chosen.GetComponentsInChildren<Collider>(true))
            {
                if (col == null || col.isTrigger) continue;
                if (col.name == ColliderObjectName) continue;
                found.Add(col);
            }

            _barrierObject = chosen;
            _barrierColliders = found.ToArray();
            return _barrierColliders.Length > 0;
        }

        /// <summary>World bounds of the barrier, or false while it cannot be measured.</summary>
        private static bool TryGetBarrierBounds(out Bounds bounds)
        {
            bounds = default;
            bool any = false;

            for (int i = 0; i < _barrierColliders.Length; i++)
            {
                Collider col = _barrierColliders[i];
                // A disabled or inactive collider reports empty bounds at the origin,
                // which would read as a rink of zero length.
                if (col == null || !col.enabled || !col.gameObject.activeInHierarchy) continue;

                Bounds b = col.bounds;
                if (b.size.sqrMagnitude < 1e-6f) continue;

                if (any) bounds.Encapsulate(b);
                else { bounds = b; any = true; }
            }

            return any;
        }

        // ── visual: collecting the glass ─────────────────────────────────────────
        // The arena proxy already scans every renderer in the scene, so the glass is
        // picked out during that scan instead of paying for a second one. A pass is
        // Begin, one Consider per renderer, End, and then Commit once the proxy group
        // has been built.

        private sealed class GlassInfo
        {
            public bool ByName;
            public bool[] Materials;
        }

        private static readonly Dictionary<EntityId, GlassInfo> _glassCache = new Dictionary<EntityId, GlassInfo>();

        private static Ramp _passRamp;
        private static Transform _passLevelRoot;
        private static Matrix4x4 _passWorldToVanilla = Matrix4x4.identity;
        private static float _passHeightScale = 1f;
        private static bool _passHasFootprint;
        private static Bounds _passFootprint;
        private static int _passBatched;
        private static readonly List<Bounds> _passPieces = new List<Bounds>();
        private static readonly List<MeshRenderer> _passLoose = new List<MeshRenderer>();
        private static readonly List<string> _passNames = new List<string>();

        // Fittings: whatever stands in the glass without being glass. The dividers
        // between panes are the case that showed it: a renderer of their own, with no
        // 'glass' in any name, left at their old height under panes that had grown.
        // Nothing in a name identifies them, but their shape does, because a fitting
        // ends where the pane ends: its top edge is the glass's top edge.
        //
        // That test needs the glass height, which is only known once a scan has seen
        // all of the glass, so it cannot be answered while the scan is still running.
        // Candidates are noted during the scan, judged at the end of it, and the
        // verdict is remembered; a second scan then takes the accepted ones up like any
        // other piece of glass.
        private struct Candidate
        {
            public EntityId Id;
            public string Name;
            public Bounds Bounds;
        }

        private static readonly Dictionary<EntityId, bool> _fittingCache = new Dictionary<EntityId, bool>();
        private static readonly List<Candidate> _passCandidates = new List<Candidate>();
        private static readonly List<string> _passFittingNames = new List<string>();
        private static int _passFittings;
        private static bool _rescanRequested;

        /// <summary>
        /// True, once, when the scan that just ended found fittings it could not hand
        /// back because they were only recognised at the end. The caller scans again.
        /// </summary>
        internal static bool ConsumeRescanRequest()
        {
            bool requested = _rescanRequested;
            _rescanRequested = false;
            return requested;
        }

        private static int _reportedRampHash;
        private static bool _reportedNoGlass;

        // How far from centre ice the glass of the last scan reaches, in vanilla units.
        // Only kept for ReportEffect, which uses it to say why a ramp moved nothing.
        private static float _passMaxReach;

        /// <summary>
        /// Starts a scan. Returns the ramp the glass targets should carry; it is filled in
        /// by <see cref="EndVisualPass"/>, because its vertical range is only known once
        /// every piece of glass has been seen. Null when the feature is off.
        /// </summary>
        internal static Ramp BeginVisualPass(Transform levelRoot, Vector3 worldScale, Vector3 worldOffset)
        {
            _passRamp = null;
            _passPieces.Clear();
            _passLoose.Clear();
            _passNames.Clear();
            _passCandidates.Clear();
            _passFittingNames.Clear();
            _passFittings = 0;
            _passBatched = 0;
            _passHasFootprint = false;

            if (!Enabled || levelRoot == null || ArenaProxyVisual.IsHeadless()) return null;

            _passLevelRoot = levelRoot;
            _passWorldToVanilla = WorldToVanilla(worldScale, worldOffset);
            _passHeightScale = worldScale.y;

            if (ResolveBarrier(levelRoot) && TryGetBarrierBounds(out Bounds barrier))
            {
                _passFootprint = TransformBounds(_passWorldToVanilla, barrier);
                _passHasFootprint = true;
            }

            _passRamp = new Ramp();
            return _passRamp;
        }

        /// <summary>
        /// True when this renderer is rink glass, or a fitting already known to stand in
        /// it. Batched ones are then the caller's to hand to the proxy with the ramp
        /// attached; unbatched ones are remembered here and dealt with in
        /// <see cref="CommitVisualPass"/>.
        /// </summary>
        internal static bool Consider(MeshRenderer mr, bool batched)
        {
            if (_passRamp == null || mr == null) return false;

            GlassInfo info = Classify(mr);
            if (info == null) return ConsiderFitting(mr, batched);

            // A material called glass is weak evidence on its own: hangar windows and
            // the scoreboard qualify too. It only counts for something standing inside
            // the rink's footprint, so without a footprint it does not count at all.
            if (!info.ByName && !_passHasFootprint) return false;

            var filter = mr.GetComponent<MeshFilter>();
            if (filter == null) return false;

            Mesh mesh = batched ? filter.sharedMesh : OriginalMeshOf(filter);
            if (mesh == null) return false;

            int first, count;
            Matrix4x4 toVanilla;
            if (batched)
            {
                first = mr.subMeshStartIndex;
                if (first < 0 || first >= mesh.subMeshCount) return false;
                count = ArenaProxyVisual.ResolveSliceCount(mesh, first, info.Materials.Length);
                toVanilla = ArenaProxyVisual.BakedToWorld(mr);
            }
            else
            {
                first = 0;
                count = mesh.subMeshCount;
                toVanilla = _passWorldToVanilla * mr.localToWorldMatrix;
            }

            // SubMeshDescriptor.bounds is stored metadata, so it reads correctly on a
            // non readable mesh, and unlike Renderer.bounds it never reflects a mesh this
            // file has already deformed.
            Bounds piece = default;
            bool any = false;
            for (int k = 0; k < count; k++)
            {
                if (k < info.Materials.Length && !info.Materials[k]) continue;

                Bounds b = TransformBounds(toVanilla, mesh.GetSubMesh(first + k).bounds);
                if (any) piece.Encapsulate(b);
                else { piece = b; any = true; }
            }
            if (!any) return false;

            if (_passHasFootprint && !InsideFootprint(piece)) return false;

            _passPieces.Add(piece);
            if (_passNames.Count < 8) _passNames.Add(mr.name);
            if (batched) _passBatched++;
            else _passLoose.Add(mr);
            return true;
        }

        private static bool ConsiderFitting(MeshRenderer mr, bool batched)
        {
            // "Inside the rink" is half of what makes something a fitting, so there are
            // none until the rink can be measured.
            if (!_passHasFootprint) return false;

            EntityId id = mr.GetEntityId();
            if (_fittingCache.TryGetValue(id, out bool fits))
            {
                if (!fits) return false;

                _passFittings++;
                if (_passFittingNames.Count < 8) _passFittingNames.Add(mr.name);
                if (!batched) _passLoose.Add(mr);
                return true;
            }

            if (_passLevelRoot == null || !mr.transform.IsChildOf(_passLevelRoot))
            {
                RememberFitting(id, false);
                return false;
            }

            // Renderer.bounds is safe here where it was not for the glass: an undecided
            // renderer is one this file has never touched, so its bounds are still the
            // game's own. A batched renderer's are in baked space, which is vanilla.
            Bounds bounds = batched ? mr.bounds : TransformBounds(_passWorldToVanilla, mr.bounds);
            _passCandidates.Add(new Candidate { Id = id, Name = mr.name, Bounds = bounds });
            return false;
        }

        /// <summary>
        /// Judges the scan's candidates against the glass it found. A fitting is inside
        /// the rink, reaches into the ramped part of it, and tops out where the pane
        /// does. How far DOWN it goes is deliberately not asked: a divider that runs
        /// through the boards to the ice is still a divider, and the part of it below
        /// the pane does not move anyway.
        /// </summary>
        private static void JudgeCandidates(Ramp ramp)
        {
            float tolerance = Mathf.Max(0.05f, (ramp.TopY - ramp.BaseY) * 0.15f);

            for (int i = 0; i < _passCandidates.Count; i++)
            {
                Bounds b = _passCandidates[i].Bounds;
                float reach = Mathf.Max(Mathf.Abs(b.min.z - ramp.CentreZ), Mathf.Abs(b.max.z - ramp.CentreZ));

                bool fits = reach > ramp.StartZ
                    && Mathf.Abs(b.max.y - ramp.TopY) <= tolerance
                    && InsideFootprint(b);

                RememberFitting(_passCandidates[i].Id, fits);
                if (fits) _rescanRequested = true;
            }

            _passCandidates.Clear();
        }

        /// <summary>
        /// Keyed by instance id, and pooled scenery mints new ids all session long, so
        /// the cache is trimmed. Only the refusals go: an accepted fitting may already be
        /// wearing its taller mesh, and judging it again from those bounds would find
        /// its top above the glass, refuse it, shrink it, and accept it again next scan.
        /// </summary>
        private static void RememberFitting(EntityId id, bool fits)
        {
            if (_fittingCache.Count > 8192)
            {
                var accepted = new List<EntityId>();
                foreach (var kv in _fittingCache)
                    if (kv.Value) accepted.Add(kv.Key);

                _fittingCache.Clear();
                for (int i = 0; i < accepted.Count; i++) _fittingCache[accepted[i]] = true;
            }

            _fittingCache[id] = fits;
        }

        private static bool InsideFootprint(Bounds piece)
        {
            Vector3 c = _passFootprint.center;
            Vector3 e = _passFootprint.extents;
            float limitX = e.x * 1.05f + 1f;
            float limitZ = e.z * 1.05f + 1f;

            return Mathf.Abs(piece.min.x - c.x) <= limitX && Mathf.Abs(piece.max.x - c.x) <= limitX
                && Mathf.Abs(piece.min.z - c.z) <= limitZ && Mathf.Abs(piece.max.z - c.z) <= limitZ;
        }

        private static GlassInfo Classify(MeshRenderer mr)
        {
            EntityId id = mr.GetEntityId();
            if (_glassCache.TryGetValue(id, out GlassInfo cached)) return cached;

            // Keyed by instance id, and pooled scenery mints new ids all session long.
            if (_glassCache.Count > 8192) _glassCache.Clear();

            GlassInfo info = null;
            Transform root = _passLevelRoot;

            if (root != null && mr.transform.IsChildOf(root))
            {
                bool byName = false;
                bool excluded = false;
                for (Transform t = mr.transform; t != null && t != root; t = t.parent)
                {
                    string name = t.name ?? string.Empty;
                    if (name.IndexOf("scoreboard", StringComparison.OrdinalIgnoreCase) >= 0) excluded = true;
                    if (name.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0) byName = true;
                }

                if (!excluded)
                {
                    Material[] mats = mr.sharedMaterials ?? Array.Empty<Material>();
                    var flags = new bool[Mathf.Max(1, mats.Length)];
                    bool anyMaterial = false;

                    for (int i = 0; i < flags.Length; i++)
                    {
                        Material m = i < mats.Length ? mats[i] : null;
                        bool glass = m != null && m.name.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0;
                        // An object called glass is glass throughout, frames included.
                        flags[i] = byName || glass;
                        anyMaterial |= glass;
                    }

                    if (byName || anyMaterial) info = new GlassInfo { ByName = byName, Materials = flags };
                }
            }

            _glassCache[id] = info;
            return info;
        }

        /// <summary>Resolves the ramp from what the scan found. Its Valid flag is the result.</summary>
        internal static void EndVisualPass()
        {
            Ramp ramp = _passRamp;
            if (ramp == null) return;

            if (_passPieces.Count == 0)
            {
                ramp.Valid = false;
                ReportNoGlassOnce();
                return;
            }

            Bounds all = _passPieces[0];
            for (int i = 1; i < _passPieces.Count; i++) all.Encapsulate(_passPieces[i]);

            if (_passHasFootprint) FillRamp(ramp, _passFootprint.center.z, _passFootprint.extents.z, _passHeightScale);
            else FillRamp(ramp, all.center.z, all.extents.z, _passHeightScale);

            // The pane's vertical range comes from the glass that actually stands in an
            // end zone. Lower partitions elsewhere (benches, penalty boxes) would drag
            // the base down, and a base below the real bottom edge lifts that edge off
            // the boards.
            bool any = false;
            float baseY = 0f, topY = 0f;
            _passMaxReach = 0f;
            for (int i = 0; i < _passPieces.Count; i++)
            {
                Bounds b = _passPieces[i];
                float reach = Mathf.Max(Mathf.Abs(b.min.z - ramp.CentreZ), Mathf.Abs(b.max.z - ramp.CentreZ));
                if (reach > _passMaxReach) _passMaxReach = reach;
                if (reach <= ramp.StartZ) continue;

                baseY = any ? Mathf.Min(baseY, b.min.y) : b.min.y;
                topY = any ? Mathf.Max(topY, b.max.y) : b.max.y;
                any = true;
            }
            if (!any) { baseY = all.min.y; topY = all.max.y; }

            ramp.BaseY = baseY;
            ramp.TopY = topY;
            ramp.Valid = ramp.Extra > 0f
                && ramp.EndZ - ramp.StartZ > 0.01f
                && ramp.TopY - ramp.BaseY > 0.01f;

            if (ramp.Valid && _passHasFootprint) JudgeCandidates(ramp);

            // About to be scanned again with the fittings included; report that one.
            if (_rescanRequested) return;

            int hash = (ramp.Hash() * 397 ^ _passPieces.Count) * 397 ^ _passFittings;
            if (hash == _reportedRampHash) return;
            _reportedRampHash = hash;

            if (!ramp.Valid)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning(
                    $"End glass: ramp is not usable (start {ramp.StartZ:F2}, end {ramp.EndZ:F2}, glass y " +
                    $"{ramp.BaseY:F2}..{ramp.TopY:F2}). EndGlassRampStartZ must be smaller than EndGlassRampEndZ.");
                return;
            }

            CompetitiveAdjustments.ConfigManager.Log(
                $"End glass: {_passPieces.Count} glass renderer(s) ({_passBatched} batched, {_passLoose.Count} unbatched; " +
                $"e.g. {string.Join(", ", _passNames)})" +
                (_passFittings > 0
                    ? $" plus {_passFittings} fitting(s) standing in it ({string.Join(", ", _passFittingNames)})"
                    : string.Empty) +
                $". Vanilla-rink numbers: glass y {ramp.BaseY:F2}..{ramp.TopY:F2}, " +
                $"rising from z=+/-{ramp.StartZ:F2} to +/-{ramp.EndZ:F2} about centre z={ramp.CentreZ:F2}, " +
                $"by {_extraHeight:F2} world units at the end boards" +
                (_passHasFootprint ? "." : " (no Barrier Collider to measure, so the rink length was taken from the glass itself)."));
        }

        /// <summary>
        /// Says what IS under the level root when nothing matched, because the fix for
        /// that is a name, and the names are scene data that cannot be read from the code.
        /// </summary>
        private static void ReportNoGlassOnce()
        {
            if (_reportedNoGlass || _passLevelRoot == null) return;

            var seen = new HashSet<string>();
            var sb = new StringBuilder();
            foreach (var mr in _passLevelRoot.GetComponentsInChildren<MeshRenderer>(false))
            {
                if (mr == null || !mr.enabled) continue;

                Material m = mr.sharedMaterial;
                string entry = $"'{mr.name}' ({(m != null ? m.name : "no material")}{(mr.isPartOfStaticBatch ? ", batched" : string.Empty)})";
                if (!seen.Add(entry)) continue;

                if (seen.Count > 40) { sb.Append(", ..."); break; }
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(entry);
            }

            // An empty list means the scene is not up yet, not that there is no glass.
            if (seen.Count == 0) return;
            _reportedNoGlass = true;

            CompetitiveAdjustments.ConfigManager.LogWarning(
                "End glass: EndGlassExtraHeight is set but no rink glass was found, so the glass is drawn at its " +
                "normal height. A renderer counts when it or a parent has 'glass' in its name, or it uses a " +
                "material with 'glass' in its name inside the rink. Renderers under the level root: " + sb + ".");
        }

        // ── visual: unbatched glass ──────────────────────────────────────────────
        // Glass that is an ordinary renderer follows its own transform, so the proxy has
        // no business with it. It only needs a different mesh.

        private struct Loose
        {
            public MeshFilter Filter;
            public Mesh Original;
            public Mesh Deformed;
            public int Raised;        // vertices the ramp moved in this copy
            public float MaxRise;     // the furthest one moved, in vanilla units
        }

        private static readonly List<Loose> _loose = new List<Loose>();
        private static int _looseSignature;
        // Set once a signature has been tried, whether or not anything came of it, so a
        // mesh that cannot be read is not read again every rescan.
        private static bool _looseAttempted;

        private static Mesh OriginalMeshOf(MeshFilter filter)
        {
            Mesh current = filter.sharedMesh;
            for (int i = 0; i < _loose.Count; i++)
                if (_loose[i].Filter == filter && _loose[i].Deformed == current) return _loose[i].Original;
            return current;
        }

        /// <summary>Applies the scan's result to the unbatched glass. Client only.</summary>
        internal static void CommitVisualPass()
        {
            Ramp ramp = _passRamp;
            if (ramp == null || !ramp.Valid || _passLoose.Count == 0)
            {
                RestoreLooseGlass();
                return;
            }

            int signature = ramp.Hash();
            unchecked
            {
                for (int i = 0; i < _passLoose.Count; i++)
                {
                    MeshRenderer mr = _passLoose[i];
                    signature = signature * 397 ^ mr.GetEntityId().GetHashCode();
                    signature = signature * 397 ^ MatrixHash(_passWorldToVanilla * mr.localToWorldMatrix);
                }
            }

            if (_looseAttempted && signature == _looseSignature && !HasDeadLoose()) return;

            RestoreLooseGlass();
            _looseSignature = signature;
            _looseAttempted = true;

            for (int i = 0; i < _passLoose.Count; i++)
            {
                MeshRenderer mr = _passLoose[i];
                var filter = mr.GetComponent<MeshFilter>();
                Mesh source = filter != null ? filter.sharedMesh : null;
                if (source == null) continue;

                Mesh deformed = BuildDeformedCopy(
                    source, 0, source.subMeshCount, _passWorldToVanilla * mr.localToWorldMatrix, ramp,
                    out int raised, out float maxRise);
                if (deformed == null) continue;

                filter.sharedMesh = deformed;
                _loose.Add(new Loose
                {
                    Filter = filter, Original = source, Deformed = deformed, Raised = raised, MaxRise = maxRise,
                });
            }

            ReleaseReadCache();
        }

        private static bool HasDeadLoose()
        {
            for (int i = 0; i < _loose.Count; i++)
                if (_loose[i].Filter == null || _loose[i].Filter.sharedMesh != _loose[i].Deformed) return true;
            return false;
        }

        private static void RestoreLooseGlass()
        {
            for (int i = 0; i < _loose.Count; i++)
            {
                Loose entry = _loose[i];
                // Only put the original back if the filter still carries OUR mesh. If
                // something else has replaced it since, that replacement wins.
                if (entry.Filter != null && entry.Filter.sharedMesh == entry.Deformed)
                    entry.Filter.sharedMesh = entry.Original;
                if (entry.Deformed != null) UnityEngine.Object.Destroy(entry.Deformed);
            }

            _loose.Clear();
            _looseSignature = 0;
            _looseAttempted = false;
        }

        private static int MatrixHash(Matrix4x4 m)
        {
            unchecked
            {
                int h = 17;
                for (int i = 0; i < 16; i++) h = h * 31 ^ Quantise(m[i]);
                return h;
            }
        }

        /// <summary>Hands every piece of glass back and forgets what was learned about the scene.</summary>
        internal static void ClearVisuals()
        {
            RestoreLooseGlass();
            ReleaseReadCache();
            _unreadable.Clear();
            _warnedReadback = false;
            _glassCache.Clear();
            _fittingCache.Clear();
            _passCandidates.Clear();
            _rescanRequested = false;
            _passRamp = null;
            _passLoose.Clear();
            _passPieces.Clear();
            _reportedRampHash = 0;
            _reportedNoGlass = false;
            _reportedEffectHash = 0;
            _pendingEffectHash = 0;
            _passMaxReach = 0f;
        }

        // ── visual: did anything actually change on screen ───────────────────────
        // Every step above can succeed and still leave the glass exactly where it was:
        // the glass is found, a copy of its mesh is built and swapped in, and not one
        // vertex of it lies inside the ramp. That happened on a live server, to every
        // client at once, with a log that read as success, and nothing left behind to
        // say why once the server had been restarted. So the outcome is measured rather
        // than assumed: the number of vertices the ramp really moved is counted where
        // they are moved, and this states the result, or the reason there is none.

        private static int _reportedEffectHash;
        private static int _pendingEffectHash;
        private static float _pendingEffectSince;
        private static int _modeOffWarnedFor;

        /// <summary>
        /// States, once per change, whether the glass is raised on this client and by
        /// how much, or why it is not. Called after every scan that could draw it.
        /// </summary>
        internal static void ReportEffect(Transform levelRoot, Vector3 expectedScale, Vector3 expectedOffset)
        {
            if (!Enabled || ArenaProxyVisual.IsHeadless()) return;

            ArenaProxyVisual.GetDeformStats(
                ArenaProxyVisual.ArenaGroupKey, out int slices, out int failedSlices, out int raised, out float maxRise);

            int swapped = 0;
            for (int i = 0; i < _loose.Count; i++)
            {
                if (_loose[i].Filter == null || _loose[i].Filter.sharedMesh != _loose[i].Deformed) continue;
                swapped++;
                raised += _loose[i].Raised;
                if (_loose[i].MaxRise > maxRise) maxRise = _loose[i].MaxRise;
            }

            Ramp ramp = _passRamp;
            int pieces = _passPieces.Count;

            string reason = null;
            if (ramp == null) reason = "the glass scan did not run (no level root in the scene yet)";
            else if (pieces == 0) reason = "no rink glass was found";
            else if (!ramp.Valid)
                reason = $"the ramp is not usable (start {ramp.StartZ:F2}, end {ramp.EndZ:F2}, glass y {ramp.BaseY:F2}..{ramp.TopY:F2})";
            else if (slices + swapped == 0)
                reason = $"none of the {pieces} glass mesh(es) could be copied " +
                         $"({_unreadable.Count} mesh(es) unreadable, {failedSlices} batched slice(s) skipped, " +
                         $"{_passLoose.Count} unbatched)";
            else if (raised == 0)
                reason = $"{slices} batched slice(s) and {swapped} unbatched mesh(es) were redrawn but no glass vertex lies " +
                         $"inside the ramp. In vanilla-rink numbers the glass reaches {_passMaxReach:F2} from centre " +
                         $"z={ramp.CentreZ:F2} and spans y {ramp.BaseY:F2}..{ramp.TopY:F2}, while the rise only starts at " +
                         $"{ramp.StartZ:F2} (complete at {ramp.EndZ:F2}). " + DescribeLevelRoot(levelRoot, expectedScale, expectedOffset);

            int hash;
            unchecked
            {
                hash = reason != null ? reason.GetHashCode() : 1;
                hash = hash * 397 ^ slices;
                hash = hash * 397 ^ swapped;
                hash = hash * 397 ^ raised;
                hash = hash * 397 ^ Quantise(maxRise);
                hash = hash * 397 ^ Quantise(_extraHeight);
            }
            if (hash == _reportedEffectHash) return;

            if (reason != null)
            {
                // A failure has to hold for a few seconds before it is reported. The
                // first scans after a join or a level spawn can land before the rink is
                // in the scene, and a warning that the next scan takes back is how a log
                // teaches people to ignore it.
                if (hash != _pendingEffectHash)
                {
                    _pendingEffectHash = hash;
                    _pendingEffectSince = Time.unscaledTime;
                    return;
                }
                if (Time.unscaledTime - _pendingEffectSince < 3f) return;
            }

            _pendingEffectHash = 0;
            _reportedEffectHash = hash;

            if (reason != null)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning(
                    $"End glass: EndGlassExtraHeight is {_extraHeight:F2} but the glass is NOT raised on this client: {reason}.");
                return;
            }

            CompetitiveAdjustments.ConfigManager.Log(
                $"End glass: raised on this client. {slices} batched slice(s) and {swapped} unbatched mesh(es) redrawn, " +
                $"{raised} vertices moved, the highest by {maxRise * _passHeightScale:F2} world units " +
                $"(EndGlassExtraHeight {_extraHeight:F2}).");
        }

        /// <summary>
        /// Unbatched glass is placed by the level root, and the ramp is worked out
        /// assuming that root carries exactly the configured resize. A root that does
        /// not puts every vertex in the wrong place along the rink, which is the one way
        /// a valid ramp over real glass can move nothing.
        /// </summary>
        private static string DescribeLevelRoot(Transform levelRoot, Vector3 expectedScale, Vector3 expectedOffset)
        {
            if (levelRoot == null) return "No level root to compare against.";

            return $"Level root '{levelRoot.name}' is at scale {levelRoot.localScale} position {levelRoot.localPosition}; " +
                   $"the arena settings in use are scale {expectedScale} offset {expectedOffset}. If those disagree, the " +
                   "glass was measured against a rink of the wrong size.";
        }

        /// <summary>
        /// The one client setting that turns the visual off entirely. Said once per
        /// height, not once per refresh, because the refresh runs on every player spawn.
        /// </summary>
        internal static void WarnVisualModeOffOnce()
        {
            if (!Enabled || ArenaProxyVisual.IsHeadless()) return;

            int key = Quantise(_extraHeight) * 397 ^ 1;
            if (key == _modeOffWarnedFor) return;
            _modeOffWarnedFor = key;

            CompetitiveAdjustments.ConfigManager.LogWarning(
                $"End glass: the server asks for {_extraHeight:F2} of extra glass height, but ArenaVisualMode in this " +
                "client's config is 'prefab'/'off', which draws the rink without the proxy, so the glass is not raised here. " +
                "Set ArenaVisualMode to 'drawmesh' to see it.");
        }

        // ── visual: deforming a mesh nobody can read ─────────────────────────────
        // A statically batched combined mesh is non readable in a player build: its CPU
        // copy was discarded after upload, so Mesh.vertices returns an empty array. The
        // data still exists on the GPU, and Mesh.GetVertexBuffer hands back that buffer
        // whatever isReadable says, so the bytes are copied out of it, the positions are
        // rewritten, and the result goes into a mesh of our own with the same layout.
        // Every other attribute (normals, UVs, the lightmap UVs above all) is carried
        // across byte for byte without being interpreted.

        private sealed class MeshBytes
        {
            public byte[][] Streams;
            public int[] Strides;
            public byte[] Indices;
            public int IndexStride;
        }

        // One combined mesh usually holds several pieces of glass; read it once per build.
        private static readonly Dictionary<EntityId, MeshBytes> _readCache = new Dictionary<EntityId, MeshBytes>();
        private static bool _warnedReadback;
        // Meshes that could not be read. The proxy re-scans every couple of seconds, and
        // without this each scan would pull a whole combined mesh back off the GPU just
        // to fail the same way. Forgotten on a config change or a new level.
        private static readonly HashSet<EntityId> _unreadable = new HashSet<EntityId>();

        internal static void ReleaseReadCache() => _readCache.Clear();

        /// <summary>
        /// A copy of sub-meshes [first, first + count) of <paramref name="source"/> with
        /// the ramp applied. <paramref name="toVanilla"/> takes the mesh's own vertex
        /// space to vanilla rink space. Returns null when the mesh cannot be read, which
        /// leaves the caller drawing the original: glass at its normal height, never
        /// garbage.
        /// </summary>
        internal static Mesh BuildDeformedCopy(Mesh source, int first, int count, Matrix4x4 toVanilla, Ramp ramp)
        {
            return BuildDeformedCopy(source, first, count, toVanilla, ramp, out _, out _);
        }

        /// <summary>
        /// As above, and also says what the ramp did to the copy: how many vertices it
        /// moved and the furthest any of them went, in vanilla units. A copy with none
        /// moved is still returned; it is the caller's evidence that the glass was
        /// found and read but sits outside the ramp.
        /// </summary>
        internal static Mesh BuildDeformedCopy(
            Mesh source, int first, int count, Matrix4x4 toVanilla, Ramp ramp, out int raised, out float maxRise)
        {
            raised = 0;
            maxRise = 0f;

            if (source == null || ramp == null || !ramp.Valid || count <= 0) return null;
            if (_unreadable.Contains(source.GetEntityId())) return null;

            Mesh result = null;
            try
            {
                result = source.isReadable && first == 0 && count >= source.subMeshCount
                    ? DeformReadable(source, toVanilla, ramp, ref raised, ref maxRise)
                    : DeformFromGpu(source, first, count, toVanilla, ramp, ref raised, ref maxRise);
            }
            catch (Exception e)
            {
                WarnReadbackOnce($"'{source.name}' threw {e.GetType().Name}: {e.Message}");
            }

            if (result == null)
            {
                // Counted before the copy was given up on; nothing was drawn from it.
                raised = 0;
                maxRise = 0f;
                _unreadable.Add(source.GetEntityId());
            }
            return result;
        }

        private static void WarnReadbackOnce(string detail)
        {
            if (_warnedReadback) return;
            _warnedReadback = true;
            CompetitiveAdjustments.ConfigManager.LogWarning(
                "End glass: could not build a deformed copy of the glass mesh (" + detail +
                "). The glass is drawn at its normal height; collision is unaffected.");
        }

        private static Mesh DeformReadable(Mesh source, Matrix4x4 toVanilla, Ramp ramp, ref int raised, ref float maxRise)
        {
            Matrix4x4 fromVanilla = toVanilla.inverse;
            Vector3[] vertices = source.vertices;

            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 p = toVanilla.MultiplyPoint3x4(vertices[i]);
                float before = p.y;
                if (!ramp.Apply(ref p)) continue;

                vertices[i] = fromVanilla.MultiplyPoint3x4(p);
                raised++;
                if (p.y - before > maxRise) maxRise = p.y - before;
            }

            Mesh copy = UnityEngine.Object.Instantiate(source);
            copy.name = "CompAdjustEndGlass";
            copy.hideFlags = HideFlags.HideAndDontSave;
            copy.vertices = vertices;
            copy.RecalculateBounds();
            return copy;
        }

        private static MeshBytes ReadMesh(Mesh source)
        {
            EntityId id = source.GetEntityId();
            if (_readCache.TryGetValue(id, out MeshBytes cached)) return cached;

            var data = new MeshBytes();

            GraphicsBuffer indexBuffer = source.GetIndexBuffer();
            try
            {
                data.IndexStride = indexBuffer.stride;
                data.Indices = new byte[indexBuffer.count * indexBuffer.stride];
                indexBuffer.GetData(data.Indices);
            }
            finally { indexBuffer.Dispose(); }

            int streams = source.vertexBufferCount;
            data.Streams = new byte[streams][];
            data.Strides = new int[streams];
            for (int s = 0; s < streams; s++)
            {
                GraphicsBuffer vertexBuffer = source.GetVertexBuffer(s);
                try
                {
                    data.Strides[s] = vertexBuffer.stride;
                    data.Streams[s] = new byte[vertexBuffer.count * vertexBuffer.stride];
                    vertexBuffer.GetData(data.Streams[s]);
                }
                finally { vertexBuffer.Dispose(); }
            }

            _readCache[id] = data;
            return data;
        }

        private static Mesh DeformFromGpu(
            Mesh source, int first, int count, Matrix4x4 toVanilla, Ramp ramp, ref int raised, ref float maxRise)
        {
            if (!source.HasVertexAttribute(VertexAttribute.Position)
                || source.GetVertexAttributeFormat(VertexAttribute.Position) != VertexAttributeFormat.Float32
                || source.GetVertexAttributeDimension(VertexAttribute.Position) < 3)
            {
                WarnReadbackOnce($"'{source.name}' does not store positions as three 32 bit floats");
                return null;
            }

            int posStream = source.GetVertexAttributeStream(VertexAttribute.Position);
            int posOffset = source.GetVertexAttributeOffset(VertexAttribute.Position);

            MeshBytes data = ReadMesh(source);
            if (data.IndexStride != 2 && data.IndexStride != 4)
            {
                WarnReadbackOnce($"'{source.name}' has an index stride of {data.IndexStride}");
                return null;
            }

            // Absolute vertex indices for the slice. Each sub-mesh of a combined mesh has
            // its own baseVertex, so the raw indices are not comparable until it is added.
            int end = Mathf.Min(first + count, source.subMeshCount);
            var descriptors = new List<SubMeshDescriptor>();
            var absolute = new List<int[]>();
            int minVertex = int.MaxValue, maxVertex = -1;
            Bounds expected = default;
            bool anyBounds = false;

            for (int sm = first; sm < end; sm++)
            {
                SubMeshDescriptor d = source.GetSubMesh(sm);
                var indices = new int[d.indexCount];

                for (int i = 0; i < d.indexCount; i++)
                {
                    int at = (d.indexStart + i) * data.IndexStride;
                    if (at + data.IndexStride > data.Indices.Length)
                    {
                        WarnReadbackOnce($"'{source.name}' sub-mesh {sm} points past the end of the index buffer");
                        return null;
                    }

                    int raw = data.IndexStride == 2
                        ? BitConverter.ToUInt16(data.Indices, at)
                        : (int)BitConverter.ToUInt32(data.Indices, at);
                    int vertex = raw + d.baseVertex;

                    indices[i] = vertex;
                    if (vertex < minVertex) minVertex = vertex;
                    if (vertex > maxVertex) maxVertex = vertex;
                }

                descriptors.Add(d);
                absolute.Add(indices);

                if (d.indexCount > 0)
                {
                    if (anyBounds) expected.Encapsulate(d.bounds);
                    else { expected = d.bounds; anyBounds = true; }
                }
            }

            if (maxVertex < minVertex || minVertex < 0)
            {
                WarnReadbackOnce($"'{source.name}' sub-meshes {first}..{end - 1} hold no triangles");
                return null;
            }
            int vertexCount = maxVertex - minVertex + 1;

            var slices = new byte[data.Streams.Length][];
            for (int s = 0; s < data.Streams.Length; s++)
            {
                int stride = data.Strides[s];
                int from = minVertex * stride;
                int length = vertexCount * stride;
                if (stride <= 0 || from + length > data.Streams[s].Length)
                {
                    WarnReadbackOnce($"'{source.name}' vertex stream {s} is shorter than its indices need");
                    return null;
                }

                slices[s] = new byte[length];
                Buffer.BlockCopy(data.Streams[s], from, slices[s], 0, length);
            }

            // Only vertices the slice references. The range between its lowest and highest
            // index can include vertices belonging to other renderers.
            var used = new bool[vertexCount];
            for (int k = 0; k < absolute.Count; k++)
            {
                int[] indices = absolute[k];
                for (int i = 0; i < indices.Length; i++) used[indices[i] - minVertex] = true;
            }

            Matrix4x4 fromVanilla = toVanilla.inverse;
            byte[] positions = slices[posStream];
            int posStride = data.Strides[posStream];
            var xyz = new float[3];
            Vector3 readMin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 readMax = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int v = 0; v < vertexCount; v++)
            {
                if (!used[v]) continue;

                int at = v * posStride + posOffset;
                Buffer.BlockCopy(positions, at, xyz, 0, 12);
                var raw = new Vector3(xyz[0], xyz[1], xyz[2]);
                readMin = Vector3.Min(readMin, raw);
                readMax = Vector3.Max(readMax, raw);

                Vector3 p = toVanilla.MultiplyPoint3x4(raw);
                float before = p.y;
                if (!ramp.Apply(ref p)) continue;

                raised++;
                if (p.y - before > maxRise) maxRise = p.y - before;

                Vector3 moved = fromVanilla.MultiplyPoint3x4(p);
                xyz[0] = moved.x; xyz[1] = moved.y; xyz[2] = moved.z;
                Buffer.BlockCopy(xyz, 0, positions, at, 12);
            }

            // A readback that returns zeros, or a layout that is not what the metadata
            // claims, produces positions that are plausible floats in the wrong place.
            // The sub-mesh bounds are independent of the readback, so they catch both.
            if (anyBounds && !RoughlyWithin(readMin, readMax, expected))
            {
                WarnReadbackOnce($"'{source.name}' read back as {readMin}..{readMax}, outside its bounds {expected}");
                return null;
            }

            var mesh = new Mesh { name = "CompAdjustEndGlass", hideFlags = HideFlags.HideAndDontSave };
            try
            {
                mesh.SetVertexBufferParams(vertexCount, source.GetVertexAttributes());

                bool sameLayout = mesh.vertexBufferCount == slices.Length
                    && mesh.GetVertexAttributeOffset(VertexAttribute.Position) == posOffset;
                for (int s = 0; sameLayout && s < slices.Length; s++)
                    sameLayout = mesh.GetVertexBufferStride(s) == data.Strides[s];

                if (!sameLayout)
                {
                    WarnReadbackOnce($"'{source.name}' has a vertex layout that could not be reproduced");
                    UnityEngine.Object.Destroy(mesh);
                    return null;
                }

                for (int s = 0; s < slices.Length; s++)
                    mesh.SetVertexBufferData(slices[s], 0, 0, slices[s].Length, s);

                int total = 0;
                for (int k = 0; k < absolute.Count; k++) total += absolute[k].Length;

                bool wide = vertexCount > 65535;
                mesh.SetIndexBufferParams(total, wide ? IndexFormat.UInt32 : IndexFormat.UInt16);
                if (wide)
                {
                    var packed = new uint[total];
                    int at = 0;
                    for (int k = 0; k < absolute.Count; k++)
                        for (int i = 0; i < absolute[k].Length; i++) packed[at++] = (uint)(absolute[k][i] - minVertex);
                    mesh.SetIndexBufferData(packed, 0, 0, total);
                }
                else
                {
                    var packed = new ushort[total];
                    int at = 0;
                    for (int k = 0; k < absolute.Count; k++)
                        for (int i = 0; i < absolute[k].Length; i++) packed[at++] = (ushort)(absolute[k][i] - minVertex);
                    mesh.SetIndexBufferData(packed, 0, 0, total);
                }

                mesh.subMeshCount = absolute.Count;
                int start = 0;
                for (int k = 0; k < absolute.Count; k++)
                {
                    mesh.SetSubMesh(k, new SubMeshDescriptor(start, absolute[k].Length, descriptors[k].topology));
                    start += absolute[k].Length;
                }

                mesh.RecalculateBounds();
                return mesh;
            }
            catch
            {
                UnityEngine.Object.Destroy(mesh);
                throw;
            }
        }

        private static bool RoughlyWithin(Vector3 min, Vector3 max, Bounds expected)
        {
            if (float.IsNaN(min.x + min.y + min.z + max.x + max.y + max.z)) return false;

            Vector3 slack = expected.size * 0.05f + Vector3.one * 0.25f;
            Vector3 lo = expected.min - slack;
            Vector3 hi = expected.max + slack;

            return min.x >= lo.x && min.y >= lo.y && min.z >= lo.z
                && max.x <= hi.x && max.y <= hi.y && max.z <= hi.z;
        }

        internal static Bounds TransformBounds(Matrix4x4 m, Bounds b)
        {
            Vector3 centre = m.MultiplyPoint3x4(b.center);
            Vector3 e = b.extents;
            var extents = new Vector3(
                Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
            return new Bounds(centre, extents * 2f);
        }

        // ── collision ────────────────────────────────────────────────────────────
        // The wedge is built from the barrier's own surface, found by casting rays at
        // it, rather than from its mesh. Rays work on whatever kind of collider the
        // barrier is, need no readable mesh, and run on a dedicated server, which has no
        // GPU to read the glass back from and is the one place the collision matters.

        private const int SweepSteps = 120;          // per end, across 180 degrees
        private const float WedgeThickness = 1f;     // outward, away from the ice
        private const float WedgeInset = 0.01f;      // behind the barrier face, never proud of it

        private static GameObject _colliderObject;
        private static MeshCollider _collider;
        private static Mesh _colliderMesh;
        private static int _colliderSignature;

        private static bool _colliderWanted;
        private static Transform _colliderLevelRoot;
        private static Vector3 _colliderScale = Vector3.one;
        private static Vector3 _colliderOffset;
        private static int _reportedColliderHash;
        private static float _barrierMissingSince = -1f;
        private static bool _warnedBarrierMissing;

        /// <summary>
        /// Builds, rebuilds or removes the wedge to match the current config. Runs on
        /// every role: this is collision, not rendering. Cheap when nothing has changed.
        /// </summary>
        internal static void SyncCollider(Transform levelRoot, Vector3 worldScale, Vector3 worldOffset)
        {
            _colliderWanted = Enabled && levelRoot != null;
            _colliderLevelRoot = levelRoot;
            _colliderScale = worldScale;
            _colliderOffset = worldOffset;

            if (!_colliderWanted) { DestroyCollider(); return; }
            TrySyncCollider();
        }

        /// <summary>
        /// 1 Hz retry. The first attempt can land before the barrier exists or while it
        /// is switched off, and nothing else would come back for it: the arena refresh
        /// only does real work when the config changes.
        /// </summary>
        internal static void Tick()
        {
            if (_colliderWanted) TrySyncCollider();
        }

        private static void TrySyncCollider()
        {
            Transform levelRoot = _colliderLevelRoot;
            if (levelRoot == null) { DestroyCollider(); return; }
            if (!ResolveBarrier(levelRoot))
            {
                // Used to return without a word, so a level with no such object (or one
                // that had lost it) left the raised glass without collision and nothing
                // in the log to say so. A few seconds of grace, because the first
                // attempts routinely land before the level is fully in.
                if (_barrierMissingSince < 0f) _barrierMissingSince = Time.unscaledTime;
                else if (!_warnedBarrierMissing && Time.unscaledTime - _barrierMissingSince > 10f)
                {
                    _warnedBarrierMissing = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        $"End glass: no collider named '{BarrierName}' under level root '{levelRoot.name}' after 10 s, " +
                        "so the raised glass has no collision. Will keep retrying.");
                }
                return;
            }
            _barrierMissingSince = -1f;
            _warnedBarrierMissing = false;

            Transform barrier = _barrierObject.transform;

            // The barrier's own height above the origin is deliberately NOT in here. The
            // Ruleset lowers it at runtime, the wedge is its child, and a lowered barrier
            // is the same barrier.
            int signature;
            unchecked
            {
                signature = _barrierObject.GetEntityId().GetHashCode();
                Vector3 lossy = barrier.lossyScale;
                signature = signature * 397 ^ Quantise(lossy.x);
                signature = signature * 397 ^ Quantise(lossy.y);
                signature = signature * 397 ^ Quantise(lossy.z);
                signature = signature * 397 ^ Quantise(_colliderScale.x);
                signature = signature * 397 ^ Quantise(_colliderScale.y);
                signature = signature * 397 ^ Quantise(_colliderScale.z);
                signature = signature * 397 ^ Quantise(_colliderOffset.x);
                signature = signature * 397 ^ Quantise(_colliderOffset.z);
                signature = signature * 397 ^ Quantise(_extraHeight);
                signature = signature * 397 ^ Quantise(_rampStartZ);
                signature = signature * 397 ^ Quantise(_rampEndZ);
            }

            if (_colliderObject != null && signature == _colliderSignature)
            {
                MatchBarrierSurface();
                return;
            }

            // Stale geometry is worse than none: it is a wall standing where the config
            // no longer puts one. Drop it first, then try to replace it.
            DestroyCollider();

            // The level root may have been rescaled this very frame. Rays are answered by
            // the physics scene, which only learns about that at the next sync.
            Physics.SyncTransforms();

            if (!TryGetBarrierBounds(out Bounds bounds)) return;

            Bounds vanilla = TransformBounds(WorldToVanilla(_colliderScale, _colliderOffset), bounds);
            var ramp = new Ramp();
            FillRamp(ramp, vanilla.center.z, vanilla.extents.z, _colliderScale.y);
            if (ramp.EndZ - ramp.StartZ <= 0.01f) return;   // reported by the visual half

            float lengthScale = Mathf.Abs(_colliderScale.z);
            float centreZ = _colliderOffset.z + _colliderScale.z * ramp.CentreZ;
            float startZ = ramp.StartZ * lengthScale;
            float endZ = ramp.EndZ * lengthScale;

            Mesh mesh = BuildWedgeMesh(barrier, bounds, centreZ, startZ, endZ, out int samples, out int misses);
            if (mesh == null)
            {
                ReportColliderOnce(false, signature, samples, misses);
                return;
            }

            var go = new GameObject(ColliderObjectName);
            go.transform.SetParent(barrier, false);
            go.layer = _barrierObject.layer;
            try { go.tag = _barrierObject.tag; } catch { }

            _collider = go.AddComponent<MeshCollider>();
            _collider.sharedMesh = mesh;
            _colliderObject = go;
            _colliderMesh = mesh;
            _colliderSignature = signature;

            MatchBarrierSurface();
            ReportColliderOnce(true, signature, samples, misses);
        }

        /// <summary>
        /// Keeps the wedge bouncing like the glass under it. Re-read on every pass
        /// because the soft-boards patch swaps the barrier's material for an instance of
        /// its own after the fact, and a copy taken once would be the stale one.
        /// </summary>
        private static void MatchBarrierSurface()
        {
            if (_collider == null || _barrierColliders.Length == 0 || _barrierColliders[0] == null) return;

            PhysicsMaterial material = _barrierColliders[0].sharedMaterial;
            if (_collider.sharedMaterial != material) _collider.sharedMaterial = material;
        }

        private static void ReportColliderOnce(bool built, int signature, int samples, int misses)
        {
            int hash = signature * 397 ^ samples * 31 ^ misses * 2 ^ (built ? 1 : 0);
            if (hash == _reportedColliderHash) return;
            _reportedColliderHash = hash;

            if (!built)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning(
                    $"End glass: could not trace '{BarrierName}' ({samples} surface sample(s), {misses} ray(s) that " +
                    "found nothing), so the raised glass has no collision yet. Will keep retrying.");
                return;
            }

            CompetitiveAdjustments.ConfigManager.Log(
                $"End glass: collider built on '{BarrierName}' from {samples} surface sample(s)" +
                (misses > 0 ? $" ({misses} ray(s) found no surface and were bridged)." : "."));
        }

        private static void DestroyCollider()
        {
            if (_colliderObject != null) UnityEngine.Object.Destroy(_colliderObject);
            if (_colliderMesh != null) UnityEngine.Object.Destroy(_colliderMesh);
            _colliderObject = null;
            _collider = null;
            _colliderMesh = null;
            _colliderSignature = 0;
        }

        /// <summary>Removes the wedge and stops retrying. The visual half is cleared separately.</summary>
        internal static void ClearCollider()
        {
            _colliderWanted = false;
            _colliderLevelRoot = null;
            _barrierMissingSince = -1f;
            _warnedBarrierMissing = false;
            DestroyCollider();
        }

        private static bool RaycastBarrier(Vector3 origin, Vector3 direction, float distance, out Vector3 point)
        {
            point = default;
            float best = float.MaxValue;
            var ray = new Ray(origin, direction);

            for (int i = 0; i < _barrierColliders.Length; i++)
            {
                Collider col = _barrierColliders[i];
                if (col == null || !col.enabled) continue;
                if (!col.Raycast(ray, out RaycastHit hit, distance) || hit.distance >= best) continue;

                best = hit.distance;
                point = hit.point;
            }

            return best < float.MaxValue;
        }

        /// <summary>
        /// One closed strip per end zone, sitting on the top edge of the barrier: flush
        /// with its inner face, <see cref="WedgeThickness"/> deep, and as tall at each
        /// point as the ramp says. Vertices are in the barrier's local space.
        ///
        /// The outline comes from a fan of rays out of the point on the centre line where
        /// the ramp starts. From there every ray lands in the end zone, in order around
        /// the boards, and a rink is convex so each one finds exactly one wall.
        /// </summary>
        private static Mesh BuildWedgeMesh(
            Transform barrier, Bounds bounds, float centreZ, float startZ, float endZ,
            out int samples, out int misses)
        {
            samples = 0;
            misses = 0;

            float top = bounds.max.y;
            float rayY = top - Mathf.Clamp(bounds.size.y * 0.02f, 0.05f, 0.5f);
            float reach = bounds.size.magnitude + 10f;
            float centreX = bounds.center.x;

            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            Matrix4x4 toLocal = barrier.worldToLocalMatrix;

            for (int side = -1; side <= 1; side += 2)
            {
                var pivot = new Vector3(centreX, rayY, centreZ + side * startZ);
                bool havePrevious = false;
                Vector3 prevInner = default, prevOut = default;
                float prevRise = 0f;

                for (int step = 0; step <= SweepSteps; step++)
                {
                    float angle = Mathf.PI * step / SweepSteps;
                    var direction = new Vector3(Mathf.Cos(angle), 0f, side * Mathf.Sin(angle));

                    // From the ice outward first, which lands on the face the puck meets.
                    // A barrier that only has outward-facing triangles is invisible from
                    // inside, so fall back to looking at it from behind.
                    if (!RaycastBarrier(pivot, direction, reach, out Vector3 hit)
                        && !RaycastBarrier(pivot + direction * reach, -direction, reach, out hit))
                    {
                        misses++;
                        continue;
                    }

                    samples++;
                    Vector3 inner = hit + direction * WedgeInset;
                    inner.y = top;

                    float rise = _extraHeight * Mathf.Clamp01((Mathf.Abs(inner.z - centreZ) - startZ) / (endZ - startZ));

                    if (havePrevious && (rise > 1e-4f || prevRise > 1e-4f))
                    {
                        AddWedgeSegment(vertices, triangles, toLocal,
                            prevInner, prevOut, prevRise, inner, direction, rise);
                    }

                    havePrevious = true;
                    prevInner = inner;
                    prevOut = direction;
                    prevRise = rise;
                }
            }

            if (triangles.Count == 0) return null;

            var mesh = new Mesh { name = "CompAdjustEndGlassCollider", hideFlags = HideFlags.HideAndDontSave };
            if (vertices.Count > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void AddWedgeSegment(
            List<Vector3> vertices, List<int> triangles, Matrix4x4 toLocal,
            Vector3 innerA, Vector3 outA, float riseA,
            Vector3 innerB, Vector3 outB, float riseB)
        {
            Vector3 up = Vector3.up;
            Vector3 outward = (outA + outB).normalized;

            // a = inner bottom, b = inner top, c = outer top, d = outer bottom
            Vector3 a0 = innerA, b0 = innerA + up * riseA, c0 = b0 + outA * WedgeThickness, d0 = a0 + outA * WedgeThickness;
            Vector3 a1 = innerB, b1 = innerB + up * riseB, c1 = b1 + outB * WedgeThickness, d1 = a1 + outB * WedgeThickness;

            AddQuad(vertices, triangles, toLocal, a0, b0, b1, a1, -outward);   // face the puck meets
            AddQuad(vertices, triangles, toLocal, b0, c0, c1, b1, up);         // top
            AddQuad(vertices, triangles, toLocal, c0, d0, d1, c1, outward);    // back
            AddQuad(vertices, triangles, toLocal, d0, a0, a1, d1, -up);        // underside
        }

        private static void AddQuad(
            List<Vector3> vertices, List<int> triangles, Matrix4x4 toLocal,
            Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 facing)
        {
            AddTriangle(vertices, triangles, toLocal, p0, p1, p2, facing);
            AddTriangle(vertices, triangles, toLocal, p0, p2, p3, facing);
        }

        private static void AddTriangle(
            List<Vector3> vertices, List<int> triangles, Matrix4x4 toLocal,
            Vector3 p0, Vector3 p1, Vector3 p2, Vector3 facing)
        {
            Vector3 normal = Vector3.Cross(p1 - p0, p2 - p0);
            // Where the rise is zero the quad collapses to a triangle and its other half
            // to a line. Leave the line out rather than hand the cooker a sliver.
            if (normal.sqrMagnitude < 1e-10f) return;

            if (Vector3.Dot(normal, facing) < 0f) { Vector3 swap = p1; p1 = p2; p2 = swap; }

            int index = vertices.Count;
            vertices.Add(toLocal.MultiplyPoint3x4(p0));
            vertices.Add(toLocal.MultiplyPoint3x4(p1));
            vertices.Add(toLocal.MultiplyPoint3x4(p2));
            triangles.Add(index);
            triangles.Add(index + 1);
            triangles.Add(index + 2);
        }
    }
}
