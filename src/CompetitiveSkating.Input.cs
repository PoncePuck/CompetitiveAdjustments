// File: CompetitiveSkating.Input.cs
// Client half of CompetitiveSkating: turns the left / right / carve keys into the
// game's own networked inputs, which is all the server half reads.
//
//   left / right  -> LateralLeftInput / LateralRightInput
//   carve         -> SlideInput plus BOTH lateral inputs, forward/back input zeroed.
//                    "Slide with both laterals held" is how the server tells a carve
//                    from an ordinary slide, so no extra message is needed.
//
// Nothing here is sent by this mod: the game already replicates these inputs.

using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace CompetitiveSkatingMod
{
    /// <summary>
    /// The three skating binds, as Input System control paths. Several controls joined
    /// with " + " make a chord that needs all of them held.
    ///
    /// These are fixed defaults for now. Whatever ends up owning key configuration only
    /// has to call <see cref="Set"/>; nothing else in the section knows where a bind
    /// came from.
    /// </summary>
    public static class SkatingBinds
    {
        public const string DefaultLeft = "<Keyboard>/q";
        public const string DefaultRight = "<Keyboard>/e";
        public const string DefaultCarve = "<Keyboard>/c";

        public static string Left { get; private set; } = DefaultLeft;
        public static string Right { get; private set; } = DefaultRight;
        public static string Carve { get; private set; } = DefaultCarve;

        private static readonly List<ButtonControl> _left = new List<ButtonControl>();
        private static readonly List<ButtonControl> _right = new List<ButtonControl>();
        private static readonly List<ButtonControl> _carve = new List<ButtonControl>();
        private static bool _resolved;

        /// <summary>Replace the binds. A null or empty path leaves that action unbound.</summary>
        public static void Set(string left, string right, string carve)
        {
            Left = left ?? "";
            Right = right ?? "";
            Carve = carve ?? "";
            _resolved = false;
        }

        /// <summary>Forget the resolved controls; they are looked up again on next use.</summary>
        public static void Invalidate() => _resolved = false;

        internal static bool LeftHeld => Held(_left);
        internal static bool RightHeld => Held(_right);
        internal static bool CarveHeld => Held(_carve);

        private static bool Held(List<ButtonControl> controls)
        {
            if (!_resolved) Resolve();
            if (controls.Count == 0) return false;
            for (int i = 0; i < controls.Count; i++)
                if (controls[i] == null || !controls[i].isPressed) return false;
            return true;
        }

        private static void Resolve()
        {
            Parse(Left, _left);
            Parse(Right, _right);
            Parse(Carve, _carve);
            _resolved = true;
        }

        private static void Parse(string bind, List<ButtonControl> into)
        {
            into.Clear();
            if (string.IsNullOrEmpty(bind)) return;

            foreach (string part in bind.Split(new[] { " + " }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                if (InputSystem.FindControl(part.Trim()) is ButtonControl control)
                    into.Add(control);
            }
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

            // Same rule the game applies to its own inputs: a menu or chat that needs
            // the mouse freezes them where they were.
            if (GlobalStateManager.UIState.IsMouseRequired) return;

            bool left = SkatingBinds.LeftHeld;
            bool right = SkatingBinds.RightHeld;
            bool carve = SkatingBinds.CarveHeld;
            bool grounded = player.PlayerBody != null && player.PlayerBody.IsGrounded;

            if (carve && grounded)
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
