// File: CompetitiveSkating.Movement.cs
// Server half of CompetitiveSkating: the skating model, wrapped around
// PlayerBody.FixedUpdate for every skater (goalies are untouched).
//
// The shape of it:
//   Prefix   reads the lateral / slide inputs, hides the lateral ones from the game (its
//            own "laterality" steering must not also react to them), carries forward
//            speed through the turn, and strips the sideways part of the velocity so the
//            game's movement runs on forward speed alone.
//   (game)   vanilla FixedUpdate.
//   Postfix  puts the inputs back, integrates sideways speed from the lateral keys or
//            the carve, layers the forward / backward acceleration shaping on top, and
//            applies the speed caps.
//
// Ported from the standalone CompetitiveSkating plugin (v1041) with the crossover
// rhythm boost removed; the rest of the arithmetic is unchanged.

using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitiveSkatingMod
{
    /// <summary>What the server remembers about one skater between physics ticks.</summary>
    internal sealed class SkateState
    {
        public PlayerBodyV2 Body;

        // --- skating model ---
        public Vector3 LastInjected;          // lateral velocity this model added last tick
        public Vector3 LastFrameVelocity;     // velocity this model left the body with
        public float ResidualThrust;          // lateral push still fading after a key release
        public float LastYaw;
        public float TimeSinceSlide = 10f;
        public int StaminaTick;
        public float LateralChargeTime;       // how long one lateral direction has been held
        public int LateralHoldDirection;
        public float RecentPeakSpeed;
        public float LastBodyHitTime = -10f;

        // --- separation (first-mover burst) ---
        public float LastInit = -10f;
        public float BurstUntil = -1f;
        public float CooldownUntil = -1f;
        public int PrevMove;
        public int PrevLat;
        public bool PrevSprint;
    }

    /// <summary>One tick's inputs, handed from the prefix to the postfix.</summary>
    public struct SkateTick
    {
        internal bool Active;
        internal SkateState State;
        internal bool IsCarving;
        internal bool IsVanillaSliding;
        internal bool Left;
        internal bool Right;
        internal bool RawLeft;
        internal bool RawRight;
        internal bool RawSlide;
        internal Vector2 RawMove;
        internal float LatSpeed;
    }

    internal static class SkatingMovement
    {
        // Keyed by NetworkObjectId. Server only; entries go when the body is destroyed.
        internal static readonly Dictionary<ulong, SkateState> States = new Dictionary<ulong, SkateState>();

        internal static bool TryGetState(PlayerBodyV2 body, out SkateState state)
        {
            state = null;
            return body != null && body.NetworkObject != null && States.TryGetValue(body.NetworkObjectId, out state);
        }

        internal static void Forget(PlayerBodyV2 body)
        {
            if (body != null) States.Remove(body.NetworkObjectId);
        }

        internal static void Clear() => States.Clear();
    }

    [HarmonyPatch(typeof(PlayerBodyV2), "OnDestroy")]
    public static class OnDestroy_Patch
    {
        [HarmonyPrefix]
        public static void Prefix(PlayerBodyV2 __instance)
        {
            if (__instance == null) return;
            SkatingMovement.Forget(__instance);
            BodyContacts.Forget(__instance);
        }
    }

    [HarmonyPatch(typeof(PlayerBodyV2), "FixedUpdate")]
    public static class FixedUpdate_Patch
    {
        // Stamina is a NetworkVariable; touching it every tick would send it every tick.
        // Costs and refunds are applied every third tick, for three ticks' worth.
        private const int StaminaTickInterval = 3;

        // Movement's speed and acceleration fields are private, and CompTweaks rewrites
        // them (per role at spawn, per tick for the scaling accelerations), so they are
        // read live rather than cached.
        private static readonly AccessTools.FieldRef<Movement, float> R_BaseForwardSpeed = MovementField("maxForwardsSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> R_SprintForwardSpeed = MovementField("maxForwardsSprintSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> R_BaseBackwardSpeed = MovementField("maxBackwardsSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> R_SprintBackwardSpeed = MovementField("maxBackwardsSprintSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> R_ForwardsAcceleration = MovementField("forwardsAcceleration");
        private static readonly AccessTools.FieldRef<Movement, float> R_BackwardsAcceleration = MovementField("backwardsAcceleration");
        private static readonly AccessTools.FieldRef<Movement, float> R_BackwardsSprintAcceleration = MovementField("backwardsSprintAcceleration");
        private static readonly AccessTools.FieldRef<Movement, float> R_BackwardsSprintOverspeedAcceleration = MovementField("backwardsSprintOverspeedAcceleration");

        private static AccessTools.FieldRef<Movement, float> MovementField(string name)
        {
            // A field renamed by a game update must cost that one value its fallback,
            // not take the whole patch class down with a type initializer exception.
            try
            {
                if (AccessTools.Field(typeof(Movement), name) == null)
                {
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        $"CompetitiveSkating: Movement.{name} not found on this game build; using its stock value.");
                    return null;
                }
                return AccessTools.FieldRefAccess<Movement, float>(name);
            }
            catch { return null; }
        }

        private static float Get(AccessTools.FieldRef<Movement, float> field, Movement m, float fallback) =>
            field != null && m != null ? field(m) : fallback;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        [HarmonyPrefix]
        public static void Prefix(PlayerBodyV2 __instance, out SkateTick __state)
        {
            __state = default;
            if (!Skating.ServerActive || !IsServer) return;
            if (__instance == null || __instance.Rigidbody == null) return;

            var player = __instance.Player;
            if (player == null || player.PlayerInput == null) return;
            if (player.Role == PlayerRole.Goalie || player.IsReplay) return;

            var cfg = Skating.Cfg;
            var input = player.PlayerInput;
            ulong id = __instance.NetworkObjectId;

            // Skaters do not get the leg-extend inputs.
            input.ExtendLeftInput.ServerValue = false;
            input.ExtendRightInput.ServerValue = false;

            float yaw = __instance.transform.eulerAngles.y;
            if (!SkatingMovement.States.TryGetValue(id, out var state))
            {
                state = new SkateState { LastYaw = yaw };
                SkatingMovement.States[id] = state;
            }
            state.Body = __instance;

            bool rawLeft = input.LateralLeftInput.ServerValue;
            bool rawRight = input.LateralRightInput.ServerValue;
            bool grounded = __instance.IsGrounded;

            __state.Active = true;
            __state.State = state;
            __state.RawLeft = rawLeft;
            __state.RawRight = rawRight;
            __state.RawSlide = input.SlideInput.ServerValue;
            __state.RawMove = input.MoveInput.ServerValue;

            // Hidden from the game for the duration of its FixedUpdate; the postfix
            // restores them.
            input.LateralLeftInput.ServerValue = false;
            input.LateralRightInput.ServerValue = false;

            // Slide with both laterals is the carve key (CompetitiveSkating.Input.cs). The
            // client sends it whether or not the body is on the ice, because on a
            // MaxPractice practice sheet it cannot tell, so this is the one ground test.
            // Held in the air the chord is nothing yet: not a carve, not a slide (the
            // game's own isSliding needs the ice too) and no lateral push, so a player who
            // jumps with it held carves on landing and one who lets go first lands
            // without a slide on record.
            bool carveKey = __state.RawSlide && rawLeft && rawRight;
            __state.IsCarving = carveKey && grounded;
            __state.IsVanillaSliding = __state.RawSlide && !carveKey;
            if (__state.IsCarving && __instance.Stamina <= 0.05f)
            {
                // Out of stamina: no carve, and no slide standing in for it either.
                __state.IsCarving = false;
                input.SlideInput.ServerValue = false;
                __state.IsVanillaSliding = __state.RawSlide;
            }

            if (carveKey || __state.IsVanillaSliding)
            {
                __state.Left = false;
                __state.Right = false;
                if (__state.IsCarving)
                    input.MoveInput.ServerValue = new Vector2(input.MoveInput.ServerValue.x, 0f);
            }
            else
            {
                __state.Left = rawLeft;
                __state.Right = rawRight;
            }

            Vector3 right = Quaternion.Euler(0f, yaw, 0f) * Vector3.right;
            float yawDelta = Mathf.DeltaAngle(state.LastYaw, yaw);
            Vector3 lastForward = Quaternion.Euler(0f, state.LastYaw, 0f) * Vector3.forward;
            state.LastYaw = yaw;

            if (grounded && !__state.IsVanillaSliding)
            {
                // Edgework: rotate last tick's forward speed round with the skater, less
                // a scrub that grows with how sharp the turn is.
                Vector3 velocity = __instance.Rigidbody.linearVelocity;
                Vector3 flat = new Vector3(velocity.x, 0f, velocity.z);
                if (flat.sqrMagnitude > 0.1f && Mathf.Abs(yawDelta) > 0.001f)
                {
                    Vector3 along = lastForward * Vector3.Dot(flat, lastForward);
                    Vector3 across = flat - along;
                    Vector3 turned = Quaternion.Euler(0f, yawDelta, 0f) * along;
                    float sharpness = Mathf.InverseLerp(cfg.EdgeworkScrubDeadZone, cfg.EdgeworkFullScrubAngle, Mathf.Abs(yawDelta));
                    turned *= Mathf.Lerp(1f, cfg.EdgeworkMinSpeedRetention, sharpness);
                    Vector3 result = turned + across;
                    __instance.Rigidbody.linearVelocity = new Vector3(result.x, velocity.y, result.z);
                }

                __state.LatSpeed = Vector3.Dot(__instance.Rigidbody.linearVelocity, right);
                __instance.Rigidbody.linearVelocity -= right * __state.LatSpeed;
            }
            else
            {
                __state.LatSpeed = 0f;
            }
        }

        private static void ReturnStrippedLateral(PlayerBodyV2 body, in SkateTick tick)
        {
            if (body == null || body.Rigidbody == null || body.Rigidbody.isKinematic) return;
            if (Mathf.Abs(tick.LatSpeed) < 1E-05f) return;

            Vector3 right = Quaternion.Euler(0f, body.transform.eulerAngles.y, 0f) * Vector3.right;
            body.Rigidbody.linearVelocity += right * tick.LatSpeed;
        }

        [HarmonyPostfix]
        public static void Postfix(PlayerBodyV2 __instance, SkateTick __state)
        {
            if (!__state.Active || __instance == null) return;

            // First, and unconditionally: whatever the prefix hid goes back. Every exit
            // below this point may be taken, and none of them may leave a player's
            // lateral or slide input stuck at the value the prefix forced.
            var player = __instance.Player;
            var input = player != null ? player.PlayerInput : null;
            if (input != null)
            {
                input.LateralLeftInput.ServerValue = __state.RawLeft;
                input.LateralRightInput.ServerValue = __state.RawRight;
                input.SlideInput.ServerValue = __state.RawSlide;
                input.MoveInput.ServerValue = __state.RawMove;
            }

            var rigidbody = __instance.Rigidbody;
            if (rigidbody == null || rigidbody.isKinematic || !__instance.gameObject.activeInHierarchy) return;
            if (!IsServer || player == null) return;

            if (!__instance.NetworkObject.IsSpawned)
            {
                ReturnStrippedLateral(__instance, __state);
                SkatingMovement.Forget(__instance);
                return;
            }

            var cfg = Skating.Cfg;
            var state = __state.State;
            var movement = __instance.Movement;
            float dt = Time.fixedDeltaTime;

            BodyContacts.Track(__instance);

            // Not RawSlide: the carve key held in the air sets that too, and is no slide.
            if (__state.IsCarving || __state.IsVanillaSliding) state.TimeSinceSlide = 0f;
            else state.TimeSinceSlide += dt;

            state.StaminaTick++;
            bool staminaDue = state.StaminaTick >= StaminaTickInterval;
            const float staminaScale = StaminaTickInterval;

            float turnMultiplier = movement.TurnMultiplier;
            Quaternion facing = Quaternion.Euler(0f, __instance.transform.eulerAngles.y, 0f);
            Vector3 right = facing * Vector3.right;
            Vector3 forward = facing * Vector3.forward;

            if (__instance.HasSlipped || __instance.HasFallen)
            {
                ReturnStrippedLateral(__instance, __state);
                state.LastInjected = Vector3.zero;
                if (staminaDue) state.StaminaTick = 0;
                return;
            }

            if (!__instance.IsGrounded)
            {
                // Airborne: hand the sideways speed back untouched and only police the
                // air speed limit.
                ReturnStrippedLateral(__instance, __state);
                movement.TurnMultiplier = turnMultiplier;
                state.LastInjected = Vector3.zero;

                Vector3 airVelocity = rigidbody.linearVelocity;
                Vector3 airFlat = new Vector3(airVelocity.x, 0f, airVelocity.z);
                float airSpeed = airFlat.magnitude;
                if (airSpeed > cfg.GlobalMaxAirSpeed && airSpeed > 0.1f)
                {
                    float bled = Mathf.MoveTowards(airSpeed, cfg.GlobalMaxAirSpeed, cfg.AirOverspeedBleedRate * dt);
                    airFlat = airFlat / airSpeed * bled;
                    rigidbody.linearVelocity = new Vector3(airFlat.x, airVelocity.y, airFlat.z);
                }
                state.LastFrameVelocity = rigidbody.linearVelocity;
                if (staminaDue) state.StaminaTick = 0;
                return;
            }

            bool sprinting = __instance.IsSprinting;
            bool movingForward = Vector3.Dot(rigidbody.linearVelocity, forward) >= -0.1f;

            float baseForward = Get(R_BaseForwardSpeed, movement, 7.5f);
            float sprintForward = Get(R_SprintForwardSpeed, movement, 8.75f);
            float baseBackward = Get(R_BaseBackwardSpeed, movement, 7.5f);
            float sprintBackward = Get(R_SprintBackwardSpeed, movement, 8.75f);
            float forwardAccel = Get(R_ForwardsAcceleration, movement, 2f);
            float backwardAccel = Get(R_BackwardsAcceleration, movement, 1.8f);

            float baseCap = movingForward ? baseForward : baseBackward;
            float sprintCap = movingForward ? sprintForward : sprintBackward;
            float accel = movingForward ? forwardAccel : backwardAccel;

            Vector3 velocity = rigidbody.linearVelocity;
            Vector3 flatVel = new Vector3(velocity.x, 0f, velocity.z);
            float speed = flatVel.magnitude;

            // What the body was doing last tick, without the lateral part this model added.
            Vector3 previous = state.LastFrameVelocity - state.LastInjected;
            Vector3 previousFlat = new Vector3(previous.x, 0f, previous.z);
            float previousSpeed = previousFlat.magnitude;

            // A sudden jump above sprint speed (a collision launch, usually) is clamped,
            // unless it is the rear bump this mod handed out on purpose.
            bool recentRearBump = BodyContacts.TryGetRecorder(__instance, out var recorder)
                                  && Time.fixedTime - recorder.LastRearBumpTime < 0.1f;
            if (!recentRearBump && speed > sprintCap && speed > previousSpeed + cfg.MaxVelocitySpikePerFrame)
            {
                speed = Mathf.Max(sprintCap, previousSpeed);
                flatVel = flatVel.normalized * speed;
            }

            bool braking = __instance.IsStopping || __state.IsVanillaSliding;
            bool inContact = Time.fixedTime - state.LastBodyHitTime < cfg.BodyHitNoRestoreTime
                             || BodyContacts.InContact(__instance);

            // Speed above the base cap that the game's own drag shaved off is restored,
            // so momentum earned from a lateral push is not lost the tick after.
            if (!braking && !inContact && previousSpeed > baseCap && movingForward
                && speed < previousSpeed - 0.05f && speed > 1.5f)
            {
                Vector3 previousDir = previousFlat.normalized;
                Vector3 currentDir = flatVel.normalized;
                if (Vector3.Dot(currentDir, previousDir) > 0.85f)
                {
                    flatVel = currentDir * previousSpeed;
                    speed = previousSpeed;
                }
            }

            // Last tick's lateral injection, seen from this tick's facing, has a forward
            // component once the skater has turned. Take it back out so it is not
            // mistaken for forward speed.
            float injectedForward = Vector3.Dot(state.LastInjected, forward);
            float moveY = __state.RawMove.y;
            if (moveY >= 0f)
            {
                if (injectedForward > 0.0001f) flatVel -= forward * injectedForward;
            }
            else if (injectedForward < -0.0001f)
            {
                flatVel -= forward * injectedForward;
            }

            bool driving = !__state.IsCarving && !__state.IsVanillaSliding && Mathf.Abs(moveY) > 0.01f;

            if (driving && !sprinting)
            {
                float along = Vector3.Dot(flatVel, forward) * Mathf.Sign(moveY);
                if (along < -0.2f)
                {
                    // Input opposes travel: brake harder than the game does.
                    float brake = accel * cfg.DirectionalBrakeMultiplier * Mathf.Abs(moveY);
                    flatVel += forward * (brake * Mathf.Sign(moveY)) * dt;
                }
                else if (along >= -0.5f && along < baseCap)
                {
                    // Explosive start: extra push that fades as speed nears the cap.
                    float curve = moveY > 0f ? cfg.SkaterForwardCurve : cfg.SkaterBackwardCurve;
                    float fraction = Mathf.Clamp01(Mathf.Max(0f, along) / baseCap);
                    float startMultiplier = state.TimeSinceSlide < 0.6f ? 1f : cfg.ExplosiveStartMultiplier;
                    float extra = accel * (startMultiplier - 1f) * Mathf.Pow(1f - fraction, curve) * Mathf.Abs(moveY);
                    flatVel += forward * (extra * Mathf.Sign(moveY)) * dt;
                }
            }

            if (driving && sprinting)
            {
                float along = Vector3.Dot(flatVel, forward) * Mathf.Sign(moveY);
                if (along >= -0.5f && along < sprintCap)
                {
                    float curve = moveY > 0f ? cfg.SkaterForwardCurve : cfg.SkaterBackwardCurve;
                    float fraction = Mathf.Clamp01(Mathf.Max(0f, along) / sprintCap);
                    float extra = accel * (cfg.SprintAccelBoostMultiplier - 1f) * Mathf.Pow(1f - fraction, curve) * Mathf.Abs(moveY);
                    flatVel += forward * (extra * Mathf.Sign(moveY)) * dt;
                }
                if (moveY > 0f && cfg.SprintOverspeedBoost > 0f)
                {
                    float forwardSpeed = Vector3.Dot(flatVel, forward);
                    if (forwardSpeed >= baseCap - 0.25f && forwardSpeed < sprintCap)
                        flatVel += forward * Mathf.Min(cfg.SprintOverspeedBoost * moveY * dt, sprintCap - forwardSpeed);
                }
                if (staminaDue)
                    __instance.SetStamina(Mathf.Min(1f, __instance.Stamina + cfg.SprintStaminaRefundRate * dt * staminaScale));
            }

            // Sprinting on lateral keys alone earns the same refund.
            if (sprinting && !driving && (__state.Left || __state.Right)
                && !__state.IsCarving && !__state.IsVanillaSliding && staminaDue)
            {
                __instance.SetStamina(Mathf.Min(1f, __instance.Stamina + cfg.SprintStaminaRefundRate * dt * staminaScale));
            }

            // Just out of a slide: forward speed may not grow faster than plain
            // acceleration allows, so a slide cannot be used to slingshot.
            if (state.TimeSinceSlide < 0.4f)
            {
                float forwardSpeed = Vector3.Dot(flatVel, forward);
                float previousForward = Vector3.Dot(previous, forward);
                if (forwardSpeed > 0.2f && forwardSpeed > previousForward)
                {
                    float allowed = previousForward + accel * dt;
                    if (forwardSpeed > allowed) flatVel -= forward * (forwardSpeed - allowed);
                }
            }

            float speedBeforeLateral = flatVel.magnitude;
            float lateralMax = movingForward ? cfg.ForwardMaxLateralSpeed : cfg.BackwardMaxLateralSpeed;
            float lateralAccel = movingForward ? cfg.ForwardLateralAcceleration : cfg.BackwardLateralAcceleration;
            float charge = Mathf.Clamp01(state.LateralChargeTime / Mathf.Max(0.01f, cfg.LateralChargeSeconds));
            float lateralLimit = Mathf.Max(lateralMax * Mathf.Lerp(1f, cfg.LateralChargedSpeedMultiplier, charge), speedBeforeLateral);

            float latSpeed = __state.LatSpeed;
            float forwardGain = 0f;

            if (__state.IsVanillaSliding)
            {
                // An ordinary slide is the game's business; nothing is injected.
                state.LastInjected = Vector3.zero;
            }
            else
            {
                float push = (__state.Right ? 1f : 0f) - (__state.Left ? 1f : 0f);
                bool pushing = Mathf.Abs(push) > 0.01f;

                int holdDirection = push < -0.01f ? -1 : (push > 0.01f ? 1 : 0);
                if (holdDirection != 0 && holdDirection == state.LateralHoldDirection)
                    state.LateralChargeTime = Mathf.Min(cfg.LateralChargeSeconds, state.LateralChargeTime + dt);
                else
                    state.LateralChargeTime = 0f;
                state.LateralHoldDirection = holdDirection;

                if (pushing) state.ResidualThrust = push;
                else state.ResidualThrust = Mathf.MoveTowards(state.ResidualThrust, 0f, dt * cfg.ResidualPushDecay);
                float thrust = state.ResidualThrust;

                if (__state.IsCarving)
                {
                    // Carve: sideways speed is shed almost at once, part of it becoming
                    // forward speed, and the skater turns harder.
                    movement.TurnMultiplier = turnMultiplier * cfg.PowerStanceTurnBoost;
                    float before = Mathf.Abs(latSpeed);
                    latSpeed *= Mathf.Exp(-250f * dt);
                    forwardGain += Mathf.Max(0f, before - Mathf.Abs(latSpeed)) * cfg.LateralToForwardTransfer;
                    if (staminaDue)
                    {
                        __instance.SetStamina(Mathf.Max(0f, __instance.Stamina
                            - cfg.PowerStanceStaminaDrain * (1f + movement.NormalizedMaximumSpeed) * dt * staminaScale));
                    }
                }
                else if (Mathf.Abs(thrust) > 0.01f && __instance.Stamina > 0.05f)
                {
                    // Lateral push, live (key held) or residual (just released).
                    movement.TurnMultiplier = turnMultiplier;
                    float travelSign = Mathf.Abs(latSpeed) > 0.1f ? Mathf.Sign(latSpeed) : 0f;
                    if (pushing && staminaDue)
                    {
                        // Pushing against the way you are already sliding costs more, and
                        // so does pushing while above base speed.
                        float drain = cfg.BaseStaminaDrain * (1f + Mathf.Abs(push - travelSign) * cfg.TransitionTaxMultiplier);
                        float overBase = Mathf.Clamp01(Mathf.Max(0f, speedBeforeLateral - baseForward) / 3f);
                        drain *= 1f + overBase * overBase;
                        __instance.SetStamina(Mathf.Max(0f, __instance.Stamina - drain * dt * staminaScale));
                    }

                    float pushAccel = lateralAccel
                        * Mathf.Pow(1f - Mathf.Clamp01(latSpeed * Mathf.Sign(thrust) / lateralLimit), cfg.AccelerationCurve)
                        * Mathf.Abs(thrust);

                    bool withTravel = latSpeed * Mathf.Sign(thrust) > 0f;
                    if (sprinting && Mathf.Abs(latSpeed) >= baseCap - 0.25f && withTravel)
                        pushAccel = Mathf.Min(pushAccel, cfg.SprintLateralBandAccel * Mathf.Abs(thrust));
                    else if (!sprinting && Mathf.Abs(latSpeed) >= baseCap && withTravel)
                        pushAccel = 0f;

                    if (pushing)
                    {
                        latSpeed = Mathf.Abs(latSpeed) > lateralLimit
                            ? latSpeed * Mathf.Exp(-cfg.HighSpeedGlideFriction * dt)
                            : Mathf.MoveTowards(latSpeed, Mathf.Sign(thrust) * lateralLimit, pushAccel * dt);
                    }
                    else
                    {
                        latSpeed += Mathf.Sign(thrust) * pushAccel * dt;
                        float before = Mathf.Abs(latSpeed);
                        latSpeed *= Mathf.Exp(-GlideFriction(cfg, latSpeed, lateralLimit) * dt);
                        forwardGain += Mathf.Max(0f, before - Mathf.Abs(latSpeed)) * cfg.LateralToForwardTransfer;
                        latSpeed = Mathf.Clamp(latSpeed, -lateralLimit, lateralLimit);
                    }
                }
                else
                {
                    // Coasting: sideways speed glides off, feeding a little forward.
                    movement.TurnMultiplier = turnMultiplier;
                    float before = Mathf.Abs(latSpeed);
                    latSpeed *= Mathf.Exp(-GlideFriction(cfg, latSpeed, lateralLimit) * dt);
                    forwardGain += Mathf.Max(0f, before - Mathf.Abs(latSpeed)) * cfg.LateralToForwardTransfer;
                }

                if (!sprinting && !__state.IsCarving && Mathf.Abs(latSpeed) > baseCap)
                    latSpeed = Mathf.MoveTowards(latSpeed, Mathf.Sign(latSpeed) * baseCap, cfg.SprintLateralCoastBleed * dt);

                flatVel -= right * Vector3.Dot(flatVel, right);
                flatVel += right * latSpeed;
                if (forwardGain > 0f)
                {
                    float forwardSpeed = Vector3.Dot(flatVel, forward);
                    if (Mathf.Abs(forwardSpeed) > 0.5f)
                        flatVel += forward * forwardGain * Mathf.Sign(forwardSpeed);
                }
                state.LastInjected = right * latSpeed;
            }

            // --- speed caps ---
            float speedNow = flatVel.magnitude;
            state.RecentPeakSpeed = Mathf.Max(speedBeforeLateral,
                Mathf.MoveTowards(state.RecentPeakSpeed, baseCap, cfg.SprintCoastBleedRate * dt));

            float lateralCap = baseCap;
            if (sprinting && (__state.Left || __state.Right))
                lateralCap = Mathf.Max(baseCap, sprintCap - Mathf.Max(0f, cfg.SprintLateralBelowForward));

            float totalCap = Mathf.Max(lateralCap, state.RecentPeakSpeed);
            if (speedNow > totalCap && speedNow > 0.1f)
                flatVel = flatVel / speedNow * totalCap;
            if (lateralCap > baseCap)
                state.RecentPeakSpeed = Mathf.Max(state.RecentPeakSpeed, Mathf.Min(flatVel.magnitude, lateralCap));

            if (sprinting && flatVel.magnitude > sprintCap && !braking)
                flatVel = flatVel.normalized * Mathf.MoveTowards(flatVel.magnitude, sprintCap, cfg.SprintCoastBleedRate * dt);
            if (!sprinting && flatVel.magnitude > baseCap && !braking)
                flatVel = flatVel.normalized * Mathf.MoveTowards(flatVel.magnitude, baseCap, cfg.SprintCoastBleedRate * dt);
            if (flatVel.magnitude > cfg.GlobalMaxGroundSpeed)
                flatVel = flatVel.normalized * cfg.GlobalMaxGroundSpeed;

            // --- separation ---
            float backwardTop = sprinting ? sprintForward * cfg.BackwardTopFraction
                                          : baseForward * cfg.BackwardTopFractionNormal;
            float moveCap;
            if (moveY < -0.1f) moveCap = backwardTop;
            else if (Mathf.Abs(moveY) <= 0.1f && (__state.Left || __state.Right)) moveCap = lateralCap;
            else moveCap = sprinting ? sprintCap : baseCap;

            Separation.FirstMover(__instance, state, ref flatVel, __state.RawMove, __state.Left, __state.Right,
                sprinting, forward, right, moveCap);
            if (!__state.IsCarving && !__state.IsVanillaSliding)
            {
                Separation.Escape(__instance, ref flatVel, __state.RawMove, __state.Left, __state.Right,
                    forward, right, moveCap, staminaDue, staminaScale);
            }

            // --- backward skating ---
            if (!braking && cfg.BackwardTopFraction > 0f)
            {
                float backwardSpeed = -Vector3.Dot(flatVel, forward);
                bool backing = !__state.IsCarving && !__state.IsVanillaSliding;

                if (moveY < -0.1f && backing && backwardSpeed > -0.5f && backwardSpeed < backwardTop
                    && cfg.BackwardAccelBoost > 0f)
                {
                    // Extra push through the top half of the backward speed range.
                    float ramp = Mathf.Clamp01((backwardSpeed - 0.25f * backwardTop) / Mathf.Max(0.01f, 0.25f * backwardTop));
                    float boost = Mathf.Min(cfg.BackwardAccelBoost * ramp * Mathf.Abs(moveY) * dt,
                                            backwardTop - Mathf.Max(0f, backwardSpeed));
                    flatVel -= forward * boost;
                    backwardSpeed += boost;
                }

                if (backwardSpeed > backwardTop)
                {
                    // Over the backward cap: bleed back to it. While the player is still
                    // holding back, the game keeps accelerating, so that is cancelled too.
                    float gameAccel = 0f;
                    if (moveY < -0.05f && backing)
                    {
                        float total = flatVel.magnitude;
                        if (!sprinting)
                            gameAccel = total < baseBackward ? backwardAccel : 0f;
                        else if (total < sprintBackward)
                            gameAccel = total < baseForward
                                ? Get(R_BackwardsSprintAcceleration, movement, 2f)
                                : Get(R_BackwardsSprintOverspeedAcceleration, movement, 1f);
                    }
                    float bled = Mathf.MoveTowards(backwardSpeed, backwardTop, (cfg.BackwardOverCapBleed + gameAccel) * dt);
                    flatVel += forward * (backwardSpeed - bled);
                }
            }

            rigidbody.linearVelocity = new Vector3(flatVel.x, velocity.y, flatVel.z);
            __instance.SetSpeed(flatVel.magnitude);
            state.LastFrameVelocity = rigidbody.linearVelocity;

            if (staminaDue) state.StaminaTick = 0;
        }

        private static float GlideFriction(CompetitiveAdjustments.CompetitiveSkatingConfig cfg, float latSpeed, float lateralLimit) =>
            Mathf.Lerp(cfg.LowSpeedGlideFriction, cfg.HighSpeedGlideFriction, Mathf.Clamp01(Mathf.Abs(latSpeed) / lateralLimit));
    }
}
