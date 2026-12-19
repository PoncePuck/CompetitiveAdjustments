// GoalieGloveBlocker.cs - A solid goalie blocker and a solid goalie glove, both hung
// on the goalie's stick positioner.
//
// Two separate features that share this file because they share everything but
// where they hang: EnableGoalieBlocker and EnableGoalieGlove, each with its own
// size and offset fields. Either can be on without the other.
//
//   Blocker  a board on the stick hand, standing upright in front of the stick. Its
//            centre follows the positioner's shaft target, the point the top of the
//            stick is pulled toward. It is fixed to the stick's own frame: its face
//            looks out square to the stick's line over the ice, which is forward
//            with the stick where it starts, and stays on that same side of the
//            stick wherever the stick goes. Swing the stick right round and the
//            board comes round with it, to behind the stick. The stick itself is a
//            separate rigidbody dragged to those targets by a PID and lags behind,
//            so the blocker is where the stick is being aimed, not where it has got to.
//   Glove    a mitt on the other hand, the side the stick's blade rests on, held out
//            to that side of the goalie's own centre line like a hand. With the
//            stick at its starting aim it is at its configured spot. From there it
//            follows the stick's aim: straight up when the stick is lifted and
//            straight down when it is lowered, by a configured distance at the
//            stick's limits, and a little sideways the way the stick sweeps. The
//            sweep is capped, so it stays on its own side with the stick all the way
//            across. The goalie wearing them sees both drawn see-through.
//
// What went wrong before, so it is not tried again. Laid out in the shaft target's
// own axes with the long side along the stick, the blocker lay flat. Upright in the
// goalie's axes, it ignored the stick altogether and stood too high. Lying along the
// stick with its face held toward the goalie's front, it was horizontal (the stick
// is nearer level than upright) and stayed in front however the stick was turned.
// Rigidly following the aim pivot, the glove swung round to the front of the goalie
// as soon as the stick left its starting aim, because the pivot is not on the
// goalie's centre line but out in front of it, and a full swing is most of a turn.
// On an arm that turned upward with the stick, the glove could not get low or high
// enough: the stick only has 40 degrees of travel below its starting aim.
//
// Three things this rests on.
//
// 1. Each peer poses its own copy. StickPositioner.FixedUpdate has no server check:
//    every peer rotates the aim pivot and places the blade and shaft targets on every
//    physics tick, from the aim input's ServerValue. Anything posed from those
//    transforms therefore moves on every peer, which is exactly how the leg pads
//    already work (PlayerLegPad is not networked either, each peer poses its own copy).
//    Up to game build B1691 the game sent every player's aim to every client. From
//    B1692 the server keeps it to itself (PlayerInput.Client_RaycastOriginAngleInputRpc
//    answers RpcTarget.Server), so on a client the pivot never left its starting
//    rotation and both stood still while the server's copies went on moving. The
//    server therefore sends each goalie's aim itself now, see RelayAim.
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
// Replays. A replay records where each stick was, not where it was aimed, so a
// replay goalie's positioner sits at one aim throughout and its targets mean
// nothing. There both are posed from the replayed stick itself: the blocker from the
// stick's own rotation and the point on it the shaft target pulls, the glove from
// the aim worked back out of where the blade is. See AimFromStick.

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

        // One uint of switches (bit 0 blocker, bit 1 glove) and seventeen floats.
        // Positional like ConfigSyncPackage, so size-checked the same way. Both features
        // ride in one message so a client never holds half of an update.
        public const int WireSizeBytes = 4 + 17 * 4;

        // A goalie's stick aim, server to every client: the positioner's network
        // object id and the aim's pitch and yaw in degrees. See RelayAim.
        public const string AimMessageName = "CPT_goalie_aim";
        public const int AimWireSizeBytes = 8 + 2 * 4;

        // The game's own threshold for an aim worth sending (PlayerInput's
        // StickRaycastOriginAngleInput), in degrees.
        private const float AimSendThreshold = 0.1f;
        private const float AimSendInterval = 1f / 40f;   // at most this often per goalie
        // An unchanged aim is sent again this often. The channel is unreliable, and
        // this is also how a client that joined or built its rig late catches up.
        private const float AimHeartbeatInterval = 0.5f;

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
        public const float MaxTilt = 90f;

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
            public float BlockerTilt;
            public float GloveSwing;
            public float GloveReachUp;
            public float GloveReachDown;
            public float GloveReachOut;
        }

        private static bool Same(in Part a, in Part b) =>
            a.Enabled == b.Enabled && a.Size == b.Size && a.Offset == b.Offset;

        private static bool Same(in Settings a, in Settings b) =>
            Same(a.Blocker, b.Blocker) && Same(a.Glove, b.Glove) && a.BlockerTilt == b.BlockerTilt && a.GloveSwing == b.GloveSwing
            && a.GloveReachUp == b.GloveReachUp && a.GloveReachDown == b.GloveReachDown && a.GloveReachOut == b.GloveReachOut;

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
            s.BlockerTilt = Num(s.BlockerTilt, 0f, -MaxTilt, MaxTilt);
            s.GloveSwing = Num(s.GloveSwing, 0f, 0f, 1f);
            s.GloveReachUp = Num(s.GloveReachUp, 0f, 0f, MaxOffset);
            s.GloveReachDown = Num(s.GloveReachDown, 0f, 0f, MaxOffset);
            s.GloveReachOut = Num(s.GloveReachOut, 0f, 0f, MaxOffset);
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
                BlockerTilt = c.GoalieBlockerTilt,
                GloveSwing = c.GoalieGloveSwing,
                GloveReachUp = c.GoalieGloveReachUp,
                GloveReachDown = c.GoalieGloveReachDown,
                GloveReachOut = c.GoalieGloveReachOut,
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
            public Transform Anchor;      // glove only: on the goalie's centre line, turns for the sweep, parent of Root
            public Transform Follow;      // what this is posed from: shaft target (blocker), aim pivot (glove)
            public Transform Blade;       // blocker only: the blade target, whose rotation is the stick's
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
            public float PitchUpRange = DefaultPitchUpRange;       // degrees of aim from there to the stick's highest
            public float PitchDownRange = DefaultPitchDownRange;   // and to its lowest
            public float YawOutRange = DefaultYawOutRange;         // and to its furthest out on the glove's side
            public float BlockerFaceSign = 1f;   // which way along the stick's own right the board faces
            public Vector3 BlockerOffset;     // metres, in the upright board's axes, X already mirrored
            public Quaternion BlockerTilt = Quaternion.identity;   // the lean, about the board's own face
            public Vector3 GloveRest;         // metres from the anchor, with the stick at its starting aim
            public Quaternion BlockerRotation = Quaternion.identity;   // last good one, see PoseBlocker
            public float GloveReach;          // metres out the glove is now, eased toward the aim's, see PoseGlove
            public float GloveReachVelocity;  // SmoothDamp's own, metres a second

            // Server only: the goalie's own stick, which must pass through both.
            public Stick Stick;
            public Collider[] StickColliders;
            public float NextIgnoreAt;
            public float NextStickRescanAt;

            // Server only: the aim last sent to the clients and when, see RelayAim.
            public Vector2 AimSent;
            public float AimSentAt = float.NegativeInfinity;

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
        /// tick, on every peer, so both are posed from this tick's aim and targets.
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
            // A replay goalie's positioner is not being aimed. Its stick is the one
            // thing that moves as it did, so that is what both are posed from.
            Player player = sp.Player;
            Stick replayStick = player != null && player.IsReplay ? player.Stick : null;
            PoseBlocker(rig, replayStick);
            PoseGlove(rig, s, sp, replayStick);

            if (IsServer)
            {
                if (replayStick == null) RelayAim(rig, sp, player);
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
            if (player == null || player.Role != PlayerRole.Goalie) return false;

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
                    // Either way this is the transform the game turns to the stick's
                    // heading each tick, in PositionBladeTarget.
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

        // The game's own aim limits (PlayerInput: pitch -25..80 from a start of 40), used
        // only if they cannot be read.
        private const float DefaultPitchUpRange = 65f;
        private const float DefaultPitchDownRange = 40f;
        private const float DefaultYawOutRange = 12.5f;   // yaw starts at 80 of a limit of 92.5

        /// <summary>
        /// The stick's starting aim (x pitch, y yaw, in degrees), which side of the
        /// goalie it points to (-1 left, +1 right), and how many degrees the aim has
        /// above it, below it, and further out to that side.
        ///
        /// That side is the glove's. Seen in game: a stick whose aim rests to the left
        /// has its blade out to the left and its top hand, where the blocker goes, on
        /// the right, which leaves the left hand for the glove. The side is taken from
        /// the rest yaw the game itself uses rather than from a rule about what Left and
        /// Right mean, so it stays right if a game build flips that convention.
        /// </summary>
        private static void ReadRest(StickPositioner sp, out Vector2 rest, out float side, out float upRange, out float downRange, out float outRange)
        {
            // Mirrors PlayerInput.GetInitialStickRaycastOriginAngle, which is private:
            // the prefab's angle, yaw negated for a left-handed player.
            rest = Vector2.zero;
            upRange = DefaultPitchUpRange;
            downRange = DefaultPitchDownRange;
            outRange = DefaultYawOutRange;
            Vector2 min = Vector2.zero, max = Vector2.zero;
            bool known = false;
            try
            {
                PlayerInput input = sp.Player != null ? sp.Player.PlayerInput : null;
                if (_initialAimRef != null && input != null)
                {
                    rest = _initialAimRef(input);
                    if (sp.Handedness == PlayerHandedness.Left) rest.y = -rest.y;
                    // A lower pitch is a higher stick, so "up" runs to the minimum.
                    min = input.MinimumStickRaycastOriginAngle;
                    max = input.MaximumStickRaycastOriginAngle;
                    upRange = Mathf.Max(1f, rest.x - min.x);
                    downRange = Mathf.Max(1f, max.x - rest.x);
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

            // What is left of the yaw between the starting aim and the limit on its
            // own side.
            if (known) outRange = Mathf.Max(1f, side > 0f ? max.y - rest.y : rest.y - min.y);
        }

        private static void ApplyLayout(Rig rig, StickPositioner sp, Settings s)
        {
            rig.Version = _version;
            rig.Handedness = sp.Handedness;

            ReadRest(sp, out rig.RestAim, out rig.GloveSide, out rig.PitchUpRange, out rig.PitchDownRange, out rig.YawOutRange);

            // The stick's frame looks from the hand end down to the blade, with its
            // right square to that and level. A stick resting with its blade out to
            // the goalie's left therefore has its right pointing the way the goalie
            // faces, and one resting to the right has it pointing back at the net.
            rig.BlockerFaceSign = -rig.GloveSide;

            PartObjects b = rig.Blocker;
            if (b != null && b.Root != null)
            {
                Transform t = b.Root.transform;
                t.localScale = InverseScale(t.parent);
                // The board's own X runs away from the blade when it faces along the
                // stick's right and toward the blade when it faces the other way, so
                // the same sign that picks the face turns "toward the knob" into the
                // board's axes. Position and rotation are PoseBlocker's.
                rig.BlockerOffset = new Vector3(rig.BlockerFaceSign * s.Blocker.Offset.x, s.Blocker.Offset.y, s.Blocker.Offset.z);
                // A turn about the board's own face. Positive carries its top toward
                // the board's -X, which is the blade's side when the face runs along
                // the stick's right and the knob's side when it runs the other way.
                rig.BlockerTilt = Quaternion.AngleAxis(rig.BlockerFaceSign * s.BlockerTilt, Vector3.forward);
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
                // PoseGlove keeps there is what this is measured from. PoseGlove also
                // writes the position and rotation, every tick.
                rig.GloveRest = new Vector3(rig.GloveSide * s.Glove.Offset.x, s.Glove.Offset.y, s.Glove.Offset.z);
                t.localPosition = rig.GloveRest;
                g.Collider.center = Vector3.zero;
                g.Collider.size = s.Glove.Size;
                // A unit sphere is one unit across, so this is the ellipsoid that just
                // fits inside the box the puck actually hits.
                if (g.Visual != null) g.Visual.localScale = s.Glove.Size;
            }
        }

        /// <summary>
        /// The blocker is a board strapped to the hand that holds the stick: upright,
        /// and fixed to the stick, so it is on the same side of the stick whichever way
        /// the stick points.
        ///
        /// The game turns the blade target to look from the stick's focus point, near
        /// the hand, down to the blade (StickPositioner.PositionBladeTarget), and pulls
        /// the stick into that rotation with its roll held at zero (Stick.Server_ResetRoll).
        /// That transform's right is therefore the stick's own level sideways direction.
        /// The board faces along it, on the side that is the goalie's front with the
        /// stick where it starts. Aim the stick across to the other side and the focus
        /// point ends up on the far side of the blade: the stick has turned round, its
        /// right now points back at the net, and the board has gone round with it to
        /// what is now behind the stick.
        ///
        /// Upright is the world's up, not the goalie's: it is what the stick's own
        /// frame is built on, so the board and the stick stay square to each other when
        /// the goalie leans or goes down.
        ///
        /// On top of that the board leans, by GoalieBlockerTilt, about its own face:
        /// its top toward the blade's side. The offset is measured before the lean, so
        /// the board turns about its own centre and the offsets keep their meaning.
        ///
        /// <paramref name="replayStick"/> is the stick of a replay goalie. Its own
        /// rotation is the one the blade target would have had, and its shaft handle
        /// is the point the shaft target would have been pulling.
        /// </summary>
        private static void PoseBlocker(Rig rig, Stick replayStick)
        {
            PartObjects b = rig.Blocker;
            if (b == null || b.Root == null || b.Follow == null) return;

            Vector3 hand, face;
            if (replayStick != null)
            {
                hand = replayStick.ShaftHandlePosition;
                face = replayStick.transform.right;
            }
            else
            {
                hand = b.Follow.position;
                face = (b.Blade != null ? b.Blade : b.Follow).right;
            }
            face *= rig.BlockerFaceSign;
            face.y = 0f;
            // Level already unless the stick's frame has been rolled by something. A
            // face with nothing level left in it keeps the last rotation rather than
            // letting the board spin on the spot.
            if (face.sqrMagnitude > 0.01f)
                rig.BlockerRotation = Quaternion.LookRotation(face.normalized, Vector3.up);

            Transform t = b.Root.transform;
            t.rotation = rig.BlockerRotation * rig.BlockerTilt;
            t.position = hand + rig.BlockerRotation * rig.BlockerOffset;
            KeepAboveIce(t, b.Collider);
        }

        // The ice is the plane y = 0: the game itself clamps the blade target to it
        // (StickPositioner.TrySolveBladePosition).
        private const float IceClearance = 0.01f;

        /// <summary>
        /// Stops this file from posing a box into the ice. These are part of the
        /// goalie's rigidbody and are on the pads' layer, which rests on the ice, so a
        /// glove lowered through the surface would jack the goalie up off it. A box
        /// that would dip below is lifted straight up until its lowest corner clears.
        /// </summary>
        private static void KeepAboveIce(Transform t, BoxCollider box)
        {
            if (box == null) return;
            Vector3 size = box.size;
            float half = 0.5f * (Mathf.Abs(t.right.y) * size.x + Mathf.Abs(t.up.y) * size.y + Mathf.Abs(t.forward.y) * size.z);
            Vector3 p = t.position;
            float low = p.y - half;
            if (low >= IceClearance) return;
            p.y += IceClearance - low;
            t.position = p;
        }

        // The glove's sweep to either side of its configured spot never goes past this,
        // whatever GoalieGloveSwing is set to. It is what keeps the glove on its own
        // side: the stick's aim travels the best part of half a turn from one side to
        // the other, and a glove that went all that way with it would end up on the
        // blocker's side.
        private const float GloveMaxSweep = 30f;

        // Seconds the glove takes to close most of the gap to where the aim puts its
        // reach out. Short enough that the glove still feels tied to the stick.
        private const float GloveReachSmoothTime = 0.07f;

        /// <summary>
        /// The glove hangs on an arm from the goalie's centre line, at the aim pivot's
        /// height. Not on the aim pivot itself: that sits out in front of the goalie,
        /// and a glove carried round it leaves its side at once.
        ///
        /// With the stick at its starting aim the glove is at its configured spot. Aim
        /// the stick further out to the glove's own side and the glove moves straight
        /// out, GoalieGloveReachOut at the aim's limit; the starting aim is only a few
        /// degrees short of that limit, so turning an arm by them would move nothing. Aim
        /// the stick across and the arm sweeps the same way about the upright axis, by
        /// GoalieGloveSwing of the angle; the glove on the end of it does not turn, it
        /// keeps facing the way the goalie faces. Lift the stick and the glove rises straight
        /// up, lower it and the glove drops straight down: the fraction of the way the
        /// aim has gone toward its limit is the fraction of GoalieGloveReachUp or
        /// GoalieGloveReachDown the glove has moved. A distance at the limit rather
        /// than a share of the angle, because the aim has less travel below its start
        /// than above it and the glove has further to go down than up.
        /// </summary>
        private static void PoseGlove(Rig rig, in Settings s, StickPositioner sp, Stick replayStick)
        {
            PartObjects g = rig.Glove;
            if (g == null || g.Root == null || g.Anchor == null || g.Follow == null) return;

            // The game writes the pivot's rotation as Euler(pitch, yaw, 0), so these
            // come back as it wrote them. It is the smoothed aim, the one the stick is
            // being moved by, not the raw input. A replay has no aim to read, only
            // where the stick ended up.
            Vector3 aim = g.Follow.localEulerAngles;
            if (replayStick != null && AimFromStick(sp, g.Follow, replayStick, out Vector2 worked))
                aim = worked;
            float yaw = Mathf.DeltaAngle(rig.RestAim.y, aim.y);
            float pitch = Mathf.DeltaAngle(rig.RestAim.x, aim.x);

            // Sideways is two different moves. Toward the other side, across the
            // goalie, the arm turns. Further out on the glove's own side the stick has
            // only a few degrees left, and they push the glove straight out.
            float outward = yaw * rig.GloveSide;
            float sweep = 0f, reach = 0f;
            if (outward > 0f)
            {
                // Eased at both ends rather than straight: the whole reach is spent in
                // a few degrees of aim, so a straight line runs the glove out at full
                // speed and stops it dead where the aim hits its limit.
                float f = Mathf.Clamp01(outward / rig.YawOutRange);
                reach = s.GloveReachOut * f * f * (3f - 2f * f);
            }
            else sweep = Mathf.Clamp(yaw * s.GloveSwing, -GloveMaxSweep, GloveMaxSweep);
            // And followed over a moment instead of set, which takes the rest of the
            // jolt out: the aim arrives at its limit still moving and is clamped
            // there, and the glove now settles into the end of its reach instead.
            reach = Mathf.SmoothDamp(rig.GloveReach, reach, ref rig.GloveReachVelocity,
                GloveReachSmoothTime, Mathf.Infinity, Time.fixedDeltaTime);
            rig.GloveReach = reach;
            // A lower pitch is a higher stick.
            float lift = pitch < 0f
                ? s.GloveReachUp * Mathf.Clamp01(-pitch / rig.PitchUpRange)
                : -s.GloveReachDown * Mathf.Clamp01(pitch / rig.PitchDownRange);

            g.Anchor.localPosition = new Vector3(0f, g.Follow.localPosition.y, 0f);
            g.Anchor.localRotation = Quaternion.AngleAxis(sweep, Vector3.up);
            // The anchor only turns about its own upright axis, so "up" inside it is
            // still the goalie's up.
            Transform t = g.Root.transform;
            t.localPosition = rig.GloveRest + new Vector3(rig.GloveSide * reach, lift, 0f);
            // The arm's turn carries the glove sideways, and is then taken back out of
            // the glove itself: its face stays square to the way the goalie faces
            // wherever the stick has carried it, instead of angling in with the sweep.
            t.localRotation = Quaternion.AngleAxis(-sweep, Vector3.up);
            KeepAboveIce(t, g.Collider);
        }

        /// <summary>
        /// The aim (x pitch, y yaw, degrees) that would have put the blade where this
        /// stick's blade is, for a replay, which records the stick and not the aim.
        ///
        /// The game finds the blade's spot by going the positioner's full reach out
        /// from the aim pivot along the aim, and when that ray meets the ice, dropping
        /// the point straight down onto it (StickPositioner.TrySolveBladePosition). Up
        /// in the air or down on the ice, the blade is therefore reach x cos(pitch)
        /// away from the pivot over the ground, in the direction of the yaw. Both
        /// angles come back out of that. Pitch is down when the blade is below the
        /// pivot, which on the ice it always is.
        ///
        /// It is the stick that is read, and the stick trails its target and gets
        /// knocked about, so this is where the goalie's aim had effectively got to,
        /// not the input. For a glove that is the better thing to follow anyway.
        /// </summary>
        private static bool AimFromStick(StickPositioner sp, Transform pivot, Stick stick, out Vector2 aim)
        {
            aim = Vector2.zero;
            Transform frame = pivot.parent;
            if (frame == null) return false;

            // A direction, so the body's scale stays out of it and this is in metres.
            Vector3 d = frame.InverseTransformDirection(stick.BladeHandlePosition - pivot.position);
            float over = Mathf.Sqrt(d.x * d.x + d.z * d.z);
            if (over < 1e-3f && Mathf.Abs(d.y) < 1e-3f) return false;

            // Reach is the game's maximumReach plus the half metre it adds for the
            // public value.
            float reach = Mathf.Max(0.1f, sp.Reach - 0.5f);
            float pitch = Mathf.Acos(Mathf.Clamp01(over / reach)) * Mathf.Rad2Deg;
            aim = new Vector2(d.y > 0f ? -pitch : pitch, Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg);
            return true;
        }

        // ------------------------------------------------------------------ visuals

        private static readonly string[] _textureProps = { "_BaseMap", "_MainTex", "_BumpMap" };
        private static readonly string[] _colorProps = { "_BaseColor", "_Color" };

        // How solid the goalie's own glove and blocker are drawn on that goalie's own
        // screen. See MakeSeeThrough for how. They sit between the camera and the play, so the wearer sees through
        // them; everyone else sees them solid.
        private const float OwnOpacity = 0.5f;

        // One material per pad material, team and "is the wearer's own", shared by
        // every glove and blocker drawn with it. A few entries for the life of the process.
        private static readonly Dictionary<(Material, PlayerTeam, bool), Material> _materials =
            new Dictionary<(Material, PlayerTeam, bool), Material>();

        private static bool _loggedSeeThrough;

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

            // The local player's own, on this screen only. A positioner keeps its
            // player for life, so this is settled once, here.
            bool mine = player != null && player.IsLocalPlayer;

            Material mat = GetMaterial(rig.Body, padRenderer, team, mine);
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
        /// the colour set to the team's. <paramref name="seeThrough"/> is the wearer's
        /// own copy, drawn at OwnOpacity, which needs a different shader: see
        /// MakeSeeThrough.
        /// </summary>
        private static Material GetMaterial(PlayerBody body, Renderer padRenderer, PlayerTeam team, bool seeThrough)
        {
            Material source = padRenderer != null ? padRenderer.sharedMaterial : null;
            var key = (source, team, seeThrough);
            if (_materials.TryGetValue(key, out Material cached) && cached != null) return cached;

            Color color;
            try { color = PlayerUtils.GetTeamColor(team); }
            catch { color = Color.gray; }
            color.a = 1f;

            Material mat = seeThrough ? MakeSeeThrough(body, color) : null;
            // Not cached when the see-through copy could not be made: the next glove
            // built tries again rather than inheriting a solid one for good.
            bool cache = mat != null || !seeThrough;

            if (mat == null)
            {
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

                foreach (string prop in _textureProps)
                    if (mat.HasProperty(prop)) mat.SetTexture(prop, null);
                foreach (string prop in _colorProps)
                    if (mat.HasProperty(prop)) mat.SetColor(prop, color);
            }

            mat.name = "CA Goalie Glove Blocker " + team + (seeThrough ? " Own" : "");
            if (cache) _materials[key] = mat;
            return mat;
        }

        private static readonly AccessTools.FieldRef<MeshGhoster, Material> _ghostMaterialRef = TryGhostMaterialRef();

        private static AccessTools.FieldRef<MeshGhoster, Material> TryGhostMaterialRef()
        {
            try { return AccessTools.FieldRefAccess<MeshGhoster, Material>("ghostMaterial"); }
            catch { return null; }
        }

        private static readonly string[] _ghostProps = { "_GhostFade", "_NearAlpha", "_FarAlpha" };

        /// <summary>
        /// A material for the wearer's own glove and blocker, drawn at OwnOpacity.
        ///
        /// Not the pad's material with blending switched on. That was tried and drew
        /// fully solid in game. The shader's source is not available to say why, but
        /// the game does not fade players that way either: it ships a second shader
        /// just for fading them, the one a goalie sees opponents in the crease through
        /// (MeshGhoster, driven by CreaseGhostView), and swaps materials to it. That
        /// shader is what is used here, as a copy of the material the game fades with.
        ///
        /// Going by the arithmetic MeshGhoster repeats for name tags (GhostAlphaAt), its
        /// alpha runs from one down to a near and a far value, by distance from the
        /// camera, scaled by a fade strength. Both ends are set to OwnOpacity and the
        /// strength to full, so the result should be OwnOpacity at any distance.
        ///
        /// If that material cannot be reached, the fallback is Sprites/Default, a
        /// shader this mod already relies on finding: flat, with no lighting, but it
        /// does blend. Null when neither is there, and the caller draws solid.
        /// </summary>
        private static Material MakeSeeThrough(PlayerBody body, Color color)
        {
            Material ghost = FindGhostMaterial(body);
            if (ghost != null && ghost.shader != null && HasAll(ghost, _ghostProps))
            {
                var mat = new Material(ghost);
                foreach (string prop in _textureProps)
                    if (mat.HasProperty(prop)) mat.SetTexture(prop, null);
                foreach (string prop in _colorProps)
                    if (mat.HasProperty(prop)) mat.SetColor(prop, color);
                if (mat.HasProperty("_BaseOpacity")) mat.SetFloat("_BaseOpacity", 1f);
                mat.SetFloat("_NearAlpha", OwnOpacity);
                mat.SetFloat("_FarAlpha", OwnOpacity);
                mat.SetFloat("_GhostFade", 1f);
                LogSeeThrough($"your own glove and blocker are drawn at {OwnOpacity:P0} with the game's fade shader '{mat.shader.name}'");
                return mat;
            }

            Shader flat = Shader.Find("Sprites/Default");
            string why = ghost == null ? "the game's fade material was not found" : $"the game's fade shader '{(ghost.shader != null ? ghost.shader.name : "none")}' has changed";
            if (flat != null)
            {
                var mat = new Material(flat);
                color.a = OwnOpacity;
                foreach (string prop in _colorProps)
                    if (mat.HasProperty(prop)) mat.SetColor(prop, color);
                LogSeeThrough($"{why}, so your own glove and blocker are drawn flat at {OwnOpacity:P0} with '{flat.name}'");
                return mat;
            }

            LogSeeThrough($"{why} and no other shader that blends was found, so your own glove and blocker are drawn solid");
            return null;
        }

        private static bool HasAll(Material mat, string[] props)
        {
            foreach (string prop in props)
                if (!mat.HasProperty(prop)) return false;
            return true;
        }

        /// <summary>The material the game fades this body's model with, or null.</summary>
        private static Material FindGhostMaterial(PlayerBody body)
        {
            if (_ghostMaterialRef == null || body == null) return null;
            try
            {
                PlayerMesh mesh = body.PlayerMesh;
                MeshGhoster ghoster = mesh != null ? mesh.GetComponent<MeshGhoster>() : null;
                if (ghoster == null) ghoster = body.GetComponentInChildren<MeshGhoster>(true);
                return ghoster != null ? _ghostMaterialRef(ghoster) : null;
            }
            catch { return null; }
        }

        /// <summary>Once per run, on the wearer's own client: which way the see-through copy was made.</summary>
        private static void LogSeeThrough(string what)
        {
            if (_loggedSeeThrough) return;
            _loggedSeeThrough = true;
            CompetitiveAdjustments.ConfigManager.Log("Goalie glove/blocker: " + what + ".");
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

        /// <summary>
        /// Whether <paramref name="collider"/> is one of the glove or blocker colliders
        /// built here, on any goalie. For GoalieEquipmentGrunt, where a puck on either
        /// counts as a puck on a pad.
        /// </summary>
        internal static bool IsGloveOrBlocker(Collider collider)
        {
            if (collider == null || _rigs.Count == 0) return false;

            foreach (Rig rig in _rigs.Values)
            {
                if (rig.Blocker != null && rig.Blocker.Collider == collider) return true;
                if (rig.Glove != null && rig.Glove.Collider == collider) return true;
            }
            return false;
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
                    writer.WriteValueSafe(s.BlockerTilt);
                    writer.WriteValueSafe(s.GloveSwing);
                    writer.WriteValueSafe(s.GloveReachUp);
                    writer.WriteValueSafe(s.GloveReachDown);
                    writer.WriteValueSafe(s.GloveReachOut);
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
            cmm.RegisterNamedMessageHandler(AimMessageName, OnAimMessage);
        }

        public static void ClientUnregister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            try { cmm.UnregisterNamedMessageHandler(MessageName); } catch { }
            try { cmm.UnregisterNamedMessageHandler(AimMessageName); } catch { }
        }

        // ------------------------------------------------------------------ aim relay

        private static bool _warnedAimSend;
        private static bool _warnedAimReceive;

        /// <summary>
        /// Server: sends this goalie's stick aim to the clients, which the game stopped
        /// doing in build B1692. A client writes it where the game used to
        /// (StickRaycastOriginAngleInput.ServerValue), and its own vanilla
        /// StickPositioner.FixedUpdate then turns the aim pivot and places the targets
        /// exactly as it did before that build, so both move again there, on the same
        /// aim the server's solid copies follow.
        ///
        /// Only for goalies that have a glove or blocker built, when the aim has moved
        /// by the game's own threshold, capped per goalie, with a slow repeat of an
        /// unchanged aim. Unreliable: a lost one is replaced by the next.
        /// </summary>
        private static void RelayAim(Rig rig, StickPositioner sp, Player player)
        {
            if (player == null) return;
            PlayerInput input = player.PlayerInput;
            if (input == null) return;

            Vector2 aim = input.StickRaycastOriginAngleInput.ServerValue;
            float since = Time.unscaledTime - rig.AimSentAt;
            if (since < AimSendInterval) return;
            if (since < AimHeartbeatInterval && Vector2.Distance(aim, rig.AimSent) <= AimSendThreshold) return;

            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            // SendNamedMessageToAll skips a host's own client and complains when that
            // leaves nobody, see Stances.NotifyClients.
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;
            CustomMessagingManager cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            // Stamped before the send, so a send that keeps failing is retried at the
            // heartbeat's pace rather than every tick.
            rig.AimSent = aim;
            rig.AimSentAt = Time.unscaledTime;
            try
            {
                using (var writer = new FastBufferWriter(AimWireSizeBytes, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe(sp.NetworkObjectId);
                    writer.WriteValueSafe(aim.x);
                    writer.WriteValueSafe(aim.y);
                    cmm.SendNamedMessageToAll(AimMessageName, writer, NetworkDelivery.UnreliableSequenced);
                }
            }
            catch (Exception ex)
            {
                if (_warnedAimSend) return;
                _warnedAimSend = true;
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker: aim relay send failed (reported once): " + ex.Message);
            }
        }

        private static void OnAimMessage(ulong senderId, FastBufferReader reader)
        {
            if (senderId != NetworkManager.ServerClientId) return;
            // A server has the real value already and must not take one off the wire.
            if (IsServer) return;
            if (reader.Length - reader.Position != AimWireSizeBytes) return;

            try
            {
                reader.ReadValueSafe(out ulong positionerId);
                reader.ReadValueSafe(out float pitch);
                reader.ReadValueSafe(out float yaw);
                if (float.IsNaN(pitch) || float.IsInfinity(pitch) || float.IsNaN(yaw) || float.IsInfinity(yaw)) return;

                // One or two entries. A goalie whose rig is not built here yet is picked
                // up by the repeat, half a second later at most.
                foreach (var kv in _rigs)
                {
                    StickPositioner sp = kv.Value.Positioner;
                    if (sp == null || !sp.IsSpawned || sp.NetworkObjectId != positionerId) continue;

                    Player player = sp.Player;
                    PlayerInput input = player != null ? player.PlayerInput : null;
                    if (input == null || player.IsReplay) return;
                    Vector2 min = input.MinimumStickRaycastOriginAngle;
                    Vector2 max = input.MaximumStickRaycastOriginAngle;
                    input.StickRaycastOriginAngleInput.ServerValue =
                        new Vector2(Mathf.Clamp(pitch, min.x, max.x), Mathf.Clamp(yaw, min.y, max.y));
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_warnedAimReceive) return;
                _warnedAimReceive = true;
                CompetitiveAdjustments.ConfigManager.LogWarning("Goalie glove/blocker: aim relay receive failed (reported once): " + ex.Message);
            }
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
                reader.ReadValueSafe(out s.BlockerTilt);
                reader.ReadValueSafe(out s.GloveSwing);
                reader.ReadValueSafe(out s.GloveReachUp);
                reader.ReadValueSafe(out s.GloveReachDown);
                reader.ReadValueSafe(out s.GloveReachOut);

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
