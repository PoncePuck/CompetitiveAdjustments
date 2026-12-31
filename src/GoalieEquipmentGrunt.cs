// GoalieEquipmentGrunt.cs
// A puck off a goalie's equipment does not make the goalie grunt.
//
// Vanilla plays the grunt from PlayerBody.Server_OnImpactReported, which the body's
// CollisionReporter raises with the strongest impact of each 0.1 s window. The leg
// pads, and this mod's blocker and glove, are colliders of the body's own rigidbody,
// so a puck stopped by a pad is an impact on the body like any other and the goalie
// grunts on every save.
//
// With MuteGoalieEquipmentGrunt on, a puck contact that lands only on a goalie's leg
// pads, blocker or glove is kept out of the reporter's impact window. A puck on the
// goalie's torso, groin or head still grunts, and so does anything that is not a
// puck (a body check, a stick).
//
// It has to be decided here, at the collision, and not in a prefix on
// Server_OnImpactReported: the reporter passes on the OTHER object (the puck) and the
// force, and by then which of the goalie's own colliders was hit is gone.
//
// Server only. The grunt is a SynchronizedAudio the server plays and replicates, so
// clients simply never hear it and nothing here needs to be synced.
//
// Config lives in CompTweaksConfig (MuteGoalieEquipmentGrunt, off by default).

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src {
    public static class GoalieEquipmentGrunt {
        internal static bool Enabled {
            get {
                var cfg = CompetitiveAdjustments.ConfigManager.CompTweaksEffective;
                return cfg != null && cfg.MuteGoalieEquipmentGrunt;
            }
        }

        /// <summary>
        /// True when <paramref name="collision"/>, as reported to a player body, is a puck
        /// that touched nothing of a goalie but leg pads, blocker or glove.
        /// </summary>
        internal static bool IsPuckOnGoalieEquipmentOnly(Component reporter, Collision collision) {
            if (reporter == null || collision == null) return false;

            GameObject other = collision.gameObject;
            if (other == null || other.GetComponent<Puck>() == null) return false;

            PlayerBody body = reporter.GetComponent<PlayerBody>();
            if (body == null) return false;

            Player player = body.Player;
            if (player == null || player.Role != PlayerRole.Goalie) return false;

            int count = collision.contactCount;
            if (count <= 0) return false;

            // Every contact point has to be on equipment. A puck caught between a pad
            // and the torso in one callback is a body hit and keeps its grunt.
            for (int i = 0; i < count; i++) {
                if (!IsEquipment(collision.GetContact(i).thisCollider))
                    return false;
            }
            return true;
        }

        private static bool IsEquipment(Collider own) {
            if (own == null) return false;
            if (own.GetComponentInParent<PlayerLegPad>() != null) return true;
            return DashFallMod.GoalieGloveBlocker.IsGloveOrBlocker(own);
        }

        // CollisionReporter.OnCollisionEnter does two things: ReportImpact, which feeds
        // the grunt, and ReportEnter, which tracks contacts. Only the first is skipped;
        // the contact bookkeeping still runs so nothing else that reads the reporter
        // sees a different history.
        [HarmonyPatch(typeof(CollisionReporter), "OnCollisionEnter")]
        public static class CollisionReporter_OnCollisionEnter_Patch {
            [HarmonyPrefix]
            public static bool Prefix(CollisionReporter __instance, Collision collision) {
                try {
                    if (!Enabled) return true;

                    var nm = NetworkManager.Singleton;
                    if (nm == null || !nm.IsServer) return true;

                    if (!IsPuckOnGoalieEquipmentOnly(__instance, collision)) return true;

                    __instance.ReportEnter(collision.gameObject);
                    return false;
                }
                catch (Exception ex) {
                    CompetitiveAdjustments.ConfigManager.LogWarning($"GoalieEquipmentGrunt collision failed: {ex.Message}");
                    return true;
                }
            }
        }
    }
}
