// CompetitiveSkating.Config.cs
// Server config for the CompetitiveSkating section: lateral skating (hold left / right)
// and the carve stance, plus the skating model that came with them.
//
// Ported from the standalone CompetitiveSkating plugin (v1041). The values below are
// that plugin's shipped tuning, so a server that turns the section on skates the way it
// did there. Two things were deliberately left behind:
//   - the crossover rhythm boost (timing left/right switches for extra push), and
//   - the tackle threshold overrides, which CompTweaks already owns (Tackle* fields).
//
// The section lives in CompetitiveAdjustments.json as "CompetitiveSkating", gated by the
// top-level "EnableCompetitiveSkating" flag. See ServerConfig for the stitching.

using System;

namespace CompetitiveAdjustments {
    [Serializable]
    public class CompetitiveSkatingConfig {
        // --- Lateral skating ---
        // Sideways speed is its own channel: the server strips the sideways part of a
        // skater's velocity before the game's movement runs and puts back the value it
        // integrates here, so forward skating and the lateral push do not fight.
        public float ForwardMaxLateralSpeed = 11f;
        public float BackwardMaxLateralSpeed = 10.5f;
        public float ForwardLateralAcceleration = 27f;
        public float BackwardLateralAcceleration = 25f;
        // Shape of the acceleration falloff as lateral speed nears its cap. Higher means
        // more of the push arrives early.
        public float AccelerationCurve = 1.5f;
        // Holding one direction raises the lateral cap, up to this multiplier after
        // LateralChargeSeconds.
        public float LateralChargedSpeedMultiplier = 1.18f;
        public float LateralChargeSeconds = 1.6f;
        // How fast the push fades once the key is released (thrust units per second).
        public float ResidualPushDecay = 1.5f;
        // Friction on lateral speed while coasting, blended by how fast the skater is.
        public float HighSpeedGlideFriction = 0.08f;
        public float LowSpeedGlideFriction = 1.12f;
        // Share of the lateral speed lost to friction that is handed to forward speed.
        public float LateralToForwardTransfer = 0.2f;
        // Stamina per second for a lateral push, and the extra cost of pushing against
        // the direction already being travelled.
        public float BaseStaminaDrain = 0.14f;
        public float TransitionTaxMultiplier = 1.7f;

        // --- Lateral skating while sprinting ---
        // A sprinting lateral push tops out this far below sprint speed.
        public float SprintLateralBelowForward = 0.75f;
        // Lateral acceleration once already at base speed while sprinting.
        public float SprintLateralBandAccel = 1.75f;
        // How fast lateral speed above base speed bleeds off when not sprinting.
        public float SprintLateralCoastBleed = 1f;

        // --- Carve ---
        // Carving is a slide with both lateral inputs held: sideways speed is killed and
        // partly converted to forward speed, and turning is boosted.
        public float PowerStanceTurnBoost = 1.1f;
        public float PowerStanceStaminaDrain = 0.15f;

        // --- Forward / backward skating ---
        // Extra acceleration from a standstill, fading as speed approaches the cap.
        public float ExplosiveStartMultiplier = 2.5f;
        // Extra braking when the move input opposes the direction of travel.
        public float DirectionalBrakeMultiplier = 2.5f;
        public float SprintAccelBoostMultiplier = 2.2f;
        // Stamina handed back per second while sprinting, offsetting the sprint drain.
        public float SprintStaminaRefundRate = 0.15f;
        public float SprintOverspeedBoost = 0.4f;
        public float SkaterForwardCurve = 3.2f;
        public float SkaterBackwardCurve = 3.3f;
        // Backward top speed, as a fraction of forward sprint speed (sprinting) and of
        // forward base speed (not sprinting).
        public float BackwardTopFraction = 0.95f;
        public float BackwardTopFractionNormal = 1f;
        public float BackwardOverCapBleed = 0.6f;
        public float BackwardAccelBoost = 1f;

        // --- Edgework ---
        // Turning carries forward speed round with the skater. Yaw changes per tick up to
        // the dead zone keep all of it; by the full-scrub angle only MinSpeedRetention is
        // kept.
        public float EdgeworkScrubDeadZone = 2f;
        public float EdgeworkFullScrubAngle = 8f;
        public float EdgeworkMinSpeedRetention = 0.85f;

        // --- Speed limits ---
        public float SprintCoastBleedRate = 0.5f;
        public float AirOverspeedBleedRate = 0.1f;
        // Largest speed gain in one tick above sprint speed before it is clamped.
        public float MaxVelocitySpikePerFrame = 1.5f;
        public float GlobalMaxGroundSpeed = 14.5f;
        public float GlobalMaxAirSpeed = 10.5f;

        // --- Body contact ---
        // Seconds after a body hit during which lost speed is not handed back.
        public float BodyHitNoRestoreTime = 0.3f;
        // Makes the skater being rammed lighter in the collision, so a hit moves them
        // rather than stopping the hitter dead.
        public bool SoftenBodyHits = true;
        public float RammedInverseMass = 0.4f;
        public float RamSpeedMargin = 2.5f;
        public float RamSpeedFull = 5f;
        // Bumping an opponent from behind passes speed on instead of ramming them.
        public bool RearBumpTransfer = true;
        public float RearBumpElasticity = 0.75f;
        public float RearBumpDot = 0.5f;
        public float RearBumpMinSpeed = 2f;
        public float RearBumpMaxGain = 2f;
        public float FallenHitInverseMass = 0.12f;
        public float DiveTripSpeed = 2.5f;

        // --- Separation ---
        // First mover: the skater who commits to a move away from a nearby opponent
        // first gets a short burst, unless the opponent reacted inside ReactionWindow.
        public bool FirstMoverBurst = true;
        public float FirstMoveRange = 3.5f;
        public float ReactionWindow = 0.3f;
        public float FirstMoveAccel = 2f;
        public float FirstMoveTime = 0.35f;
        public float FirstMoveCooldown = 1.2f;
        public float FirstMoveStamina = 0.02f;
        public float FirstMoveAwayDot = 0.2f;
        // Pressure escape: extra acceleration away from an opponent who is closing fast.
        public bool PressureEscape = true;
        public float EscapeRange = 4.5f;
        public float EscapeMinClosing = 2.5f;
        public float EscapeFullClosing = 5.5f;
        public float EscapeAccel = 2f;
        public float EscapeAwayDot = 0.2f;
        public float EscapeStaminaPerSecond = 0.04f;
    }
}
