// FlexSchematicElement.cs - side view of a stick's shaft under load, for the FLEX tab.
//
// The counterpart of BladeSchematicElement on the CURVE tab, drawn the same way (Painter2D,
// colours and fonts from DashFallTheme). It shows one thing: how far a shaft of the chosen
// flex bows next to the standard stick, with the blade on the ice and the hands pushing
// through. The shape is the one the game draws (StickFlexVisual): half a sine from the knob
// to where the blade starts, the blade itself left alone.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace DashFallMod.Client
{
    internal class FlexSchematicElement : UITK.VisualElement
    {
        private const int SAMPLE_COUNT = 40;

        // The bow of the standard stick at a full load, as a share of the shaft's length.
        // Larger than life (the game's default is about a fifteenth) so the difference
        // between two ratings can be seen at this size.
        private const float STANDARD_BOW = 0.11f;

        private int _flex = CompetitivePuckTweaks.src.StickFlexOwn.StandardFlex;

        private readonly List<Vector2> _shaft = new List<Vector2>();
        private readonly List<Vector2> _standardShaft = new List<Vector2>();
        private Vector2 _knob;
        private Vector2 _heel;
        private Vector2 _toe;
        private float _iceY;
        private bool _geometryValid;

        private readonly UITK.Label _viewBadge;
        private readonly UITK.Label _flexBadge;
        private readonly UITK.Label _legend;

        internal FlexSchematicElement()
        {
            style.height = 220;
            style.minHeight = 200;
            style.backgroundColor = WithAlpha(DashFallTheme.PanelBg, 1f);
            DashFallTheme.SetUniformRadius(this, DashFallTheme.ROW_RADIUS);
            DashFallTheme.SetUniformBorder(this, 1f, DashFallTheme.SectionBorder);
            style.overflow = UITK.Overflow.Hidden;
            style.marginBottom = 8;

            _viewBadge = MakeOverlayLabel("SIDE VIEW  ·  FULL LOAD", 10f, DashFallTheme.TextMuted);
            _viewBadge.style.left = 10;
            _viewBadge.style.top = 7;
            Add(_viewBadge);

            _flexBadge = MakeOverlayLabel("FLEX 85", 10f, DashFallTheme.Accent);
            _flexBadge.style.right = 10;
            _flexBadge.style.top = 7;
            Add(_flexBadge);

            _legend = MakeOverlayLabel("DASHED = STANDARD 85", 9f, DashFallTheme.TextDim);
            _legend.style.left = 10;
            _legend.style.bottom = 7;
            Add(_legend);

            RegisterCallback<UITK.GeometryChangedEvent>(evt =>
            {
                RecomputeGeometry(evt.newRect);
                MarkDirtyRepaint();
            });

            generateVisualContent += OnGenerateVisualContent;
        }

        private static UITK.Label MakeOverlayLabel(string text, float fontSize, Color color)
        {
            var lbl = DashFallTheme.MakeLabel(text, fontSize, color);
            lbl.pickingMode = UITK.PickingMode.Ignore;
            lbl.style.position = UITK.Position.Absolute;
            lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            lbl.style.letterSpacing = 1;
            return lbl;
        }

        private static Color WithAlpha(Color c, float a) => new Color(c.r, c.g, c.b, a);

        internal void UpdateFlex(int flex)
        {
            _flex = CompetitivePuckTweaks.src.StickFlexOwn.ClampFlex(flex);

            string kind = _flex == CompetitivePuckTweaks.src.StickFlexOwn.StandardFlex ? "STANDARD"
                        : (_flex < CompetitivePuckTweaks.src.StickFlexOwn.StandardFlex ? "SOFTER" : "STIFFER");
            _flexBadge.text = "FLEX " + _flex + "  ·  " + kind;

            RecomputeGeometry(contentRect);
            MarkDirtyRepaint();
        }

        private void RecomputeGeometry(Rect rect)
        {
            _geometryValid = false;
            if (float.IsNaN(rect.width) || float.IsNaN(rect.height) || rect.width < 40f || rect.height < 40f) return;

            // Knob up and to the left where the hands are, blade on the ice to the right,
            // the puck going right.
            _iceY = rect.height - 38f;
            _knob = new Vector2(rect.width * 0.24f, 34f);
            _heel = new Vector2(rect.width * 0.66f, _iceY - 5f);
            _toe = _heel + new Vector2(Mathf.Min(rect.width * 0.11f, 70f), 0f);

            Vector2 along = _heel - _knob;
            float length = along.magnitude;
            if (length < 1f) return;
            along /= length;

            // The side the middle bulges to: the way the puck is going, squared to the
            // shaft, as in the game. Here that is to the right and a little up.
            Vector2 forward = Vector2.right;
            Vector2 side = forward - along * Vector2.Dot(forward, along);
            if (side.sqrMagnitude < 0.0001f) return;
            side.Normalize();

            float look = CompetitivePuckTweaks.src.StickFlexOwn.LookFor(_flex);
            Fill(_shaft, along, side, length, STANDARD_BOW * look);
            Fill(_standardShaft, along, side, length, STANDARD_BOW);

            _geometryValid = true;
        }

        private void Fill(List<Vector2> points, Vector2 along, Vector2 side, float length, float bowShare)
        {
            points.Clear();
            for (int i = 0; i <= SAMPLE_COUNT; i++)
            {
                float t = i / (float)SAMPLE_COUNT;
                float bow = Mathf.Sin(Mathf.PI * t) * bowShare * length;
                points.Add(_knob + along * (t * length) + side * bow);
            }
        }

        private void OnGenerateVisualContent(UITK.MeshGenerationContext mgc)
        {
            Rect rect = contentRect;
            if (float.IsNaN(rect.width) || float.IsNaN(rect.height) || rect.width < 40f || rect.height < 40f) return;

            if (!_geometryValid) RecomputeGeometry(rect);
            if (!_geometryValid) return;

            var p = mgc.painter2D;
            p.lineJoin = UITK.LineJoin.Round;
            p.lineCap = UITK.LineCap.Round;

            // 1. Subtle grid, as on the blade schematic.
            p.strokeColor = WithAlpha(DashFallTheme.TextPrimary, 0.045f);
            p.lineWidth = 1f;
            const float gridStep = 24f;
            for (float x = gridStep; x < rect.width; x += gridStep)
            {
                p.BeginPath(); p.MoveTo(new Vector2(x, 0f)); p.LineTo(new Vector2(x, rect.height)); p.Stroke();
            }
            for (float y = gridStep; y < rect.height; y += gridStep)
            {
                p.BeginPath(); p.MoveTo(new Vector2(0f, y)); p.LineTo(new Vector2(rect.width, y)); p.Stroke();
            }

            // 2. The ice.
            p.strokeColor = WithAlpha(DashFallTheme.TextMuted, 0.55f);
            p.lineWidth = 1.5f;
            p.BeginPath(); p.MoveTo(new Vector2(12f, _iceY)); p.LineTo(new Vector2(rect.width - 12f, _iceY)); p.Stroke();

            // 3. The straight stick it would be with nothing on it.
            p.strokeColor = WithAlpha(DashFallTheme.TextMuted, 0.25f);
            p.lineWidth = 1.25f;
            p.BeginPath(); p.MoveTo(_knob); p.LineTo(_heel); p.Stroke();

            // 4. The standard stick's bow, dashed, when this one is not it.
            if (_flex != CompetitivePuckTweaks.src.StickFlexOwn.StandardFlex)
            {
                p.strokeColor = WithAlpha(DashFallTheme.TextMuted, 0.7f);
                p.lineWidth = 1.5f;
                for (int i = 0; i + 1 < _standardShaft.Count; i += 2)
                {
                    p.BeginPath(); p.MoveTo(_standardShaft[i]); p.LineTo(_standardShaft[i + 1]); p.Stroke();
                }
            }

            // 5. The blade, which keeps its shape.
            p.strokeColor = DashFallTheme.TextDim;
            p.lineWidth = 9f;
            p.BeginPath(); p.MoveTo(_heel); p.LineTo(_toe); p.Stroke();

            // 6. This stick's shaft.
            p.strokeColor = DashFallTheme.Accent;
            p.lineWidth = 5f;
            p.BeginPath();
            p.MoveTo(_shaft[0]);
            for (int i = 1; i < _shaft.Count; i++) p.LineTo(_shaft[i]);
            p.Stroke();

            // 7. The puck on the blade.
            p.fillColor = DashFallTheme.TextPrimary;
            p.BeginPath();
            Vector2 puck = _toe + new Vector2(-10f, 0f);
            p.MoveTo(puck + new Vector2(-9f, -1f));
            p.LineTo(puck + new Vector2(9f, -1f));
            p.LineTo(puck + new Vector2(9f, 5f));
            p.LineTo(puck + new Vector2(-9f, 5f));
            p.ClosePath();
            p.Fill();
        }
    }
}
