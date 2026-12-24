// File: SyncClockGuard.cs
// The time the server stamps on object updates keeps up with real time across a stall.
//
// WHAT GOES WRONG
// Every object update the server sends carries a server time, and that time is simulated
// time: SynchronizedObjectManager.Server_Tick adds one physics step to it per tick. Each
// client plays objects back on a timeline of its own that runs on REAL time and is only
// steered toward the server's stamps, at no more than 4% playback speed, unless it is
// off by more than a quarter of a second, in which case it snaps.
//
// Simulated time and real time stay together as long as the server simulates every
// step. It stops doing that when it falls too far behind, and how that happens depends
// on how the server is run (see HOW TIME IS LOST below). After that the server's stamps
// are that much behind, permanently, and every client's timeline is that much AHEAD of
// the newest data it has. A client in that state draws every object past its newest update, coasting
// on its last velocity: up to 5 ticks of travel, and up to 25 ticks of rotation. It stays
// that way until the 4% correction has eaten the gap, 25 times the gap: 60 ms skipped is
// a second and a half.
//
// That is the "sticks go ultra fast and over-react for a second or two after a faceoff
// respawn" report. The frame in which every player's body, stick, positioner and camera
// are despawned and spawned again is the long one, the bodies are frozen for the faceoff
// so they have no velocity to coast on, and the sticks are the only thing moving. It is
// also why B1231 showed it only on joining: there the long frame was the client's own
// first one (the game's own tooltip on MaxTimelineDriftTime describes exactly that).
//
// HOW TIME IS LOST
//   paced server  A dedicated server since build B1692. The game runs exactly one
//                 physics step per frame and hands Unity a fixed frame time
//                 (Time.captureDeltaTime), so Unity's own frame clock says nothing
//                 about real time any more. The game's FramePacer keeps the frames on
//                 a real time schedule instead: after a long frame it runs the next
//                 ones back to back until the schedule is caught up, which loses
//                 nothing, but it only ever catches up Time.maximumDeltaTime. A
//                 backlog over that is dropped from the schedule, and that is the
//                 simulated time that is never made up.
//   free running  A listen host, and every server before B1692. Unity caps how much
//                 time a single frame may hand to the simulation
//                 (Time.maximumDeltaTime), and whatever is over the cap is never
//                 simulated.
//
// WHAT THIS DOES
// It puts the skipped time back on the stamp. Clients then see what really happened, a
// gap in the updates as long as the stall, and are back in step on the first update
// after it instead of a second or two later.
//
//   frame pacer   Paced server. Exact and immediate. The pacer's schedule moves on by
//                 one frame interval per frame and by more only when it drops backlog,
//                 so whatever it moved beyond that is what was dropped. It goes on the
//                 stamp of the next tick.
//   frame cap     Free running. Exact and immediate. Each frame, the part of the frame
//                 over the cap, scaled as the game scaled it, is the simulated time
//                 that was skipped. It goes on the stamp of the next tick.
//   backlog       A fallback for a server that falls behind some other way (the
//                 script-stepped simulation mode runs at most one step per frame, so
//                 there a long frame leaves a backlog instead). Real time against
//                 simulated time is measured on every tick; when simulated time has
//                 been behind by more than two steps for 0.3 s without recovering, the
//                 shortfall goes on the stamp. NOT used on a paced server whose pacer
//                 can be read: there a backlog is something the pacer is about to make
//                 up, and putting it on the stamp as well would leave the stamps ahead
//                 of real time once it has. It is what a paced server falls back to if
//                 the pacer cannot be read.
//
// Nothing about the simulation changes: no step is added, removed or resized, and
// nothing is sent that was not sent before. Only the timestamp moves, and only forward.
//
// With Dashfall.EnableDebugLogs on, each correction is logged as [SyncClock], rate
// limited, and so is any frame over 50 ms whether or not it cost simulated time, so a
// server log says outright whether stalls are happening and how long they are. Without
// it this is silent.
//
// Server only. CompTweaks.SyncClockCatchUp, on by default; off still measures (and, with
// debug logs on, reports what it would have corrected).

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class SyncClockGuard
    {
        // A frame this long is worth a log line on its own.
        private const float LongFrameSeconds = 0.05f;

        // At most one log line per this many seconds, carrying everything since the last.
        private const double LogEverySeconds = 5.0;

        // The backlog rule: how long simulated time has to stay behind before it counts
        // as lost rather than late, and the fewest ticks that may decide it.
        private const double BacklogSeconds = 0.3;
        private const int BacklogMinTicks = 8;

        // How often the "normal" gap between real and simulated time is allowed to creep
        // up to where it has been sitting.
        private const double FloorAdaptSeconds = 1.0;

        // No tick for this long means the synchronisation is not running (no server yet,
        // or it stopped); what was measured before is dropped.
        private const double IdleSeconds = 2.0;

        // ── Frame side ───────────────────────────────────────────────────────────────
        // Simulated seconds skipped (by Unity's frame cap, or by the game's frame pacer
        // on a paced server) that are not on the stamp yet.
        private static double _pendingCap;
        private static int _lastFrame = -1;
        private static double _lastFrameReal;

        // ── Frame pacer (paced server) ───────────────────────────────────────────────
        // FramePacer.nextFrameTimestamp and frameInterval, both in Stopwatch ticks. Found
        // by name: the class does not exist before B1692, and its fields are private.
        private static bool _pacerLookedUp;
        private static AccessTools.FieldRef<long> _pacerNext;
        private static AccessTools.FieldRef<long> _pacerInterval;

        // The pacer's schedule as of the last frame it was read on.
        private static bool _pacerPrimed;
        private static long _pacerLastNext;
        private static long _pacerLastInterval;
        private static int _pacerLastFrame;

        // The server is paced and the pacer was read this frame, so lost time comes from
        // the pacer and the backlog rule stays out of it.
        private static bool _pacerExact;

        // ── Tick side ────────────────────────────────────────────────────────────────
        private static bool _started;
        private static double _lastServerTime;
        private static double _lastTickReal;

        // Real time (scaled by the game's time scale) minus simulated time minus what has
        // already been put on the stamp. Sits in a narrow band while the server keeps up.
        private static double _debt;
        private static double _floor;
        private static bool _haveFloor;
        private static double _adaptStart;
        private static double _adaptMin;

        private static int _runTicks;
        private static double _runStart;
        private static double _runMin;

        // ── Log ──────────────────────────────────────────────────────────────────────
        private static bool _announced;
        private static double _nextLogAt;
        private static float _longestFrame;
        private static int _longFrames;
        private static double _addedCap;
        private static double _addedBacklog;
        private static int _events;

        private static bool Enabled
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config == null || config.CompTweaks == null || config.CompTweaks.SyncClockCatchUp;
            }
        }

        private static bool IsServer =>
            NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

        // The same switch PluginCore.Dbg reads, checked here first so that nothing is
        // formatted for a line that will not be written.
        private static bool DebugLogs
        {
            get
            {
                var config = CompetitiveAdjustments.ConfigManager.Config;
                return config != null && config.Dashfall != null && config.Dashfall.EnableDebugLogs;
            }
        }

        /// <summary>
        /// Once per rendered frame, from Update, so the frame's own timings are the ones
        /// read (inside the physics step Unity reports the step's).
        /// </summary>
        public static void FrameTick()
        {
            if (!IsServer) return;

            // Once per frame whoever calls: a second call would count the frame twice.
            int frameCount = Time.frameCount;
            if (frameCount == _lastFrame) return;
            bool consecutive = frameCount == _lastFrame + 1;
            _lastFrame = frameCount;

            double now = Time.realtimeSinceStartupAsDouble;
            double sinceLastFrame = consecutive ? now - _lastFrameReal : 0.0;
            _lastFrameReal = now;

            // Read on every frame, ticking or not, so that the schedule it is compared
            // with is never older than one frame.
            bool paced = IsPaced;
            double dropped = paced ? TakePacerDrop(frameCount) : ForgetPacer();

            if (!_started || now - _lastTickReal > IdleSeconds)
            {
                // Not ticking. Loading stalls from before the first tick are not owed
                // to anyone.
                _started = false;
                _pendingCap = 0.0;
                _longestFrame = 0f;
                _longFrames = 0;
                return;
            }

            // A paced server's Unity frame clock is the fixed step, so there the frame is
            // timed here instead.
            float frame = paced ? (float)sinceLastFrame : Time.unscaledDeltaTime;
            if (frame > _longestFrame) _longestFrame = frame;
            if (frame >= LongFrameSeconds) _longFrames++;

            if (paced)
            {
                // What the pacer dropped is real time. The game simulates real time
                // scaled by its time scale, so that is how much simulated time it was.
                if (dropped > 0.0) _pendingCap += dropped * Time.timeScale;
            }
            else
            {
                // Unity hands the simulation min(frame, cap) * timeScale for this frame, and
                // Time.deltaTime is that product. The rest of the frame, at the same scale,
                // was dropped.
                float cap = Time.maximumDeltaTime;
                if (cap > 0f && frame > cap)
                {
                    double skipped = (double)(frame - cap) * (Time.deltaTime / cap);
                    if (skipped > 0.0) _pendingCap += skipped;
                }
            }

            MaybeLog(now);
        }

        /// <summary>
        /// True when the game hands Unity a fixed frame time, which is how B1692 and later
        /// run a dedicated server: one physics step per frame, frames kept on schedule by
        /// FramePacer.
        /// </summary>
        private static bool IsPaced => Time.captureDeltaTime > 0f;

        private static bool PacerReadable
        {
            get
            {
                if (!_pacerLookedUp)
                {
                    _pacerLookedUp = true;
                    try
                    {
                        Type pacer = AccessTools.TypeByName("FramePacer");
                        var next = pacer != null ? AccessTools.Field(pacer, "nextFrameTimestamp") : null;
                        var interval = pacer != null ? AccessTools.Field(pacer, "frameInterval") : null;
                        if (next != null && interval != null
                            && next.IsStatic && interval.IsStatic
                            && next.FieldType == typeof(long) && interval.FieldType == typeof(long))
                        {
                            _pacerNext = AccessTools.StaticFieldRefAccess<long>(next);
                            _pacerInterval = AccessTools.StaticFieldRefAccess<long>(interval);
                        }
                    }
                    catch
                    {
                        _pacerNext = null;
                        _pacerInterval = null;
                    }
                }
                return _pacerNext != null && _pacerInterval != null;
            }
        }

        /// <summary>
        /// Real seconds the game's frame pacer has dropped from its schedule since the last
        /// frame this was called on, 0 when it dropped nothing or cannot be read.
        ///
        /// FramePacer.SteerFrameRate runs once per frame, before anything else in it:
        ///     next = max(next, now - Time.maximumDeltaTime);   // drops backlog over the cap
        ///     next += frameInterval;
        /// so between two frames the schedule moves by exactly one interval per frame plus
        /// whatever was dropped. Whole Stopwatch ticks, so "nothing dropped" is exactly 0.
        /// </summary>
        private static double TakePacerDrop(int frameCount)
        {
            _pacerExact = false;
            if (!PacerReadable) return 0.0;

            long next, interval;
            try
            {
                next = _pacerNext();
                interval = _pacerInterval();
            }
            catch
            {
                // Not again: this is on every frame.
                _pacerNext = null;
                _pacerInterval = null;
                _pacerPrimed = false;
                return 0.0;
            }

            if (interval <= 0L)
            {
                _pacerPrimed = false;
                return 0.0;
            }
            _pacerExact = true;

            // A different interval means the pacer was started again for a new tick rate,
            // from a fresh schedule that has nothing to do with the one remembered.
            double dropped = 0.0;
            long frames = (long)frameCount - _pacerLastFrame;
            if (_pacerPrimed && interval == _pacerLastInterval && frames > 0L)
            {
                long over = next - _pacerLastNext - interval * frames;
                if (over > 0L) dropped = (double)over / System.Diagnostics.Stopwatch.Frequency;
            }

            _pacerPrimed = true;
            _pacerLastNext = next;
            _pacerLastInterval = interval;
            _pacerLastFrame = frameCount;
            return dropped;
        }

        private static double ForgetPacer()
        {
            _pacerExact = false;
            _pacerPrimed = false;
            return 0.0;
        }

        /// <summary>
        /// Before SynchronizedObjectManager.Server_Tick adds its step to the server time.
        /// </summary>
        public static void BeforeServerTick(float deltaTime, ref double serverTickTime)
        {
            double now = Time.realtimeSinceStartupAsDouble;

            // The pacer steers at the very start of a frame, so what it dropped for a
            // stall in the frame before is already known here, ahead of this frame's
            // Update. Taking it now puts it on this tick's stamp rather than the next
            // one's. FrameTick then finds nothing new for this frame.
            double dropped = IsPaced ? TakePacerDrop(Time.frameCount) : 0.0;

            // The manager zeroes its clock when the server stops.
            if (!_started || serverTickTime < _lastServerTime || now - _lastTickReal > IdleSeconds)
                Restart(now);
            else if (dropped > 0.0)
                _pendingCap += dropped * Time.timeScale;

            if (!_announced && DebugLogs) Announce(deltaTime);

            double real = (now - _lastTickReal) * Time.timeScale;
            _lastTickReal = now;
            if (real > 0.0) _debt += real;
            _debt -= deltaTime;

            double add = 0.0;

            // Frame pacer or frame cap: exact, so all of it, however small.
            if (_pendingCap > 0.0)
            {
                add += _pendingCap;
                _addedCap += _pendingCap;
                _debt -= _pendingCap;
                _pendingCap = 0.0;
                _events++;
            }

            // On a paced server the pacer has already said exactly what was lost. What is
            // left between real and simulated time there is backlog it is catching up, or
            // about to, and must not go on the stamp as well. Nothing is kept either: if
            // this stops being true the rule below starts from scratch.
            if (_pacerExact)
            {
                if (add > 0.0 && Enabled) serverTickTime += add;
                _lastServerTime = serverTickTime;
                _debt = 0.0;
                _haveFloor = false;
                _runTicks = 0;
                return;
            }

            // Backlog: measured, so only what has stayed for a while.
            double threshold = Math.Max(2.0 * deltaTime, 0.02);
            if (!_haveFloor)
            {
                _floor = _debt;
                _haveFloor = true;
                _adaptStart = now;
                _adaptMin = _debt;
            }
            if (_debt < _floor) _floor = _debt;
            if (_debt < _adaptMin) _adaptMin = _debt;

            double over = _debt - _floor;
            if (over > threshold)
            {
                if (_runTicks == 0)
                {
                    _runStart = now;
                    _runMin = over;
                }
                else if (over < _runMin) _runMin = over;
                _runTicks++;

                if (_runTicks >= BacklogMinTicks && now - _runStart >= BacklogSeconds)
                {
                    add += _runMin;
                    _addedBacklog += _runMin;
                    _debt -= _runMin;
                    _runTicks = 0;
                    _events++;
                }
            }
            else
            {
                _runTicks = 0;
            }

            // A gap that has been a little higher for a whole second is the new normal
            // (the phase between frames and steps wanders). Anything larger is left for
            // the rule above.
            if (now - _adaptStart >= FloorAdaptSeconds)
            {
                if (_adaptMin > _floor && _adaptMin - _floor <= threshold) _floor = _adaptMin;
                _adaptStart = now;
                _adaptMin = double.MaxValue;
            }

            if (add > 0.0 && Enabled) serverTickTime += add;
            _lastServerTime = serverTickTime;
        }

        private static void Restart(double now)
        {
            _started = true;
            _lastTickReal = now;
            _pendingCap = 0.0;
            _debt = 0.0;
            _haveFloor = false;
            _runTicks = 0;
            _longestFrame = 0f;
            _longFrames = 0;
            _addedCap = 0.0;
            _addedBacklog = 0.0;
            _events = 0;
            _nextLogAt = now + LogEverySeconds;
        }

        private static void Announce(float deltaTime)
        {
            _announced = true;
            try
            {
                float rate = deltaTime > 0f ? 1f / deltaTime : 0f;
                string onOff = $"Catch-up is {(Enabled ? "on" : "OFF")}.";
                if (!IsPaced)
                {
                    PluginCore.Dbg($"[SyncClock] physics {Physics.simulationMode} at {rate:F0} steps/s, "
                                   + $"target frame rate {Application.targetFrameRate}, "
                                   + $"a frame over {Time.maximumDeltaTime * 1000f:F0} ms skips simulated time. "
                                   + onOff);
                }
                else
                {
                    // The target frame rate is not reported here: the pacer rewrites it on
                    // every frame to steer the next one.
                    PluginCore.Dbg($"[SyncClock] physics {Physics.simulationMode} at {rate:F0} steps/s, one per frame, "
                                   + $"frames paced by the game. A backlog of up to {Time.maximumDeltaTime * 1000f:F0} ms "
                                   + "is caught up, more than that is dropped and skips simulated time. "
                                   + (PacerReadable
                                       ? "Read from the game's frame pacer. "
                                       : "The game's frame pacer could not be read, so it is measured against real time "
                                         + $"instead and corrected after {BacklogSeconds:F1} s. ")
                                   + onOff);
                }
            }
            catch { }
        }

        private static void MaybeLog(double now)
        {
            if (now < _nextLogAt) return;
            if (_events == 0 && _longFrames == 0) return;
            _nextLogAt = now + LogEverySeconds;

            if (DebugLogs) Report();

            _longestFrame = 0f;
            _longFrames = 0;
            _addedCap = 0.0;
            _addedBacklog = 0.0;
            _events = 0;
        }

        private static void Report()
        {
            try
            {
                double added = _addedCap + _addedBacklog;
                string frames = $"{_longFrames} frame(s) over {LongFrameSeconds * 1000f:F0} ms, longest {_longestFrame * 1000f:F0} ms";
                if (added > 0.0)
                {
                    string exact = IsPaced ? "dropped by the frame pacer" : "over the frame cap";
                    string how = _addedBacklog > 0.0
                        ? $" ({_addedCap * 1000.0:F0} ms {exact}, {_addedBacklog * 1000.0:F0} ms of backlog)"
                        : "";
                    PluginCore.Dbg($"[SyncClock] server stalled: {frames}. {added * 1000.0:F0} ms of simulated time "
                                   + $"was skipped{how}; "
                                   + (Enabled
                                       ? "the object sync clock was moved forward by the same amount."
                                       : "NOT corrected, SyncClockCatchUp is off, so clients run ahead until they ease back."));
                }
                else
                {
                    PluginCore.Dbg($"[SyncClock] long server frame: {frames}. No simulated time was skipped "
                                   + (IsPaced
                                       ? $"(a backlog of up to {Time.maximumDeltaTime * 1000f:F0} ms is caught up)."
                                       : $"(the cap is {Time.maximumDeltaTime * 1000f:F0} ms)."));
                }
            }
            catch { }
        }
    }

    // First, so the stamp is right before anything else that hooks the tick reads it.
    // Guarded: the game wraps this whole tick in a catch, and a throw from a hook would
    // not crash, it would silently stop object sync for everyone.
    [HarmonyPatch(typeof(SynchronizedObjectManager), "Server_Tick")]
    [HarmonyPriority(Priority.First)]
    public static class SyncClockGuardTickPatch
    {
        [HarmonyPrefix]
        public static void Prefix(float deltaTime, ref double ___serverTickTime)
        {
            try { SyncClockGuard.BeforeServerTick(deltaTime, ref ___serverTickTime); }
            catch { /* never throw into the synchronisation tick */ }
        }
    }
}
