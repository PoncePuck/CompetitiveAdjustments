using CompetitivePuckTweaks.src;
using HarmonyLib;
using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace DashFallMod {
    // Must run on EVERY role, not just the server: it edits the torso/groin
    // MeshCollider transforms, which are purely local per-peer prefab state and
    // are never networked. Living in CompetitivePuckTweaks.src meant this was
    // only ever installed where Tweaks.PluginCore.OnEnable succeeds (a dedicated
    // server or listen host), so a remote client never got the patch and never
    // saw a thinned body at all. Same fix as PlayerLegPadPatch.
    public static class ThinSkaterBodiesPatch {
        private static readonly LockDictionary<PlayerBody, bool> _patchedPlayerBodies = new LockDictionary<PlayerBody, bool>();

        [HarmonyPatch(typeof(PlayerBody), "OnNetworkPostSpawn")]
        public static class ThinSkaterBodies_OnNetworkPostSpawn_Patch {
            [HarmonyPostfix]
            public static void Postfix(PlayerBody __instance, ref PlayerMesh ___playerMesh) {
                ApplyThinSkaterBody(__instance, ___playerMesh);
            }
        }

        [HarmonyPatch(typeof(PlayerBody), nameof(PlayerBody.OnNetworkDespawn))]
        public static class ThinSkaterBodies_OnNetworkDespawn_Patch {
            [HarmonyPrefix]
            public static bool Prefix(PlayerBody __instance) {
                _patchedPlayerBodies.Remove(__instance);
                return true;
            }
        }

        public static void ApplyThinSkaterBody(PlayerBody playerBody, PlayerMesh playerMesh, bool includeGoalie = false) {
            if (CompetitiveAdjustments.ConfigManager.CompTweaksEffective == null || !CompetitiveAdjustments.ConfigManager.CompTweaksEffective.ThinSkaterBodies)
                return;
            if (playerBody == null || playerMesh == null)
                return;

            if (_patchedPlayerBodies.ContainsKey(playerBody))
                return;

            float factor = CompetitiveAdjustments.ConfigManager.CompTweaksEffective.SkaterThinningFactor;
            if (factor == 1f)
                return;

            if (!includeGoalie && playerBody.name.Contains("Goalie"))
                return;

            int puckLayer = LayerMask.NameToLayer("Puck");

            // Everything below is set against the body's capsule. Asked before anything is
            // touched: without one this used to scale the meshes and then throw out of the
            // spawn hook, with the body not marked as done, so the next refresh scaled
            // them again.
            var capsule = playerBody.GetComponent<CapsuleCollider>();
            if (capsule == null)
                return;

            // A part that is not there has nothing to thin. `?.` alone left the array null,
            // and the loop over it threw out of the spawn hook.
            MeshCollider[] groinMcs = MeshCollidersUnder(playerMesh.PlayerGroin);
            foreach (MeshCollider groinMc in groinMcs) {
                if (groinMc == null)
                    continue;

                var s = groinMc.transform.localScale;
                groinMc.transform.localScale = new Vector3(s.x * factor, s.y, s.z * factor);

                if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) {
                    groinMc.convex = true;
                    groinMc.excludeLayers = capsule.excludeLayers;
                    groinMc.includeLayers = capsule.includeLayers;
                    if (!CompetitiveAdjustments.ConfigManager.CompTweaksEffective.EnablePuckThroughGroin) {
                        groinMc.excludeLayers &= ~(1 << puckLayer);
                        groinMc.includeLayers |= (1 << puckLayer);
                    }
                    else {
                        groinMc.includeLayers &= ~(1 << puckLayer);
                        groinMc.excludeLayers |= (1 << puckLayer);
                    }

                    if (CompetitiveAdjustments.ConfigManager.CompAdjustEffective.StickBodyCollision) {
                        groinMc.excludeLayers &= ~(1 << StickOnBodyCollisions.STICK_LAYER);
                        groinMc.includeLayers |= (1 << StickOnBodyCollisions.STICK_LAYER);
                    }
                    else {
                        groinMc.includeLayers &= ~(1 << StickOnBodyCollisions.STICK_LAYER);
                        groinMc.excludeLayers |= (1 << StickOnBodyCollisions.STICK_LAYER);
                    }

                    //groinMc.excludeLayers &= ~(1 << groinMc.gameObject.layer);
                    //groinMc.includeLayers |= (1 << groinMc.gameObject.layer);

                    if (capsule.material != null) {
                        if (groinMc.material == null)
                            groinMc.material = new PhysicsMaterial(groinMc.name + "_Mat");
                        groinMc.material.dynamicFriction = capsule.material.dynamicFriction;
                        groinMc.material.staticFriction = capsule.material.staticFriction;
                        groinMc.material.frictionCombine = capsule.material.frictionCombine;
                        groinMc.material.bounceCombine = capsule.material.bounceCombine;

                        // The copies the lines above made, given an owner so they go with
                        // their colliders. See OwnedPhysicsMaterials.
                        CompetitivePuckTweaks.src.OwnedPhysicsMaterials.Of(capsule);
                        CompetitivePuckTweaks.src.OwnedPhysicsMaterials.Of(groinMc);
                    }
                }
            }

            MeshCollider[] torsoMcs = MeshCollidersUnder(playerMesh.PlayerTorso);
            foreach (MeshCollider torsoMc in torsoMcs) {
                if (torsoMc == null)
                    continue;

                var s = torsoMc.transform.localScale;
                torsoMc.transform.localScale = new Vector3(s.x * factor, s.y, s.z * factor);

                if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) {
                    torsoMc.convex = true;
                    //torsoMc.excludeLayers = capsule.excludeLayers;
                    //torsoMc.includeLayers = capsule.includeLayers;
                    if (!CompetitiveAdjustments.ConfigManager.CompTweaksEffective.EnablePuckThroughBodies) {
                        torsoMc.excludeLayers &= ~(1 << puckLayer);
                        torsoMc.includeLayers |= (1 << puckLayer);
                    }
                    else {
                        torsoMc.includeLayers &= ~(1 << puckLayer);
                        torsoMc.excludeLayers |= (1 << puckLayer);
                    }

                    if (CompetitiveAdjustments.ConfigManager.CompAdjustEffective.StickBodyCollision) {
                        torsoMc.excludeLayers &= ~(1 << StickOnBodyCollisions.STICK_LAYER);
                        torsoMc.includeLayers |= (1 << StickOnBodyCollisions.STICK_LAYER);
                    }
                    else {
                        torsoMc.includeLayers &= ~(1 << StickOnBodyCollisions.STICK_LAYER);
                        torsoMc.excludeLayers |= (1 << StickOnBodyCollisions.STICK_LAYER);
                    }

                    //torsoMc.excludeLayers &= ~(1 << torsoMc.gameObject.layer);
                    //torsoMc.includeLayers |= (1 << torsoMc.gameObject.layer);

                    if (capsule.material != null) {
                        if (torsoMc.material == null)
                            torsoMc.material = new PhysicsMaterial(torsoMc.name + "_Mat");
                        torsoMc.material.dynamicFriction = capsule.material.dynamicFriction;
                        torsoMc.material.staticFriction = capsule.material.staticFriction;
                        torsoMc.material.frictionCombine = capsule.material.frictionCombine;
                        torsoMc.material.bounceCombine = capsule.material.bounceCombine;

                        CompetitivePuckTweaks.src.OwnedPhysicsMaterials.Of(capsule);
                        CompetitivePuckTweaks.src.OwnedPhysicsMaterials.Of(torsoMc);
                    }
                }
            }

            //capsule.excludeLayers |= (1 << capsule.gameObject.layer);
            //capsule.includeLayers &= ~(1 << capsule.gameObject.layer);

            capsule.excludeLayers |= (1 << StickOnBodyCollisions.STICK_LAYER);
            capsule.includeLayers &= ~(1 << StickOnBodyCollisions.STICK_LAYER);

            capsule.excludeLayers |= (1 << puckLayer);
            capsule.includeLayers &= ~(1 << puckLayer);

            int newCollidersLayer = -1;
            if (torsoMcs.Length != 0)
                newCollidersLayer = torsoMcs[0].gameObject.layer;
            else if (groinMcs.Length != 0)
                newCollidersLayer = groinMcs[0].gameObject.layer;

            if (newCollidersLayer != -1 && newCollidersLayer != capsule.gameObject.layer) {
                capsule.excludeLayers |= (1 << newCollidersLayer);
                capsule.includeLayers &= ~(1 << newCollidersLayer);
            }

            IgnoreOtherBodiesSoon(playerBody);

            StickPatch.UnapplySelfStickOnBodyCollisions(playerBody.Stick);

            _patchedPlayerBodies.AddOrUpdate(playerBody, true);
        }

        private static MeshCollider[] MeshCollidersUnder(Component part) =>
            part != null ? part.GetComponentsInChildren<MeshCollider>() : Array.Empty<MeshCollider>();

        public static void RefreshAllPlayers() {
            foreach (Player player in GameAccess.GetSpawnedPlayers()) {
                try {
                    // A player between bodies has nothing to thin.
                    if (player == null || player.PlayerBody == null)
                        continue;
                    ApplyThinSkaterBody(player.PlayerBody, player.PlayerBody.PlayerMesh);
                }
                catch { }
            }
        }

        // ---- thin skaters against each other ------------------------------------------
        //
        // Between two thinned skaters only the capsules collide: every other pair of their
        // colliders is told to ignore each other. That is every collider of one body
        // against every collider of the other, and it used to be done from the spawn hook
        // of each body, against every skater on the ice at that moment.
        //
        // A faceoff respawns everybody in one frame, one player after the other. Each new
        // body therefore set its pairs against the OLD bodies of the players behind it in
        // that loop, bodies that were despawned before the frame was over. The pairs that
        // counted were set afterwards, from the new bodies of those players. Half of all
        // the pairs set in a faceoff frame were for nothing.
        //
        // A body that has just been thinned is now only noted. The pairs are set for all
        // the noted bodies at once, right before the next physics step, when the bodies
        // on the ice are the ones that stay. Two bodies noted together are done once,
        // not once from each side, and each body's colliders are read once.

        private sealed class BodyColliders {
            // The body's colliders whose object is active, in the first Count places.
            public Collider[] Live;
            public int Count;
            // The one collider that still meets another skater's (its capsule).
            public Collider Capsule;
        }

        // More noted bodies than any one frame spawns. Reached only if nothing is stepping
        // physics, and then they are done on the spot so the list cannot grow.
        private const int MAX_AWAITING = 64;

        private static readonly List<PlayerBody> _awaitingPairs = new List<PlayerBody>();
        private static readonly List<PlayerBody> _skaters = new List<PlayerBody>();
        private static readonly HashSet<PlayerBody> _pairsDoneFrom = new HashSet<PlayerBody>();
        private static readonly Dictionary<PlayerBody, BodyColliders> _bodyColliders = new Dictionary<PlayerBody, BodyColliders>();
        private static bool _listening;

        private static void IgnoreOtherBodiesSoon(PlayerBody body) {
            if (body == null)
                return;
            if (body.name.Contains("Goalie"))
                return;

            _awaitingPairs.Add(body);

            if (!_listening) {
                // No call after the step is wanted, only the one before it.
                PhysicsStepHook.Add(BeforePhysicsStep, null);
                _listening = true;
            }

            // Nothing is going to call BeforePhysicsStep (the hook could not be put in, and
            // has logged why), or bodies keep being noted with no physics step in between:
            // done here and now, which is what every spawn used to do.
            if (!PhysicsStepHook.Hooked || _awaitingPairs.Count >= MAX_AWAITING)
                IgnoreAwaitingBodies();
        }

        private static void BeforePhysicsStep(float step) {
            if (_awaitingPairs.Count != 0)
                IgnoreAwaitingBodies();
        }

        /// <summary>
        /// For the plugin being disabled: takes the call before the physics step out again
        /// and forgets the bodies that were waiting for it.
        /// </summary>
        internal static void Shutdown() {
            if (_listening) {
                PhysicsStepHook.Remove(BeforePhysicsStep, null);
                _listening = false;
            }
            _awaitingPairs.Clear();
        }

        private static void IgnoreAwaitingBodies() {
            // All of it sits in one try: this is called from the engine's loop, next to
            // other listeners, and nothing may be thrown into that.
            try {
                // The skaters on the ice now. Goalies are not thinned and keep every
                // collision they have.
                foreach (Player other in GameAccess.GetSpawnedPlayers()) {
                    if (other == null) continue;

                    PlayerBody otherBody = other.PlayerBody;
                    if (otherBody == null) continue;
                    if (otherBody.name.Contains("Goalie")) continue;

                    _skaters.Add(otherBody);
                }

                for (int i = 0; i < _awaitingPairs.Count; i++) {
                    PlayerBody body = _awaitingPairs[i];

                    // Despawned since it was noted. Such a body is only destroyed at the
                    // end of the frame, so it can still be here and look alive.
                    if (body == null || !body.IsSpawned) continue;
                    // Noted twice.
                    if (!_pairsDoneFrom.Add(body)) continue;

                    // Not one of the players' current bodies (a replay body): the other
                    // bodies' turns do not come by it, so nothing may be left to them.
                    bool amongSkaters = _skaters.Contains(body);
                    BodyColliders mine = CollidersOf(body);

                    for (int j = 0; j < _skaters.Count; j++) {
                        PlayerBody otherBody = _skaters[j];
                        if (otherBody == body) continue;

                        // That body was noted too and has had its turn, which went by
                        // every skater in the list, this one included.
                        if (amongSkaters && _pairsDoneFrom.Contains(otherBody)) continue;

                        BodyColliders theirs = CollidersOf(otherBody);

                        for (int a = 0; a < mine.Count; a++) {
                            Collider mineCol = mine.Live[a];
                            bool isMyCapsule = mineCol == mine.Capsule;

                            for (int b = 0; b < theirs.Count; b++) {
                                Collider theirCol = theirs.Live[b];

                                // Only body-to-body contact left: capsule vs capsule.
                                if (isMyCapsule && theirCol == theirs.Capsule) continue;

                                Physics.IgnoreCollision(mineCol, theirCol, true);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) {
                CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(ThinSkaterBodiesPatch)}.{nameof(IgnoreAwaitingBodies)}.\n{ex}");
            }
            finally {
                _awaitingPairs.Clear();
                _skaters.Clear();
                _pairsDoneFrom.Clear();
                _bodyColliders.Clear();
            }
        }

        private static BodyColliders CollidersOf(PlayerBody body) {
            if (_bodyColliders.TryGetValue(body, out BodyColliders found))
                return found;

            Collider[] all = body.GetComponentsInChildren<Collider>(true);
            int count = 0;
            for (int i = 0; i < all.Length; i++) {
                Collider c = all[i];
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                all[count++] = c;
            }

            found = new BodyColliders {
                Live = all,
                Count = count,
                Capsule = body.GetComponent<CapsuleCollider>(),
            };
            _bodyColliders[body] = found;
            return found;
        }
    }
}
