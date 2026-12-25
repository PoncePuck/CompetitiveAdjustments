// File: StickUnstuckContact.cs
// Stick unstuck: whether a stick is being held by something.
//
// Distance alone cannot tell a stick that is caught from one that is swinging. A stick
// nothing touches runs past its targets on its own: it trails a moving player by
// 0.04 s of travel, a full-speed swing carries it 0.3 to 0.4 m past where it was
// aimed, and its shaft handle is routinely a metre from its target in the middle of a
// fast aim change. A margin wide enough for all of that lets a caught stick go a long
// way before it is let go (seen in game: 3.8 m, with a metre of margin).
//
// What a caught stick has that a swinging one has not is something touching it. So
// each stick's contacts are noted here, tick by tick, from Stick.OnCollisionStay
// (Unity calls it once per tick for each collider pair in contact), and the stuck
// rules ask how long the stick, or its shaft, has been held without a break. Past its
// range from the body any contact will do; the measures that act closer in
// (StickShaftUnstuck, StickBladeUnstuck) wait StickUnstuckContactTime.
//
// Not counted: the puck and the ice, which hold nothing, and the stick's own body,
// whose pairs with the stick are ignored but can be dropped for a moment.
//
// Server only, and only while StickUnstuck is on.

using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    internal static class StickUnstuckContact
    {
        // Ticks without a contact that do not end a hold: a stick dragged along by
        // something bounces on it.
        private const int GapTicks = 2;

        internal sealed class Held
        {
            // Set by the contacts of the physics step that has just run, taken by the
            // next stick tick.
            // Any: anything counted. Shaft: on a part of this stick that is not the
            // blade. Solid: with something that is not another stick.
            public bool AnyNow, ShaftNow, SolidNow;

            // Ticks in a row with a contact, gaps of up to GapTicks let through.
            public int AnyTicks, ShaftTicks, SolidTicks;
            public int AnyGap, ShaftGap, SolidGap;

            /// <summary>Seconds the stick has been held by something, 0 when it is not.</summary>
            public float AnyFor => AnyTicks * Time.fixedDeltaTime;

            /// <summary>Seconds anything but the blade has been held by something.</summary>
            public float ShaftFor => ShaftTicks * Time.fixedDeltaTime;

            /// <summary>Seconds the stick has been held by something that is not a stick.</summary>
            public float SolidFor => SolidTicks * Time.fixedDeltaTime;
        }

        private static readonly Dictionary<Stick, Held> _held = new Dictionary<Stick, Held>();
        private static int _puckLayer = -2, _iceLayer = -2;
        private static bool _loggedError;

        /// <summary>
        /// Once per stick per tick, before the stuck rules look: turns the contacts of
        /// the step that has just run into how long the stick has been held.
        /// </summary>
        internal static Held Advance(Stick stick)
        {
            if (!_held.TryGetValue(stick, out Held held))
            {
                held = new Held();
                _held[stick] = held;
                return held;
            }

            if (held.AnyNow) { held.AnyTicks++; held.AnyGap = 0; }
            else if (held.AnyTicks != 0 && ++held.AnyGap > GapTicks) held.AnyTicks = 0;

            if (held.ShaftNow) { held.ShaftTicks++; held.ShaftGap = 0; }
            else if (held.ShaftTicks != 0 && ++held.ShaftGap > GapTicks) held.ShaftTicks = 0;

            if (held.SolidNow) { held.SolidTicks++; held.SolidGap = 0; }
            else if (held.SolidTicks != 0 && ++held.SolidGap > GapTicks) held.SolidTicks = 0;

            held.AnyNow = false;
            held.ShaftNow = false;
            held.SolidNow = false;
            return held;
        }

        internal static void OnContact(Stick stick, Collision collision)
        {
            // Only sticks the stuck rules are looking at have an entry, so this is one
            // failed lookup for everything else (a client, the feature off).
            if (_held.Count == 0 || collision == null || !_held.TryGetValue(stick, out Held held)) return;
            if (held.AnyNow && held.ShaftNow && held.SolidNow) return;

            Collider other = collision.collider;
            if (other == null) return;

            if (_puckLayer == -2)
            {
                _puckLayer = LayerMask.NameToLayer("Puck");
                _iceLayer = LayerMask.NameToLayer("Ice");
            }
            int layer = other.gameObject.layer;
            if (layer == _puckLayer || layer == _iceLayer) return;

            if (StickAntiSlingshot.IsOwnBody(stick, other)) return;

            held.AnyNow = true;
            if (layer != StickOnBodyCollisions.STICK_LAYER) held.SolidNow = true;
            if (held.ShaftNow) return;

            // Which part of this stick it is on. Unknown counts as the shaft.
            Collider own = collision.contactCount > 0 ? collision.GetContact(0).thisCollider : null;
            if (own == null || !IsBlade(stick, own))
                held.ShaftNow = true;
        }

        /// <summary>
        /// The game's blade collider, whatever shares its object (Curved Stick's
        /// slices) and anything tagged as a blade.
        /// </summary>
        internal static bool IsBlade(Stick stick, Collider collider)
        {
            if (collider.CompareTag("Stick Blade")) return true;
            StickMesh stickMesh = stick.StickMesh;
            Collider gameBlade = stickMesh != null ? stickMesh.BladeCollider : null;
            return gameBlade != null && collider.gameObject == gameBlade.gameObject;
        }

        internal static void Forget(Stick stick)
        {
            if (_held.Count != 0) _held.Remove(stick);
        }

        internal static void Reset() => _held.Clear();

        // Per contact pair per tick: reported once.
        internal static void ReportOnce(Exception e)
        {
            if (_loggedError) return;
            _loggedError = true;
            PluginCore.LogError($"[StickUnstuck] Noting a stick's contacts failed (reported once).\n{e}");
        }
    }

    [HarmonyPatch(typeof(Stick), "OnCollisionStay")]
    public static class StickUnstuckContactPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance, Collision collision)
        {
            try
            {
                if (__instance != null) StickUnstuckContact.OnContact(__instance, collision);
            }
            catch (Exception e) { StickUnstuckContact.ReportOnce(e); }
        }
    }
}
