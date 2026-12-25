// File: StickShaftUnstuck.cs
// Stick unstuck, for the shaft: a shaft carried off by something lets go of it.
//
// The whole-stick rule (StickOnBodyCollisions.Stick_FixedUpdate_Patch) measures the
// stick's origin against its player's body, and the origin is near the blade end. A
// stick whose blade is where it belongs while its shaft has been taken along by a
// body, a net or another stick never trips it.
//
// WHAT IS MEASURED. The shaft handle is the point the game holds the top of the stick
// by, and the shaft target is where the game is pulling it to. The distance between
// the two is how far the shaft is from where it belongs, whatever the pose.
//
// The first version measured the handle against the body, as the whole-stick rule
// does. That does not work for this end of the stick: with the stick pulled in the
// knob is normally far behind the player (2.79 m from the body's origin, measured on
// a skater's stick), so "further than normal" only began there, and a shaft taken
// from an ordinary pose had metres to go first. In game it was let go at 3.8 m.
//
// WHEN IT COUNTS. A shaft nothing touches is often far from its target too: around a
// metre in the middle of a fast aim change, more when it is wiggled. What sets a
// caught one apart is that something is holding it. So the shaft is let go when
//   - its handle is further than StickShaftStuckDistance from its target, and
//   - something has been touching the shaft (not the blade) for
//     StickUnstuckContactTime without a break (StickUnstuckContact).
// StickUnstuckNeedsContact off drops the second condition.
//
// Whatever is touching it, a handle further from the body than this kind of stick
// ever is in play, by the wide margin of StickUnstuckRange, is let go as well. That
// is the old rule, kept for a contact that was not seen.
//
// WHAT IS DONE. Every collider of the stick that is not part of the blade stops
// colliding with anything, and the game's own pull brings the shaft back. Once the
// handle is within StickShaftUnstuckDistance of its target they collide again. That
// distance has to stay above how far a carried stick trails (0.35 m at a sprint), or
// the shaft stays off while its player skates. The blade's colliders are never
// touched, so the blade keeps playing the puck throughout.
//
// The blade is the game's blade collider, whatever shares its object (Curved Stick
// puts the slices of a curved blade there) and anything tagged as a blade, as in
// Slash. Everything else on the stick is the shaft, the mid-stick collider included.
//
// Switched off per collider with excludeLayers, the way the whole-stick rule does it
// on the rigidbody: the two do not know of each other and each puts back only what it
// took. No other feature writes a stick collider's excludeLayers.
//
// Server only; nothing is sent to clients. Compiled and reasoned through; the first
// version was seen working in game (released and restored), this measure was not.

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

        // Used where the config has no positive number.
        private const float DefaultStuckDistance = 1f;
        private const float DefaultUnstuckDistance = 0.5f;

        /// <summary>
        /// One stick, once per physics tick, on the server, while StickUnstuck is on.
        /// <paramref name="range"/> is the stick's normal range, null while unknown;
        /// <paramref name="held"/> is what has been touching it.
        /// </summary>
        internal static void Tick(Stick stick, PlayerBody body, CompetitiveAdjustments.CompAdjustConfig cfg,
                                  StickUnstuckRange.Range range, StickUnstuckContact.Held held)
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

                StickPositioner positioner = stick.StickPositioner;
                if (positioner == null) return;

                // Read every tick so a config edit applies at once. Written this way
                // round so a NaN falls back too.
                float stuckDistance = cfg.StickShaftStuckDistance;
                if (!(stuckDistance > 0f)) stuckDistance = DefaultStuckDistance;
                float unstuckDistance = cfg.StickShaftUnstuckDistance;
                if (!(unstuckDistance > 0f)) unstuckDistance = DefaultUnstuckDistance;
                if (unstuckDistance > stuckDistance) unstuckDistance = stuckDistance;

                Vector3 handle = stick.ShaftHandlePosition;
                float offTarget = Vector3.Distance(handle, positioner.ShaftTargetPosition);

                if (released)
                {
                    if (offTarget < unstuckDistance)
                    {
                        // Not while the shaft is still inside what held it, or it is
                        // caught again at once. Held back for that for so long at most.
                        bool waitedOut = false;
                        if (held != null && StickUnstuckContact.StillInside(stick, true))
                        {
                            waitedOut = ++held.ShaftInsideTicks * Time.fixedDeltaTime > StickUnstuckContact.MaxInsideWait;
                            if (!waitedOut) return;
                        }
                        if (held != null) held.ShaftInsideTicks = 0;

                        Restore(stick);
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log(
                                $"Stick shaft is UNstuck ! Shaft handle to its target ({Who(stick)}) : {offTarget}" +
                                (waitedOut ? $". Still inside something after {StickUnstuckContact.MaxInsideWait} s, switched back on anyway" : ""));
                    }
                    return;
                }

                if (offTarget > stuckDistance)
                {
                    bool needContact = cfg.StickUnstuckNeedsContact && held != null;
                    float heldFor = held != null ? held.ShaftFor : 0f;
                    if (!needContact || (heldFor > 0f && heldFor >= ContactTime(cfg)))
                    {
                        int count = Release(stick);
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log(
                                $"Stick shaft is stuck ! Shaft handle to its target ({Who(stick)}) : {offTarget}, " +
                                $"{(needContact ? $"held for {heldFor:F2} s" : "contact not asked for")}. " +
                                $"{count} shaft collider(s) switched off, the blade left on.");
                        return;
                    }
                }

                // Whatever is or is not touching it: further from the body than this
                // kind of stick ever is in play.
                if (range != null)
                {
                    float toBody = Vector3.Distance(handle, body.Rigidbody.transform.position);
                    if (toBody > range.ShaftStuck)
                    {
                        int count = Release(stick);
                        if (DebugLogs)
                            CompetitiveAdjustments.ConfigManager.Log(
                                $"Stick shaft is stuck ! Shaft handle to PlayerBody ({Who(stick)}) : {toBody}, past the {range.ShaftStuck:F2} m " +
                                $"no stick reaches in play; {offTarget:F2} m from its target. {count} shaft collider(s) switched off, the blade left on.");
                    }
                }
            }
            catch (Exception ex)
            {
                // Every tick for every stick: reported once.
                if (_loggedError) return;
                _loggedError = true;
                CompetitiveAdjustments.ConfigManager.LogError($"Error in {nameof(StickShaftUnstuck)}.{nameof(Tick)} (reported once).\n{ex}");
            }
        }

        /// <summary>
        /// How long something has to hold a stick before it counts as caught. 0 means
        /// any contact; a NaN or a negative number is the default.
        /// </summary>
        internal static float ContactTime(CompetitiveAdjustments.CompAdjustConfig cfg)
        {
            float time = cfg != null ? cfg.StickUnstuckContactTime : DefaultContactTime;
            return time >= 0f ? time : DefaultContactTime;
        }

        internal const float DefaultContactTime = 0.1f;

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
