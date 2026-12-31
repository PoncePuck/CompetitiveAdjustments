using System.Runtime.CompilerServices;
using UnityEngine;
using HarmonyLib;

namespace CompetitivePuckTweaks.src
{
    [HarmonyPatch(typeof(Movement), "Start")]
    public class MovementPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Movement __instance, ref float ___turnAcceleration, ref float ___turnBrakeAcceleration, ref float ___turnMaxSpeed, ref float ___turnDrag,
                                    ref float ___maxBackwardsSpeed, ref float ___maxBackwardsSprintSpeed, ref float ___maxForwardsSpeed, ref float ___maxForwardsSprintSpeed)
        {
            if (__instance.GetPlayerBody().Player.IsReplay) return;
            ___turnDrag = PluginCore.config.TurnDrag;

            if (__instance.GetPlayerBody().Player.PlayerPosition.Role == PlayerRole.Attacker)
            {
                ___maxBackwardsSpeed = PluginCore.config.MaxBackwardsSpeed;
                ___maxBackwardsSprintSpeed = PluginCore.config.MaxBackwardsSprintSpeed;
                ___maxForwardsSpeed = PluginCore.config.MaxForwardsSpeed;
                ___maxForwardsSprintSpeed = PluginCore.config.MaxForwardsSprintSpeed;
                __instance.gameObject.AddComponent<FloatComponent>();
            }
            
            else if (__instance.GetPlayerBody().Player.PlayerPosition.Role == PlayerRole.Goalie)
            {
                ___maxBackwardsSpeed = PluginCore.config.GoalieMaxBackwardsSpeed;
                ___maxBackwardsSprintSpeed = PluginCore.config.GoalieMaxBackwardsSprintSpeed;
                ___maxForwardsSpeed = PluginCore.config.GoalieMaxForwardsSpeed;
                ___maxForwardsSprintSpeed = PluginCore.config.GoalieMaxForwardsSprintSpeed;
                ___turnMaxSpeed = PluginCore.config.GoalieTurnMaxSpeed;
                ___turnAcceleration = PluginCore.config.GoalieTurnAcceleration;
                ___turnBrakeAcceleration = PluginCore.config.GoalieTurnBrakeAcceleration;
                ___turnDrag = PluginCore.config.GoalieTurnDrag;
            }
        }
    }

    [HarmonyPatch(typeof(Movement), "FixedUpdate")]
    public class ScalingTurnSpeedPatch
    {
        // What the prefix below needs of one Movement, looked up once. It runs for every
        // skater on every physics tick, and used to ask for the body three times, the
        // config about seventeen times and the engine for the slide timer once, each tick.
        private sealed class Refs
        {
            public PlayerBody Body;
            // The component the Start postfix above adds for a skater. Null for a
            // Movement that has none.
            public FloatComponent SlideTime;
        }

        // Weak, so an entry goes with its Movement and nothing has to be removed.
        private static readonly ConditionalWeakTable<Movement, Refs> _refs = new ConditionalWeakTable<Movement, Refs>();

        [HarmonyPrefix]
        public static void Prefix(Movement __instance, ref float ___turnAcceleration, ref float ___turnBrakeAcceleration, ref float ___turnMaxSpeed,
            ref float ___forwardsAcceleration, ref float ___forwardsSprintAcceleration, ref float ___backwardsAcceleration, ref float ___backwardsSprintAcceleration)
        {
            if (!_refs.TryGetValue(__instance, out Refs refs))
            {
                refs = new Refs { Body = __instance.GetPlayerBody() };
                _refs.Add(__instance, refs);
            }

            PlayerBody body = refs.Body;
            Player player = body.Player;
            if (player.IsReplay) return;
            if (player.PlayerPosition.Role == PlayerRole.Goalie) return;

            var cfg = PluginCore.config;
            float speed = __instance.Speed;
            ___forwardsAcceleration = Mathf.Max(cfg.ForwardsAccelerationBase -
                    speed * cfg.ForwardsAccelerationScaling, cfg.ForwardsAccelerationMin);
            ___forwardsSprintAcceleration = Mathf.Max(cfg.ForwardsSprintAccelerationBase -
                    speed * cfg.ForwardsSprintAccelerationScaling, cfg.ForwardsSprintAccelerationMin);
            ___backwardsAcceleration = Mathf.Max(cfg.BackwardsAccelerationBase -
                    speed * cfg.BackwardsAccelerationScaling, cfg.BackwardsAccelerationMin);
            ___backwardsSprintAcceleration = Mathf.Max(cfg.BackwardsSprintAccelerationBase -
                    speed * cfg.BackwardsSprintAccelerationScaling, cfg.BackwardsSprintAccelerationMin);

            // Asked of the engine until it is there, then kept. For a skater it is there
            // from the first tick.
            FloatComponent slideTime = refs.SlideTime;
            if (slideTime == null)
            {
                slideTime = __instance.gameObject.GetComponent<FloatComponent>();
                if (slideTime == null) return;
                refs.SlideTime = slideTime;
            }

            if (body.IsSliding)
            {
                ___turnAcceleration = cfg.TurnAccelerationBase - speed * cfg.TurnAccelerationScaling;
                ___turnBrakeAcceleration = cfg.TurnBrakeAccelerationBase - speed * cfg.TurnBrakeAccelerationScaling;
                slideTime.value = cfg.PostSlideTurnTime;
            }
            else if (slideTime.value > 0)
            {
                slideTime.value -= Time.fixedDeltaTime;
                ___turnMaxSpeed = cfg.PostSlideTurnMax;
                ___turnAcceleration = cfg.PostSlideTurnAcceleration;
                ___turnBrakeAcceleration = cfg.PostSlideBrakeAcceleration;
            }
            else
            {
                float step = Time.fixedDeltaTime;
                ___turnBrakeAcceleration = cfg.TurnBrakeAccelerationBase - speed * cfg.TurnBrakeAccelerationScaling;
                ___turnAcceleration = cfg.TurnAccelerationBase - speed * cfg.TurnAccelerationScaling;
                float defaultTurn = cfg.TurnMaxSpeedBase - speed * cfg.TurnMaxSpeedScaling;
                if (___turnMaxSpeed - step < defaultTurn) ___turnMaxSpeed = defaultTurn;
                else ___turnMaxSpeed -= step;
            }
        }
    }

}