// File: StickShaftUnstuck.cs
// Stick unstuck, for the shaft: a shaft carried off by something lets go of it.
//
// The whole-stick rule (StickOnBodyCollisions.Stick_FixedUpdate_Patch) measures the
// stick's origin against its player's body, and the origin is near the blade end. A
// stick whose blade is where it belongs while its shaft has been taken along by a
// body, a net or another stick never trips it: the knob can be metres from the hands
// with the blade still in range.
//
// So the other end is measured the same way. The shaft handle is the point the game
// holds the top of the stick by (the hands). Once it is further than
// StickShaftStuckDistance from the body's origin, every collider of the stick that is
// not part of the blade stops colliding with anything, and the game's own pull brings
// the shaft back. Within StickShaftUnstuckDistance they collide again. The blade's
// colliders are never touched, so the blade keeps playing the puck throughout.
//
// The blade is the game's blade collider, whatever shares its object (Curved Stick
// puts the slices of a curved blade there) and anything tagged as a blade, as in
// Slash. Everything else on the stick is the shaft, the mid-stick collider included.
//
// Switched off per collider with excludeLayers, the way the whole-stick rule does it
// on the rigidbody: the two do not know of each other and each puts back only what it
// took. No other feature writes a stick collider's excludeLayers.
//
// A distance left at 0 is worked out from the stick (StickUnstuckRange). Server only;
// nothing is sent to clients. Compiled and reasoned through, not seen in game.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    internal static class StickShaftUnstuck
    {
        private sealed class Released
        {
            public Collider[] Colliders;
            public int[] ExcludeLayers;
        }

        private static readonly Dictionary<Stick, Released> _released = new Dictionary<Stick, Released>();
        private static readonly List<Collider> _scratch = new List<Collider>(16);
        private static bool _loggedError;

        private static bool DebugLogs =>
            CompetitiveAdjustments.ConfigManager.Config?.Dashfall?.EnableDebugLogs == true;

        /// <summary>Whether any shaft is switched off right now. For callers that only have to undo.</summary>
        internal static bool Any => _released.Count != 0;

        /// <summary>
        /// One stick, once per physics tick, on the server, while StickUnstuck is on.
        /// <paramref name="range"/> is the stick's normal range, null while unknown.
        /// </summary>
        internal static void Tick(Stick stick, PlayerBody body, CompetitiveAdjustments.CompAdjustConfig cfg,
                                  StickUnstuckRange.Range range)
        {
            try
            {
                bool released = _released.Count != 0 && _released.ContainsKey(stick);

                // Off, or a stick the server does not simulate (a replay's).
                if (cfg == null || !cfg.StickShaftUnstuck
                    || (stick.SynchronizedObject != null && stick.SynchronizedObject.IsDrivenExternally))
                {
                    if (released) Restore(stick);
                    return;
                }

                // Read every tick so a config edit applies at once. Written this way
                // round so a NaN counts as not set.
                float stuckDistance = cfg.StickShaftStuckDistance;
                float unstuckDistance = cfg.StickShaftUnstuckDistance;
                if (!(stuckDistance > 0f) || !(unstuckDistance > 0f))
                {
                    // Not set, and nothing to work it out from yet: left as it is.
                    if (range == null) return;
                    if (!(stuckDistance > 0f)) stuckDistance = range.ShaftStuck;
                    if (!(unstuckDistance > 0f)) unstuckDistance = range.ShaftUnstuck;
                }
                if (unstuckDistance > stuckDistance) unstuckDistance = stuckDistance;

                float distance = Vector3.Distance(stick.ShaftHandlePosition, body.Rigidbody.transform.position);

                if (released)
                {
                    if (distance < unstuckDistance)
                    {
                        Restore(stick);
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log($"Stick shaft is UNstuck ! Shaft handle to PlayerBody ({Who(stick)}) : {distance}");
                    }
                    return;
                }

                if (distance > stuckDistance)
                {
                    int count = Release(stick);
                    if (DebugLogs)
                        CompetitiveAdjustments.ConfigManager.Log($"Stick shaft is stuck ! Shaft handle to PlayerBody ({Who(stick)}) : {distance}. {count} shaft collider(s) switched off, the blade left on.");
                    return;
                }

                StickUnstuckRange.NotePeak(range, true, distance, stick);
            }
            catch (Exception ex)
            {
                // Every tick for every stick: reported once.
                if (_loggedError) return;
                _loggedError = true;
                CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickShaftUnstuck)}.{nameof(Tick)} (reported once).\n{ex}");
            }
        }

        private static string Who(Stick stick)
        {
            Player player = stick.Player;
            return player != null ? player.Username.ToString() : "?";
        }

        /// <summary>
        /// Every collider of the stick that is not part of the blade stops colliding
        /// with anything. What each excluded before is kept for <see cref="Restore"/>.
        /// </summary>
        private static int Release(Stick stick)
        {
            StickMesh stickMesh = stick.StickMesh;
            Collider gameBlade = stickMesh != null ? stickMesh.BladeCollider : null;
            GameObject bladeObject = gameBlade != null ? gameBlade.gameObject : null;

            stick.GetComponentsInChildren(true, _scratch);
            for (int i = _scratch.Count - 1; i >= 0; i--)
            {
                Collider c = _scratch[i];
                if (c == null || c.isTrigger || c.gameObject == bladeObject || c.CompareTag("Stick Blade"))
                    _scratch.RemoveAt(i);
            }

            var released = new Released
            {
                Colliders = _scratch.ToArray(),
                ExcludeLayers = new int[_scratch.Count],
            };
            _scratch.Clear();

            for (int i = 0; i < released.Colliders.Length; i++)
            {
                Collider c = released.Colliders[i];
                released.ExcludeLayers[i] = c.excludeLayers.value;
                c.excludeLayers = -1; // Everything
            }

            // Kept even when there was nothing to switch off (a stick with no shaft
            // collider), so the stick is not walked again on every tick it is out there.
            _released[stick] = released;
            return released.Colliders.Length;
        }

        /// <summary>Puts back what <see cref="Release"/> took from this stick's shaft.</summary>
        internal static void Restore(Stick stick)
        {
            if (!_released.TryGetValue(stick, out Released released))
                return;
            _released.Remove(stick);
            Restore(released);
        }

        private static void Restore(Released released)
        {
            for (int i = 0; i < released.Colliders.Length; i++)
            {
                // Unity null: the collider was destroyed in the meantime.
                Collider c = released.Colliders[i];
                if (c != null)
                    c.excludeLayers = released.ExcludeLayers[i];
            }
        }

        /// <summary>The stick is going away: nothing to put back, only to forget.</summary>
        internal static void Forget(Stick stick)
        {
            if (_released.Count != 0)
                _released.Remove(stick);
        }

        /// <summary>For the plugin being disabled: every shaft collides again.</summary>
        internal static void RestoreAll()
        {
            foreach (Released released in _released.Values)
            {
                try { Restore(released); }
                catch { }
            }
            _released.Clear();
        }
    }
}
