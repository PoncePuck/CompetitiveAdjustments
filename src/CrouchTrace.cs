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

            // The height the body last stood at, measured while it was at rest. The
            // hover holds a body a little under its target (gravity against a spring
            // with no integral term), so the target itself is never reached.
            public float StandHeight;

            // Since when the body has been at rest and standing, or -1.
            public float RestSince = -1f;

            // A rise that has stopped short: since when, and whether it was reported.
            public float StallSince = -1f;
            public bool StallLogged;

            // When the slide input last went off, for the gap before the next ON.
            public float LastOffAt = -1f;

            // The rise, sampled: one entry every ProfileStep until the body stands.
            public StringBuilder Profile;
            public int ProfileSamples;
            public float NextSampleAt;

            // Last tick's height and vertical speed, and since the last sample the sum
            // of the vertical acceleration the hover and gravity do not account for.
            public bool HavePrevious;
            public float PreviousHeight;
            public float PreviousVy;
            public float ExtraSum;
            public int ExtraTicks;
        }

        // What the body does after the slide input goes off is sampled this often, for
        // this long or until the next slide input, and then written out as one line.
        // It runs past "standing again" on purpose: a stand-up ends in a bounce, and
        // the bounce is part of what is being looked at.
        private const float ProfileStep = 0.05f;
        private const float ProfileSeconds = 1.2f;
        private const int ProfileLimit = 30;

        private static AccessTools.FieldRef<T, float> TryFloat<T>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, float>(name); }
            catch { return null; }
        }

        private static readonly AccessTools.FieldRef<Hover, float> HoverP = TryFloat<Hover>("proportionalGain");
        private static readonly AccessTools.FieldRef<Hover, float> HoverD = TryFloat<Hover>("derivativeGain");
        private static readonly AccessTools.FieldRef<Hover, float> HoverMax = TryFloat<Hover>("maxForce");
        private static readonly AccessTools.FieldRef<PlayerBody, float> GravityMultiplier = TryFloat<PlayerBody>("gravityMultiplier");

        private static string Num<T>(AccessTools.FieldRef<T, float> field, T on) =>
            field != null ? field(on).ToString("F1") : "n/a";

        // The names of what physics lets the body touch right now, or null.
        private static string Touching(PlayerBody body)
        {
            try
            {
                Collider[] own = body.GetComponentsInChildren<Collider>();
                bool any = false;
                Bounds box = default;
                foreach (Collider c in own)
                {
                    if (c == null || !c.enabled || c.isTrigger) continue;
                    if (any) box.Encapsulate(c.bounds);
                    else { box = c.bounds; any = true; }
                }
                if (!any) return null;

                StringBuilder names = null;
                int listed = 0;
                foreach (Collider other in Physics.OverlapBox(box.center, box.extents + Vector3.one * 0.05f,
                             Quaternion.identity, ~0, QueryTriggerInteraction.Ignore))
                {
                    if (other == null || System.Array.IndexOf(own, other) >= 0) continue;
                    if (other.attachedRigidbody != null && other.attachedRigidbody == body.Rigidbody) continue;
                    bool collides = false;
                    foreach (Collider mine in own)
                        if (mine != null && mine.enabled && !mine.isTrigger && CanCollide(mine, other)) { collides = true; break; }
                    if (!collides) continue;
                    if (names == null) names = new StringBuilder();
                    else names.Append('+');
                    names.Append(Owner(other) ?? other.name);
                    if (++listed >= 3) break;
                }
                return names?.ToString();
            }
            catch { return null; }
        }

        /// <summary>
        /// The vertical acceleration the game's own hover and gravity give a body at
        /// this height and vertical speed. NaN when the hover's values cannot be read.
        /// </summary>
        private static float OwnVertical(PlayerBody body, float height, float vy)
        {
            if (HoverP == null || HoverD == null || HoverMax == null) return float.NaN;
            Hover hover = body.Hover;
            float push = Mathf.Clamp(HoverP(hover) * (hover.TargetDistance - height) - HoverD(hover) * vy, 0f, HoverMax(hover));
            float g = -Physics.gravity.y;
            float down = body.Rigidbody.useGravity ? g : 0f;
            if (body.IsUpright && GravityMultiplier != null) down += g * (GravityMultiplier(body) - 1f);
            return push - down;
        }

        // One sample of the rise: height, vertical and flat speed, the drag the game
        // has on the body, then what is being held and what state the body is in.
        private static void Sample(PlayerBody body, Player player, State state, float waited, float height, float vy)
        {
            if (state.Profile == null || state.ProfileSamples >= ProfileLimit) return;
            state.ProfileSamples++;
            state.NextSampleAt = Time.time + ProfileStep;

            Movement movement = body.Movement;
            Vector3 v = body.Rigidbody.linearVelocity;
            float flat = new Vector3(v.x, 0f, v.z).magnitude;
            StringBuilder p = state.Profile;
            if (p.Length > 0) p.Append(" | ");
            p.Append($"+{waited:F2} h{height:F2} vy{vy:+0.00;-0.00} spd{flat:F1} drag{(movement != null ? movement.AmbientDrag : 0f):F2} up{body.Upwardness:F2}");

            var input = player.PlayerInput;
            if (input != null)
            {
                float moveY = input.MoveInput.ServerValue.y;
                if (moveY > 0.05f) p.Append(" fwd");
                else if (moveY < -0.05f) p.Append(" back");
                if (input.StopInput.ServerValue) p.Append(" stopKey");
                if (input.SprintInput.ServerValue) p.Append(" sprintKey");
            }
            if (body.IsStopping) p.Append(" stopping");
            if (body.IsSliding) p.Append(" sliding");
            if (body.IsJumping) p.Append(" jumping");
            if (body.HasDashed) p.Append(" dashed");
            if (!body.IsGrounded) p.Append(" airborne");
            if (!body.IsUpright) p.Append(" tilted");
            if (body.Rigidbody.isKinematic) p.Append(" kinematic");
            if (body.Rigidbody.constraints != RigidbodyConstraints.None) p.Append(" frozen:").Append(body.Rigidbody.constraints);
            // Vertical acceleration that is not the hover's or gravity's, averaged since
            // the last sample. Near zero for a body nothing else acts on; positive on the
            // ice; negative is something pushing the body down.
            if (state.ExtraTicks > 0) p.Append($" extra{state.ExtraSum / state.ExtraTicks:+0.0;-0.0}");
            state.ExtraSum = 0f;
            state.ExtraTicks = 0;
            if (CompetitivePuckTweaks.src.BoardBounceAdjustments_Patch.TryGetPhantom(body, out Vector3 phantom))
                p.Append($" oldBounce{phantom.y:+0.0;-0.0}");

            string touching = Touching(body);
            if (touching != null) p.Append(" touching:").Append(touching);

            // The puck: on this player's stick or not, and how far from the body.
            try
            {
                Stick stick = player.Stick;
                Vector3 at = body.Rigidbody.position;
                foreach (Puck puck in PuckRegistry.GetPucks())
                {
                    if (puck == null) continue;
                    Vector3 to = puck.Rigidbody.position - at;
                    bool onStick = stick != null && puck.TouchingStick == stick;
                    float away = new Vector3(to.x, 0f, to.z).magnitude;
                    if (!onStick && away > 2f) continue;
                    p.Append(onStick ? " puckOnStick" : " puckNear").Append($"({away:F2}m,y{puck.Rigidbody.position.y:F2})");
                    break;
                }
            }
            catch { }
        }

        private static void WriteProfile(PlayerBody body, State state, float waited)
        {
            if (state.Profile == null) return;
            StringBuilder profile = state.Profile;
            state.Profile = null;
            if (profile.Length == 0) return;
            Rigidbody rb = body.Rigidbody;
            UnityEngine.Debug.Log(
                $"[COMPADJUST][CrouchTrace] t={Time.time:F2} rise profile, {waited:F2}s (time since slide OFF, height, vertical speed, "
                + $"flat speed, ambient drag, uprightness, 'extra' = vertical acceleration the hover and gravity do not account for, "
                + $"'oldBounce' = what the board bounce tweak pushed the body with before it was fixed, then what is held, "
                + $"the body's state and the puck): {profile} || hover gains "
                + $"P {Num(HoverP, body.Hover)} D {Num(HoverD, body.Hover)} max {Num(HoverMax, body.Hover)}, "
                + $"gravity x{Num(GravityMultiplier, body)} (rigidbody gravity {(rb.useGravity ? "on" : "off")}), "
                + $"mass {rb.mass:F1}, damping {rb.linearDamping:F2}, tick {Time.fixedDeltaTime * 1000f:F1} ms");
        }

        // Within this of the standing height counts as standing again.
        private const float StandingTolerance = 0.05f;

        // A stand-up still unfinished after this long is reported once while it lasts.
        private const float RiseOverdueSeconds = 0.6f;

        // The standing height is only taken after the body has been still this long.
        // One still tick is not enough: the top of the bounce that ends every stand-up
        // is still for a tick, 9 cm above where the body settles, and so is a body
        // resting in its crouch on the tick the input goes off.
        private const float RestSeconds = 0.3f;

        // Slower than this, up or down, is not moving.
        private const float StillSpeed = 0.05f;

        // A rise that sits still short of standing for this long has hit something.
        private const float StallSeconds = 0.15f;

        // Used for the standing height until one has been measured: how far under its
        // target the stock hover settles.
        private const float AssumedHoverSag = 0.1f;

        // How far around the body to look for what stopped it.
        private const float NeighbourMargin = 0.15f;
        private const int NeighbourLimit = 10;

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

        public static bool Enabled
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
                + $"speed={body.Rigidbody.linearVelocity.magnitude:F1} vy={body.Rigidbody.linearVelocity.y:F2}");
        }

        private static bool Excludes(Collider collider, int otherLayer)
        {
            int mask = collider.excludeLayers.value;
            if (collider.attachedRigidbody != null) mask |= collider.attachedRigidbody.excludeLayers.value;
            return (mask & (1 << otherLayer)) != 0;
        }

        // Whether physics would let these two touch: layer matrix, per-pair ignores and
        // the exclude masks, which are the three places this mod and the game switch
        // stick and body contacts off.
        private static bool CanCollide(Collider a, Collider b)
        {
            if (Physics.GetIgnoreLayerCollision(a.gameObject.layer, b.gameObject.layer)) return false;
            if (Physics.GetIgnoreCollision(a, b)) return false;
            return !Excludes(a, b.gameObject.layer) && !Excludes(b, a.gameObject.layer);
        }

        private static string Owner(Collider collider)
        {
            var stick = collider.GetComponentInParent<Stick>();
            if (stick != null)
                return stick.Player != null ? $"stick of {stick.Player.Username}" : "stick";
            var otherBody = collider.GetComponentInParent<PlayerBody>();
            if (otherBody != null)
                return otherBody.Player != null ? $"body of {otherBody.Player.Username}" : "body";
            if (collider.GetComponentInParent<Puck>() != null) return "puck";
            return null;
        }

        /// <summary>
        /// Every solid collider within reach of the body that is not part of it, the ones
        /// physics lets it touch first. Only built when a stand-up has stalled.
        /// </summary>
        private static string Neighbours(PlayerBody body)
        {
            try
            {
                var own = new System.Collections.Generic.List<Collider>();
                bool any = false;
                Bounds box = default;
                foreach (Collider c in body.GetComponentsInChildren<Collider>())
                {
                    if (c == null || !c.enabled || c.isTrigger) continue;
                    own.Add(c);
                    if (any) box.Encapsulate(c.bounds);
                    else { box = c.bounds; any = true; }
                }
                if (!any) return "the body has no solid collider";

                var touching = new StringBuilder();
                var ignored = new StringBuilder();
                int listed = 0, more = 0;
                Collider[] near = Physics.OverlapBox(box.center, box.extents + Vector3.one * NeighbourMargin,
                    Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
                foreach (Collider other in near)
                {
                    if (other == null || own.Contains(other)) continue;
                    if (other.attachedRigidbody != null && other.attachedRigidbody == body.Rigidbody) continue;

                    bool collides = false;
                    foreach (Collider mine in own)
                        if (CanCollide(mine, other)) { collides = true; break; }

                    if (listed >= NeighbourLimit) { more++; continue; }
                    listed++;

                    Bounds b = other.bounds;
                    string where = b.min.y >= box.center.y ? "above"
                        : b.max.y <= box.min.y + 0.02f ? "below"
                        : "beside";
                    string owner = Owner(other);
                    StringBuilder into = collides ? touching : ignored;
                    if (into.Length > 0) into.Append("; ");
                    into.Append('\'').Append(other.name).Append('\'');
                    if (owner != null) into.Append(" (").Append(owner).Append(')');
                    into.Append(" layer ").Append(LayerMask.LayerToName(other.gameObject.layer))
                        .Append(", ").Append(where)
                        .Append($", y {b.min.y:F2}..{b.max.y:F2}");
                }

                string text = $"body spans y {box.min.y:F2}..{box.max.y:F2}. Can touch it: "
                              + (touching.Length > 0 ? touching.ToString() : "nothing")
                              + ". Near but not colliding: "
                              + (ignored.Length > 0 ? ignored.ToString() : "nothing");
                if (more > 0) text += $" (+{more} more)";
                return text;
            }
            catch (System.Exception e)
            {
                return "could not list what is around the body: " + e.Message;
            }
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

                float height = HoverDistance != null ? HoverDistance(__instance.Hover) : -1f;
                float vy = __instance.Rigidbody.linearVelocity.y;

                // Standing at rest: this is the height a stand-up has to get back to.
                if (height > 0f && !slideInput && state.Seen && !state.SlideInput && !__instance.IsSliding && !low
                    && __instance.IsGrounded && !__instance.HasFallen && Mathf.Abs(vy) < StillSpeed)
                {
                    if (state.RestSince < 0f) state.RestSince = Time.time;
                    else if (Time.time - state.RestSince >= RestSeconds) state.StandHeight = height;
                }
                else state.RestSince = -1f;

                if (state.Seen)
                {
                    if (slideInput != state.SlideInput)
                    {
                        if (slideInput)
                        {
                            state.SlideSince = Time.time;
                            // Crouched again: what was sampled since the last OFF goes out.
                            WriteProfile(__instance, state, Time.time - state.RiseSince);
                            state.Rising = false;
                            state.Profile = null;
                            Log(__instance, state.LastOffAt >= 0f
                                ? $"slide input ON, {Time.time - state.LastOffAt:F2}s after the last OFF"
                                : "slide input ON");
                        }
                        else
                        {
                            state.Rising = HoverDistance != null;
                            state.RiseSince = Time.time;
                            state.RiseOverdue = false;
                            state.StallSince = -1f;
                            state.StallLogged = false;
                            state.LastOffAt = Time.time;
                            state.Profile = state.Rising ? new StringBuilder() : null;
                            state.ProfileSamples = 0;
                            state.NextSampleAt = 0f;
                            Log(__instance, $"slide input OFF after {Time.time - state.SlideSince:F2}s held");
                        }
                    }

                    if (state.Profile != null)
                    {
                        float since = Time.time - state.RiseSince;
                        if (state.HavePrevious)
                        {
                            float own = OwnVertical(__instance, state.PreviousHeight, state.PreviousVy);
                            if (!float.IsNaN(own))
                            {
                                state.ExtraSum += (vy - state.PreviousVy) / Time.fixedDeltaTime - own;
                                state.ExtraTicks++;
                            }
                        }
                        if (Time.time >= state.NextSampleAt) Sample(__instance, player, state, since, height, vy);
                        if (since >= ProfileSeconds) WriteProfile(__instance, state, since);
                    }

                    // How long the body really takes to get back up, which the input
                    // lines alone do not say.
                    if (state.Rising)
                    {
                        Hover hover = __instance.Hover;
                        float waited = Time.time - state.RiseSince;
                        float goal = state.StandHeight > 0f ? state.StandHeight : hover.TargetDistance - AssumedHoverSag;
                        string heights = $"height {height:F2}, standing is {goal:F2}"
                                         + (state.StandHeight > 0f ? "" : " (assumed, not measured yet)");
                        // Not while the game still has the body sliding or short on
                        // balance: the target itself is low then, and reaching it is
                        // not standing.
                        if (!__instance.IsSliding && !low && height >= goal - StandingTolerance)
                        {
                            state.Rising = false;
                            Log(__instance, $"standing again {waited:F2}s after slide input OFF ({heights})");
                        }
                        else
                        {
                            // Stopped short of standing: something is in the way, or the
                            // target is still low (sliding and balance are on the line).
                            if (Mathf.Abs(vy) < StillSpeed)
                            {
                                if (state.StallSince < 0f) state.StallSince = Time.time;
                                else if (!state.StallLogged && Time.time - state.StallSince >= StallSeconds)
                                {
                                    state.StallLogged = true;
                                    Log(__instance, $"STOPPED RISING {waited:F2}s after slide input OFF ({heights}). "
                                                    + Neighbours(__instance));
                                }
                            }
                            else state.StallSince = -1f;

                            if (!state.RiseOverdue && waited >= RiseOverdueSeconds)
                            {
                                state.RiseOverdue = true;
                                Log(__instance, $"STILL LOW {waited:F2}s after slide input OFF ({heights})"
                                                + (state.StallLogged ? "" : ". " + Neighbours(__instance)));
                            }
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
                state.HavePrevious = height > 0f;
                state.PreviousHeight = height;
                state.PreviousVy = vy;
                state.SlideInput = slideInput;
                state.Tilted = tilted;
                state.Low = low;
            }
        }
    }
}
