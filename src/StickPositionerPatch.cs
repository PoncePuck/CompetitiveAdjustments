using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Unity.Netcode;
using HarmonyLib;

namespace CompetitivePuckTweaks.src
{

    [HarmonyPatch(typeof(StickPositioner), "Awake")]
    public class StickPositionerAwakePatch
    {
        [HarmonyPostfix]
        public static void Postfix(StickPositioner __instance, ref float ___softCollisionForce, ref Vector3 ___bladeTargetFocusPointInitialLocalPosition, ref float ___outputMin, ref float ___outputMax, ref float ___proportionalGain, ref float ___integralGain, ref float ___derivativeGain, ref LayerMask ___raycastLayerMask)
        {
            ___softCollisionForce = PluginCore.config.SoftCollisionForce;
            ___bladeTargetFocusPointInitialLocalPosition += new Vector3(0, PluginCore.config.BladeTargetFocusPointOffsetY, 0);

            // Ensure the board collision layer is in the stick raycast mask so custom
            // arena boards block and push the stick exactly like the game's own boards.
            // The shipped build names this layer "Boards"; some b1117 decompiles name
            // it "Barrier". Resolve whichever exists.
            int boardsLayer = LayerMask.NameToLayer("Boards");
            if (boardsLayer < 0) boardsLayer = LayerMask.NameToLayer("Barrier");
            if (boardsLayer >= 0)
                ___raycastLayerMask |= 1 << boardsLayer;

            if (PluginCore.config.EnableStickSpeedDecay) __instance.gameObject.AddComponent<FloatComponent>();
        }
    }

    [HarmonyPatch(typeof(StickPositioner), "FixedUpdate")]
    public class StickFixedUpdatePatch
    {
        // Per-instance saved reach so we restore to the game's actual default, not a hardcoded constant.
        private static readonly Dictionary<EntityId, float> _savedReach = new Dictionary<EntityId, float>();

        private static bool IsGoalieInButterflyOrSliding(StickPositioner instance)
        {
            var body = instance.PlayerBody;
            if (body == null) return false;

            if (body.IsSliding) return true;

            // The pad list GoalieDashExtend already keeps per body. This used to be a
            // GetComponentsInChildren, so a fresh array, on every physics tick for every
            // goalie who was not sliding.
            var pads = DashFallMod.GoalieDashExtend.GetLegPads(body);
            for (int i = 0; i < pads.Count; i++)
            {
                PlayerLegPad pad = pads[i].pad;
                if (pad == null) continue;
                if (pad.State == PlayerLegPadState.Butterfly || pad.State == PlayerLegPadState.ButterflyExtended)
                    return true;
            }

            return false;
        }

        [HarmonyPrefix]
        public static void Prefix(StickPositioner __instance, ref float ___maximumReach)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
            if (__instance.Player == null) return;

            var dfCfg = DashFallMod.ConfigManager.Config;
            bool reachReductionEnabled = dfCfg.GoalieSlidingReachReduction;
            bool isGoalie = __instance.Player.Role == PlayerRole.Goalie;
            EntityId id = __instance.GetEntityId();

            if (isGoalie && reachReductionEnabled && IsGoalieInButterflyOrSliding(__instance))
            {
                // Save original reach on first butterfly entry for this instance
                if (!_savedReach.ContainsKey(id))
                    _savedReach[id] = ___maximumReach;

                float reduced = _savedReach[id] * Mathf.Clamp(dfCfg.GoalieSlidingReachScale, 0.1f, 1f);
                ___maximumReach = reduced;
            }
            else if (_savedReach.TryGetValue(id, out float orig))
            {
                // Goalie left butterfly or reduction disabled — restore original reach
                ___maximumReach = orig;
                _savedReach.Remove(id);
            }
            // else: nothing to do — don't touch the game's field at all
        }

        [HarmonyPostfix]
        public static void Postfix(StickPositioner __instance, ref float ___outputMin, ref float ___outputMax, ref float ___maximumReach)
        {
            // Note: reach is handled entirely in Prefix (Prefix runs before the ShootRaycast call).

            if (!PluginCore.config.AlterStickPositionerOutput) return;
            // The prefix checks this too. Without it a positioner whose player is not
            // assigned yet threw on the next line, feature on or off.
            if (__instance.Player == null) return;

            float defaultValue = __instance.Player.Role == PlayerRole.Goalie ? PluginCore.config.GoaliePositionerOutputMax : PluginCore.config.StickPositionerOutputMax;

            if (!PluginCore.config.EnableStickSpeedDecay)
            {
                ___outputMin = -defaultValue;
                ___outputMax = defaultValue;
                return;
            }

            // FloatComponent is added in the Awake patch only when EnableStickSpeedDecay
            // was true at spawn. If the config is flipped on after a stick has already
            // spawned (e.g. via /reload) the component is missing on that stick. Lazily
            // attach so the speed-decay path doesn't NRE on those sticks.
            FloatComponent runningAvg = __instance.gameObject.GetComponent<FloatComponent>()
                ?? __instance.gameObject.AddComponent<FloatComponent>();

            if (__instance.Stick == null || __instance.Stick.Rigidbody == null
                || __instance.PlayerBody == null || __instance.PlayerBody.Rigidbody == null) return;

            // A span of 0 divided by zero here, and the average stayed infinite or NaN
            // from then on.
            int span = Mathf.Max(1, PluginCore.config.StickSpeedDecaySpan);
            runningAvg.value += ((__instance.Stick.Rigidbody.GetPointVelocity(__instance.Stick.BladeHandlePosition) - __instance.PlayerBody.Rigidbody.linearVelocity).magnitude - runningAvg.value) / span;

            // outputMin is the NEGATIVE end of the clamp and outputMax its mirror, so decay
            // moves outputMin up toward zero and recovery moves it back down.
            float decayFloor = PluginCore.config.StickSpeedDecayMin;

            if (runningAvg.value > PluginCore.config.StickSpeedDecayLimit && ___outputMax > decayFloor)
            {
                // Stops at the floor. The step is proportional to how far over the limit the
                // average is and had no bound of its own, so one tick of a fast enough stick
                // carried outputMin past the floor and past zero, leaving min above max.
                float decayed = ___outputMin + PluginCore.config.StickSpeedDecayRate * (runningAvg.value - PluginCore.config.StickSpeedDecayLimit);
                ___outputMin = Mathf.Min(decayed, -decayFloor);
                ___outputMax = -___outputMin;
            }
            else if (___outputMax < defaultValue)
            {
                // Stops at the default. This was Mathf.Min(outputMin - 20, +defaultValue),
                // which compares a negative number with a positive one and so never
                // clamped: recovery always ended up to 20 past the default.
                ___outputMin = Mathf.Max(___outputMin - 20f, -defaultValue);
                ___outputMax = -___outputMin;
            }
        }
    }

    // John's board bounce adjustments patch

    // Harmony patch to reduce linear acceleration from StickPositioner.ApplySoftCollision
    // while preserving the torque generated by AddForceAtPosition. This uses the
    // "cancel at COM" method: after the original AddForceAtPosition runs we apply
    // an opposite force at the Rigidbody COM equal to a fraction of the contact
    // force, leaving the torque unchanged.

    [HarmonyPatch(typeof(StickPositioner), "ApplySoftCollision")]
    static class BoardBounceAdjustments_Patch
    {
        // Enable debug logging for adjustments (may be chatty)
        public static bool DebugLogging = false;

        // StickPositioner's private fields, resolved once. They were looked up by name
        // (GetField, then GetValue with a box) three times on every call, and this
        // postfix runs every tick a stick is against the boards.
        private static readonly AccessTools.FieldRef<StickPositioner, float> _maximumReachRef = TryFieldRef<float>("maximumReach");
        private static readonly AccessTools.FieldRef<StickPositioner, GameObject> _raycastOriginRef = TryFieldRef<GameObject>("raycastOrigin");
        private static readonly AccessTools.FieldRef<StickPositioner, float> _softCollisionForceRef = TryFieldRef<float>("softCollisionForce");
        private static readonly AccessTools.FieldRef<StickPositioner, bool> _applySoftCollisionRef = TryFieldRef<bool>("applySoftCollision");

        // What this patch pushed bodies with before it checked what the stick ray had
        // hit, kept only while the crouch trace is on, so the trace can show it.
        private sealed class Phantom { public Vector3 Acceleration; public float At = -1f; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PlayerBody, Phantom> _phantoms =
            new System.Runtime.CompilerServices.ConditionalWeakTable<PlayerBody, Phantom>();

        /// <summary>
        /// The acceleration this patch would have put on the body this tick before the
        /// fix below, for a hit the game itself applied no force for. False when there
        /// was none this tick.
        /// </summary>
        public static bool TryGetPhantom(PlayerBody body, out Vector3 acceleration)
        {
            acceleration = default;
            if (body == null || !_phantoms.TryGetValue(body, out Phantom phantom)) return false;
            // This tick or the last: the stick and the body do not tick in a fixed order.
            if (Time.fixedTime - phantom.At > Time.fixedDeltaTime * 1.5f) return false;
            acceleration = phantom.Acceleration;
            return true;
        }

        /// <summary>
        /// The game's own test in ApplySoftCollision: it only pushes the body for a hit
        /// on a collider tagged "Soft Collider" (the boards), with soft collision on and
        /// a body that physics is driving.
        /// </summary>
        private static bool GameAppliedForce(StickPositioner positioner, PlayerBody body, RaycastHit hit)
        {
            if (_applySoftCollisionRef != null && !_applySoftCollisionRef(positioner)) return false;
            if (body.Rigidbody.isKinematic) return false;
            return hit.collider != null && hit.collider.CompareTag("Soft Collider");
        }

        // Null when the field is not there, which the code below already treats as
        // "use the fallback", exactly as it did for a failed lookup.
        private static AccessTools.FieldRef<StickPositioner, T> TryFieldRef<T>(string name)
        {
            try { return AccessTools.FieldRefAccess<StickPositioner, T>(name); }
            catch { return null; }
        }
        
        [HarmonyPostfix]
        public static void Postfix(StickPositioner __instance, RaycastHit hit, Vector3 hitPosition)
        {
            try
            {
                if (__instance == null) return;

                // The switch for this whole patch. EnableJohnBoardBounceTweak was declared,
                // written to the config file and synced to clients, and nothing ever read
                // it: the patch ran whenever JohnBoardBounceLinearReduction was above 0,
                // and that defaults to 0.15, so the reduction was on for every server
                // whatever the flag said, including one with EnableCompTweaks off. It is
                // now off unless the flag is true. Read through PluginCore.config on each
                // call, so an edit applies on the next tick and the section's master
                // switch turns it off too.
                if (!PluginCore.config.EnableJohnBoardBounceTweak) return;

                // Only run on server (physics authority)
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;

                // Get PlayerBody Rigidbody
                var playerBody = __instance.PlayerBody;
                if (playerBody == null) return;
                var rb = playerBody.Rigidbody;
                if (rb == null) return;

                // Read configurable reduction fraction from live config
                float reduction = Mathf.Clamp(PluginCore.config.JohnBoardBounceLinearReduction, 0f, 1f);
                if (reduction <= 0f) return; // nothing to do

                // This cancels part of a force, so there has to have been one. The game
                // calls ApplySoftCollision for EVERY surface the stick ray lands on and
                // only pushes the body for the boards; this postfix used to "cancel" on
                // all of them. On the ice, where the ray lands nearly all the time, the
                // normal is straight up, so that was a push straight DOWN on the body,
                // growing as the blade came in close and the ray steepened: carrying the
                // puck near the feet made the skater stand lower, rise from a crouch at a
                // fraction of the normal acceleration, and sink onto the ice in a crouch.
                bool forceWasApplied = GameAppliedForce(__instance, playerBody, hit);
                if (!forceWasApplied && !DashFallMod.CrouchTrace.Enabled) return;

                // Recompute the contact force used in ApplySoftCollision to match the original
                // F = hit.normal * d * (softCollisionForce * num)
                float maximumReach = 0f;
                GameObject raycastOrigin = null;
                float softCollisionForce = PluginCore.config.JohnBoardBounceDefaultForce;
                if (_maximumReachRef != null) maximumReach = _maximumReachRef(__instance);
                if (_raycastOriginRef != null) raycastOrigin = _raycastOriginRef(__instance);
                if (_softCollisionForceRef != null) softCollisionForce = _softCollisionForceRef(__instance);

                // If maximumReach wasn't found via reflection, fall back to an estimate using hit.distance
                float d = maximumReach - hit.distance;
                // If raycastOrigin is present, use it to compute the original magnitude factor; otherwise estimate
                float magnitude = 0f;
                try
                {
                    if (raycastOrigin != null)
                    {
                        magnitude = Vector3.Cross(hit.normal, raycastOrigin.transform.forward).magnitude;
                    }
                    else
                    {
                        // fallback: approximate using hit.normal and player's forward
                        var pl = __instance.transform;
                        magnitude = Vector3.Cross(hit.normal, pl.forward).magnitude;
                    }
                }
                catch { magnitude = 0f; }



                float num = 1f - magnitude;
                float effectiveSoft = softCollisionForce;

                // Build the exact force vector used by ApplySoftCollision
                Vector3 F = hit.normal * d * (effectiveSoft * num);

                // Compute cancelling force to apply at COM
                Vector3 cancel = -reduction * F;

                if (!forceWasApplied)
                {
                    // Not applied. Only got this far for the crouch trace.
                    Phantom phantom = _phantoms.GetOrCreateValue(playerBody);
                    phantom.Acceleration = cancel;
                    phantom.At = Time.fixedTime;
                    return;
                }

                // Apply cancellation at COM using same ForceMode (Acceleration) used by ApplySoftCollision
                try
                {
                    rb.AddForce(cancel, ForceMode.Acceleration);

                    try { if (DebugLogging) Debug.Log($"[BoardBounceAdjustments] Cancelled {reduction * 100f}% of soft collision linear force: cancel={cancel}"); } catch { }
                }
                catch (Exception e)
                {
                    try { Debug.LogException(e); } catch { }
                }
            }
            catch (Exception e)
            {
                try { Debug.LogException(e); } catch { }
            }
        }
    }
}