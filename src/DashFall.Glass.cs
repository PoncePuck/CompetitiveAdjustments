// DashFall.Glass.cs - what the game's own windows are made of, for this mod's windows.
//
// The F4 panel, its key capture window and the version popup are glass, as the game's windows
// are: whatever is behind them blurred, under a dark see-through tint, with square corners and a
// soft shadow. Nothing in here draws that itself. GameGlass puts the game's own classes on an
// element and hangs the layers they style inside it, so the game's stylesheet does the drawing,
// and an update that restyles the game's windows restyles these with them. WindowFade and
// WindowDimView borrow the fade and the darkened rink behind a window in the same way.
//
// The mod can do without each of them. If an update takes one away, the windows are a flat dark
// tint, or open at once, or bring their own dark backdrop, and work as before.
//
// The colours, sizes and widgets are in DashFallTheme.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace DashFallMod.Client
{
    /// <summary>The game's glass, for an element of our own.</summary>
    internal static class GameGlass
    {
        /// <summary>The tint with no blur behind it: heavier than the game's, so text stays readable.</summary>
        private static readonly Color PlainTint = new Color32(40, 40, 40, 235);

        /// <summary>
        /// Turn <paramref name="element"/> into a pane of the game's glass: its classes, and the two
        /// layers they style (UI.Panel and UI.Window in the game build theirs the same way).
        /// </summary>
        public static void Make(UITK.VisualElement element)
        {
            element.AddToClassList("panel");
            element.AddToClassList("backdropBlur");

            UITK.VisualElement blur = MakeLayer("Blur");
            UITK.VisualElement tint = MakeLayer("Backdrop");
            tint.RegisterCallback<UITK.GeometryChangedEvent>(_ =>
            {
                // The stylesheet has had its say by now. No colour from it means the classes are gone.
                if (tint.resolvedStyle.backgroundColor.a <= 0f && tint.style.backgroundColor.keyword == UITK.StyleKeyword.Null)
                    tint.style.backgroundColor = PlainTint;
            });

            // As the game does: the layers are only there while there is something to cover. A blur
            // over an element with no area costs a pass and draws nothing.
            element.RegisterCallback<UITK.GeometryChangedEvent>(e =>
            {
                if (e.target != element) return;
                if (e.newRect.width > 0f && e.newRect.height > 0f)
                {
                    if (blur.hierarchy.parent != element) element.hierarchy.Insert(0, blur);
                    if (tint.hierarchy.parent != element) element.hierarchy.Insert(1, tint);
                }
                else
                {
                    blur.RemoveFromHierarchy();
                    tint.RemoveFromHierarchy();
                }
            });
        }

        private static UITK.VisualElement MakeLayer(string name)
        {
            var layer = new UITK.VisualElement { name = name, pickingMode = UITK.PickingMode.Ignore };
            DashFallTheme.Cover(layer);
            return layer;
        }
    }

    /// <summary>
    /// How something clickable looks: its own fill at rest, white with black text under the
    /// pointer, the accent while it is chosen (the open tab, a switch that is on, the bind being
    /// set), and a blink of the accent when a click has done something.
    ///
    /// The game's stylesheet does this for its own buttons. A colour set on an element, as every
    /// fill in this mod is, beats the stylesheet's, so it has to be done here.
    /// </summary>
    internal sealed class ButtonFace
    {
        private const int BlinkMs = 170;

        private static readonly ConditionalWeakTable<UITK.VisualElement, ButtonFace> Faces =
            new ConditionalWeakTable<UITK.VisualElement, ButtonFace>();

        private sealed class Ink
        {
            public UITK.Label Label;
            public Color Rest, Dark;
        }

        private readonly UITK.VisualElement _element;
        private readonly List<Ink> _inks = new List<Ink>();
        private Color _rest = DashFallTheme.Film, _fill = DashFallTheme.AccentDim;
        private Color? _litFill;
        private bool _chosen, _under, _blinking, _blinks;

        /// <summary>Told with every repaint whether the ink is black, for a drawing that has to follow the text.</summary>
        public Action<bool> Painted;

        private ButtonFace(UITK.VisualElement element)
        {
            _element = element;
            element.RegisterCallback<UITK.PointerEnterEvent>(_ => { _under = true; Paint(); });
            element.RegisterCallback<UITK.PointerLeaveEvent>(_ => { _under = false; Paint(); });
            Paint();
        }

        /// <summary>The face of <paramref name="element"/>. The first call gives it one.</summary>
        public static ButtonFace Of(UITK.VisualElement element) => Faces.GetValue(element, e => new ButtonFace(e));

        /// <summary>The fill when nothing is going on.</summary>
        public Color Rest { set { _rest = value; Paint(); } }

        /// <summary>It stays lit in <see cref="Fill"/>, under the pointer too.</summary>
        public bool Chosen { set { _chosen = value; Paint(); } }

        /// <summary>The fill while chosen: the accent, unless this is set.</summary>
        public Color Fill { set { _fill = value; Paint(); } }

        /// <summary>The fill while chosen and under the pointer, for a button that a second click switches off.</summary>
        public Color LitFill { set { _litFill = value; Paint(); } }

        /// <summary>
        /// A label on it, with its colour at rest and on white. The button's own text needs none of
        /// this. Calling it again for the same label changes the colours.
        /// </summary>
        public void SetInk(UITK.Label label, Color rest, Color dark)
        {
            _inks.RemoveAll(ink => ink.Label == label);
            _inks.Add(new Ink { Label = label, Rest = rest, Dark = dark });
            Paint();
        }

        /// <summary>Blink from now on when it is clicked.</summary>
        public void BlinkOnClick()
        {
            if (_blinks || !(_element is UITK.Button button)) return;
            _blinks = true;
            button.clicked += () =>
            {
                _blinking = true;
                Paint();
                _element.schedule.Execute(() => { _blinking = false; Paint(); }).ExecuteLater(BlinkMs);
            };
        }

        /// <summary>It was put away with the pointer still on it, and no event says so.</summary>
        public static void Reset(UITK.VisualElement element)
        {
            if (!Faces.TryGetValue(element, out ButtonFace face)) return;
            face._under = false;
            face._blinking = false;
            face.Paint();
        }

        private void Paint()
        {
            bool under = _under && _element.enabledInHierarchy;
            bool dark = under && !_chosen && !_blinking;

            Color fill = _rest;
            if (_blinking) fill = DashFallTheme.AccentDim;
            else if (_chosen) fill = under && _litFill.HasValue ? _litFill.Value : _fill;
            else if (under) fill = DashFallTheme.Lit;

            _element.style.backgroundColor = fill;
            _element.style.color = dark ? DashFallTheme.InkOnLit : DashFallTheme.TextPrimary;
            foreach (Ink ink in _inks) ink.Label.style.color = dark ? ink.Dark : ink.Rest;
            Painted?.Invoke(dark);
        }
    }

    /// <summary>The game's own window fade, for one of ours.</summary>
    internal sealed class WindowFade
    {
        private static bool _missing;

        private readonly UITK.VisualElement _window;

        // Kept as an object, and only touched in methods of their own, so that an update which
        // drops the class costs the fade and not the window.
        private object _player;

        public WindowFade(UITK.VisualElement window) => _window = window;

        public void Show(bool shown)
        {
            if (!_missing)
            {
                try
                {
                    if (shown) FadeIn();
                    else FadeOut();
                    return;
                }
                catch (Exception e)
                {
                    _missing = true;
                    Debug.Log("[COMPADJUST] The panel opens and closes without its fade: " + e.Message);
                }
            }
            _window.style.opacity = 1f;
            _window.style.display = shown ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FadeIn()
        {
            if (!(_player is UITransitionPlayer)) _player = new UITransitionPlayer(_window);
            ((UITransitionPlayer)_player).Show(FadeTransition.Window);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FadeOut()
        {
            if (!(_player is UITransitionPlayer)) _player = new UITransitionPlayer(_window);
            ((UITransitionPlayer)_player).Hide(FadeTransition.Window);
        }
    }

    /// <summary>
    /// Has the game darken the rink behind this mod's windows, as it does behind its own.
    ///
    /// UIManager does that whenever a view it knows is visible and dims the scene. So this is one: it
    /// draws nothing and is visible for as long as one of the mod's windows is up. Of the input it
    /// only claims Esc; UiInputHold holds the rest while a window is up.
    /// </summary>
    internal sealed class WindowDimView : UIView
    {
        private UITK.VisualElement _host;

        public override void Awake()
        {
            base.Awake();
            UIManager.RegisterView(this);
        }

        public override void OnDestroy()
        {
            DashFallClientRunner.GameDimsRink = false;
            UIManager.UnregisterView(this);   // takes the host element out with it
            _host = null;
            base.OnDestroy();
        }

        protected override bool ShouldBeVisible => DashFallClientRunner.IsWindowUpStatic;

        public override bool DimsScene => DashFallClientRunner.IsWindowUpStatic;

        /// <summary>
        /// Esc belongs to the panel while it is up: it closes the panel or the window over it, which see
        /// the same press later in the frame. Unclaimed, it would open the game's pause menu as well.
        /// </summary>
        protected override bool HandleCancel() => DashFallClientRunner.IsWindowUpStatic;

        /// <summary>
        /// Called on attach, and again whenever the game reloads its UI. A view has to have an
        /// element, so it gets an empty one.
        /// </summary>
        protected override UITK.VisualElement ResolveView(UITK.VisualElement root)
        {
            _host?.RemoveFromHierarchy();
            _host = new UITK.VisualElement { name = "DashFall_DimView", pickingMode = UITK.PickingMode.Ignore };
            _host.style.position = UITK.Position.Absolute;
            _host.style.width = 0;
            _host.style.height = 0;
            root.Add(_host);
            DashFallClientRunner.GameDimsRink = true;
            return _host;
        }
    }
}
