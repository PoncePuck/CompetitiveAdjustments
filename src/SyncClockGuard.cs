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
// step. It stops doing that when one frame takes too long: Unity caps how much time a
// single frame may hand to the simulation (Time.maximumDeltaTime), and whatever is over
// the cap is never simulated. After such a frame the server's stamps are that much
// behind, permanently, and every client's timeline is that much AHEAD of the newest
// data it has. A client in that state draws every object past its newest update, coasting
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
// WHAT THIS DOES
// It puts the skipped time back on the stamp. Clients then see what really happened, a
// gap in the updates as long as the stall, and are back in step on the first update
// after it instead of a second or two later.
//
//   frame cap     Exact and immediate. Each frame, the part of the frame over the cap,
//                 scaled as the game scaled it, is the simulated time that was skipped.
//                 It goes on the stamp of the next tick.
//   backlog       A fallback for a server that falls behind some other way (the
//                 script-stepped simulation mode runs at most one step per frame, so
//                 there a long frame leaves a backlog instead). Real time against
//                 simulated time is measured on every tick; when simulated time has
//                 been behind by more than two steps for 0.3 s without recovering, the
//                 shortfall goes on the stamp.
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
        // Simulated seconds Unity's frame cap skipped that are not on the stamp yet.
        private static double _pendingCap;
        private static int _lastFrame = -1;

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
        /// read (inside the physics step Unity reports the step's instead).
        /// </summary>
        public static void FrameTick()
        {
            if (!IsServer) return;

            // Once per frame whoever calls: a second call would count the frame twice.
            int frameCount = Time.frameCount;
            if (frameCount == _lastFrame) return;
            _lastFrame = frameCount;

            double now = Time.realtimeSinceStartupAsDouble;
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

            float frame = Time.unscaledDeltaTime;
            if (frame > _longestFrame) _longestFrame = frame;
            if (frame >= LongFrameSeconds) _longFrames++;

            // Unity hands the simulation min(frame, cap) * timeScale for this frame, and
            // Time.deltaTime is that product. The rest of the frame, at the same scale,
            // was dropped.
            float cap = Time.maximumDeltaTime;
            if (cap > 0f && frame > cap)
            {
                double skipped = (double)(frame - cap) * (Time.deltaTime / cap);
                if (skipped > 0.0) _pendingCap += skipped;
            }

            MaybeLog(now);
        }

        /// <summary>
        /// Before SynchronizedObjectManager.Server_Tick adds its step to the server time.
        /// </summary>
        public static void BeforeServerTick(float deltaTime, ref double serverTickTime)
        {
            double now = Time.realtimeSinceStartupAsDouble;

            // The manager zeroes its clock when the server stops.
            if (!_started || serverTickTime < _lastServerTime || now - _lastTickReal > IdleSeconds)
                Restart(now);

            if (!_announced && DebugLogs) Announce(deltaTime);

            double real = (now - _lastTickReal) * Time.timeScale;
            _lastTickReal = now;
            if (real > 0.0) _debt += real;
            _debt -= deltaTime;

            double add = 0.0;

            // Frame cap: exact, so all of it, however small.
            if (_pendingCap > 0.0)
            {
                add += _pendingCap;
                _addedCap += _pendingCap;
                _debt -= _pendingCap;
                _pendingCap = 0.0;
                _events++;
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
                PluginCore.Dbg($"[SyncClock] physics {Physics.simulationMode} at {rate:F0} steps/s, "
                               + $"target frame rate {Application.targetFrameRate}, "
                               + $"a frame over {Time.maximumDeltaTime * 1000f:F0} ms skips simulated time. "
                               + $"Catch-up is {(Enabled ? "on" : "OFF")}.");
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
                    string how = _addedBacklog > 0.0
                        ? $" ({_addedCap * 1000.0:F0} ms over the frame cap, {_addedBacklog * 1000.0:F0} ms of backlog)"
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
                                   + $"(the cap is {Time.maximumDeltaTime * 1000f:F0} ms).");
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
