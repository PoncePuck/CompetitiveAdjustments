// File: CompetitiveSkating.Input.cs
// Client half of CompetitiveSkating: turns the left / right / carve keys into the
// game's own networked inputs, which is all the server half reads.
//
//   left / right  -> LateralLeftInput / LateralRightInput
//   carve         -> SlideInput plus BOTH lateral inputs, forward/back input zeroed.
//                    "Slide with both laterals held" is how the server tells a carve
//                    from an ordinary slide, so no extra message is needed. It is sent
//                    whenever the key is held; whether the body is on the ice is the
//                    server's call (see UpdateInputs_Patch).
//
// Nothing here is sent by this mod: the game already replicates these inputs.

using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using DashFallMod.Client;

namespace CompetitiveSkatingMod
{
    /// <summary>
    /// The three skating binds. They live with every other client keybind, in
    /// PonceKeybinds.Skater.json (lateralleftkey, lateralrightkey, carvekey), in the same
    /// chord format: "Q", "Shift+Q", "MB4", several entries meaning any of them.
    /// DashFallClientRunner hands them over whenever that file is loaded or saved.
    /// </summary>
    public static class SkatingBinds
    {
        private static readonly List<KeyChord> _left = Parse(new[] { "Q" });
        private static readonly List<KeyChord> _right = Parse(new[] { "E" });
        private static readonly List<KeyChord> _carve = Parse(new[] { "C" });

        /// <summary>Replace the binds. A null or empty list leaves that action unbound.</summary>
        public static void Set(IList<string> left, IList<string> right, IList<string> carve)
        {
            Replace(_left, left);
            Replace(_right, right);
            Replace(_carve, carve);
        }

        internal static bool LeftHeld => Held(_left);
        internal static bool RightHeld => Held(_right);
        internal static bool CarveHeld => Held(_carve);

        private static bool Held(List<KeyChord> chords)
        {
            for (int i = 0; i < chords.Count; i++)
                if (DashFallClientRunner.SkaterChordActive(chords[i])) return true;
            return false;
        }

        private static void Replace(List<KeyChord> into, IList<string> specs)
        {
            into.Clear();
            into.AddRange(Parse(specs));
        }

        private static List<KeyChord> Parse(IList<string> specs)
        {
            var chords = new List<KeyChord>();
            if (specs == null) return chords;
            for (int i = 0; i < specs.Count; i++)
                if (DashFallParsing.TryParseChord(specs[i], out KeyChord chord)) chords.Add(chord);
            return chords;
        }
    }

    [HarmonyPatch(typeof(PlayerInput), "UpdateInputs")]
    public static class UpdateInputs_Patch
    {
        // The game never writes the lateral inputs itself outside ResetInputs, so a value
        // this patch left set would stay set. Remembering that we wrote one lets the
        // patch clear it the moment skating stops applying (server turned it off, joined
        // another server, switched to goalie) instead of leaving a key "held" forever.
        private static bool _wroteLateral;

        [HarmonyPostfix]
        public static void Postfix(PlayerInput __instance)
        {
            if (!__instance.IsOwner) return;

            var player = __instance.Player;
            bool applies = Skating.ClientActive && player != null && player.Role != PlayerRole.Goalie;
            if (!applies)
            {
                if (_wroteLateral)
                {
                    __instance.LateralLeftInput.ClientValue = false;
                    __instance.LateralRightInput.ClientValue = false;
                    _wroteLateral = false;
                }
                return;
            }

            // Same rule the game applies to its own key inputs (PlayerInput.UpdateInputs): a
            // menu or chat that has the input blocks them.
            if (GlobalStateManager.UIState.IsGameInputBlocked) return;

            bool left = SkatingBinds.LeftHeld;
            bool right = SkatingBinds.RightHeld;
            bool carve = SkatingBinds.CarveHeld;

            // No ground test here: the server makes it (FixedUpdate_Patch.Prefix), and only
            // the server can. PlayerBody.IsGrounded is a raycast onto the ice from wherever
            // the body is drawn, and a MaxPractice practice sheet is drawn on clients without
            // any colliders (its physics copy exists on the server only). So on a sheet that
            // test is false on every client for as long as the player skates there, and
            // gating on it meant the carve was never sent. Held in the air, the chord is
            // simply ignored by the server until the body lands with the key still down.
            if (carve)
            {
                __instance.SlideInput.ClientValue = true;
                __instance.LateralLeftInput.ClientValue = true;
                __instance.LateralRightInput.ClientValue = true;
                __instance.MoveInput.ClientValue = new Vector2(__instance.MoveInput.ClientValue.x, 0f);
            }
            else if (__instance.SlideInput.ClientValue)
            {
                // An ordinary slide. Both laterals together would read as a carve.
                __instance.LateralLeftInput.ClientValue = false;
                __instance.LateralRightInput.ClientValue = false;
            }
            else
            {
                __instance.LateralLeftInput.ClientValue = left;
                __instance.LateralRightInput.ClientValue = right;
            }
            _wroteLateral = true;
        }
    }
}
