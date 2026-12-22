// DashFall.UI.Curve.cs - the CURVE tab inside CompetitiveAdjustments' F4 panel.
//
// Bridges to the Curved Stick mod via CurvedStickBridge (reflection, no hard dependency) and
// displays a live BladeSchematicElement with sliders styled through DashFallTheme.

using System;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace DashFallMod.Client
{
    public partial class DashFallClientRunner
    {
        private bool _curveEditInitialized;
        private CurvedStickBridge.CurveSnapshot _curveEdit;
        private bool _curveEditingGoalie;
        private bool _curveRoleInitialized;
        private bool _curvePreviewRightHanded;
        private bool _curveHandednessOverridden;
        private bool _curveResetArmed;
        private bool _curveDirty;
        private string _curveStatusText = "";

        private BladeSchematicElement _curveSchematic;
        private UITK.Label _curveStatusLabel;

        // Called from OpenDashFallPanel so each session picks up the latest live curve & role.
        private void ResetCurveTabSessionState()
        {
            _curveEditInitialized = false;
            _curveRoleInitialized = false;
            _curveHandednessOverridden = false;
            _curveResetArmed = false;
            _curveDirty = false;
            _curveStatusText = "";
        }

        private void BuildCurveUI()
        {
            _curveSchematic = null;
            _curveStatusLabel = null;

            if (!CurvedStickBridge.IsAvailable)
            {
                _actionsSection.Add(DashFallTheme.MakeNote(
                    "Curved Stick mod is not installed or enabled. Enable Curved Stick to adjust blade curves here.",
                    DashFallTheme.TextDim));
                return;
            }

            if (!_curveEditInitialized)
            {
                _curveEdit = CurvedStickBridge.ReadCurrent();
                _curveEditInitialized = true;
            }

            if (!_curveRoleInitialized)
            {
                _curveEditingGoalie = CurvedStickBridge.IsLocalPlayerGoalie();
                _curveRoleInitialized = true;
            }

            if (!_curveHandednessOverridden)
                _curvePreviewRightHanded = CurvedStickBridge.IsLocalPlayerRightHanded();

            var limits = CurvedStickBridge.Limits;

            // Top action bar (matches the SERVER tab's SAVE & APPLY / two-click RESET layout).
            var actionRow = new UITK.VisualElement();
            actionRow.style.flexDirection = UITK.FlexDirection.Row;
            actionRow.style.marginBottom = 12;

            var applyBtn = MakeServerEditorButton("Save & apply", OnCurveSaveApply, DashFallTheme.ButtonVariant.Primary);
            actionRow.Add(applyBtn);

            var resetBtn = MakeServerEditorButton(
                _curveResetArmed ? "Confirm reset" : "Reset to defaults",
                OnCurveResetDefaults,
                DashFallTheme.ButtonVariant.Secondary,
                addFlash: false);
            resetBtn.style.marginRight = 0;
            DashFallTheme.SetArmedLook(resetBtn, _curveResetArmed);
            actionRow.Add(resetBtn);
            _actionsSection.Add(actionRow);

            // Live schematic card (not filtered out by SEARCH so the player sees the blade while searching a slider).
            var schematicCard = DashFallTheme.AddSection(_actionsSection, "Blade schematic",
                "Live top-down preview and face loft. Drag sliders below, then press SAVE & APPLY.");

            // Role & handedness switcher strip inside the schematic card.
            var modeRow = new UITK.VisualElement();
            modeRow.style.flexDirection = UITK.FlexDirection.Row;
            modeRow.style.alignItems = UITK.Align.Center;
            modeRow.style.marginBottom = 10;

            modeRow.Add(MakeCurveModeButton("Skater", !_curveEditingGoalie, () =>
            {
                if (!_curveEditingGoalie) return;
                _curveEditingGoalie = false;
                _curveResetArmed = false;
                RefreshActionsUI();
            }));

            modeRow.Add(MakeCurveModeButton("Goalie", _curveEditingGoalie, () =>
            {
                if (_curveEditingGoalie) return;
                _curveEditingGoalie = true;
                _curveResetArmed = false;
                RefreshActionsUI();
            }));

            modeRow.Add(DashFallTheme.MakeSpacer());

            var handBtn = MakeCompactButton(_curvePreviewRightHanded ? "View: Right" : "View: Left", () =>
            {
                _curveHandednessOverridden = true;
                _curvePreviewRightHanded = !_curvePreviewRightHanded;
                RefreshActionsUI();
            });
            modeRow.Add(handBtn);
            schematicCard.Add(modeRow);

            _curveSchematic = new BladeSchematicElement();
            schematicCard.Add(_curveSchematic);

            _curveStatusLabel = DashFallTheme.MakeNote("", DashFallTheme.TextMuted);
            schematicCard.Add(_curveStatusLabel);

            // Slider sections
            if (!_curveEditingGoalie)
            {
                var curveSec = AddCfgSection(_actionsSection, "Skater curve",
                    "Combined depth is capped at the NHL 3/4\" limit when applied.");

                curveSec.Add(MakeCurveSliderRow("HEEL CURVE", "Curve angle near the heel of the blade",
                    limits.HeelMin, limits.HeelMax,
                    () => _curveEdit.HeelCurve, v => _curveEdit.HeelCurve = v));

                curveSec.Add(MakeCurveSliderRow("MIDDLE CURVE", "Curve angle across the middle pocket",
                    limits.MiddleMin, limits.MiddleMax,
                    () => _curveEdit.MiddleCurve, v => _curveEdit.MiddleCurve = v));

                curveSec.Add(MakeCurveSliderRow("TOE CURVE", "Curve angle toward the toe",
                    limits.ToeMin, limits.ToeMax,
                    () => _curveEdit.ToeCurve, v => _curveEdit.ToeCurve = v));

                curveSec.Add(MakeCurveSliderRow("TIP CURVE", "Hook and open-face loft at the tip",
                    limits.TipMin, limits.TipMax,
                    () => _curveEdit.TipCurve, v => _curveEdit.TipCurve = v));

                var lengthSec = AddCfgSection(_actionsSection, "Blade dimensions");
                lengthSec.Add(MakeCurveSliderRow("BLADE LENGTH (%)", "Stretches the skater blade along its length without changing thickness",
                    limits.BladeLengthMin, limits.BladeLengthMax,
                    () => _curveEdit.BladeLength, v => _curveEdit.BladeLength = v,
                    suffix: "%"));
            }
            else
            {
                var goalieSec = AddCfgSection(_actionsSection, "Goalie curve",
                    "Saved separately from skater curves. Goalie sticks have no tip curve and a 1.5 cm depth limit.");

                goalieSec.Add(MakeCurveSliderRow("GOALIE HEEL CURVE", "Goalie blade curve near the heel",
                    limits.HeelMin, limits.HeelMax,
                    () => _curveEdit.GoalieHeelCurve, v => _curveEdit.GoalieHeelCurve = v));

                goalieSec.Add(MakeCurveSliderRow("GOALIE MIDDLE CURVE", "Goalie blade curve across the middle",
                    limits.MiddleMin, limits.MiddleMax,
                    () => _curveEdit.GoalieMiddleCurve, v => _curveEdit.GoalieMiddleCurve = v));

                goalieSec.Add(MakeCurveSliderRow("GOALIE TOE CURVE", "Goalie blade curve toward the toe",
                    limits.ToeMin, limits.ToeMax,
                    () => _curveEdit.GoalieToeCurve, v => _curveEdit.GoalieToeCurve = v));
            }

            RefreshCurveSchematicAndStatus();
        }

        // Pill toggle styled with AccentDim/Accent when active, neutral when inactive (no flash so
        // hover never fights the active state, matching DashFallTheme.StylePillButton's rule).
        private UITK.Button MakeCurveModeButton(string label, bool active, Action onClick)
        {
            var b = new UITK.Button(onClick) { text = label };
            DashFallTheme.StyleCompactButton(b);
            b.style.marginLeft = 0;
            b.style.marginRight = DashFallTheme.GAP;
            b.style.backgroundColor = active ? DashFallTheme.AccentDim : DashFallTheme.ButtonBg;
            b.style.color = active ? DashFallTheme.TextPrimary : DashFallTheme.TextMuted;
            DashFallTheme.SetBorderColor(b, active ? DashFallTheme.Accent : DashFallTheme.PanelBorder);
            return b;
        }

        private UITK.VisualElement MakeCurveSliderRow(
            string title,
            string description,
            int min,
            int max,
            Func<int> getter,
            Action<int> setter,
            string suffix = "")
        {
            var row = DashFallTheme.MakeRow();
            MarkSearchable(row, title);
            row.Add(DashFallTheme.MakeRowText(title, description));

            var controls = new UITK.VisualElement();
            controls.style.flexDirection = UITK.FlexDirection.Row;
            controls.style.alignItems = UITK.Align.Center;
            controls.style.flexShrink = 0;
            controls.style.width = 330;

            int initial = Mathf.Clamp(getter(), min, max);

            var slider = new UITK.Slider(min, max) { value = initial };
            slider.style.flexGrow = 1;
            slider.style.flexBasis = 0;
            DashFallTheme.StyleSlider(slider);

            var field = new UITK.TextField { value = initial + suffix };
            DashFallTheme.StyleValueField(field, 62f, true);

            var zeroBtn = new UITK.Button { text = "0" };
            DashFallTheme.StyleStepButton(zeroBtn);
            zeroBtn.style.marginRight = 0;
            DashFallTheme.AddButtonFlash(zeroBtn);

            bool syncing = false;

            void Commit(int val, bool writeSlider, bool writeField)
            {
                val = Mathf.Clamp(val, min, max);
                setter(val);

                syncing = true;
                if (writeSlider) slider.SetValueWithoutNotify(val);
                if (writeField) field.SetValueWithoutNotify(val + suffix);
                syncing = false;

                _curveResetArmed = false;
                _curveDirty = true;
                _curveStatusText = "";
                RefreshCurveSchematicAndStatus();
            }

            slider.RegisterValueChangedCallback(evt =>
            {
                if (syncing) return;
                int snapped = Mathf.RoundToInt(evt.newValue);
                if (snapped == getter()) return;
                Commit(snapped, writeSlider: false, writeField: true);
            });

            field.RegisterCallback<FocusOutEvent>(_ =>
            {
                if (syncing) return;
                string cleaned = (field.value ?? "").Trim().TrimEnd('%').Trim();
                if (!int.TryParse(cleaned, out int parsed))
                {
                    field.SetValueWithoutNotify(getter() + suffix);
                    return;
                }
                Commit(parsed, writeSlider: true, writeField: true);
            });

            zeroBtn.clicked += () => Commit(0, writeSlider: true, writeField: true);

            controls.Add(slider);
            controls.Add(field);
            controls.Add(zeroBtn);
            row.Add(controls);

            return row;
        }

        private void RefreshCurveSchematicAndStatus()
        {
            if (_curveSchematic == null || _curveStatusLabel == null) return;

            var limits = CurvedStickBridge.Limits;
            var eval = CurvedStickBridge.Evaluate(_curveEdit);

            if (!_curveEditingGoalie)
            {
                _curveSchematic.UpdateCurve(
                    eval.LegalSkaterF,
                    eval.RawSkaterF,
                    limits.JointPositions,
                    eval.Legal.BladeLength,
                    limits.BladeLengthMax,
                    isGoalie: false,
                    isRightHanded: _curvePreviewRightHanded,
                    limitExceeded: eval.SkaterScaled);

                if (!string.IsNullOrEmpty(_curveStatusText))
                {
                    _curveStatusLabel.text = _curveStatusText;
                    _curveStatusLabel.style.color = DashFallTheme.TextMuted;
                }
                else if (eval.SkaterScaled)
                {
                    _curveStatusLabel.text =
                        $"Exceeds NHL 3/4\" limit — will scale to {eval.Legal.HeelCurve} {eval.Legal.MiddleCurve} {eval.Legal.ToeCurve} {eval.Legal.TipCurve} on apply (dashed = requested).";
                    _curveStatusLabel.style.color = DashFallTheme.DangerFaded;
                }
                else
                {
                    string dirtyHint = _curveDirty ? "  ·  Unsaved (press SAVE & APPLY)" : "";
                    _curveStatusLabel.text =
                        $"Skater curve: {eval.Legal.HeelCurve} {eval.Legal.MiddleCurve} {eval.Legal.ToeCurve} {eval.Legal.TipCurve}  ·  Length +{eval.Legal.BladeLength}%{dirtyHint}";
                    _curveStatusLabel.style.color = DashFallTheme.TextMuted;
                }
            }
            else
            {
                _curveSchematic.UpdateCurve(
                    eval.LegalGoalieF,
                    eval.RawGoalieF,
                    limits.JointPositions,
                    bladeLengthPercent: 0,
                    maxBladeLengthPercent: limits.BladeLengthMax,
                    isGoalie: true,
                    isRightHanded: _curvePreviewRightHanded,
                    limitExceeded: eval.GoalieScaled);

                if (!string.IsNullOrEmpty(_curveStatusText))
                {
                    _curveStatusLabel.text = _curveStatusText;
                    _curveStatusLabel.style.color = DashFallTheme.TextMuted;
                }
                else if (eval.GoalieScaled)
                {
                    _curveStatusLabel.text =
                        $"Exceeds goalie 1.5 cm limit — will scale to {eval.Legal.GoalieHeelCurve} {eval.Legal.GoalieMiddleCurve} {eval.Legal.GoalieToeCurve} on apply (dashed = requested).";
                    _curveStatusLabel.style.color = DashFallTheme.DangerFaded;
                }
                else
                {
                    string dirtyHint = _curveDirty ? "  ·  Unsaved (press SAVE & APPLY)" : "";
                    _curveStatusLabel.text =
                        $"Goalie curve: {eval.Legal.GoalieHeelCurve} {eval.Legal.GoalieMiddleCurve} {eval.Legal.GoalieToeCurve}{dirtyHint}";
                    _curveStatusLabel.style.color = DashFallTheme.TextMuted;
                }
            }
        }

        private void OnCurveSaveApply()
        {
            _curveResetArmed = false;
            _curveStatusText = CurvedStickBridge.Apply(_curveEdit, out var applied);
            _curveEdit = applied;
            _curveDirty = false;
            RefreshActionsUI();
        }

        private void OnCurveResetDefaults()
        {
            if (!_curveResetArmed)
            {
                _curveResetArmed = true;
                _curveStatusText = _curveEditingGoalie
                    ? "Press CONFIRM RESET again to zero the goalie curve."
                    : "Press CONFIRM RESET again to zero the skater curve and blade length.";
                RefreshActionsUI();
                return;
            }

            _curveResetArmed = false;
            var limits = CurvedStickBridge.Limits;
            if (!_curveEditingGoalie)
            {
                _curveEdit.HeelCurve = 0;
                _curveEdit.MiddleCurve = 0;
                _curveEdit.ToeCurve = 0;
                _curveEdit.TipCurve = 0;
                _curveEdit.BladeLength = limits.BladeLengthMin;
            }
            else
            {
                _curveEdit.GoalieHeelCurve = 0;
                _curveEdit.GoalieMiddleCurve = 0;
                _curveEdit.GoalieToeCurve = 0;
            }

            _curveDirty = true;
            _curveStatusText = "Reset to defaults. Press SAVE & APPLY to apply.";
            RefreshActionsUI();
        }
    }
}