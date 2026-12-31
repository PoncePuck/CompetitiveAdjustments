// DashFall.Theme.cs - how this mod's own UI looks: like the game's, with orange for what is on.
//
// The F4 panel, its key capture window and the version popup are laid out and painted like the
// game's own windows: glass (DashFall.Glass.cs), square corners, the game's font, text sizes and
// keycaps, and buttons that go white with black text under the pointer. The F3 menu of MaxPractice
// and the F1 panel of PonceArenaTweaks are built to the same numbers. What differs between the
// three is one colour, and it is how a player tells whose panel is open: the title, and whatever is
// open, on or bound. MaxPractice's is red, ArenaTweaks' is blue, and this mod's is ORANGE. It comes
// in two tones, Accent to write and draw with and AccentDim to put white text on, and there is no
// second accent.
//
// Three things to know before building anything with this:
//
//   The panel hangs under the game's own UI root, so the game's stylesheet reaches it. The font,
//   the white text and the button sounds come from there. Nothing in this mod sets a font.
//
//   A colour set in code beats the stylesheet's, its hover rule included. That is what ButtonFace
//   is for: every button recipe below gives the button one, and a button's colours are changed
//   through it (SetChosen, SetArmedLook) and never on the style directly.
//
//   A real DropdownField opens its list in a hierarchy of its own, which styling the field does
//   not reach. MakePicker builds the whole control from plain elements instead.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace DashFallMod.Client
{
    /// <summary>
    /// Colours, sizes and widget factories for the CompetitiveAdjustments client UI. Static, so any
    /// partial of DashFallClientRunner can build with it.
    /// </summary>
    public static class DashFallTheme
    {
        // ========== COLOURS ==========
        //
        // Color, not Color32: only Color turns into a StyleColor by itself.

        /// <summary>A step into the glass: a window's header, a section.</summary>
        public static readonly Color Shade = new Color(0f, 0f, 0f, 0.2f);

        /// <summary>Two steps in: a text field, a slider's track, a button on a row, a drawing.</summary>
        public static readonly Color Well = new Color(0f, 0f, 0f, 0.4f);

        /// <summary>
        /// A step out of the glass: a row, a tab, a button that is not on a row. The game paints
        /// these rgb(64, 64, 64); this lands on that colour while letting the blur show through.
        /// </summary>
        public static readonly Color Film = new Color(1f, 1f, 1f, 0.09f);

        /// <summary>A row with the pointer on it: enough to follow it across to its controls.</summary>
        public static readonly Color FilmLifted = new Color(1f, 1f, 1f, 0.14f);

        /// <summary>A row that cannot be used.</summary>
        public static readonly Color FilmSunk = new Color(1f, 1f, 1f, 0.04f);

        /// <summary>A button under the pointer, and the text on it.</summary>
        public static readonly Color Lit = Color.white, InkOnLit = Color.black;

        public static readonly Color TextPrimary = Color.white;
        public static readonly Color TextMuted = new Color(1f, 1f, 1f, 0.6f);

        /// <summary>Lines in a drawing that are only there for reference. Too faint for text.</summary>
        public static readonly Color TextDim = new Color(1f, 1f, 1f, 0.4f);

        /// <summary>
        /// THE accent, to write and draw with: a window's title, a curve in a schematic. A row is
        /// never written in it, because glass over the ice is a mid grey and a colour on that is
        /// hard to read at a row's size.
        /// </summary>
        public static readonly Color Accent = new Color32(224, 122, 63, 255);

        /// <summary>The accent a little darker, so that white text can be read on it: every fill.</summary>
        public static readonly Color AccentDim = new Color32(196, 96, 40, 255);

        /// <summary>Accent glass: the filled part of a slider.</summary>
        public static readonly Color AccentFilm = new Color32(196, 96, 40, 153);

        /// <summary>Red to write and draw with, at a title's size.</summary>
        public static readonly Color Danger = new Color32(255, 72, 72, 255);

        /// <summary>The same at a row's size, where the full red is too dark for the glass.</summary>
        public static readonly Color DangerFaded = new Color32(255, 148, 148, 255);

        /// <summary>Red to put white text on: a button that wipes something with its next click.</summary>
        public static readonly Color DangerArmed = new Color32(200, 48, 48, 255);

        /// <summary>Behind the panel while the game is not darkening the rink for it (WindowDimView).</summary>
        public static readonly Color Backdrop = new Color(0f, 0f, 0f, 0.6f);

        /// <summary>Behind a window that lies over another one: glass on glass cannot be told apart without it.</summary>
        public static readonly Color ModalBackdrop = new Color(0f, 0f, 0f, 0.5f);

        // ========== SIZES ==========

        /// <summary>The game's window spacing: 16 inside an edge, 8 between things.</summary>
        public const float PAD = 16f, GAP = 8f;

        /// <summary>The game's text sizes.</summary>
        public const float TEXT_TINY = 12f, TEXT_SMALL = 16f, TEXT_BODY = 24f, TEXT_HEADING = 32f;

        /// <summary>A tab or a footer button.</summary>
        public const float BTN_H = 48f;

        /// <summary>A button, field or slider on a row, and the usual width of such a button.</summary>
        public const float ROW_BTN_H = 32f, ROW_BTN_W = 80f;

        /// <summary>What a slider is dragged by. As in the game it is as high as the slider.</summary>
        public const float SLIDER_THUMB = 16f;

        /// <summary>How much of something that is switched off shows.</summary>
        public const float OFF_OPACITY = 0.5f;

        // ========== WINDOWS ==========

        /// <summary>
        /// Covers the screen behind a window and takes the clicks beside it. Add it to the UI root
        /// before the window. Starts hidden.
        /// </summary>
        public static UITK.VisualElement MakeBackdrop(string name = "DashFall_Backdrop")
        {
            var backdrop = new UITK.VisualElement { name = name };
            Cover(backdrop);
            backdrop.style.display = UITK.DisplayStyle.None;
            return backdrop;
        }

        /// <summary>
        /// The panel: glass in the middle of the screen, as wide as MaxPractice's and ArenaTweaks'.
        /// It has no padding of its own; the header and footer strips reach its edges. Starts hidden.
        /// </summary>
        public static UITK.VisualElement MakePanelRoot(string name = "DashFall_Panel")
        {
            var panel = new UITK.VisualElement { name = name };
            GameGlass.Make(panel);
            var s = panel.style;
            s.position = UITK.Position.Absolute;
            s.left = UITK.Length.Percent(50f);
            s.top = UITK.Length.Percent(50f);
            s.translate = new UITK.Translate(UITK.Length.Percent(-50f), UITK.Length.Percent(-50f));
            s.width = Mathf.Clamp(Mathf.RoundToInt(Screen.width * 0.58f), 720, 1040);
            s.height = UITK.Length.Percent(78f);
            s.flexDirection = UITK.FlexDirection.Column;
            s.display = UITK.DisplayStyle.None;
            panel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());
            return panel;
        }

        /// <summary>
        /// What a small window hangs in: it covers the screen and centres its one child, so nothing
        /// behind it can be clicked while it is up. Starts hidden.
        /// </summary>
        public static UITK.VisualElement MakeOverlay(string name)
        {
            UITK.VisualElement overlay = MakeBackdrop(name);
            overlay.style.alignItems = UITK.Align.Center;
            overlay.style.justifyContent = UITK.Justify.Center;
            overlay.style.backgroundColor = ModalBackdrop;
            overlay.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());
            return overlay;
        }

        /// <summary>A small glass window, for an overlay.</summary>
        public static UITK.VisualElement MakeWindow()
        {
            var window = new UITK.VisualElement();
            GameGlass.Make(window);
            window.style.width = 640;
            window.style.maxWidth = UITK.Length.Percent(92f);
            return window;
        }

        /// <summary>
        /// A window's top, a step into the glass: the title, a line under it, and room on the right
        /// for something that belongs to the whole window, such as the search box. The title is in
        /// the accent unless <paramref name="ink"/> says otherwise.
        /// </summary>
        public static UITK.VisualElement MakeHeader(string title, string subtitle,
            UITK.VisualElement aside = null, Color? ink = null)
        {
            var header = new UITK.VisualElement();
            header.style.flexDirection = UITK.FlexDirection.Row;
            header.style.alignItems = UITK.Align.FlexEnd;
            header.style.flexShrink = 0f;
            header.style.backgroundColor = Shade;
            SetPadding(header, PAD, PAD);

            var titles = new UITK.VisualElement();
            TakeShare(titles, 1f);
            UITK.Label name = MakeLabel((title ?? "").ToUpperInvariant(), TEXT_HEADING, ink ?? Accent);
            name.style.whiteSpace = UITK.WhiteSpace.Normal;
            titles.Add(name);
            if (!string.IsNullOrEmpty(subtitle)) titles.Add(MakeLabel(subtitle, TEXT_SMALL, TextMuted));
            header.Add(titles);

            if (aside != null)
            {
                aside.style.flexShrink = 0f;
                header.Add(aside);
            }
            return header;
        }

        /// <summary>The line under the panel's title, the same words as in the sibling panels.</summary>
        public static string SubtitleText(string toggleKey) => toggleKey + " to toggle  ·  Esc to close";

        // ========== TABS ==========

        public static UITK.VisualElement MakeTabStrip()
        {
            var strip = new UITK.VisualElement();
            strip.style.flexDirection = UITK.FlexDirection.Row;
            strip.style.flexShrink = 0f;
            strip.style.marginLeft = strip.style.marginRight = strip.style.marginTop = PAD;
            return strip;
        }

        /// <summary>
        /// A tab, as wide as its neighbours. Open or not is SetChosen. The last one in a strip needs
        /// its marginRight zeroed, or the strip ends short of the right edge.
        /// </summary>
        public static UITK.Button MakeTab(string text, bool isActive, Action onClick)
        {
            var b = new UITK.Button { text = (text ?? "").ToUpperInvariant() };
            if (onClick != null) b.clicked += onClick;
            Flatten(b);
            TakeShare(b, 1f);
            b.style.height = BTN_H;
            b.style.marginRight = GAP;
            b.style.fontSize = TEXT_BODY;
            b.style.unityTextAlign = TextAnchor.MiddleCenter;
            b.focusable = false;
            SetChosen(b, isActive);
            return b;
        }

        // ========== SECTIONS ==========

        /// <summary>
        /// A titled box of rows, added to <paramref name="parent"/>. Its first child is always its
        /// header, which AddCaptions and AddToHeader put more on.
        /// </summary>
        public static UITK.VisualElement AddSection(UITK.VisualElement parent, string title, string subtitle = null)
        {
            var box = new UITK.VisualElement();
            box.style.marginBottom = PAD;
            box.style.backgroundColor = Shade;
            SetPadding(box, PAD, 12f);
            box.style.paddingBottom = GAP;   // the last thing in it leaves a gap of its own

            var header = new UITK.VisualElement();
            header.style.flexDirection = UITK.FlexDirection.Row;
            header.style.alignItems = UITK.Align.FlexEnd;
            header.style.marginBottom = GAP;
            box.Add(header);

            var words = new UITK.VisualElement();
            TakeShare(words, 1f);
            words.Add(MakeLabel((title ?? "").ToUpperInvariant(), TEXT_BODY, TextPrimary));
            if (!string.IsNullOrEmpty(subtitle)) words.Add(MakeText(subtitle, TextMuted));
            header.Add(words);

            parent?.Add(box);
            return box;
        }

        /// <summary>Put something at the end of a section's title: a state, a button.</summary>
        public static void AddToHeader(UITK.VisualElement section, UITK.VisualElement thing)
        {
            section[0].style.alignItems = UITK.Align.Center;
            section[0].Add(thing);
        }

        /// <summary>
        /// Turn a section's title into the head of a table: the title over the words of its rows, and
        /// captions over what follows them. Inset like a row, so that the columns line up. The title
        /// itself stays at the section's edge, where the other sections have theirs.
        /// </summary>
        public static void AddCaptions(UITK.VisualElement section, float titleShare, params UITK.VisualElement[] captions)
        {
            UITK.VisualElement header = section[0], words = header[0];
            header.style.paddingLeft = PAD;
            header.style.paddingRight = GAP;
            TakeShare(words, titleShare);
            foreach (UITK.VisualElement line in words.Children()) line.style.marginLeft = -PAD;
            foreach (UITK.VisualElement caption in captions) header.Add(caption);
        }

        /// <summary>A caption for AddCaptions. The caller gives it the width of its column.</summary>
        public static UITK.Label MakeCaption(string text) => MakeLabel(text, TEXT_SMALL, TextMuted);

        /// <summary>An empty stretch of a fixed width, where a row or a head has nothing in a column.</summary>
        public static UITK.VisualElement MakeGap(float width)
        {
            var gap = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            gap.style.width = width;
            gap.style.flexShrink = 0f;
            return gap;
        }

        // ========== ROWS ==========

        /// <summary>
        /// One setting. It has no fixed height, so it grows with a wrapped description. Pass false
        /// for one that cannot be used: a row that lights up under the pointer invites a click.
        /// </summary>
        public static UITK.VisualElement MakeRow(bool enabled = true)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.minHeight = 48;
            row.style.marginBottom = GAP;
            row.style.backgroundColor = enabled ? Film : FilmSunk;
            SetPadding(row, PAD, GAP);
            row.style.paddingRight = GAP;
            if (enabled)
            {
                row.RegisterCallback<UITK.PointerEnterEvent>(_ => row.style.backgroundColor = FilmLifted);
                row.RegisterCallback<UITK.PointerLeaveEvent>(_ => row.style.backgroundColor = Film);
            }
            return row;
        }

        /// <summary>
        /// The words that open a row: its name, and a line on what it does or, on one that cannot be
        /// used, why not. Takes the width that is left.
        /// </summary>
        public static UITK.VisualElement MakeRowText(string title, string description, bool enabled = true)
        {
            var words = new UITK.VisualElement();
            TakeShare(words, 1f);
            words.style.marginRight = GAP;
            UITK.Label name = MakeLabel((title ?? "").ToUpperInvariant(), TEXT_SMALL, enabled ? TextPrimary : TextMuted);
            name.style.whiteSpace = UITK.WhiteSpace.Normal;
            words.Add(name);
            if (!string.IsNullOrEmpty(description))
                words.Add(MakeText(description, enabled ? TextMuted : DangerFaded));
            return words;
        }

        /// <summary>Text of a row's size that goes on to a second line when it has to.</summary>
        public static UITK.Label MakeText(string text, Color color)
        {
            UITK.Label l = MakeLabel(text, TEXT_SMALL, color);
            l.style.whiteSpace = UITK.WhiteSpace.Normal;
            return l;
        }

        /// <summary>
        /// Lines about a whole tab or section: what it is for, or why there is nothing in it. Muted
        /// for an ordinary one, DangerFaded for a warning.
        /// </summary>
        public static UITK.Label MakeNote(string text, Color color)
        {
            UITK.Label l = MakeText(text, color);
            l.style.marginBottom = 12;
            return l;
        }

        /// <summary>A label with nothing round it, on one line.</summary>
        public static UITK.Label MakeLabel(string text, float fontSize, Color color)
        {
            var l = new UITK.Label(text ?? "") { pickingMode = UITK.PickingMode.Ignore };
            SetPadding(l, 0f, 0f);
            SetMargin(l, 0f);
            l.style.fontSize = fontSize;
            l.style.color = color;
            return l;
        }

        /// <summary>A word on a small block that says how something is: the accent for on.</summary>
        public static UITK.Label MakeStatePill(string text, bool on)
        {
            UITK.Label l = MakeLabel(text, TEXT_SMALL, on ? TextPrimary : TextMuted);
            l.style.minWidth = 48;
            l.style.flexShrink = 0f;
            l.style.unityTextAlign = TextAnchor.MiddleCenter;
            l.style.backgroundColor = on ? AccentDim : new Color(1f, 1f, 1f, 0.12f);
            SetPadding(l, GAP, 1f);
            return l;
        }

        // ========== BUTTONS ==========

        public enum ButtonVariant
        {
            /// <summary>Any button but the one below.</summary>
            Secondary,
            /// <summary>The one a surface is there for, filled with the accent.</summary>
            Primary
        }

        /// <summary>A button in a window's footer, as big as a tab.</summary>
        public static void StyleFooterButton(UITK.Button b, ButtonVariant variant = ButtonVariant.Secondary)
        {
            if (b == null) return;
            StyleSmallButton(b, variant == ButtonVariant.Primary ? AccentDim : Film);
            b.style.height = BTN_H;
            b.style.minWidth = 128;
            b.style.paddingLeft = b.style.paddingRight = PAD;
            b.style.fontSize = TEXT_BODY;
        }

        /// <summary>
        /// A button in a tab but not on a row: SAVE &amp; APPLY above the sections, LOCK in a
        /// section's header. A row button's size, because one as big as a footer button would read
        /// as a second line of tabs, and lighter than the glass where one on a row is darker than
        /// the row, as the game has them.
        /// </summary>
        public static void StyleButton(UITK.Button b, ButtonVariant variant = ButtonVariant.Secondary) =>
            StyleSmallButton(b, variant == ButtonVariant.Primary ? AccentDim : Film);

        /// <summary>A button on a row, all of one width so that the rows' columns line up.</summary>
        public static void StyleRowButton(UITK.Button b, float width = ROW_BTN_W)
        {
            if (b == null) return;
            StyleSmallButton(b, Well);
            b.style.width = width;
            b.style.minWidth = 0f;
            b.style.paddingLeft = b.style.paddingRight = 0f;
        }

        private static void StyleSmallButton(UITK.Button b, Color rest)
        {
            if (b == null) return;
            b.text = (b.text ?? "").ToUpperInvariant();
            Flatten(b);
            b.style.height = ROW_BTN_H;
            b.style.minWidth = ROW_BTN_W;
            b.style.flexShrink = 0f;
            b.style.marginLeft = GAP;
            b.style.paddingLeft = b.style.paddingRight = 12f;
            b.style.fontSize = TEXT_SMALL;
            b.style.unityTextAlign = TextAnchor.MiddleCenter;
            b.focusable = false;
            ButtonFace.Of(b).Rest = rest;
        }

        /// <summary>Paint a button as the chosen one: the open tab, the mode in use, the bind that is listening.</summary>
        public static void SetChosen(UITK.Button b, bool chosen)
        {
            if (b == null) return;
            ButtonFace face = ButtonFace.Of(b);
            face.Fill = AccentDim;
            face.Chosen = chosen;
        }

        /// <summary>
        /// Paint a two-click destructive button for its second click. The caller owns the text and
        /// disarms it.
        /// </summary>
        public static void SetArmedLook(UITK.Button b, bool armed)
        {
            if (b == null) return;
            ButtonFace face = ButtonFace.Of(b);
            face.Fill = DangerArmed;
            face.Chosen = armed;
        }

        /// <summary>Blink in the accent on a click, for a button whose effect cannot be seen in the panel.</summary>
        public static void AddButtonFlash(UITK.Button b)
        {
            if (b != null) ButtonFace.Of(b).BlinkOnClick();
        }

        /// <summary>
        /// Forget the pointer on every button in a window. For when it opens: the last click hid the
        /// window with the pointer still on the button.
        /// </summary>
        public static void ResetButtons(UITK.VisualElement window) =>
            window?.Query<UITK.Button>().ForEach(ButtonFace.Reset);

        /// <summary>Switch a control on, or off and dimmed.</summary>
        public static void SetOn(UITK.VisualElement e, bool on)
        {
            if (e == null) return;
            e.SetEnabled(on);
            e.style.opacity = on ? 1f : OFF_OPACITY;
        }

        // ========== KEYS ==========

        private static bool _cannotDrawKeys;

        /// <summary>
        /// One bind ("C", "Ctrl+C", "MB4"), drawn as the game draws keys and mouse buttons and filled
        /// with the accent. <paramref name="onRemove"/> puts a small button after it that takes this
        /// one off.
        /// </summary>
        public static UITK.VisualElement MakeKeys(string spec, Action onRemove = null)
        {
            UITK.VisualElement keys = null;
            if (!_cannotDrawKeys && DashFallParsing.TryParseChord(spec, out KeyChord chord))
            {
                try { keys = MakeKeycaps(chord); }
                catch (Exception e)
                {
                    _cannotDrawKeys = true;
                    Debug.Log("[COMPADJUST] The panel writes keys out instead of drawing them: " + e.Message);
                }
            }

            if (keys == null)
            {
                keys = MakeLabel((spec ?? "").ToUpperInvariant(), TEXT_SMALL, TextPrimary);
                keys.style.backgroundColor = AccentDim;
                SetPadding(keys, 6f, 0f);
            }

            var bind = new UITK.VisualElement();
            bind.style.flexDirection = UITK.FlexDirection.Row;
            bind.style.alignItems = UITK.Align.Center;
            bind.style.flexShrink = 0f;
            bind.style.marginRight = PAD;   // two binds apart: one bind's keys have a + between them
            bind.style.marginTop = bind.style.marginBottom = 2f;
            bind.Add(keys);

            if (onRemove != null)
            {
                var x = new UITK.Button(onRemove) { text = "×" };
                StyleRowButton(x, 22f);
                x.style.height = 22f;
                x.style.marginLeft = 4f;
                bind.Add(x);
            }
            return bind;
        }

        // In a method of its own, like the fade: an update that drops the game's element for this
        // costs the drawing and not the panel.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static UITK.VisualElement MakeKeycaps(KeyChord chord)
        {
            var paths = new List<string>();
            if (chord.Ctrl) paths.Add("<Keyboard>/ctrl");
            if (chord.Shift) paths.Add("<Keyboard>/shift");
            if (chord.Alt) paths.Add("<Keyboard>/alt");
            foreach (KeyCode key in chord.Keys)
            {
                if (!DashFallParsing.TryGetInputPath(key, out string path)) return null;
                // The game engraves these with the bare digit, which is another key.
                if (key >= KeyCode.Keypad0 && key <= KeyCode.Keypad9) path = "NUM " + (key - KeyCode.Keypad0);
                paths.Add(path);
            }

            var keys = new global::UI.ControlText { Text = global::UI.ControlText.FormatControls(paths) };
            keys.style.fontSize = TEXT_SMALL;   // the + between two keys
            keys.style.alignItems = UITK.Align.Center;

            foreach (UITK.VisualElement part in keys.Children())
            {
                if (!(part is global::UI.ControlGlyph glyph)) continue;

                if (glyph.Glyph.Kind == InputGlyphKind.Mouse)
                {
                    // The game draws an outline of a mouse, which gets a key of its own to sit on.
                    glyph.style.backgroundColor = AccentDim;
                    glyph.style.borderTopLeftRadius = glyph.style.borderTopRightRadius = 4f;
                    glyph.style.borderBottomLeftRadius = glyph.style.borderBottomRightRadius = 4f;
                    glyph.style.paddingLeft = glyph.style.paddingRight = 4f;
                    continue;
                }

                UITK.VisualElement cap = glyph.Q("KeyCap");
                if (cap == null) continue;
                cap.style.backgroundColor = AccentDim;
                cap.style.borderTopColor = cap.style.borderBottomColor = cap.style.borderLeftColor = cap.style.borderRightColor = AccentDim;

                // The game leaves the space bar blank, which on its own could be anything.
                var word = cap.Q<UITK.Label>();
                if (word == null) continue;
                word.style.color = TextPrimary;
                if (string.IsNullOrEmpty(word.text)) word.text = "SPACE";
            }
            return keys;
        }

        // ========== TOGGLES AND SLIDERS ==========

        /// <summary>
        /// Turn a real Toggle into a row button that reads ON or OFF. It stays a Toggle, so its value
        /// and change events work as ever.
        /// </summary>
        public static void StyleToggle(UITK.Toggle t)
        {
            if (t == null) return;
            Flatten(t);
            t.style.width = ROW_BTN_W;
            t.style.height = ROW_BTN_H;
            t.style.marginLeft = GAP;
            t.style.flexShrink = 0f;
            t.focusable = false;

            t.text = t.value ? "ON" : "OFF";
            UITK.VisualElement box = t.Q(className: UITK.Toggle.inputUssClassName);
            if (box != null)
            {
                Flatten(box);
                box.style.width = ROW_BTN_W;
                box.style.height = ROW_BTN_H;
                box.style.alignItems = UITK.Align.Center;
                box.style.justifyContent = UITK.Justify.Center;
                box.style.backgroundColor = Color.clear;
            }
            UITK.VisualElement tick = t.Q(className: UITK.Toggle.checkmarkUssClassName);
            if (tick != null) tick.style.display = UITK.DisplayStyle.None;

            var word = t.Q<UITK.Label>(className: UITK.Toggle.textUssClassName);
            if (word != null)
            {
                SetPadding(word, 0f, 0f);
                SetMargin(word, 0f);
                word.style.fontSize = TEXT_SMALL;
                word.pickingMode = UITK.PickingMode.Ignore;
            }

            ButtonFace face = ButtonFace.Of(t);
            face.Rest = Well;
            face.LitFill = Accent;
            void Paint(bool on)
            {
                t.text = on ? "ON" : "OFF";
                if (word != null) face.SetInk(word, on ? TextPrimary : TextMuted, InkOnLit);
                face.Chosen = on;
            }
            Paint(t.value);
            t.RegisterValueChangedCallback(e => Paint(e.newValue));
        }

        /// <summary>
        /// A real Slider in the game's shape: a track and a block that is dragged along it, both as
        /// high as the slider, filled with the accent up to the block.
        /// </summary>
        public static void StyleSlider(UITK.Slider s)
        {
            if (s == null) return;
            Flatten(s);
            s.style.height = ROW_BTN_H;
            s.fill = true;

            UITK.VisualElement track = s.Q(className: UITK.Slider.trackerUssClassName);
            if (track != null) track.style.backgroundColor = Well;

            UITK.VisualElement block = s.Q(className: UITK.Slider.draggerUssClassName);
            if (block != null)
            {
                block.style.width = SLIDER_THUMB;
                LightUnderPointer(s, block);
            }

            // Unity makes the filled part when it first places the block, which is on one of these.
            void PaintFill(UITK.GeometryChangedEvent _)
            {
                UITK.VisualElement fill = s.Q(className: UITK.Slider.fillUssClassName);
                if (fill != null) fill.style.backgroundColor = AccentFilm;
            }
            s.Q(className: UITK.Slider.dragContainerUssClassName)?.RegisterCallback<UITK.GeometryChangedEvent>(PaintFill);
            block?.RegisterCallback<UITK.GeometryChangedEvent>(PaintFill);
        }

        /// <summary>
        /// A real MinMaxSlider to match: the span between its two blocks is filled. Where the span
        /// and the blocks are is the control's own business and is not touched here.
        /// </summary>
        public static void StyleMinMaxSlider(UITK.MinMaxSlider s)
        {
            if (s == null) return;
            Flatten(s);
            s.style.height = ROW_BTN_H;

            UITK.VisualElement input = s.Q(className: UITK.MinMaxSlider.inputUssClassName);
            if (input != null)
            {
                Flatten(input);
                input.style.height = ROW_BTN_H;
            }

            UITK.VisualElement track = s.Q(className: UITK.MinMaxSlider.trackerUssClassName);
            if (track != null)
            {
                Cover(track);
                track.style.backgroundColor = Well;
            }

            UITK.VisualElement span = s.Q(className: UITK.MinMaxSlider.draggerUssClassName);
            if (span != null)
            {
                span.style.top = 0f;
                span.style.height = UITK.Length.Percent(100f);
                span.style.backgroundColor = AccentFilm;
            }

            StyleRangeHandle(s, s.Q(className: UITK.MinMaxSlider.minThumbUssClassName));
            StyleRangeHandle(s, s.Q(className: UITK.MinMaxSlider.maxThumbUssClassName));
        }

        private static void StyleRangeHandle(UITK.VisualElement slider, UITK.VisualElement handle)
        {
            if (handle == null) return;
            handle.style.top = 0f;
            handle.style.width = SLIDER_THUMB;
            handle.style.height = UITK.Length.Percent(100f);
            LightUnderPointer(slider, handle);
        }

        private static void LightUnderPointer(UITK.VisualElement slider, UITK.VisualElement block)
        {
            block.style.backgroundColor = AccentDim;
            slider.RegisterCallback<UITK.PointerEnterEvent>(_ =>
            {
                if (slider.enabledInHierarchy) block.style.backgroundColor = Lit;
            });
            slider.RegisterCallback<UITK.PointerLeaveEvent>(_ => block.style.backgroundColor = AccentDim);
        }

        // ========== FIELDS ==========

        /// <summary>
        /// A text field that reads as one box. Its parts carry backgrounds, padding and borders of
        /// their own, so all three are flattened. The caller sets the width.
        /// </summary>
        public static void StyleTextField(UITK.TextField tf)
        {
            if (tf == null) return;
            Flatten(tf);
            tf.style.height = ROW_BTN_H;
            tf.style.backgroundColor = Well;
            tf.textSelection.cursorColor = TextPrimary;
            tf.textSelection.selectionColor = AccentDim;

            UITK.VisualElement input = tf.Q(className: UITK.TextField.inputUssClassName)
                                    ?? tf.Q(className: "unity-base-text-field__input");
            if (input != null)
            {
                Flatten(input);
                input.style.paddingLeft = input.style.paddingRight = GAP;
                input.style.backgroundColor = Color.clear;
                input.style.justifyContent = UITK.Justify.Center;
                input.style.overflow = UITK.Overflow.Hidden;
            }

            // The element that draws the typed text. Left alone it renders at the game's base size,
            // taller than the box.
            var text = tf.Q<UITK.TextElement>();
            if (text != null)
            {
                Flatten(text);
                text.style.color = TextPrimary;
                text.style.backgroundColor = Color.clear;
                text.style.fontSize = TEXT_SMALL;
                text.style.unityTextAlign = TextAnchor.MiddleLeft;
                text.style.whiteSpace = UITK.WhiteSpace.NoWrap;
                text.style.overflow = UITK.Overflow.Hidden;
                text.style.flexGrow = 1f;
            }
        }

        /// <summary>A field for one value on a row: a fixed width, and the text in the middle.</summary>
        public static void StyleValueField(UITK.TextField tf, float width, bool editable)
        {
            if (tf == null) return;
            StyleTextField(tf);
            tf.style.width = width;
            tf.style.flexShrink = 0f;
            tf.style.marginLeft = GAP;
            tf.isReadOnly = !editable;
            tf.selectAllOnFocus = true;

            var text = tf.Q<UITK.TextElement>();
            if (text != null) text.style.unityTextAlign = TextAnchor.MiddleCenter;
        }

        // ========== PICKERS ==========

        /// <summary>
        /// Every picker list that is open, as its own close delegate.
        ///
        /// A list lies under the UI root, over everything, so it does not go away with the row or the
        /// panel it belongs to. Without this registry one left open would keep a click catcher over
        /// the whole game.
        /// </summary>
        private static readonly List<Action> _openPickers = new List<Action>();

        /// <summary>The game's own list, and an option in it. Opaque, because it lies over other rows.</summary>
        private static readonly Color ListPlate = new Color32(45, 45, 45, 255), ListItem = new Color32(64, 64, 64, 255);

        /// <summary>
        /// Closes every open picker list. Call it from any path that hides or tears down something
        /// with pickers in it. Safe to call when nothing is open.
        /// </summary>
        public static void CloseAllPickers()
        {
            if (_openPickers.Count == 0) return;
            // A copy: each Close takes itself off the list as it runs.
            var pending = _openPickers.ToArray();
            for (int i = 0; i < pending.Length; i++)
            {
                try { pending[i](); } catch { }
            }
            _openPickers.Clear();
        }

        /// <summary>
        /// The arrow of a dropdown, drawn from two borders of a turned square rather than written: a
        /// font without the character would show nothing at all. The square sits in a box of fixed
        /// size, so that turning it does not move anything.
        /// </summary>
        private static UITK.VisualElement MakeCaret()
        {
            var box = new UITK.VisualElement { name = "CompAdjust_Caret", pickingMode = UITK.PickingMode.Ignore };
            box.style.width = 14f;
            box.style.height = 14f;
            box.style.flexShrink = 0f;
            box.style.alignItems = UITK.Align.Center;
            box.style.justifyContent = UITK.Justify.Center;

            var tick = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            tick.style.width = 7f;
            tick.style.height = 7f;
            tick.style.borderRightWidth = 2f;
            tick.style.borderBottomWidth = 2f;
            box.Add(tick);
            SetCaret(box, TextPrimary, false);
            return box;
        }

        private static void SetCaret(UITK.VisualElement caret, Color color, bool open)
        {
            UITK.IStyle tick = caret[0].style;
            tick.borderRightColor = color;
            tick.borderBottomColor = color;
            tick.rotate = new UITK.StyleRotate(new UITK.Rotate(open ? -135f : 45f));
            tick.top = open ? 2f : -2f;   // a corner's point is off its square's middle
        }

        /// <summary>
        /// A dropdown on a row, of one width with the others in its column, with its list like the
        /// game's.
        /// </summary>
        /// <param name="choices">Option labels, shown as they are.</param>
        /// <param name="currentIndex">Index selected on build. Out-of-range falls back to 0.</param>
        /// <param name="onChanged">Called when the player picks one, never on build.</param>
        /// <param name="width">Width of the control and of its list.</param>
        public static UITK.Button MakePicker(List<string> choices, int currentIndex,
            Action<string> onChanged, float width = 150f)
        {
            var opts = choices ?? new List<string>();
            int index = (currentIndex >= 0 && currentIndex < opts.Count) ? currentIndex : 0;

            var btn = new UITK.Button();   // the value is a label on it, not its own text
            StyleRowButton(btn, width);
            btn.style.paddingLeft = btn.style.paddingRight = GAP;
            btn.style.flexDirection = UITK.FlexDirection.Row;
            btn.style.alignItems = UITK.Align.Center;

            // A value that is too long is cut off at the arrow instead of pushing it out.
            UITK.Label value = MakeLabel(index < opts.Count ? opts[index] : "", TEXT_SMALL, TextPrimary);
            TakeShare(value, 1f);
            value.style.overflow = UITK.Overflow.Hidden;
            value.style.unityTextAlign = TextAnchor.MiddleLeft;
            btn.Add(value);

            UITK.VisualElement caret = MakeCaret();
            btn.Add(caret);

            UITK.VisualElement overlay = null;
            ButtonFace face = ButtonFace.Of(btn);
            face.SetInk(value, TextPrimary, InkOnLit);
            bool dark = false;
            face.Painted = isDark => { dark = isDark; SetCaret(caret, dark ? InkOnLit : TextPrimary, overlay != null); };

            Action closeSelf = null;

            void Close()
            {
                if (overlay != null) { overlay.RemoveFromHierarchy(); overlay = null; }
                if (closeSelf != null) _openPickers.Remove(closeSelf);
                SetCaret(caret, dark ? InkOnLit : TextPrimary, false);
            }
            closeSelf = Close;

            void Open()
            {
                // Beside the panel under the game's root and not inside it, so that the list can reach
                // past the scrolling part of the panel, and still where the game's font applies.
                UIManager ui = MonoSingleton<UIManager>.Instance;
                UITK.VisualElement root = ui != null ? ui.RootVisualElement : null;
                if (root == null || btn.panel == null || opts.Count == 0) return;

                overlay = new UITK.VisualElement { name = "CompAdjust_PickerOverlay" };
                Cover(overlay);

                // It catches every click beside the list. The down edge is only swallowed and the up
                // edge closes: closing on the down edge left the up edge to whatever was underneath,
                // and on the panel's backdrop that closed the whole panel.
                overlay.RegisterCallback<UITK.PointerDownEvent>(e => e.StopPropagation());
                overlay.RegisterCallback<UITK.PointerUpEvent>(e => { Close(); e.StopPropagation(); });

                var list = new UITK.VisualElement();
                list.style.position = UITK.Position.Absolute;
                list.style.backgroundColor = ListPlate;
                SetBorder(list, 1f, new Color(1f, 1f, 1f, 0.15f));
                list.RegisterCallback<UITK.PointerDownEvent>(e => e.StopPropagation());

                const float ItemHeight = 32f;
                float listHeight = opts.Count * ItemHeight + 2f;
                Rect at = root.WorldToLocal(btn.worldBound);
                list.style.width = at.width;
                list.style.left = at.xMin;
                // Down if there is room, otherwise up: the last row on screen would open off the bottom.
                bool fits = at.yMax + listHeight <= root.layout.height;
                list.style.top = fits ? at.yMax : Mathf.Max(0f, at.yMin - listHeight);

                for (int i = 0; i < opts.Count; i++)
                {
                    int pick = i;
                    var item = new UITK.Button(() =>
                    {
                        index = pick;
                        value.text = opts[pick];
                        Close();
                        onChanged?.Invoke(opts[pick]);
                    }) { text = opts[i] };

                    Flatten(item);
                    item.style.height = ItemHeight;
                    item.style.paddingLeft = item.style.paddingRight = GAP;
                    item.style.borderBottomWidth = 1f;
                    item.style.borderBottomColor = new Color(1f, 1f, 1f, 0.1f);
                    item.style.fontSize = TEXT_SMALL;
                    item.style.unityTextAlign = TextAnchor.MiddleLeft;
                    item.focusable = false;
                    ButtonFace.Of(item).Rest = ListItem;
                    SetChosen(item, i == index);
                    list.Add(item);
                }

                overlay.Add(list);
                root.Add(overlay);
                overlay.BringToFront();
                if (!_openPickers.Contains(closeSelf)) _openPickers.Add(closeSelf);
                SetCaret(caret, dark ? InkOnLit : TextPrimary, true);
            }

            btn.clicked += () =>
            {
                // The open list's overlay lies over the button and takes the click, so this normally
                // only opens.
                if (overlay != null) Close(); else Open();
            };

            // The row can be torn down with its list open, and the list is not a child of the row.
            btn.RegisterCallback<UITK.DetachFromPanelEvent>(_ => Close());

            return btn;
        }

        // ========== SCROLLING BODY AND FOOTER ==========

        /// <summary>
        /// The part of the panel between the tabs and the footer. minHeight 0 lets it be smaller than
        /// what is in it; without that a long list pushes the footer out of the panel.
        /// </summary>
        public static void StyleScrollView(UITK.ScrollView sv)
        {
            if (sv == null) return;
            sv.verticalScrollerVisibility = UITK.ScrollerVisibility.Auto;
            sv.horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden;
            sv.style.flexGrow = 1f;
            sv.style.flexShrink = 1f;
            sv.style.minHeight = 0f;
            sv.style.width = UITK.StyleKeyword.Auto;   // the game's is 100%, and that is before the margins
            sv.style.marginLeft = sv.style.marginRight = sv.style.marginTop = PAD;

            // The bar as the game's chat has it, which sits on glass too.
            UITK.Scroller bar = sv.verticalScroller;
            bar.style.backgroundColor = Shade;
            UITK.VisualElement track = bar.Q(className: UITK.Slider.trackerUssClassName);
            if (track != null) track.style.backgroundColor = Color.clear;
            UITK.VisualElement block = bar.Q(className: UITK.Slider.draggerUssClassName);
            if (block != null) block.style.backgroundColor = AccentDim;
        }

        /// <summary>The strip under a window's body, with its buttons at the right end. MakeSpacer pushes what is before it to the left.</summary>
        public static UITK.VisualElement MakeFooter()
        {
            var footer = new UITK.VisualElement();
            footer.style.flexDirection = UITK.FlexDirection.Row;
            footer.style.justifyContent = UITK.Justify.FlexEnd;
            footer.style.flexShrink = 0f;
            SetPadding(footer, PAD, PAD);
            return footer;
        }

        public static UITK.VisualElement MakeSpacer()
        {
            var space = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            space.style.flexGrow = 1f;
            return space;
        }

        // ========== BOXES ==========

        /// <summary>Stretch an element over the whole of what it is in.</summary>
        public static void Cover(UITK.VisualElement e)
        {
            e.style.position = UITK.Position.Absolute;
            e.style.left = e.style.top = e.style.right = e.style.bottom = 0f;
        }

        /// <summary>Square corners, no border, and nothing round or inside it but what is put there.</summary>
        public static void Flatten(UITK.VisualElement e)
        {
            SetMargin(e, 0f);
            SetPadding(e, 0f, 0f);
            e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = 0f;
            e.style.borderTopLeftRadius = e.style.borderTopRightRadius = 0f;
            e.style.borderBottomLeftRadius = e.style.borderBottomRightRadius = 0f;
        }

        /// <summary>Its share of a row's width, whatever is in it, so that the rows' columns line up.</summary>
        public static void TakeShare(UITK.VisualElement e, float share)
        {
            e.style.flexGrow = share;
            e.style.flexShrink = 1f;
            e.style.flexBasis = 0f;
            e.style.minWidth = 0f;
        }

        public static void SetMargin(UITK.VisualElement e, float margin) =>
            e.style.marginLeft = e.style.marginRight = e.style.marginTop = e.style.marginBottom = margin;

        public static void SetPadding(UITK.VisualElement e, float sides, float ends)
        {
            e.style.paddingLeft = e.style.paddingRight = sides;
            e.style.paddingTop = e.style.paddingBottom = ends;
        }

        private static void SetBorder(UITK.VisualElement e, float width, Color color)
        {
            e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = width;
            e.style.borderTopColor = e.style.borderBottomColor = e.style.borderLeftColor = e.style.borderRightColor = color;
        }
    }
}
