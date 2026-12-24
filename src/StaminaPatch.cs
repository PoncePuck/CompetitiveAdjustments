using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace CompetitivePuckTweaks.src {
    public class StaminaPatch {
        /// <summary>What the per-tick patch keeps for one body.</summary>
        private sealed class SprintState {
            public int Frame;
            // Which prefab the body is. Asked once per body: the answer is in the object's
            // name, and reading a Unity object's name allocates a string every time.
            public bool IsGoalie;
        }

        // Keyed by the body's instance id, not its NetworkObjectId: Netcode hands those out
        // again after a despawn, and the record now says which prefab the body is. Entries
        // are removed when the body despawns (and all of them at GameOver, as before), so
        // this no longer grows across faceoffs on a server that never reaches GameOver.
        // A plain dictionary: every caller is on the main thread.
        private static readonly Dictionary<EntityId, SprintState> _states = new Dictionary<EntityId, SprintState>();

        // Goalie and attacker ship as separate prefabs, told apart by name.
        private static bool IsGoaliePrefab(PlayerBody body) =>
            body.name.IndexOf("goalie", StringComparison.OrdinalIgnoreCase) >= 0;

        // PlayerBody's own stamina settings, resolved once. Null when the field is not on
        // this build, and that value is then left as the prefab has it.
        private static readonly FieldInfo _regenerationRate = StaminaField("staminaRegenerationRate");
        private static readonly FieldInfo _sprintDrainRate = StaminaField("sprintStaminaDrainRate");
        private static readonly FieldInfo _jumpDrain = StaminaField("jumpStaminaDrain");
        private static readonly FieldInfo _twistDrain = StaminaField("twistStaminaDrain");
        private static readonly FieldInfo _dashDrain = StaminaField("dashStaminaDrain");

        private static FieldInfo StaminaField(string name) =>
            typeof(PlayerBody).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>
        /// Writes the configured stamina values onto one body. Goalie and attacker ship as
        /// separate prefabs with their own [SerializeField] stamina values, and each gets
        /// its own set: overwriting a goalie with the skater values (dashStaminaDrain above
        /// all) made goalie dashes cost less than in the base game.
        /// </summary>
        public static void ApplyTo(PlayerBody body, string when = "at spawn") {
            if (body == null || CompetitiveAdjustments.ConfigManager.Config == null) return;

            var tweaks = CompetitiveAdjustments.ConfigManager.CompTweaksEffective;
            bool goalie = IsGoaliePrefab(body);
            if (goalie) {
                _regenerationRate?.SetValue(body, tweaks.GoalieStaminaRegenerationRate);
                _sprintDrainRate?.SetValue(body, tweaks.GoalieSprintStaminaDrainRate);
                _jumpDrain?.SetValue(body, tweaks.GoalieJumpStaminaDrain);
                _twistDrain?.SetValue(body, tweaks.GoalieTwistStaminaDrain);
                _dashDrain?.SetValue(body, tweaks.GoalieDashStaminaDrain);
            }
            else {
                _regenerationRate?.SetValue(body, tweaks.StaminaRegenerationRate);
                _sprintDrainRate?.SetValue(body, tweaks.SprintStaminaDrainRate);
                _jumpDrain?.SetValue(body, tweaks.JumpStaminaDrain);
                _twistDrain?.SetValue(body, tweaks.TwistStaminaDrain);
                _dashDrain?.SetValue(body, tweaks.DashStaminaDrain);
            }

            if (StaminaTrace.Enabled)
                StaminaTrace.Written(body, goalie, goalie ? tweaks.GoalieStaminaRegenerationRate : tweaks.StaminaRegenerationRate, when);
        }

        /// <summary>
        /// The regeneration rate the body itself holds right now, which is the one the
        /// game divides by. NaN when the field is not on this build.
        /// </summary>
        public static float RegenerationRateOf(PlayerBody body) =>
            _regenerationRate != null && body != null ? (float)_regenerationRate.GetValue(body) : float.NaN;

        /// <summary>
        /// The same for every body on the ice. The values used to be written at spawn and
        /// nowhere else, so a rate changed by /reload or the admin editor did nothing until
        /// each player next respawned.
        /// </summary>
        public static void ApplyToAllBodies() {
            if (CompetitiveAdjustments.ConfigManager.Config == null) return;
            try {
                foreach (PlayerBody body in UnityEngine.Object.FindObjectsByType<PlayerBody>(FindObjectsSortMode.None))
                    ApplyTo(body, "on config apply");
            }
            catch (Exception e) {
                Debug.LogWarning("[COMPADJUST] Could not re-apply stamina values to live bodies: " + e.Message);
            }
        }

        [HarmonyPatch(typeof(PlayerBody), nameof(PlayerBody.OnNetworkSpawn))]
        public static class PlayerBody_OnNetworkSpawn_Patch {
            [HarmonyPrefix]
            public static bool Prefix(PlayerBody __instance) {
                if (CompetitiveAdjustments.ConfigManager.Config == null)
                    return true;

                ApplyTo(__instance);

                // Asked first: this is every body spawn, and the line is built before Dbg
                // can decide not to write it.
                if (CompetitiveAdjustments.ConfigManager.Config.Dashfall?.EnableDebugLogs == true)
                    CompetitiveAdjustments.ConfigManager.Dbg($"Adjusted stamina related values on PlayerBody {__instance.name}");

                return true;
            }
        }

        [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
        public static class PlayerBody_FixedUpdate_Patch {
            [HarmonyPrefix]
            public static bool Prefix(PlayerBody __instance) {
                if (CompetitiveAdjustments.ConfigManager.Config == null)
                    return true;

                EntityId id = __instance.GetEntityId();
                if (!_states.TryGetValue(id, out SprintState state)) {
                    state = new SprintState { IsGoalie = IsGoaliePrefab(__instance) };
                    _states.Add(id, state);
                }

                if (__instance.IsSprinting) {
                    state.Frame++;
                    if (state.Frame % 2 == 0) {
                        var tweaks = CompetitiveAdjustments.ConfigManager.CompTweaksEffective;
                        float offset = state.IsGoalie ? tweaks.GoalieSprintStaminaDrainRateOffset : tweaks.SprintStaminaDrainRateOffset;
                        __instance.SetStamina(__instance.Stamina + Time.fixedDeltaTime * offset * 2);
                    }
                }
                else
                    state.Frame = 0;

                return true;
            }
        }

        /// <summary>
        /// Applies the B1231 stamina rounding (see StaminaRounding in GameAccess.cs) to the
        /// game's own stamina writes: sprint drain and regeneration in FixedUpdate, and the
        /// jump, twist and dash costs. The mod's writes round themselves in SetStamina.
        ///
        /// The prefix runs after every other prefix and the postfix before every other
        /// postfix, so the pair brackets the game's write alone and the mod's own writes on
        /// either side of it are each rounded on their own, in the order B1231 did it.
        /// The state is the stamina step plus one; zero means the prefix did not run.
        /// </summary>
        [HarmonyPatch]
        public static class LegacyStaminaRounding_Patch {
            [HarmonyTargetMethods]
            public static IEnumerable<MethodBase> TargetMethods() {
                yield return AccessTools.Method(typeof(PlayerBody), "FixedUpdate");
                yield return AccessTools.Method(typeof(PlayerBody), "Jump");
                yield return AccessTools.Method(typeof(PlayerBody), "Twist", new[] { typeof(float) });
                yield return AccessTools.Method(typeof(PlayerBody), "Dash", new[] { typeof(float) });
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.Last)]
            public static void Prefix(PlayerBody __instance, out int __state) {
                __state = __instance.IsServer && StaminaRounding.Enabled ? __instance.StaminaByte() + 1 : 0;
            }

            [HarmonyPostfix]
            [HarmonyPriority(Priority.First)]
            public static void Postfix(PlayerBody __instance, int __state) {
                if (__state != 0) __instance.RoundStaminaIfByteChanged((byte)(__state - 1));
            }
        }

        [HarmonyPatch(typeof(PlayerBody), nameof(PlayerBody.OnNetworkDespawn))]
        public static class PlayerBody_OnNetworkDespawn_Patch {
            [HarmonyPrefix]
            public static void Prefix(PlayerBody __instance) {
                if (__instance != null) _states.Remove(__instance.GetEntityId());
            }
        }

        // Clear per-player sprint-frame counters when the game ends so stale
        // NetworkObjectIds from prior matches don't leak across games.
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.Server_SetGameState))]
        public static class GameManager_Server_SetGameState_Patch {
            [HarmonyPostfix]
            public static void Postfix(GamePhase? phase, int? tick, int? period, int? blueScore, int? redScore, bool? isOvertime) {
                if (phase == GamePhase.GameOver)
                    _states.Clear();
            }
        }
    }
}
