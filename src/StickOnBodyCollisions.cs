using HarmonyLib;
using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src {
    public class StickOnBodyCollisions {
        private const float STICK_FORCE_SOUND_THRESHOLD = 17.5f;
        public const int STICK_LAYER = 6;

        // Set when a stick has spawned, taken by the next stick tick, which then runs
        // RefreshStickBodyIgnores once.  That pass is the safety net for spawn-order races
        // (a body or role that was not registered yet when the spawn / role-change hooks
        // fired), for pairs Unity drops when a collider is disabled and enabled again, and
        // for colliders another mod puts on a stick in its own spawn hook.  It is every
        // stick against its own body and every goalie stick against every other body, and
        // it used to run from the spawn hook itself: once per stick, so twelve times over
        // in the one frame a faceoff respawns twelve players.  Once for the whole frame
        // does the same job, and still before the next physics step.
        //
        // It does not reach a collider a stick gets later than that, which is what Curved
        // Stick's blade slices are.  Those are the business of the watch further down.
        private static bool _refreshAfterSpawn;

        // Used when the configured stuck distances are missing or not a positive number.
        private const float DEFAULT_STUCK_DISTANCE = 2.675f;
        private const float DEFAULT_UNSTUCK_DISTANCE = 2.52f;

        // With StickUnstuckNeedsContact: this much further than the stuck distance, a
        // stick counts as stuck with nothing seen touching it.  The lag of a stick
        // carried at 15 m/s plus one full-speed swing, less the 0.05 m the stuck
        // distance already has over the stick's range (see StickUnstuckRange).
        private const float NO_CONTACT_EXTRA_DISTANCE = 0.95f;

        // How much further from its player than its target a stick may be and still
        // count as being where it is held, for coming back on.
        private const float HELD_OUT_TOLERANCE = 0.1f;

        // StickBladeUnstuck, where the config has no positive number.
        private const float DEFAULT_BLADE_STUCK_DISTANCE = 1f;
        private const float DEFAULT_BLADE_UNSTUCK_DISTANCE = 0.5f;

        // Property rather than `static readonly` so flipping the master flag
        // (EnableCompAdjust) or the per-feature flag (StickBodyCollision) at
        // runtime takes effect on the next patched call.  A field initializer
        // would freeze the value at class-init time, before the user has had
        // a chance to load their config edits.
        private static bool _disablePatch =>
            CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyCollision != true;

        // Stick unstuck has its own flag (StickUnstuck) and does not depend on
        // StickBodyCollision.  A property for the same reason as _disablePatch.
        private static bool _disableUnstuck =>
            CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickUnstuck != true;

        private static readonly LockDictionary<Rigidbody, LayerMask> _currentlyIgnoredStickCollisions = [];

        // Checked before the message is built, so nothing is formatted while it is off.
        private static bool DebugLogs =>
            CompetitiveAdjustments.ConfigManager.Config?.Dashfall?.EnableDebugLogs == true;

        // ---- DisableGoalieStickBodyCollision -------------------------------------------
        //
        // StickBodyCollision opens the stick layer against the body layers for everybody, so
        // "goalie stick only" cannot be done with a layer rule.  It is done per collider pair
        // instead: every collider of a goalie's stick is told to ignore every collider of every
        // OTHER player's body.  The pairs we set are remembered so they can be undone (role
        // change, config flipped off) without touching pairs that other features set on purpose.

        private sealed class GoalieIgnoreState {
            public readonly List<Collider> Bodies = new List<Collider>();
            public int StickColliderCount;
        }

        private static readonly Dictionary<Stick, GoalieIgnoreState> _goalieIgnoredBodies = new Dictionary<Stick, GoalieIgnoreState>();

        private static bool GoalieStickIgnoreEnabled {
            get {
                var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;
                return cfg != null && cfg.StickBodyCollision && cfg.DisableGoalieStickBodyCollision;
            }
        }

        /// <summary>
        /// Brings the goalie-stick ignore pairs in line with the current config, roles and
        /// spawned players.  Cheap when the feature is off and nothing was ever ignored.
        /// Safe to call from any hook, as often as needed.
        /// </summary>
        public static void RefreshGoalieStickBodyCollisions() {
            try {
                bool enabled = GoalieStickIgnoreEnabled;
                if (!enabled && _goalieIgnoredBodies.Count == 0)
                    return;

                // Forget sticks that were destroyed without going through the despawn hook.
                List<Stick> dead = null;
                foreach (var key in _goalieIgnoredBodies.Keys) {
                    if (key == null)
                        (dead ??= new List<Stick>()).Add(key);
                }
                if (dead != null) {
                    foreach (var key in dead)
                        _goalieIgnoredBodies.Remove(key);
                }

                foreach (Player player in GameAccess.GetSpawnedPlayers()) {
                    if (player == null || player.PlayerBody == null)
                        continue;

                    Stick stick = player.PlayerBody.Stick;
                    if (stick == null)
                        continue;

                    if (enabled && player.Role == PlayerRole.Goalie)
                        IgnoreOtherPlayersBodies(stick);
                    else
                        RestoreStickBodyCollisions(stick);
                }
            }
            catch (Exception ex) {
                CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(RefreshGoalieStickBodyCollisions)}.\n{ex}");
            }
        }

        /// <summary>Event listener: a player's team / role / phase changed.</summary>
        public static void OnPlayerGameStateChanged(PlayerGameStateChanged msg) {
            Player p = msg.Player;
            if (p?.PlayerBody == null) return;

            // only the player whose team or role changed
            if (p.PlayerBody.Stick != null) {
                if (GoalieStickIgnoreEnabled && p.Role == PlayerRole.Goalie)
                    IgnoreOtherPlayersBodies(p.PlayerBody.Stick);
                else
                    RestoreStickBodyCollisions(p.PlayerBody.Stick);
            }
        }

        private static void IgnoreOtherPlayersBodies(Stick stick) {
            if (!_goalieIgnoredBodies.TryGetValue(stick, out var state)) {
                state = new GoalieIgnoreState();
                _goalieIgnoredBodies[stick] = state;
            }

            Collider[] stickCols = stick.GetComponentsInChildren<Collider>(true);
            state.StickColliderCount = stickCols.Length;
            state.Bodies.RemoveAll(c => c == null);

            PlayerBody ownBody = stick.PlayerBody;

            foreach (Player other in GameAccess.GetSpawnedPlayers()) {
                if (other == null)
                    continue;

                PlayerBody otherBody = other.PlayerBody;
                if (otherBody == null || otherBody == ownBody)
                    continue;

                // Every pass re-applies every pair rather than skipping the ones already
                // recorded: Unity drops a pair when either collider is disabled and enabled
                // again, and ignoring a pair twice is harmless.  The list is only what
                // RestoreStickBodyCollisions has to undo.
                foreach (Collider bodyCol in StickPatch.CollectBodyColliders(otherBody)) {
                    if (bodyCol == null)
                        continue;

                    bool applied = false;
                    foreach (Collider stickCol in stickCols)
                        applied |= StickPatch.SetIgnore(stickCol, bodyCol, true);

                    if (applied && !state.Bodies.Contains(bodyCol))
                        state.Bodies.Add(bodyCol);
                }
            }
        }

        private static void RestoreStickBodyCollisions(Stick stick) {
            if (!_goalieIgnoredBodies.TryGetValue(stick, out var state))
                return;

            Collider[] stickCols = stick.GetComponentsInChildren<Collider>(true);
            foreach (Collider bodyCol in state.Bodies) {
                if (bodyCol == null)
                    continue;
                foreach (Collider stickCol in stickCols)
                    StickPatch.SetIgnore(stickCol, bodyCol, false);
            }

            _goalieIgnoredBodies.Remove(stick);
        }

        // ---- StickPadCollision ---------------------------------------------------------
        //
        // StickBodyCollision is a layer rule: the stick layer is opened against layer 8, or
        // against layer 9 instead when ThinSkaterBodies is on.  A goalie's leg pads are on
        // one of those two, so the same config hit the pads or passed through them
        // depending on a setting that is about skaters.
        //
        // The pads are therefore told directly, with a layer override on each pad collider:
        // the stick layer included (collides whatever the layer rule says) or excluded
        // (never collides).  Each collider's own vanilla override is remembered and put back
        // when StickBodyCollision goes off, so nothing of this is left on a vanilla server.
        //
        // The override priority is left alone on purpose: raised, the pad's override would
        // be the only one consulted, and a stick in the stuck state (excludeLayers =
        // everything, see Stick_FixedUpdate_Patch) is meant to pass through pads too.
        // Pairs ignored one by one (a stick and its own body, the goalie-stick rule) are a
        // separate mechanism and stay ignored.
        //
        // NOT verified in game when this was written.  If sticks still pass through the
        // pads with StickPadCollision on, turn on Dashfall.EnableDebugLogs: the [StickPad]
        // line gives the pad's layer and whether the layer rule has it open.

        private struct PadVanilla {
            public bool Included, Excluded;
        }

        private const int STICK_BIT = 1 << STICK_LAYER;

        private static readonly Dictionary<Collider, PadVanilla> _padVanilla = new Dictionary<Collider, PadVanilla>();

        /// <summary>
        /// Brings one body's leg pad colliders in line with StickBodyCollision and
        /// StickPadCollision.  Writes a collider only when its masks have to change.
        /// </summary>
        public static void ApplyStickPadRule(PlayerBody body) {
            try {
                var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;
                bool active = cfg != null && cfg.StickBodyCollision;
                if (!active && _padVanilla.Count == 0)
                    return;
                if (body == null || body.PlayerMesh == null)
                    return;

                bool collide = active && cfg.StickPadCollision;

                // Skaters carry the same two pad objects switched off.  They get the rule
                // too, which costs nothing and means there is no role change to follow.
                foreach (PlayerLegPad pad in body.PlayerMesh.GetComponentsInChildren<PlayerLegPad>(true)) {
                    if (pad == null)
                        continue;

                    foreach (Collider c in pad.GetComponentsInChildren<Collider>(true)) {
                        if (c == null || c.isTrigger)
                            continue;

                        int include = c.includeLayers.value, exclude = c.excludeLayers.value;
                        int wantInclude, wantExclude;

                        if (!active) {
                            if (!_padVanilla.TryGetValue(c, out PadVanilla vanilla))
                                continue;
                            _padVanilla.Remove(c);
                            wantInclude = vanilla.Included ? include | STICK_BIT : include & ~STICK_BIT;
                            wantExclude = vanilla.Excluded ? exclude | STICK_BIT : exclude & ~STICK_BIT;
                        }
                        else {
                            if (!_padVanilla.ContainsKey(c)) {
                                _padVanilla[c] = new PadVanilla {
                                    Included = (include & STICK_BIT) != 0,
                                    Excluded = (exclude & STICK_BIT) != 0,
                                };

                                // The one place the pad's layer shows up, for the day this
                                // stops matching what is seen on the ice.
                                if (DebugLogs) {
                                    int layer = c.gameObject.layer;
                                    CompetitiveAdjustments.ConfigManager.Log(
                                        $"[StickPad] {body.name}: pad collider '{c.name}' on layer {layer} ({LayerMask.LayerToName(layer)}), " +
                                        $"which the stick layer rule leaves {(Physics.GetIgnoreLayerCollision(STICK_LAYER, layer) ? "closed" : "open")}. " +
                                        $"StickPadCollision sets it to {(collide ? "collide" : "pass through")}.");
                                }
                            }
                            wantInclude = collide ? include | STICK_BIT : include & ~STICK_BIT;
                            wantExclude = collide ? exclude & ~STICK_BIT : exclude | STICK_BIT;
                        }

                        if (include != wantInclude) c.includeLayers = wantInclude;
                        if (exclude != wantExclude) c.excludeLayers = wantExclude;
                    }
                }
            }
            catch (Exception ex) {
                CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(ApplyStickPadRule)}.\n{ex}");
            }
        }

        /// <summary>The same for every body on the ice: config edits, and the plugin going off.</summary>
        public static void RefreshStickPadRule() {
            foreach (Player player in GameAccess.GetSpawnedPlayers()) {
                if (player != null)
                    ApplyStickPadRule(player.PlayerBody);
            }
        }

        /// <summary>
        /// Puts every pad that was written back to its vanilla override, whatever the config
        /// says.  For the plugin being disabled, when the layer rule goes back to vanilla too.
        /// </summary>
        public static void RestoreStickPadRule() {
            foreach (KeyValuePair<Collider, PadVanilla> entry in _padVanilla) {
                Collider c = entry.Key;
                if (c == null)
                    continue;

                int include = c.includeLayers.value, exclude = c.excludeLayers.value;
                int wantInclude = entry.Value.Included ? include | STICK_BIT : include & ~STICK_BIT;
                int wantExclude = entry.Value.Excluded ? exclude | STICK_BIT : exclude & ~STICK_BIT;
                if (include != wantInclude) c.includeLayers = wantInclude;
                if (exclude != wantExclude) c.excludeLayers = wantExclude;
            }
            _padVanilla.Clear();
        }

        private static void ForgetPads(PlayerBody body) {
            if (_padVanilla.Count == 0 || body == null || body.PlayerMesh == null)
                return;

            foreach (PlayerLegPad pad in body.PlayerMesh.GetComponentsInChildren<PlayerLegPad>(true)) {
                if (pad == null)
                    continue;
                foreach (Collider c in pad.GetComponentsInChildren<Collider>(true))
                    _padVanilla.Remove(c);
            }
        }

        // ---- a stick whose colliders change after it spawned ---------------------------
        //
        // Every pair above is set collider by collider, when a stick or a body spawns.  A
        // stick does not keep the colliders it spawned with.  Curved Stick curves a blade
        // about 150 ms after its stick spawned, and again each time the player changes
        // the curve: the game's blade collider is given another mesh, and one collider is
        // added for each further slice of the blade.  Unity builds a collider again when
        // its mesh changes, and a collider built again has lost every pair it was in.  An
        // added one never had any.
        //
        // From then on such a blade met its own player's body wherever the layers let a
        // stick meet a body.  With StickPadCollision on that is a goalie's own leg pads,
        // which is where it showed: a goalie's blade rests right against them.  It also
        // met the other players in spite of DisableGoalieStickBodyCollision.
        //
        // So while StickBodyCollision is on, every stick is looked at right before each
        // physics step.  That is after anything that could have changed it, and before
        // the change is simulated for the first time, so no step ever runs without the
        // pairs:
        //   - each step, whether one of its colliders is gone or has another mesh.  One
        //     read per mesh collider and nothing allocated.
        //   - once a second, whether its hierarchy holds other colliders than it did, and
        //     every pair with its own body once more, for anything else that drops one.
        //     A pair that is still ignored costs a lookup, see StickPatch.SetIgnore.
        // A stick that changed has its colliders read again and its pairs set again, the
        // goalie rule included.

        private const float WATCH_PASS_INTERVAL = 1f;
        private const float WATCH_BODY_READ_INTERVAL = 10f;

        // Sticks that spawned in one frame have their once-a-second pass spread over this
        // many moments of the second, so they do not all land on the same step.
        private const int WATCH_PHASES = 16;

        private sealed class WatchedStick {
            // The stick's colliders as of the last read of its hierarchy, null until the
            // first one.  MeshColliders and Meshes run alongside: the same collider when
            // it is a mesh collider, and the mesh it had at that read.
            public Collider[] Colliders;
            public MeshCollider[] MeshColliders;
            public Mesh[] Meshes;

            // The body the pairs are with, and its colliders as of the last read of it.
            public PlayerBody Body;
            public Collider[] BodyColliders;
            public float NextBodyReadAt;

            public float NextPassAt;
        }

        private static readonly Dictionary<Stick, WatchedStick> _watchedSticks = new Dictionary<Stick, WatchedStick>();
        private static readonly List<Collider> _collidersNow = new List<Collider>();
        private static readonly List<Stick> _goneSticks = new List<Stick>();
        private static bool _watching;
        private static int _watchPhase;
        private static float _watchedAtTick = -1f;
        private static bool _loggedColliderChange;
        private static bool _loggedWatchError;

        /// <summary>
        /// Has a stick looked at before each physics step from now on.  For a stick that
        /// has just spawned, and for the ones already on the ice when StickBodyCollision
        /// comes on.  Its pairs are expected to be set by the caller; the first look only
        /// notes what the stick is made of.
        /// </summary>
        private static void WatchStick(Stick stick) {
            if (stick == null || _disablePatch || _watchedSticks.ContainsKey(stick))
                return;

            _watchedSticks[stick] = new WatchedStick();

            if (!_watching) {
                // No call after the step is wanted, only the one before it.
                PhysicsStepHook.Add(BeforePhysicsStep, null);
                _watching = true;
            }
        }

        /// <summary>
        /// For the plugin being disabled: takes the call before the physics step out again
        /// and forgets the sticks.
        /// </summary>
        internal static void StopWatchingSticks() {
            if (_watching) {
                PhysicsStepHook.Remove(BeforePhysicsStep, null);
                _watching = false;
            }
            _watchedSticks.Clear();
        }

        private static void BeforePhysicsStep(float step) {
            if (_watchedSticks.Count == 0)
                return;

            // Switched off: sticks pass through bodies and no pair matters.  The sticks are
            // taken up again by the refresh that follows the switch coming back on.
            if (_disablePatch) {
                _watchedSticks.Clear();
                return;
            }

            float now = Time.time;
            foreach (KeyValuePair<Stick, WatchedStick> entry in _watchedSticks) {
                Stick stick = entry.Key;

                // Unity null: destroyed without going through the despawn hook.
                if (stick == null) {
                    _goneSticks.Add(stick);
                    continue;
                }

                // One try per stick: this is called from the engine's loop, next to other
                // listeners, and nothing may be thrown into that.  A stick that fails
                // must not cost the ones after it their look either.
                try { LookAtStick(stick, entry.Value, now); }
                catch (Exception ex) {
                    _collidersNow.Clear();
                    if (!_loggedWatchError) {
                        _loggedWatchError = true;
                        CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(LookAtStick)} (reported once).\n{ex}");
                    }
                }
            }

            if (_goneSticks.Count != 0) {
                foreach (Stick gone in _goneSticks)
                    _watchedSticks.Remove(gone);
                _goneSticks.Clear();
            }
        }

        private static void LookAtStick(Stick stick, WatchedStick watched, float now) {
            // Between bodies: nothing to have pairs with.
            PlayerBody body = stick.PlayerBody;
            if (body == null)
                return;

            Collider[] colliders = watched.Colliders;
            if (colliders == null) {
                // First look.  The spawn hooks, and the pass a stick spawn asks for, have
                // set this stick's pairs for what it is made of now.  That is only noted.
                ReadStickColliders(stick, watched);
                ReadBodyColliders(body, watched, now);
                watched.NextPassAt = now + WATCH_PASS_INTERVAL * (1f + (_watchPhase++ % WATCH_PHASES) / (float)WATCH_PHASES);
                return;
            }

            bool changed = false;
            for (int i = 0; i < colliders.Length; i++) {
                // Unity null: destroyed.
                if (colliders[i] == null) {
                    changed = true;
                    break;
                }

                // Compared as references: the mesh a collider had is kept in Meshes, so
                // the same mesh always comes back as the same object.
                MeshCollider meshCollider = watched.MeshColliders[i];
                if ((object)meshCollider != null && !ReferenceEquals(meshCollider.sharedMesh, watched.Meshes[i])) {
                    changed = true;
                    break;
                }
            }

            bool pass = now >= watched.NextPassAt;
            if (!changed && pass) {
                stick.GetComponentsInChildren(true, _collidersNow);
                changed = !SameColliders(_collidersNow, colliders);
                _collidersNow.Clear();
            }

            bool otherBody = !ReferenceEquals(body, watched.Body);
            if (!changed && !pass && !otherBody)
                return;

            if (changed)
                ReadStickColliders(stick, watched);
            if (changed || otherBody || now >= watched.NextBodyReadAt)
                ReadBodyColliders(body, watched, now);

            watched.NextPassAt = now + WATCH_PASS_INTERVAL;
            IgnoreOwnBody(watched);

            if (!changed)
                return;

            // The goalie rule is per collider too.  A replay player's stick never had it
            // (see the stick spawn hook).
            Player player = stick.Player;
            bool goalieRule = GoalieStickIgnoreEnabled && player != null && !player.IsReplay && player.Role == PlayerRole.Goalie;
            if (goalieRule)
                IgnoreOtherPlayersBodies(stick);

            // Once per run whatever the log settings, so a server log shows that this is
            // what was going on.  Each further one only with the debug logs on.
            if (!_loggedColliderChange) {
                _loggedColliderChange = true;
                CompetitiveAdjustments.ConfigManager.Log(
                    $"[StickBodyIgnore] A stick's colliders changed after it spawned ({colliders.Length} before, {watched.Colliders.Length} now), " +
                    "as they do when Curved Stick curves a blade. Its pairs with its own player's body were set again, " +
                    "which is done for every such stick from here on (reported once).");
            }
            else if (DebugLogs) {
                CompetitiveAdjustments.ConfigManager.Log(
                    $"[StickBodyIgnore] {(player != null ? player.Username.ToString() : "?")}: stick colliders changed after spawn " +
                    $"({colliders.Length} before, {watched.Colliders.Length} now). Pairs with the own body set again{(goalieRule ? ", and the goalie rule" : "")}.");
            }
        }

        private static bool SameColliders(List<Collider> now, Collider[] then) {
            if (now.Count != then.Length)
                return false;

            for (int i = 0; i < then.Length; i++) {
                if (!ReferenceEquals(now[i], then[i]))
                    return false;
            }
            return true;
        }

        private static void ReadStickColliders(Stick stick, WatchedStick watched) {
            Collider[] colliders = stick.GetComponentsInChildren<Collider>(true);
            var meshColliders = new MeshCollider[colliders.Length];
            var meshes = new Mesh[colliders.Length];

            for (int i = 0; i < colliders.Length; i++) {
                if (colliders[i] is MeshCollider meshCollider) {
                    meshColliders[i] = meshCollider;
                    meshes[i] = meshCollider.sharedMesh;
                }
            }

            watched.Colliders = colliders;
            watched.MeshColliders = meshColliders;
            watched.Meshes = meshes;
        }

        private static void ReadBodyColliders(PlayerBody body, WatchedStick watched, float now) {
            HashSet<Collider> found = StickPatch.CollectBodyColliders(body);
            var colliders = new Collider[found.Count];
            found.CopyTo(colliders);

            watched.Body = body;
            watched.BodyColliders = colliders;
            watched.NextBodyReadAt = now + WATCH_BODY_READ_INTERVAL;
        }

        /// <summary>
        /// What StickPatch.UnapplySelfStickOnBodyCollisions does, from the colliders the
        /// watch already holds, so the once-a-second pass allocates nothing.
        /// </summary>
        private static void IgnoreOwnBody(WatchedStick watched) {
            Collider[] stickColliders = watched.Colliders, bodyColliders = watched.BodyColliders;

            for (int i = 0; i < stickColliders.Length; i++) {
                // A mesh collider with no mesh has no shape to ignore anything with.
                if ((object)watched.MeshColliders[i] != null && watched.Meshes[i] == null)
                    continue;

                Collider stickCollider = stickColliders[i];
                for (int j = 0; j < bodyColliders.Length; j++)
                    StickPatch.SetIgnore(stickCollider, bodyColliders[j], true);
            }
        }

        /// <summary>
        /// Single entry point for every hook: re-arms each stick's ignore of its OWN body
        /// (StickBodyCollision), applies / undoes the goalie-stick rule
        /// (DisableGoalieStickBodyCollision) and the leg pad rule (StickPadCollision).
        /// Cheap, idempotent, safe to call often.
        /// </summary>
        public static void RefreshStickBodyIgnores() {
            RefreshStickPadRule();

            try {
                if (CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyCollision == true) {
                    foreach (Player player in GameAccess.GetSpawnedPlayers()) {
                        if (player == null || player.PlayerBody == null)
                            continue;
                        StickPatch.UnapplySelfStickOnBodyCollisions(player.PlayerBody.Stick);

                        // A stick that was on the ice before this was switched on.
                        WatchStick(player.PlayerBody.Stick);
                    }

                    // A body gaining colliders is one reason this is called (the goalie
                    // glove and blocker): each watched stick reads its body again at its
                    // next pass.
                    foreach (WatchedStick watched in _watchedSticks.Values)
                        watched.NextBodyReadAt = 0f;
                }
            }
            catch (Exception ex) {
                CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(RefreshStickBodyIgnores)}.\n{ex}");
            }

            RefreshGoalieStickBodyCollisions();
        }

        public static void IgnoreBody(Stick stick, PlayerBody playerBody) {
            if (!_goalieIgnoredBodies.TryGetValue(stick, out var state)) {
                state = new GoalieIgnoreState();
                _goalieIgnoredBodies[stick] = state;
            }

            Collider[] stickCols = stick.GetComponentsInChildren<Collider>(true);
            state.StickColliderCount = stickCols.Length;
            state.Bodies.RemoveAll(c => c == null);

            // Every pass re-applies every pair rather than skipping the ones already
            // recorded: Unity drops a pair when either collider is disabled and enabled
            // again, and ignoring a pair twice is harmless.  The list is only what
            // RestoreStickBodyCollisions has to undo.
            foreach (Collider bodyCol in StickPatch.CollectBodyColliders(playerBody)) {
                if (bodyCol == null)
                    continue;

                bool applied = false;
                foreach (Collider stickCol in stickCols)
                    applied |= StickPatch.SetIgnore(stickCol, bodyCol, true);

                if (applied && !state.Bodies.Contains(bodyCol))
                    state.Bodies.Add(bodyCol);
            }
        }

        [HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
        public class Stick_OnNetworkPostSpawn_BodyIgnore_Patch {
            [HarmonyPostfix]
            public static void Postfix(Stick __instance) {
                // Every pair this one stick is part of, here and now, as the full pass used
                // to do from this hook.  Bodies that spawn after it are handled by the body
                // hook below, and the pads belong to bodies, so a stick spawning changes
                // nothing about them.
                try {
                    if (__instance != null) {
                        // Its own body.  StickPatch's postfix has done this already, but
                        // another mod's postfix may have run in between and put colliders
                        // on the stick.  Pairs already ignored cost one cheap check each.
                        StickPatch.UnapplySelfStickOnBodyCollisions(__instance);

                        // The goalie rule: a goalie's new stick against every body on the
                        // ice.  Not a replay player's stick: the full pass never gave
                        // those the rule either (GetSpawnedPlayers leaves them out).
                        if (GoalieStickIgnoreEnabled) {
                            Player player = __instance.Player;
                            if (player != null && !player.IsReplay && player.Role == PlayerRole.Goalie)
                                IgnoreOtherPlayersBodies(__instance);
                        }

                        // And from here on, the colliders it gets or loses after this.
                        WatchStick(__instance);
                    }
                }
                catch (Exception ex) {
                    CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(Stick_OnNetworkPostSpawn_BodyIgnore_Patch)}.\n{ex}");
                }

                // Everything else, for every player: once, from the next stick tick.
                _refreshAfterSpawn = true;
            }
        }

        [HarmonyPatch(typeof(PlayerBodyV2), "OnNetworkPostSpawn")]
        public class PlayerBodyV2_OnNetworkPostSpawn_BodyIgnore_Patch {
            [HarmonyPostfix]
            public static void Postfix(PlayerBodyV2 __instance) {
                // this body's pads first, then own stick vs own body, then every goalie
                // stick vs this one new body
                ApplyStickPadRule(__instance);
                StickPatch.UnapplySelfStickOnBodyCollisions(__instance.Stick);
                if (GoalieStickIgnoreEnabled) {
                    foreach (Player player in GameAccess.GetSpawnedPlayers()) {
                        if (player == null || player.PlayerBody == null || player.Role != PlayerRole.Goalie)
                            continue;

                        // A goalie between sticks, which is every goalie at a faceoff while
                        // bodies respawn ahead of their sticks. IgnoreBody keys a dictionary
                        // on the stick, and a null key throws out of this postfix. The stick's
                        // own spawn hook applies the rule for it once it exists.
                        Stick goalieStick = player.Stick;
                        if (goalieStick == null) continue;

                        IgnoreBody(goalieStick, __instance);
                    }
                }
            }
        }

        [HarmonyPatch(typeof(PlayerBody), nameof(PlayerBody.OnNetworkDespawn))]
        public class PlayerBody_OnNetworkDespawn_PadRule_Patch {
            [HarmonyPrefix]
            public static void Prefix(PlayerBody __instance) {
                try { ForgetPads(__instance); }
                catch { }
            }
        }

        [HarmonyPatch(typeof(PlayerBodyV2), "Server_OnImpactReported")]
        public class PlayerBodyV2_Server_OnCollisionDeferred_Patch {
            [HarmonyPrefix]
            public static bool Prefix(GameObject gameObject, float force) {
                if (_disablePatch)
                    return true;

                if (gameObject.layer == STICK_LAYER && force < STICK_FORCE_SOUND_THRESHOLD)
                    return false;

                return true;
            }
        }

        [HarmonyPatch(typeof(Stick), "FixedUpdate")]
        public class Stick_FixedUpdate_Patch {
            [HarmonyPrefix]
            public static void Postfix(Stick __instance) {
                // The pass a stick spawn asked for (see _refreshAfterSpawn).  The first
                // stick to tick after the spawn runs it, for all of them, ahead of this
                // tick's physics step.  Cleared first, so a pass that fails is not tried
                // again on every tick; the methods it calls catch and log their own errors.
                if (_refreshAfterSpawn) {
                    _refreshAfterSpawn = false;
                    try { RefreshStickBodyIgnores(); }
                    catch (Exception ex) {
                        CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(RefreshStickBodyIgnores)} after a stick spawn.\n{ex}");
                    }
                }

                // The call before the physics step could not be put in, which the hook has
                // logged.  The same look at the watched sticks, from the first stick to
                // tick: still ahead of this tick's step while the engine steps physics.
                if (_watching && !PhysicsStepHook.Hooked && _watchedAtTick != Time.fixedTime) {
                    _watchedAtTick = Time.fixedTime;
                    BeforePhysicsStep(Time.fixedDeltaTime);
                }

                Rigidbody stickBody = __instance.Rigidbody;

                if (_disableUnstuck) {
                    // Switched off while this stick was in the stuck state. It was left
                    // excluding every layer, the puck included, until it despawned.
                    if (_currentlyIgnoredStickCollisions.Count > 0 && stickBody != null
                        && _currentlyIgnoredStickCollisions.TryGetValue(stickBody, out LayerMask saved)) {
                        stickBody.excludeLayers = saved;
                        _currentlyIgnoredStickCollisions.Remove(stickBody);
                    }
                    // The same for a shaft that was switched off on its own.
                    if (StickShaftUnstuck.Any)
                        StickShaftUnstuck.Restore(__instance);
                    return;
                }

                if (!__instance.Player)
                    return;

                // Checked here rather than left to the catch below, which logs an error
                // with a stack trace, on every tick, for as long as either is missing.
                PlayerBody ownBody = __instance.PlayerBody;
                if (stickBody == null || ownBody == null || ownBody.Rigidbody == null)
                    return;

                var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;

                // On the server, where sticks are simulated: how far from the body this
                // kind of stick is in normal play (null until it could be worked out),
                // and the shaft's own check, which switches off the shaft alone and has
                // nothing to do with the state of the whole stick below.
                // Also there only: what has been touching the stick (null elsewhere).
                StickUnstuckRange.Range range = null;
                StickUnstuckContact.Held held = null;
                if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) {
                    range = StickUnstuckRange.For(__instance, ownBody);
                    held = StickUnstuckContact.Advance(__instance);
                    StickShaftUnstuck.Tick(__instance, ownBody, cfg, range, held);
                }

                try {
                    float stickToBodyDistance = Vector3.Distance(__instance.Rigidbody.transform.position, __instance.PlayerBody.Rigidbody.transform.position);

                    // Read every tick so a live config edit applies at once. Written this
                    // way round so a NaN counts as not set too. A distance that is not
                    // set is the one worked out from the stick, and the built-in one
                    // where there is none (a client, or before the first stick could be
                    // measured).
                    //
                    // With StickUnstuckNeedsContact the stick also has to be held by
                    // something to count as stuck (see StickUnstuckContact), so the
                    // worked-out distances sit just outside the stick's range.
                    bool needContact = held != null && cfg != null && cfg.StickUnstuckNeedsContact;
                    float stuckDistance = cfg != null ? cfg.StickStuckDistance : DEFAULT_STUCK_DISTANCE;
                    if (!(stuckDistance > 0f))
                        stuckDistance = range == null ? DEFAULT_STUCK_DISTANCE : needContact ? range.BladeStuckHeld : range.BladeStuck;
                    float unstuckDistance = cfg != null ? cfg.StickUnstuckDistance : DEFAULT_UNSTUCK_DISTANCE;
                    if (!(unstuckDistance > 0f))
                        unstuckDistance = range == null ? DEFAULT_UNSTUCK_DISTANCE : needContact ? range.BladeUnstuckHeld : range.BladeUnstuck;
                    if (unstuckDistance > stuckDistance) unstuckDistance = stuckDistance;

                    // The second measure (StickBladeUnstuck): how much further from its
                    // player's body the blade handle is than the point the game is
                    // pulling it to.  Distance to the body only says a stick is caught
                    // once it is further out than a stick ever is, so a blade taken from
                    // close in had a long way to go.
                    //
                    // The first version took the plain distance between the two points.
                    // That cannot tell a caught blade from one pressed against something:
                    // in both the stick is kept from its target by a contact.  In game it
                    // let a stick go that was 0.88 m from its body, leaning on something
                    // with the aim 1.25 m past it.  A stick pressed outward or sideways
                    // is not further from its player than it is being pulled to, and one
                    // that is being carried off is.  That difference is all this counts.
                    // A stick hooked round something and pulled in still counts: that is
                    // the same thing as a stick left behind a post.
                    //
                    // Only for a stick something is holding: a blade trailing a fast
                    // player is further out than its target too.
                    //
                    // On the server the blade handle is also held against its target
                    // for coming back on, whichever measure let the stick go.  Inside
                    // StickUnstuckDistance alone was not enough: a stick let go at
                    // 2.70 m was back inside 2.65 m one tick later, still at whatever
                    // had caught it, and was caught again (four times in 0.7 s, seen in
                    // game).  Its collisions now stay off until the blade handle is
                    // also within StickBladeUnstuckDistance of where the game is
                    // holding it, which is where it goes once nothing stops it.
                    bool haveTarget = false, bladeRule = false;
                    float bladeOffTarget = 0f, bladeHeldOut = 0f, bladeStuckDistance = 0f, bladeUnstuckDistance = 0f;
                    if (held != null) {
                        StickPositioner positioner = __instance.StickPositioner;
                        if (positioner != null) {
                            haveTarget = true;
                            Vector3 bladeHandle = __instance.BladeHandlePosition;
                            Vector3 bladeTarget = positioner.BladeTargetPosition;
                            bladeOffTarget = Vector3.Distance(bladeHandle, bladeTarget);
                            bladeUnstuckDistance = cfg != null ? cfg.StickBladeUnstuckDistance : DEFAULT_BLADE_UNSTUCK_DISTANCE;
                            if (!(bladeUnstuckDistance > 0f)) bladeUnstuckDistance = DEFAULT_BLADE_UNSTUCK_DISTANCE;

                            Vector3 bodyPosition = ownBody.Rigidbody.transform.position;
                            bladeHeldOut = Vector3.Distance(bladeHandle, bodyPosition) - Vector3.Distance(bladeTarget, bodyPosition);

                            if (needContact && cfg.StickBladeUnstuck) {
                                bladeRule = true;
                                bladeStuckDistance = cfg.StickBladeStuckDistance;
                                if (!(bladeStuckDistance > 0f)) bladeStuckDistance = DEFAULT_BLADE_STUCK_DISTANCE;
                            }
                        }
                    }

                    if (_currentlyIgnoredStickCollisions.TryGetValue(__instance.Rigidbody, out LayerMask layerMask)) {
                        // With the target known, a stick that is back at it and no
                        // further from its player than it is being held is back on
                        // whatever StickUnstuckDistance says: held at full reach it is
                        // 2.64 m out, and an unstuck distance under that would otherwise
                        // keep it off until it is pulled in.
                        bool back = haveTarget
                            ? bladeOffTarget < bladeUnstuckDistance
                              && (stickToBodyDistance < unstuckDistance || bladeHeldOut < HELD_OUT_TOLERANCE)
                            : stickToBodyDistance < unstuckDistance;

                        // And clear of whatever caught it.  Held back for that for
                        // MaxInsideWait at most.
                        bool waitedOut = false;
                        if (back && held != null) {
                            if (StickUnstuckContact.StillInside(__instance, false)) {
                                waitedOut = ++held.InsideTicks * Time.fixedDeltaTime > StickUnstuckContact.MaxInsideWait;
                                back = waitedOut;
                            }
                        }

                        if (back) {
                            if (held != null) held.InsideTicks = 0;
                            // Debug only, like the line below: this fires every time a stick
                            // is held back by a body and let go, and a log write costs far
                            // more than the check itself.
                            if (DebugLogs)
                                CompetitiveAdjustments.ConfigManager.Log(
                                    $"Stick is UNstuck ! Distance to PlayerBody ({__instance.Player.Username}) : {stickToBodyDistance}" +
                                    (haveTarget ? $", blade handle to its target : {bladeOffTarget}" : "") +
                                    (waitedOut ? $". Still inside something after {StickUnstuckContact.MaxInsideWait} s, switched back on anyway" : ""));
                            __instance.Rigidbody.excludeLayers = layerMask;
                            _currentlyIgnoredStickCollisions.Remove(__instance.Rigidbody);
                        }
                        return;
                    }

                    // Past the distance and touching something. Or far enough past it
                    // that no swing accounts for it, for a contact that was not seen: a
                    // stick left behind is let go either way.
                    //
                    // Touching now is enough here; StickUnstuckContactTime is not waited
                    // for. A stick being carried off is moving, and at the 4.6 m/s seen
                    // in game a wait of 0.1 s let it go 0.4 m further (stuck at 3.18 m
                    // with the distance at 2.79). A stick nothing holds is only out here
                    // at the end of a swing or trailing a fast player, and has to touch
                    // something in that moment to be let go by mistake.
                    if (stickToBodyDistance > stuckDistance
                        && (!needContact
                            || held.AnyFor > 0f
                            || stickToBodyDistance > stuckDistance + NO_CONTACT_EXTRA_DISTANCE)) {
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log(
                                $"Stick is stuck ! Distance to PlayerBody ({__instance.Player.Username}) : {stickToBodyDistance}" +
                                (needContact ? $", held for {held.AnyFor:F2} s" : ""));
                        _currentlyIgnoredStickCollisions.Add(__instance.Rigidbody, __instance.Rigidbody.excludeLayers);
                        __instance.Rigidbody.excludeLayers = -1; // Everything == -1;
                    }
                    else if (bladeRule && bladeHeldOut > bladeStuckDistance
                             && held.SolidFor > 0f && held.SolidFor >= StickShaftUnstuck.ContactTime(cfg)) {
                        // Held by something that is not a stick.  Another stick on the
                        // blade is a stick check, and the blade is meant to stay solid
                        // against sticks.
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log(
                                $"Stick is stuck ! Blade handle further from PlayerBody than its target by ({__instance.Player.Username}) : {bladeHeldOut}, " +
                                $"held for {held.SolidFor:F2} s. Distance to PlayerBody : {stickToBodyDistance}");
                        _currentlyIgnoredStickCollisions.Add(__instance.Rigidbody, __instance.Rigidbody.excludeLayers);
                        __instance.Rigidbody.excludeLayers = -1; // Everything == -1;
                    }
                    else {
                        StickUnstuckRange.NotePeak(range, false, stickToBodyDistance, __instance);
                    }
                }
                catch (Exception ex) {
                    CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickOnBodyCollisions)}.{nameof(Stick_FixedUpdate_Patch)}.\n{ex}");
                }
            }
        }

        [HarmonyPatch(typeof(Stick), nameof(Stick.OnNetworkDespawn))]
        public class Stick_OnNetworkDespawn_Patch {
            [HarmonyPrefix]
            public static bool Prefix(Stick __instance) {
                if (__instance.Rigidbody && __instance.Rigidbody != null)
                    _currentlyIgnoredStickCollisions.Remove(__instance.Rigidbody);
                _goalieIgnoredBodies.Remove(__instance);
                _watchedSticks.Remove(__instance);
                StickShaftUnstuck.Forget(__instance);
                StickUnstuckContact.Forget(__instance);
                return true;
            }
        }
    }
}
