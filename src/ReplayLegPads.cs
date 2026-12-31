// ReplayLegPads.cs - Carry goalie leg pad pose through the vanilla replay system.
//
// The recorder stores exactly ten fields per body and none of them describe pad
// pose: a half butterfly and a velocity-extended pad both record as
// IsSliding=true, IsExtendedLeft=false, IsExtendedRight=false, because Stances
// zeroes the extend inputs before vanilla HandleInputs and DashExtendSuppressPatches
// reverts the NetworkVariables. Playback cannot re-derive the pose either: a replay
// body is RigidbodyConstraints.FreezeAll so UpdateVelocityExtend always reads zero
// velocity, and vanilla skips HandleInputs for replay bodies so Stances never seeds
// its state. So we record the two floats and two bools that are the entire input to
// both client appliers, and push them back through the existing CMM channels at
// playback time.
//
// This costs nothing in wire format or compatibility. Our payloads land in
// ReplayRecording.events, a List of boxed entries that never leaves the server
// process: not serialized, not sent, not written to disk, so there is no format to
// version. (Before B1231 this was ReplayRecorder.EventMap, a
// SortedList<int, List<(string, object)>>; the storage moved, the property did not.)
// Server_ReplayEvent is a switch with no default case, so vanilla silently ignores our
// event type. Our payload is per-tick absolute state rather than cumulative, so
// skipping it during the replay pre-roll loses nothing.
//
// The beta keys replay events by the ReplayEventType enum instead of a string, and the
// playback half moved from ReplayPlayer to ReplayPlayback. Ours is an enum value outside
// the range the game defines, which both of its switches (Server_ReplayEvent and
// Server_CollectSurvivorEvent) fall through on.
//
// Deliberately in the DashFallMod namespace, which DashFallGameMod patches
// unconditionally on every role. Both patched methods are IsServer-gated by vanilla,
// so on a pure client these patches exist and are never invoked.

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace DashFallMod
{
    /// <summary>
    /// Boxed into ReplayRecorder.EventMap, which holds System.Object and never leaves
    /// the server process. Nothing here is serialized, so field layout is free to change.
    /// </summary>
    internal struct ReplayLegPadState
    {
        public ulong OwnerClientId;
        public float LeftExtension;
        public float RightExtension;
        public bool StanceLeft;
        public bool StanceRight;
    }

    [HarmonyPatch]
    internal static class ReplayLegPadPatches
    {
        // 'C','A': far outside ReplayEventType's own values (0..9).
        internal const ReplayEventType EventType = (ReplayEventType)0x4341;

        // Both paths run at the recorder's tick rate, and recording runs for the whole
        // match on a dedicated server, so an unlatched warning here is 15 lines a second
        // for as long as the fault lasts. Latched the same way SmallPatches latches its
        // missing-butterfly warning.
        private static bool _loggedRecordFailure;
        private static bool _loggedApplyFailure;

        private static void WarnOnce(ref bool latch, string what, Exception e)
        {
            if (latch) return;
            latch = true;
            Debug.LogWarning("[CA/Replay] " + what + " (further occurrences suppressed): " + e.Message);
        }

        /// Target rate for our pad samples, in hertz. This is what the recorder itself
        /// ran at before B1231, so playback fidelity is unchanged from the original design.
        private const float TargetSampleHz = 15f;

        /// <summary>
        /// How many recorder ticks to skip between pad samples.
        ///
        /// Before B1231 the recorder ticked from its own Update at ReplayManager.tickRate,
        /// which was 15, and one sample per tick was the whole design. B1231 moved it onto
        /// PhysicsManager.OnAfterSimulate, and ReplayRecorder.Server_OnAfterSimulate does
        /// not throttle: it calls Server_Tick() on every simulate step, so the recorder now
        /// runs at the physics rate (code default 100).
        ///
        /// That matters more for us than for vanilla. Vanilla's pose, state and input
        /// samples go into ReplayTrack&lt;T&gt;, which drops expired chunks via
        /// DropExpiredChunks and is bounded by retainedSeconds. Our samples go through
        /// Server_AddReplayEvent into ReplayRecording.events, a plain List with no trim
        /// path at all, so they accumulate for the life of the recording. Left alone that
        /// is 6.7x the previous growth rate on a dedicated server that records all match.
        /// </summary>
        private static int SampleStride()
        {
            var physicsManager = MonoSingleton<PhysicsManager>.Instance;
            if (physicsManager == null) return 1;
            return Mathf.Max(1, Mathf.RoundToInt(physicsManager.TickRate / TargetSampleHz));
        }

        /// <summary>
        /// ReplayRecorder.Server_OnAfterSimulate calls Server_Tick() and only then
        /// TickCount++, so a postfix appends into the same tick bucket vanilla just filled,
        /// immediately after that tick's pose and state samples for the same player.
        ///
        /// Decimated by SampleStride. Keying off the absolute tick number rather than a
        /// counter means Server_StartRecording installing a fresh recording needs no reset.
        /// </summary>
        [HarmonyPatch(typeof(ReplayRecorder), "Server_Tick")]
        [HarmonyPostfix]
        public static void Server_Tick_Postfix(ReplayRecorder __instance)
        {
            if (!GoalieDashExtend.Enabled && !Stances.Enabled) return;

            int stride = SampleStride();
            if (stride > 1 && (__instance.Tick % stride) != 0) return;

            System.Collections.Generic.List<Player> players;
            try { players = GameAccess.GetSpawnedPlayers(); }
            catch (Exception e) { WarnOnce(ref _loggedRecordFailure, "leg pad record failed", e); return; }

            // GetSpawnedPlayers defaults to includeReplay:false, so a replay running
            // during a goal celebration cannot record its own ghosts back into the map.
            foreach (var p in players)
            {
                // Per player rather than around the loop. A player torn down between
                // GetSpawnedPlayers returning and this body running would otherwise cost
                // every later goalie its record for this tick, and their ghosts would hold
                // the previous pose for a frame on playback.
                try
                {
                    if (p == null) continue;
                    if (p.Role != PlayerRole.Goalie) continue;

                    var body = p.PlayerBody;
                    if (body == null) continue;

                    GoalieDashExtend.TryGetBodyExtensions(body, out float left, out float right);
                    var st = Stances.GetState(body);

                    __instance.Server_AddReplayEventAtTick(__instance.Tick, EventType, new ReplayLegPadState
                    {
                        OwnerClientId = p.OwnerClientId,
                        LeftExtension = left,
                        RightExtension = right,
                        StanceLeft = st.extendLeft,
                        StanceRight = st.extendRight
                    });
                }
                catch (Exception e) { WarnOnce(ref _loggedRecordFailure, "leg pad record failed", e); }
            }
        }

        /// <summary>
        /// Postfix rather than prefix so vanilla has already applied this tick's
        /// PlayerBodyMove (IsSliding / IsExtendedLeft / IsExtendedRight, which drive the
        /// pad's vanilla state enum) before we push our pose on top of it.
        /// </summary>
        [HarmonyPatch(typeof(ReplayPlayback), "Server_ReplayEvent")]
        [HarmonyPostfix]
        public static void Server_ReplayEvent_Postfix(ReplayEventType eventType, object eventData)
        {
            if (eventType != EventType) return;

            // An escape from here would abort the loop in ReplayPlayback.Server_ApplyEvents
            // and, with it, this tick's state samples and poses, so the whole replay would
            // stall on one bad frame. Swallow everything.
            try
            {
                if (!(eventData is ReplayLegPadState d)) return;

                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;

                // Replay players own client id + 1337; the ghost may already be gone.
                var rp = PlayerRegistry.GetReplayPlayerByClientId(d.OwnerClientId);
                if (rp == null) return;

                var body = rp.PlayerBody;
                if (body == null) return;

                var netObj = body.GetComponent<NetworkObject>();
                if (netObj == null) return;

                GoalieDashExtend.ServerBroadcastExtension(netObj.NetworkObjectId, d.LeftExtension, d.RightExtension);
                Stances.ServerBroadcastStance(netObj.NetworkObjectId, d.StanceLeft, d.StanceRight);

                // SendNamedMessageToAll never self-delivers to the local client and both
                // CMM handlers are only registered when !IsServer, so a host watching its
                // own replay has to be fed directly.
                if (nm.IsClient)
                {
                    GoalieDashExtend.ClientApplyExtension(body, d.LeftExtension, d.RightExtension);
                    Stances.ClientApplyStance(body, d.StanceLeft, d.StanceRight);
                }
            }
            catch (Exception e) { WarnOnce(ref _loggedApplyFailure, "leg pad apply failed", e); }
        }
    }
}
