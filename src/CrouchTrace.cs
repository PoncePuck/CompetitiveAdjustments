using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace DashFallMod
{
    /// <summary>
    /// Opt-in server log of what happens to a body around a crouch. Off unless
    /// CompTweaks.DebugCrouchTrace is true, and it changes nothing either way.
    ///
    /// It exists for one report on the beta: a crouch that "gets stuck and takes long to
    /// get up". Standing height is KeepUpright.Balance * hoverDistance once the slide
    /// input is released, and Balance only drops when PlayerBody.Slip() runs, after which
    /// it takes balanceRecoveryTime to come back. So a slow rise is either a slip that
    /// happened while crouched (and then the question is what called Slip) or a slide
    /// input the server still holds (and then no slip shows up at all). The log tells
    /// the two apart: every line carries the server time and the body's state.
    /// </summary>
    public static class CrouchTrace
    {
        private sealed class State
        {
            public bool Seen;
            public bool SlideInput;
            public bool Tilted;
            public bool Low;
            public float LowSince;

            // The stand-up being timed: from the tick the slide input went off until
            // the body is back at its standing height.
            public float SlideSince;
            public bool Rising;
            public float RiseSince;
            public bool RiseOverdue;
        }

        // Within this of the hover target counts as standing again.
        private const float StandingTolerance = 0.03f;

        // A stand-up still unfinished after this long is reported once while it lasts.
        private const float RiseOverdueSeconds = 1f;

        // Hover keeps the height it measured private. Null when the field is not there,
        // and then the stand-up is simply not timed.
        private static readonly AccessTools.FieldRef<Hover, float> HoverDistance = TryHoverDistance();

        private static AccessTools.FieldRef<Hover, float> TryHoverDistance()
        {
            try { return AccessTools.FieldRefAccess<Hover, float>("currentDistance"); }
            catch { return null; }
        }

        private static readonly ConditionalWeakTable<PlayerBody, State> States =
            new ConditionalWeakTable<PlayerBody, State>();

        private static bool Enabled
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config != null && config.CompTweaks != null && config.CompTweaks.DebugCrouchTrace;
            }
        }

        private static void Log(PlayerBody body, string what)
        {
            var player = body.Player;
            string who = player != null ? $"{player.Username} ({player.Role})" : body.name;
            UnityEngine.Debug.Log(
                $"[COMPADJUST][CrouchTrace] t={Time.time:F2} {who}: {what} | "
                + $"up={body.Upwardness:F2} balance={body.KeepUpright.Balance:F2} "
                + $"hoverTarget={body.Hover.TargetDistance:F2} sliding={body.IsSliding} "
                + $"grounded={body.IsGrounded} slipped={body.HasSlipped} fallen={body.HasFallen} "
                + $"speed={body.Rigidbody.linearVelocity.magnitude:F1}");
        }

        // Who asked for the slip: the game's own tilt check in FixedUpdate, a tackle, or a
        // mod feature. Only built when a slip happens, which is rare.
        private static string Callers()
        {
            var text = new StringBuilder();
            var trace = new StackTrace(2, false);
            for (int i = 0; i < trace.FrameCount && i < 6; i++)
            {
                var method = trace.GetFrame(i)?.GetMethod();
                if (method == null) continue;
                if (text.Length > 0) text.Append(" < ");
                if (method.DeclaringType != null) text.Append(method.DeclaringType.Name).Append('.');
                text.Append(method.Name);
            }
            return text.ToString();
        }

        [HarmonyPatch(typeof(PlayerBody), "Slip")]
        public static class Slip_Patch
        {
            [HarmonyPrefix]
            public static void Prefix(PlayerBody __instance)
            {
                if (!Enabled || !__instance.IsServer) return;
                Log(__instance, "SLIP, balance now drops to 0. Called from: " + Callers());
            }
        }

        [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
        public static class FixedUpdate_Patch
        {
            // Last, so the state logged is the one the tick ends with, after every other
            // patch on FixedUpdate has run.
            [HarmonyPostfix]
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(PlayerBody __instance)
            {
                if (!Enabled || !__instance.IsServer) return;
                var player = __instance.Player;
                if (player == null || player.IsReplay || player.PlayerInput == null) return;

                var state = States.GetOrCreateValue(__instance);
                bool slideInput = player.PlayerInput.SlideInput.ServerValue;
                bool tilted = !__instance.IsUpright;
                bool low = __instance.KeepUpright.Balance < 0.999f;

                if (state.Seen)
                {
                    if (slideInput != state.SlideInput)
                    {
                        if (slideInput)
                        {
                            state.SlideSince = Time.time;
                            state.Rising = false;
                            Log(__instance, "slide input ON");
                        }
                        else
                        {
                            state.Rising = HoverDistance != null;
                            state.RiseSince = Time.time;
                            state.RiseOverdue = false;
                            Log(__instance, $"slide input OFF after {Time.time - state.SlideSince:F2}s held");
                        }
                    }

                    // How long the body really takes to get back up, which the input
                    // lines alone do not say.
                    if (state.Rising)
                    {
                        Hover hover = __instance.Hover;
                        float height = HoverDistance(hover);
                        float waited = Time.time - state.RiseSince;
                        // Not while the game still has the body sliding or short on
                        // balance: the target itself is low then, and reaching it is
                        // not standing.
                        if (!__instance.IsSliding && !low && height >= hover.TargetDistance - StandingTolerance)
                        {
                            state.Rising = false;
                            Log(__instance, $"standing again {waited:F2}s after slide input OFF (height {height:F2})");
                        }
                        else if (!state.RiseOverdue && waited >= RiseOverdueSeconds)
                        {
                            state.RiseOverdue = true;
                            Log(__instance, $"STILL LOW {waited:F2}s after slide input OFF (height {height:F2})");
                        }
                    }
                    if (tilted != state.Tilted)
                        Log(__instance, tilted ? "TILTED past the upright threshold" : "upright again");
                    if (low && !state.Low)
                    {
                        state.LowSince = Time.time;
                        Log(__instance, "balance below 1, standing height is reduced until it recovers");
                    }
                    else if (!low && state.Low)
                        Log(__instance, $"balance back to 1 after {Time.time - state.LowSince:F2}s");
                }

                state.Seen = true;
                state.SlideInput = slideInput;
                state.Tilted = tilted;
                state.Low = low;
            }
        }
    }
}
