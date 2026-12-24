using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace CompetitivePuckTweaks.src {
    public class StickOnBodyCollisions {
        private const float STICK_FORCE_SOUND_THRESHOLD = 17.5f;
        public const int STICK_LAYER = 6;

        // Set when a stick has spawned, taken by the next stick tick, which then runs
        // RefreshStickBodyIgnores once.  That pass is the safety net for spawn-order races
        // (a body or role that was not registered yet when the spawn / role-change hooks
        // fired), for pairs Unity drops when a collider is disabled and enabled again, and
        // for colliders another mod puts on a stick as it spawns (Curved Stick's blade
        // slices).  It is every stick against its own body and every goalie stick against
        // every other body, and it used to run from the spawn hook itself: once per stick,
        // so twelve times over in the one frame a faceoff respawns twelve players.  Once
        // for the whole frame does the same job, and still before the next physics step.
        private static bool _refreshAfterSpawn;

        // Used when the configured stuck distances are missing or not a positive number.
        private const float DEFAULT_STUCK_DISTANCE = 2.675f;
        private const float DEFAULT_UNSTUCK_DISTANCE = 2.52f;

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
                    }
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

                Rigidbody stickBody = __instance.Rigidbody;

                if (_disableUnstuck) {
                    // Switched off while this stick was in the stuck state. It was left
                    // excluding every layer, the puck included, until it despawned.
                    if (_currentlyIgnoredStickCollisions.Count > 0 && stickBody != null
                        && _currentlyIgnoredStickCollisions.TryGetValue(stickBody, out LayerMask saved)) {
                        stickBody.excludeLayers = saved;
                        _currentlyIgnoredStickCollisions.Remove(stickBody);
                    }
                    return;
                }

                if (!__instance.Player)
                    return;

                // Checked here rather than left to the catch below, which logs an error
                // with a stack trace, on every tick, for as long as either is missing.
                PlayerBody ownBody = __instance.PlayerBody;
                if (stickBody == null || ownBody == null || ownBody.Rigidbody == null)
                    return;

                try {
                    float stickToBodyDistance = Vector3.Distance(__instance.Rigidbody.transform.position, __instance.PlayerBody.Rigidbody.transform.position);

                    // Read every tick so a live config edit applies at once. Written this
                    // way round so a NaN falls back too.
                    var cfg = CompetitiveAdjustments.ConfigManager.CompAdjustEffective;
                    float stuckDistance = cfg != null ? cfg.StickStuckDistance : DEFAULT_STUCK_DISTANCE;
                    if (!(stuckDistance > 0f)) stuckDistance = DEFAULT_STUCK_DISTANCE;
                    float unstuckDistance = cfg != null ? cfg.StickUnstuckDistance : DEFAULT_UNSTUCK_DISTANCE;
                    if (!(unstuckDistance > 0f)) unstuckDistance = DEFAULT_UNSTUCK_DISTANCE;
                    if (unstuckDistance > stuckDistance) unstuckDistance = stuckDistance;

                    if (_currentlyIgnoredStickCollisions.TryGetValue(__instance.Rigidbody, out LayerMask layerMask)) {
                        if (stickToBodyDistance < unstuckDistance) {
                            // Debug only, like the line below: this fires every time a stick
                            // is held back by a body and let go, and a log write costs far
                            // more than the check itself.
                            if (DebugLogs)
                                CompetitiveAdjustments.ConfigManager.Log($"Stick is UNstuck ! Distance to PlayerBody ({__instance.Player.Username}) : {stickToBodyDistance}");
                            __instance.Rigidbody.excludeLayers = layerMask;
                            _currentlyIgnoredStickCollisions.Remove(__instance.Rigidbody);
                        }
                        return;
                    }

                    if (stickToBodyDistance > stuckDistance) {
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log($"Stick is stuck ! Distance to PlayerBody ({__instance.Player.Username}) : {stickToBodyDistance}");
                        _currentlyIgnoredStickCollisions.Add(__instance.Rigidbody, __instance.Rigidbody.excludeLayers);
                        __instance.Rigidbody.excludeLayers = -1; // Everything == -1;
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
                return true;
            }
        }
    }
}
