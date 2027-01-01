// ServerConfig.cs
// Unified server-side configuration for CompetitiveAdjustments.
// Nested JSON: { "ConfigVersion": 12, "Dashfall": { ... }, "CompAdjust": { ... }, "CompTweaks": { ... },
//                "CompetitiveSkating": { ... } }
// Uses JsonUtility with comment-stripping (DashFall pattern).

using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CompetitiveAdjustments {
    [Serializable]
    public class DashfallConfig {
        public bool EnableDebugLogs = false;

        // --- Dash Settings ---
        public bool EnableGoalieScaling = true;
        public float GoalieDashForceScale = 0.7f;
        public float GoalieDashStaminaScale = 0.6f;
        public float GoalieBaseStandingDashCooldown = 0.2f;

        // --- Dive Settings ---
        public float DiveVelocity = 1.5f;
        public float DiveTorque = 12.1f;
        public float MinStaminaForDive_Skater = 0.7f;
        public float DiveAutoClearIfNoFallSeconds = 1.0f;
        public float MinAxis = 0.350f;
        public bool EnableDiveFallenDrag = true;
        public float DiveFallenDragAmount = 0.5f;

        // --- Slide / Twist Settings ---
        public float SlideInfluenceForce = 100.0f;
        public float SlideInfluenceMaxSpeed = 4.47f;
        public float SlideInfluenceStaminaCostPerSecond = 0f;
        public float SlideInfluenceMinStamina = 0.0f;
        public float SlideTwistForceScale = 1.0f;

        // --- Feature Flags ---
        // SkaterDashEnabled used to sit here. The skater dash itself was already dead
        // (DashFallGameMod.OnClientAction ignores dashleft/dashright outright), so the
        // flag only ever set a wire bit nothing acted on. Removing the field is safe for
        // existing files: JsonUtility ignores JSON keys with no matching field, so an old
        // ServerConfig.json carrying "SkaterDashEnabled" still loads.
        public bool SkaterDiveEnabled = true;
        public bool EnableTwistWhileSliding = true;
        public bool EnableSlideInfluence = true;
        public bool GoalieDiveEnabled = true;
        public bool GoalieTwistWhileSlidingEnabled = false;
        public bool GoalieSlideInfluenceEnabled = false;
        public bool GoalieStandingDashEnabled = true;
        public bool GoalieDashExtendEnabled = true;
        public float GoalieDashExtendMinSpeedForExtend = 1f;
        public float GoalieDashExtendMaxSpeedForExtend = 2f;
        public float GoalieDashExtendCurvePower = 1.5f;
        public bool GoalieStancesEnabled = true;
        public bool GoalieSlidingReachReduction = false;
        public float GoalieSlidingReachScale = 0.75f; // default reach scale when sliding

    }

    [Serializable]
    public class CompAdjustConfig {
        public bool SprintShoulderTrailEnabled = true;
        public bool EnableGoalNetTweaks = false;
        public float GoalThicknessScale = 1f;
        public float GoalSizeScaleX = 1f;
        public float GoalSizeScaleY = 1f;
        public float GoalSizeScaleZ = 1f;
        public float GoalBackOffset = 0f;
        // GoalFrameRot/Offset/Scale (aligned the removed bundled frame prefab) and
        // SpawnFitInset (retired with the bundled arena prefab) were dropped in
        // ConfigVersion 23. JsonUtility ignores those keys in older files.
        public bool EnableArenaTweaks = false;
        // Arena scale axes are WORLD axes, and have been since ConfigVersion 16.
        // Before that Y and Z were swapped: ArenaScaleY drove world Z and ArenaScaleZ
        // drove world Y, inherited from a bundled arena prefab that was rotated 90
        // degrees so its local Z pointed up. That prefab is gone, the swap outlived its
        // reason, and it confused every consumer that met it. Existing configs are
        // migrated by swapping the two values on load, so a rink keeps its shape.
        public float ArenaScaleX = 1f;   // world X, rink width
        // World Y, rink height. Scales for REAL, not just visually: the boards, glass and
        // ceiling colliders grow with it, and so does everything else under the level
        // root, the goals included. Turn GoalSizeScaleY down to compensate if a tall
        // arena leaves the nets stretched.
        public float ArenaScaleY = 1f;
        public float ArenaScaleZ = 1f;   // world Z, rink length
        public float ArenaOffsetX = 0f;
        public float ArenaOffsetY = 0.0108f;
        public float ArenaOffsetZ = 0f;

        // --- End-zone glass ramp ---
        // Taller glass behind the nets, as in an NHL rink. Stretches the glass ONLY:
        // the boards, goals and ceiling stay where ArenaScaleY put them. The glass keeps
        // its normal height from centre ice out to the ramp start, rises in a straight
        // line from there, and is EndGlassExtraHeight taller at the ramp end. Both ends
        // of the rink get it. Needs EnableArenaTweaks. See src/ArenaEndGlass.cs.
        //
        // How much taller the glass is at the end boards, in world units (the same units
        // as ArenaOffsetY, applied after ArenaScaleY). The rink is not built to
        // real-world scale, so 2 ft is not simply 0.61: judge it against the glass
        // height the log prints ("End glass: ... glass y a..b").
        //
        // 0 IS THE OFF SWITCH, and the only one. At 0 the feature does not run at all:
        // the glass, its dividers and the barrier collider are left exactly as they
        // are, and nothing extra is sent to clients. The two positions below do nothing
        // while this is 0, whatever they are set to.
        public float EndGlassExtraHeight = 0f;
        // Where the rise begins and where it is complete, as distances from centre ice
        // along the length of a VANILLA rink. They scale with ArenaScaleZ on their own,
        // so use the same numbers you would for an unscaled rink (the Ruleset mod's
        // faceoff dot Z, for instance). The defaults are measured on the stock rink.
        // 0 means work it out instead: the end is the end boards, and the start is 69%
        // of the way there, which is where the end-zone faceoff dots sit on an NHL sheet.
        public float EndGlassRampStartZ = 29.1f;
        public float EndGlassRampEndZ = 30.4f;

        // --- Free Blade ---
        public bool FreeBladeEnabled = false;
        // Stops a blade that has been turned past the vanilla range from sinking into the
        // ice: the stick is raised just far enough that the lowest point of the blade
        // rests on the surface (toe down, heel up).  A blade inside the vanilla range is
        // never touched, so stock stick handling is unchanged; the correction comes in
        // over the first two steps past that range.  Server only, and inert unless
        // FreeBlade is on.  See src/FreeBladeIceClearance.cs.
        public bool FreeBladeKeepAboveIce = false;
        // Extra gap kept between the blade and the ice, in world units (-0.1 to 0.1).  The
        // lift is worked out from the blade's collision shape; raise this by a
        // centimetre or so (0.01) if the drawn blade still shows a sliver in the ice.
        public float FreeBladeIceClearance = -0.08f;

        // --- Custom blades (CurvedStick's longer, curved blade) ---
        // A blade another mod has made longer or reshaped dips further into the ice than
        // the game's own when it is turned, inside the vanilla range too.  With this on,
        // such a blade is never deeper in the ice than the stock blade of the same stick
        // would be in the same pose: the stick is raised by the difference.  A stick that
        // still has the game's own blade is never touched, so this is inert without such
        // a mod.  Server only, and independent of FreeBlade.  See
        // src/FreeBladeIceClearance.cs.
        public bool CustomBladeKeepAboveIce = true;
        // Extra height for a custom blade, in world units (-0.1 to 0.1).  0 holds it as
        // deep as the stock blade would be; raise it by a centimetre or so (0.01) if the
        // drawn blade still shows in the ice, lower it to let the blade sink further.
        public float CustomBladeIceClearance = 0;
        // The game puts a fixed point of the stick at the end of its reach and never
        // looks at the blade, so a blade another mod has made longer reaches further by
        // what was added.  With this on, such a stick is held back along its blade by how
        // far its toe stands out past the stock blade's toe: every blade length reaches
        // exactly as far as the stock blade, and the added length lies toward the player.
        // Measured from the colliders, so there is no length to set.  A stick that still
        // has the game's own blade is never touched.  Server only.  See
        // src/FreeBladeIceClearance.cs.
        public bool CustomBladeEqualReach = true;
        // Lets players change the length of their blade from the CURVE tab of the F4
        // panel (CurvedStick's blade length, 0 to 15 percent longer).  Off, the blade
        // length section of that tab is greyed out and cannot be changed there, and
        // SAVE & APPLY and RESET CURVE leave the length as it is.  Only the tab is gated:
        // CurvedStick's own /bladelength command is not this mod's to switch off.  Sent
        // to clients with the feature flags.
        public bool CurvedStickBladeLengthEnabled = false;

        // --- Stick Spin Fatigue ---
        // A speed limit on the blade that a player earns by spinning it, aimed at the
        // free spinning (bearing) mouse wheels that can hold the blade at full speed
        // indefinitely.  See src/StickSpinFatigue.cs.
        //
        // On by default, and inert on its own: it does nothing unless FreeBlade is on,
        // and the default trigger asks for 57.6 scroll steps per second sustained for
        // half a second, which a notched wheel cannot produce.  Set Enabled to false to
        // take it out entirely.
        public bool StickSpinFatigueEnabled = true;
        // How far the blade must turn one way to count as a revolution, in degrees, and
        // how quickly it has to get there to count as a fast one.  One unit of blade
        // angle is 12.5 degrees on the stock stick, so 360 degrees is 28.8 scroll steps.
        public float StickSpinFatigueRotationDegrees = 360f;
        public float StickSpinFatigueWindowSeconds = 0.5f;
        // How long the slowdown lasts, measured from the last fast revolution.
        public float StickSpinFatigueSlowSeconds = 1f;
        // Top blade speed while slowed, in degrees per second, at one stack.  Each
        // further stack multiplies it by StackFactor, so the defaults give 360, 216,
        // 130 and 78 degrees per second.  A revolution per second at one stack is still
        // brisk; it is half of what the default trigger demands.
        public float StickSpinFatigueLimitDegreesPerSecond = 360f;
        public float StickSpinFatigueStackFactor = 0.6f;
        public int StickSpinFatigueMaxStacks = 4;
        // Quiet time after the slowdown ends before the stacks clear.
        public float StickSpinFatigueRecoverySeconds = 1.5f;
        // Re-apply the limit on the server, to the value each client asks it to relay,
        // so a client running without the limiter gains nothing by it.  The server runs
        // a looser cap than the client does, and an honest client has already throttled
        // itself, so this should never be the half that bites.  Turn it off to leave the
        // rule entirely to the clients.
        public bool StickSpinFatigueServerEnforced = true;

        // --- High Sticking ---
        // Lets a player raise their own stick past the vanilla limit: once the stick is
        // above ActivateAngle, the limit opens up to MaxAngle. Nothing to do with Slash
        // below, which is about one stick moving another.
        public bool HighStickingEnabled = false;
        public float HighStickingActivateAngle = -20f;
        public float HighStickingMaxAngle = -80f;

        // --- Slash ---
        // How much one stick can move another, by where along the shaft it is hit. See
        // src/Slash.cs. Positions are fractions of the stick's length measured from the
        // knob (0) to the tip of the blade (1).
        //
        // A stick hit between the knob and SlashImmovableUntil is not moved at all. From
        // there the hit counts for more and more, in a straight line, until
        // SlashVanillaFrom, and from that point to the blade collisions are vanilla.
        // SlashImmovableUntil wins if the two overlap: at 1.0 the whole stick is
        // immovable whatever SlashVanillaFrom says.
        // Named for what the player experiences: with slashing disabled (true), a stick
        // cannot be knocked about by its upper half, per the two fractions below. False
        // is vanilla, where a stick can be slashed anywhere along its length.
        public bool SlashDisabled = false;
        public float SlashImmovableUntil = 0.25f;
        public float SlashVanillaFrom = 0.62f;
        // True: the vanilla part of a stick is its blade and nothing else.  Where each
        // stick's own blade starts is measured from its colliders and used in place of
        // SlashVanillaFrom, so the whole shaft down to the blade gives way to a stick
        // pushed hard enough against it, less and less easily toward the blade, and
        // only the blade blocks another stick the way it does in vanilla.  It follows
        // the stick: a goalie stick, or a blade another mod has made longer, each get
        // their own.  A stick whose blade cannot be found uses SlashVanillaFrom.
        // False: SlashVanillaFrom is used for every stick, as before.  Only read while
        // SlashDisabled is true.  DebugSlashTrace logs where each stick's blade starts.
        public bool SlashVanillaFromBlade = true;
        // True: above the vanilla part, two sticks pushed into each other hard enough go
        // through each other.  How hard is SlashPassThroughPush, in metres: how far the
        // two players' aims would drive the sticks through each other at the place they
        // touch.  A stick held 0.5 m short of where its player aims it by a stick that
        // is where ITS player aims it is pushed 0.5 m.  Once two sticks start to pass
        // they keep passing until they no longer overlap.  A stick touched on its
        // vanilla part (its blade, with SlashVanillaFromBlade) never passes.  Raise
        // the distance to make sticks hold harder, lower it to let them through
        // sooner; 0.05 is the least.  False: sticks never pass, and two sticks that
        // meet at the same height lock as they do in vanilla.  Only read while
        // SlashDisabled is true.
        public bool SlashPassThrough = true;
        public float SlashPassThroughPush = 0.5f;
        // Second line of defence for the immovable part. Scaling the contact does not
        // always hold (a hard hit can still move the stick), so after each physics step
        // a stick that was touched only by another stick on its immovable part is put
        // back where its own motion would have had it. A step in which it also touched
        // the ice, the boards, the puck or a body is left alone. False leaves the
        // contact rule on its own, as before. Only read while SlashDisabled is true.
        public bool SlashPutBack = true;

        // --- Stick Body Collision ---
        public bool StickBodyCollision = false;
        // Only meaningful while StickBodyCollision is on.  When true, a goalie's stick no
        // longer collides with any other player's body (skaters or the other goalie).
        // Skater sticks keep colliding with bodies as StickBodyCollision dictates, and
        // skater sticks still collide with the goalie's body.  Server-side physics only,
        // so it is not part of the client sync package.
        public bool DisableGoalieStickBodyCollision = true;
        // Only meaningful while StickBodyCollision is on.  Whether sticks collide with a
        // goalie's leg pads.  True: they do, like the rest of the body.  False: a stick
        // passes through the pads and only meets the goalie's body.
        //
        // The pads need a switch of their own because StickBodyCollision opens the stick
        // layer against ONE body layer (which one depends on ThinSkaterBodies), so
        // whether the pads were hit came down to the layer they happen to be on.  This
        // is set on the pad colliders themselves and does not depend on that.  A
        // goalie's own stick never collides with their own pads, and
        // DisableGoalieStickBodyCollision still keeps a goalie's stick off the other
        // goalie's pads.  Server-side physics only, not synced.
        public bool StickPadCollision = false;

        // --- Stick Unstuck ---
        // The stuck-stick release described at StickStuckDistance above.  Its own
        // toggle, independent of StickBodyCollision: either can be on without the
        // other.  A config file from before this field existed inherits its
        // StickBodyCollision value, which is what the feature was gated on until then
        // (see ParseConfig).
        public bool StickUnstuck = false;
        // Only meaningful while StickUnstuck (above) is on.  A stick held back by a body,
        // a net or the boards can be dragged away from its own player.  Once it is
        // further than StickStuckDistance (m) from its player's body it counts as stuck
        // and passes through everything, until it is back within StickUnstuckDistance
        // (m), where its normal collisions are restored.  Keep the unstuck distance
        // below the stuck one, or a stick at the edge flips between the two every tick;
        // a larger unstuck distance is read as equal to the stuck one.
        //
        // The distance is from the stick's origin, which is near the blade end, to the
        // body's origin.  0 for either means "work it out": the server measures how far
        // this kind of stick is held from the body at any aim (2.64 m for a skater's
        // stick) and puts the stuck distance 0.05 m past that and the unstuck one
        // 0.20 m under it (2.69 and 2.44).  The result, and the measured range to pick numbers of your
        // own from, is one [StickUnstuck] line in the server log per kind of stick.
        // See StickUnstuckRange.cs, and StickBladeUnstuckDistance below for the other
        // half of coming back on.
        public float StickStuckDistance = 2.68f;
        public float StickUnstuckDistance = 2.45f;
        // Only meaningful while StickUnstuck is on.  A stick nothing is touching goes
        // past its normal range on its own: it trails a moving player, and a fast swing
        // carries it on.  With this on, a stick (or its shaft, below) only counts as
        // stuck while something other than the puck, the ice or its own player is
        // touching it, so normal movement cannot register and the distances can sit
        // close to the stick's range.  Past StickStuckDistance touching is enough.  The
        // two measures below, which act much closer in, also want the contact to have
        // lasted StickUnstuckContactTime seconds without a break, so a swing that clips
        // something on its way does not count.  A stick 0.95 m past the stuck distance
        // counts as stuck whatever touches it.  Off: distance alone decides, and a
        // distance left at 0 is then worked out with about a metre of margin instead.
        // Server-side, not synced.  See StickUnstuckContact.cs.
        public bool StickUnstuckNeedsContact = true;
        public float StickUnstuckContactTime = 0.1f;
        // Only meaningful while StickUnstuck and StickUnstuckNeedsContact are on.  Off
        // by default: an optional second measure for the rule above.  Distance to the
        // body only says a stick is caught once it is further out than a stick ever is,
        // so a blade taken from close in had a long way to go.  With this on the whole
        // stick is also let go once the blade handle (the point the game holds the blade
        // by) is StickBladeStuckDistance (m) further from its player's body than the
        // point the game is pulling it to, while something that is not another stick
        // has been holding the stick as described above.  A stick pressed against
        // something, outward or sideways, is not further out than it is being pulled
        // to and does not count; one being carried off, or hooked round something and
        // pulled in, does.  Another stick on the blade is a stick check and does not
        // count.  0 for the distance is the default shown.  Server-side, not synced.
        public bool StickBladeUnstuck = false;
        public float StickBladeStuckDistance = 1f;
        // Used whenever StickUnstuck is on, whichever way the stick was let go.  A stick
        // that has been let go gets its collisions back once it is inside
        // StickUnstuckDistance AND its blade handle is within this distance (m) of where
        // the game is holding it.  Without the second part a stick was switched back on
        // a tick after it was let go, still at whatever had caught it, and was caught
        // again at once.  A stick that is back at its target and no further from its
        // player than it is being held comes back on even outside StickUnstuckDistance,
        // so an unstuck distance under the stick's range no longer keeps a stick held
        // at full reach switched off.  Either way the collisions also wait until no
        // part of the stick is still inside something it would collide with, for
        // 1.5 s at most.  Keep it above 0.35, which is how far a stick trails its
        // target at a sprint, or the stick stays off while its player skates.  0 is the
        // default shown.  Server-side, not synced.
        public float StickBladeUnstuckDistance = 0.5f;
        // Only meaningful while StickUnstuck is on.  The same for the other end of the
        // stick.  The rule above only sees the blade end, so a stick whose shaft is
        // carried off by a body, a net or another stick while its blade stays in range
        // never trips it.  With this on, once the shaft handle (where the hands hold the
        // stick) is further than StickShaftStuckDistance (m) from where the game is
        // holding it, and something is holding the shaft as described above, the shaft
        // alone passes through everything until the handle is back within
        // StickShaftUnstuckDistance (m) of that point.  The blade keeps colliding
        // throughout, so it still plays the puck.
        //
        // These two are measured from the shaft's target and not from the body: the
        // knob is normally up to 2.8 m from the body when the stick is pulled in, so
        // distance to the body says little here.  Lower the stuck distance to let a
        // caught shaft go sooner.  Keep the unstuck one above 0.35, which is how far a
        // stick trails its target at a sprint, or the shaft stays off while its player
        // skates.  0 for either is the default shown.  Server-side physics only, not
        // synced.  See StickShaftUnstuck.cs.
        public bool StickShaftUnstuck = true;
        public float StickShaftStuckDistance = 1f;
        public float StickShaftUnstuckDistance = 0.5f;

        // --- Stick flip fix ---
        // In the unmodded game a stick swung down hard can turn end for end for a
        // moment, knob out in front and blade at the skates.  The aim overshoots past
        // straight down, the point the blade is sent to crosses to the other side of
        // the aim pivot, and the pose the stick is pulled into turns round with it.
        // With this on, that point is never let closer than StickFlipFixMinDistance
        // (m) in front of the pivot, so it cannot cross.  At the steepest aim the game
        // allows it is 0.43 m in front, so the default 0.2 changes nothing until the
        // aim has overshot by about five degrees.  The distance is held between 0.05
        // and 0.4.  Server only.  False is vanilla.  See src/StickFlipFix.cs.
        public bool StickFlipFix = true;
        public float StickFlipFixMinDistance = 0.2f;

        // What a stick cannot push or turn: to the stick, that part of another player is
        // a wall. See src/StickOnBodyImmovable.cs. One switch each for a skater's body,
        // a goalie's body (leg pads excluded) and a goalie's leg pads. They do not
        // overlap, so turn on both goalie switches for the whole goalie. False is
        // vanilla, where a stick moves whatever it touches by their mass ratio.
        //
        // Sticks only touch bodies at all while StickBodyCollision is on, so these do
        // nothing without it.  Server-side physics only, not synced.
        public bool StickImmovableSkaters = false;
        public bool StickImmovableGoalies = false;
        public bool StickImmovableGoaliePads = false;

        // --- Ball Mode ---
        public bool BallMode = false;
    }

    [Serializable]
    public class CompTweaksConfig {
        // --- Movement ---
        public float TurnAccelerationBase = 1.5f;
        public float TurnBrakeAccelerationBase = 4.5f;
        public float TurnMaxSpeedBase = 1.3125f;
        public float TurnAccelerationScaling = 0f;
        public float TurnBrakeAccelerationScaling = 0f;
        public float TurnMaxSpeedScaling = 0f;
        public float TurnDrag = 3f;

        public float GoalieTurnAcceleration = 1.5f;
        public float GoalieTurnBrakeAcceleration = 4.5f;
        public float GoalieTurnMaxSpeed = 1.3125f;
        public float GoalieTurnDrag = 3f;

        public float MaxBackwardsSpeed = 7.5f;
        public float MaxBackwardsSprintSpeed = 8.75f;

        public float GoalieMaxForwardsSpeed = 5f;
        public float GoalieMaxForwardsSprintSpeed = 6.25f;
        public float GoalieMaxBackwardsSpeed = 5f;
        public float GoalieMaxBackwardsSprintSpeed = 6f;

        public float AngularForceMultiplier = 6f;

        public float ForwardsAccelerationBase = 2f;
        public float ForwardsSprintAccelerationBase = 4.75f;
        public float ForwardsAccelerationMin = 2f;
        public float ForwardsSprintAccelerationMin = 4.75f;

        public float BackwardsAccelerationBase = 1.8f;
        public float BackwardsAccelerationMin = 1.8f;
        public float BackwardsSprintAccelerationBase = 2f;
        public float BackwardsSprintAccelerationMin = 2f;

        public float ForwardsAccelerationScaling = 0;
        public float ForwardsSprintAccelerationScaling = 0;

        public float BackwardsAccelerationScaling = 0;
        public float BackwardsSprintAccelerationScaling = 0;

        public float MaxForwardsSpeed = 7.5f;
        public float MaxForwardsSprintSpeed = 8.75f;

        public float PostSlideTurnTime = 0f;
        public float PostSlideTurnMax = 1.3125f;
        public float PostSlideTurnAcceleration = 1.5f;
        public float PostSlideBrakeAcceleration = 4.5f;

        // --- Stamina ---
        public float StaminaRegenerationRate = 10f;
        public float SprintStaminaDrainRate = 1.4f;
        public float SprintStaminaDrainRateOffset = 0;
        public float JumpStaminaDrain = 0.125f;
        public float TwistStaminaDrain = 0.125f;
        public float DashStaminaDrain = 0.125f;

        public float GoalieStaminaRegenerationRate = 10f;
        public float GoalieSprintStaminaDrainRate = 1.4f;
        public float GoalieSprintStaminaDrainRateOffset = 0;
        public float GoalieJumpStaminaDrain = 0.125f;
        public float GoalieTwistStaminaDrain = 0.125f;
        public float GoalieDashStaminaDrain = 0.25f;
        // Up to B1231 the game rounded stamina down to the 1/255 step it replicates as
        // whenever that step changed, so every drain cost a whole number of steps, rounded
        // up. The beta keeps full precision, which makes sprint last about 10% longer at
        // the stock rate and small continuous drains far longer. True puts the B1231
        // arithmetic back, which is what every stamina value in this file was tuned on;
        // false is the beta's own. Read whether or not EnableCompTweaks is on.
        public bool LegacyStaminaRounding = false;
        // Only read while LegacyStaminaRounding is true. The B1231 rounding also slowed
        // recovery: a gain that crosses a step loses what it had above it, 2% at the stock
        // rate and a quarter or more at some StaminaRegenerationRate / FixedDeltaTime
        // pairs. True keeps that (B1231 exactly). False rounds drains only, so recovery
        // runs at the exact configured rate.
        public bool LegacyStaminaRecoveryRounding = false;

        // Diagnostic only, changes nothing in play. True makes the server log, per player,
        // every slide (crouch) input change, every tilt past the upright threshold, every
        // slip with what called it, and how long balance took to recover. For chasing a
        // crouch that is slow to stand back up. See CrouchTrace.cs.
        public bool DebugCrouchTrace = false;
        // Diagnostic only, changes nothing in play. True makes the server log the
        // regeneration rate each body is given (and the one it then really holds), and for
        // every stretch of recovery of a second or more how much stamina came back, in how
        // long, against what the rate should have added. For chasing a
        // StaminaRegenerationRate that seems to do nothing. See StaminaTrace.cs.
        public bool DebugStaminaTrace = false;
        // Diagnostic only, changes nothing in play. True makes the server log, each time a
        // player stops sprinting, the values the game moves that body on and then every
        // half second for four seconds the speed, and how much of its change the game's
        // own drag and acceleration account for. For chasing a skater that loses too much
        // speed after a sprint. See SpeedTrace.cs.
        public bool DebugSpeedTrace = false;
        // Diagnostic only, changes nothing in play. True makes the server log, while
        // SlashDisabled is on, how each stick was measured (once), and every five
        // seconds for a stick that was struck on its immovable part: in how many physics
        // steps it held, in how many it was moved anyway and by how much, and what the
        // put-back did about it. For chasing a stick that can still be slashed where it
        // should not move. See Slash.cs.
        public bool DebugSlashTrace = false;

        // B1231's PlayerBody.Server_Teleport took the stick along with the body (same
        // place, velocity zeroed, PID controllers reset). The beta has no teleport, so a
        // body that is moved directly (another mod placing players on a faceoff dot after
        // the respawn, for one) leaves its stick behind, and the stick's controller then
        // drags it across the rink at hundreds of metres per second. True: a stick is
        // moved with a body that teleports. Server only. See src/StickTeleportFollow.cs.
        public bool StickFollowsBodyTeleport = true;

        // When the server stalls for too long (the frame that respawns everyone for a
        // faceoff, for one), the simulated time it cannot make up is skipped: by the
        // game's frame pacer on a dedicated server, which runs one physics step per frame
        // and only catches up a limited backlog, and by Unity's per-frame cap on a listen
        // host. The time stamped on object updates falls that far behind real time for good.
        // Clients then run ahead of their newest data and draw every moving object, the
        // sticks above all, coasting past where it is, for 25 times as long as the time
        // skipped. True: the skipped time is put back on the stamp, so clients are in
        // step again on the first update after the stall. Nothing in the simulation
        // changes. Silent unless Dashfall.EnableDebugLogs is on, which logs each
        // correction as [SyncClock]. Server only. See src/SyncClockGuard.cs.
        public bool SyncClockCatchUp = true;

        // --- Player Body ---
        public float SlideTurnMultiplier = 2f;
        public float StopDrag = 2.5f;
        public float BalanceRecoveryTime = 5f;
        public float GoalieDashSpeedLimit = 100000f;
        public bool EnableGoalieMicrodash = false;
        public float MicrodashStamCostFraction = 0.75f;
        public bool EnableSmallerModels = false;
        // Body collider size, as a multiplier on the game's own radius (1 is vanilla).
        // "Torso" is the main capsule of the body and "Head" the sphere on the body's
        // root, not the torso and head meshes. These two are for SKATERS ONLY since
        // ConfigVersion 69 (53 on the branch without flex); before that they resized the
        // goalie's body as well.
        public float TorsoColliderRadiusFactor = 1f;
        public float HeadColliderRadiusFactor = 1f;
        // The same two multipliers for GOALIES ONLY. 1 is vanilla. A file from before
        // that version gets 1 here whatever the skater values were, so a goalie that
        // was resized by them goes back to the vanilla size until these are set.
        public float GoalieTorsoColliderRadiusFactor = 1f;
        public float GoalieHeadColliderRadiusFactor = 1f;
        public float PlayerColliderBounciness = 0.2f;
        public float SlideDrag = 0.1f;
        public float CenterSpawnOffset = 0f;
        public float TackleSpeedThreshold = 7.6f;
        public float TackleForceThreshold = 7f;
        public float TackleForceMultiplier = 0.3f;
        public bool ThinSkaterBodies = false;
        public float SkaterThinningFactor = 1f;
        public float ButterflyPadOffset = 0f;
        // Goalie leg pad size. Final scale = GoaliePadScale * (GoaliePadScaleX,
        // GoaliePadScaleY, GoaliePadScaleZ), multiplied onto the pad's own prefab
        // scale, so the axes are the pad model's local axes and all four at 1 is
        // vanilla. Each final axis is clamped to 0.1..4. The pad's underside is
        // held at its vanilla height above the ice, so a bigger pad grows up and
        // out rather than into the ice. See GoaliePadScale.cs.
        public float GoaliePadScale = 1f;
        public float GoaliePadScaleX = 1f;
        public float GoaliePadScaleY = 1f;
        public float GoaliePadScaleZ = 1f;
        // Goalie leg pad position, in metres, added to the pad in every pose
        // (standing, butterfly, extended). X is outward from the goalie's centre
        // line and mirrored per pad, so positive spreads the pads apart. Y is up
        // from the ice, Z is forward. Each is clamped to -1.5..1.5 and all three
        // at 0 is vanilla. Separate from ButterflyPadOffset, which only widens
        // the dropped poses; the two add up. See GoaliePadOffset.cs.
        public float GoaliePadOffsetX = 0f;
        public float GoaliePadOffsetY = 0f;
        public float GoaliePadOffsetZ = 0f;

        // Goalie blocker: a solid board on the stick hand, in front of the stick.
        // It stands upright and is fixed to the stick: its centre follows the stick
        // positioner's shaft target, the point the top of the stick is pulled
        // toward, and its face looks out square to the stick, forward with the
        // stick where it starts. Swing the stick round to the other side and the
        // board turns with it and ends up behind the stick, as a board strapped to
        // that hand would. Its collider is set up from the goalie's own leg pads
        // (layer, tag, physics material), so the puck and other sticks treat it as
        // a pad.
        // Sizes and offsets are metres in the BOARD's own axes. Size: X width, Y
        // height, Z thickness (keep this 0.1 or more, a thinner board lets a fast
        // puck through between two physics steps). Offset from the shaft target:
        // X along the stick's line over the ice, positive toward the knob and
        // negative toward the blade; Y up, negative lowers it; Z out of the face,
        // which is what puts the board in front of the stick.
        // GoalieBlockerTilt leans the board, in degrees, about its own face: a
        // positive number carries its top toward the blade's side (to the left,
        // for a goalie whose blade rests on the left), a negative one toward the
        // knob's. -90..90, 0 is dead upright.
        // Sizes are clamped to 0.02..1, offsets to -1.5..1.5. See
        // GoalieGloveBlocker.cs. The default is the NHL's largest legal blocker,
        // 8 by 15 inches (0.20 by 0.38 m), times 1.4: the game's goalie is built
        // larger than life and true size read as too small on it.
        public bool EnableGoalieBlocker = false;
        public float GoalieBlockerSizeX = 0.32f;
        public float GoalieBlockerSizeY = 0.52f;
        public float GoalieBlockerSizeZ = 0.12f;
        public float GoalieBlockerOffsetX = -0.4f;
        public float GoalieBlockerOffsetY = -0.18f;
        public float GoalieBlockerOffsetZ = 0.1f;
        public float GoalieBlockerTilt = 30f;

        // Goalie glove: a solid mitt on the other hand, which is the side the
        // stick's blade rests on. Independent of the blocker: either can be on
        // without the other. It is held out to that side of the goalie like a
        // hand, and stays on that side wherever the stick goes.
        // Sizes and offsets are metres in the GOALIE's axes. Size: X width, Y
        // height, Z thickness front to back. Offset: where the glove sits with
        // the stick at its starting aim. X outward from the goalie's centre line,
        // toward the glove's own side; Y up from the height of the stick
        // positioner's aim pivot; Z forward from the centre line.
        // From there the glove follows the stick's aim. Up and down: raising the
        // stick raises the glove, by GoalieGloveReachUp metres with the stick
        // lifted as far as it goes, and lowering the stick lowers it, by
        // GoalieGloveReachDown metres with the stick pulled all the way down.
        // Sideways, outward: aiming the stick further out to the glove's own side
        // than where it starts moves the glove straight out, by
        // GoalieGloveReachOut metres with the stick as far out as it goes. The
        // stick starts close to that limit, so this is a short push of the aim.
        // All three reaches are 0..1.5. Sideways, across: GoalieGloveSwing (0..1)
        // is the fraction of the stick's sweep toward the other side that the
        // glove's arm turns by, capped at 30 degrees whatever this is set to,
        // which is what keeps the glove on its side with the stick all the way
        // across. All four at 0 leave the glove at its offset whatever the stick
        // does.
        // The default size is an NHL catching glove, 18 inches from heel to tip
        // and about 9.5 across (0.46 by 0.24 m), times 1.1.
        public bool EnableGoalieGlove = false;
        public float GoalieGloveSizeX = 0.3f;
        public float GoalieGloveSizeY = 0.5f;
        public float GoalieGloveSizeZ = 0.14f;
        public float GoalieGloveOffsetX = 0.68f;
        public float GoalieGloveOffsetY = -0.05f;
        public float GoalieGloveOffsetZ = 0.30f;
        public float GoalieGloveSwing = 0.6f;
        public float GoalieGloveReachUp = 0.525f;
        public float GoalieGloveReachDown = 0.725f;
        public float GoalieGloveReachOut = 0.4f;

        // A puck off a goalie's leg pads, blocker or glove does not make the goalie
        // grunt. Vanilla grunts on every puck that hits any part of a player, pads
        // included, so a goalie grunts on every save. With this on, only a puck on
        // the goalie's body itself (torso, groin, head) grunts; body checks and
        // sticks are untouched. False is vanilla. Server-side only, not synced: the
        // server is what plays the grunt. See GoalieEquipmentGrunt.cs.
        public bool MuteGoalieEquipmentGrunt = false;

        // --- Puck ---
        public float PuckMaxSpeed = 30f;
        public float PuckStickTensorX = 0.006f;
        public float PuckStickTensorY = 0.002f;
        public float PuckStickTensorZ = 0.006f;
        public float PuckScale = 1f;
        // Per-axis multipliers applied on top of the uniform PuckScale. Final
        // localScale = PuckScale * (PuckScaleX, PuckScaleY, PuckScaleZ). The puck
        // is a flat disc: X/Z are the diameter, Y is the thickness. All default
        // to 1 so existing configs reproduce the old uniform behaviour.
        public float PuckScaleX = 1f;
        public float PuckScaleY = 1f;
        public float PuckScaleZ = 1f;
        public float PuckDrag = 0.3f;
        public float PuckMass = 0.375f;
        public bool RandomPuckDrop = false;
        public bool EnablePuckThroughBodies = false;
        public bool EnablePuckThroughGroin = false;
        public bool PuckDragSpeedDependence = false;
        public float PuckNominalSpeed = 20f;
        public float PuckDragFactor = 0.0014f;
        public bool PuckHeightDependentDrag = false;
        public float PuckHeightLimit = 2f;
        public float PuckHeightDragFactor = 0f;
        public float PuckChatSpeedMult = 1f;

        // --- Puck, extended (PuckModifier integration) ---
        // Everything below mirrors a field from PuckModifier's own preset JSON
        // format that had no existing home in this file. See
        // PuckPresetImporter.cs for the field-by-field mapping from that JSON
        // onto these, and Tweaks.PuckAdvancedPhysics.cs for the gravity
        // shaping, contact dampening, and launch cap this feeds — those are
        // NEW mechanics, ported from PuckModifier's own working
        // implementation rather than written fresh, specifically to avoid
        // re-discovering bugs that mod's own iteration history already found
        // and fixed once.
        //
        // Every numeric field here defaults to whatever value makes it a
        // total no-op against vanilla, matching this file's own existing
        // convention (PuckMaxSpeed=30, PuckStickTensor matching vanilla,
        // etc. are called out elsewhere in this codebase as no-ops at their
        // defaults) — a server that never imports a puck preset should see
        // ZERO behavior change from this section existing at all.

        // PuckDrag already covers LINEAR damping (Rigidbody.linearDamping —
        // see ApplyPuckPhysics). Nothing in this file sets angular damping
        // anywhere at all; this fills that gap. -1 = leave vanilla's own
        // Rigidbody default alone, same sentinel convention as the other
        // "leave vanilla alone" fields below.
        public float PuckAngularDrag = -1f;

        // "Free"/airborne inertia tensor — vanilla's own default is 0.002 on
        // every axis. ApplyPuckPhysics already sets stickTensor (the tensor
        // used WHILE touching a stick); this is the OTHER one, used whenever
        // the puck is not touching a stick, which nothing in this file
        // currently overrides at all.
        public float PuckStickFreeTensorX = 0.002f;
        public float PuckStickFreeTensorY = 0.002f;
        public float PuckStickFreeTensorZ = 0.002f;

        // Multiplier on Physics.gravity, airborne only — grounded is
        // deliberately excluded so this can never leak into ice-glide
        // friction (increased normal force -> increased friction
        // deceleration via F=mu*N), the same coupling bug PuckModifier's own
        // gravity patch was built to avoid. 1 = untouched, vanilla gravity.
        public float PuckGravityMultiplier = 1f;
        // Height (m) above the puck's own last-grounded position below which
        // GravityMultiplier ramps toward 1 (a low pass stays a low pass) and
        // above which it ramps toward its full configured value (a genuine
        // lofted chip actually arcs). See Tweaks.PuckAdvancedPhysics.cs.
        public float PuckGravityPassHeightThreshold = 0f;
        public float PuckGravityLoftHeightThreshold = 0.5f;

        // Quadratic (v^2) air resistance, airborne only, closed-form
        // integrated so it can never reverse or overshoot a puck's velocity
        // regardless of tick rate — see Tweaks.PuckAdvancedPhysics.cs for
        // why this is not just PuckDrag with a bigger number. 0 = off.
        public float PuckAirDrag = 0f;
        // Multiplies PuckAirDrag when the puck presents its flat face to its
        // own direction of travel rather than its edge. 1 = no difference
        // between edge-on and face-on flight.
        public float PuckFlatFaceDragFactor = 1f;

        // Friction coefficient for the puck's own ice/board contact material.
        // Applied via a PhysicsMaterial on IceCollider — see
        // ApplyPuckPhysics's own comment on why this cannot be a Rigidbody
        // property; the base game's own friction lives on the asset-bundle
        // collider material, not in code, the same fact CA's own README
        // already notes.
        public float PuckIceFriction = -1f;
        // Restitution for ice/board contact. -1 (rather than a real
        // restitution value like 0 or 1) is the "leave vanilla's own asset
        // material alone" sentinel — 0 is a fully valid, deliberately chosen
        // value (a puck that never bounces off the boards at all), so it
        // cannot ALSO mean "unset, don't touch this."
        public float PuckBounciness = -1f;
        // Separate restitution specifically for stick-on-puck contact,
        // independent of PuckBounciness — same -1 "leave alone" sentinel.
        // PuckModifier's own history is the reason these are split at all:
        // a single shared bounciness value made stick touches elastic
        // whenever board bounce was tuned up to stop boards killing
        // momentum too fast, an unwanted coupling between two contacts that
        // should never have shared one number.
        public float PuckStickContactBounciness = -1f;

        // Below this relative contact speed (m/s), a stick-puck touch reads
        // as an incidental brush rather than a deliberate hit, and this
        // tick's velocity change is scaled down rather than passed through
        // at full strength. 0 = feature off (every contact treated as
        // deliberate, i.e. today's behavior).
        public float PuckMinDeliberateContactSpeed = 0f;
        // Fraction of an incidental contact's velocity change that still
        // gets through, ramped smoothly rather than a hard cutoff. 1 = no
        // dampening even when MinDeliberateContactSpeed is set (a no-op
        // pairing, same idea as the -1 bounciness sentinels above).
        public float PuckIncidentalContactDampening = 1f;

        // Per-flight vertical launch speed ceiling (m/s), anchored to the
        // puck's velocity the last time it was actually grounded and
        // randomized 70-100% of this value per flight — see
        // Tweaks.PuckAdvancedPhysics.cs for why both of those specifics
        // matter; a naive version of this cap was exploitable two different
        // ways during PuckModifier's own development before landing here.
        // 0 = feature off (no cap).
        public float PuckMaxLaunchVerticalSpeed = 0f;

        public float PuckMaxShotSpin = -1f; // -1 = leave vanilla's own value alone
        public float PuckMaxAngularVelocity = -1f; // same sentinel

        // World-space radius for the puck's own "is it touching the ice"
        // check. Must track scale — see ApplyPuckPhysics's own comment — or
        // a shrunken puck stops detecting the ice at all. -1 = leave
        // vanilla's own value alone.
        public float PuckGroundedCheckRadius = -1f;
        // Y offset applied to the puck's own center of mass. 0 IS a valid,
        // meaningful value (centered, no offset) as well as vanilla's own
        // default, so unlike the -1 sentinels above this one has no way to
        // distinguish "explicitly zero" from "unset" — accepted as a minor
        // gap rather than adding a separate bool just for this one field.
        public float PuckCenterOfMassY = 0f;

        public float PuckGoalNetLinearDamp = -1f; // -1 = leave vanilla's own value alone
        public float PuckGoalNetAngularDamp = -1f; // same sentinel

        // When true, mass/inertia are computed FROM PuckScale rather than
        // read from PuckMass/tensor fields directly — mirrors PuckModifier's
        // own deriveMassFromScale/deriveInertiaFromScale, off by default so
        // an imported preset with these left at PuckModifier's own explicit
        // "false" (as PakNewPuck.json's does) behaves identically here.
        public bool PuckDeriveMassFromScale = false;
        public bool PuckDeriveInertiaFromScale = false;

        // --- Shot on body fatigue ---
        public bool EnableShotOnBodyFatigue = false;
        public float ShotOnBodyFatigueMinPuckSpeed = 20f;
        public float ShotOnBodyFatigueMaxPuckSpeed = 40f;
        public float ShotOnBodyFatigueStaminaAtMinSpeed = 0.08f;
        public float ShotOnBodyFatigueStaminaAtMaxSpeed = 0.4f;
        public bool ShotOnBodyFatigueAffectGoalies = false;
        public bool ShotOnBodyFatigueDropsPlayerOnLowStam = false;
        public float ShotOnBodyFatigueLowStamThreshold = 0.2f;
        public float ShotOnBodyFatigueLowStamMinShotSpeedThreshold = 35f;

        // --- Stick ---
        public bool DisableStickCollision = false;
        public bool DisableShaftCollision = false;
        public bool EnableMidStickCollider = false;
        public float StickMass = 1f;
        public bool AlterStickPositionerOutput = true;
        public float ShaftHandleProportionalGain = 500f;
        public float StickPositionerOutputMax = 750f;
        public float GoaliePositionerOutputMax = 750f;
        public float StickOnPuckInverseMass = 1f;
        public bool EnableStickSpeedDecay = false;
        public int StickSpeedDecaySpan = 75;
        public float StickSpeedDecayLimit = 22f;
        public float StickSpeedDecayRate = 6f;
        public float StickSpeedDecayMin = 500;
        // Anti-slingshot: a stick that was held by another player's stick or body
        // returns to its target at a bounded speed instead of snapping back. The bound
        // is StickAntiSlingshotMaxSpeed (m/s) while the stick is
        // StickAntiSlingshotSlowdownDistance (m) or more from its target, and eases
        // linearly down to StickAntiSlingshotMinSpeed (m/s) as it arrives, so it comes
        // back quickly but lands gently near the player. It arms after
        // StickAntiSlingshotContactTime seconds of contact, so a passing clip during a
        // shot does not trigger it, and a stick that was never held is untouched. Note
        // MaxSpeed also bounds how hard a stick pushes while it is still caught.
        // Server only. See StickAntiSlingshot.cs.
        public bool EnableStickAntiSlingshot = false;
        public float StickAntiSlingshotMaxSpeed = 20f;
        public float StickAntiSlingshotMinSpeed = 6f;
        public float StickAntiSlingshotSlowdownDistance = 0.6f;
        public float StickAntiSlingshotContactTime = 0.2f;
        // Stick momentum and flex: a puck leaving a stick gets extra speed along the way
        // it is already going when the stick was swung a long way, or was slammed on the
        // ice just before. The extra speed is a share of the blade's own swing speed:
        //   swing speed x (StickFlexMomentumBonus x momentum + StickFlexSlamBonus x slam)
        // with momentum and slam each between 0 and 1, so 0.25 is "up to a quarter of
        // the swing speed on top". It never takes the puck past PuckMaxSpeed.
        // Momentum is how far the blade has lately travelled one way, as its own player
        // sees it (skating and turning earn nothing): 0 at StickFlexMomentumMinSwing
        // metres, 0.9 at StickFlexMomentumFullSwing. Travel fades with a time constant of
        // StickFlexMomentumMemory seconds, and stickhandling back and forth cancels out.
        // Only the part of a swing made at speed is the swing: the run of ticks, back
        // from the shot, at half the blade's top speed or more. A stick brought to the
        // puck at an easy pace and then jabbed through has only the jab to its name,
        // in distance and in time. And a swing has to last: it counts for nothing up
        // to StickFlexMomentumMinTime seconds, for all of its distance from
        // StickFlexMomentumFullTime, and in proportion between. A full time of 0 asks
        // nothing of its length.
        // Slam is the blade coming down onto the ice from StickFlexSlamMinHeight metres
        // or more (measured, like the swing, over the part of the drop made at half its
        // top speed or more: a stick lowered to just over the puck and then jabbed down
        // has only the jab): 0 at StickFlexSlamMinSpeed (m/s, downward), 0.9 at
        // StickFlexSlamFullSpeed. That is then scaled by how far the blade came down in
        // one go: nothing at StickFlexSlamMinHeight, all of it from StickFlexSlamFullHeight
        // metres, so a quick tap from just over the ice is worth little however fast it
        // is. (A full height at or under the minimum asks for the minimum only.) And by
        // how long the blade was off the ice before it came down: nothing up to
        // StickFlexSlamMinAirTime seconds, all of it from StickFlexSlamFullAirTime, so a
        // flick up and straight back down is not a slam (0 full time asks nothing). It stays
        // whole for the first half of
        // StickFlexSlamWindow seconds and is gone by the end, so the shot has to follow.
        // Press is the weight put into a wrist shot: the stick aimed further down than
        // it takes to reach the ice, with the puck on the blade. It is how far under the
        // ice the end of the aim would be at full reach, in metres, which grows as the
        // blade is brought in closer: 0 at StickFlexPressMin, 0.9 at StickFlexPressFull.
        // It takes StickFlexPressTime seconds to build (about two thirds of it in that
        // long), lets go three times more slowly, and counts for a carried puck only.
        // StickFlexPressBonus is its share of the swing speed, like the other two.
        // None of them ever reaches 1. Past its "Full" value each climbs ever more slowly:
        // 0.99 at twice the distance from Min to Full, 0.999 at three times. So "Full"
        // is where a very good swing or slam lands, and 100% is not on the scale. The
        // climb is steepest at the start: halfway from Min to Full is already 0.68.
        // The default swing scale is long on purpose and the slam scale short: a 3 m
        // swing is 0.68 and a 5 m one 0.9, while a 3 m/s slam is already 0.78.
        // Only shots count: a puck has to leave the stick at StickFlexMinShotSpeed (m/s,
        // as the shooter sees it, so without their skating speed) or more. Stickhandling
        // lets go of the puck all the time, and anything slower than this gets no extra
        // speed, spends nothing and is not reported.
        // A puck that was only on the stick for a moment also has to have been made
        // fast by it: it must leave a third faster than it arrived. That leaves out a
        // puck that is tipped or deflected (in fast, out no faster) and the taps of a
        // quick dangle (sent back about as fast as it came), and keeps every real shot,
        // a one-timer included. And within StickFlexHandlingTime seconds of the same
        // stick letting the puck go, sending it back the other way is stickhandling
        // however hard the tap, unless a slam is loaded (a slapshot after a dangle has
        // its wind-up behind it). 0 switches that last rule off. A puck that was caught
        // and swept (a wrist shot) is not judged by either.
        // StickFlexShotSpeedMultiplier scales every such shot, loaded or not: 0.85 makes
        // shots 15% slower (as the shooter sees it) and leaves handling and soft passes
        // alone; 1 changes nothing. A slowed shot is never slowed below
        // StickFlexMinShotSpeed, so it cannot end up slower than a release that just
        // missed counting. It needs EnableStickFlex, and like the rest it skips goalie
        // sticks unless StickFlexAffectGoalies is on.
        // StickFlexPersonal lets each player pick their own flex on the FLEX tab of the
        // F4 panel, 55 (softest) to 115 (stiffest); 85 is the standard stick, which is
        // what all the numbers above describe. A stiffness is worked out from it,
        // 1 + StickFlexPersonalRange x (flex - 85) / 30, so 0.75 to 1.25 by default.
        // Every measurement (swing, slam speed, press) is divided by it before it is
        // read, and what the load gives is multiplied by it: a soft stick loads sooner
        // and tops out lower, a stiff one asks for more and gives more. A range of 0
        // leaves shots alone, and the flex then only changes how far the shaft is seen
        // to bow (a softer one further). Off: everyone plays the standard stick.
        // StickFlexAffectGoalies includes goalie sticks. DebugStickFlex tells each
        // shooter in chat what their shot measured (and logs it), for tuning.
        // StickFlexVisual shows it: the shaft bows while a stick is loaded (after a slam,
        // or while it sweeps a puck along at shot speed) and springs back when the shot
        // is gone. The blade keeps its shape. StickFlexVisualBend is how far the middle
        // of the shaft stands off straight at a full load, in metres (0.25 at most); a
        // full load is never reached, so what is seen is some share of it. The middle
        // bulges the way the puck is going (outward, away from the stick's own player,
        // when that is not known or runs along the shaft); StickFlexVisualTurn turns
        // that side about the shaft, in degrees (180 is the opposite side). Players need
        // the mod to see it; nothing else here needs anything from them.
        // See StickMomentumFlex.cs and StickFlexVisual.cs.
        public bool EnableStickFlex = false;
        public float StickFlexMinShotSpeed = 10f;
        public float StickFlexHandlingTime = 0.4f;
        public float StickFlexShotSpeedMultiplier = 1f;
        public float StickFlexMomentumBonus = 0.3f;
        public float StickFlexMomentumMinSwing = 1f;
        public float StickFlexMomentumFullSwing = 3f;
        public float StickFlexMomentumMinTime = 0.05f;
        public float StickFlexMomentumFullTime = 0.2f;
        public float StickFlexMomentumMemory = 0.25f;
        public float StickFlexSlamBonus = 0.25f;
        public float StickFlexSlamMinHeight = 0.15f;
        public float StickFlexSlamFullHeight = 0.8f;
        public float StickFlexSlamMinAirTime = 0.15f;
        public float StickFlexSlamFullAirTime = 0.4f;
        public float StickFlexSlamMinSpeed = 1f;
        public float StickFlexSlamFullSpeed = 6.5f;
        public float StickFlexSlamWindow = 0.3f;
        public float StickFlexPressBonus = 0.2f;
        public float StickFlexPressMin = 0.2f;
        public float StickFlexPressFull = 0.8f;
        public float StickFlexPressTime = 0.1f;
        public bool StickFlexPersonal = true;
        public float StickFlexPersonalRange = 0.25f;
        public bool StickFlexAffectGoalies = false;
        public bool StickFlexVisual = true;
        public float StickFlexVisualBend = 0.1f;
        public float StickFlexVisualTurn = 0f;
        public bool DebugStickFlex = false;
        public float SoftCollisionForce = 20f;
        public float BladeTargetFocusPointOffsetY = 0f;

        // --- Arena ---
        public float postBounciness = 0f;
        public bool EnableSoftBoards = false;
        public float BoardBounciness = 0.19f;
        public float BoardFriction = 0.1f;

        // --- Physics ---
        public float FixedDeltaTime = 0.01f;
        public int SolverIterations = 6;
        public bool UsePhysicsModificationEvents = false;
        public bool EnableJohnBoardBounceTweak = false;
        public float JohnBoardBounceLinearReduction = 0.15f;
        public float JohnBoardBounceDefaultForce = 1f;

        // --- Misc ---
        public bool OpenConfigChanges = false;
        public bool BananaMode = false;
    }

    // Credentials for the in-game admin config editor.  Stored inside
    // CompetitiveAdjustments.json but DELIBERATELY excluded from every
    // client-facing serialization (see ServerConfig.SerializeForWire and
    // ConfigManager.LoadFromJson).  Broadcasting these would hand every
    // connected client the admin password material, so the wire path must
    // never carry this block.
    [Serializable]
    public class AdminAuthConfig {
        // A random password generated once when the config file is first written
        // (see ConfigManager.WriteConfig).  Server-side only: the whole Admin
        // block is stripped from every wire payload, so this never reaches a
        // client.  The host reads it from CompetitiveAdjustments.json (or the
        // SERVER tab) and shares it to grant a non-admin editor access.  Delete
        // the file, or blank this field, to regenerate it on the next write.
        //
        // Admin identity itself (host + the game's own admin list) is resolved
        // live in AdminAuth.IsAdmin, so there is no Steam-ID allowlist here.
        public string EditorPassword = "";
    }

    [Serializable]
    public class ServerConfig {
        // Single source of truth for the config schema version.  Bump this
        // whenever fields are added or removed so existing files are migrated
        // (merged onto the current defaults) on the next load.
        public const int CURRENT_VERSION = 70;
        public int ConfigVersion = CURRENT_VERSION;
        // Top-level section enables.  Each gates a whole feature category so
        // a user who only wants one category can disable the others without
        // touching every individual flag.  All default to true to preserve
        // historical behaviour for existing configs.
        public bool EnableDashfall = true;
        public bool EnableCompAdjust = true;
        public bool EnableCompTweaks = true;
        // Off by default, unlike the three above: those default on to preserve what an
        // existing server already did, and what an existing server already did here is
        // skate vanilla. Turning this on changes how every skater moves.
        public bool EnableCompetitiveSkating = false;
        public DashfallConfig Dashfall = new DashfallConfig();
        public CompAdjustConfig CompAdjust = new CompAdjustConfig();
        public CompTweaksConfig CompTweaks = new CompTweaksConfig();
        // Lateral skating and carve. See src/CompetitiveSkating.Config.cs.
        public CompetitiveSkatingConfig CompetitiveSkating = new CompetitiveSkatingConfig();
        // Admin editor credentials.  NEVER serialized onto the wire.
        public AdminAuthConfig Admin = new AdminAuthConfig();

        // Produces the compact (non-indented) JSON sent to clients and accepted
        // back from the admin editor.  This is the SAME content WriteConfig
        // stitches MINUS the Admin block, so credentials never leave the
        // server.  Because WriteConfig already stitches blocks by hand we get a
        // credential-free serialization for free by simply omitting Admin here.
        public string SerializeForWire() {
            string dashfallJson = JsonUtility.ToJson(Dashfall ?? new DashfallConfig(), false);
            string compAdjustJson = JsonUtility.ToJson(CompAdjust ?? new CompAdjustConfig(), false);
            string compTweaksJson = JsonUtility.ToJson(CompTweaks ?? new CompTweaksConfig(), false);
            string skatingJson = JsonUtility.ToJson(CompetitiveSkating ?? new CompetitiveSkatingConfig(), false);

            return "{"
                + "\"ConfigVersion\":" + ConfigVersion + ","
                + "\"EnableDashfall\":" + (EnableDashfall ? "true" : "false") + ","
                + "\"EnableCompAdjust\":" + (EnableCompAdjust ? "true" : "false") + ","
                + "\"EnableCompTweaks\":" + (EnableCompTweaks ? "true" : "false") + ","
                + "\"EnableCompetitiveSkating\":" + (EnableCompetitiveSkating ? "true" : "false") + ","
                + "\"Dashfall\":" + dashfallJson + ","
                + "\"CompAdjust\":" + compAdjustJson + ","
                + "\"CompTweaks\":" + compTweaksJson + ","
                + "\"CompetitiveSkating\":" + skatingJson
                + "}";
        }
    }

    public static class ConfigManager {
        public static ServerConfig Config { get; private set; } = new ServerConfig();

        private static string ConfigDir {
            get {
                string gameRoot = Application.dataPath;
                if (gameRoot.EndsWith("Puck_Data"))
                    gameRoot = Directory.GetParent(gameRoot).FullName;

                string folder = Path.Combine(gameRoot, "config");
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder);
                return folder;
            }
        }

        private static string ConfigFile => Path.Combine(ConfigDir, "CompetitiveAdjustments.json");

        // "All disabled" sentinel configs returned by the Effective accessors
        // when their master section flag is off.  Feature consumers read these
        // (via the Effective accessors and the shortcut properties in
        // DashFallMod.ConfigManager / Tweaks.PluginCore) so silencing a
        // section is a single boolean flip rather than rewriting every flag
        // check.  Numeric fields stay at the CompAdjustConfig /
        // CompTweaksConfig / DashfallConfig type defaults; the CompTweaks
        // defaults match the vanilla Puck values so an off CompTweaks gives
        // vanilla physics.
        private static readonly CompAdjustConfig _disabledCompAdjust = new CompAdjustConfig {
            SprintShoulderTrailEnabled = false,
            EnableGoalNetTweaks = false,
            EnableArenaTweaks = false,
            FreeBladeEnabled = false,
            StickSpinFatigueEnabled = false,
            HighStickingEnabled = false,
            SlashDisabled = false,
            StickBodyCollision = false,
            StickImmovableSkaters = false,
            StickImmovableGoalies = false,
            StickImmovableGoaliePads = false,
            StickUnstuck = false,
            StickFlipFix = false,
            BallMode = false,
        };

        private static readonly DashfallConfig _disabledDashfall = new DashfallConfig {
            // Force every feature toggle to false so master-off silences
            // dives, dashes, twists, slide influence, goalie features etc.
            SkaterDiveEnabled = false,
            EnableTwistWhileSliding = false,
            EnableSlideInfluence = false,
            GoalieDiveEnabled = false,
            GoalieTwistWhileSlidingEnabled = false,
            GoalieSlideInfluenceEnabled = false,
            GoalieStandingDashEnabled = false,
            GoalieDashExtendEnabled = false,
            GoalieStancesEnabled = false,
            GoalieSlidingReachReduction = false,
            EnableGoalieScaling = false,
            EnableDiveFallenDrag = false,
            EnableDebugLogs = false,
        };

        // CompTweaks vanilla defaults already live on the type (per the
        // VanillaCPTValues.json reset), so a fresh CompTweaksConfig is the
        // "off" state.
        private static readonly CompTweaksConfig _disabledCompTweaks = new CompTweaksConfig();

        /// <summary>
        /// Returns the live CompAdjust config when the master flag is on AND
        /// the local process is authoritative on it (the server itself, or a
        /// client that has received the PPKB/GoalTweaks sync from the server).
        /// Otherwise returns a stripped "all features off" copy.  This catches
        /// the case where a client disconnects from a modded server (leaving
        /// stale synced values in local Config.CompAdjust) and connects to a
        /// vanilla server: the synced flag is cleared so the local stale
        /// state is no longer applied.
        /// UI display code that wants to show the user's intent should keep
        /// reading <c>Config.CompAdjust</c> directly.
        /// </summary>
        public static CompAdjustConfig CompAdjustEffective {
            get {
                if (Config == null || !Config.EnableCompAdjust) return _disabledCompAdjust;
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null && !nm.IsServer && !DashFallMod.GoalNetTweaks.HasSyncedTweaks)
                    return _disabledCompAdjust;
                return Config.CompAdjust;
            }
        }

        /// <summary>
        /// Returns the live Dashfall config when the master flag is on, or a
        /// stripped "all features off" copy when it is off.  Read this
        /// instead of <c>Config.Dashfall</c> when deciding whether to enable
        /// a Dashfall feature.  Direct numeric-only reads (e.g. dive force
        /// tuning) can use either path since the disabled-Dashfall instance
        /// keeps the same tuning defaults.
        /// </summary>
        public static DashfallConfig DashfallEffective =>
            Config != null && Config.EnableDashfall ? Config.Dashfall : _disabledDashfall;

        /// <summary>
        /// Returns the live CompTweaks config when the master flag is on, or
        /// a fresh CompTweaksConfig (vanilla defaults) when it is off.  Tweaks
        /// patches read this via <c>PluginCore.config</c>, so silencing the
        /// section sets every Unity physics value back to vanilla on the next
        /// ApplyLiveConfig.
        /// </summary>
        public static CompTweaksConfig CompTweaksEffective =>
            Config != null && Config.EnableCompTweaks ? Config.CompTweaks : _disabledCompTweaks;

        /// <summary>
        /// The CompetitiveSkating tuning. There is no "disabled" copy to return: the
        /// section has no per-feature flags to force off, its patches simply do not run
        /// while <see cref="CompetitiveSkatingEnabled"/> is false.
        /// </summary>
        public static CompetitiveSkatingConfig CompetitiveSkating =>
            (Config != null ? Config.CompetitiveSkating : null) ?? _defaultCompetitiveSkating;
        private static readonly CompetitiveSkatingConfig _defaultCompetitiveSkating = new CompetitiveSkatingConfig();

        /// <summary>Master flag for the CompetitiveSkating section, as configured.</summary>
        public static bool CompetitiveSkatingEnabled => Config != null && Config.EnableCompetitiveSkating;

        // Guarantees a valid, current-schema config file exists on disk.  This
        // never touches the in-memory Config or fires reconcile hooks -- that
        // is ReloadConfig's job, and callers invoke ReloadConfig right after.
        public static void EnsureConfig() {
            // Every step here is best-effort, and that is the point.
            //
            // A config we cannot create means a server running DEFAULT settings, which
            // ReloadConfig already handles and now says out loud. It must never mean a
            // server running NO MOD. Both statements below used to sit above the try: the
            // ConfigDir getter creates the directory itself, and the first-run WriteConfig
            // is a bare File.WriteAllText. On a read-only install directory, or one owned
            // by a different account than the service (the same ownership situation that
            // produced the repeated-backup bug this file's upgrade path was rewritten for),
            // either throws UnauthorizedAccessException. Nothing caught it here, so it
            // unwound into CompetitiveAdjustmentsGameMod.OnEnable's catch, which returns
            // false and leaves every sub-mod and every Harmony patch unloaded. The operator
            // sees a mod that did not load at all, for a file that is merely unwritable.
            try {
                if (!Directory.Exists(ConfigDir)) Directory.CreateDirectory(ConfigDir);
            }
            catch (Exception ex) {
                LogWarning($"Could not create the config directory: {ex.Message}. The server runs with DEFAULT " +
                           "settings this session and nothing is saved. The mod itself is still loaded.");
                return;
            }

            try {
                if (!File.Exists(ConfigFile)) {
                    WriteConfig(new ServerConfig());
                    return;
                }
            }
            catch (Exception ex) {
                LogWarning($"Could not create '{ConfigFile}': {ex.Message}. The server runs with DEFAULT settings " +
                           "this session and nothing is saved. The mod itself is still loaded. Check that the " +
                           "config directory is writable by the account the server runs as.");
                return;
            }

            try {
                string raw = File.ReadAllText(ConfigFile);

                // The old flat format (no section objects) cannot be migrated
                // field-by-field, so preserve the user's file as a timestamped
                // backup and write fresh defaults.
                bool isNested = raw.Contains("\"Dashfall\"") || raw.Contains("\"CompTweaks\"");
                if (!isNested) {
                    string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    File.Copy(ConfigFile, Path.Combine(ConfigDir, $"CompetitiveAdjustments_{ts}_old.json"));
                    WriteConfig(new ServerConfig());
                    return;
                }

                // Nested but stale: merge the existing values onto the current
                // defaults and rewrite, so newly-added fields appear with their
                // defaults and the version is bumped.  Existing values survive.
                string clean = StripJson(raw);
                if (NeedsUpgrade(clean)) UpgradeConfigFile(clean, ParseConfig(clean));
            }
            catch (Exception ex) {
                CompetitiveAdjustments.ConfigManager.LogWarning("Error upgrading config: " + ex.Message);
            }
        }

        // Exactly the bytes WriteConfig would put on disk for cfg. Split out so an
        // upgrade can compare its result against the current file before touching
        // anything; see UpgradeConfigFile.
        private static string RenderConfig(ServerConfig cfg) {
            cfg.Admin = cfg.Admin ?? new AdminAuthConfig();
            // Generate the random editor password the first time the file is
            // written (and after an upgrade that dropped the old credentials).
            if (string.IsNullOrEmpty(cfg.Admin.EditorPassword))
                cfg.Admin.EditorPassword = AdminAuth.GeneratePassword();
            return BuildConfigContent(cfg, redactAdmin: false);
        }

        // Write each sub-section via JsonUtility (flat serialization per section)
        // then stitch into a nested JSON file.
        private static void WriteConfig(ServerConfig cfg)
            => File.WriteAllText(ConfigFile, RenderConfig(cfg));

        /// <summary>How many timestamped upgrade backups to keep before deleting the oldest.</summary>
        private const int MaxUpgradeBackups = 5;

        private static bool _warnedUpgradeUnwritable;
        private static bool _warnedUpgradeNoOp;

        /// <summary>
        /// Brings the on-disk file up to the current schema, backing it up first.
        ///
        /// Written this way because of a server that accumulated twenty-odd identical
        /// backups. Its config was owned by root while the game ran as another user, so
        /// every launch backed the file up (a NEW file, in a directory the service could
        /// write), then failed to write the config itself, left it stale, and did the whole
        /// thing again next launch. The giveaway was that every backup carried the SAME
        /// modified time: File.Copy preserves the source's timestamp, so they were all
        /// copies of a file that never changed.
        ///
        /// Two guards. The backup is deleted again if the write it was taken for did not
        /// happen, so a config that cannot be written stops littering. And an upgrade that
        /// would produce byte-identical output does nothing at all, which covers the case
        /// where NeedsUpgrade is satisfied by something RenderConfig does not actually
        /// change.
        /// </summary>
        private static void UpgradeConfigFile(string clean, ServerConfig parsed) {
            // RenderConfig MUTATES what it renders: it mints an editor password when the
            // config carries none, so that a freshly written file has one. That is right for
            // a write that lands and wrong for one that does not. ReloadConfig publishes this
            // very object as the live Config, so a failed write left the server running a
            // password that exists nowhere on disk, re-minted on every launch and every
            // reload. Nobody could ever produce it: the file does not have it, ExportConfigJson
            // redacts it, and the reveal row needs a client UI a headless server does not have.
            // Meanwhile OnAdminAuthMsg saw a non-empty password and told non-admins to "enter
            // the admin password to unlock". Identity-based admins were never affected, so this
            // is the share-a-password path being advertised while it cannot work.
            //
            // Captured here and put back on every path that does not write, so the live config
            // and the file always agree about whether a password exists.
            string priorPassword = parsed != null && parsed.Admin != null ? parsed.Admin.EditorPassword : null;

            string updated;
            try { updated = RenderConfig(parsed); }
            catch (Exception ex) {
                RestoreEditorPassword(parsed, priorPassword);
                LogWarning("Could not render the upgraded config: " + ex.Message);
                return;
            }

            string current = null;
            try { current = File.ReadAllText(ConfigFile); } catch { }

            if (current != null && string.Equals(current, updated, StringComparison.Ordinal)) {
                if (!_warnedUpgradeNoOp) {
                    _warnedUpgradeNoOp = true;
                    LogWarning("Config upgrade wanted but the result is byte-identical to the file on disk, " +
                               "so nothing was written. NeedsUpgrade is matching on something the writer does " +
                               "not emit; the config is fine and this will not repeat-log.");
                }
                return;
            }

            string backup = null;
            try {
                if (File.Exists(ConfigFile)) {
                    string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    backup = Path.Combine(ConfigDir, $"CompetitiveAdjustments_{ts}_upgrade.json");
                    File.Copy(ConfigFile, backup, true);
                }
            }
            catch (Exception ex) {
                LogWarning("Config backup failed: " + ex.Message);
                backup = null;
            }

            try {
                File.WriteAllText(ConfigFile, updated);
                Log($"Config upgraded to version {ServerConfig.CURRENT_VERSION}" +
                    (backup != null ? $"; previous file kept as {Path.GetFileName(backup)}." : "."));
                PruneUpgradeBackups();
            }
            catch (Exception ex) {
                // The backup exists only to protect a rewrite that just failed, so it is
                // pure litter. Removing it is what stops one file per launch forever.
                if (backup != null) {
                    try { File.Delete(backup); } catch { }
                }

                // Nothing reached disk, so the password RenderConfig may have minted must not
                // stay in the object ReloadConfig is about to publish as the live Config.
                RestoreEditorPassword(parsed, priorPassword);

                if (!_warnedUpgradeUnwritable) {
                    _warnedUpgradeUnwritable = true;
                    LogWarning($"Could not write '{ConfigFile}': {ex.Message}. The server is running the config it " +
                               "read, but the upgrade cannot be saved and will be attempted again on every launch. " +
                               "Check the file's ownership and permissions: this happens when the config is owned by " +
                               "a different user (root) than the one the server runs as.");
                }
            }
        }

        /// <summary>
        /// Puts back the editor password RenderConfig may have minted, for a write that did
        /// not happen.
        ///
        /// A null prior means the config arrived with no Admin block at all. RenderConfig
        /// created one, which is harmless and is kept, but its password goes back to empty
        /// so the live config agrees with the file: no password set. An empty password is
        /// the state AdminAuth already understands, and it is what stops the auth path
        /// advertising a credential nobody can produce.
        /// </summary>
        private static void RestoreEditorPassword(ServerConfig cfg, string priorPassword) {
            if (cfg == null || cfg.Admin == null) return;
            cfg.Admin.EditorPassword = priorPassword ?? "";
        }

        /// <summary>Keeps the newest few upgrade backups and deletes the rest.</summary>
        private static void PruneUpgradeBackups() {
            try {
                var files = Directory.GetFiles(ConfigDir, "CompetitiveAdjustments_*_upgrade.json");
                if (files.Length <= MaxUpgradeBackups) return;

                Array.Sort(files, (a, b) => string.CompareOrdinal(b, a));   // newest name first (timestamped)
                for (int i = MaxUpgradeBackups; i < files.Length; i++) {
                    try { File.Delete(files[i]); } catch { }
                }
                Log($"Pruned {files.Length - MaxUpgradeBackups} old config backup(s), keeping the newest {MaxUpgradeBackups}.");
            }
            catch (Exception ex) { LogWarning("Could not prune old config backups: " + ex.Message); }
        }

        // Builds the nested, indented on-disk JSON for a config.  When
        // redactAdmin is true the editor password is blanked (for a shareable
        // export); the live config is never mutated by the redaction, a throwaway
        // Admin copy is serialized instead.
        private static string BuildConfigContent(ServerConfig cfg, bool redactAdmin) {
            cfg.ConfigVersion = ServerConfig.CURRENT_VERSION;
            string dashfallJson = JsonUtility.ToJson(cfg.Dashfall, true);
            string compAdjustJson = JsonUtility.ToJson(cfg.CompAdjust, true);
            string compTweaksJson = JsonUtility.ToJson(cfg.CompTweaks, true);
            string skatingJson = JsonUtility.ToJson(cfg.CompetitiveSkating ?? new CompetitiveSkatingConfig(), true);
            var admin = redactAdmin ? new AdminAuthConfig { EditorPassword = "" }
                                    : (cfg.Admin ?? new AdminAuthConfig());
            string adminJson = JsonUtility.ToJson(admin, true);

            // Indent sub-section lines by 2 spaces
            string IndentBlock(string json) {
                var lines = json.Split('\n');
                for (int i = 1; i < lines.Length; i++)
                    lines[i] = "  " + lines[i];
                return string.Join("\n", lines);
            }

            return
                $"{{\n" +
                $"  \"ConfigVersion\": {cfg.ConfigVersion},\n" +
                $"  \"EnableDashfall\":  {(cfg.EnableDashfall ? "true" : "false")},\n" +
                $"  \"EnableCompAdjust\": {(cfg.EnableCompAdjust ? "true" : "false")},\n" +
                $"  \"EnableCompTweaks\": {(cfg.EnableCompTweaks ? "true" : "false")},\n" +
                $"  \"EnableCompetitiveSkating\": {(cfg.EnableCompetitiveSkating ? "true" : "false")},\n" +
                $"  \"Dashfall\": {IndentBlock(dashfallJson)},\n" +
                $"  \"CompAdjust\": {IndentBlock(compAdjustJson)},\n" +
                $"  \"CompTweaks\": {IndentBlock(compTweaksJson)},\n" +
                $"  \"CompetitiveSkating\": {IndentBlock(skatingJson)},\n" +
                $"  \"Admin\": {IndentBlock(adminJson)}\n" +
                $"}}";
        }

        // The full config in the readable on-disk format with the editor password
        // blanked, safe to share or back up.  Pass the editor's working copy to
        // export exactly what is on screen, or null to export the live config.
        public static string ExportConfigJson(ServerConfig cfg = null) {
            return BuildConfigContent(cfg ?? Config ?? new ServerConfig(), redactAdmin: true);
        }

        // Writes the redacted export next to the live config and returns the full
        // path (or null on failure).
        public static string ExportConfigToFile(ServerConfig cfg = null) {
            try {
                string path = Path.Combine(ConfigDir, "CompetitiveAdjustments_export.json");
                File.WriteAllText(path, ExportConfigJson(cfg));
                return path;
            }
            catch (Exception ex) {
                LogWarning("ExportConfigToFile failed: " + ex.Message);
                return null;
            }
        }

        public static void SaveConfig() {
            WriteConfig(Config ?? new ServerConfig());
        }

        // BackupConfigFile lived here. Its job is now inside UpgradeConfigFile, because
        // taking the backup and doing the write have to be one decision: a backup kept for
        // a write that then failed is exactly the litter this was producing.

        public static void ReloadConfig() {
            try {
                if (!File.Exists(ConfigFile)) {
                    Config = new ServerConfig();
                    SyncFeatureStates(Config);
                    NotifySubModReconcile();
                    return;
                }

                string clean = StripJson(File.ReadAllText(ConfigFile));
                var cfg = ParseConfig(clean);

                // Self-heal the file if it is missing fields or on an older
                // version, so a direct ReloadConfig (no prior EnsureConfig)
                // still brings the on-disk file up to the current schema.
                if (NeedsUpgrade(clean)) UpgradeConfigFile(clean, cfg);

                Config = cfg;
                SyncFeatureStates(cfg);
                NotifySubModReconcile();
            }
            catch (Exception ex) {
                // Say something. This used to be a bare `catch` that silently replaced the
                // operator's config with defaults, so a server whose file could not be read
                // ran vanilla settings and looked like the mod was simply not working. The
                // fallback is still correct, it just has to be visible.
                LogWarning($"Could not load '{ConfigFile}': {ex.Message}. Falling back to DEFAULT settings for this " +
                           "session; nothing from the file is applied until it loads cleanly.");
                Config = new ServerConfig();
                SyncFeatureStates(Config);
                NotifySubModReconcile();
            }
        }

        // Strip // and /* */ comments and trailing commas so JsonUtility can
        // parse a hand-edited config file.
        private static string StripJson(string raw) {
            return Regex.Replace(
                Regex.Replace(
                    Regex.Replace(raw, @"//.*?$", "", RegexOptions.Multiline),
                    @"/\*.*?\*/", "", RegexOptions.Singleline),
                @",\s*(\}|\])", "$1");
        }

        // Parse a cleaned config string into a ServerConfig.  Anything absent
        // from the file keeps its type default, so this is a merge of the
        // file's values onto the current schema.  Pure: no I/O, no mutation of
        // the live Config, no reconcile hooks.
        private static ServerConfig ParseConfig(string clean) {
            var cfg = new ServerConfig();

            // Old configs without these top-level flags keep the default-true
            // behaviour.
            cfg.EnableDashfall = ExtractTopLevelBool(clean, "EnableDashfall", true);
            cfg.EnableCompAdjust = ExtractTopLevelBool(clean, "EnableCompAdjust", true);
            cfg.EnableCompTweaks = ExtractTopLevelBool(clean, "EnableCompTweaks", true);
            // A file from before the section existed has no flag, and gets it off.
            cfg.EnableCompetitiveSkating = ExtractTopLevelBool(clean, "EnableCompetitiveSkating", false);

            // Extract each section and deserialize flat into its class.
            string dashfallJson = ExtractSection(clean, "Dashfall");
            string compAdjustJson = ExtractSection(clean, "CompAdjust");
            string compTweaksJson = ExtractSection(clean, "CompTweaks");

            if (!string.IsNullOrEmpty(dashfallJson))
                JsonUtility.FromJsonOverwrite(dashfallJson, cfg.Dashfall);
            if (!string.IsNullOrEmpty(compAdjustJson))
                JsonUtility.FromJsonOverwrite(compAdjustJson, cfg.CompAdjust);
            else if (!string.IsNullOrEmpty(dashfallJson))
                // Migrate: CompAdjust fields were previously stored in Dashfall.
                JsonUtility.FromJsonOverwrite(dashfallJson, cfg.CompAdjust);
            if (!string.IsNullOrEmpty(compTweaksJson))
                JsonUtility.FromJsonOverwrite(compTweaksJson, cfg.CompTweaks);

            // v43: StickUnstuck became its own toggle.  Until then it was simply on
            // whenever StickBodyCollision was, so a file without the field keeps that
            // behaviour instead of silently losing (or gaining) the feature.
            if (!clean.Contains("\"StickUnstuck\""))
                cfg.CompAdjust.StickUnstuck = cfg.CompAdjust.StickBodyCollision;

            // v62 (v52 on the branch without flex) changed what the two shaft distances
            // are measured from (the shaft's target instead of the body).  Version 61 was
            // the only one here with the old meaning, so numbers from such a file are
            // not carried over.
            if (ParseConfigVersion(clean) == 61) {
                var shaftDefaults = new CompAdjustConfig();
                cfg.CompAdjust.StickShaftStuckDistance = shaftDefaults.StickShaftStuckDistance;
                cfg.CompAdjust.StickShaftUnstuckDistance = shaftDefaults.StickShaftUnstuckDistance;
            }

            string skatingJson = ExtractSection(clean, "CompetitiveSkating");
            if (!string.IsNullOrEmpty(skatingJson))
                JsonUtility.FromJsonOverwrite(skatingJson, cfg.CompetitiveSkating);

            MigrateArenaScaleAxes(cfg, ParseConfigVersion(clean));
            MigrateGoalieGloveBlocker(cfg, ParseConfigVersion(clean), clean);
            MigrateStickFlexScales(cfg, ParseConfigVersion(clean), clean);

            // Admin credentials live in the on-disk file only.  ParseConfig is
            // the disk path, so it is the one place we DO read the Admin block.
            // The wire path (LoadFromJson) deliberately never touches it.
            string adminJson = ExtractSection(clean, "Admin");
            if (!string.IsNullOrEmpty(adminJson))
                JsonUtility.FromJsonOverwrite(adminJson, cfg.Admin);

            return cfg;
        }

        /// <summary>
        /// ConfigVersion 16 made the arena scale axes world axes. Before it,
        /// ArenaScaleY drove world Z (length) and ArenaScaleZ drove world Y (height);
        /// now each drives the axis it is named after. Swapping the two stored values on
        /// the way in keeps an existing rink exactly the shape its owner set up, which
        /// matters because the alternative is silently turning a tall rink into a long
        /// one on the next server restart.
        /// </summary>
        private static void MigrateArenaScaleAxes(ServerConfig cfg, int storedVersion) {
            if (cfg?.CompAdjust == null) return;
            if (storedVersion < 0 || storedVersion >= 16) return;   // absent (-1) means pre-versioning; leave it

            float oldLength = cfg.CompAdjust.ArenaScaleY;   // world Z under the old naming
            float oldHeight = cfg.CompAdjust.ArenaScaleZ;   // world Y under the old naming
            if (Mathf.Approximately(oldLength, oldHeight)) return;

            cfg.CompAdjust.ArenaScaleY = oldHeight;
            cfg.CompAdjust.ArenaScaleZ = oldLength;

            Log($"Config v{storedVersion} -> v{ServerConfig.CURRENT_VERSION}: arena scale axes are now world axes, " +
                $"so ArenaScaleY/ArenaScaleZ were swapped ({oldLength}/{oldHeight} -> {oldHeight}/{oldLength}) " +
                "to keep the rink the same shape.");
        }

        /// <summary>
        /// The goalie blocker and glove numbers changed meaning four times between
        /// ConfigVersion 33 and 39: the axes sizes and offsets are measured along, what
        /// the offsets are measured from, the default sizes, and what GoalieGloveSwing
        /// covers. A config file writes every field out, so a file from any of those
        /// versions holds numbers that would now be read as something else (a blocker
        /// offset "0.10 down the stick" as "0.10 below the hand", a swing that used to
        /// lift the glove as one that only sweeps it). None of them can be converted,
        /// the old axes moved with the stick. They are put back to the defaults, and
        /// the two switches, which have always meant the same, are left alone.
        /// The three GoalieGloveReach fields are new in 39, so an older file has none
        /// of them and gets the defaults without help.
        ///
        /// 39 itself was written out by test builds before it was finished, with the
        /// glove's default size still changing. Those files lack GoalieGloveReachOut,
        /// the last field 39 gained, and are treated as one more old version.
        /// </summary>
        /// <summary>
        /// ConfigVersion 50: the stick flex thresholds changed meaning. Momentum and slam
        /// were a straight line from 0 at "Min" to 1 at "Full"; they are now a curve that
        /// is 0.9 at "Full" and never reaches 1, on a longer swing scale and a shorter
        /// slam scale. Numbers written for the straight line would make every swing read
        /// near 100% again, which is what the change is there to stop, so a version 49
        /// file (the only one that has them) gets the new defaults. The bonuses, the
        /// memory, the window and the switches are kept.
        /// </summary>
        private static void MigrateStickFlexScales(ServerConfig cfg, int storedVersion, string clean) {
            CompTweaksConfig c = cfg?.CompTweaks;
            if (c == null) return;

            // Version 49 was given out twice: on the flex branch for the first stick flex
            // fields, and on the dev branch for StickFlipFix, before the two were merged
            // (as 58); the same goes for 50 (the slash pass-through there, 59 merged). A file with no stick flex fields has no old flex numbers to move,
            // whatever its version says, and has the defaults already.
            if (clean == null || !clean.Contains("\"EnableStickFlex\"")) return;

            var d = new CompTweaksConfig();

            // 68: only the part of a swing made at speed is timed now, which is shorter
            // than the whole movement was, so the two times came down with it: the
            // minimum from 0.08 (version 67 alone) to 0.05, the full time from 0.25
            // (since 54) to 0.2. Values somebody tuned are left as they are.
            if (storedVersion >= 54 && storedVersion <= 67)
            {
                var times = new System.Collections.Generic.List<string>();
                if (storedVersion == 67 && c.StickFlexMomentumMinTime == 0.08f)
                {
                    c.StickFlexMomentumMinTime = d.StickFlexMomentumMinTime;
                    times.Add($"StickFlexMomentumMinTime 0.08 -> {d.StickFlexMomentumMinTime}");
                }
                if (c.StickFlexMomentumFullTime == 0.25f)
                {
                    c.StickFlexMomentumFullTime = d.StickFlexMomentumFullTime;
                    times.Add($"StickFlexMomentumFullTime 0.25 -> {d.StickFlexMomentumFullTime}");
                }
                if (times.Count > 0)
                    Log($"Config v{storedVersion} -> v{ServerConfig.CURRENT_VERSION}: a swing is now timed over the part of it " +
                        $"made at speed, so the times still at their old defaults were moved: {string.Join(", ", times)}.");
            }

            // 64 raised the press's bonus from 0.2 to 0.25, and moved files still at 0.2
            // along with it. More testing in game found 0.2 right, so 65 put it back: a
            // version 64 file at 0.25 has that build's default, not a tuned number.
            if (storedVersion == 64 && c.StickFlexPressBonus == 0.25f)
            {
                c.StickFlexPressBonus = d.StickFlexPressBonus;
                Log($"Config v{storedVersion} -> v{ServerConfig.CURRENT_VERSION}: StickFlexPressBonus was at the default of " +
                    $"version 64 and was moved back, 0.25 -> {d.StickFlexPressBonus}.");
                return;
            }

            // 54: swings were reading about half and a slam filled too easily, so both
            // scales moved, and a swing now has to last (StickFlexMomentumFullTime, a new
            // field). 55: an 80% slam gives what a full one gave (the bonus, 0.2 to 0.25)
            // and a full one takes a harder slam to come near (5 to 6.5 m/s). 57: the swing
            // is worth a little more (its bonus, 0.25 to 0.3). Only values still at
            // the defaults of the version the file was written by are moved: a number
            // somebody tuned still means what they tuned it to.
            if (storedVersion >= 50 && storedVersion <= 56)
            {
                var moved = new System.Collections.Generic.List<string>();
                if (storedVersion <= 53 && c.StickFlexMomentumFullSwing == 5f)
                {
                    c.StickFlexMomentumFullSwing = d.StickFlexMomentumFullSwing;
                    moved.Add($"StickFlexMomentumFullSwing 5 -> {d.StickFlexMomentumFullSwing}");
                }
                float oldSlamFull = storedVersion <= 53 ? 4f : 5f;
                if (storedVersion <= 54 && c.StickFlexSlamFullSpeed == oldSlamFull)
                {
                    c.StickFlexSlamFullSpeed = d.StickFlexSlamFullSpeed;
                    moved.Add($"StickFlexSlamFullSpeed {oldSlamFull} -> {d.StickFlexSlamFullSpeed}");
                }
                if (storedVersion <= 54 && c.StickFlexSlamBonus == 0.2f)
                {
                    c.StickFlexSlamBonus = d.StickFlexSlamBonus;
                    moved.Add($"StickFlexSlamBonus 0.2 -> {d.StickFlexSlamBonus}");
                }
                if (c.StickFlexMomentumBonus == 0.25f)
                {
                    c.StickFlexMomentumBonus = d.StickFlexMomentumBonus;
                    moved.Add($"StickFlexMomentumBonus 0.25 -> {d.StickFlexMomentumBonus}");
                }
                if (moved.Count > 0)
                    Log($"Config v{storedVersion} -> v{ServerConfig.CURRENT_VERSION}: the default stick flex numbers changed, " +
                        $"so those still at the old defaults were moved: {string.Join(", ", moved)}.");
                return;
            }

            if (storedVersion != 49) return;

            if (c.StickFlexSlamBonus == 0.2f) c.StickFlexSlamBonus = d.StickFlexSlamBonus;
            if (c.StickFlexMomentumBonus == 0.25f) c.StickFlexMomentumBonus = d.StickFlexMomentumBonus;

            c.StickFlexMomentumMinSwing = d.StickFlexMomentumMinSwing;
            c.StickFlexMomentumFullSwing = d.StickFlexMomentumFullSwing;
            c.StickFlexSlamMinHeight = d.StickFlexSlamMinHeight;
            c.StickFlexSlamMinSpeed = d.StickFlexSlamMinSpeed;
            c.StickFlexSlamFullSpeed = d.StickFlexSlamFullSpeed;

            Log($"Config v{storedVersion} -> v{ServerConfig.CURRENT_VERSION}: the stick flex swing and slam thresholds " +
                "changed meaning (\"Full\" is now 90%, and 100% is never reached), so they were reset to the new defaults. " +
                "StickFlexMomentumMemory, StickFlexSlamWindow and the switches were kept, and so were the bonuses, " +
                "but for ones still at their old defaults (StickFlexMomentumBonus 0.25, StickFlexSlamBonus 0.2), which are now " +
                d.StickFlexMomentumBonus + " and " + d.StickFlexSlamBonus + ".");
        }

        private static void MigrateGoalieGloveBlocker(ServerConfig cfg, int storedVersion, string clean) {
            CompTweaksConfig c = cfg?.CompTweaks;
            if (c == null) return;
            // Before 33 the fields did not exist, so the file has none to put back.
            if (storedVersion < 33 || storedVersion > 39) return;
            if (storedVersion == 39 && clean != null && clean.Contains("\"GoalieGloveReachOut\"")) return;

            var d = new CompTweaksConfig();
            bool changed =
                c.GoalieBlockerSizeX != d.GoalieBlockerSizeX || c.GoalieBlockerSizeY != d.GoalieBlockerSizeY || c.GoalieBlockerSizeZ != d.GoalieBlockerSizeZ ||
                c.GoalieBlockerOffsetX != d.GoalieBlockerOffsetX || c.GoalieBlockerOffsetY != d.GoalieBlockerOffsetY || c.GoalieBlockerOffsetZ != d.GoalieBlockerOffsetZ ||
                c.GoalieGloveSizeX != d.GoalieGloveSizeX || c.GoalieGloveSizeY != d.GoalieGloveSizeY || c.GoalieGloveSizeZ != d.GoalieGloveSizeZ ||
                c.GoalieGloveOffsetX != d.GoalieGloveOffsetX || c.GoalieGloveOffsetY != d.GoalieGloveOffsetY || c.GoalieGloveOffsetZ != d.GoalieGloveOffsetZ ||
                c.GoalieGloveSwing != d.GoalieGloveSwing;
            if (!changed) return;

            c.GoalieBlockerSizeX = d.GoalieBlockerSizeX; c.GoalieBlockerSizeY = d.GoalieBlockerSizeY; c.GoalieBlockerSizeZ = d.GoalieBlockerSizeZ;
            c.GoalieBlockerOffsetX = d.GoalieBlockerOffsetX; c.GoalieBlockerOffsetY = d.GoalieBlockerOffsetY; c.GoalieBlockerOffsetZ = d.GoalieBlockerOffsetZ;
            c.GoalieGloveSizeX = d.GoalieGloveSizeX; c.GoalieGloveSizeY = d.GoalieGloveSizeY; c.GoalieGloveSizeZ = d.GoalieGloveSizeZ;
            c.GoalieGloveOffsetX = d.GoalieGloveOffsetX; c.GoalieGloveOffsetY = d.GoalieGloveOffsetY; c.GoalieGloveOffsetZ = d.GoalieGloveOffsetZ;
            c.GoalieGloveSwing = d.GoalieGloveSwing;

            Log($"Config v{storedVersion} -> v{ServerConfig.CURRENT_VERSION}: the goalie blocker and glove sizes, offsets and " +
                "GoalieGloveSwing changed meaning, so they were reset to the new defaults. " +
                "EnableGoalieBlocker and EnableGoalieGlove were kept.");
        }

        // Overwrite ONLY the three sections and the three section enables from a
        // wire JSON payload (the SerializeForWire shape).  Used by both the
        // client full-config mirror and the server's inbound admin-edit handler.
        //
        // Two critical guarantees:
        //  1. It NEVER reads an "Admin" block, even if a malicious client stuffs
        //     one into the payload.  The live Config.Admin is left untouched, so
        //     credentials survive an inbound edit on the server and are never
        //     populated from the wire on a client.
        //  2. On a client it does NOT run the server-authoritative apply hooks
        //     (SyncFeatureStates / NotifySubModReconcile).  Those set the static
        //     client feature gates from the config; on a client those gates are
        //     driven by the PPKB/Features sync, not by this display mirror, so
        //     running them here would let the synced config silently repurpose
        //     the client's feature gating.  They run only when this process is
        //     the server (host editing in-process, or the inbound edit handler).
        public static void LoadFromJson(string json) {
            if (string.IsNullOrEmpty(json)) return;
            try {
                string clean = StripJson(json);
                var cfg = Config ?? new ServerConfig();

                cfg.EnableDashfall = ExtractTopLevelBool(clean, "EnableDashfall", cfg.EnableDashfall);
                cfg.EnableCompAdjust = ExtractTopLevelBool(clean, "EnableCompAdjust", cfg.EnableCompAdjust);
                cfg.EnableCompTweaks = ExtractTopLevelBool(clean, "EnableCompTweaks", cfg.EnableCompTweaks);
                cfg.EnableCompetitiveSkating = ExtractTopLevelBool(clean, "EnableCompetitiveSkating", cfg.EnableCompetitiveSkating);

                string dashfallJson = ExtractSection(clean, "Dashfall");
                string compAdjustJson = ExtractSection(clean, "CompAdjust");
                string compTweaksJson = ExtractSection(clean, "CompTweaks");

                if (!string.IsNullOrEmpty(dashfallJson)) JsonUtility.FromJsonOverwrite(dashfallJson, cfg.Dashfall);
                if (!string.IsNullOrEmpty(compAdjustJson)) JsonUtility.FromJsonOverwrite(compAdjustJson, cfg.CompAdjust);
                if (!string.IsNullOrEmpty(compTweaksJson)) JsonUtility.FromJsonOverwrite(compTweaksJson, cfg.CompTweaks);
                string skatingJson = ExtractSection(clean, "CompetitiveSkating");
                if (!string.IsNullOrEmpty(skatingJson)) {
                    if (cfg.CompetitiveSkating == null) cfg.CompetitiveSkating = new CompetitiveSkatingConfig();
                    JsonUtility.FromJsonOverwrite(skatingJson, cfg.CompetitiveSkating);
                }
                // NOTE: no ExtractSection(clean, "Admin") here, by design.

                Config = cfg;

                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null && nm.IsServer) {
                    SyncFeatureStates(cfg);
                    NotifySubModReconcile();
                }
            }
            catch (Exception ex) {
                LogWarning("LoadFromJson failed: " + ex.Message);
            }
        }

        // True when the on-disk file should be rewritten to reach the current
        // schema: either the version differs, or a known field/section is
        // absent (a safety net for a field added without a version bump).
        private static bool NeedsUpgrade(string clean) {
            if (ParseConfigVersion(clean) != ServerConfig.CURRENT_VERSION)
                return true;

            return !clean.Contains("\"GoalieSlidingReachReduction\"")
                || !clean.Contains("\"GoalieSlidingReachScale\"")
                || !clean.Contains("\"CompAdjust\"")
                || !clean.Contains("\"EnableDashfall\"")
                || !clean.Contains("\"EnableCompAdjust\"")
                || !clean.Contains("\"EnableCompTweaks\"")
                || !clean.Contains("\"Admin\"")
                || !clean.Contains("\"EditorPassword\"")
                // v18: PuckModifier integration fields — one representative
                // field is enough to detect a pre-v18 file, same pattern as
                // every check above.
                //
                // It has to be a field that EXISTS. This named PuckCatchGenerosity,
                // which no config class declares, so the writer never emits it and
                // this method returned true for every file ever loaded: a hand-edited
                // config was backed up and rewritten, its comments stripped, on every
                // launch and every /reload, and an untouched one logged the "upgrade
                // wanted but the result is byte-identical" warning instead.
                || !clean.Contains("\"PuckGravityMultiplier\"")
                // v20: the CompetitiveSkating section and its master flag.
                || !clean.Contains("\"EnableCompetitiveSkating\"")
                || !clean.Contains("\"CompetitiveSkating\"")
                // v21: Slash.
                || !clean.Contains("\"SlashDisabled\"")
                // v22: end-zone glass ramp.
                || !clean.Contains("\"EndGlassExtraHeight\"")
                // v25: sticks cannot move bodies.
                || !clean.Contains("\"StickImmovableGoaliePads\"")
                // v26: legacy stamina rounding (B1551).
                || !clean.Contains("\"LegacyStaminaRounding\"")
                // v27: recovery half of the legacy stamina rounding, crouch trace.
                || !clean.Contains("\"LegacyStaminaRecoveryRounding\"")
                || !clean.Contains("\"DebugCrouchTrace\"")
                // v28: a stick follows a teleported body.
                || !clean.Contains("\"StickFollowsBodyTeleport\"")
                // v29: the object sync clock catches up after a server stall.
                || !clean.Contains("\"SyncClockCatchUp\"")
                // v30: stamina trace.
                || !clean.Contains("\"DebugStaminaTrace\"")
                // v31: speed trace.
                || !clean.Contains("\"DebugSpeedTrace\"")
                // v32: slash put-back and its trace.
                || !clean.Contains("\"SlashPutBack\"")
                || !clean.Contains("\"DebugSlashTrace\"")
                // v33: a free blade turned past the vanilla range is kept out of the ice.
                || !clean.Contains("\"FreeBladeKeepAboveIce\"")
                || !clean.Contains("\"FreeBladeIceClearance\"")
                // v34: stick on goalie leg pads has its own switch.
                || !clean.Contains("\"StickPadCollision\"")
                // v35: goalie blocker and goalie glove, one switch each. v36 to v38
                // changed what their numbers mean and added no field, so those are
                // caught by the version alone. See MigrateGoalieGloveBlocker.
                || !clean.Contains("\"EnableGoalieBlocker\"")
                || !clean.Contains("\"EnableGoalieGlove\"")
                // v39, added after its first test builds had written files out.
                || !clean.Contains("\"GoalieGloveReachOut\"")
                || !clean.Contains("\"GoalieBlockerTilt\"")
                // v40: stick anti-slingshot.
                || !clean.Contains("\"EnableStickAntiSlingshot\"")
                // v41: anti-slingshot return eases from MaxSpeed to MinSpeed.
                || !clean.Contains("\"StickAntiSlingshotMinSpeed\"")
                // v42: stuck stick distances.
                || !clean.Contains("\"StickStuckDistance\"")
                // v43: stick unstuck as its own toggle.
                || !clean.Contains("\"StickUnstuck\"")
                // v44: goalie leg pad position offset.
                || !clean.Contains("\"GoaliePadOffsetX\"")
                // v45: no grunt for a puck on goalie equipment.
                || !clean.Contains("\"MuteGoalieEquipmentGrunt\"")
                // v46: a custom (longer, curved) blade is kept as high as the stock one.
                || !clean.Contains("\"CustomBladeKeepAboveIce\"")
                || !clean.Contains("\"CustomBladeIceClearance\"")
                // v47: every blade length reaches as far as the stock blade.
                || !clean.Contains("\"CustomBladeEqualReach\"")
                // v48: blade length on the CURVE tab is a server switch.
                || !clean.Contains("\"CurvedStickBladeLengthEnabled\"")
                // v49 on the flex branch: stick momentum and flex.
                || !clean.Contains("\"EnableStickFlex\"")
                // v50 changed what the stick flex thresholds mean and added no field. See
                // MigrateStickFlexScales. v51: only shots count.
                || !clean.Contains("\"StickFlexMinShotSpeed\"")
                // v52: a speed multiplier for shots only.
                || !clean.Contains("\"StickFlexShotSpeedMultiplier\"")
                // v53: the flex is drawn.
                || !clean.Contains("\"StickFlexVisual\"")
                // v54: a swing has to last, and the default swing and slam scales moved.
                // See MigrateStickFlexScales.
                || !clean.Contains("\"StickFlexMomentumFullTime\"")
                // v56: a slam counts for how far the blade came down too.
                || !clean.Contains("\"StickFlexSlamFullHeight\"")
                // The dev branch counted 49 and 50 while the flex branch counted 49 to 57;
                // merged, they are 58 and 59.
                // v49 on the dev branch, v58 merged: a stick slammed down hard no longer
                // turns end for end.
                || !clean.Contains("\"StickFlipFix\"")
                || !clean.Contains("\"StickFlipFixMinDistance\"")
                // v50 on the dev branch, v59 merged: with slash disabled, only the blade stays vanilla, and sticks pushed
                // hard enough above it pass through each other.
                || !clean.Contains("\"SlashVanillaFromBlade\"")
                || !clean.Contains("\"SlashPassThrough\"")
                || !clean.Contains("\"SlashPassThroughPush\"")
                // v60: the shaft bows away from its player, and the side can be turned.
                || !clean.Contains("\"StickFlexVisualTurn\"")
                || !clean.Contains("\"StickFlexPressBonus\"")
                // v66: each player's own flex, from the FLEX tab.
                || !clean.Contains("\"StickFlexPersonal\"")
                // v67: a swing and a slam both need a wind-up that took time.
                || !clean.Contains("\"StickFlexMomentumMinTime\"")
                || !clean.Contains("\"StickFlexSlamMinAirTime\"")
                // v70 on the flex branch: tips, deflections and handling taps are not shots.
                || !clean.Contains("\"StickFlexHandlingTime\"")
                // v61 (v51 on the branch without flex): stick unstuck for the shaft alone.
                || !clean.Contains("\"StickShaftUnstuck\"")
                || !clean.Contains("\"StickShaftStuckDistance\"")
                // v62 (v52 on the branch without flex): a stick has to be held by something to count as stuck.
                || !clean.Contains("\"StickUnstuckNeedsContact\"")
                || !clean.Contains("\"StickUnstuckContactTime\"")
                || !clean.Contains("\"StickBladeUnstuck\"")
                || !clean.Contains("\"StickBladeStuckDistance\"")
                // v69 (v53 on the branch without flex): the body collider radius factors are
                // skater only, goalies have their own.
                || !clean.Contains("\"GoalieTorsoColliderRadiusFactor\"")
                || !clean.Contains("\"GoalieHeadColliderRadiusFactor\"");
        }

        // Read the integer ConfigVersion, or -1 if absent/unparseable.  Parsing
        // the number (rather than substring-matching the literal) avoids "12"
        // spuriously matching "120", and correctly flags a newer file (e.g. 13)
        // as a version mismatch.
        private static int ParseConfigVersion(string json) {
            var m = Regex.Match(json, "\"ConfigVersion\"\\s*:\\s*(-?\\d+)");
            return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : -1;
        }

        // Soft hand-off to CompetitiveAdjustmentsGameMod.ApplySubModEnables.
        // Lives behind a try so config code stays independent of the entry
        // point's lifecycle in case the type is not loaded yet.
        private static void NotifySubModReconcile() {
            try { CompetitiveAdjustmentsGameMod.NotifyConfigReloaded(); }
            catch { }
        }

        // Top-level boolean extraction.  Matches `"Name": true|false` at any
        // depth but the brace-aware parser would be overkill for three flags
        // that always live at the outermost level; this regex is sufficient.
        private static bool ExtractTopLevelBool(string json, string fieldName, bool defaultVal) {
            var m = Regex.Match(json, $"\"{Regex.Escape(fieldName)}\"\\s*:\\s*(true|false)");
            return m.Success ? bool.Parse(m.Groups[1].Value) : defaultVal;
        }

        // Brace-counting extraction of a named JSON object section.
        private static string ExtractSection(string json, string sectionName) {
            string key = $"\"{sectionName}\"";
            int keyIdx = json.IndexOf(key);
            if (keyIdx < 0) return null;

            int colonIdx = json.IndexOf(':', keyIdx + key.Length);
            if (colonIdx < 0) return null;

            int start = json.IndexOf('{', colonIdx + 1);
            if (start < 0) return null;

            int depth = 1;
            int i = start + 1;
            while (i < json.Length && depth > 0) {
                if (json[i] == '{') depth++;
                else if (json[i] == '}') depth--;
                i++;
            }
            return depth == 0 ? json.Substring(start, i - start) : null;
        }

        private static void SyncFeatureStates(ServerConfig cfg) {
            try {
                // Read through DashfallEffective so EnableDashfall=false also
                // drops the static feature flags to false.  Without this the
                // GoalieDashExtend / Stances Harmony patches would keep
                // running based on cfg.Dashfall even when the master flag
                // says the section is off.
                var df = DashfallEffective;
                DashFallMod.GoalieDashExtend.Enabled = df.GoalieDashExtendEnabled;
                DashFallMod.Stances.Enabled = df.GoalieStancesEnabled;
            }
            catch { }
        }

        public static void Log(string message) {
            Debug.Log("[COMPADJUST] " + message);
        }

        public static void LogWarning(string message) {
            Debug.LogWarning("[COMPADJUST] " + message);
        }

        public static void LogError(string message) {
            Debug.LogError("[COMPADJUST] " + message);
        }

        public static void Dbg(string message) {
            if (Config.Dashfall.EnableDebugLogs) Log(message);
        }
    }
}
