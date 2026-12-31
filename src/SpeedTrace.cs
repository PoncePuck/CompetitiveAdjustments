// File: SpeedTrace.cs
// Opt-in server log of what happens to a skater's speed after they let go of sprint.
// Off unless CompTweaks.DebugSpeedTrace is true, and it changes nothing either way.
//
// It exists for one report on the beta: "after sprinting, with forward still held, the
// skater loses a lot more speed than before". The game's movement code is the same in
// B1231 and the beta: above the non-sprint cap it stops accelerating and the speed
// bleeds off through Movement's drag, 2.5% a second at the script defaults, until it is
// back under the cap. The numbers it runs on are stored on the prefab, though, and the
// mod and other mods write on the body too, so the code alone does not say what a body
// does. The log does:
//
//   sprint OFF   One line the tick sprint ends: the speed, the inputs the server holds,
//                and every value the game's movement runs on for that body.
//   +0.5s ...    Then one line every half second for four seconds: the speed, how much
//                it changed, how much of that change the game's own drag and
//                acceleration account for with those values, and how much they do not
//                ("other": a collision, a brake, another patch).
//
// Server only.

using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class SpeedTrace
    {
        private sealed class State
        {
            public bool Seen;
            public bool Sprinting;
            public float LastSpeed;

            public bool Open;
            public float OpenedAt;
            public float NextLineAt;
            public float LineStartSpeed;
            public float Explained;
            public int Ticks;
            public int ForwardTicks;
            public int BackwardTicks;
            public int StoppingTicks;
            public int SlidingTicks;
            public int AirborneTicks;
            public float AmbientMax;
        }

        private const float WindowSeconds = 4f;
        private const float LineSeconds = 0.5f;

        private static readonly ConditionalWeakTable<PlayerBody, State> States =
            new ConditionalWeakTable<PlayerBody, State>();

        // Movement keeps what it runs on private. Any of these may be missing on some
        // build; that value is then reported as n/a and left out of the sums.
        private static readonly AccessTools.FieldRef<Movement, float> Drag = Field("drag");
        private static readonly AccessTools.FieldRef<Movement, float> OverspeedDrag = Field("overspeedDrag");
        private static readonly AccessTools.FieldRef<Movement, float> BrakeAcceleration = Field("brakeAcceleration");
        private static readonly AccessTools.FieldRef<Movement, float> CurrentMaxSpeed = Field("currentMaxSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> CurrentAcceleration = Field("currentAcceleration");
        private static readonly AccessTools.FieldRef<Movement, float> MaxForwardsSpeed = Field("maxForwardsSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> MaxForwardsSprintSpeed = Field("maxForwardsSprintSpeed");
        private static readonly AccessTools.FieldRef<Movement, float> ForwardsAcceleration = Field("forwardsAcceleration");

        private static AccessTools.FieldRef<Movement, float> Field(string name)
        {
            try { return AccessTools.FieldRefAccess<Movement, float>(name); }
            catch { return null; }
        }

        private static float Read(AccessTools.FieldRef<Movement, float> field, Movement movement) =>
            field != null ? field(movement) : float.NaN;

        private static string Show(float value, string format = "F3") =>
            float.IsNaN(value) ? "n/a" : value.ToString(format);

        public static bool Enabled
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config != null && config.CompTweaks != null && config.CompTweaks.DebugSpeedTrace;
            }
        }

        private static void Log(PlayerBody body, string what)
        {
            var player = body.Player;
            string who = player != null ? $"{player.Username} ({player.Role})" : body.name;
            Debug.Log($"[COMPADJUST][SpeedTrace] t={Time.time:F2} {who}: {what}");
        }

        /// <summary>
        /// The speed change the game's own Movement.Move makes in one tick with the
        /// body in this state: its acceleration or brake, then its drags.
        /// </summary>
        private static float GameDelta(PlayerBody body, Movement movement, float speed)
        {
            if (!body.IsGrounded) return 0f;
            float step = Time.fixedDeltaTime;
            float delta = 0f;

            bool forwards = movement.IsMovingForwards;
            if (movement.MoveForwards || movement.MoveBackwards)
            {
                bool withTravel = movement.MoveForwards == forwards;
                if (withTravel)
                {
                    float cap = Read(CurrentMaxSpeed, movement);
                    float acceleration = Read(CurrentAcceleration, movement);
                    if (!float.IsNaN(cap) && !float.IsNaN(acceleration) && speed < cap) delta += acceleration * step;
                }
                else
                {
                    float brake = Read(BrakeAcceleration, movement);
                    if (!float.IsNaN(brake)) delta -= brake * step;
                }
            }

            float drag = speed > movement.MaximumSpeed ? Read(OverspeedDrag, movement) : Read(Drag, movement);
            if (float.IsNaN(drag)) drag = 0f;
            delta -= speed * (drag + movement.AmbientDrag + body.Rigidbody.linearDamping) * step;
            return delta;
        }

        public static void AfterTick(PlayerBody body)
        {
            if (body == null || !body.IsServer) return;
            var player = body.Player;
            if (player == null || player.IsReplay) return;
            Movement movement = body.Movement;
            if (movement == null) return;

            State state = States.GetOrCreateValue(body);
            bool sprinting = body.IsSprinting;
            float speed = movement.Speed;

            if (state.Seen)
            {
                if (state.Sprinting && !sprinting) Open(body, movement, state, speed);
                else if (state.Open && sprinting)
                {
                    Line(body, state, speed);
                    Log(body, "sprinting again, trace of this release ends");
                    state.Open = false;
                }

                if (state.Open)
                {
                    state.Ticks++;
                    state.Explained += GameDelta(body, movement, state.LastSpeed);
                    if (movement.MoveForwards) state.ForwardTicks++;
                    if (movement.MoveBackwards) state.BackwardTicks++;
                    if (body.IsStopping) state.StoppingTicks++;
                    if (body.IsSliding) state.SlidingTicks++;
                    if (!body.IsGrounded) state.AirborneTicks++;
                    if (movement.AmbientDrag > state.AmbientMax) state.AmbientMax = movement.AmbientDrag;

                    if (Time.time >= state.NextLineAt)
                    {
                        Line(body, state, speed);
                        if (Time.time - state.OpenedAt >= WindowSeconds - 0.001f) state.Open = false;
                    }
                }
            }

            state.Seen = true;
            state.Sprinting = sprinting;
            state.LastSpeed = speed;
        }

        private static void Open(PlayerBody body, Movement movement, State state, float speed)
        {
            state.Open = true;
            state.OpenedAt = Time.time;
            ResetLine(state, speed);

            var config = CompetitiveAdjustments.ConfigManager.Config;
            string sections = config == null ? "no config"
                : $"CompTweaks section {(config.EnableCompTweaks ? "on" : "OFF")}, "
                  + $"CompetitiveSkating section {(config.EnableCompetitiveSkating ? "on" : "off")}";
            var input = body.Player.PlayerInput;
            string sprintKey = input != null ? input.SprintInput.ServerValue.ToString() : "n/a";

            Log(body, $"sprint OFF at speed {speed:F2} | sprint key held={sprintKey} stamina={body.Stamina:F2} "
                      + $"forward={movement.MoveForwards} back={movement.MoveBackwards} stopping={body.IsStopping} "
                      + $"sliding={body.IsSliding} grounded={body.IsGrounded} | the game moves this body on: "
                      + $"cap {Show(Read(MaxForwardsSpeed, movement), "F2")}, sprint cap {Show(Read(MaxForwardsSprintSpeed, movement), "F2")}, "
                      + $"acceleration {Show(Read(ForwardsAcceleration, movement), "F2")}, "
                      + $"drag {Show(Read(Drag, movement))}, overspeed drag {Show(Read(OverspeedDrag, movement))} "
                      + $"(used above {movement.MaximumSpeed:F2}), ambient drag {movement.AmbientDrag:F3}, "
                      + $"rigidbody damping {body.Rigidbody.linearDamping:F3}, tick {Time.fixedDeltaTime * 1000f:F1} ms | {sections}");
        }

        private static void ResetLine(State state, float speed)
        {
            state.NextLineAt = Time.time + LineSeconds;
            state.LineStartSpeed = speed;
            state.Explained = 0f;
            state.Ticks = 0;
            state.ForwardTicks = 0;
            state.BackwardTicks = 0;
            state.StoppingTicks = 0;
            state.SlidingTicks = 0;
            state.AirborneTicks = 0;
            state.AmbientMax = 0f;
        }

        private static void Line(PlayerBody body, State state, float speed)
        {
            if (state.Ticks == 0) return;
            try
            {
                float change = speed - state.LineStartSpeed;
                float other = change - state.Explained;
                Log(body, $"+{Time.time - state.OpenedAt:F1}s speed {speed:F2} ({change:+0.00;-0.00}): "
                          + $"the game's own drag and acceleration account for {state.Explained:+0.00;-0.00}, "
                          + $"other {other:+0.00;-0.00} | of {state.Ticks} ticks: forward held {state.ForwardTicks}, "
                          + $"back {state.BackwardTicks}, stopping {state.StoppingTicks}, sliding {state.SlidingTicks}, "
                          + $"airborne {state.AirborneTicks}; ambient drag up to {state.AmbientMax:F3}");
            }
            catch { }
            ResetLine(state, speed);
        }
    }

    // Last of the postfixes, so the speed read is the one the tick ends with.
    [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
    [HarmonyPriority(Priority.Last)]
    public static class SpeedTraceTickPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerBody __instance)
        {
            if (!SpeedTrace.Enabled) return;
            try { SpeedTrace.AfterTick(__instance); }
            catch { /* a diagnostic never breaks the tick */ }
        }
    }
}
