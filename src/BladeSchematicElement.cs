// BladeSchematicElement.cs - live top-down & face-loft schematic of a curved hockey stick blade.
//
// Drawn with UI Toolkit's Painter2D using the same smoothstep bone-blending kinematics as
// CurvedStick's rig. Every colour and font comes from DashFallTheme so the schematic reads as
// part of the CompetitiveAdjustments panel rather than a foreign widget.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace DashFallMod.Client
{
    internal class BladeSchematicElement : UITK.VisualElement
    {
        private const int SAMPLE_COUNT = 56;
        private const float JOINT_BLEND = 0.08f;
        private const float BASE_HALF_THICKNESS_HEEL = 0.052f;
        private const float BASE_HALF_THICKNESS_TOE = 0.036f;

        private static readonly string[] JOINT_LABELS = new string[] { "HEEL", "MID", "TOE", "TIP" };

        // Current curve parameters
        private float[] _legalCurves = new float[4];
        private float[] _rawCurves = new float[4];
        private float[] _jointPositions = new float[] { 0.16f, 0.44f, 0.70f, 0.86f };
        private int _bladeLengthPercent;
        private int _maxBladeLengthPercent = 50;
        private bool _isGoalie;
        private bool _isRightHanded;
        private bool _limitExceeded;

        // Precomputed screen-space geometry (never mutate element styles inside generateVisualContent)
        private readonly List<Vector2> _ghostOutline = new List<Vector2>();
        private readonly List<Vector2> _bladeOutline = new List<Vector2>();
        private readonly List<Vector2> _bladeCenterline = new List<Vector2>();
        private readonly List<Vector2> _overLimitCenterline = new List<Vector2>();
        private readonly List<Vector2> _jointScreenPoints = new List<Vector2>();
        private Vector2 _shaftStart;
        private Vector2 _shaftEnd;
        private Vector2 _chordStart;
        private Vector2 _chordEnd;
        private Vector2 _depthFoot;
        private Vector2 _depthPeak;
        private bool _hasDepthGauge;
        private float _loftAngleRad;
        private bool _geometryValid;

        // Overlay labels (all created through DashFallTheme.MakeLabel so ForceUIFont is guaranteed)
        private readonly UITK.Label _viewBadge;
        private readonly UITK.Label _limitBadge;
        private readonly UITK.Label _lengthBadge;
        private readonly UITK.Label _forehandLabel;
        private readonly UITK.Label _backhandLabel;
        private readonly UITK.Label _loftLabel;
        private readonly UITK.Label[] _jointLabelElements = new UITK.Label[4];

        internal BladeSchematicElement()
        {
            style.height = 220;
            style.minHeight = 200;
            style.backgroundColor = WithAlpha(DashFallTheme.PanelBg, 1f);
            DashFallTheme.SetUniformRadius(this, DashFallTheme.ROW_RADIUS);
            DashFallTheme.SetUniformBorder(this, 1f, DashFallTheme.SectionBorder);
            style.overflow = UITK.Overflow.Hidden;
            style.marginBottom = 8;

            _viewBadge = MakeOverlayLabel("TOP-DOWN  ·  SKATER", 10f, DashFallTheme.TextMuted, FontStyle.Bold);
            _viewBadge.style.left = 10;
            _viewBadge.style.top = 7;
            Add(_viewBadge);

            _limitBadge = MakeOverlayLabel("WITHIN NHL LIMIT", 10f, DashFallTheme.Accent, FontStyle.Bold);
            _limitBadge.style.right = 10;
            _limitBadge.style.top = 7;
            Add(_limitBadge);

            _forehandLabel = MakeOverlayLabel("FOREHAND", 9f, DashFallTheme.TextDim, FontStyle.Bold);
            _forehandLabel.style.left = 10;
            _forehandLabel.style.top = 24;
            Add(_forehandLabel);

            _backhandLabel = MakeOverlayLabel("BACKHAND", 9f, DashFallTheme.TextDim, FontStyle.Bold);
            _backhandLabel.style.left = 10;
            _backhandLabel.style.bottom = 24;
            Add(_backhandLabel);

            _lengthBadge = MakeOverlayLabel("BLADE LENGTH +0%", 10f, DashFallTheme.TextMuted, FontStyle.Bold);
            _lengthBadge.style.left = 10;
            _lengthBadge.style.bottom = 7;
            Add(_lengthBadge);

            _loftLabel = MakeOverlayLabel("LOFT 0°", 9f, DashFallTheme.TextMuted, FontStyle.Bold);
            _loftLabel.style.right = 10;
            _loftLabel.style.bottom = 7;
            Add(_loftLabel);

            for (int i = 0; i < _jointLabelElements.Length; i++)
            {
                var lbl = MakeOverlayLabel(JOINT_LABELS[i], 9f, DashFallTheme.TextPrimary, FontStyle.Bold);
                lbl.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                lbl.style.width = 36;
                _jointLabelElements[i] = lbl;
                Add(lbl);
            }

            RegisterCallback<UITK.GeometryChangedEvent>(evt =>
            {
                RecomputeGeometry(evt.newRect);
                MarkDirtyRepaint();
            });

            generateVisualContent += OnGenerateVisualContent;
        }

        private static UITK.Label MakeOverlayLabel(string text, float fontSize, Color color, FontStyle fontStyle)
        {
            var lbl = DashFallTheme.MakeLabel(text, fontSize, color);
            lbl.pickingMode = UITK.PickingMode.Ignore;
            lbl.style.position = UITK.Position.Absolute;
            lbl.style.unityFontStyleAndWeight = fontStyle;
            lbl.style.letterSpacing = 1;
            return lbl;
        }

        private static Color WithAlpha(Color c, float a) => new Color(c.r, c.g, c.b, a);

        internal void UpdateCurve(
            float[] legalCurves,
            float[] rawCurves,
            float[] jointPositions,
            int bladeLengthPercent,
            int maxBladeLengthPercent,
            bool isGoalie,
            bool isRightHanded,
            bool limitExceeded,
            bool hasLimit = true)
        {
            int count = isGoalie ? 3 : 4;
            _legalCurves = new float[count];
            _rawCurves = new float[count];
            for (int i = 0; i < count; i++)
            {
                _legalCurves[i] = (legalCurves != null && i < legalCurves.Length) ? legalCurves[i] : 0f;
                _rawCurves[i] = (rawCurves != null && i < rawCurves.Length) ? rawCurves[i] : _legalCurves[i];
            }

            float[] defaults = new float[] { 0.16f, 0.44f, 0.70f, 0.86f };
            _jointPositions = new float[count];
            for (int i = 0; i < count; i++)
                _jointPositions[i] = (jointPositions != null && i < jointPositions.Length) ? jointPositions[i] : defaults[i];

            _bladeLengthPercent = isGoalie ? 0 : Math.Max(0, bladeLengthPercent);
            _maxBladeLengthPercent = Math.Max(1, maxBladeLengthPercent);
            _isGoalie = isGoalie;
            _isRightHanded = isRightHanded;
            _limitExceeded = limitExceeded;

            string roleStr = isGoalie ? "GOALIE" : "SKATER";
            string handStr = isRightHanded ? "RIGHT" : "LEFT";
            _viewBadge.text = "TOP-DOWN  ·  " + roleStr + " (" + handStr + ")";

            // A Curved Stick from before the depth limits has no limit to be within, and saying
            // WITHIN NHL LIMIT over a blade it will apply exactly as drawn would be a false claim.
            _limitBadge.style.display = hasLimit ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;

            if (limitExceeded)
            {
                _limitBadge.text = isGoalie ? "GOALIE 1.5 CM LIMIT (SCALED)" : "NHL 3/4\" LIMIT (SCALED)";
                _limitBadge.style.color = DashFallTheme.DangerFaded;
            }
            else
            {
                _limitBadge.text = isGoalie ? "WITHIN 1.5 CM LIMIT" : "WITHIN NHL 3/4\" LIMIT";
                _limitBadge.style.color = DashFallTheme.Accent;
            }

            _lengthBadge.text = isGoalie
                ? "GOALIE BLADE (NO TIP)"
                : "BLADE LENGTH +" + _bladeLengthPercent + "%";

            RecomputeGeometry(contentRect);
            MarkDirtyRepaint();
        }

        private void RecomputeGeometry(Rect rect)
        {
            _geometryValid = false;
            // NaN first: before the first layout pass contentRect is NaN, and NaN < 40 is false,
            // so UpdateCurve's call at build time went on to place every joint label at NaN.
            if (float.IsNaN(rect.width) || float.IsNaN(rect.height) || rect.width < 40f || rect.height < 40f)
                return;

            float maxLen = _isGoalie ? 1f : (1f + _maxBladeLengthPercent / 100f);
            float bladeLen = _isGoalie ? 1f : (1f + _bladeLengthPercent / 100f);

            float insetWidth = 86f;
            float usableWidth = Mathf.Max(80f, rect.width - insetWidth - 56f);
            float usableHeight = Mathf.Max(60f, rect.height - 62f);

            float scale = Mathf.Min(usableWidth / maxLen, usableHeight / 0.65f);
            float centerX = (rect.width - insetWidth) * 0.5f;
            float baseY = rect.height * 0.58f;

            float heelX = _isRightHanded
                ? centerX + (maxLen * 0.48f) * scale
                : centerX - (maxLen * 0.48f) * scale;
            float dirSign = _isRightHanded ? -1f : 1f;

            Vector2 ToScreen(Vector2 bladePt) => new Vector2(
                heelX + bladePt.x * dirSign * scale,
                baseY - bladePt.y * scale);

            _shaftStart = ToScreen(new Vector2(-0.14f, -0.05f));
            _shaftEnd = ToScreen(new Vector2(0.02f, 0f));

            // 1. Straight base-length (0%) ghost outline
            var ghostCenter = SampleBladeCenterline(1f, new float[_legalCurves.Length], _jointPositions);
            BuildBladePolygon(ghostCenter, ToScreen, _ghostOutline);

            // 2. Legal curved blade centerline & polygon
            var legalCenter = SampleBladeCenterline(bladeLen, _legalCurves, _jointPositions);
            _bladeCenterline.Clear();
            for (int i = 0; i < legalCenter.Count; i++)
                _bladeCenterline.Add(ToScreen(legalCenter[i]));
            BuildBladePolygon(legalCenter, ToScreen, _bladeOutline);

            // 3. Over-limit requested curve (dashed spine when auto-scaled)
            _overLimitCenterline.Clear();
            if (_limitExceeded)
            {
                var rawCenter = SampleBladeCenterline(bladeLen, _rawCurves, _jointPositions);
                for (int i = 0; i < rawCenter.Count; i++)
                    _overLimitCenterline.Add(ToScreen(rawCenter[i]));
            }

            // 4. Joint markers & labels
            _jointScreenPoints.Clear();
            for (int i = 0; i < _jointLabelElements.Length; i++)
            {
                if (i >= _jointPositions.Length)
                {
                    _jointLabelElements[i].style.display = UITK.DisplayStyle.None;
                    continue;
                }

                float frac = Mathf.Clamp01(_jointPositions[i]);
                int idx = Mathf.Clamp(Mathf.RoundToInt(frac * (legalCenter.Count - 1)), 0, legalCenter.Count - 1);
                Vector2 pt = ToScreen(legalCenter[idx]);
                _jointScreenPoints.Add(pt);

                var lbl = _jointLabelElements[i];
                lbl.style.display = UITK.DisplayStyle.Flex;
                lbl.style.left = pt.x - 18f;
                lbl.style.top = pt.y + ((pt.y > rect.height - 46f) ? -22f : 12f);
            }

            // 5. NHL heel-to-toe chord & max perpendicular depth gauge
            Vector2 pHeel = legalCenter[0];
            Vector2 pToe = legalCenter[legalCenter.Count - 1];
            Vector2 chord = pToe - pHeel;
            _hasDepthGauge = false;
            if (chord.sqrMagnitude > 1e-6f)
            {
                Vector2 chordDir = chord.normalized;
                Vector2 chordPerp = new Vector2(-chordDir.y, chordDir.x);

                float maxAbsDepth = 0f;
                Vector2 bestPt = pHeel;
                Vector2 bestFoot = pHeel;
                for (int i = 1; i < legalCenter.Count - 1; i++)
                {
                    Vector2 rel = legalCenter[i] - pHeel;
                    float dist = Mathf.Abs(Vector2.Dot(rel, chordPerp));
                    if (dist > maxAbsDepth)
                    {
                        maxAbsDepth = dist;
                        bestPt = legalCenter[i];
                        bestFoot = pHeel + chordDir * Vector2.Dot(rel, chordDir);
                    }
                }

                _chordStart = ToScreen(pHeel);
                _chordEnd = ToScreen(pToe);
                if (maxAbsDepth * scale >= 2.5f)
                {
                    _depthFoot = ToScreen(bestFoot);
                    _depthPeak = ToScreen(bestPt);
                    _hasDepthGauge = true;
                }
            }

            // 6. Cumulative blade face loft (Y quaternion component = curveF / 2, tip clamped at 0.5)
            float totalLoftRad = 0f;
            for (int i = 0; i < _legalCurves.Length; i++)
            {
                float yComp = _legalCurves[i] * 0.5f;
                if (!_isGoalie && i == 3 && yComp > 0.5f)
                    yComp = 0.5f;
                totalLoftRad += 2f * Mathf.Atan(yComp);
            }
            _loftAngleRad = totalLoftRad;
            // Invariant, or the readout turns into "LOFT +12,5" on a system with a decimal comma.
            _loftLabel.text = "LOFT " + (totalLoftRad * Mathf.Rad2Deg).ToString("+0.#;-0.#;0",
                System.Globalization.CultureInfo.InvariantCulture) + "°";

            _geometryValid = true;
        }

        private static List<Vector2> SampleBladeCenterline(float bladeLength, float[] jointCurves, float[] jointFractions)
        {
            int jointCount = jointCurves.Length;
            float[] jointU = new float[jointCount];
            float[] blendU = new float[jointCount];

            for (int i = 0; i < jointCount; i++)
                jointU[i] = jointFractions[i] * bladeLength;

            for (int i = 0; i < jointCount; i++)
            {
                float blend = JOINT_BLEND * bladeLength;
                if (i > 0) blend = Mathf.Min(blend, (jointU[i] - jointU[i - 1]) * 0.45f);
                if (i + 1 < jointCount) blend = Mathf.Min(blend, (jointU[i + 1] - jointU[i]) * 0.45f);
                blendU[i] = Mathf.Max(blend, bladeLength * 0.0001f);
            }

            var bones = new Rigid2D[jointCount + 1];
            bones[0] = Rigid2D.Identity;
            for (int i = 0; i < jointCount; i++)
            {
                float angle = 2f * Mathf.Atan(jointCurves[i]);
                bones[i + 1] = Rigid2D.Multiply(bones[i], Rigid2D.RotationAround(new Vector2(jointU[i], 0f), angle));
            }

            float[] weights = new float[jointCount + 1];
            var points = new List<Vector2>(SAMPLE_COUNT + 1);
            for (int s = 0; s <= SAMPLE_COUNT; s++)
            {
                float u = bladeLength * s / SAMPLE_COUNT;
                float previous = 1f;
                for (int i = 0; i < jointCount; i++)
                {
                    float t = Mathf.Clamp01((u - (jointU[i] - blendU[i])) / (2f * blendU[i]));
                    float after = Mathf.Min(previous, t * t * (3f - 2f * t));
                    weights[i] = previous - after;
                    previous = after;
                }
                weights[jointCount] = previous;

                Vector2 straightPt = new Vector2(u, 0f);
                Vector2 deformed = Vector2.zero;
                for (int b = 0; b < bones.Length; b++)
                {
                    if (weights[b] > 0f)
                        deformed += bones[b].TransformPoint(straightPt) * weights[b];
                }
                points.Add(deformed);
            }

            return points;
        }

        private static void BuildBladePolygon(List<Vector2> center, Func<Vector2, Vector2> toScreen, List<Vector2> output)
        {
            output.Clear();
            if (center.Count < 2) return;

            int n = center.Count;
            var normals = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                Vector2 tangent = i == 0
                    ? center[1] - center[0]
                    : (i == n - 1 ? center[n - 1] - center[n - 2] : center[i + 1] - center[i - 1]);
                tangent = tangent.sqrMagnitude > 1e-8f ? tangent.normalized : Vector2.right;
                normals[i] = new Vector2(-tangent.y, tangent.x);
            }

            for (int i = 0; i < n; i++)
            {
                float halfThick = Mathf.Lerp(BASE_HALF_THICKNESS_HEEL, BASE_HALF_THICKNESS_TOE, (float)i / (n - 1));
                output.Add(toScreen(center[i] + normals[i] * halfThick));
            }

            const int capSteps = 8;
            Vector2 toeCenter = center[n - 1];
            Vector2 toeNormal = normals[n - 1];
            Vector2 toeTangent = new Vector2(toeNormal.y, -toeNormal.x);
            for (int k = 1; k < capSteps; k++)
            {
                float a = Mathf.PI * k / capSteps;
                output.Add(toScreen(toeCenter + (toeNormal * Mathf.Cos(a) + toeTangent * Mathf.Sin(a)) * BASE_HALF_THICKNESS_TOE));
            }

            for (int i = n - 1; i >= 0; i--)
            {
                float halfThick = Mathf.Lerp(BASE_HALF_THICKNESS_HEEL, BASE_HALF_THICKNESS_TOE, (float)i / (n - 1));
                output.Add(toScreen(center[i] - normals[i] * halfThick));
            }

            Vector2 heelCenter = center[0];
            Vector2 heelNormal = normals[0];
            Vector2 heelTangent = new Vector2(heelNormal.y, -heelNormal.x);
            for (int k = 1; k < capSteps; k++)
            {
                float a = Mathf.PI * k / capSteps;
                output.Add(toScreen(heelCenter + (-heelNormal * Mathf.Cos(a) - heelTangent * Mathf.Sin(a)) * BASE_HALF_THICKNESS_HEEL));
            }
        }

        private void OnGenerateVisualContent(UITK.MeshGenerationContext mgc)
        {
            Rect rect = contentRect;
            if (float.IsNaN(rect.width) || float.IsNaN(rect.height) || rect.width < 40f || rect.height < 40f) return;

            if (!_geometryValid) RecomputeGeometry(rect);
            if (!_geometryValid) return;

            Color primaryTone = _limitExceeded ? DashFallTheme.Danger : DashFallTheme.Accent;
            Color gridCol = WithAlpha(DashFallTheme.TextPrimary, 0.045f);
            Color ghostCol = WithAlpha(DashFallTheme.TextMuted, 0.25f);
            Color spineCol = WithAlpha(DashFallTheme.TextPrimary, 0.40f);
            Color chordCol = WithAlpha(DashFallTheme.TextMuted, 0.55f);

            var p = mgc.painter2D;
            p.lineJoin = UITK.LineJoin.Round;
            p.lineCap = UITK.LineCap.Round;

            // 1. Subtle grid
            p.strokeColor = gridCol;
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

            // 2. Straight base-length ghost blade
            if (_ghostOutline.Count >= 3)
            {
                p.strokeColor = ghostCol;
                p.lineWidth = 1.25f;
                DrawPolygonStroke(p, _ghostOutline);
            }

            // 3. Shaft stub
            p.strokeColor = DashFallTheme.TextDim;
            p.lineWidth = 5f;
            p.BeginPath(); p.MoveTo(_shaftStart); p.LineTo(_shaftEnd); p.Stroke();

            // 4. Over-limit requested spine (dashed Danger)
            if (_limitExceeded && _overLimitCenterline.Count >= 2)
            {
                p.strokeColor = WithAlpha(DashFallTheme.Danger, 0.65f);
                p.lineWidth = 1.75f;
                DrawDashedPolyline(p, _overLimitCenterline, 6f, 4f);
            }

            // 5. Curved blade polygon
            if (_bladeOutline.Count >= 3)
            {
                p.fillColor = WithAlpha(primaryTone, 0.22f);
                p.strokeColor = primaryTone;
                p.lineWidth = 2f;
                p.BeginPath();
                p.MoveTo(_bladeOutline[0]);
                for (int i = 1; i < _bladeOutline.Count; i++) p.LineTo(_bladeOutline[i]);
                p.ClosePath();
                p.Fill();
                p.Stroke();
            }

            // 6. Centerline spine
            if (_bladeCenterline.Count >= 2)
            {
                p.strokeColor = spineCol;
                p.lineWidth = 1f;
                p.BeginPath();
                p.MoveTo(_bladeCenterline[0]);
                for (int i = 1; i < _bladeCenterline.Count; i++) p.LineTo(_bladeCenterline[i]);
                p.Stroke();
            }

            // 7. NHL chord & perpendicular depth gauge
            if (_hasDepthGauge)
            {
                p.strokeColor = chordCol;
                p.lineWidth = 1.25f;
                DrawDashedLine(p, _chordStart, _chordEnd, 5f, 4f);

                p.strokeColor = primaryTone;
                p.lineWidth = 2f;
                p.BeginPath(); p.MoveTo(_depthFoot); p.LineTo(_depthPeak); p.Stroke();

                Vector2 gDir = (_depthPeak - _depthFoot).normalized;
                Vector2 gTick = new Vector2(-gDir.y, gDir.x) * 4f;
                p.BeginPath();
                p.MoveTo(_depthFoot - gTick); p.LineTo(_depthFoot + gTick);
                p.MoveTo(_depthPeak - gTick); p.LineTo(_depthPeak + gTick);
                p.Stroke();
            }

            // 8. Joint pivot dots
            for (int i = 0; i < _jointScreenPoints.Count; i++)
            {
                p.fillColor = primaryTone;
                FillCircle(p, _jointScreenPoints[i], 4.2f);
                p.fillColor = DashFallTheme.TextPrimary;
                FillCircle(p, _jointScreenPoints[i], 2.1f);
            }

            // 9. Face-loft cross-section inset
            DrawLoftInset(p, rect, primaryTone, ghostCol);
        }

        private void DrawLoftInset(UITK.Painter2D p, Rect rect, Color primaryTone, Color ghostCol)
        {
            float boxW = 72f;
            float boxH = 74f;
            float x0 = rect.width - boxW - 10f;
            float y0 = rect.height - boxH - 26f;

            p.fillColor = DashFallTheme.SectionBg;
            p.strokeColor = DashFallTheme.SectionBorder;
            p.lineWidth = 1f;
            p.BeginPath();
            p.MoveTo(new Vector2(x0, y0));
            p.LineTo(new Vector2(x0 + boxW, y0));
            p.LineTo(new Vector2(x0 + boxW, y0 + boxH));
            p.LineTo(new Vector2(x0, y0 + boxH));
            p.ClosePath();
            p.Fill();
            p.Stroke();

            Vector2 pivot = new Vector2(x0 + boxW * 0.5f, y0 + boxH - 12f);
            p.strokeColor = ghostCol;
            p.lineWidth = 1f;
            p.BeginPath();
            p.MoveTo(new Vector2(x0 + 8f, pivot.y));
            p.LineTo(new Vector2(x0 + boxW - 8f, pivot.y));
            p.Stroke();

            float bladeH = boxH - 24f;
            DrawDashedLine(p, pivot, pivot + new Vector2(0f, -bladeH), 3f, 3f);

            float clampedAngle = Mathf.Clamp(_loftAngleRad, -1.1f, 1.1f);
            float a = clampedAngle * (_isRightHanded ? -1f : 1f);
            Vector2 tip = pivot + new Vector2(Mathf.Sin(a) * bladeH, -Mathf.Cos(a) * bladeH);

            p.strokeColor = primaryTone;
            p.lineWidth = 3.5f;
            p.BeginPath(); p.MoveTo(pivot); p.LineTo(tip); p.Stroke();

            p.fillColor = DashFallTheme.TextPrimary;
            FillCircle(p, pivot, 2.5f);
        }

        private static void DrawPolygonStroke(UITK.Painter2D p, List<Vector2> pts)
        {
            p.BeginPath();
            p.MoveTo(pts[0]);
            for (int i = 1; i < pts.Count; i++) p.LineTo(pts[i]);
            p.ClosePath();
            p.Stroke();
        }

        private static void DrawDashedLine(UITK.Painter2D p, Vector2 a, Vector2 b, float dashLen, float gapLen)
        {
            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 0.001f) return;

            Vector2 dir = delta / len;
            float pos = 0f;
            while (pos < len)
            {
                float end = Mathf.Min(pos + dashLen, len);
                p.BeginPath(); p.MoveTo(a + dir * pos); p.LineTo(a + dir * end); p.Stroke();
                pos += dashLen + gapLen;
            }
        }

        private static void DrawDashedPolyline(UITK.Painter2D p, List<Vector2> pts, float dashLen, float gapLen)
        {
            float cycle = dashLen + gapLen;
            float carry = 0f;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                Vector2 a = pts[i], b = pts[i + 1];
                float segLen = Vector2.Distance(a, b);
                if (segLen < 0.001f) continue;

                Vector2 dir = (b - a) / segLen;
                float t = 0f;
                while (t < segLen)
                {
                    float phase = carry % cycle;
                    if (phase < dashLen)
                    {
                        float step = Mathf.Min(dashLen - phase, segLen - t);
                        p.BeginPath(); p.MoveTo(a + dir * t); p.LineTo(a + dir * (t + step)); p.Stroke();
                        t += step; carry += step;
                    }
                    else
                    {
                        float step = Mathf.Min(cycle - phase, segLen - t);
                        t += step; carry += step;
                    }
                }
            }
        }

        private static void FillCircle(UITK.Painter2D p, Vector2 center, float radius)
        {
            const int segments = 14;
            p.BeginPath();
            for (int i = 0; i < segments; i++)
            {
                float angle = (Mathf.PI * 2f * i) / segments;
                Vector2 pt = new Vector2(center.x + Mathf.Cos(angle) * radius, center.y + Mathf.Sin(angle) * radius);
                if (i == 0) p.MoveTo(pt); else p.LineTo(pt);
            }
            p.ClosePath();
            p.Fill();
        }

        private readonly struct Rigid2D
        {
            public readonly Vector2 Translation;
            public readonly float Angle;
            public static readonly Rigid2D Identity = new Rigid2D(Vector2.zero, 0f);

            public Rigid2D(Vector2 translation, float angle) { Translation = translation; Angle = angle; }
            public Vector2 TransformPoint(Vector2 pt) => Rotate(pt, Angle) + Translation;
            public static Rigid2D RotationAround(Vector2 pivot, float angle) => new Rigid2D(pivot - Rotate(pivot, angle), angle);
            public static Rigid2D Multiply(Rigid2D a, Rigid2D b) => new Rigid2D(Rotate(b.Translation, a.Angle) + a.Translation, a.Angle + b.Angle);

            private static Vector2 Rotate(Vector2 v, float angle)
            {
                float c = Mathf.Cos(angle), s = Mathf.Sin(angle);
                return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);
            }
        }
    }
}