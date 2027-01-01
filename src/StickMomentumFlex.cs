// File: StickMomentumFlex.cs
// Stick momentum and flex: a shot taken with a long swing, or right after the blade was
// slammed on the ice, leaves the stick faster than the same contact would otherwise give.
//
// Why the game needs help with this. The stick is a rigidbody pulled to the player's aim,
// and the puck gets whatever the blade's speed gives it in the contact. The aim's sweep
// rate is capped, so the blade is at full speed a few centimetres into a swing: a wind-up
// from behind the body hits about as hard as a flick. And the blade never collides with
// the ice (StickPositioner only places its target there), so bringing the stick down hard
// before a shot does nothing at all.
//
// What this adds, in four parts.
//
//   1. Swing momentum. Each stick keeps a fading sum of how far its blade has travelled,
//      as its own player sees it, so skating and turning earn nothing. It is a vector sum:
//      back-and-forth stickhandling cancels itself out, and travel fades with a time
//      constant of StickFlexMomentumMemory seconds, so what is left is "how far has this
//      blade gone one way, lately". The same sum is kept for the blade's TARGET, where the
//      player is aiming, and a swing is only worth the lesser of the two along the shot. A
//      stick thrown by something other than its player's aim (released from a tie-up,
//      knocked by another stick) has travelled without the aim having swept, and earns
//      nothing. Touching another player's stick or body also empties the sum outright.
//      A swing also has to last: how long the blade has been going one way is timed
//      (see SwingSeconds), and counts for nothing up to StickFlexMomentumMinTime seconds
//      and for all of its distance only from StickFlexMomentumFullTime. The aim moves
//      the blade two metres in a tenth of a second, so distance alone cannot tell a jab
//      from a wind-up; the time it took can.
//
//   2. Ice slam. The blade's height over the ice is followed every tick. When it comes
//      down onto the ice from at least StickFlexSlamMinHeight, faster than
//      StickFlexSlamMinSpeed, the stick is loaded. How much is the speed it came down at
//      times how far it came down in one go: a quick tap from just over the ice is worth
//      a fraction of a downswing from StickFlexSlamFullHeight or more, however fast the
//      tap. And times how long the blade was off the ice first, nothing up to
//      StickFlexSlamMinAirTime and all of it from StickFlexSlamFullAirTime: a flick up
//      and straight back down has the height and the speed and no wind-up. The load is whole for the first half of
//      StickFlexSlamWindow seconds and gone by the end of it, so the shot has to follow.
//
//   3. Press. A player puts weight into a wrist shot by aiming the stick further down
//      than it takes to reach the ice: the blade cannot go lower, so the aim is pushed
//      into the ice, the way the shaft of a real stick is leaned on. How far the end of
//      the aim at full reach would be under the ice is the press, in metres (the game's
//      own "soft collision" reads the same thing against the boards). It is followed
//      while the puck is on the blade, takes StickFlexPressTime seconds to build and
//      lets go more slowly, and counts for a carried puck only: a struck one has its
//      slam.
//
//   4. Release. When the puck leaves the stick, it gets extra speed along the direction
//      it is already leaving in (as the shooter sees it, so the aim is untouched):
//
//          extra = swing speed x (StickFlexMomentumBonus x momentum + StickFlexSlamBonus x slam
//                                 + StickFlexPressBonus x press)
//
//      with momentum, slam and press each between 0 and 1 (see Curve: 1 is approached,
//      never reached). "Swing speed" is the blade's recent
//      speed along that direction, again as its own player sees it, and never more than
//      the puck's own. So a stick that is not swinging adds nothing however it is loaded,
//      and a puck that merely glances off a loaded stick is not thrown forward. The result
//      never exceeds the puck's max speed. The load is spent by the shot.
//
// StickFlexShotSpeedMultiplier scales every shot on top of that, loaded or not, which is
// the one way to make shots slower or faster without touching passes and handling.
//
// Only shots. Stickhandling lets go of the puck many times a second, so a release only
// counts when the puck leaves at StickFlexMinShotSpeed or more, as the shooter sees it.
// Anything slower gets nothing, spends nothing and is not reported.
//
// And only shots the stick made. A puck that was on the stick for a moment has to leave a
// third faster than it arrived: a tipped or deflected puck does not, nor does the puck of a
// quick dangle, sent back about as fast as it came. The same stick sending the puck back
// the other way within StickFlexHandlingTime of letting it go is stickhandling however
// hard (a loaded slam excepted), and a puck clipped again on its way out of a shot is
// that shot still. The puck's velocity from before the contact and when each stick last
// let go of it are kept on the puck (StickFlexPuckBehaviour). A caught and swept puck is
// not judged by any of this.
//
// When "the puck leaves" is. A struck puck (a slapshot, a one-timer) is gone the tick the
// contact ends, and gets its extra speed then. A carried puck (a wrist shot) chatters on
// the blade through the sweep, and an early kick would throw it off the blade before the
// player let go, so a puck that has been on the stick for CARRY_SECONDS or more has to
// stay clear of it for CONFIRM_TICKS physics ticks first.
//
// DebugStickFlex tells each shooter in chat what each shot measured, which is how the
// numbers are meant to be tuned.
//
// What players see (StickFlexVisual). The shaft bows while the stick is loaded and springs
// back when the shot is gone; the blade keeps its shape. The physics above knows nothing
// of it. Each tick the server works out how loaded each stick looks, as a bow in
// millimetres and the side it bulges to, and sends that to the clients when it changes.
// A stick looks loaded after a slam, for as long as the slam lasts; while it sweeps a puck
// along at something like shot speed, by its momentum and its press; and for a moment after a boosted
// shot, so a puck struck in one tick still shows. The middle of the shaft bulges the way
// the puck is going (before it has left, the way the blade is taking it), so a backhand
// bows the opposite way to a forehand: the blade is held back by the puck or the ice and
// the hands push through. With nothing to go by it bulges outward, away from the stick's
// own player. (It first bulged toward the ice for a slam, which in game read as the stick
// sagging.) Drawing it is StickFlexVisual.cs.
//
// The rest is server only: stick and puck physics are simulated on the server and
// replicated, so there is nothing else for a client to do.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickMomentumFlex
    {
        // ── fixed numbers ───────────────────────────────────────────────────

        // The blade counts as on the ice at or under this height, measured at the blade
        // handle, the point the game puts on the ice. A resting stick hangs a little under
        // its target and FreeBladeIceClearance can hold it a few centimetres up.
        private const float GROUNDED_HEIGHT = 0.06f;

        // The fastest descent of the last moments is what a slam is judged on, because the
        // stick's own controller is already braking it as it arrives. Seconds.
        private const float DOWN_SPEED_MEMORY = 0.05f;

        // How far back the blade's swing speed is looked for when the puck leaves. The
        // contact itself slows the stick, so the speed it arrived with is a few ticks old.
        private const float SWING_SPEED_WINDOW = 0.08f;
        private const int SWING_RING = 16;

        // The downswing of a slam: the blade coming down at DROP_MIN_SPEED (m/s) or more.
        // It may be slower than that for DROP_PAUSE seconds (the controller braking it as
        // it nears the ice) and still be the same downswing; any longer, or going back
        // up, and the next one starts from wherever the blade is by then.
        private const float DROP_MIN_SPEED = 0.5f;
        private const float DROP_PAUSE = 0.08f;

        // The share of StickFlexSlamWindow a slam stays whole for before it starts to fade.
        private const float SLAM_HOLD_SHARE = 0.5f;

        // After touching another player's stick or body, nothing is earned for this long.
        // A stick let go of a tie-up is back at its target well inside it.
        private const float CONTACT_BLOCK_SECONDS = 0.15f;

        // Less of the way from the player to the stick lying across the shaft than this,
        // and "away from the player" is not a side of the shaft. Metres.
        private const float BOW_MIN_OUTWARD = 0.05f;

        // Before the puck has left, the way it is going is taken to be the way the blade
        // has been moving, level. Slower than this says nothing. Metres per second.
        private const float BOW_HEADING_MIN_SPEED = 1f;

        // The share of a direction that has to lie across the shaft for it to pick a
        // side of the shaft: under this it runs along the shaft.
        private const float BOW_MIN_ACROSS = 0.2f;

        // The DebugStickFlex chat line's type, as a share of the chat's own.
        private const string DEBUG_CHAT_SIZE = "75%";

        // Timing a swing (see SwingSeconds). Slower than SWING_TIME_MIN_SPEED (m/s, as
        // its player sees it) the blade is drifting or being held, not swung. A swing may
        // dip under it for SWING_TIME_PAUSE seconds (a hitch, the blade meeting the ice)
        // and still be the same swing; SWING_TIME_LEAD is the same allowance for the
        // ticks before the timing is asked for (the blade stopped by the puck). A swing
        // cannot turn further than SWING_MAX_TURN degrees in all: the aim's range is 185
        // degrees from side to side and a downswing turns level at the ice, so more than
        // that is a blade going round in circles.
        private const float SWING_TIME_MIN_SPEED = 3f;
        private const float SWING_TIME_PAUSE = 0.05f;
        private const float SWING_TIME_LEAD = 0.05f;
        private const float SWING_MAX_TURN = 270f;
        // Only the part of a swing, or of a downswing, made at this share of its own top
        // speed or more counts as it. What led up to it at an easy pace does not.
        private const float SUSTAIN_SHARE = 0.5f;
        // A downswing may dip under that for this long and still be the same one.
        private const float DROP_DIP = 0.03f;
        // Ticks of blade velocity kept for timing: 1.28 s at the game's 100 a second.
        private const int HISTORY_RING = 128;
        private static readonly Vector3 HISTORY_BREAK = new Vector3(float.NaN, 0f, 0f);

        // A blade that moved faster than this in one tick was teleported, not swung.
        private const float MAX_BLADE_SPEED = 80f;

        // A puck on the stick for this long is being carried, not struck.
        internal const float CARRY_SECONDS = 0.1f;

        // Ticks a carried puck has to stay off the stick before it counts as released.
        internal const int CONFIRM_TICKS = 2;

        // StickFlexMinShotSpeed is never read as less than this, and an extra speed smaller
        // than MIN_KICK is not worth writing to the rigidbody.
        private const float MIN_RELEASE_SPEED = 1f;

        // A struck puck is a shot when the stick is what made it fast: it has to leave
        // this share of its speed faster than it arrived (both as the player sees them),
        // so a third faster or more. A puck that is tipped or deflected arrives fast and
        // leaves no faster; a tap in a run of stickhandling sends back a puck that came
        // about as fast as it goes; a shot, a one-timer included, leaves far faster than
        // whatever it was doing before.
        private const float SHOT_GAIN_SHARE = 0.25f;

        // A stick back on a puck this soon after leaving it is the same touch, chattering.
        internal const float CHATTER_SECONDS = 0.05f;

        // A puck the same stick let go of this recently and is sending on the same way
        // (within 60 degrees) is still in the one sweep: bouncing along the blade of a
        // wrist shot, or clipped again on its way out of a shot.
        private const float SAME_SWEEP_SECONDS = 0.5f;
        private const float SAME_SWEEP_COS = 0.5f;
        private const float MIN_KICK = 0.05f;

        // ── what players see ────────────────────────────────────────────────

        internal const string VisualMessageName = "CPT_stick_flex";

        // Stick id, bow in millimetres, and the side it bulges to as three signed bytes.
        internal const int VisualWireSizeBytes = sizeof(ulong) + 1 + 3;

        // A stick's bow is sent again when it has changed by this much, or turned by more
        // than VISUAL_SEND_TURN (as a dot product), but not more often than the interval;
        // a bow that starts or ends is not held back. A held bow is repeated at the
        // heartbeat, because a client lets one it hears nothing more about go.
        private const int VISUAL_SEND_STEP_MM = 2;
        private const float VISUAL_SEND_TURN = 0.966f;
        private const float VISUAL_SEND_INTERVAL = 0.03f;
        internal const float VISUAL_HEARTBEAT = 0.25f;

        // Press. A puck touched within this many ticks is on the blade this tick (the
        // puck's own tick, which notes the touch, may run before or after the stick's).
        private const float PRESS_TOUCH_TICKS = 1.5f;
        // A press outlives the puck's last touch by this long, which covers the chatter
        // of a carry and the ticks a release waits to be sure of, and is then dropped.
        private const float PRESS_HOLD_SECONDS = 0.1f;
        // A press lets go this many times more slowly than it builds: the blade moves
        // away from the body through the sweep, which eases the aim off the ice just
        // as the puck is about to leave.
        private const float PRESS_FADE_RATIO = 3f;
        private const float MIN_PRESS_TIME = 0.01f;

        // A puck touched this recently is still on the stick, for the bow of a carry.
        private const float PUCK_ON_STICK_SECONDS = 0.05f;

        // A carry bows the shaft once the blade moves at this share of
        // StickFlexMinShotSpeed, and fully at the second share: handling does not.
        private const float CARRY_SPEED_FROM = 0.4f;
        private const float CARRY_SPEED_FULL = 0.8f;

        // How long the bow of a boosted shot is held after the puck has gone.
        private const float PULSE_SECONDS = 0.06f;

        private const float MIN_MEMORY = 0.02f;
        private const float MIN_WINDOW = 0.01f;

        // ── per stick ───────────────────────────────────────────────────────

        internal sealed class State
        {
            // Fading sums of travel, in the frame of the player's body rotation.
            public Vector3 BladeTravel;
            public Vector3 AimTravel;

            // Where the blade and its target were last tick, in the body's own space.
            public bool HasLast;
            public Vector3 LastBladeLocal;
            public Vector3 LastAimLocal;

            // The blade's velocity over the last ticks, in the body rotation frame.
            public readonly Vector3[] SwingVelocity = new Vector3[SWING_RING];
            public int SwingHead;

            // The same, for much longer, for timing a swing. HISTORY_BREAK marks a tick
            // nothing before which belongs to the swing (a teleport, another player's
            // stick, a shot that spent it).
            public readonly Vector3[] History = new Vector3[HISTORY_RING];
            public int HistoryHead;
            // How fast the blade was coming down, tick by tick (m/s, the world's down).
            public readonly float[] DownHistory = new float[HISTORY_RING];
            public int DownHead;

            public float BlockedUntil = float.NegativeInfinity;

            // Slam.
            public bool HasHeight;
            public float LastHeight;
            public bool Airborne;
            // The downswing under way: where it started, and how long it has been slow.
            public bool Dropping;
            public float DropFrom;
            public float DropSlowFor;
            public float PeakDownSpeed;
            public float SlamStrength;
            public float SlamSpeed;
            public float SlamHeight;
            public float SlamAir;
            public float AirborneAt;
            public float SlamAt = float.NegativeInfinity;

            // Press: how far the aim is pushed into the ice, smoothed, in metres.
            public float Press;

            // What players see.
            public float PuckTouchedAt = float.NegativeInfinity;
            public float PulseLevel;
            public float PulseUntil = float.NegativeInfinity;
            public Vector3 PulseSide;
            public int SentBendMm;
            public Vector3 SentSide;
            public float SentAt = float.NegativeInfinity;
        }

        private static readonly Dictionary<EntityId, State> _states = new Dictionary<EntityId, State>();

        private static bool _loggedError;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        internal static bool Enabled
        {
            get
            {
                var cfg = PluginCore.config;
                return cfg != null && cfg.EnableStickFlex;
            }
        }

        /// <summary>
        /// True when this server's config has the system on and the bow drawn, which is
        /// when it sends CPT_stick_flex. See SharedConstants.STICK_FLEX_VISUAL_BUILD.
        /// </summary>
        public static bool VisualServerActive
        {
            get
            {
                var cfg = CompetitiveAdjustments.ConfigManager.CompTweaksEffective;
                return cfg != null && cfg.EnableStickFlex && cfg.StickFlexVisual;
            }
        }

        /// <summary>Whether this stick takes part: it has a player, and goalies only when asked.</summary>
        private static bool Applies(Stick stick, CompetitiveAdjustments.CompTweaksConfig cfg)
        {
            Player player = stick.Player;
            if (player == null) return false;
            return cfg.StickFlexAffectGoalies || player.Role != PlayerRole.Goalie;
        }

        internal static State Find(Stick stick)
        {
            if (stick == null) return null;
            _states.TryGetValue(stick.GetEntityId(), out State state);
            return state;
        }

        internal static void Forget(Stick stick)
        {
            if (stick != null) _states.Remove(stick.GetEntityId());
        }

        // ── per tick ────────────────────────────────────────────────────────

        /// <summary>
        /// Once per physics tick for every stick the server is driving: adds this tick's
        /// travel to the sums and follows the blade's height for a slam.
        /// </summary>
        internal static void Track(Stick stick, float dt)
        {
            // Read here, once per stick per tick, so a live edit applies on the next tick.
            var cfg = PluginCore.config;
            if (cfg == null || !cfg.EnableStickFlex)
            {
                if (_states.Count > 0) _states.Clear();
                return;
            }

            if (!IsServer || !(dt > 0f)) return;

            if (!Applies(stick, cfg))
            {
                Forget(stick);
                return;
            }

            PlayerBody body = stick.PlayerBody;
            StickPositioner positioner = stick.StickPositioner;
            if (body == null || positioner == null || body.Rigidbody == null) return;

            EntityId id = stick.GetEntityId();
            if (!_states.TryGetValue(id, out State state))
            {
                state = new State();
                _states[id] = state;
            }

            float now = Time.fixedTime;
            Vector3 blade = stick.BladeHandlePosition;

            TrackSwing(state, cfg, body.Rigidbody.transform, blade, positioner.BladeTargetPosition, dt, now);
            // The player's own flex (StickFlexOwn): every measurement is divided by the
            // stiffness before it is read, and what the load gives is multiplied by it.
            float stiffness = StickFlexOwn.Stiffness(stick, cfg);

            TrackSlam(state, cfg, blade, dt, now, stiffness);
            TrackPress(state, cfg, positioner, dt, now);
            TrackVisual(stick, state, cfg, body.Rigidbody.transform, now, stiffness);
        }

        private static void TrackSwing(State state, CompetitiveAdjustments.CompTweaksConfig cfg, Transform bodyTransform,
                                       Vector3 blade, Vector3 aim, float dt, float now)
        {
            Vector3 bladeLocal = bodyTransform.InverseTransformPoint(blade);
            Vector3 aimLocal = bodyTransform.InverseTransformPoint(aim);

            Vector3 bladeStep = Vector3.zero;
            Vector3 aimStep = Vector3.zero;
            if (state.HasLast)
            {
                // What moved in the body's own space, turned into the frame of the body's
                // rotation (not its space: that would carry the body's scale along).
                Quaternion toFrame = Quaternion.Inverse(bodyTransform.rotation);
                bladeStep = toFrame * bodyTransform.TransformVector(bladeLocal - state.LastBladeLocal);
                aimStep = toFrame * bodyTransform.TransformVector(aimLocal - state.LastAimLocal);
            }
            state.LastBladeLocal = bladeLocal;
            state.LastAimLocal = aimLocal;
            state.HasLast = true;

            // A respawn or a teleport is not a swing.
            bool teleported = !(bladeStep.magnitude <= MAX_BLADE_SPEED * dt);
            if (teleported)
            {
                state.BladeTravel = Vector3.zero;
                state.AimTravel = Vector3.zero;
                bladeStep = Vector3.zero;
                aimStep = Vector3.zero;
            }

            state.SwingHead = (state.SwingHead + 1) % SWING_RING;
            state.SwingVelocity[state.SwingHead] = bladeStep / dt;

            state.HistoryHead = (state.HistoryHead + 1) % HISTORY_RING;
            state.History[state.HistoryHead] = teleported ? HISTORY_BREAK : bladeStep / dt;

            if (now < state.BlockedUntil)
            {
                state.BladeTravel = Vector3.zero;
                state.AimTravel = Vector3.zero;
                state.History[state.HistoryHead] = HISTORY_BREAK;
                return;
            }

            // Written this way round so a NaN in the config falls back too.
            float memory = cfg.StickFlexMomentumMemory;
            if (!(memory >= MIN_MEMORY)) memory = MIN_MEMORY;
            float keep = Mathf.Exp(-dt / memory);

            state.BladeTravel = state.BladeTravel * keep + bladeStep;
            // The aim can jump the whole reach in one tick; the blade cannot, and a jump
            // of the target is still the player asking for a swing, so it is not capped.
            state.AimTravel = state.AimTravel * keep + aimStep;
        }

        /// <summary>
        /// The swing the blade is on, read back from now through its recent velocities as
        /// its own player sees them: how long it has lasted, in seconds, and how far the
        /// blade went in it (<paramref name="length"/>, metres along its path, which no
        /// travel along any one direction can exceed).
        ///
        /// Only the part made at speed is the swing. The blade's top speed over the last
        /// moments is found first, and the swing is the run of ticks, going back, at
        /// SUSTAIN_SHARE of that or more. In game a stick brought to the puck at an easy
        /// pace, held just behind it and then jabbed through read 2.4 m in 0.33 s: the
        /// approach and the jab were one unbroken movement the same way. Against the
        /// jab's own speed the approach is not swinging, and the swing is the jab.
        ///
        /// The run also ends where the blade turned by more than a right angle from one
        /// tick to the next (it came the other way before that: the wind-up, or the
        /// stroke before), where it dipped under that speed for longer than a hitch, and
        /// where it has turned further in all than one swing can: a blade kept moving in
        /// circles never turns back and never stops.
        /// </summary>
        private static float SwingRun(State state, out float length)
        {
            length = 0f;
            float dt = Time.fixedDeltaTime;
            if (!(dt > 0f)) return 0f;

            // The top speed, over the ticks a swing's end can be in: the lead (the blade
            // stopped by the puck) and the window its speed is otherwise judged over.
            int peakTicks = Mathf.Clamp(Mathf.CeilToInt((SWING_TIME_LEAD + SWING_SPEED_WINDOW) / dt), 1, HISTORY_RING);
            float peak = 0f;
            for (int i = 0; i < peakTicks; i++)
            {
                Vector3 velocity = state.History[((state.HistoryHead - i) % HISTORY_RING + HISTORY_RING) % HISTORY_RING];
                if (float.IsNaN(velocity.x)) break;
                float speed = velocity.magnitude;
                if (speed > peak) peak = speed;
            }
            float swinging = Mathf.Max(SWING_TIME_MIN_SPEED, peak * SUSTAIN_SHARE);

            float counted = 0f, gap = 0f, turned = 0f;
            bool started = false;
            Vector3 heading = Vector3.zero;

            for (int i = 0; i < HISTORY_RING; i++)
            {
                Vector3 velocity = state.History[((state.HistoryHead - i) % HISTORY_RING + HISTORY_RING) % HISTORY_RING];
                if (float.IsNaN(velocity.x)) break;

                float speed = velocity.magnitude;
                if (!(speed >= swinging))
                {
                    gap += dt;
                    if (gap > (started ? SWING_TIME_PAUSE : SWING_TIME_LEAD)) break;
                    continue;
                }

                Vector3 now = velocity / speed;
                if (started)
                {
                    float turn = Vector3.Angle(now, heading);
                    if (turn > 90f) break;
                    turned += turn;
                    if (turned > SWING_MAX_TURN) break;
                }

                heading = now;
                started = true;
                counted += dt;
                length += speed * dt;
                gap = 0f;
            }

            return counted;
        }

        /// <summary>
        /// The share of its distance a swing of this many seconds counts for, 0 to 1:
        /// nothing up to StickFlexMomentumMinTime, all of it from StickFlexMomentumFullTime.
        /// </summary>
        private static float TimeShare(CompetitiveAdjustments.CompTweaksConfig cfg, float seconds)
        {
            return TimeGate(seconds, cfg.StickFlexMomentumMinTime, cfg.StickFlexMomentumFullTime);
        }

        /// <summary>
        /// 0 up to <paramref name="min"/> seconds, 1 from <paramref name="full"/>, a
        /// straight line between. A full time at zero or less asks nothing; one that is
        /// not above the minimum is a step at the minimum.
        /// </summary>
        private static float TimeGate(float seconds, float min, float full)
        {
            if (!(full > 0f)) return 1f;
            if (!(seconds > 0f)) return 0f;
            if (!(min > 0f)) min = 0f;
            if (!(full > min)) return seconds >= min ? 1f : 0f;
            return Mathf.Clamp01((seconds - min) / (full - min));
        }

        private static void TrackSlam(State state, CompetitiveAdjustments.CompTweaksConfig cfg, Vector3 blade, float dt, float now,
                                      float stiffness)
        {
            // The ice is looked up, not assumed to be at zero: the arena can be moved and a
            // practice sheet is stacked 40 m away. No ice under the blade (over the boards,
            // outside the rink): nothing to slam on.
            if (!FreeBladeIceClearancePatch.TryGetIceHeight(blade, out float iceY))
            {
                state.HasHeight = false;
                state.Dropping = false;
                return;
            }

            float height = blade.y - iceY;

            float before = state.HasHeight ? state.LastHeight : height;
            float downSpeed = (before - height) / dt;
            state.LastHeight = height;
            state.HasHeight = true;

            state.PeakDownSpeed = Mathf.Max(downSpeed, state.PeakDownSpeed * Mathf.Exp(-dt / DOWN_SPEED_MEMORY));

            state.DownHead = (state.DownHead + 1) % HISTORY_RING;
            state.DownHistory[state.DownHead] = downSpeed;

            // The downswing: where the blade started coming down in one go. A stick held
            // high and then lowered and tapped has only the tap to its name; the height it
            // was carried at a moment ago is not part of the slam.
            if (downSpeed >= DROP_MIN_SPEED)
            {
                if (!state.Dropping)
                {
                    state.Dropping = true;
                    state.DropFrom = before;
                }
                state.DropSlowFor = 0f;
            }
            else if (state.Dropping)
            {
                state.DropSlowFor += dt;
                if (state.DropSlowFor > DROP_PAUSE || downSpeed <= -DROP_MIN_SPEED) state.Dropping = false;
            }

            if (height > GROUNDED_HEIGHT)
            {
                if (!state.Airborne) state.AirborneAt = now;
                state.Airborne = true;
                return;
            }

            if (!state.Airborne) return;

            // Landed.
            state.Airborne = false;
            float air = now - state.AirborneAt;
            if (!state.Dropping) return;   // lowered onto the ice, not brought down on it
            // How far it came down at speed: back from the landing, for as long as it was
            // coming down at SUSTAIN_SHARE of its top speed or more. A stick lowered from
            // where it was carried to just over the puck and then jabbed down has come
            // down a long way in one go, and only the jab was a slam. Never more than the
            // whole of the drop.
            float fell = Mathf.Min(FellAtSpeed(state, dt), state.DropFrom - height);
            state.Dropping = false;

            float minHeight = cfg.StickFlexSlamMinHeight;
            if (!(minHeight >= GROUNDED_HEIGHT)) minHeight = GROUNDED_HEIGHT;
            if (!(fell >= minHeight)) return;

            // How far it came down: nothing at StickFlexSlamMinHeight, everything from
            // StickFlexSlamFullHeight. A full height that is not above the minimum asks
            // for nothing more than the minimum.
            float fullHeight = cfg.StickFlexSlamFullHeight;
            float heightShare = fullHeight > minHeight ? Mathf.Clamp01((fell - minHeight) / (fullHeight - minHeight)) : 1f;

            // The wind-up: how long the blade was off the ice before it came down. The
            // aim moves the blade a long way for a small turn, so a flick up and straight
            // back down passes for height and speed both; what it cannot do is take time.
            float airShare = TimeGate(air, cfg.StickFlexSlamMinAirTime, cfg.StickFlexSlamFullAirTime);

            float strength = Curve(state.PeakDownSpeed / stiffness, cfg.StickFlexSlamMinSpeed, cfg.StickFlexSlamFullSpeed)
                           * heightShare * airShare;
            if (!(strength > 0f)) return;

            // A second, softer landing does not take away what a harder one loaded.
            if (strength >= SlamNow(state, cfg, now))
            {
                state.SlamStrength = strength;
                state.SlamSpeed = state.PeakDownSpeed;
                state.SlamHeight = fell;
                state.SlamAir = air;
                state.SlamAt = now;
            }
        }

        /// <summary>
        /// How far the blade came down at speed, in metres: back from this tick for as
        /// long as it was coming down at SUSTAIN_SHARE of its top speed or more (and at
        /// DROP_MIN_SPEED at the least), dips shorter than DROP_DIP let through.
        /// </summary>
        private static float FellAtSpeed(State state, float dt)
        {
            float swinging = Mathf.Max(DROP_MIN_SPEED, state.PeakDownSpeed * SUSTAIN_SHARE);

            float fell = 0f, gap = 0f;
            for (int i = 0; i < HISTORY_RING; i++)
            {
                float speed = state.DownHistory[((state.DownHead - i) % HISTORY_RING + HISTORY_RING) % HISTORY_RING];
                if (speed >= swinging)
                {
                    fell += speed * dt;
                    gap = 0f;
                    continue;
                }
                gap += dt;
                if (gap > DROP_DIP) break;
            }
            return fell;
        }

        /// <summary>
        /// How much of the full bonus a measurement earns: 0 at or under
        /// <paramref name="from"/>, 0.9 at <paramref name="strong"/>, and from there on
        /// ever closer to 1 without reaching it. Each further (strong - from) leaves a
        /// tenth of what was still missing: 0.99 at twice the distance, 0.999 at three
        /// times. It rises fastest at the start, so the first half of the way to
        /// <paramref name="strong"/> is already worth 0.68.
        /// </summary>
        /// <remarks>
        /// A straight line from 0 to 1 was tried first. Every decent swing then read 100%,
        /// with nothing left to tell a good one from a great one.
        /// </remarks>
        internal static float Curve(float value, float from, float strong)
        {
            if (float.IsNaN(value) || float.IsNaN(from)) return 0f;
            if (!(value > from)) return 0f;
            // A "strong" that is not above "from" cannot be a scale: a step to 0.9.
            if (!(strong > from)) return 0.9f;
            return 1f - Mathf.Pow(10f, -(value - from) / (strong - from));
        }

        /// <summary>What is left of the stick's slam load right now, 0 to 1.</summary>
        private static float SlamNow(State state, CompetitiveAdjustments.CompTweaksConfig cfg, float now)
        {
            if (state.SlamStrength <= 0f) return 0f;
            float window = cfg.StickFlexSlamWindow;
            if (!(window >= MIN_WINDOW)) window = MIN_WINDOW;
            float age = now - state.SlamAt;
            if (!(age < window)) return 0f;
            // Whole while the shot can reasonably still be on its way (the blade lands,
            // reaches the puck, and the puck leaves a few ticks later), then fading out.
            // Fading from the first tick took a third off every slapshot before the puck
            // had even been reached.
            float hold = window * SLAM_HOLD_SHARE;
            if (age <= hold) return state.SlamStrength;
            return state.SlamStrength * (1f - Mathf.Clamp01((age - hold) / (window - hold)));
        }

        // ── contact with another player ─────────────────────────────────────

        /// <summary>
        /// Called for every collider pair the stick is resting on this tick. Another
        /// player's stick or body empties the swing and holds it empty for a moment.
        /// </summary>
        internal static void OnContact(Stick stick, Collision collision)
        {
            if (collision == null || !Enabled || !IsServer) return;
            if (!_states.TryGetValue(stick.GetEntityId(), out State state)) return;
            if (!StickAntiSlingshot.IsOtherPlayerContact(stick, collision.collider)) return;

            state.BladeTravel = Vector3.zero;
            state.AimTravel = Vector3.zero;
            state.History[state.HistoryHead] = HISTORY_BREAK;
            state.BlockedUntil = Time.fixedTime + CONTACT_BLOCK_SECONDS;
        }

        // ── release ─────────────────────────────────────────────────────────

        /// <summary>
        /// The travel a stick has to its name right now, for a puck it has just started
        /// touching: a strike is judged on the better of this and what is left when the
        /// puck is gone, because the impact itself costs the stick its speed.
        /// </summary>
        internal static void Snapshot(Stick stick, out Vector3 bladeTravel, out Vector3 aimTravel, out float swingSeconds,
                                      out float runLength)
        {
            State state = Find(stick);
            bladeTravel = state != null ? state.BladeTravel : Vector3.zero;
            aimTravel = state != null ? state.AimTravel : Vector3.zero;
            runLength = 0f;
            swingSeconds = state != null ? SwingRun(state, out runLength) : 0f;
        }

        /// <summary>
        /// The puck has left <paramref name="stick"/>. Adds the extra speed the stick's
        /// swing and slam are worth, and spends them.
        /// </summary>
        /// <param name="struck">
        /// The contact was short, so <paramref name="bladeTravelAtStart"/>,
        /// <paramref name="aimTravelAtStart"/> and <paramref name="swingSecondsAtStart"/>
        /// (see <see cref="Snapshot"/>) count too.
        /// </param>
        /// <param name="incomingVelocity">The puck's velocity before this stick touched it.</param>
        /// <param name="sinceLastOnStick">
        /// Seconds between this stick last letting go of this puck and touching it again
        /// for this release; infinity if it had not had it.
        /// </param>
        /// <param name="lastWasShot">That earlier release was a shot.</param>
        /// <param name="lastWay">
        /// The way the puck left this stick that earlier time, as its player saw it (in
        /// the body rotation frame); zero if it had not, or barely moved.
        /// </param>
        /// <param name="way">The same for this release, for the next one.</param>
        /// <returns>True if this release was a shot.</returns>
        internal static bool Release(Puck puck, Stick stick, bool struck, Vector3 bladeTravelAtStart, Vector3 aimTravelAtStart,
                                     float swingSecondsAtStart, float runLengthAtStart,
                                     Vector3 incomingVelocity, float sinceLastOnStick, bool lastWasShot, Vector3 lastWay,
                                     out Vector3 way)
        {
            way = Vector3.zero;

            var cfg = PluginCore.config;
            if (cfg == null || !cfg.EnableStickFlex || !IsServer) return false;
            if (puck == null || stick == null) return false;

            State state = Find(stick);
            if (state == null) return false;

            Rigidbody puckRigidbody = puck.Rigidbody;
            if (puckRigidbody == null || puckRigidbody.isKinematic || puck.IsReplay || puck.IsFrozen) return false;

            PlayerBody body = stick.PlayerBody;
            if (body == null || body.Rigidbody == null) return false;

            // The shot as the shooter sees it: what the stick gave the puck, without the
            // speed the two of them were already skating at.
            Vector3 velocity = puckRigidbody.linearVelocity;
            Vector3 shot = velocity - body.Rigidbody.linearVelocity;
            float shotSpeed = shot.magnitude;

            // Stickhandling lets go of the puck all the time: every touch of a dangle ends
            // in a release, and a wide one has a real swing behind it. What it does not
            // have is a puck leaving fast. Anything slower than a shot is left exactly as
            // it is: no extra speed, nothing spent, nothing reported.
            float minShotSpeed = cfg.StickFlexMinShotSpeed;
            if (!(minShotSpeed >= MIN_RELEASE_SPEED)) minShotSpeed = MIN_RELEASE_SPEED;
            Quaternion frame = body.Rigidbody.transform.rotation;
            Vector3 direction = shotSpeed > MIN_RELEASE_SPEED * 0.5f ? shot / shotSpeed : Vector3.zero;
            Vector3 directionInFrame = Quaternion.Inverse(frame) * direction;
            way = directionInFrame;

            if (!(shotSpeed >= minShotSpeed)) return false;

            float now = Time.fixedTime;

            // The puck this stick let go of a moment ago, still going the way it was sent.
            bool sameSweep = sinceLastOnStick < SAME_SWEEP_SECONDS && Vector3.Dot(lastWay, directionInFrame) > SAME_SWEEP_COS;

            // A shot is one release. The puck coming off the blade and clipping it again
            // on its way out is still that shot, not a second one.
            if (lastWasShot && (sinceLastOnStick < CHATTER_SECONDS || (struck && sameSweep)))
                return Skipped(cfg, stick, "the same shot again", shotSpeed, 0f, sinceLastOnStick);

            // Judged only for a puck that was on the stick for a moment. One that was
            // caught and then swept off it (a wrist shot) was the stick's all along.
            if (struck)
            {
                // What the puck arrived with, as the player sees it.
                float incomingSpeed = (incomingVelocity - body.Rigidbody.linearVelocity).magnitude;

                // The stick has to be what made it fast. Tipped and deflected pucks come
                // in fast and leave no faster, and so does the puck of a quick dangle,
                // sent back about as fast as it came. Not asked of a puck still in the
                // one sweep: what it arrived with is that sweep's own doing.
                if (!sameSweep && shotSpeed - incomingSpeed < SHOT_GAIN_SHARE * shotSpeed)
                    return Skipped(cfg, stick, float.IsInfinity(sinceLastOnStick) || sinceLastOnStick >= SAME_SWEEP_SECONDS
                                                   ? "tipped or deflected" : "handling, sent back no faster than it came",
                                   shotSpeed, incomingSpeed, sinceLastOnStick);

                // Stickhandling: the same stick sending the puck back the other way a
                // moment after letting it go, however hard. A slapshot after a dangle has
                // its wind-up behind it, which loaded a slam, so a loaded slam is never
                // handling.
                float handlingTime = cfg.StickFlexHandlingTime;
                if (handlingTime > 0f && sinceLastOnStick >= CHATTER_SECONDS && sinceLastOnStick < handlingTime
                    && Vector3.Dot(lastWay, directionInFrame) < 0f && !(SlamNow(state, cfg, now) > 0f))
                    return Skipped(cfg, stick, "handling, sent back the other way", shotSpeed, incomingSpeed, sinceLastOnStick);
            }

            // StickFlexShotSpeedMultiplier: every shot, loaded or not, leaves this much
            // faster or slower as its shooter sees it. A slowed shot is not slowed past
            // the speed that makes it a shot, or it would end up slower than a release
            // that just missed being one.
            float multiplier = cfg.StickFlexShotSpeedMultiplier;
            if (!(multiplier >= 0f) || float.IsInfinity(multiplier)) multiplier = 1f;
            float scaledShotSpeed = shotSpeed * multiplier;
            if (multiplier < 1f) scaledShotSpeed = Mathf.Max(scaledShotSpeed, minShotSpeed);
            bool scaled = Mathf.Abs(scaledShotSpeed - shotSpeed) >= MIN_KICK;
            if (!scaled) scaledShotSpeed = shotSpeed;

            float swingSpeed = Mathf.Min(PeakSwingSpeed(state, directionInFrame), shotSpeed);

            float swing = Credited(state.BladeTravel, state.AimTravel, directionInFrame);
            if (struck)
                swing = Mathf.Max(swing, Credited(bladeTravelAtStart, aimTravelAtStart, directionInFrame));

            // The swing itself: the run the blade made at speed, how far that went along
            // the shot and how long it took. The impact stops the blade, so a strike is
            // judged on the run it arrived with if that went further.
            float swingSeconds = SwingRun(state, out float run);
            if (struck && runLengthAtStart > run)
            {
                run = runLengthAtStart;
                swingSeconds = swingSecondsAtStart;
            }
            // No more than the run is long: travel from before it, at an easy pace, is
            // not swing.
            swing = Mathf.Min(swing, run);

            // The shooter's own flex: a stiffer stick reads every measurement as less and
            // gives more for what it reads (the slam was read when it landed).
            float stiffness = StickFlexOwn.Stiffness(stick, cfg);

            float momentum = Curve(swing / stiffness, cfg.StickFlexMomentumMinSwing, cfg.StickFlexMomentumFullSwing)
                           * TimeShare(cfg, swingSeconds);
            float slam = SlamNow(state, cfg, now);
            float slamSpeed = state.SlamSpeed;
            float slamHeight = state.SlamHeight;
            float slamAir = state.SlamAir;

            // The weight leaned on the stick, for a puck that was carried: a struck one
            // was not on the blade long enough to be leaned into, and has its slam.
            float pressDepth = struck ? 0f : state.Press;
            float press = Curve(pressDepth / stiffness, cfg.StickFlexPressMin, cfg.StickFlexPressFull);

            float bonus = (Mathf.Max(0f, cfg.StickFlexMomentumBonus) * momentum
                         + Mathf.Max(0f, cfg.StickFlexSlamBonus) * slam
                         + Mathf.Max(0f, cfg.StickFlexPressBonus) * press) * stiffness;
            // The extra speed is scaled with the shot, so the multiplier is the whole
            // shot's and a loaded shot keeps its share.
            float kick = swingSpeed > 0f && bonus > 0f ? swingSpeed * bonus * multiplier : 0f;
            if (float.IsNaN(kick)) kick = 0f;
            bool kicked = kick >= MIN_KICK;
            if (!kicked) kick = 0f;

            float speedBefore = velocity.magnitude;
            float speedAfter = speedBefore;

            if (kicked || scaled)
            {
                Vector3 boosted = velocity + direction * (scaledShotSpeed - shotSpeed + kick);

                // The game holds a puck leaving a stick to its max speed; so does this.
                // A puck that is somehow already over it is not slowed down here.
                float cap = Mathf.Max(puck.MaxSpeed, speedBefore);
                boosted = Vector3.ClampMagnitude(boosted, cap);

                // PuckMaxLaunchVerticalSpeed bounds how fast a stick may send the puck
                // upward. The extra speed is not a way round it: it adds no climb past
                // that bound (or past what the puck already had, if that was more).
                float maxClimb = cfg.PuckMaxLaunchVerticalSpeed;
                if (maxClimb > 0f && boosted.y > velocity.y)
                    boosted.y = Mathf.Min(boosted.y, Mathf.Max(velocity.y, maxClimb));

                puckRigidbody.linearVelocity = boosted;
                speedAfter = boosted.magnitude;
                SetShotSpeed(puck, speedAfter);
            }

            if (kicked)
            {
                // Shown for a moment after the puck has gone: a struck puck is on the
                // blade for a tick or two, far too short for the bow to be seen otherwise.
                state.PulseLevel = LoadShare(cfg, momentum, slam, press);
                state.PulseUntil = now + PULSE_SECONDS;
                // The puck's own direction, now that it has one.
                state.PulseSide = BowSide(stick, cfg, direction);

                // Spent.
                state.BladeTravel = Vector3.zero;
                state.AimTravel = Vector3.zero;
                state.History[state.HistoryHead] = HISTORY_BREAK;
                state.SlamStrength = 0f;
                state.Press = 0f;
            }

            if (cfg.DebugStickFlex)
                Report(stick, struck, swing, swingSeconds, momentum, slamSpeed, slamHeight, slamAir, slam, pressDepth, press, swingSpeed, speedBefore, speedAfter,
                       StickFlexOwn.ServerRating(stick, cfg), stiffness);
            return true;
        }

        /// <summary>
        /// A fast release that is not a shot: nothing is added, spent or shown. With
        /// DebugStickFlex it goes to the server log, not the chat, with what it was
        /// judged on.
        /// </summary>
        private static bool Skipped(CompetitiveAdjustments.CompTweaksConfig cfg, Stick stick, string why, float shotSpeed,
                                    float incomingSpeed, float sinceLastOnStick)
        {
            if (!cfg.DebugStickFlex) return false;
            try
            {
                Player player = stick.Player;
                PluginCore.Log("[StickFlex] " + (player != null ? player.Username.ToString() : "?") + ": not a shot (" + why + "): left at "
                             + shotSpeed.ToString("0.0") + " m/s, came in at " + incomingSpeed.ToString("0.0")
                             + " m/s, "
                             + (float.IsInfinity(sinceLastOnStick) ? "not on this stick before" : sinceLastOnStick.ToString("0.00") + " s since it was last on this stick")
                             + ".");
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// How much of a stick's travel counts along a shot: the blade's or the aim's,
        /// whichever is less, and nothing for travel the other way.
        /// </summary>
        private static float Credited(Vector3 bladeTravel, Vector3 aimTravel, Vector3 direction)
        {
            float credited = Mathf.Min(Vector3.Dot(bladeTravel, direction), Vector3.Dot(aimTravel, direction));
            return credited > 0f ? credited : 0f;
        }

        /// <summary>The blade's highest speed along a direction over the last moments.</summary>
        private static float PeakSwingSpeed(State state, Vector3 directionInFrame)
        {
            float dt = Time.fixedDeltaTime;
            int ticks = dt > 0f ? Mathf.Clamp(Mathf.CeilToInt(SWING_SPEED_WINDOW / dt), 1, SWING_RING) : SWING_RING;

            float peak = 0f;
            for (int i = 0; i < ticks; i++)
            {
                int index = ((state.SwingHead - i) % SWING_RING + SWING_RING) % SWING_RING;
                float speed = Vector3.Dot(state.SwingVelocity[index], directionInFrame);
                if (speed > peak) peak = speed;
            }
            return peak;
        }

        /// <summary>The blade's velocity averaged over the last moments, in the body rotation frame.</summary>
        private static Vector3 RecentSwingVelocity(State state)
        {
            float dt = Time.fixedDeltaTime;
            int ticks = dt > 0f ? Mathf.Clamp(Mathf.CeilToInt(SWING_SPEED_WINDOW / dt), 1, SWING_RING) : SWING_RING;

            Vector3 sum = Vector3.zero;
            for (int i = 0; i < ticks; i++)
            {
                int index = ((state.SwingHead - i) % SWING_RING + SWING_RING) % SWING_RING;
                sum += state.SwingVelocity[index];
            }
            return sum / ticks;
        }

        // ── what players see ────────────────────────────────────────────────

        /// <summary>A puck is on this stick this tick (from the puck's own contact list).</summary>
        internal static void NotePuckOnStick(Stick stick)
        {
            State state = Find(stick);
            if (state != null) state.PuckTouchedAt = Time.fixedTime;
        }

        /// <summary>
        /// How loaded a stick is, as a share of the most its bonuses can give together:
        /// the same weighing the extra speed uses, so the bow shows what the shot will get.
        /// A slam goes with a struck puck and a press with a carried one, so "together"
        /// is the swing's bonus and the larger of those two, not all three.
        /// </summary>
        private static float LoadShare(CompetitiveAdjustments.CompTweaksConfig cfg, float momentum, float slam, float press)
        {
            float momentumBonus = Mathf.Max(0f, cfg.StickFlexMomentumBonus);
            float slamBonus = Mathf.Max(0f, cfg.StickFlexSlamBonus);
            float pressBonus = Mathf.Max(0f, cfg.StickFlexPressBonus);
            float total = momentumBonus + Mathf.Max(slamBonus, pressBonus);
            // Every bonus at zero (the multiplier alone is in use): still show the load.
            if (!(total > 0f)) return Mathf.Clamp01(Mathf.Max(momentum, Mathf.Max(slam, press)));
            return Mathf.Clamp01((momentumBonus * momentum + slamBonus * slam + pressBonus * press) / total);
        }

        /// <summary>
        /// The side the middle of the shaft bulges to, in the stick's own space: the way
        /// the puck is going, <paramref name="toward"/>, with whatever of that lies along
        /// the shaft taken out. The blade is held back by the puck and the ice while the
        /// hands push through, so the middle of the shaft leads and the blade trails; a
        /// backhand bows the opposite way to a forehand.
        ///
        /// With no direction to go by (zero), or one that runs along the shaft and so
        /// picks no side of it, the shaft bows outward, away from its own player: level
        /// from the player's upright line to the middle of the shaft, squared to the
        /// shaft, which for a blade on the ice in front is forward and up. Never toward
        /// the ice, which in game read as the stick sagging.
        ///
        /// StickFlexVisualTurn then turns the side about the shaft. Zero when there is no
        /// side to be had.
        /// </summary>
        private static Vector3 BowSide(Stick stick, CompetitiveAdjustments.CompTweaksConfig cfg, Vector3 toward)
        {
            Vector3 knob = stick.ShaftHandlePosition;
            Vector3 shaft = stick.BladeHandlePosition - knob;
            float length = shaft.magnitude;
            if (!(length > 0.01f)) return Vector3.zero;
            shaft /= length;

            Vector3 side = Vector3.zero;
            float size = toward.magnitude;
            if (size > 0.0001f && !float.IsNaN(size))
            {
                toward /= size;
                side = toward - shaft * Vector3.Dot(toward, shaft);
                // Within about a dozen degrees of the shaft it is not across it at all.
                if (!(side.magnitude > BOW_MIN_ACROSS)) side = Vector3.zero;
            }

            if (side == Vector3.zero)
            {
                PlayerBody body = stick.PlayerBody;
                if (body != null)
                {
                    Vector3 outward = knob + shaft * (length * 0.5f) - body.transform.position;
                    outward.y = 0f;
                    side = outward - shaft * Vector3.Dot(outward, shaft);
                }

                // A level stick pointing straight out from its player has no outward
                // side across it. Up is the side the hands are pushing from.
                if (!(side.magnitude > BOW_MIN_OUTWARD)) side = Vector3.up - shaft * Vector3.Dot(Vector3.up, shaft);
            }

            float magnitude = side.magnitude;
            if (!(magnitude > 0.0001f)) return Vector3.zero;
            side /= magnitude;

            float turn = cfg.StickFlexVisualTurn;
            if (turn != 0f && !float.IsNaN(turn) && !float.IsInfinity(turn))
                side = Quaternion.AngleAxis(turn, shaft) * side;

            return stick.transform.InverseTransformDirection(side).normalized;
        }

        // ── press ───────────────────────────────────────────────────────────

        // StickPositioner's aim, which it keeps to itself. Without it the press is
        // worked out from where the blade's target ended up instead.
        private static bool _aimLookedUp;
        private static AccessTools.FieldRef<StickPositioner, GameObject> _raycastOriginRef;
        private static AccessTools.FieldRef<StickPositioner, float> _maximumReachRef;

        private static void LookUpAim()
        {
            _aimLookedUp = true;
            try { _raycastOriginRef = AccessTools.FieldRefAccess<StickPositioner, GameObject>("raycastOrigin"); }
            catch (Exception e) { PluginCore.LogError("StickFlex: the stick's aim could not be read (" + e.Message + "); the press is worked out from the blade's target instead."); }
            try { _maximumReachRef = AccessTools.FieldRefAccess<StickPositioner, float>("maximumReach"); }
            catch (Exception e) { PluginCore.LogError("StickFlex: the stick's reach could not be read (" + e.Message + "); the game's public figure is used instead."); }
        }

        /// <summary>
        /// How far the stick is being pushed into the ice, in metres: the depth under the
        /// ice of the point the aim would reach at full length. The game puts the blade's
        /// target on the ice straight above that point, so nothing of this shows in where
        /// the stick is except that the blade comes in closer; it is the player aiming
        /// further down than the ice lets the blade go. Zero for a blade in the air.
        /// </summary>
        private static float PressDepth(StickPositioner positioner)
        {
            if (!positioner.IsGrounded) return 0f;
            if (!_aimLookedUp) LookUpAim();

            Vector3 origin = positioner.RaycastOriginPosition;
            Vector3 target = positioner.BladeTargetPosition;

            // Reach is the game's public figure, half a metre more than the aim's length.
            float reach = _maximumReachRef != null ? _maximumReachRef(positioner) : positioner.Reach - 0.5f;
            if (!(reach > 0f)) return 0f;

            // The ice under the blade's target, or the target's own height when the
            // ice cannot be found there (the target is put on whatever the aim met).
            if (!FreeBladeIceClearancePatch.TryGetIceHeight(target, out float iceY)) iceY = target.y;

            float depth;
            GameObject aim = _raycastOriginRef != null ? _raycastOriginRef(positioner) : null;
            if (aim != null)
            {
                depth = iceY - (origin.y + aim.transform.forward.y * reach);
            }
            else
            {
                // The target is level with the ice, straight above the aim's end: how
                // far out it is says how far down the aim's end must be.
                float outX = target.x - origin.x, outZ = target.z - origin.z;
                float drop = Mathf.Sqrt(Mathf.Max(0f, reach * reach - outX * outX - outZ * outZ));
                depth = drop - (origin.y - iceY);
            }

            if (!_pressRangeLogged) LogPressRange(positioner, origin.y - iceY, reach);

            if (float.IsNaN(depth) || !(depth > 0f)) return 0f;
            return Mathf.Min(depth, reach);
        }

        // The press a stick can reach depends on how high over the ice its aim starts,
        // which is in the game's prefab and not in its code. Logged once, from the first
        // stick measured, so StickFlexPressMin and StickFlexPressFull can be set from it.
        private static bool _pressRangeLogged;

        private static void LogPressRange(StickPositioner positioner, float height, float reach)
        {
            _pressRangeLogged = true;
            try
            {
                Player player = positioner.Player;
                PlayerInput input = player != null ? player.PlayerInput : null;
                float steepest = input != null ? input.MaximumStickRaycastOriginAngle.x : 80f;
                float most = reach * Mathf.Sin(Mathf.Clamp(steepest, 0f, 90f) * Mathf.Deg2Rad) - height;
                PluginCore.Log("[StickFlex] press range (logged once): the aim starts " + height.ToString("0.00")
                             + " m over the ice and is " + reach.ToString("0.00") + " m long, so the press is 0 with the blade "
                             + Mathf.Sqrt(Mathf.Max(0f, reach * reach - height * height)).ToString("0.00")
                             + " m out and " + Mathf.Max(0f, most).ToString("0.00") + " m at most, aimed " + steepest.ToString("0")
                             + " degrees down.");
            }
            catch (Exception) { }
        }

        /// <summary>
        /// Follows the press while the puck is on the blade. It builds over
        /// StickFlexPressTime seconds (about two thirds of the way in that long, nine
        /// tenths in a little over twice that) and lets go PRESS_FADE_RATIO times more
        /// slowly. Between touches of a carry, and while a release waits to be confirmed,
        /// it is held as it was; a stick with no puck on it has none.
        /// </summary>
        private static void TrackPress(State state, CompetitiveAdjustments.CompTweaksConfig cfg, StickPositioner positioner,
                                       float dt, float now)
        {
            if (!(cfg.StickFlexPressBonus > 0f) && !cfg.DebugStickFlex)
            {
                state.Press = 0f;
                return;
            }

            float since = now - state.PuckTouchedAt;
            if (since > PRESS_HOLD_SECONDS)
            {
                state.Press = 0f;
                return;
            }
            if (since > dt * PRESS_TOUCH_TICKS) return;

            float depth = PressDepth(positioner);
            float time = cfg.StickFlexPressTime;
            if (!(time >= MIN_PRESS_TIME)) time = MIN_PRESS_TIME;
            if (depth < state.Press) time *= PRESS_FADE_RATIO;

            state.Press += (depth - state.Press) * (1f - Mathf.Exp(-dt / time));
        }

        /// <summary>
        /// Works out how loaded the stick looks this tick and tells the clients when that
        /// has changed.
        /// </summary>
        private static void TrackVisual(Stick stick, State state, CompetitiveAdjustments.CompTweaksConfig cfg,
                                        Transform bodyTransform, float now, float stiffness)
        {
            float level = 0f;
            Vector3 side = Vector3.zero;
            bool shot = false;

            if (cfg.StickFlexVisual)
            {
                float slam = SlamNow(state, cfg, now);

                // A carry: the puck is on the blade and the blade is moving like a shot.
                float momentum = 0f;
                float press = 0f;
                Vector3 swingVelocity = state.SwingVelocity[state.SwingHead];
                float swingSpeed = swingVelocity.magnitude;
                if (swingSpeed > 0.5f)
                {
                    Vector3 directionInFrame = swingVelocity / swingSpeed;

                    if (now - state.PuckTouchedAt <= PUCK_ON_STICK_SECONDS)
                    {
                        float minShotSpeed = cfg.StickFlexMinShotSpeed;
                        if (!(minShotSpeed >= MIN_RELEASE_SPEED)) minShotSpeed = MIN_RELEASE_SPEED;
                        float like = Mathf.InverseLerp(CARRY_SPEED_FROM * minShotSpeed, CARRY_SPEED_FULL * minShotSpeed, swingSpeed);

                        float runSeconds = SwingRun(state, out float run);
                        float swing = Mathf.Min(Credited(state.BladeTravel, state.AimTravel, directionInFrame), run);
                        momentum = like * Curve(swing / stiffness, cfg.StickFlexMomentumMinSwing, cfg.StickFlexMomentumFullSwing)
                                 * TimeShare(cfg, runSeconds);
                        // The weight on the stick shows through the same sweep, and
                        // not while the puck is only being handled close in.
                        press = like * Curve(state.Press / stiffness, cfg.StickFlexPressMin, cfg.StickFlexPressFull);
                    }
                }

                level = LoadShare(cfg, momentum, slam, press);
                if (level > 0f)
                {
                    // The puck has not left yet, so where it is going is where the blade
                    // is taking it: the way the blade has been moving these last ticks,
                    // level. Only the level part, because the downswing of a slam is
                    // mostly downward and would bow the shaft at the ice. And only these
                    // last ticks, not the whole of its travel, which still has the
                    // wind-up in it, going the other way.
                    Vector3 toward = bodyTransform.rotation * RecentSwingVelocity(state);
                    toward.y = 0f;
                    if (!(toward.magnitude > BOW_HEADING_MIN_SPEED)) toward = Vector3.zero;
                    side = BowSide(stick, cfg, toward);
                }

                if (now < state.PulseUntil && state.PulseLevel > level)
                {
                    level = state.PulseLevel;
                    if (state.PulseSide != Vector3.zero)
                    {
                        side = state.PulseSide;
                        shot = true;
                    }
                }
            }

            float maxBend = cfg.StickFlexVisualBend;
            if (!(maxBend > 0f)) maxBend = 0f;
            // A softer shaft bows further for the same load, a stiffer one less.
            if (level > 0f) maxBend *= StickFlexOwn.Look(stick, cfg);
            int bendMm = Mathf.Clamp(Mathf.RoundToInt(level * maxBend * 1000f), 0, 255);

            // One bow, one side. The way the blade is going turns as the stick is swung
            // round its player, and a bulge following it round the shaft looks like the
            // stick twisting, not bending. So the side a bow started on is kept until the
            // stick is straight again, with one exception: the shot itself. Until then
            // the side is a guess at where the puck will go; the shot says where it went,
            // and the bow moves there once, straight across.
            if (!shot && state.SentBendMm > 0 && state.SentSide != Vector3.zero) side = state.SentSide;

            // A bow with no side to bulge to (a swing dead along the shaft) keeps the last
            // one, and has none to show if there never was one.
            if (side == Vector3.zero) side = state.SentSide;
            if (side == Vector3.zero) bendMm = 0;

            if (bendMm == 0 && state.SentBendMm == 0) return;

            float since = now - state.SentAt;
            bool edge = (bendMm == 0) != (state.SentBendMm == 0);
            if (!edge)
            {
                if (since < VISUAL_SEND_INTERVAL) return;
                bool moved = Mathf.Abs(bendMm - state.SentBendMm) >= VISUAL_SEND_STEP_MM
                          || Vector3.Dot(side, state.SentSide) < VISUAL_SEND_TURN;
                if (!moved && since < VISUAL_HEARTBEAT) return;
            }

            // Stamped before the send, so a send that keeps failing is not retried every tick.
            state.SentBendMm = bendMm;
            state.SentSide = side;
            state.SentAt = now;
            SendVisual(stick, bendMm, side);
        }

        private static bool _warnedVisualSend;

        private static void SendVisual(Stick stick, int bendMm, Vector3 side)
        {
            try
            {
                // A host draws its own sticks; a dedicated server draws nothing.
                if (!DashFallMod.ArenaProxyVisual.IsHeadless())
                    StickFlexVisual.Apply(stick, bendMm * 0.001f, side);

                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer || !stick.IsSpawned) return;
                // SendNamedMessageToAll skips a host's own client and complains when that
                // leaves nobody, see Stances.NotifyClients.
                int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
                if (remoteClients <= 0) return;
                CustomMessagingManager cmm = nm.CustomMessagingManager;
                if (cmm == null) return;

                using (var writer = new FastBufferWriter(VisualWireSizeBytes, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe(stick.NetworkObjectId);
                    writer.WriteValueSafe((byte)bendMm);
                    writer.WriteValueSafe((sbyte)Mathf.RoundToInt(Mathf.Clamp(side.x, -1f, 1f) * 127f));
                    writer.WriteValueSafe((sbyte)Mathf.RoundToInt(Mathf.Clamp(side.y, -1f, 1f) * 127f));
                    writer.WriteValueSafe((sbyte)Mathf.RoundToInt(Mathf.Clamp(side.z, -1f, 1f) * 127f));
                    // Reliable and in order: there are a handful of these per shot, and a
                    // lost "straight again" would leave a stick bowed until the client
                    // gave up on it.
                    cmm.SendNamedMessageToAll(VisualMessageName, writer, NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception e)
            {
                if (_warnedVisualSend) return;
                _warnedVisualSend = true;
                PluginCore.LogError("StickFlex: sending the visible flex failed (reported once): " + e.Message);
            }
        }

        // ── the game's own shot speed ───────────────────────────────────────

        // Puck.ShotSpeed is what the goal message reports. The game set it when the puck
        // left the stick, before the extra speed; its setter is private.
        private static readonly Action<Puck, float> _setShotSpeed = MakeShotSpeedSetter();

        private static Action<Puck, float> MakeShotSpeedSetter()
        {
            try
            {
                MethodInfo setter = AccessTools.PropertySetter(typeof(Puck), "ShotSpeed");
                if (setter == null) return null;
                return (Action<Puck, float>)Delegate.CreateDelegate(typeof(Action<Puck, float>), setter);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[COMPADJUST] StickFlex: Puck.ShotSpeed cannot be written (" + e.Message +
                                 "); a boosted shot is reported at its speed before the boost.");
                return null;
            }
        }

        private static void SetShotSpeed(Puck puck, float speed)
        {
            try { _setShotSpeed?.Invoke(puck, speed); }
            catch (Exception e) { ReportOnce("shot speed", e); }
        }

        // ── debug (DebugStickFlex) ──────────────────────────────────────────

        private static void Report(Stick stick, bool struck, float swing, float swingSeconds, float momentum, float slamSpeed, float slamHeight, float slamAir, float slam,
                                   float pressDepth, float press, float swingSpeed, float speedBefore, float speedAfter,
                                   int flex, float stiffness)
        {
            try
            {
                Player player = stick.Player;
                if (player == null) return;

                string text = "Flex " + (struck ? "strike" : "carry")
                            + ": swing " + swing.ToString("0.00") + " m in " + swingSeconds.ToString("0.00") + " s ("
                            + Mathf.RoundToInt(momentum * 100f) + "%)"
                            + ", slam " + (slam > 0f ? slamSpeed.ToString("0.0") + " m/s from " + slamHeight.ToString("0.00") + " m after "
                                                       + slamAir.ToString("0.00") + " s off the ice" : "none")
                            + " (" + Mathf.RoundToInt(slam * 100f) + "%)"
                            + ", press " + (struck ? "not counted" : pressDepth.ToString("0.00") + " m")
                            + " (" + Mathf.RoundToInt(press * 100f) + "%)"
                            + ", blade " + swingSpeed.ToString("0.0") + " m/s"
                            + ", flex " + flex + " (x" + stiffness.ToString("0.00") + ")"
                            + ", puck " + speedBefore.ToString("0.0") + " -> " + speedAfter.ToString("0.0") + " m/s";

                PluginCore.Log("[StickFlex] " + player.Username + ": " + text);

                // The chat gets the same readings in about half the room; the log line
                // above keeps the words, the kind of release and the blade's speed.
                string brief = "Flex: swing " + Mathf.RoundToInt(momentum * 100f) + "% ("
                             + swing.ToString("0.0") + "m " + swingSeconds.ToString("0.00") + "s), slam "
                             + Mathf.RoundToInt(slam * 100f) + "%"
                             + (slam > 0f ? " (" + slamSpeed.ToString("0.0") + "m/s " + slamHeight.ToString("0.0") + "m " + slamAir.ToString("0.00") + "s)" : "")
                             // A carried puck's press, also at 0%: the metres are what
                             // StickFlexPressMin and StickFlexPressFull are set from.
                             + (struck ? "" : ", press " + Mathf.RoundToInt(press * 100f) + "% (" + pressDepth.ToString("0.00") + "m)")
                             + ", puck " + speedBefore.ToString("0.0") + ">" + speedAfter.ToString("0.0");

                // And in smaller type. A system message is shown as rich text (the game
                // wraps it in a colour tag itself and only escapes what players type),
                // so a size tag is read, not printed.
                brief = "<size=" + DEBUG_CHAT_SIZE + ">" + brief + "</size>";

                var chat = NetSingleton<ChatManager>.Instance;
                if (chat != null) chat.Server_SendChatMessage(brief, "#b8b8b8", new ulong[] { player.OwnerClientId });
            }
            catch (Exception e) { ReportOnce("debug report", e); }
        }

        // These run every tick for every stick, so a fault is reported once, not per tick.
        internal static void ReportOnce(string where, Exception e)
        {
            if (_loggedError) return;
            _loggedError = true;
            PluginCore.LogError($"StickFlex {where} failed (further errors suppressed): {e}");
        }
    }

    /// <summary>
    /// On each puck: follows which sticks are on it, and tells <see cref="StickMomentumFlex"/>
    /// when one has let it go. The collision callbacks have to be Unity's own, on the
    /// puck's GameObject.
    /// </summary>
    public sealed class StickFlexPuckBehaviour : MonoBehaviour
    {
        private sealed class Touch
        {
            public Stick Stick;
            public float StartedAt;
            public float LastTouchedAt;
            public int ClearTicks;
            public Vector3 BladeTravelAtStart;
            public Vector3 AimTravelAtStart;
            public float SwingSecondsAtStart;
            public float RunLengthAtStart;
            public Vector3 IncomingVelocity;
            public float SinceLastOnStick;
            public bool LastWasShot;
            public Vector3 LastWay;
        }

        // The last time each stick let go of this puck, and whether that was a shot.
        private struct Left
        {
            public Stick Stick;
            public float At;
            public bool WasShot;
            public Vector3 Way;
        }

        private const int LEFT_KEPT = 6;

        private readonly List<Touch> _touches = new List<Touch>(4);
        private readonly List<Left> _left = new List<Left>(LEFT_KEPT);
        private Puck _puck;
        private Rigidbody _rigidbody;
        private Vector3 _velocityBefore;

        private void Awake()
        {
            _puck = GetComponent<Puck>();
            _rigidbody = GetComponent<Rigidbody>();
        }

        // The puck's velocity from before the physics step that is about to run, which is
        // what a stick it meets in that step finds it with: by the time the contact is
        // reported the velocity is already the one it left the collision with. Taken in
        // both loops because the game steps its physics from either (PhysicsManager).
        private void RememberVelocity()
        {
            if (_rigidbody != null) _velocityBefore = _rigidbody.linearVelocity;
        }

        private void Update() => RememberVelocity();

        private void NoteLeft(Stick stick, float at, bool wasShot, Vector3 way)
        {
            var left = new Left { Stick = stick, At = at, WasShot = wasShot, Way = way };
            for (int i = 0; i < _left.Count; i++)
            {
                if (_left[i].Stick != stick) continue;
                _left[i] = left;
                return;
            }
            if (_left.Count >= LEFT_KEPT) _left.RemoveAt(0);
            _left.Add(left);
        }

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        private void OnCollisionEnter(Collision collision)
        {
            try
            {
                if (!StickMomentumFlex.Enabled || !IsServer || _puck == null) return;
                if (!collision.gameObject.TryGetComponent<Stick>(out Stick stick)) return;

                float now = Time.fixedTime;
                for (int i = 0; i < _touches.Count; i++)
                {
                    if (_touches[i].Stick != stick) continue;
                    // Back on the stick before it counted as released: the same carry.
                    _touches[i].LastTouchedAt = now;
                    _touches[i].ClearTicks = 0;
                    return;
                }

                var touch = new Touch
                {
                    Stick = stick, StartedAt = now, LastTouchedAt = now,
                    IncomingVelocity = _velocityBefore, SinceLastOnStick = float.PositiveInfinity,
                };
                for (int i = 0; i < _left.Count; i++)
                {
                    if (_left[i].Stick != stick) continue;
                    touch.SinceLastOnStick = Mathf.Max(0f, now - _left[i].At);
                    touch.LastWasShot = _left[i].WasShot;
                    touch.LastWay = _left[i].Way;
                    break;
                }
                StickMomentumFlex.Snapshot(stick, out touch.BladeTravelAtStart, out touch.AimTravelAtStart, out touch.SwingSecondsAtStart,
                                           out touch.RunLengthAtStart);
                _touches.Add(touch);
            }
            catch (Exception e) { StickMomentumFlex.ReportOnce("puck contact", e); }
        }

        private void FixedUpdate()
        {
            if (_touches.Count == 0)
            {
                RememberVelocity();
                return;
            }

            try
            {
                if (!StickMomentumFlex.Enabled || !IsServer || _puck == null || _puck.CollisionReporter == null)
                {
                    _touches.Clear();
                    _left.Clear();
                    return;
                }

                float now = Time.fixedTime;
                for (int i = _touches.Count - 1; i >= 0; i--)
                {
                    Touch touch = _touches[i];
                    if (touch.Stick == null)
                    {
                        _touches.RemoveAt(i);
                        continue;
                    }

                    // The game's own count of the stick's colliders on the puck, kept up
                    // from the same callbacks, which all ran before this FixedUpdate.
                    if (_puck.CollisionReporter.IsTouching(touch.Stick.gameObject))
                    {
                        touch.LastTouchedAt = now;
                        touch.ClearTicks = 0;
                        StickMomentumFlex.NotePuckOnStick(touch.Stick);
                        continue;
                    }

                    touch.ClearTicks++;
                    bool struck = touch.LastTouchedAt - touch.StartedAt < StickMomentumFlex.CARRY_SECONDS;
                    if (!struck && touch.ClearTicks < StickMomentumFlex.CONFIRM_TICKS) continue;

                    _touches.RemoveAt(i);
                    bool shot = StickMomentumFlex.Release(_puck, touch.Stick, struck, touch.BladeTravelAtStart, touch.AimTravelAtStart,
                                                          touch.SwingSecondsAtStart, touch.RunLengthAtStart,
                                                          touch.IncomingVelocity, touch.SinceLastOnStick, touch.LastWasShot,
                                                          touch.LastWay, out Vector3 way);
                    // A shot clipped again on its way out stays that shot for as long as
                    // the clipping goes on.
                    bool sameShot = !shot && touch.LastWasShot && touch.SinceLastOnStick < StickMomentumFlex.CHATTER_SECONDS;
                    NoteLeft(touch.Stick, touch.LastTouchedAt, shot || sameShot, way);
                }
            }
            catch (Exception e) { StickMomentumFlex.ReportOnce("puck release", e); }
            finally { RememberVelocity(); }
        }
    }

    [HarmonyPatch(typeof(Puck), "OnNetworkPostSpawn")]
    public static class StickFlexPuckAttachPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Puck __instance)
        {
            try
            {
                if (__instance == null) return;
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;
                if (__instance.gameObject.GetComponent<StickFlexPuckBehaviour>() == null)
                    __instance.gameObject.AddComponent<StickFlexPuckBehaviour>();
            }
            catch (Exception e) { StickMomentumFlex.ReportOnce("puck attach", e); }
        }
    }

    // Server_FixedUpdate calls this once per tick for every stick the server is driving.
    [HarmonyPatch(typeof(Stick), "Server_UpdatePidControllers")]
    public static class StickFlexTrackPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance, float deltaTime)
        {
            try
            {
                if (__instance != null) StickMomentumFlex.Track(__instance, deltaTime);
            }
            catch (Exception e) { StickMomentumFlex.ReportOnce("tracking", e); }
        }
    }

    // Unity calls Stick.OnCollisionStay once per tick for each collider pair in contact.
    [HarmonyPatch(typeof(Stick), "OnCollisionStay")]
    public static class StickFlexContactPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance, Collision collision)
        {
            try
            {
                if (__instance != null) StickMomentumFlex.OnContact(__instance, collision);
            }
            catch (Exception e) { StickMomentumFlex.ReportOnce("contact", e); }
        }
    }

    [HarmonyPatch(typeof(Stick), nameof(Stick.OnNetworkDespawn))]
    public static class StickFlexDespawnPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance) => StickMomentumFlex.Forget(__instance);
    }
}
