// GoalieGloveBlocker.cs - A solid goalie blocker and a solid goalie glove, both hung
// on the goalie's stick positioner.
//
// Two separate features that share this file because they share everything but
// where they hang: EnableGoalieBlocker and EnableGoalieGlove, each with its own
// size and offset fields. Either can be on without the other.
//
//   Blocker  a board on the stick hand, in front of the stick. Its centre follows the
//            positioner's shaft target, the point the top of the stick is pulled
//            toward, and it turns with the stick: its long side lies along the line
//            from the blade target up to the shaft target, its face looks out the
//            way the goalie faces. The stick itself is a separate rigidbody dragged
//            to those targets by a PID and lags behind, so the blocker is where the
//            stick is being aimed, not where it has got to.
//   Glove    a mitt on the other hand, the side the stick's blade rests on, held out
//            to that side of the goalie's own centre line like a hand. With the
//            stick at its starting aim it is at its configured spot. From there it
//            follows the stick's aim, a fraction of the way: it lifts when the stick
//            is lifted and sweeps a little the way the stick sweeps. The sweep is
//            capped, so it stays on its own side with the stick all the way across.
//
// What went wrong before, so it is not tried again. Laid out in the positioner's own
// axes, the blocker lay flat (the shaft target stays level whatever the shaft does)
// and the glove sat out in front (the aim pivot rests turned toward the blade).
// Upright in the goalie's axes, the blocker ignored the stick's tilt and stood too
// high. Rigidly following the aim pivot, the glove swung round to the front of the
// goalie as soon as the stick left its starting aim, because the pivot is not on the
// goalie's centre line but out in front of it, and a full swing is most of a turn.
//
// Three things this rests on.
//
// 1. No networking of its own. StickPositioner.FixedUpdate has no server check: every
//    peer rotates the aim pivot and places the blade and shaft targets on every
//    physics tick, from the replicated aim input. Anything posed from those
//    transforms therefore moves on every peer, which is exactly how the leg pads
//    already work (PlayerLegPad is not networked either, each peer poses its own copy).
//
// 2. They are pads, physically. The positioner is a transform child of the PlayerBody,
//    so a collider under it with no rigidbody of its own joins the body's compound
//    collider, the same as a leg pad. Each new collider copies its layer, tag, physics
//    material and contact flags from one of the goalie's own leg pad colliders, so the
//    puck, other sticks and the layer matrix treat it as one more pad. The prefab's
//    layers cannot be read from code, which is the other reason to copy rather than
//    name a layer here.
//
// 3. Agreement. The server's copy is the one the puck hits, the client's copy is the
//    one a player sees. Switches, sizes and offsets travel in their own named message
//    rather than as new fields in ConfigSyncPackage, for the reason given at the top
//    of GoaliePadScale.cs: that payload is positional and size-checked. A client never
//    builds either from its own config file, and builds nothing until the server says.
//
// Lives in DashFallMod, which is patched on every role, for the reason spelled out on
// PlayerLegPadPatch: a patch that only exists on clients leaves the server without the
// colliders, and the server is the side that resolves puck contacts.
//
// Not in replays. Stick aim is not recorded, so a replay player's positioner targets
// mean nothing, and a glove hung on them would point somewhere the goalie never did.

using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace DashFallMod
{
    [HarmonyPatch]
    public static class GoalieGloveBlocker
    {
        public const string MessageName = "CPT_sync_gloveblocker";

        // One uint of switches (bit 0 blocker, bit 1 glove) and thirteen floats.
        // Positional like ConfigSyncPackage, so size-checked the same way. Both features
        // ride in one message so a client never holds half of an update.
        public const int WireSizeBytes = 4 + 13 * 4;

        private const uint BlockerBit = 1u;
        private const uint GloveBit = 1u << 1;

        /// <summary>
        /// Bounds on what a config may ask for. The floor keeps a box from collapsing to
        /// nothing, which PhysX rejects. The ceilings are only there so a typo (42 for
        /// 0.42) cannot fill the crease with one collider or park it across the rink.
        /// </summary>
        public const float MinSize = 0.02f;
        public const float MaxSize = 1f;
        public const float MaxOffset = 1.5f;

        private const string BlockerName = "CA Goalie Blocker";
        private const string GloveName = "CA Goalie Glove";
        private const string GloveAnchorName = "CA Goalie Glove Anchor";

        private const float RefreshInterval = 1f;     // re-read the settings, drop dead rigs
        private const float RetryInterval = 1f;       // a build that failed (pads not there yet)
        private const float IgnoreInterval = 1f;      // Unity drops ignore pairs, see StickPatch.SetIgnore
        private const float StickRescanInterval = 10f;

        // ------------------------------------------------------------------ settings

        private struct Part
        {
            public bool Enabled;
            public Vector3 Size;
            public Vector3 Offset;
        }

        private struct Settings
        {
            public Part Blocker;
            public Part Glove;
            public float GloveSwing;
        }

        private static bool Same(in Part a, in Part b) =>
            a.Enabled == b.Enabled && a.Size == b.Size && a.Offset == b.Offset;

        private static bool Same(in Settings a, in Settings b) =>
            Same(a.Blocker, b.Blocker) && Same(a.Glove, b.Glove) && a.GloveSwing == b.GloveSwing;

        private static float Num(float v, float fallback, float min, float max)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return Mathf.Clamp(v, min, max);
        }

        private static Vector3 ClampSize(Vector3 v) => new Vector3(
            Num(v.x, 0.2f, MinSize, MaxSize), Num(v.y, 0.2f, MinSize, MaxSize), Num(v.z, 0.2f, MinSize, MaxSize));

        private static Vector3 ClampOffset(Vector3 v) => new Vector3(
            Num(v.x, 0f, -MaxOffset, MaxOffset), Num(v.y, 0f, -MaxOffset, MaxOffset), Num(v.z, 0f, -MaxOffset, MaxOffset));

        /// <summary>Applied to a config on the server and again to whatever a client is sent.</summary>
        private static Settings Sanitize(Settings s)
        {
            s.Blocker.Size = ClampSize(s.Blocker.Size);
            s.Blocker.Offset = ClampOffset(s.Blocker.Offset);
            s.Glove.Size = ClampSize(s.Glove.Size);
            s.Glove.Offset = ClampOffset(s.Glove.Offset);
            s.GloveSwing = Num(s.GloveSwing, 1f, 0f, 1f);
            return s;
        }

        /// <summary>The final, clamped settings a config asks for.</summary>
        private static Settings Compose(CompetitiveAdjustments.CompTweaksConfig c)
        {
            if (c == null) return default;   // both switches off
            return Sanitize(new Settings
            {
                Blocker = new Part
                {
                    Enabled = c.EnableGoalieBlocker,
                    Size = new Vector3(c.GoalieBlockerSizeX, c.GoalieBlockerSizeY, c.GoalieBlockerSizeZ),
                    Offset = new Vector3(c.GoalieBlockerOffsetX, c.GoalieBlockerOffsetY, c.GoalieBlockerOffsetZ),
                },
                Glove = new Part
                {
                    Enabled = c.EnableGoalieGlove,
                    Size = new Vector3(c.GoalieGloveSizeX, c.GoalieGloveSizeY, c.GoalieGloveSizeZ),
                    Offset = new Vector3(c.GoalieGloveOffsetX, c.GoalieGloveOffsetY, c.GoalieGloveOffsetZ),
                },
                GloveSwing = c.GoalieGloveSwing,
            });
        }

        /// <summary>
        /// True when this server's config switches on either the blocker or the glove.
        /// Read from the config rather than from _current, which lags it by up to a
        /// second. See SharedConstants.GOALIE_GLOVE_BLOCKER_BUILD.
        /// </summary>
        public static bool ServerActive
        {
            get
            {
                var c = CompetitiveAdjustments.ConfigManager.CompTweaksEffective;
                return c != null && (c.EnableGoalieBlocker || c.EnableGoalieGlove);
            }
        }

        private static bool IsServer
        {
            get
            {
                var nm = NetworkManager.Singleton;
                return nm != null && nm.IsServer;
            }
        }

        // What the server last told this client. Session scoped, see ResetSynced.
        // default is both switches off.
        private static Settings _synced;

        private static Settings _current;

        // Goes up whenever a rig has to lay itself out again.
        private static int _version;

        private static float _nextRefreshAt;

        /// <summary>
        /// A server (dedicated or host) reads its own config. Everything else uses what
        /// the server sent, and has neither until it has: a client must never grow a
        /// collider the server does not have from its own local config file.
        /// </summary>
        private static Settings Resolve() =>
            IsServer ? Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective) : _synced;

        private static void RefreshCurrent()
        {
            Settings next = Resolve();
            if (Same(next, _current)) return;
            _current = next;
            _version++;
        }

        // ------------------------------------------------------------------ rigs

        /// <summary>One of the two, as built on one goalie.</summary>
        private sealed class PartObjects
        {
            public Transform Anchor;      // glove only: sits on the aim pivot and turns with it, parent of Root
            public Transform Follow;      // what this is posed from: shaft target (blocker), aim pivot (glove)
            public Transform Blade;       // blocker only: the blade target, the other end of the stick's line
            public GameObject Root;       // carries the collider
            public BoxCollider Collider;
            public Transform Visual;      // null on a headless server
            public MeshRenderer Renderer;
            public bool Hidden;           // Renderer was added to the body's first person hider

            public GameObject Top => Anchor != null ? Anchor.gameObject : Root;
        }

        private sealed class Rig
        {
            public StickPositioner Positioner;
            public PlayerBody Body;
            public PartObjects Blocker;
            public PartObjects Glove;
            public float BlockerRetryAt;
            public float GloveRetryAt;

            public PlayerHandedness Handedness;
            public int Version = -1;

            // Worked out in ApplyLayout, read every tick.
            public float GloveSide = -1f;     // -1 the goalie's left, +1 the right
            public Vector2 RestAim;           // the stick's starting aim: x pitch, y yaw, degrees
            public Vector3 BlockerOffset;     // metres, in the board's own axes, X already mirrored
            public Quaternion BlockerRotation = Quaternion.identity;   // last good one, see PoseBlocker

            // Server only: the goalie's own stick, which must pass through both.
            public Stick Stick;
            public Collider[] StickColliders;
            public float NextIgnoreAt;
            public float NextStickRescanAt;

            // Server only: the pad collider the setup was copied from, see FollowPadLayerRule.
            public Collider PadSource;
            public float NextPadFollowAt;

            // Server only, first rig only: what the diagnostics line compares against.
            public bool DiagArmed;
            public float DiagAt;
            public int PadLayer;
            public Vector3 ComBefore;
            public Vector3 InertiaBefore;
        }

        // Keyed by positioner. A handful of entries at most: one per goalie on the ice.
        private static readonly Dictionary<EntityId, Rig> _rigs = new Dictionary<EntityId, Rig>();

        private static readonly AccessTools.FieldRef<StickPositioner, GameObject> _raycastOriginRef = TryFieldRef<GameObject>("raycastOrigin");
        private static readonly AccessTools.FieldRef<StickPositioner, GameObject> _shaftTargetRef = TryFieldRef<GameObject>("shaftTarget");
        private static readonly AccessTools.FieldRef<StickPositioner, LayerMask> _rayMaskRef = TryFieldRef<LayerMask>("raycastLayerMask");

        // The aim the game resets a stick to, before handedness mirrors its yaw.
        private static readonly AccessTools.FieldRef<PlayerInput, Vector2> _initialAimRef = TryInitialAimRef();

        private static readonly AccessTools.FieldRef<StickPositioner, GameObject> _bladeTargetRef = TryFieldRef<GameObject>("bladeTarget");

        private static AccessTools.FieldRef<PlayerInput, Vector2> TryInitialAimRef()
        {
            try { return AccessTools.FieldRefAccess<PlayerInput, Vector2>("initialStickRaycastOriginAngle"); }
            catch { return null; }
        }

        // Null when the field is not there, which the build below reports once and
        // then treats as "cannot build", the same idiom as BoardBounceAdjustments_Patch.
        private static AccessTools.FieldRef<StickPositioner, T> TryFieldRef<T>(string name)
        {
            try { return AccessTools.FieldRefAccess<StickPositioner, T>(name); }
            catch { return null; }
        }

        private static bool _warnedFields;
        private static bool _warnedPads;
        private static bool _warnedRest;
        private static bool _warnedTick;
        private static bool _warnedSize;
        private static bool _loggedDiag;

        // ------------------------------------------------------------------ patches

        /// <summary>
        /// Runs after vanilla has rotated the aim pivot and placed the targets for this
        /// tick, on every peer, so the glove anchor is written from this tick's pose.
        ///
        /// Building happens here, lazily, rather than in a spawn hook, because nothing a
        /// build needs is guaranteed at any one spawn: the positioner is parented to the
        /// body only after its own spawn returns, the stick spawns after that, a client's
        /// sync can land after all three, and /reload can switch either feature on for a
        /// goalie who has been standing in the crease for ten minutes.
        ///
        /// Everything this adds exists before the physics step of the same tick, which
        /// runs after every FixedUpdate. That is what makes the lazy own-stick ignore
        /// below safe: a new stick or a new collider is always seen here first.
        /// </summary>
        [HarmonyPatch(typeof(StickPositioner), "FixedUpdate")]
        [HarmonyPostfix]
        public static void FixedUpdate_Postfix(StickPositioner __instance)
        {
            try
            {
                if (__instance != null) Tick(__instance);
            }
            catch (Exception ex)
            {
                if (_warnedTick) return;
                _warnedTick = true;
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker: tick failed (reported once): " + ex);
            }
        }

        /// <summary>
        /// The objects go with the positioner they hang on. This is the bookkeeping:
        /// the first person hider's list and the server's collider caches.
        /// </summary>
        [HarmonyPatch(typeof(StickPositioner), nameof(StickPositioner.OnNetworkDespawn))]
        [HarmonyPrefix]
        public static void OnNetworkDespawn_Prefix(StickPositioner __instance)
        {
            try
            {
                if (__instance == null) return;
                EntityId id = __instance.GetEntityId();
                if (!_rigs.TryGetValue(id, out Rig rig)) return;
                _rigs.Remove(id);
                if (DestroyPart(rig, ref rig.Blocker) | DestroyPart(rig, ref rig.Glove))
                    OnCollidersChanged(rig.Body, added: false);
            }
            catch (Exception ex)
            {
                // Never let our bookkeeping stop the vanilla despawn.
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker: despawn cleanup failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ per tick

        private static void Tick(StickPositioner sp)
        {
            float now = Time.fixedTime;
            if (now >= _nextRefreshAt)
            {
                // Covers the cases nothing calls ReapplyAll for: a server that has just
                // loaded its config, and a process that has just become a host.
                _nextRefreshAt = now + RefreshInterval;
                RefreshCurrent();
                if (_rigs.Count > 0) Prune();
            }

            Settings s = _current;
            bool anyOn = s.Blocker.Enabled || s.Glove.Enabled;
            // The whole cost of this feature while it is off: every skater's positioner
            // comes through here every tick.
            if (!anyOn && _rigs.Count == 0) return;

            EntityId id = sp.GetEntityId();
            _rigs.TryGetValue(id, out Rig rig);

            PlayerBody body = null;
            bool eligible = anyOn && IsEligible(sp, out body);
            bool wantBlocker = eligible && s.Blocker.Enabled;
            bool wantGlove = eligible && s.Glove.Enabled;

            if (rig == null)
            {
                if (!wantBlocker && !wantGlove) return;
                rig = new Rig { Positioner = sp, Body = body };
                _rigs[id] = rig;
            }

            // The two are reconciled separately, so switching one off on /reload takes
            // only that one away and leaves the other where it is.
            bool added = Reconcile(rig, sp, ref rig.Blocker, ref rig.BlockerRetryAt, wantBlocker, false, now, out bool removedBlocker);
            added |= Reconcile(rig, sp, ref rig.Glove, ref rig.GloveRetryAt, wantGlove, true, now, out bool removedGlove);

            if (added || removedBlocker || removedGlove)
            {
                rig.Version = -1;         // lay out again
                rig.Stick = null;         // and take the own-stick ignores again, below
                rig.NextPadFollowAt = 0f; // and the pad's layer overrides
                OnCollidersChanged(rig.Body, added);
            }

            if (rig.Blocker == null && rig.Glove == null)
            {
                // Nothing built. Keep the entry only while a build is still wanted and
                // being retried.
                if (!wantBlocker && !wantGlove) _rigs.Remove(id);
                return;
            }

            if (rig.Version != _version || rig.Handedness != sp.Handedness) ApplyLayout(rig, sp, s);
            PoseBlocker(rig);
            PoseGlove(rig, s.GloveSwing);

            if (IsServer)
            {
                UpkeepStickIgnores(rig, sp, now);
                FollowPadLayerRule(rig, now);
                if (rig.DiagArmed && now >= rig.DiagAt) LogDiagnostics(rig, sp);
            }
        }

        /// <summary>
        /// A goalie's live positioner, still hanging on the body it was spawned for.
        /// Role is read every tick rather than once, so a positioner that outlives a
        /// role change loses its glove on the next tick.
        /// </summary>
        private static bool IsEligible(StickPositioner sp, out PlayerBody body)
        {
            body = null;
            Player player = sp.Player;
            if (player == null || player.IsReplay || player.Role != PlayerRole.Goalie) return false;

            PlayerBody b = sp.PlayerBody;
            if (b == null || b.Rigidbody == null) return false;
            // Until the positioner is parented to the body, a collider under it belongs
            // to no rigidbody at all: a static collider teleporting about the crease.
            if (!sp.transform.IsChildOf(b.transform)) return false;

            body = b;
            return true;
        }

        /// <summary>
        /// Brings one of the two in line with whether it is wanted. Returns true when it
        /// was built on this call; <paramref name="removed"/> is set when it was taken down.
        /// </summary>
        private static bool Reconcile(Rig rig, StickPositioner sp, ref PartObjects part, ref float retryAt,
                                      bool want, bool isGlove, float now, out bool removed)
        {
            removed = false;

            // Unity null: the transform it hung on was destroyed under us.
            bool built = part != null && part.Root != null;
            if (part != null && !built) { DestroyPart(rig, ref part); removed = true; }

            if (built && !want)
            {
                DestroyPart(rig, ref part);
                removed = true;
                return false;
            }

            if (built || !want || now < retryAt) return false;

            if (TryBuildPart(rig, sp, isGlove, out part)) return true;

            part = null;
            retryAt = now + RetryInterval;
            return false;
        }

        // ------------------------------------------------------------------ build

        private static bool TryBuildPart(Rig rig, StickPositioner sp, bool isGlove, out PartObjects part)
        {
            part = null;

            if (_raycastOriginRef == null || _shaftTargetRef == null)
            {
                if (!_warnedFields)
                {
                    _warnedFields = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "Goalie glove/blocker: StickPositioner no longer has a raycastOrigin or shaftTarget field, " +
                        "so there is nothing to hang them on. This game build needs a mod update.");
                }
                return false;
            }

            GameObject pivotObject = _raycastOriginRef(sp);
            GameObject followObject = isGlove ? pivotObject : _shaftTargetRef(sp);
            if (pivotObject == null || followObject == null) return false;

            // Neither hangs ON the transform it follows. Both go under the aim pivot's
            // parent, which is the frame the aim angles are measured in: its forward is
            // the goalie's forward, where the pivot's own forward is wherever the stick
            // points and the shaft target's is wherever the blade is. This file then
            // poses them from the shaft target and the pivot each tick.
            Transform host = pivotObject.transform.parent;
            if (host == null) return false;

            if (!TryFindPadSource(rig.Body, out Collider padCollider, out Renderer padRenderer))
            {
                if (!_warnedPads)
                {
                    _warnedPads = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "Goalie glove/blocker: no solid collider found under a goalie's leg pads yet, so there is " +
                        "nothing to base the new colliders on. Retrying every second (reported once).");
                }
                return false;
            }

            ArmDiagnostics(rig, padCollider);
            rig.PadSource = padCollider;

            var p = new PartObjects();
            try
            {
                int layer = padCollider.gameObject.layer;

                Transform parent = host;
                if (isGlove)
                {
                    var anchor = new GameObject(GloveAnchorName);
                    anchor.layer = layer;
                    anchor.transform.SetParent(host, false);
                    p.Anchor = anchor.transform;
                    parent = anchor.transform;
                }
                p.Follow = followObject.transform;
                if (!isGlove)
                {
                    // The game hangs the shaft target on the blade target (see
                    // StickPositioner.PrepareShaftTarget), so the parent is the fallback.
                    GameObject bladeObject = _bladeTargetRef != null ? _bladeTargetRef(sp) : null;
                    p.Blade = bladeObject != null ? bladeObject.transform : followObject.transform.parent;
                }

                var go = new GameObject(isGlove ? GloveName : BlockerName);
                go.layer = layer;
                try { go.tag = padCollider.gameObject.tag; } catch { }
                go.transform.SetParent(parent, false);
                p.Root = go;

                // A box for both. The mitt is drawn rounder than it is: a convex mesh
                // collider needs a readable mesh, and a box is what the puck sees on a
                // pad anyway.
                BoxCollider box = go.AddComponent<BoxCollider>();
                CopyPadSetup(padCollider, box);
                p.Collider = box;

                if (!ArenaProxyVisual.IsHeadless())
                    BuildVisual(p, rig, isGlove, padRenderer);

                part = p;
                return true;
            }
            catch (Exception ex)
            {
                DestroyPart(rig, ref p);
                CompetitiveAdjustments.ConfigManager.LogWarning(
                    "Goalie glove/blocker: could not build the " + (isGlove ? "glove" : "blocker") + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// One solid collider under one of this goalie's pads, and something that draws
        /// a pad. Skaters carry the same two pad objects switched off, hence the active
        /// checks; they never get here, but a goalie mid-spawn can look the same.
        /// </summary>
        private static bool TryFindPadSource(PlayerBody body, out Collider collider, out Renderer renderer)
        {
            collider = null;
            renderer = null;

            var pads = GoalieDashExtend.GetLegPads(body);
            for (int i = 0; i < pads.Count; i++)
            {
                PlayerLegPad pad = pads[i].pad;
                if (pad == null || !pad.gameObject.activeInHierarchy) continue;

                foreach (Collider c in pad.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || c.isTrigger || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                    collider = c;
                    break;
                }
                if (collider == null) continue;

                renderer = pad.GetComponentInChildren<Renderer>(true);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Everything that makes a leg pad collider behave the way it does toward the
        /// puck and toward sticks, other than its shape. sharedMaterial, never material:
        /// reading .material would clone the pad's physics material onto the pad.
        /// </summary>
        private static void CopyPadSetup(Collider pad, BoxCollider box)
        {
            box.isTrigger = false;
            box.sharedMaterial = pad.sharedMaterial;
            box.hasModifiableContacts = pad.hasModifiableContacts;
            box.contactOffset = pad.contactOffset;
            box.excludeLayers = pad.excludeLayers;
            box.includeLayers = pad.includeLayers;
            box.layerOverridePriority = pad.layerOverridePriority;
            box.providesContacts = pad.providesContacts;
        }

        /// <summary>
        /// Takes one of the two down. Safe on a half-built one and on one whose objects
        /// Unity has already destroyed. Returns whether there was anything to take down.
        /// </summary>
        private static bool DestroyPart(Rig rig, ref PartObjects part)
        {
            PartObjects p = part;
            part = null;
            if (p == null) return false;

            try
            {
                if (p.Hidden && p.Renderer != null && rig.Body != null)
                {
                    MeshRendererHider hider = rig.Body.MeshRendererHider;
                    if (hider != null && hider.meshRenderers != null) hider.meshRenderers.Remove(p.Renderer);
                }

                // Destroy is deferred to the end of the frame. Switched off first, so
                // the collider is out of the simulation by this tick's physics step.
                if (p.Collider != null) p.Collider.enabled = false;

                GameObject top = p.Top;
                if (top != null) UnityEngine.Object.Destroy(top);
                // Half built: the root was made but never got under its anchor.
                if (p.Root != null && p.Root != top && (p.Anchor == null || !p.Root.transform.IsChildOf(p.Anchor)))
                    UnityEngine.Object.Destroy(p.Root);
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.Dbg("Goalie glove/blocker: teardown failed: " + ex.Message);
            }
            return true;
        }

        // ------------------------------------------------------------------ layout

        /// <summary>
        /// 1 / lossyScale, per axis, so that a child of <paramref name="t"/> given this
        /// as its localScale is one metre to the unit whatever the body above it has
        /// been scaled to (EnableSmallerModels, a thinned skater model).
        /// </summary>
        private static Vector3 InverseScale(Transform t)
        {
            if (t == null) return Vector3.one;
            Vector3 s = t.lossyScale;
            return new Vector3(Inv(s.x), Inv(s.y), Inv(s.z));
        }

        private static float Inv(float v) => Mathf.Abs(v) < 1e-4f ? 1f : 1f / v;

        /// <summary>
        /// The stick's starting aim (x pitch, y yaw, in degrees) and which side of the
        /// goalie it points to (-1 left, +1 right).
        ///
        /// That side is the glove's. Seen in game: a stick whose aim rests to the left
        /// has its blade out to the left and its top hand, where the blocker goes, on
        /// the right, which leaves the left hand for the glove. The side is taken from
        /// the rest yaw the game itself uses rather than from a rule about what Left and
        /// Right mean, so it stays right if a game build flips that convention.
        /// </summary>
        private static void ReadRest(StickPositioner sp, out Vector2 rest, out float side)
        {
            // Mirrors PlayerInput.GetInitialStickRaycastOriginAngle, which is private:
            // the prefab's angle, yaw negated for a left-handed player.
            rest = Vector2.zero;
            bool known = false;
            try
            {
                PlayerInput input = sp.Player != null ? sp.Player.PlayerInput : null;
                if (_initialAimRef != null && input != null)
                {
                    rest = _initialAimRef(input);
                    if (sp.Handedness == PlayerHandedness.Left) rest.y = -rest.y;
                    known = true;
                }
            }
            catch { }

            if (!known && !_warnedRest)
            {
                _warnedRest = true;
                CompetitiveAdjustments.ConfigManager.LogWarning(
                    "Goalie glove/blocker: could not read the stick's starting aim, so the glove is placed as if " +
                    "the stick started aimed straight ahead. It may sit on the wrong side; this game build needs a mod update.");
            }

            if (Mathf.Abs(rest.y) >= 1f) side = Mathf.Sign(rest.y);
            else side = sp.Handedness == PlayerHandedness.Left ? -1f : 1f;
        }

        private static void ApplyLayout(Rig rig, StickPositioner sp, Settings s)
        {
            rig.Version = _version;
            rig.Handedness = sp.Handedness;

            ReadRest(sp, out rig.RestAim, out rig.GloveSide);

            PartObjects b = rig.Blocker;
            if (b != null && b.Root != null)
            {
                Transform t = b.Root.transform;
                t.localScale = InverseScale(t.parent);
                // X is toward the stick hand's own side, away from the body, so one
                // number serves both handednesses. Position and rotation are PoseBlocker's.
                rig.BlockerOffset = new Vector3(-rig.GloveSide * s.Blocker.Offset.x, s.Blocker.Offset.y, s.Blocker.Offset.z);
                b.Collider.center = Vector3.zero;
                b.Collider.size = s.Blocker.Size;
                if (b.Visual != null) b.Visual.localScale = s.Blocker.Size;
            }

            PartObjects g = rig.Glove;
            if (g != null && g.Root != null && g.Anchor != null)
            {
                g.Anchor.localScale = InverseScale(g.Anchor.parent);

                Transform t = g.Root.transform;
                t.localScale = Vector3.one;
                t.localRotation = Quaternion.identity;
                // From the goalie's centre line, at the aim pivot's height: the anchor
                // PoseGlove keeps there is what this is measured from.
                t.localPosition = new Vector3(rig.GloveSide * s.Glove.Offset.x, s.Glove.Offset.y, s.Glove.Offset.z);
                g.Collider.center = Vector3.zero;
                g.Collider.size = s.Glove.Size;
                // A unit sphere is one unit across, so this is the ellipsoid that just
                // fits inside the box the puck actually hits.
                if (g.Visual != null) g.Visual.localScale = s.Glove.Size;
            }
        }

        // How far the board's face leans back from "straight ahead" toward "straight
        // up". Not zero, so that a stick pointing dead ahead still has a face direction.
        private const float BlockerFaceLift = 0.35f;

        /// <summary>
        /// The blocker is held the way a hand on the stick would hold it.
        ///
        /// Its long side runs along the stick, taken as the line from the blade target up
        /// to the shaft target: the two points the game pulls the stick's two handles to,
        /// so the stick ends up along it. The shaft target's own rotation is no use for
        /// this, it is the blade's heading over the ice and stays level. Its face looks
        /// out the way the goalie faces, as near as it can while staying square to the
        /// stick. Its centre is the shaft target plus the configured offset, measured in
        /// the board's own axes: along the stick, and out in front of it.
        /// </summary>
        private static void PoseBlocker(Rig rig)
        {
            PartObjects b = rig.Blocker;
            if (b == null || b.Root == null || b.Follow == null) return;

            Transform t = b.Root.transform;
            Transform frame = t.parent;
            if (frame == null) return;

            Vector3 hand = b.Follow.position;

            // Up the stick, from the blade toward the knob.
            Vector3 along = b.Blade != null ? hand - b.Blade.position : frame.up;
            if (along.sqrMagnitude < 1e-6f) along = frame.up;
            along.Normalize();

            // The goalie's forward, with what lies along the stick taken out of it.
            Vector3 want = frame.forward + frame.up * BlockerFaceLift;
            Vector3 face = want - along * Vector3.Dot(want, along);
            // The stick pointing straight down that line has no "front". Keep the last
            // rotation rather than let the board spin on the spot.
            if (face.sqrMagnitude > 0.01f)
                rig.BlockerRotation = Quaternion.LookRotation(face.normalized, along);

            t.rotation = rig.BlockerRotation;
            t.position = hand + rig.BlockerRotation * rig.BlockerOffset;
        }

        // The glove's sweep to either side of its configured spot, and its lift above
        // and below it, never go past these, whatever GoalieGloveSwing is set to. The
        // sweep cap is what keeps the glove on its own side: the stick's aim travels the
        // best part of half a turn from one side to the other, and a glove that went
        // all that way with it would end up on the blocker's side.
        private const float GloveMaxSweep = 30f;
        private const float GloveMaxLift = 40f;

        /// <summary>
        /// The glove hangs on an arm from the goalie's centre line, at the aim pivot's
        /// height, and the arm follows the stick's aim. Not round the aim pivot itself:
        /// that sits out in front of the goalie, and a glove carried round it leaves its
        /// side at once.
        ///
        /// With the stick at its starting aim the arm is not turned at all and the glove
        /// is at its configured spot. Aim the stick across and the arm sweeps the same
        /// way about the upright axis, by GoalieGloveSwing of the angle. Lift the stick
        /// and the arm lifts, about the goalie's forward axis, by the same fraction.
        /// </summary>
        private static void PoseGlove(Rig rig, float swing)
        {
            PartObjects g = rig.Glove;
            if (g == null || g.Anchor == null || g.Follow == null) return;

            // The game writes the pivot's rotation as Euler(pitch, yaw, 0), so these
            // come back as it wrote them.
            Vector3 aim = g.Follow.localEulerAngles;
            float yaw = Mathf.DeltaAngle(rig.RestAim.y, aim.y);
            float pitch = Mathf.DeltaAngle(rig.RestAim.x, aim.x);

            float sweep = Mathf.Clamp(yaw * swing, -GloveMaxSweep, GloveMaxSweep);
            // A lower pitch is a higher stick. A positive turn about forward carries the
            // goalie's right up and the left down, so an arm out to the right lifts with
            // a positive turn and an arm out to the left with a negative one.
            float lift = Mathf.Clamp(-pitch * swing, -GloveMaxLift, GloveMaxLift) * rig.GloveSide;

            g.Anchor.localPosition = new Vector3(0f, g.Follow.localPosition.y, 0f);
            g.Anchor.localRotation = Quaternion.AngleAxis(sweep, Vector3.up) * Quaternion.AngleAxis(lift, Vector3.forward);
        }

        // ------------------------------------------------------------------ visuals

        private static readonly string[] _textureProps = { "_BaseMap", "_MainTex", "_BumpMap" };
        private static readonly string[] _colorProps = { "_BaseColor", "_Color" };

        // One material per pad material and team, shared by every glove and blocker
        // drawn with it. A few entries for the life of the process.
        private static readonly Dictionary<(Material, PlayerTeam), Material> _materials =
            new Dictionary<(Material, PlayerTeam), Material>();

        /// <summary>
        /// A board for the blocker, an ellipsoid for the mitt. The asset bundle the mod
        /// used to ship is gone, so these are the engine's own primitives.
        /// </summary>
        private static void BuildVisual(PartObjects p, Rig rig, bool isGlove, Renderer padRenderer)
        {
            GameObject vis = GameObject.CreatePrimitive(isGlove ? PrimitiveType.Sphere : PrimitiveType.Cube);
            vis.name = p.Root.name + " Mesh";

            // The primitive comes with a collider of its own. Switched off before it is
            // destroyed: Destroy waits for the end of the frame, and until then it would
            // be a second, differently shaped collider on the goalie.
            Collider own = vis.GetComponent<Collider>();
            if (own != null)
            {
                own.enabled = false;
                UnityEngine.Object.Destroy(own);
            }

            // Drawn on whatever layer the pads are drawn on, so every camera that shows
            // the pads shows these. With no collider the layer means nothing to physics.
            vis.layer = padRenderer != null ? padRenderer.gameObject.layer : p.Root.layer;
            vis.transform.SetParent(p.Root.transform, false);
            p.Visual = vis.transform;

            MeshRenderer mr = vis.GetComponent<MeshRenderer>();
            p.Renderer = mr;
            if (mr == null) return;

            PlayerTeam team = PlayerTeam.None;
            Player player = rig.Positioner != null ? rig.Positioner.Player : null;
            if (player != null) team = player.Team;

            Material mat = GetMaterial(padRenderer, team);
            if (mat != null) mr.sharedMaterial = mat;

            if (padRenderer != null)
            {
                mr.shadowCastingMode = padRenderer.shadowCastingMode;
                mr.receiveShadows = padRenderer.receiveShadows;
            }

            // First person hides the player's own model through this list. If it hides
            // the pads it should hide these too, and start in the state they are in now.
            MeshRendererHider hider = rig.Body != null ? rig.Body.MeshRendererHider : null;
            if (hider != null && hider.meshRenderers != null && padRenderer is MeshRenderer padMesh
                && hider.meshRenderers.Contains(padMesh))
            {
                hider.meshRenderers.Add(mr);
                mr.enabled = padMesh.enabled;
                p.Hidden = true;
            }
        }

        /// <summary>
        /// The pad's own material, so the shader and its lighting match the pads, with
        /// the textures taken off (a pad's texture wrapped round a cube is noise) and
        /// the colour set to the team's.
        /// </summary>
        private static Material GetMaterial(Renderer padRenderer, PlayerTeam team)
        {
            Material source = padRenderer != null ? padRenderer.sharedMaterial : null;
            var key = (source, team);
            if (_materials.TryGetValue(key, out Material cached) && cached != null) return cached;

            Material mat;
            if (source != null)
            {
                mat = new Material(source);
            }
            else
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default");
                if (shader == null) return null;   // keep the primitive's default material
                mat = new Material(shader);
            }
            mat.name = "CA Goalie Glove Blocker " + team;

            Color color;
            try { color = PlayerUtils.GetTeamColor(team); }
            catch { color = Color.gray; }

            foreach (string prop in _textureProps)
                if (mat.HasProperty(prop)) mat.SetTexture(prop, null);
            foreach (string prop in _colorProps)
                if (mat.HasProperty(prop)) mat.SetColor(prop, color);

            _materials[key] = mat;
            return mat;
        }

        // ------------------------------------------------------------------ server upkeep

        /// <summary>
        /// The goalie's own stick passes through both. The blocker sits on the very
        /// point the top of the stick is being pulled to, so without this the stick and
        /// the goalie's body would shove each other on every tick.
        ///
        /// Unconditional, unlike UnapplySelfStickOnBodyCollisions, which only acts while
        /// StickBodyCollision is on: whether a stick meets a pad with that switch off is
        /// a matter of the layer matrix, and this must hold either way.
        ///
        /// Pairs are taken again once a second because Unity drops a pair when either
        /// collider is disabled and enabled again (see StickPatch.SetIgnore, which also
        /// makes the repeat cost two lookups when nothing changed).
        /// </summary>
        private static void UpkeepStickIgnores(Rig rig, StickPositioner sp, float now)
        {
            Stick stick = sp.Stick;
            if (stick == null)
            {
                rig.Stick = null;
                rig.StickColliders = null;
                return;
            }

            bool newStick = stick != rig.Stick;
            if (newStick || rig.StickColliders == null || now >= rig.NextStickRescanAt)
            {
                // The rescan is for a collider the stick gains after spawn. The mid-stick
                // box is added in a spawn postfix, but nothing promises that stays so.
                rig.Stick = stick;
                rig.StickColliders = stick.GetComponentsInChildren<Collider>(true);
                rig.NextStickRescanAt = now + StickRescanInterval;
                newStick = true;
            }

            if (!newStick && now < rig.NextIgnoreAt) return;
            rig.NextIgnoreAt = now + IgnoreInterval;

            Collider blocker = rig.Blocker != null ? rig.Blocker.Collider : null;
            Collider glove = rig.Glove != null ? rig.Glove.Collider : null;
            Collider[] stickColliders = rig.StickColliders;
            for (int i = 0; i < stickColliders.Length; i++)
            {
                Collider sc = stickColliders[i];
                if (sc == null) continue;
                if (blocker != null) CompetitivePuckTweaks.src.StickPatch.SetIgnore(sc, blocker, true);
                if (glove != null) CompetitivePuckTweaks.src.StickPatch.SetIgnore(sc, glove, true);
            }
        }

        /// <summary>
        /// StickPadCollision decides whether sticks meet a goalie's leg pads by writing
        /// the stick layer into each pad collider's include and exclude overrides, and
        /// it finds those colliders under PlayerLegPad, where these are not. The copy
        /// made at build time is whatever the pad carried at that moment, so a config
        /// edit afterwards (or StickBodyCollision going off, which puts the pads back to
        /// vanilla) would leave the glove and blocker on the old rule while the pads
        /// moved to the new one. Following the pad they were copied from keeps "they are
        /// pads" true without that feature having to know these exist.
        ///
        /// The goalie's own stick is unaffected either way: a pair ignored one by one
        /// stays ignored whatever the layer overrides say.
        /// </summary>
        private static void FollowPadLayerRule(Rig rig, float now)
        {
            if (now < rig.NextPadFollowAt) return;
            rig.NextPadFollowAt = now + IgnoreInterval;

            Collider pad = rig.PadSource;
            if (pad == null) return;   // Unity null: the pad went, keep what we have

            LayerMask include = pad.includeLayers, exclude = pad.excludeLayers;
            FollowPad(rig.Blocker, include, exclude);
            FollowPad(rig.Glove, include, exclude);
        }

        private static void FollowPad(PartObjects part, LayerMask include, LayerMask exclude)
        {
            Collider c = part != null ? part.Collider : null;
            if (c == null) return;
            if (c.includeLayers.value != include.value) c.includeLayers = include;
            if (c.excludeLayers.value != exclude.value) c.excludeLayers = exclude;
        }

        /// <summary>
        /// Other features keep lists of a body's colliders, read once at spawn on the
        /// stated grounds that nothing adds one afterwards. This does, so those lists
        /// are dropped and read again. Server only: that is where they are kept.
        /// </summary>
        private static void OnCollidersChanged(PlayerBody body, bool added)
        {
            if (body == null || !IsServer) return;

            try
            {
                // Rebuilt on that body's next stick tick, through AppendColliderIds below.
                CompetitivePuckTweaks.src.StickOnBodyImmovable.UnregisterBody(body);

                // DisableGoalieStickBodyCollision: another goalie's stick ignores every
                // collider of this body, which now includes these. A removed collider
                // needs nothing, the lists drop destroyed entries on their own.
                if (added) CompetitivePuckTweaks.src.StickOnBodyCollisions.RefreshStickBodyIgnores();
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.Dbg("Goalie glove/blocker: collider cache refresh failed: " + ex.Message);
            }
        }

        /// <summary>
        /// The glove and blocker colliders this body carries, for StickOnBodyImmovable's
        /// pad list: a stick on the glove is a stick on a pad (StickImmovableGoaliePads),
        /// not on the goalie's body.
        /// </summary>
        internal static void AppendColliderIds(PlayerBody body, ICollection<EntityId> ids)
        {
            if (body == null || ids == null || _rigs.Count == 0) return;

            foreach (Rig rig in _rigs.Values)
            {
                if (rig.Body != body) continue;
                if (rig.Blocker != null && rig.Blocker.Collider != null) ids.Add(rig.Blocker.Collider.GetEntityId());
                if (rig.Glove != null && rig.Glove.Collider != null) ids.Add(rig.Glove.Collider.GetEntityId());
            }
        }

        // ------------------------------------------------------------------ diagnostics

        private static void ArmDiagnostics(Rig rig, Collider padCollider)
        {
            if (_loggedDiag || rig.DiagArmed || !IsServer) return;
            Rigidbody rb = rig.Body != null ? rig.Body.Rigidbody : null;
            if (rb == null) return;

            rig.DiagArmed = true;
            // A second later, not now: the body's mass properties are recomputed in the
            // physics step, so "after" read on this tick would still be "before".
            rig.DiagAt = Time.fixedTime + 1f;
            rig.PadLayer = padCollider.gameObject.layer;
            rig.ComBefore = rb.centerOfMass;
            rig.InertiaBefore = rb.inertiaTensor;
        }

        /// <summary>
        /// One block of lines, once per server run, a second after the first build. The
        /// prefab lives in the game's own bundle, so which layer a pad is on, what that
        /// layer collides with and whether the positioner is really part of the body's
        /// rigidbody cannot be read from code; this is where an operator finds out.
        /// </summary>
        private static void LogDiagnostics(Rig rig, StickPositioner sp)
        {
            rig.DiagArmed = false;
            if (_loggedDiag) return;
            _loggedDiag = true;

            try
            {
                Rigidbody rb = rig.Body != null ? rig.Body.Rigidbody : null;
                if (rb == null) return;

                int layer = rig.PadLayer;
                var meets = new List<string>();
                for (int i = 0; i < 32; i++)
                {
                    string name = LayerMask.LayerToName(i);
                    if (string.IsNullOrEmpty(name) || Physics.GetIgnoreLayerCollision(layer, i)) continue;
                    meets.Add(name);
                }

                CompetitiveAdjustments.ConfigManager.Log(
                    $"Goalie glove/blocker built from a leg pad on layer '{LayerMask.LayerToName(layer)}', " +
                    $"which collides with: {string.Join(", ", meets)}. " +
                    $"Goalie centre of mass {rig.ComBefore.ToString("F3")} -> {rb.centerOfMass.ToString("F3")}, " +
                    $"inertia {rig.InertiaBefore.ToString("F3")} -> {rb.inertiaTensor.ToString("F3")}.");

                Collider[] ours =
                {
                    rig.Blocker != null ? rig.Blocker.Collider : null,
                    rig.Glove != null ? rig.Glove.Collider : null,
                };
                foreach (Collider c in ours)
                {
                    if (c == null || c.attachedRigidbody == rb) continue;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        $"Goalie glove/blocker: '{c.name}' is not part of the goalie's rigidbody " +
                        $"(it is on {(c.attachedRigidbody != null ? c.attachedRigidbody.name : "none")}). " +
                        "It will not move the puck the way a pad does; report this.");
                }

                // The game finds where the blade goes with a ray cast from the aim pivot.
                // If that ray can see the pad layer it can now see the glove and the
                // blocker, and the stick would aim at the goalie's own hands.
                if (_rayMaskRef != null && (_rayMaskRef(sp).value & (1 << layer)) != 0)
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "Goalie glove/blocker: the stick's aim ray cast includes the layer the pads are on. " +
                        "The stick may snap to the glove or blocker; report this if the goalie stick jitters.");
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker: diagnostics failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ config changes

        /// <summary>Entries whose positioner was destroyed without OnNetworkDespawn reaching us.</summary>
        private static void Prune()
        {
            List<EntityId> dead = null;
            foreach (var kv in _rigs)
            {
                if (kv.Value.Positioner == null)   // Unity null
                    (dead ?? (dead = new List<EntityId>())).Add(kv.Key);
            }
            if (dead == null) return;
            // Their objects went with the positioner they hung on.
            foreach (EntityId id in dead) _rigs.Remove(id);
        }

        /// <summary>
        /// Re-reads the settings and has every live rig lay itself out again on its next
        /// tick. Called when a server applies its config (/reload, the admin editor) and
        /// when a client's sync lands. Building and taking down are left to the tick, so
        /// they always happen ahead of a physics step.
        /// </summary>
        public static void ReapplyAll()
        {
            RefreshCurrent();
            // Unconditional: a body scale change (EnableSmallerModels) moves nothing in
            // the settings but does change what a metre is under that body.
            _version++;
            Prune();
        }

        // ------------------------------------------------------------------ sync

        /// <summary>Server to one client. Sent beside every CPT_sync_config.</summary>
        public static void ServerSend(CustomMessagingManager cmm, ulong targetId)
        {
            var nm = NetworkManager.Singleton;
            if (cmm == null || nm == null || !nm.IsServer) return;

            try
            {
                Settings s = Compose(CompetitiveAdjustments.ConfigManager.CompTweaksEffective);
                uint flags = 0;
                if (s.Blocker.Enabled) flags |= BlockerBit;
                if (s.Glove.Enabled) flags |= GloveBit;

                using (var writer = new FastBufferWriter(WireSizeBytes, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe(flags);
                    WriteVector(writer, s.Blocker.Size);
                    WriteVector(writer, s.Blocker.Offset);
                    WriteVector(writer, s.Glove.Size);
                    WriteVector(writer, s.Glove.Offset);
                    writer.WriteValueSafe(s.GloveSwing);
                    cmm.SendNamedMessage(MessageName, targetId, writer);
                }
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker sync send failed: " + ex.Message);
            }
        }

        private static void WriteVector(FastBufferWriter writer, Vector3 v)
        {
            writer.WriteValueSafe(v.x);
            writer.WriteValueSafe(v.y);
            writer.WriteValueSafe(v.z);
        }

        private static Vector3 ReadVector(FastBufferReader reader)
        {
            reader.ReadValueSafe(out float x);
            reader.ReadValueSafe(out float y);
            reader.ReadValueSafe(out float z);
            return new Vector3(x, y, z);
        }

        public static void ClientRegister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            cmm.RegisterNamedMessageHandler(MessageName, OnMessage);
        }

        public static void ClientUnregister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            try { cmm.UnregisterNamedMessageHandler(MessageName); } catch { }
        }

        private static void OnMessage(ulong senderId, FastBufferReader reader)
        {
            // Server to client only. Without this any client could hang a wall on every
            // goalie on a host, whose own client handler is registered too.
            if (senderId != NetworkManager.ServerClientId) return;

            int available = reader.Length - reader.Position;
            if (available != WireSizeBytes)
            {
                if (!_warnedSize)
                {
                    _warnedSize = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        $"Ignoring goalie glove/blocker sync: payload is {available} bytes, expected {WireSizeBytes}. " +
                        "The server is running a different CompetitiveAdjustments build; neither is shown here.");
                }
                return;
            }

            try
            {
                reader.ReadValueSafe(out uint flags);
                var s = new Settings();
                s.Blocker.Enabled = (flags & BlockerBit) != 0;
                s.Glove.Enabled = (flags & GloveBit) != 0;
                s.Blocker.Size = ReadVector(reader);
                s.Blocker.Offset = ReadVector(reader);
                s.Glove.Size = ReadVector(reader);
                s.Glove.Offset = ReadVector(reader);
                reader.ReadValueSafe(out s.GloveSwing);

                _synced = Sanitize(s);
                ReapplyAll();
            }
            catch (Exception ex)
            {
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker sync receive failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Forget the last server's glove and blocker. The next server may be vanilla, or
        /// a build that never sends this message, and must not inherit them.
        /// </summary>
        public static void ResetSynced()
        {
            _synced = default;
            ReapplyAll();
        }
    }
}
