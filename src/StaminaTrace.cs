// File: StaminaTrace.cs
// Opt-in server log of what stamina recovery really does. Off unless
// CompTweaks.DebugStaminaTrace is true, and it changes nothing either way.
//
// It exists for one report on the beta: "changing StaminaRegenerationRate doesn't do
// anything". By the code the rate is written onto each body when it spawns (and on
// /reload or an admin edit) and the game then adds fixedDeltaTime / rate every tick the
// player is not sprinting. The log says which link of that chain is not holding:
//
//   rates written   One line per body when the values go on: which prefab the body is,
//                   the rate asked for and the rate read back off the body afterwards,
//                   and whether the CompTweaks section is on at all (off means the
//                   defaults are written whatever the file says).
//   recovered       One line per stretch of recovery (not sprinting, bar not full) of a
//                   second or more: where the bar went, in how much game time and how
//                   much real time, what the body's rate should have added over those
//                   ticks, what was really added, and what was taken off by drains in
//                   the same stretch. Measured after every patch of the tick has run, so
//                   whatever writes stamina is in the numbers.
//
// Server only.

using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StaminaTrace
    {
        private sealed class State
        {
            public bool Seen;
            public float Last;

            // The stretch of recovery being measured.
            public bool Open;
            public float StartStamina;
            public double StartReal;
            public int Ticks;
            public float Seconds;
            public float Expected;
            public float Gained;
            public float Lost;
            public int LossTicks;
        }

        // A stretch shorter than this is not worth a line.
        private const float MinSeconds = 1f;

        // A stretch still open after this long is reported and started again, so a bar
        // that never fills (something keeps draining it) shows up too.
        private const float MaxSeconds = 15f;

        private static readonly ConditionalWeakTable<PlayerBody, State> States =
            new ConditionalWeakTable<PlayerBody, State>();

        public static bool Enabled
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config != null && config.CompTweaks != null && config.CompTweaks.DebugStaminaTrace;
            }
        }

        private static string Who(PlayerBody body)
        {
            var player = body.Player;
            return player != null ? $"{player.Username} ({player.Role})" : body.name;
        }

        private static string Switches()
        {
            var config = CompetitiveAdjustments.ConfigManager.Config;
            if (config == null || config.CompTweaks == null) return "no config";
            string section = config.EnableCompTweaks
                ? "CompTweaks section on"
                : "CompTweaks section OFF (EnableCompTweaks is false, so the default rates are in use, not the file's)";
            string rounding = !config.CompTweaks.LegacyStaminaRounding
                ? "legacy rounding off"
                : config.CompTweaks.LegacyStaminaRecoveryRounding
                    ? "legacy rounding on, recovery rounded too (a full bar takes a whole number of ticks per 1/255 step)"
                    : "legacy rounding on for drains only";
            return section + ", " + rounding;
        }

        /// <summary>After the stamina values were written onto a body.</summary>
        public static void Written(PlayerBody body, bool goaliePrefab, float askedRate, string when)
        {
            if (!Enabled || body == null) return;
            try
            {
                float onBody = StaminaPatch.RegenerationRateOf(body);
                string key = goaliePrefab ? "GoalieStaminaRegenerationRate" : "StaminaRegenerationRate";
                string held = float.IsNaN(onBody)
                    ? "the body has no such field on this build, NOTHING was written"
                    : Mathf.Approximately(onBody, askedRate)
                        ? $"the body now holds {onBody:F2}"
                        : $"the body holds {onBody:F2} INSTEAD";
                Debug.Log($"[COMPADJUST][StaminaTrace] t={Time.time:F2} rates written {when} to '{body.name}' "
                          + $"({(goaliePrefab ? "goalie" : "skater")} prefab, so {key} = {askedRate:F2}): {held}. "
                          + $"A full bar should take {askedRate:F2} s. {Switches()}.");
            }
            catch { }
        }

        /// <summary>Once per body per physics tick, after everything else in the tick.</summary>
        public static void AfterTick(PlayerBody body)
        {
            if (body == null || !body.IsServer) return;
            var player = body.Player;
            if (player == null || player.IsReplay) return;

            State state = States.GetOrCreateValue(body);
            float now = body.Stamina;
            if (!state.Seen)
            {
                state.Seen = true;
                state.Last = now;
                return;
            }

            float before = state.Last;
            float delta = now - before;
            state.Last = now;

            // The game's own condition for a tick of recovery.
            bool recovering = !body.IsSprinting && before < 1f;
            if (!recovering)
            {
                if (state.Open) Close(body, state, before);
                return;
            }

            float step = Time.fixedDeltaTime;
            if (!state.Open)
            {
                state.Open = true;
                state.StartStamina = before;
                state.StartReal = Time.realtimeSinceStartupAsDouble;
                state.Ticks = 0;
                state.Seconds = 0f;
                state.Expected = 0f;
                state.Gained = 0f;
                state.Lost = 0f;
                state.LossTicks = 0;
            }

            float rate = StaminaPatch.RegenerationRateOf(body);
            state.Ticks++;
            state.Seconds += step;
            if (rate > 0f) state.Expected += Mathf.Min(step / rate, 1f - before);
            if (delta > 0f) state.Gained += delta;
            else if (delta < 0f)
            {
                state.Lost -= delta;
                state.LossTicks++;
            }

            if (state.Seconds >= MaxSeconds) Close(body, state, now);
        }

        private static void Close(PlayerBody body, State state, float end)
        {
            state.Open = false;
            if (state.Seconds < MinSeconds) return;
            try
            {
                double real = Time.realtimeSinceStartupAsDouble - state.StartReal;
                float rate = StaminaPatch.RegenerationRateOf(body);
                string pace = state.Gained > 0.0005f
                    ? $"{state.Seconds / state.Gained:F2} s"
                    : "never";
                string drains = state.LossTicks > 0
                    ? $", {state.Lost:F3} taken off by drains in {state.LossTicks} tick(s)"
                    : ", no drain";
                Debug.Log($"[COMPADJUST][StaminaTrace] t={Time.time:F2} {Who(body)}: recovered {state.StartStamina:F3} -> {end:F3} "
                          + $"in {state.Seconds:F2} s of game time ({real:F2} s real, {state.Ticks} ticks of {Time.fixedDeltaTime * 1000f:F1} ms). "
                          + $"The body's rate is {rate:F2}, which should add {state.Expected:F3}; {state.Gained:F3} was added{drains}. "
                          + $"At that pace a full bar takes {pace}. {Switches()}.");
            }
            catch { }
        }
    }

    // Last of the postfixes, so every stamina write of the tick is behind it.
    [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
    [HarmonyPriority(Priority.Last)]
    public static class StaminaTraceTickPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerBody __instance)
        {
            if (!StaminaTrace.Enabled) return;
            try { StaminaTrace.AfterTick(__instance); }
            catch { /* a diagnostic never breaks the tick */ }
        }
    }
}
