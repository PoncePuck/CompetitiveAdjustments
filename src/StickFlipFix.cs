// File: StickFlipFix.cs
// Stick flip fix: a stick slammed down hard no longer turns end for end.
//
// WHAT HAPPENS IN THE GAME. StickPositioner turns an aim pivot (raycastOrigin) by the
// stick aim and shoots a ray along it. Where the ray lands on the ice it does not use
// the landing point: it takes the point at full reach (2.5 m) along the ray and drops
// it straight onto the ice. So the steeper the aim, the closer the blade target comes
// to the spot under the pivot, and with the aim straight down it is exactly under it.
//
// The rest of the stick's pose hangs on the line from that spot to the pivot.
// GetBladeTargetFocusPointLocalPosition pushes the point the stick is aimed FROM (the
// focus point) back along that line, away from the blade target, by whatever is left
// of the reach, and the stick is pulled into the direction focus point -> blade target.
// With the blade target in front of the pivot the focus point is behind the player
// and the stick points forward. Let the blade target cross to the other side of the
// pivot and the line turns round: the focus point jumps some five metres to the front
// of the player, and the pose the stick is pulled into is the same stick turned half a
// turn about the vertical, blade at the skates and knob out in front.
//
// The aim input stops at 80 degrees down, ten short of that. But the pivot does not
// follow the input directly: it is driven toward it by a PID controller, and nothing
// holds the result to the input's range, so a fast, long swing down can carry the
// pivot past where it was told to stop. Past 90 degrees for a
// few ticks is enough: the stick is thrown round and comes back when the pivot does.
// The pivot is also a child of the body, so a body that leans gets there sooner.
// This is the unmodded game; it does it without any plugin loaded.
//
// WHAT THIS DOES. Wherever the game is about to use the blade target position, the
// distance from the pivot to it is measured the way the game measures it (level in the
// positioner's own space) along the direction the aim is turned to. If that is less
// than StickFlipFixMinDistance, the position is moved forward along that direction,
// level with the ice, until it is. The blade target therefore never reaches the spot
// under the pivot, let alone crosses it, and the line the stick's pose hangs on can no
// longer turn round. The aim pivot and its controller are not touched, so the swing
// itself, overshoot included, feels as it did.
//
// At the steepest aim the input allows, with the body upright, the blade target is
// 0.43 m in front of the pivot (2.5 m x cos 80). The default 0.2 m is well inside
// that, so nothing changes until the pivot has overshot by about five degrees.
//
// Server only: the stick is simulated on the server from these targets, and on a
// client the blade target places nothing but sounds.

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickFlipFix
    {
        // The config value is held to this range. Below the first the pose is so close
        // to the turn-round that a small lean still swings the stick far to the side;
        // above the second the fix would start to move the stick at aims the game
        // allows on purpose.
        private const float MinDistanceFloor = 0.05f;
        private const float MinDistanceCeiling = 0.4f;
        private const float DefaultMinDistance = 0.2f;

        // A body lying this far over has no "level, in front" left to hold the stick
        // to (the cosine of about 75 degrees). Left to the game.
        private const float MinLevelShare = 0.25f;

        private static float _nextDebugAt;
        private static bool _loggedError;

        private static string Who(Player player) => player != null ? $"{player.Username}" : "a player";

        /// <summary>
        /// Moves <paramref name="hitPosition"/> forward along the aim's heading when it is
        /// closer than the configured distance in front of the aim pivot, or behind it.
        /// <paramref name="aimAngle"/> is the pivot's angle: x down, y to the side.
        /// </summary>
        internal static void Hold(StickPositioner positioner, GameObject raycastOrigin, Vector2 aimAngle,
                                  ref Vector3 hitPosition, bool report)
        {
            try
            {
                var cfg = StickAngleRefs.Cfg;
                if (cfg == null || !cfg.StickFlipFix) return;
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
                if (positioner == null || raycastOrigin == null) return;

                // Written this way round so a NaN in the config falls back too.
                float minDistance = cfg.StickFlipFixMinDistance;
                if (!(minDistance >= MinDistanceFloor)) minDistance = float.IsNaN(minDistance) ? DefaultMinDistance : MinDistanceFloor;
                if (minDistance > MinDistanceCeiling) minDistance = MinDistanceCeiling;

                // The direction the aim is turned to, level in the positioner's own
                // space. Taken from the angle and not from the ray: past straight down
                // the ray itself points backwards, which is the whole problem.
                float yaw = aimAngle.y * Mathf.Deg2Rad;
                if (float.IsNaN(yaw) || float.IsInfinity(yaw)) return;
                Vector3 headingLocal = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));

                // From the pivot to the blade target, as the game works it out in
                // GetBladeTargetFocusPointLocalPosition: in the positioner's space, with
                // the height dropped.
                Transform frame = positioner.transform;
                Vector3 offsetLocal = frame.InverseTransformPoint(hitPosition) - raycastOrigin.transform.localPosition;
                offsetLocal.y = 0f;
                float ahead = Vector3.Dot(offsetLocal, headingLocal);
                if (!(ahead < minDistance)) return;

                // Moved level with the ice, so it stays on the surface it was put on.
                Vector3 headingWorld = frame.TransformDirection(headingLocal);
                headingWorld.y = 0f;
                float level = headingWorld.magnitude;
                if (!(level >= MinLevelShare)) return;
                headingWorld /= level;

                // How much one metre along that gains in the measure above. 1 for an
                // upright body of scale 1.
                Vector3 gainLocal = frame.InverseTransformVector(headingWorld);
                gainLocal.y = 0f;
                float gain = Vector3.Dot(gainLocal, headingLocal);
                if (!(gain >= MinLevelShare)) return;

                Vector3 moved = hitPosition + headingWorld * ((minDistance - ahead) / gain);
                if (float.IsNaN(moved.x) || float.IsNaN(moved.y) || float.IsNaN(moved.z)) return;
                hitPosition = moved;

                // At most twice a second, and only with debug logs on: enough to see
                // from the server log that a slam got this far, and by how much.
                if (report && Time.unscaledTime >= _nextDebugAt
                    && CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs)
                {
                    _nextDebugAt = Time.unscaledTime + 0.5f;
                    Player player = positioner.Player;
                    PluginCore.Log($"[StickFlipFix] {Who(player)}: aim at {aimAngle.x:F1} deg down, " +
                                   $"blade target was {ahead:F2} m in front of the aim pivot (negative is behind it), held at {minDistance:F2} m");
                }
            }
            catch (Exception e)
            {
                // Runs every physics tick for every stick: reported once, not per tick.
                if (_loggedError) return;
                _loggedError = true;
                PluginCore.LogError($"StickFlipFix failed (further errors suppressed): {e}");
            }
        }
    }

    // ShootRaycast hands the same position to the two methods below, one after the
    // other, and each gets its own copy, so each is corrected. Both corrections read
    // the same angle and the same transforms and so come out the same.

    // Places the blade target (and with it the shaft target, its child).
    [HarmonyPatch(typeof(StickPositioner), "PositionBladeTarget")]
    public static class StickFlipFixBladeTargetPatch
    {
        [HarmonyPrefix]
        public static void Prefix(StickPositioner __instance, ref Vector3 hitPosition,
                                  GameObject ___raycastOrigin, Vector2 ___raycastOriginAngle)
            => StickFlipFix.Hold(__instance, ___raycastOrigin, ___raycastOriginAngle, ref hitPosition, true);
    }

    // Places the point the stick is aimed from. Also reached from GetStickPose, with
    // the aim it was asked about, which is why the angle is taken from the argument.
    [HarmonyPatch(typeof(StickPositioner), "GetBladeTargetFocusPointLocalPosition")]
    public static class StickFlipFixFocusPointPatch
    {
        [HarmonyPrefix]
        public static void Prefix(StickPositioner __instance, ref Vector3 hitPosition, Vector2 aimAngle,
                                  GameObject ___raycastOrigin)
            => StickFlipFix.Hold(__instance, ___raycastOrigin, aimAngle, ref hitPosition, false);
    }
}
