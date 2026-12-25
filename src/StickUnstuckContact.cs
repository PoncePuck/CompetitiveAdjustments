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

            // Ticks the whole stick, and the shaft, have been kept off only because
            // they were still inside something. See StillInside.
            public int InsideTicks, ShaftInsideTicks;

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

        // ---- still inside what caught it ---------------------------------------------
        //
        // A stick that has been let go is pulled back toward its targets through
        // whatever was holding it. Switched back on by distance alone, it came back on
        // a tick later while still in that thing and was caught again at once (four
        // times in 0.7 s, seen in game). So before its collisions return, the stick's
        // own shapes are tested against what is around them, and it stays off for as
        // long as one of them is inside something it would collide with.
        //
        // A test, not a contact: a stick that is switched off has no contacts.
        // Counted is what the stick would meet once it is back on: not triggers, not
        // the puck or the ice, not its own body, not a pair that is ignored, not a
        // layer the stick layer does not collide with (unless the collider asks for
        // sticks itself, as leg pads do), not another stick that is switched off.

        private const int StickBit = 1 << StickOnBodyCollisions.STICK_LAYER;

        // Deeper than this counts as inside. Resting against something does not.
        private const float InsideDepth = 0.005f;

        // The longest collisions are held back for this, in seconds. A stick its player
        // keeps inside something comes back on after it, and so does every stick should
        // the test ever be wrong about what it sees.
        internal const float MaxInsideWait = 1.5f;

        private static readonly Collider[] _around = new Collider[32];
        private static readonly List<Collider> _own = new List<Collider>(16);
        private static bool _loggedInsideError;

        /// <summary>
        /// Whether a part of the stick is inside something it would collide with were
        /// it switched on now. <paramref name="shaftOnly"/> leaves the blade out, for
        /// the shaft rule, whose blade never went off.
        /// </summary>
        internal static bool StillInside(Stick stick, bool shaftOnly)
        {
            try
            {
                if (_puckLayer == -2)
                {
                    _puckLayer = LayerMask.NameToLayer("Puck");
                    _iceLayer = LayerMask.NameToLayer("Ice");
                }

                Rigidbody stickBody = stick.Rigidbody;
                stick.GetComponentsInChildren(false, _own);

                for (int i = 0; i < _own.Count; i++)
                {
                    Collider own = _own[i];
                    if (own == null || !own.enabled || own.isTrigger) continue;
                    if (shaftOnly && IsBlade(stick, own)) continue;

                    // The penetration test wants one side convex; a stick's shapes are.
                    if (own is MeshCollider mesh && (mesh.sharedMesh == null || !mesh.convex)) continue;

                    Bounds bounds = own.bounds;
                    int found = Physics.OverlapBoxNonAlloc(bounds.center, bounds.extents, _around, Quaternion.identity,
                                                           ~0, QueryTriggerInteraction.Ignore);
                    Transform ownTransform = own.transform;

                    for (int k = 0; k < found; k++)
                    {
                        Collider other = _around[k];
                        _around[k] = null;
                        if (other == null) continue;

                        Rigidbody otherBody = other.attachedRigidbody;
                        if (otherBody != null)
                        {
                            // This stick itself, or something switched off for sticks
                            // (another stick that has been let go).
                            if (otherBody == stickBody) continue;
                            if ((otherBody.excludeLayers.value & StickBit) != 0) continue;
                        }

                        int layer = other.gameObject.layer;
                        if (layer == _puckLayer || layer == _iceLayer) continue;
                        if ((other.excludeLayers.value & StickBit) != 0) continue;
                        if (Physics.GetIgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, layer)
                            && (other.includeLayers.value & StickBit) == 0) continue;
                        if (Physics.GetIgnoreCollision(own, other)) continue;
                        if (StickAntiSlingshot.IsOwnBody(stick, other)) continue;

                        Transform otherTransform = other.transform;
                        if (Physics.ComputePenetration(own, ownTransform.position, ownTransform.rotation,
                                                       other, otherTransform.position, otherTransform.rotation,
                                                       out _, out float depth)
                            && depth > InsideDepth)
                        {
                            for (int rest = k + 1; rest < found; rest++) _around[rest] = null;
                            _own.Clear();
                            return true;
                        }
                    }
                }

                _own.Clear();
                return false;
            }
            catch (Exception e)
            {
                // Not knowing counts as clear: a stick must never stay off over this.
                _own.Clear();
                if (!_loggedInsideError)
                {
                    _loggedInsideError = true;
                    PluginCore.LogError($"[StickUnstuck] Testing whether a stick is still inside something failed (reported once).\n{e}");
                }
                return false;
            }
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
